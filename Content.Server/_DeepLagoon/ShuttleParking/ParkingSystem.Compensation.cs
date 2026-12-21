using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.DiscordLink;
using Content.Server._NF.Bank;
using Content.Server.Database;
using Content.Server.GameTicking;
using Content.Server._Mono.ShipRepair;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared._NF.Shipyard.Prototypes;
using Content.Shared.CCVar;
using Robust.Server.ServerStatus;
using Robust.Shared.Asynchronous;
using Robust.Shared.Network;
using Robust.Shared.Serialization;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Content.Server._DeepLagoon.ShuttleParking;

public sealed partial class ParkingSystem
{
    [Dependency] private IStatusHost _compensationStatus = default!;
    private readonly SemaphoreSlim _compensationApiGate = new(1, 1);
    private Task _compensationIndex = Task.CompletedTask;
    private static readonly JsonSerializerOptions CompensationJson = new(JsonSerializerDefaults.Web);
    private sealed record CompensationRequest(string Operation, string DiscordId, string? Backup = null);
    internal sealed record PreparedCompensation(StoredShuttle Ship, bool Voucher);

    private void InitializeShuttleCompensation()
    {
        _compensationIndex = _store.ImportShuttleBackupsAsync();
        _compensationStatus.AddHandler(HandleShuttleCompensation);
        SubscribeLocalEvent<GameRunLevelChangedEvent>(ev =>
        {
            if (ev.New != GameRunLevel.InRound) _store.ResetCompensationReservations();
        });
    }

    public void RegisterShuttleCompensationCrashes(RecoveryRun[] crashes, RecoveryShipModel[] models)
    {
        _compensationIndex = Task.WhenAll(_compensationIndex, _store.RegisterCompensationCrashesAsync(crashes, models));
    }

    private void CheckCompensationIndex()
    {
        if (!_compensationIndex.IsCompleted) throw new InvalidOperationException("Архив компенсаций ещё подготавливается. Повторите команду немного позже.");
        if (_compensationIndex.IsFaulted)
        {
            Log.Error($"Shuttle compensation archive preparation failed: {_compensationIndex.Exception}");
            throw new InvalidOperationException("Не удалось подготовить архив компенсаций. Сохранения оставлены; сообщите администрации.");
        }
    }

    private HashSet<Guid> LiveCompensationIdentities()
    {
        var result = _store.StoredCompensationBlockingIdentities();
        var query = EntityQueryEnumerator<ParkingShuttleComponent>();
        while (query.MoveNext(out var uid, out var ship))
            if (!TerminatingOrDeleted(uid) && !IsParkingStagingGrid(uid)) result.Add(ship.Identity);
        return result;
    }

    internal object ListShuttleCompensation(Guid owner)
    {
        var crash = _store.LatestCompensationCrashRound();
        var rows = _store.ShuttleBackups(owner, LiveCompensationIdentities()).Select(row => new
        {
            id = row.Backup.Id, identity = row.Backup.Identity, name = row.Backup.Name, saved_at = row.Backup.SavedAt,
            state = row.State, selected = row.Selected, kind = row.Backup.Kind
        }).ToArray();
        return new { round = _ticker.RoundId, crash_round = crash, permanent = true, rows,
            message = crash == 0 ? "Краш игрового раунда не зафиксирован. Штатное завершение или перезапуск не дают компенсацию." : "" };
    }

