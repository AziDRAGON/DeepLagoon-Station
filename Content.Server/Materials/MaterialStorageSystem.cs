using System.Linq;
using System.Text;
using Content.Server.Administration.Logs;
using Content.Shared.Materials;
using Content.Shared.Popups;
using Content.Shared.Stacks;
using Content.Server.Storage.Components; // Frontier
using Content.Server.Cargo.Systems; // Frontier
using Content.Server.Power.Components;
using Content.Server.Cargo.Components;
using Content.Server.Physics.Controllers;
using Content.Shared._DeepLagoon.Salvage;
using Content.Shared.Shuttles.Components;
using Robust.Server.Physics;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics;
using Content.Server.Stack;
using Content.Server.Worldgen.Systems.Debris;
using Content.Server._DeepLagoon.CrashRecovery;
using Content.Server._DeepLagoon.PersonalStorage;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Server._DeepLagoon.SpaceEnvironment;
using Content.Server._Mono.GridClaimer;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared.ActionBlocker;
using Content.Shared.Construction;
using Content.Shared.Database;
using Content.Shared.Station.Components;
using JetBrains.Annotations;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.TypeSerializers.Implementations.Custom;
using Robust.Shared.Timing;

// Mono
using Content.Shared.Destructible;

namespace Content.Server.Materials;

[RegisterComponent]
public sealed partial class MiningFragmentComponent : Component;

// Transient feedback belongs to the receiving silo, even if a magnet is disconnected.
[RegisterComponent, UnsavedComponent, AutoGenerateComponentPause]
public sealed partial class OreMagnetSummaryComponent : Component
{
    [DataField(customTypeSerializer: typeof(TimeOffsetSerializer)), AutoPausedField]
    public TimeSpan ShowAt;

    public readonly Dictionary<(ProtoId<StackPrototype>? Stack, string? Item), long> Counts = new();
}

/// <summary>
/// This handles <see cref="SharedMaterialStorageSystem"/>
/// </summary>
public sealed partial class MaterialStorageSystem : SharedMaterialStorageSystem
{
    [Dependency] private IAdminLogManager _adminLogger = default!;
    [Dependency] private IPrototypeManager _prototypeManager = default!;
    [Dependency] private ActionBlockerSystem _actionBlocker = default!;
    [Dependency] private SharedAudioSystem _audio = default!;
    [Dependency] private SharedPopupSystem _popup = default!;
    [Dependency] private StackSystem _stackSystem = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private IGameTiming _gameTiming = default!;

    private static readonly TimeSpan OreSummaryDelay = TimeSpan.FromSeconds(3);
    // Display order only. Other materials follow the known pairs, sorted by name.
    private static readonly string[] OreSummaryOrder =
    [
        "SteelOre", "ScrapOre", "CopperOre", "LithiumOre", "GoldOre", "SilverOre",
        "DiamondOre", "SpaceQuartz", "UraniumOre", "PlasmaOre", "BananiumOre", "BluespaceOre",
        "Coal", "SaltOre",
    ];

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<MaterialStorageComponent, MachineDeconstructedEvent>(OnDeconstructed);
        SubscribeLocalEvent<MaterialStorageComponent, DestructionEventArgs>(OnDestroyed); // Mono
        SubscribeLocalEvent<MaterialStorageComponent, PriceCalculationEvent>(OnPriceCalculation); // Frontier

