using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Content.Shared._DeepLagoon.ShuttleParking;
using Content.Shared._NF.Shipyard.Prototypes;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Content.Server._DeepLagoon.ShuttleParking;

public sealed partial class ParkingSystem
{
    private readonly SemaphoreSlim _adminRestorePreparation = new(1, 1);

    internal Task<ParkingStore.AdminRestoreSource[]> FindAdminRestoreSources(Guid owner, string selector)
        => _store.FindAdminRestoreSources(owner, selector);

    internal Task<ParkingStore.AdminRestoreSource[]> ReadAdminRestoreSources(Guid owner)
        => _store.ReadAdminRestoreSources(owner);

    internal async Task<ParkingStore.AdminRestoreResult> AdminRestoreShuttle(
        ParkingStore.AdminRestoreSource source, string actor, Func<bool> canApply)
    {
        var backup = source.Backup;
        if (!_busy.Add(backup.Owner))
            throw new InvalidOperationException("У игрока уже выполняется операция парковки.");

        try
        {
            await _adminRestorePreparation.WaitAsync();
            try
            {
                var state = await _store.ReadAdminRestoreState(backup);
                if (state.Previous is { } previous)
                    return previous;

                var snapshot = await _store.ReadAdminRestoreSnapshot(source);
                var prepared = await Task.Run(() => PrepareAdminSnapshot(backup, snapshot));
                var character = await _database.GetParkingRestoreCharacter(backup.Owner, prepared.Profile, backup.Identity)
                    ?? throw new InvalidOperationException("Исходный персонаж отсутствует у выбранного аккаунта.");
                var emptyTiles = _prototypes.EnumeratePrototypes<TileAliasPrototype>().Where(p => p.Target == "Space")
                    .Select(p => p.ID).ToHashSet(StringComparer.Ordinal);
                emptyTiles.Add("Space");
                var (ship, hull) = await Task.Run(() => (prepared.Build(state.Sold || character.SaleRecorded, character.Name),
                    ReadAdminHull(prepared, emptyTiles)));
                ship = ship with { Category = AdminRestoreCategory(new(hull.Tiles, hull.Width, hull.Height), ship.Vessel) };

                await WaitForSaveWriter();
                if (!canApply())
                    throw new InvalidOperationException("Право на восстановление больше недоступно.");

                var query = EntityQueryEnumerator<ParkingShuttleComponent>();
                while (query.MoveNext(out var uid, out var current))
                {
                    if (!TerminatingOrDeleted(uid) && !IsParkingStagingGrid(uid) &&
                        (state.Identities.Contains(current.Identity) || current.OwnerAccount == backup.Owner &&
                            Name(uid).Equals(backup.Name, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException("Этот шаттл или его копия уже существует в игре.");
                }

                var write = _store.CommitAdminRestore(backup, ship, character.Slot, actor);
                _controlWrite = write;
                try { return await write; }
                finally
                {
                    if (ReferenceEquals(_controlWrite, write))
                        _controlWrite = null;
                }
            }
            finally { _adminRestorePreparation.Release(); }
        }
        finally
        {
            _busy.Remove(backup.Owner);
            foreach (var console in _viewers.Keys.ToArray())
                RefreshViewers(console);
        }
    }

    private int AdminRestoreCategory(ParkingHull hull, string? vessel)
    {
        if (string.IsNullOrEmpty(vessel))
            return ParkingRules.Category(hull.Tiles, hull.Width, hull.Height);
        if (!_prototypes.TryIndex<VesselPrototype>(vessel, out var model))
            throw new InvalidDataException("Модель шаттла отсутствует в текущей сборке.");

        var category = model.Category switch
        {
            VesselSize.Micro or VesselSize.Small => 0,
            VesselSize.Medium => 1,
            VesselSize.Large => 2,
            _ => throw new InvalidDataException("У модели отсутствует категория верфи."),
        };
        var stock = GetStockParkingHull(model.ShuttlePath);
        return ParkingRules.VesselCategory(category, hull.Tiles, hull.Width, hull.Height, stock.Tiles, stock.Width, stock.Height);
    }

    internal static (int Tiles, float Width, float Height) ReadAdminHull(PreparedAdminSnapshot prepared, HashSet<string> emptyTiles)
    {
        // The serialized chunk layout matches MapChunkSerializer. Reading the bounds here avoids creating grids
        // or firing component lifecycle events just to choose a parking category.
        var mapGrid = prepared.MapGrid;
        var tileSize = int.Parse(AdminValue(mapGrid, "tileSize") ?? "1", CultureInfo.InvariantCulture);
        if (tileSize is < 1 or > ushort.MaxValue)
            throw new InvalidDataException("Некорректный размер тайла.");

        var minX = int.MaxValue;
        var maxX = int.MinValue;
        var minY = int.MaxValue;
        var maxY = int.MinValue;
        var count = 0;
        var positions = new HashSet<(int, int)>();
        foreach (var chunk in ((YamlMappingNode) mapGrid["chunks"]).Children.Values.Cast<YamlMappingNode>())
        {
            var coordinates = (AdminValue(chunk, "ind") ?? "").Split(',');
            if (coordinates.Length != 2 || !int.TryParse(coordinates[0], out var x) || !int.TryParse(coordinates[1], out var y) ||
                x is < -1_000_000 or > 1_000_000 || y is < -1_000_000 or > 1_000_000 || !positions.Add((x, y)))
                throw new InvalidDataException("Некорректные координаты тайлов.");

            var size = int.Parse(AdminValue(chunk, "size") ?? "16", CultureInfo.InvariantCulture);
            var version = int.Parse(AdminValue(chunk, "version") ?? "1", CultureInfo.InvariantCulture);
            if (version is < 1 or > 7)
                throw new InvalidDataException("Версия формата тайлов не поддерживается.");

            var stride = version switch { < 6 => 4, 6 => 6, _ => 7 };
            var bytes = Convert.FromBase64String(AdminValue(chunk, "tiles") ?? "");
            if (bytes.Length != size * size * stride)
                throw new InvalidDataException("Размер массива тайлов не совпадает с форматом.");

            for (var index = 0; index < size * size; index++)
            {
                var data = bytes.AsSpan(index * stride, stride);
                var id = version < 6 ? BinaryPrimitives.ReadUInt16LittleEndian(data) : BinaryPrimitives.ReadInt32LittleEndian(data);
                if (!prepared.Tiles.TryGetValue(id, out var tile))
                    throw new InvalidDataException("Неизвестный тайл в снимке.");
                if (emptyTiles.Contains(tile))
                    continue;

                var tileX = x * size + index % size;
                var tileY = y * size + index / size;
                minX = Math.Min(minX, tileX);
                maxX = Math.Max(maxX, tileX);
                minY = Math.Min(minY, tileY);
                maxY = Math.Max(maxY, tileY);
                count++;
            }
        }

        if (count == 0)
            throw new InvalidDataException("В снимке отсутствуют тайлы корпуса.");
        return (count, (maxX - minX + 1) * (float)tileSize, (maxY - minY + 1) * (float)tileSize);
    }

    internal sealed record PreparedAdminSnapshot(
        StoredShuttle Snapshot, YamlStream Document, YamlMappingNode[] Entities, int Profile, Guid Recovery,
        YamlMappingNode MapGrid, Dictionary<int, string> Tiles, bool Cleaned)
    {
        public StoredShuttle Build(bool sold, string character)
        {
            var identity = sold ? Guid.NewGuid() : Snapshot.Identity;
            if (sold)
            {
                var recovery = Recovery == Guid.Empty ? Guid.Empty : Guid.NewGuid();
                foreach (var entity in Entities)
                {
                    foreach (var component in AdminComponents(entity))
                    {
                        Rewrite(component, "shuttle", Snapshot.Identity, identity);
                        Rewrite(component, "parkingIdentity", Snapshot.Identity, identity);
                        Rewrite(component, "identity", Snapshot.Identity, identity);
                        if (Recovery != Guid.Empty)
                            Rewrite(component, "identity", Recovery, recovery);
                    }
                }
            }

            var grid = Snapshot.Grid;
            if (sold || Cleaned)
            {
                using var output = new StringWriter(CultureInfo.InvariantCulture);
                Document.Save(new YamlMappingFix(new Emitter(output)), assignAnchors: false);
                grid = output.ToString();
                if (grid.Length > 32_000_000)
                    throw new InvalidDataException("Подготовленный снимок слишком велик.");
            }

            return Snapshot with { Identity = identity, OwnerName = character, OwnerProfile = Profile,
                Grid = grid, Checksum = ParkingStore.Hash(grid), SavedShift = Guid.Empty, FreeReturnAt = null,
                EquipmentSavedShift = Snapshot.EquipmentSavedShift ?? Snapshot.SavedShift,
                UpgradesPreserved = true };
        }

        private static void Rewrite(YamlMappingNode component, string key, Guid old, Guid replacement)
        {
            if (Guid.TryParse(AdminValue(component, key), out var value) && value == old)
                component.Children[new YamlScalarNode(key)] = new YamlScalarNode(replacement.ToString());
        }
    }

    internal static PreparedAdminSnapshot PrepareAdminSnapshot(ShuttleBackup backup, StoredShuttle ship)
    {
        if (ship.Version != 1 || ship.Grid.Length is 0 or > 32_000_000 || ship.Identity != backup.Identity ||
            ship.OriginalPrice != backup.Price || ship.OriginalPrice <= 0 ||
            !ParkingStore.Hash(ship.Grid).Equals(backup.Id, StringComparison.OrdinalIgnoreCase) ||
            !ship.Checksum.Equals(backup.Id, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Контрольная сумма или метаданные снимка не совпадают.");

        var document = new YamlStream();
        document.Load(new StringReader(ship.Grid));
        if (document.Documents.Single().RootNode is not YamlMappingNode root ||
            root["grids"] is not YamlSequenceNode { Children.Count: 1 } grids ||
            root.Children.TryGetValue("maps", out var maps) && maps is not YamlSequenceNode { Children.Count: 0 })
            throw new InvalidDataException("Нужен полный снимок с одним гридом шаттла.");

        var groups = (YamlSequenceNode) root["entities"];
        var entities = groups.Cast<YamlMappingNode>().SelectMany(group => ((YamlSequenceNode)group["entities"])
            .Cast<YamlMappingNode>().Select(entity => (Group: group, Entity: entity))).ToArray();
        var rootEntity = entities.Single(pair => AdminValue(pair.Entity, "uid") == grids[0].ToString()).Entity;
        var components = AdminComponents(rootEntity).ToDictionary(component => AdminValue(component, "type")!);
        var parking = components["ParkingShuttle"];
        if (!Guid.TryParse(AdminValue(parking, "owner"), out var owner) || owner != backup.Owner ||
            !Guid.TryParse(AdminValue(parking, "identity"), out var identity) || identity != backup.Identity ||
            !int.TryParse(AdminValue(parking, "originalPrice"), out var price) || price != backup.Price ||
            !int.TryParse(AdminValue(parking, "parkingProfile"), out var profile) || profile <= 0)
            throw new InvalidDataException("Корпус не подтверждает владельца, исходного персонажа и цену снимка.");

        var factionName = AdminValue(parking, "originFaction");
        if (string.IsNullOrWhiteSpace(factionName))
            throw new InvalidDataException("В корпусе отсутствует исходная фракция, необходимая для выдачи.");

        if (ship.PurchasedWithVoucher || components.Values.Any(component =>
            AdminValue(component, "type") is "ParkingShuttle" or "ShuttleDeed" &&
            AdminValue(component, "purchasedWithVoucher") is { } flag && (!bool.TryParse(flag, out var voucher) || voucher)))
            throw new InvalidDataException("Ваучерный шаттл нельзя выдать с долгосрочной парковки.");

        var mapGrid = components["MapGrid"];
        if (entities.Count(pair => AdminComponents(pair.Entity).Any(component => AdminValue(component, "type") == "MapGrid")) != 1 ||
            mapGrid["chunks"] is not YamlMappingNode chunks || chunks.Children.Count > 4096 ||
            chunks.Children.Values.Cast<YamlMappingNode>().Any(chunk => AdminValue(chunk, "size") is { } size &&
                (!int.TryParse(size, out var parsed) || parsed is < 1 or > 64)))
            throw new InvalidDataException("Снимок содержит несколько корпусов или повреждённые тайлы.");

        var tiles = ((YamlMappingNode)root["tilemap"]).Children.ToDictionary(
            pair => int.Parse(((YamlScalarNode)pair.Key).Value!, CultureInfo.InvariantCulture),
            pair => ((YamlScalarNode)pair.Value).Value!);
        var recovery = components.TryGetValue("RecoveryShipIdentity", out var recoveryComponent) &&
            Guid.TryParse(AdminValue(recoveryComponent, "identity"), out var recoveryId) ? recoveryId : Guid.Empty;
        var cleaned = false;
        var uids = entities.Select(pair => AdminValue(pair.Entity, "uid")).ToHashSet(StringComparer.Ordinal);
        foreach (var (group, entity) in entities)
        {
            var entityComponents = AdminComponents(entity).ToArray();
            var pet = AdminValue(group, "proto") is "DehydratedSpaceCarp" or "DehydratedSharkMinnow";
            if (!pet && !(entityComponents.Any(c => AdminValue(c, "type") == "PettableFriend") &&
                entityComponents.Any(c => AdminValue(c, "type") == "Rehydratable")))
                continue;

            var faction = entityComponents.FirstOrDefault(c => AdminValue(c, "type") == "FactionException");
            if (faction?.Children.TryGetValue("ignored", out var ignoredNode) != true || ignoredNode is not YamlSequenceNode ignored)
                continue;

            // External references serialize as "invalid" and crash hydration while loading saved solutions.
            var valid = ignored.Children.OfType<YamlScalarNode>().Where(uid => uid.Value != null && uids.Contains(uid.Value)).ToArray();
            if (valid.Length == ignored.Children.Count)
                continue;
            faction.Children[new YamlScalarNode("ignored")] = new YamlSequenceNode(valid);
            cleaned = true;
        }

        return new(ship with { Name = backup.Name, OriginFaction = factionName,
            Vessel = AdminValue(parking, "vessel") ?? backup.Vessel }, document, entities.Select(pair => pair.Entity).ToArray(),
            profile, recovery, mapGrid, tiles, cleaned);
    }

    private static string? AdminValue(YamlMappingNode node, string key) =>
        node.Children.TryGetValue(key, out var value) && value is YamlScalarNode scalar ? scalar.Value : null;

    private static IEnumerable<YamlMappingNode> AdminComponents(YamlMappingNode entity) =>
        entity.Children.TryGetValue("components", out var node) && node is YamlSequenceNode sequence
            ? sequence.OfType<YamlMappingNode>()
            : [];
}