    internal async Task<object> ReserveShuttleCompensation(Guid owner, string backupId)
    {
        if (_ticker.RunLevel != GameRunLevel.InRound) throw new InvalidOperationException("Получение доступно после входа персонажем в игровой раунд.");
        if (_store.LatestCompensationCrashRound() == 0) throw new InvalidOperationException("Краш игрового раунда не зафиксирован; компенсация недоступна.");
        if (!_players.TryGetSessionById(new NetUserId(owner), out var session) || session.AttachedEntity is not { } actor ||
            !TryComp<BankCharacterComponent>(actor, out var character) || character.User != owner || character.Profile <= 0)
            throw new InvalidOperationException("Войдите персонажем, которому нужно выдать шаттл.");
        if (!_busy.Add(owner)) throw new InvalidOperationException("Завершите текущую операцию парковки и повторите команду.");
        var shift = _shift;
        try
        {
            var data = await _store.ReadShuttleBackupAsync(owner, backupId);
            CheckCompensationContext();
            var state = _store.ShuttleBackups(owner, LiveCompensationIdentities()).FirstOrDefault(row => row.Backup.Id == backupId)
                ?? throw new InvalidOperationException("Эта версия больше недоступна.");
            if (state.State == "delivered") return new { round = _ticker.RoundId, state = "delivered", name = data.Backup.Name, permanent = true };
            if (state.State == "exists") throw new InvalidOperationException("Этот шаттл уже существует в мире или на парковке. Второй экземпляр не выдаётся.");
            var profile = character.Profile; var slotIndex = character.Slot;
            var faction = GetParkingOriginFaction(actor);
            if (string.IsNullOrEmpty(faction)) throw new InvalidOperationException("Выберите персонажа с назначенной профессией и фракцией.");
            var name = Name(actor);
            string? stock = null;
            if (data.Backup.Kind == "model")
            {
                if (data.Backup.Vessel == null || !_prototypes.TryIndex<VesselPrototype>(data.Backup.Vessel, out var vessel))
                    throw new InvalidOperationException("Стандартная модель шаттла отсутствует в текущей сборке.");
                if (JsonSerializer.Deserialize<RecoveryShipModel>(data.Payload)?.OriginalPrice <= 0)
                    data = (data.Backup with { Price = Math.Max(1, vessel.Price) }, data.Payload);
                using var reader = _resources.ContentFileReadText(vessel.ShuttlePath);
                stock = reader.ReadToEnd();
            }
            // Capture on the game thread; the YAML worker must not read the live dictionary.
            var repairGenerations = EntityManager.System<ShipRepairLineageSystem>().SnapshotGenerations();
            var prepared = await Task.Run(() => PrepareCompensation(data.Backup, data.Payload, stock, owner, profile, slotIndex, faction, name, shift, repairGenerations));
            CheckCompensationContext();
            if (!TryComp<BankCharacterComponent>(actor, out var current) || current.Profile != profile)
                throw new InvalidOperationException("Персонаж изменился. Повторите команду.");
            if (LiveCompensationIdentities().Contains(data.Backup.Identity))
                throw new InvalidOperationException("Этот шаттл уже существует. Обновите список копий.");
            var slot = await _store.ReserveShuttleCompensationAsync(owner, backupId, prepared.Ship, prepared.Voucher);
            try { CheckCompensationContext(); }
            catch
            {
                if (slot != null) await _store.CancelShuttleCompensationAsync(owner, data.Backup.Identity, slot.Value);
                throw;
            }
            _freeParkingRecovered.Remove(data.Backup.Identity);
            foreach (var console in _viewers.Keys.ToArray()) RefreshViewers(console);
            return new { round = _ticker.RoundId, state = slot == null ? "delivered" : "reserved", name = data.Backup.Name,
                saved_at = data.Backup.SavedAt, kind = data.Backup.Kind, permanent = true };

            void CheckCompensationContext()
            {
                if (_shift != shift || _ticker.RunLevel != GameRunLevel.InRound || session.AttachedEntity != actor || TerminatingOrDeleted(actor))
                    throw new InvalidOperationException("Раунд или персонаж изменился. Право на компенсацию сохранено; повторите команду.");
            }
        }
        finally { _busy.Remove(owner); }
    }