        SubscribeAllEvent<EjectMaterialMessage>(OnEjectMessage);
        SubscribeLocalEvent<PostGridSplitEvent>(OnGridSplit);
    }

    private void OnDeconstructed(EntityUid uid, MaterialStorageComponent component, MachineDeconstructedEvent args)
    {
        if (!component.DropOnDeconstruct)
            return;

        QueueMaterialSpill((uid, component));
    }

    // Mono
    private void OnDestroyed(Entity<MaterialStorageComponent> ent, ref DestructionEventArgs args)
    {
        if (!ent.Comp.DropOnDestroy)
            return;

        QueueMaterialSpill(ent);
    }

    // Start Frontier: add value of contents to appraisal price
    private void OnPriceCalculation(EntityUid uid, MaterialStorageComponent component, ref PriceCalculationEvent ev)
        => ev.Price = AddLocalMaterialValue(component, ev.Price);

    // Keep the existing accumulation order for sale prices. Network clients do not own the silo's stock.
    internal double AddLocalMaterialValue(MaterialStorageComponent component, double price)
    {
        foreach (var (materialProto, amount) in component.Storage)
        {
            if (!_prototypeManager.TryIndex<MaterialPrototype>(materialProto, out var material))
            {
                Log.Error("Failed to index material prototype " + materialProto);
                continue;
            }
            price += material.Price * amount;
        }

        return price;
    }
    // End Frontier: add value of contents to appraisal price

    private void OnEjectMessage(EjectMaterialMessage msg, EntitySessionEventArgs args)
    {
        if (args.SenderSession.AttachedEntity is not { } player)
            return;

        var uid = GetEntity(msg.Entity);

        if (!TryComp<MaterialStorageComponent>(uid, out var component))
            return;

        if (!Exists(uid))
            return;

        if (!_actionBlocker.CanInteract(player, uid))
            return;

        if (!component.CanEjectStoredMaterials || !_prototypeManager.TryIndex<MaterialPrototype>(msg.Material, out var material))
            return;

        var volume = 0;

        if (material.StackEntity != null)
        {
            if (!_prototypeManager.Index<EntityPrototype>(material.StackEntity).TryGetComponent<PhysicalCompositionComponent>(out var composition, EntityManager.ComponentFactory))
                return;

            var volumePerSheet = composition.MaterialComposition.FirstOrDefault(kvp => kvp.Key == msg.Material).Value;
            var sheetsToExtract = Math.Min(msg.SheetsToExtract, _stackSystem.GetMaxCount(material.StackEntity));

            volume = sheetsToExtract * volumePerSheet;
        }

        if (volume <= 0 || !TryChangeMaterialAmount(uid, msg.Material, -volume))
            return;

        // Frontier
        // If we made it this far, turn off the magnet before spawning materials
        if (TryComp<MaterialStorageMagnetPickupComponent>(uid, out var magnet))
        {
            magnet.MagnetEnabled = false;
        }
        // end Frontier

        var mats = SpawnMultipleFromMaterial(volume, material, Transform(uid).Coordinates, out _);
        foreach (var mat in mats.Where(mat => !TerminatingOrDeleted(mat)))
        {
            _stackSystem.TryMergeToContacts(mat);
        }
    }

    // A fragment is salvage, not a new worldgen encounter. Do not copy the
    // parent's generation markers, quotas, ownership or orbital tracking.
    private void OnGridSplit(ref PostGridSplitEvent args)
    {
        if (IsMiningGrid(args.OldGrid, includeDebris: true))
            EnsureComp<MiningFragmentComponent>(args.Grid);
    }

    public override bool IsOnSalePallet(EntityUid grid, EntityUid item, TransformComponent xform)
    {
        if (!TryComp<MapGridComponent>(grid, out var mapGrid))
            return false;

        foreach (var anchored in _spillMap.GetAnchoredEntities(grid, mapGrid, _lookup.GetWorldAABB(item, xform)))
        {
            if (TryComp<CargoPalletComponent>(anchored, out var pallet) && (pallet.PalletType & BuySellType.Sell) != 0)
                return true;
        }

        return false;
    }

    // Only the expedition ground itself qualifies, never a visiting grid on that map.
    protected override bool IsMiningGrid(EntityUid grid, bool includeDebris)
    {
        if (!HasComp<WorldgenAsteroidComponent>(grid) && !HasComp<SpaceChromiteAsteroidComponent>(grid) &&
            !(includeDebris && (HasComp<WorldgenWreckComponent>(grid) || HasComp<SpaceBlueWreckComponent>(grid) ||
                               HasComp<SpaceScrapPileComponent>(grid) || HasComp<MiningFragmentComponent>(grid) ||
                               (HasComp<ExpeditionGroundComponent>(grid) && HasComp<MapComponent>(grid)))))
            return false;

        // A generated grid can later be claimed or incorporated into a station.
        if (HasComp<StationMemberComponent>(grid) ||
            TryComp<ClaimableGridComponent>(grid, out var claim) && claim.Claimed ||
            HasComp<ShipOwnershipComponent>(grid) || HasComp<ShuttleDeedComponent>(grid) ||
            HasComp<ParkingShuttleComponent>(grid) || HasComp<RecoveryShipOwnerComponent>(grid))
            return false;

        // All free grids, including raw asteroids, have ShuttleComponent.
        return !includeDebris || !(HasComp<ShipGridLockComponent>(grid) ||
            HasComp<PilotedShuttleComponent>(grid) || HasComp<FTLComponent>(grid) ||
            HasComp<ParkingStagingSnapshotComponent>(grid) || HasComp<RecoveryShipIdentityComponent>(grid) ||
            TryComp<JointComponent>(grid, out var joints) && joints.JointCount > 0);
    }

    private void UpdateOreMagnetSummaries()
    {
        var now = _gameTiming.CurTime;
        var query = EntityQueryEnumerator<OreMagnetSummaryComponent>();
        while (query.MoveNext(out var silo, out var summary))
        {
            if (now < summary.ShowAt)
                continue;

            var items = new List<(int Order, string? Name, long Count)>(summary.Counts.Count);
            foreach (var ((stack, item), count) in summary.Counts)
            {
                var name = stack is { } id ? Loc.GetString(_prototypeManager.Index(id).Name) : item;
                var order = Array.IndexOf(OreSummaryOrder, stack?.Id);
                items.Add((order < 0 ? int.MaxValue : order, name, count));
            }

            items.Sort(static (a, b) => a.Order != b.Order
                ? a.Order.CompareTo(b.Order)
                : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
            var message = new StringBuilder();
            for (var i = 0; i < items.Count; i++)
            {
                if (i > 0)
                    message.Append(i % 2 == 0 ? "\n" : "  ·  ");
                message.Append(items[i].Name).Append(" × ").Append(items[i].Count);
            }

            RemComp(silo, summary);
            _popup.PopupEntity(message.ToString(), silo, PopupType.Summary);
        }
    }

    public override bool TryInsertMaterialEntity(EntityUid user,
        EntityUid toInsert,
        EntityUid receiver,
        MaterialStorageComponent? storage = null,
        MaterialComponent? material = null,
        PhysicalCompositionComponent? composition = null,
        bool fromOreMagnet = false)
    {
        if (!Resolve(receiver, ref storage) || !Resolve(toInsert, ref material, ref composition, false))
            return false;
        if (TryComp<ApcPowerReceiverComponent>(receiver, out var power) && !power.Powered)
            return false;
        if (!base.TryInsertMaterialEntity(user, toInsert, receiver, storage, material, composition, fromOreMagnet))
            return false;
        _audio.PlayPvs(storage.InsertingSound, receiver);
        TryComp<StackComponent>(toInsert, out var stack);
        var count = stack?.Count ?? 1;
        if (fromOreMagnet)
        {
            // Count units across stack sizes and magnets. Only a successful transfer extends the deadline.
            var summary = EnsureComp<OreMagnetSummaryComponent>(receiver);
            var key = (stack?.StackTypeId, stack == null ? Name(toInsert) : null);
            summary.Counts[key] = summary.Counts.GetValueOrDefault(key) + count;
            summary.ShowAt = _gameTiming.CurTime + OreSummaryDelay;
        }
        else
        {
            _popup.PopupEntity(Loc.GetString("machine-insert-item",
                    ("user", user),
                    ("machine", receiver),
                    ("item", toInsert)),
                receiver);
        }
        if (user != receiver) // Goobstation - for automation to not spam popups
            _popup.PopupEntity(Loc.GetString("machine-insert-item", ("user", user), ("machine", receiver),
                ("item", toInsert)), receiver);
        //QueueDel(toInsert); // Frontier

        // Logging
        _adminLogger.Add(LogType.Action,
            LogImpact.Low,
            $"{ToPrettyString(user):player} inserted {count} {ToPrettyString(toInsert):inserted} into {ToPrettyString(receiver):receiver}");
        Del(toInsert); // Frontier: delete immediately, don't queue
        return true;
    }

    // Frontier: partial stack insertion
    public override bool TryInsertMaxPossibleMaterialEntity(EntityUid user,
        EntityUid toInsert,
        EntityUid receiver,
        out bool empty,
        MaterialStorageComponent? storage = null,
        MaterialComponent? material = null,
        PhysicalCompositionComponent? composition = null)
    {
        empty = false;
        if (!Resolve(receiver, ref storage) || !Resolve(toInsert, ref material, ref composition, false))
            return false;
        if (TryComp<ApcPowerReceiverComponent>(receiver, out var power) && !power.Powered)
            return false;
        // Cache old count
        var initialCount = TryComp<StackComponent>(toInsert, out var stack) ? stack.Count : 1;
        if (!base.TryInsertMaxPossibleMaterialEntity(user, toInsert, receiver, out empty, storage, material, composition))
            return false;
        _audio.PlayPvs(storage.InsertingSound, receiver);
        _popup.PopupEntity(Loc.GetString("machine-insert-item", ("user", user), ("machine", receiver),
            ("item", toInsert)), receiver);

        // Logging
        var newCount = stack?.Count ?? 0;
        _adminLogger.Add(LogType.Action, LogImpact.Low,
            $"{ToPrettyString(user):player} inserted {initialCount - newCount} item(s) from {ToPrettyString(toInsert):inserted} into {ToPrettyString(receiver):receiver}");
        if (empty)
            Del(toInsert);
        return true;
    }
    // End Frontier: partial stack insertion

    /// <summary>
    ///     Spawn an amount of a material in stack entities.
    ///     Note the 'amount' is material dependent.
    ///     1 biomass = 1 biomass in its stack,
    ///     but 100 plasma = 1 sheet of plasma, etc.
    /// </summary>
    public List<EntityUid> SpawnMultipleFromMaterial(int amount, string material, EntityCoordinates coordinates)
    {
        return SpawnMultipleFromMaterial(amount, material, coordinates, out _);
    }

    /// <summary>
    ///     Spawn an amount of a material in stack entities.
    ///     Note the 'amount' is material dependent.
    ///     1 biomass = 1 biomass in its stack,
    ///     but 100 plasma = 1 sheet of plasma, etc.
    /// </summary>
    public List<EntityUid> SpawnMultipleFromMaterial(int amount, string material, EntityCoordinates coordinates, out int overflowMaterial)
    {
        overflowMaterial = 0;
        if (!_prototypeManager.TryIndex<MaterialPrototype>(material, out var stackType))
        {
            Log.Error("Failed to index material prototype " + material);
            return new List<EntityUid>();
        }

        return SpawnMultipleFromMaterial(amount, stackType, coordinates, out overflowMaterial);
    }

    /// <summary>
    ///     Spawn an amount of a material in stack entities.
    ///     Note the 'amount' is material dependent.
    ///     1 biomass = 1 biomass in its stack,
    ///     but 100 plasma = 1 sheet of plasma, etc.
    /// </summary>
    [PublicAPI]
    public List<EntityUid> SpawnMultipleFromMaterial(int amount, MaterialPrototype materialProto, EntityCoordinates coordinates)
    {
        return SpawnMultipleFromMaterial(amount, materialProto, coordinates, out _);
    }

    /// <summary>
    ///     Spawn an amount of a material in stack entities.
    ///     Note the 'amount' is material dependent.
    ///     1 biomass = 1 biomass in its stack,
    ///     but 100 plasma = 1 sheet of plasma, etc.
    /// </summary>
    public List<EntityUid> SpawnMultipleFromMaterial(int amount, MaterialPrototype materialProto, EntityCoordinates coordinates, out int overflowMaterial)
    {
        var count = GetMaterialUnits(amount, materialProto, out overflowMaterial);
        if (count == 0 || materialProto.StackEntity is not { } prototype)
            return new List<EntityUid>();

        return _stackSystem.SpawnMultiple(prototype, count, coordinates);
    }

    // Keep the existing zero overflow for materials without a physical output.
    internal int GetMaterialUnits(int amount, MaterialPrototype material, out int overflow)
    {
        overflow = 0;
        if (amount <= 0 || !TryGetMaterialPerSheet(material, out var perUnit))
            return 0;

        overflow = amount % perUnit;
        return amount / perUnit;
    }

    private bool TryGetMaterialPerSheet(MaterialPrototype material, out int volume)
    {
        volume = 0;
        return material.StackEntity is { } stack
               && _prototypeManager.Index(stack).TryComp<PhysicalCompositionComponent>(out var composition, EntityManager.ComponentFactory)
               && composition.MaterialComposition.TryGetValue(material.ID, out volume)
               && volume > 0;
    }

    /// <summary>
    /// Eject a material out of this storage. The internal counts are updated.
    /// Material that cannot be ejected stays in storage. (e.g. only have 50 but a sheet needs 100).
    /// </summary>
    /// <param name="entity">The entity with storage to eject from.</param>
    /// <param name="material">The material prototype to eject.</param>
    /// <param name="maxAmount">The maximum amount to eject. If not given, as much as possible is ejected.</param>
    /// <param name="coordinates">The position where to spawn the created sheets. If not given, they're spawned next to the entity.</param>
    /// <param name="component">The storage component on <paramref name="entity"/>. Resolved automatically if not given.</param>
    /// <returns>The stack entities that were spawned.</returns>
    public List<EntityUid> EjectMaterial(
        EntityUid entity,
        string material,
        int? maxAmount = null,
        EntityCoordinates? coordinates = null,
        MaterialStorageComponent? component = null)
    {
        if (!Resolve(entity, ref component))
            return new List<EntityUid>();

        coordinates ??= Transform(entity).Coordinates;

        var amount = GetMaterialAmount(entity, material, component);
        if (maxAmount != null)
            amount = Math.Min(maxAmount.Value, amount);

        var spawned = SpawnMultipleFromMaterial(amount, material, coordinates.Value, out var overflow);

        TryChangeMaterialAmount(entity, material, -(amount - overflow), component);
        return spawned;
    }

    /// <summary>
    /// Eject all material stored in an entity, with the same mechanics as <see cref="EjectMaterial"/>.
    /// </summary>
    /// <param name="entity">The entity with storage to eject from.</param>
    /// <param name="coordinates">The position where to spawn the created sheets. If not given, they're spawned next to the entity.</param>
    /// <param name="component">The storage component on <paramref name="entity"/>. Resolved automatically if not given.</param>
    /// <returns>The stack entities that were spawned.</returns>
    public List<EntityUid> EjectAllMaterial(
        EntityUid entity,
        EntityCoordinates? coordinates = null,
        MaterialStorageComponent? component = null)
    {
        if (!Resolve(entity, ref component))
            return new List<EntityUid>();

        coordinates ??= Transform(entity).Coordinates;

        var allSpawned = new List<EntityUid>();
        foreach (var material in component.Storage.Keys.ToArray())
        {
            var spawned = EjectMaterial(entity, material, null, coordinates, component);
            allSpawned.AddRange(spawned);
        }

        return allSpawned;
    }
}