    internal static PreparedCompensation PrepareCompensation(ShuttleBackup backup, string payload, string? stock, Guid owner,
        int profile, int character, string faction, string ownerName, Guid shift,
        IReadOnlyDictionary<Guid, long>? repairGenerations = null)
    {
        var snapshot = backup.Kind == "snapshot" ? JsonSerializer.Deserialize<StoredShuttle>(payload)
            ?? throw new InvalidDataException("Нет сохранённого снимка.") : null;
        var source = snapshot?.Grid ?? stock ?? throw new InvalidDataException("Нет стандартной карты шаттла.");
        if (source.Length > 32_000_000) throw new InvalidDataException("Снимок слишком большой.");
        if (snapshot != null && snapshot.Checksum != ParkingStore.Hash(source)) throw new InvalidDataException("Снимок повреждён; сохранение оставлено.");
        var yaml = new YamlStream(); yaml.Load(new StringReader(source));
        var root = (YamlMappingNode) yaml.Documents.Single().RootNode;
        if (root["grids"] is not YamlSequenceNode { Children.Count: 1 } grids) throw new InvalidDataException("В снимке должен быть один шаттл.");
        var uid = grids.Children[0].ToString();
        var entity = ((YamlSequenceNode) root["entities"]).Children.OfType<YamlMappingNode>()
            .SelectMany(group => ((YamlSequenceNode) group["entities"]).Children.OfType<YamlMappingNode>()).Single(e => e["uid"].ToString() == uid);
        if (!entity.Children.TryGetValue(new YamlScalarNode("components"), out var nodes))
            entity.Children[new YamlScalarNode("components")] = nodes = new YamlSequenceNode();
        var components = (YamlSequenceNode) nodes;
        var parking = components.Children.OfType<YamlMappingNode>().SingleOrDefault(c => c["type"].ToString() == "ParkingShuttle");
        if (snapshot != null)
        {
            var proof = ParkingStore.ReadStoredOwnership(snapshot);
            if (proof.Owner != owner || proof.Identity != backup.Identity || snapshot.Identity != backup.Identity)
                throw new InvalidDataException("Корневой грид не подтверждает владельца копии.");
        }
        parking ??= AddComponent("ParkingShuttle");
        if (backup.Kind == "model")
        {
            var model = JsonSerializer.Deserialize<RecoveryShipModel>(payload) ?? throw new InvalidDataException("Нет подтверждённой модели.");
            if (model.Owner != owner || (model.ParkingIdentity == Guid.Empty ? model.Identity : model.ParkingIdentity) != backup.Identity || model.Vessel != backup.Vessel)
                throw new InvalidDataException("Модель не подтверждает владельца шаттла.");
            var vessel = components.Children.OfType<YamlMappingNode>().SingleOrDefault(c => c["type"].ToString() == "Vessel") ?? AddComponent("Vessel");
            Set(vessel, "vesselId", model.Vessel);
            var identity = components.Children.OfType<YamlMappingNode>().SingleOrDefault(c => c["type"].ToString() == "RecoveryShipIdentity") ?? AddComponent("RecoveryShipIdentity");
            Set(identity, "identity", model.Identity.ToString());
        }
        var voucher = components.Children.OfType<YamlMappingNode>().Where(c => c["type"].ToString() is "ParkingShuttle" or "ShuttleDeed")
            .Any(c => c.Children.TryGetValue(new YamlScalarNode("purchasedWithVoucher"), out var value) && bool.TryParse(value.ToString(), out var flag) && flag);
        if (backup.Kind == "model") voucher |= JsonSerializer.Deserialize<RecoveryShipModel>(payload)?.PurchasedWithVoucher ?? false;
        Set(parking, "owner", owner.ToString()); Set(parking, "identity", backup.Identity.ToString());
        Set(parking, "parkingProfile", profile.ToString(CultureInfo.InvariantCulture));
        Set(parking, "parkingCharacter", character.ToString(CultureInfo.InvariantCulture));
        Set(parking, "originFaction", faction); Set(parking, "ownerName", ownerName);
        Set(parking, "originalPrice", backup.Price.ToString(CultureInfo.InvariantCulture));
        if (backup.Vessel != null) Set(parking, "vessel", backup.Vessel);
        foreach (var component in components.Children.OfType<YamlMappingNode>().ToArray())
        {
            if (component["type"].ToString() is "ParkingShuttle" or "ShuttleDeed") Set(component, "purchasedWithVoucher", "false");
            if (component["type"].ToString() == "RecoveryShipOwner")
            { Set(component, "user", owner.ToString()); Set(component, "profile", profile.ToString(CultureInfo.InvariantCulture)); }
            if (component["type"].ToString() == "RecoveryShipIdentity")
            { Set(component, "owner", owner.ToString()); Set(component, "profile", profile.ToString(CultureInfo.InvariantCulture)); }
        }
        // Compensation restores the saved contents. Only obsolete parts receive new physical
        // lineages; ordinary parking still obeys the world registry's anti-duplication rules.
        if (snapshot != null && repairGenerations != null)
            ParkingCompensationSnapshot.RestoreObsoleteParts(root, repairGenerations);
        using var writer = new StringWriter();
        yaml.Save(new YamlMappingFix(new Emitter(writer)), assignAnchors: false);
        var grid = writer.ToString();
        return new(new StoredShuttle(backup.Identity, backup.Name, ownerName, Math.Clamp(backup.Category, 0, 4), backup.Price,
            grid, ParkingStore.Hash(grid), SavedShift: shift, FreeReturnAt: TimeSpan.Zero,
            OriginFaction: faction, OwnerProfile: profile, Vessel: backup.Vessel, UpgradesPreserved: true,
            EquipmentSavedShift: snapshot?.EquipmentSavedShift ?? snapshot?.SavedShift), voucher);

        YamlMappingNode AddComponent(string type)
        { var component = new YamlMappingNode { { "type", type } }; components.Add(component); return component; }
        static void Set(YamlMappingNode component, string key, string value) => component.Children[new YamlScalarNode(key)] = new YamlScalarNode(value);
    }

    private async Task<bool> HandleShuttleCompensation(IStatusHandlerContext context)
    {
        if (context.Url.AbsolutePath != "/deeplagoon/shuttle-compensation") return false;
        context.ResponseHeaders["Cache-Control"] = "no-store";
        var peer = context.RemoteEndPoint.Address; if (peer.IsIPv4MappedToIPv6) peer = peer.MapToIPv4();
        var key = _configuration.GetCVar(CCVars.DiscordIdentityToken);
        if (key.Length == 0)
        {
            var root = _configuration.GetCVar(CCVars.DiscordLinkToken);
            if (root.Length >= 32) key = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(root),
                Encoding.UTF8.GetBytes("lagoon-api-identity-v1"))).ToLowerInvariant();
        }
        if (!IPAddress.IsLoopback(peer) || !_configuration.GetCVar(CCVars.DiscordLinkEnabled) || key.Length < 32 ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(context.RequestHeaders["Authorization"].ToString()), Encoding.UTF8.GetBytes("Bearer " + key)))
        { await context.RespondErrorAsync(HttpStatusCode.Unauthorized); return true; }
        if (context.RequestMethod != HttpMethod.Post)
        { await context.RespondErrorAsync(HttpStatusCode.MethodNotAllowed); return true; }
        if (!await _compensationApiGate.WaitAsync(0))
        { await context.RespondJsonAsync(new { error = "Сервис компенсаций занят; повторите запрос." }, HttpStatusCode.TooManyRequests); return true; }
        try
        {
            using var body = new MemoryStream(); var buffer = new byte[1024]; int read;
            while ((read = await context.RequestBody.ReadAsync(buffer)) > 0)
            { if (body.Length + read > 4096) throw new ArgumentException("Слишком большой запрос."); body.Write(buffer, 0, read); }
            var request = JsonSerializer.Deserialize<CompensationRequest>(body.ToArray(), CompensationJson) ?? throw new ArgumentException("Некорректный запрос.");
            var completion = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            _economyTasks.RunOnMainThread(async () =>
            {
                try
                {
                    CheckCompensationIndex();
                    if (request.Operation == "health")
                    { completion.SetResult(new { round = _ticker.RoundId, state = "ready", permanent = true, crash_round = _store.LatestCompensationCrashRound() }); return; }
                    if (!ulong.TryParse(request.DiscordId, out var discord) || discord == 0 || request.DiscordId.Length is < 15 or > 20 || request.DiscordId.Any(c => !char.IsAsciiDigit(c)))
                        throw new ArgumentException("Некорректный Discord ID.");
                    var owner = EntityManager.System<DiscordLinkSystem>().CompensationLinkedAccount(request.DiscordId)
                        ?? throw new InvalidOperationException("Сначала привяжите Discord к игровому аккаунту.");
                    completion.SetResult(request.Operation switch
                    {
                        "list" => ListShuttleCompensation(owner),
                        "reserve" when request.Backup is { Length: 64 } id && id.All(char.IsAsciiHexDigit) => await ReserveShuttleCompensation(owner, id.ToLowerInvariant()),
                        _ => throw new ArgumentException("Неизвестная команда компенсации.")
                    });
                }
                catch (Exception error) { completion.TrySetException(error); }
            });
            await context.RespondJsonAsync(await completion.Task);
        }
        catch (Exception error)
        {
            var expected = error is ArgumentException or InvalidOperationException or InvalidDataException or JsonException;
            if (!expected) Log.Error($"Shuttle compensation request failed: {error}");
            await context.RespondJsonAsync(new { error = expected ? error.Message : "Результат не подтверждён. Повторите ту же команду; журнал защищает от повторной выдачи." }, HttpStatusCode.Conflict);
        }
        finally { _compensationApiGate.Release(); }
        return true;
    }
}
