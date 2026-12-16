using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.Currency;
using Content.Server._NF.Bank;
using Content.Server._NF.Shipyard.Systems;
using Content.Server.Database;
using Content.Server.GameTicking;
using Content.Server.Preferences.Managers;
using Content.Server.Shuttles.Components;
using Content.Server.Shuttles.Events;
using Content.Server.Shuttles;
using Content.Server.Shuttles.Systems;
using Content.Server.Station.Systems;
using Content.Shared._DeepLagoon.ShuttleParking;
using Content.Shared._DeepLagoon.Apartments;
using Content.Shared.Station.Components;
using Content.Shared._Mono.Ships.Components;
using Content.Shared._Mono.Shipyard;
using Content.Shared._NF.Bank.Components;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared._NF.Shipyard.Prototypes;
using Content.Shared.Access.Components;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.GameTicking;
using Content.Shared.Follower;
using Content.Shared.Follower.Components;
using Content.Shared.Ghost;
using Content.Shared.Interaction;
using Content.Shared.Mind.Components;
using Content.Shared.Preferences;
using Robust.Server.GameObjects;
using Robust.Shared.Containers;
using Robust.Shared.ContentPack;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Network;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server._DeepLagoon.ShuttleParking;

/// <summary>Independent implementation; LuaCorp parking was consulted only as a behaviour reference.</summary>
public sealed partial class ParkingSystem : EntitySystem
{
    [Dependency] private UserInterfaceSystem _ui = default!;
    [Dependency] private ItemSlotsSystem _slots = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private MapSystem _map = default!;
    [Dependency] private DockingSystem _docking = default!;
    [Dependency] private ShuttleSystem _shuttles = default!;
    [Dependency] private StationSystem _stations = default!;
    [Dependency] private ShipyardSystem _shipyard = default!;
    [Dependency] private ShipOwnershipSystem _ownership = default!;
    [Dependency] private SharedPhysicsSystem _physics = default!;
    [Dependency] private SharedInteractionSystem _interaction = default!;
    [Dependency] private IPrototypeManager _prototypes = default!;
    [Dependency] private IResourceManager _resources = default!;
    [Dependency] private IServerDbManager _database = default!;
    [Dependency] private IServerPreferencesManager _preferences = default!;
    [Dependency] private LagoonCoinSystem _coins = default!;
    [Dependency] private BankSystem _bank = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private FollowerSystem _follower = default!;
    [Dependency] private GameTicker _ticker = default!;
    private ParkingStore _store = default!;
    public bool ContainsRecoveryIdentity(Guid identity) => _store != null && _store.ContainsRecoveryIdentity(identity);
    public Task<HashSet<Guid>> ReadRecoveryIdentitiesAsync() => _store.ReadRecoveryIdentitiesAsync();
    public Task<Dictionary<Guid, string[]>> ReadStoredShipNamesAsync() => _store.ReadStoredShipNamesAsync();
    private readonly HashSet<Guid> _busy = [];
    private readonly Dictionary<EntityUid, HashSet<EntityUid>> _viewers = [];
    private readonly Dictionary<EntityUid, EntityUid> _parkingMaps = [];
    private readonly Dictionary<Guid, Review> _reviews = [];
    private readonly Dictionary<Guid, EntityUid> _activeShips = [];
    private readonly Dictionary<EntityUid, TimeSpan> _refreshAfter = [];
    private EntityUid? _staging;
    // A new process or round cannot reuse a previous shift's monotonic return deadlines.
    private Guid _shift = Guid.NewGuid();
    private sealed record Context(EntityUid Console, EntityUid Actor, EntityUid Card, ICommonSession Session, int Character);
    private sealed record Review(Guid Token, Guid Slot, EntityUid Grid, string Hash, TimeSpan Expires);

    public override void Initialize()
    {
        base.Initialize();
        _store = new ParkingStore(_resources.UserData.RootDir is { } root ? Path.Combine(root, "shuttle-parking.db") : ":memory:");
        InitializeFreeParkingRecovery();
        InitializeShuttleCompensation();
        SubscribeLocalEvent<PrototypesReloadedEventArgs>(_ => _previewDockCatalog = null);
        SubscribeLocalEvent<ParkingConsoleComponent, ComponentInit>((uid, comp, _) => _slots.AddItemSlot(uid, ParkingConsoleComponent.IdSlot, comp.Card));
        SubscribeLocalEvent<ParkingConsoleComponent, ComponentRemove>((uid, comp, _) => _slots.RemoveItemSlot(uid, comp.Card));
        SubscribeLocalEvent<ParkingConsoleComponent, BoundUIOpenedEvent>(OnOpen);
        SubscribeLocalEvent<ParkingConsoleComponent, BoundUIClosedEvent>(OnClose);
        SubscribeLocalEvent<ParkingConsoleComponent, ParkingAction>(OnAction);
        SubscribeLocalEvent<ParkingConsoleComponent, ParkingRepairAction>(OnRepairAction);
        Subs.CVar(_configuration, ShuttleParkingCVars.RepairEnabled, enabled =>
        {
            if (!enabled) _repairQuotes.Clear();
            foreach (var console in _viewers.Keys.ToArray()) RefreshViewers(console);
        });
        SubscribeLocalEvent<Content.Shared._Mono.ShipRepair.Components.ShipRepairDataComponent, Content.Shared._Mono.ShipRepair.ShipRepairSnapshotCreatedEvent>(
            (Entity<Content.Shared._Mono.ShipRepair.Components.ShipRepairDataComponent> ent, ref Content.Shared._Mono.ShipRepair.ShipRepairSnapshotCreatedEvent _) => CaptureRepairProvenance(ent.Owner));
        SubscribeLocalEvent<ParkingConsoleComponent, EntInsertedIntoContainerMessage>((uid, _, _) => RefreshViewers(uid));
        SubscribeLocalEvent<ParkingConsoleComponent, EntRemovedFromContainerMessage>((uid, _, _) => RefreshViewers(uid));
        SubscribeLocalEvent<ShipyardShuttlePurchaseEvent>(OnPurchased);
        SubscribeLocalEvent<UndockEvent>(OnAutoParkingUndock);
        SubscribeLocalEvent<PlayerAttachedEvent>(OnAutoParkingPlayerAttached);
        _players.PlayerStatusChanged += OnAutoParkingPlayerStatus;
        SubscribeLocalEvent<ParkingShuttleComponent, EntityTerminatingEvent>((Entity<ParkingShuttleComponent> entity, ref EntityTerminatingEvent ev) =>
        {
            if (_activeShips.TryGetValue(entity.Comp.Identity, out var active) && active == entity.Owner) _activeShips.Remove(entity.Comp.Identity);
        });
        SubscribeLocalEvent<RoundRestartCleanupEvent>(_ =>
        {
            _store.ResetCompensationReservations();
            StopStoredRestoration();
            StopStoredPreviews();
            DrainSaveWork();
            StopStoredVoucherSales();
            StopFreeParking();
            _shift = Guid.NewGuid();
            _freeParkingCrashRevisions.Clear();
            _parkingMaps.Clear();
            _viewers.Clear();
            _storageRecallRequests.Clear();
            _reviews.Clear();
            _activeShips.Clear();
            _refreshAfter.Clear();
            _stockParkingHulls.Clear();
            ClearAutoParking();
            _staging = null;
        });
    }
    public override void Shutdown()
    {
        StopStoredRestoration();
        StopStoredPreviews();
        DrainSaveWork(publishWorld: false);
        StopStoredVoucherSales();
        StopFreeParking();
        _players.PlayerStatusChanged -= OnAutoParkingPlayerStatus;
        _store.Dispose();
        base.Shutdown();
    }
    private IEnumerable<EntityUid> Descendants(EntityUid root, Func<EntityUid, bool>? skipSubtree = null)
    {
        var pending = new Stack<EntityUid>(); pending.Push(root);
        while (pending.TryPop(out var entity))
        {
            if (entity != root && skipSubtree?.Invoke(entity) == true)
                continue;
            yield return entity;
            var children = Transform(entity).ChildEnumerator;
            while (children.MoveNext(out var child)) pending.Push(child);
        }
    }
    private void OnPurchased(ShipyardShuttlePurchaseEvent ev)
    {
        EntityManager.System<Content.Server._DeepLagoon.CrashRecovery.CrashRecoverySystem>().RegisterOwnedShip(ev.Shuttle, ev.Purchaser);
        if (TryComp<Content.Server._DeepLagoon.PersonalStorage.RecoveryShipIdentityComponent>(ev.Shuttle, out var compensation)
            && compensation.InFlight && compensation.SetupComplete) return;
        if (!TryComp<ActorComponent>(ev.Purchaser, out var actor) || !TryComp<VesselComponent>(ev.Shuttle, out var vessel)
            || !_prototypes.TryIndex(vessel.VesselId, out var prototype)) return;
        RegisterPurchasedShip(ev.Shuttle, actor.PlayerSession.UserId.UserId,
            TryComp<Content.Server._DeepLagoon.Economy.PurchasedCapitalComponent>(ev.Shuttle, out var capital) && capital.Paid > 0 ? capital.Paid : prototype.Price,
            prototype.ID, Name(ev.Purchaser));
        var purchased = Comp<ParkingShuttleComponent>(ev.Shuttle);
        purchased.PurchasedWithVoucher |= ev.PurchasedWithVoucher || IsVoucherPurchasedShuttle(ev.Shuttle);
        purchased.OriginFaction = GetParkingOriginFaction(ev.Purchaser);
        if (_bank.TryGetCharacter(actor.PlayerSession, out _, out _, out var slot))
        {
            Comp<ParkingShuttleComponent>(ev.Shuttle).ParkingCharacter = slot;
            if (TryComp<Content.Server._NF.Bank.BankCharacterComponent>(ev.Purchaser, out var character))
                Comp<ParkingShuttleComponent>(ev.Shuttle).ParkingProfile = character.Profile;
        }
        EntityManager.System<Content.Server._DeepLagoon.PersonalStorage.CrashShipRecoverySystem>().Register(ev.Shuttle, ev.Purchaser);
    }
    public void RegisterPurchasedShip(EntityUid grid, Guid owner, int price, string vessel, string ownerName)
    {
        var data = EnsureComp<ParkingShuttleComponent>(grid);
        data.PurchasedWithVoucher |= IsVoucherPurchasedShuttle(grid);
        data.Identity = Guid.NewGuid(); data.OwnerAccount = owner; data.OriginalPrice = price; data.Vessel = vessel; data.OwnerName = ownerName;
        data.OriginalItems.Clear();
        data.EquipmentBaselineRecorded = true;
        data.OriginalShieldPrototype = Descendants(grid)
            .Where(HasComp<Content.Shared._Crescent.ShipShields.ShipShieldEmitterComponent>)
            .OrderByDescending(entity => Comp<Content.Shared._Crescent.ShipShields.ShipShieldEmitterComponent>(entity).DamageLimit)
            .Select(entity => Prototype(entity)?.ID).FirstOrDefault();
        foreach (var entity in Descendants(grid))
        {
            if (!IsSnapshotEntity(entity))
                continue;

            var original = EnsureComp<ParkingOriginalComponent>(entity);
            original.Shuttle = data.Identity; original.Identity = Guid.NewGuid();
            original.BaselinePrototype = Prototype(entity)?.ID;
            data.OriginalItems[original.Identity] = entity;
        }
        _activeShips[data.Identity] = grid;
        CaptureRepairProvenance(grid);
    }
    private Context? GetContext(EntityUid console, EntityUid actor)
    {
        if (!Exists(console) || !Exists(actor) || !TryComp<ActorComponent>(actor, out var session)
            || !TryComp<ParkingConsoleComponent>(console, out var comp) || comp.Card.Item is not { } card
            || TryComp<Content.Server.Power.Components.ApcPowerReceiverComponent>(console, out var power) && !power.Powered
            || !HasComp<IdCardComponent>(card)
            || !_interaction.InRangeUnobstructed(actor, console) || !_bank.TryGetCharacter(session.PlayerSession, out _, out _, out var slot)) return null;
        return new(console, actor, card, session.PlayerSession, slot);
    }
    private EntityUid? OwnedShip(Context context)
    {
        if (!TryComp<ShuttleDeedComponent>(context.Card, out var deed) || deed.ShuttleUid is not { } grid || !Exists(grid)
            || !HasComp<MapGridComponent>(grid) || !HasComp<ShuttleComponent>(grid)) return null;
        return ResolveOwnedShip(grid, context.Session.UserId, Name(context.Actor)) != null ? grid : null;
    }

    private ParkingShuttleComponent? ResolveOwnedShip(EntityUid grid, NetUserId owner, string ownerName)
    {
        if (TryComp<ParkingShuttleComponent>(grid, out var ship))
            return ship.OwnerAccount == owner.UserId && _activeShips.GetValueOrDefault(ship.Identity) == grid ? ship : null;

        // Legacy ships have no trustworthy original-item provenance.
        if (!TryComp<ShipOwnershipComponent>(grid, out var ownership) || ownership.OwnerUserId != owner
            || !TryComp<VesselComponent>(grid, out var vessel) || !_prototypes.TryIndex(vessel.VesselId, out var prototype)) return null;
        ship = EnsureComp<ParkingShuttleComponent>(grid);
        ship.Identity = Guid.NewGuid(); ship.OwnerAccount = owner.UserId; ship.OriginalPrice = prototype.Price;
        ship.Vessel = prototype.ID; ship.OwnerName = ownerName;
        _activeShips[ship.Identity] = grid;
        return ship;
    }
    private void OnOpen(EntityUid uid, ParkingConsoleComponent comp, BoundUIOpenedEvent ev)
    {
        if (!_viewers.TryGetValue(uid, out var viewers)) _viewers[uid] = viewers = [];
        viewers.Add(ev.Actor); _ = OpenParkingResident(uid, ev.Actor);
    }
    private void OnClose(EntityUid uid, ParkingConsoleComponent comp, BoundUIClosedEvent ev)
    {
        if (_viewers.TryGetValue(uid, out var viewers)) viewers.Remove(ev.Actor);
        _storageRecallRequests.Remove((uid, ev.Actor));
    }
    private async void RefreshViewers(EntityUid console)
    {
        if (!_viewers.TryGetValue(console, out var viewers)) return;
        foreach (var actor in viewers.ToArray()) await OpenParkingResident(console, actor);
    }
    private async Task Publish(EntityUid console, EntityUid actor, string message = "")
    {
        try { await PublishState(console, actor, message); }
        catch (Exception e) { Log.Error($"Parking interface failed for {actor}: {e}"); }
    }
    private async Task PublishState(EntityUid console, EntityUid actor, string message)
    {
        await WaitForSaveWriter();
        if (!Exists(actor) || !Exists(console) || !_viewers.TryGetValue(console, out var viewers) || !viewers.Contains(actor)) return;
        var context = GetContext(console, actor);
        var state = new ParkingUpdate { Message = message, RepairEnabled = _configuration.GetCVar(ShuttleParkingCVars.RepairEnabled) };
        if (context != null)
        {
            await PrepareParkingProfileRecovery(context);
            if (GetContext(console, actor)?.Card != context.Card) return;
            var user = context.Session.UserId.UserId;
            state.IdPresent = true; state.User = Name(actor) + " · " + context.Session.Name; state.Busy = _busy.Contains(user);
            state.BuyToken = Guid.NewGuid();
            if (TryComp<BankAccountComponent>(actor, out var bank)) state.Credits = bank.Balance;
            if (OwnedShip(context) is { } grid)
            {
                state.HasShip = true; state.ShipName = Name(grid); state.OwnerName = Comp<ParkingShuttleComponent>(grid).OwnerName;
                state.Category = GetCategory(grid); state.Parked = Comp<ParkingShuttleComponent>(grid).Parked;
                if (state.Parked) state.ParkingSnapshot = FreeParkingStatus(grid);
                if (state.Parked)
                    state.RecallMap = BuildRecallMap(console, grid);
                if (state.RepairEnabled)
                {
                    state.Repair = BuildRepairView(grid, user);
                    if (state.Message.Length == 0) state.Message = state.Repair.Message;
                }
            }
            else if (RecoverableParking(context) is { } recovered)
            {
                state.HasShip = true; state.Parked = true; state.RecoveredParking = true;
                state.ParkingSnapshot = "Сохранён"; state.ShipName = recovered.Name; state.OwnerName = recovered.OwnerName;
                state.Category = recovered.Category;
            }
            var now = _timing.RealTime;
            foreach (var slot in _store.SlotSummaries(user))
            {
                var freeReturn = slot.Phase == "stored" ? slot.Ship?.FreeReturnDeadline(_shift) : null;
                var price = slot.Ship == null || freeReturn.HasValue ? 0
                    : slot.Phase == "redeeming" ? slot.RedemptionPrice : ParkingRules.RedemptionPrice(slot.Ship.OriginalPrice);
                var fullPrice = slot.Ship is { UpgradesPreserved: true } ship
                    ? ParkingRules.RedemptionPrice(ship.OriginalPrice, preserveUpgrades: true) : 0;
                if (_store.CompensationSlot(user, slot.Id) != null) fullPrice = 0;
                var wait = freeReturn is { } deadline ? Math.Max(0, (int)Math.Ceiling((deadline - now).TotalSeconds)) : 0;
                state.Places.Add(new(slot.Id, slot.Category, slot.Ship?.Name ?? "", slot.Ship?.OwnerName ?? "", slot.Ship?.Category ?? -1,
                    price, slot.Phase == "redeeming", slot.Paid, wait, fullPrice, slot.Ship?.UpgradesPreserved ?? false, slot.PreserveUpgrades));
            }
            if (!await PublishStorageRecallMap(context, state)) return;
            if (GetContext(console, actor)?.Card != context.Card) return;
            state.Docks = AvailableDocks(console);
            if (_reviews.TryGetValue(user, out var review) && review.Expires > _timing.RealTime && Exists(review.Grid))
            {
                state.ReviewToken = review.Token; state.ReviewSlot = review.Slot;
                state.Excluded = ExclusionPreview(review.Grid);
            }
            try { state.Coins = await _database.GetLagoonCoinsAsync(context.Session.UserId); }
            catch (Exception e) { Log.Warning($"Parking balance unavailable: {Content.Server._DeepLagoon.Diagnostics.ExceptionDiagnostics.Describe(e)}"); }
            if (GetContext(console, actor)?.Card != context.Card) return;
        }
        else
        {
            _storageRecallRequests.Remove((console, actor));
            if (message.Length == 0) state.Message = "Вставьте свою ID-карту для управления парковкой.";
        }
        if (Exists(console) && Exists(actor) && _viewers.TryGetValue(console, out viewers) && viewers.Contains(actor))
            _ui.ServerSendUiMessage(console, ParkingUiKey.Key, state, actor);
    }
    private async void OnAction(EntityUid uid, ParkingConsoleComponent comp, ParkingAction ev)
    {
        if (ev.Action is "refresh" or "redeemPreview")
        {
            if (_refreshAfter.TryGetValue(ev.Actor, out var after) && after > _timing.RealTime) return;
            _refreshAfter[ev.Actor] = _timing.RealTime + TimeSpan.FromSeconds(1);
            if (ev.Action == "refresh") { await OpenParkingResident(uid, ev.Actor); return; }
        }
        if (_settlingRoundEndParking || _ticker.RunLevel == GameRunLevel.PostRound)
            return;
        var context = GetContext(uid, ev.Actor);
        if (context == null) { await Publish(uid, ev.Actor, "Нужна ваша ID-карта и доступ к консоли."); return; }
        var user = context.Session.UserId.UserId;
        if (!_busy.Add(user)) return;
        // Invalidate the preview before the first await. A concurrent UI refresh must
        // not load another disposable copy while this ship is being restored.
        if (ev.Action == "redeem")
            foreach (var key in _storageRecallRequests.Where(entry => entry.Value.Owner == user).Select(entry => entry.Key).ToArray())
                _storageRecallRequests.Remove(key);
        var shift = _shift;
        var message = "";
        try
        {
            // Reserve the action before yielding to a background writer. Otherwise
            // a click can remain untracked and another request can overtake it.
            await WaitForSaveWriter();
            var current = GetContext(uid, ev.Actor);
            if (shift != _shift || _settlingRoundEndParking || _ticker.RunLevel == GameRunLevel.PostRound || current?.Card != context.Card ||
                current.Character != context.Character || current.Session.UserId != context.Session.UserId)
                throw new InvalidOperationException("Доступ к парковке изменился.");
            await PrepareParkingProfileRecovery(context);
            if (shift != _shift || _settlingRoundEndParking || _ticker.RunLevel == GameRunLevel.PostRound)
                throw new OperationCanceledException("Parking lifecycle ended.");
            if (GetContext(uid, ev.Actor)?.Card != context.Card) throw new InvalidOperationException("Доступ к парковке изменился.");
            if (OwnedShip(context) is { } repairGrid && IsShipyardRepairing(repairGrid))
                throw new InvalidOperationException("Дождитесь завершения ремонта шаттла.");
            if (ev.Action is "park" or "recall" or "preview" or "save" && OwnedShip(context) is { } accessed)
                ValidateParkingOrigin(context.Actor, Comp<ParkingShuttleComponent>(accessed));
            switch (ev.Action)
            {
                case "park":
                    var parkingGrid = OwnedShip(context) ?? throw new InvalidOperationException("На карте нет вашего шаттла.");
                    RememberFreeParkingCard(parkingGrid, context.Card);
                    Park(uid, parkingGrid, context.Character); message = "Шаттл заморожен на бесплатной парковке."; break;
                case "recall":
                    await RecallParked(context, ev.Dock); message = "Шаттл возвращён бесплатно."; break;
                case "preview": PrepareReview(context, ev.Slot); message = "Проверьте список исключаемых предметов. Существа на борту будут высажены у стыковочного порта."; break;
                case "redeemPreview":
                    SelectStorageRecall(context, ev.Slot); break;
                case "save":
                    if (OwnedShip(context) is { } saving) await CancelFreeParkingSnapshot(saving);
                    if (shift != _shift || _settlingRoundEndParking || _ticker.RunLevel == GameRunLevel.PostRound)
                        throw new OperationCanceledException("Parking lifecycle ended.");
                    var save = Save(context, ev.Slot, ev.Token);
                    await Publish(uid, ev.Actor, "Сохраняем шаттл. Дождитесь завершения операции.");
                    message = await save; break;
                case "cancel": _reviews.Remove(user); break;
                case "buy":
                    var purchase = _store.BeginPurchase(user, ev.Token, ev.Category);
                    if (!purchase.Completed)
                    {
                        try { await _coins.Spend(context.Session.UserId, purchase.Cost, $"parking:{user:N}:{purchase.Id:N}", "Место хранения шаттла"); }
                        catch (InsufficientLagoonCoinsException) { _store.CancelPurchase(user, purchase.Id); throw; }
                        await WaitForSaveWriter();
                        _store.GrantPurchase(user, purchase);
                    }
                    message = "Место долгосрочного хранения приобретено."; break;
                case "redeem":
                    var redemption = Redeem(context, ev.Slot, ev.Dock, ev.PreserveUpgrades);
                    await Publish(uid, ev.Actor, "Восстанавливаем шаттл. Дождитесь завершения операции.");
                    await redemption;
                    message = "Шаттл выдан. Управление привязано к вашей ID-карте."; break;
            }
        }
        catch (InsufficientLagoonCoinsException) { message = "Недостаточно Lagoon Coin."; }
        catch (Exception e)
        {
            Log.Error($"Parking operation {ev.Action} for {user} failed: {e}");
            message = e is InvalidOperationException or ArgumentException ? e.Message : "Операция не завершена. Попробуйте ещё раз; учтённая оплата повторно не списывается.";
        }
        finally
        {
            _busy.Remove(user);
            if (shift == _shift && !_settlingRoundEndParking && _ticker.RunLevel != GameRunLevel.PostRound &&
                OwnedShip(context) is { } remaining && Comp<ParkingShuttleComponent>(remaining).Parked)
                QueueFreeParkingSnapshot(remaining);
        }
        await Publish(uid, ev.Actor, message);
    }
    private void CheckEmpty(EntityUid grid)
    {
        var ghosts = new List<EntityUid>();
        foreach (var entity in Descendants(grid))
        {
            if (HasComp<GhostComponent>(entity))
            {
                ghosts.Add(entity);
                continue;
            }
            if (HasComp<ActorComponent>(entity)
                || (TryComp<MindContainerComponent>(entity, out var mind) && mind.Mind != null))
                throw new InvalidOperationException("На шаттле остался пассажир или живое существо: " + Name(entity));
        }
        CheckNotInFtl(grid);
        ReleaseGhosts(ghosts);
    }

    private void CheckNotInFtl(EntityUid grid)
    {
        if (HasComp<Content.Shared.Shuttles.Components.FTLComponent>(grid))
            throw new InvalidOperationException("Дождитесь окончания FTL-перехода.");
    }

    private void ReleaseGhosts(List<EntityUid> ghosts)
    {
        foreach (var entity in ghosts)
        {
            if (!Exists(entity) || !TryComp<TransformComponent>(entity, out var ghostTransform)) continue;
            if (ghostTransform.MapUid is not { } map) continue;
            var world = _transform.GetWorldPosition(entity);
            _containers.TryRemoveFromContainer(entity);
            if (TryComp<FollowerComponent>(entity, out var follower) && Exists(follower.Following))
                _follower.StopFollowingEntity(entity, follower.Following);
            _transform.SetCoordinates(entity, new EntityCoordinates(map, world));
        }
    }
    private EntityUid CheckDocked(EntityUid console, EntityUid grid)
    {
        if (Transform(console).GridUid == grid) throw new InvalidOperationException("Используйте консоль за пределами сохраняемого шаттла.");
        var station = _stations.GetOwningStation(console) ?? throw new InvalidOperationException("Консоль не принадлежит станции.");
        if (!ConnectedStationDocks(grid, station).Any())
            throw new InvalidOperationException("Сначала пристыкуйте шаттл к станции с этой консолью.");
        return station;
    }

    public void Park(EntityUid console, EntityUid grid, int character = -1)
    {
        var station = CheckDocked(console, grid);
        ParkShuttle(grid, station, character);
    }

    private void ParkShuttle(EntityUid grid, EntityUid station, int character)
    {
        CheckVoucherParkingAllowed(grid);
        var ship = Comp<ParkingShuttleComponent>(grid);
        if (ship.Parked) throw new InvalidOperationException("Шаттл уже припаркован.");
        CheckNotInFtl(grid);
        EvacuateParkingOccupants(grid, ConnectedStationDocks(grid, station));
        ReleaseGhosts(Descendants(grid).Where(HasComp<GhostComponent>).ToList());
        var map = _map.CreateMap(out var id); _map.SetPaused(id, true);
        EnsureComp<ApartmentIsolationComponent>(map);
        var previousCoordinates = Transform(grid).Coordinates;
        // Some shipyards keep expedition policy on the owning station. Capture it
        // while that association still exists; an isolated parked grid has no station.
        var expeditions = _salvage.GridExpeditionSettings(grid);
        try
        {
            _docking.UndockDocks(grid);
            if (_stations.GetOwningStation(grid) is { } formerStation)
            {
                ship.ReturnStation = formerStation;
                _stations.RemoveGridFromStation(formerStation, grid);
            }
            if (TryComp<PhysicsComponent>(grid, out var body))
            {
                _physics.SetLinearVelocity(grid, Vector2.Zero, body: body); _physics.SetAngularVelocity(grid, 0, body: body);
            }
            _transform.SetCoordinates(grid, new EntityCoordinates(map, Vector2.Zero));
            _salvage.RestoreGridExpeditions(grid, expeditions.Enabled, expeditions.Cooldown, expeditions.NextOffer);
            ship.ParkingCharacter = character;
            ship.Parked = true; _parkingMaps[grid] = map;
            QueueFreeParkingSnapshot(grid);
        }
        catch
        {
            if (Exists(grid) && Transform(grid).MapUid == map) _transform.SetCoordinates(grid, previousCoordinates);
            if (Exists(map)) Del(map);
            throw;
        }
    }
    private List<ParkingDock> AvailableDocks(EntityUid console)
    {
        var result = new List<ParkingDock>(); var station = _stations.GetOwningStation(console);
        if (station == null) return result;
        var query = EntityQueryEnumerator<DockingComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var dock, out _))
            if (dock.DockedWith == null && _stations.GetOwningStation(uid) == station)
                result.Add(new(GetNetEntity(uid), Name(uid) + " · " + GetNetEntity(uid)));
        return result;
    }
    private DockingConfig? SelectedDockConfig(EntityUid grid, EntityUid target, EntityUid dock,
        List<Entity<DockingComponent>>? shipDocks = null, HashSet<EntityUid>? obstructions = null)
    {
        if (!TryComp<DockingComponent>(dock, out var targetDock) || targetDock.DockedWith != null) return null;
        foreach (var candidate in shipDocks ?? _docking.GetDocks(grid))
            if (candidate.Comp.DockedWith == null && _docking.GetDockingConfig(grid, target, candidate.Owner,
                    candidate.Comp, dock, targetDock, preciseHull: true, obstructions: obstructions) is { } config)
                return config;
        return null;
    }
    private void Deliver(Context context, EntityUid grid, NetEntity? selected, bool legacyRecovery = false)
    {
        var ship = Comp<ParkingShuttleComponent>(grid);
        ValidateRecoveryDeliveryOrigin(context, ship, legacyRecovery);
        CheckVoucherParkingAllowed(grid);
        CheckParkingFleetLimit(ship.Vessel, ship.Identity);
        if (selected == null || !AvailableDocks(context.Console).Any(d => d.Entity == selected)) throw new InvalidOperationException("Выберите свободный шлюз этой станции.");
        var dock = GetEntity(selected.Value);
        var target = Transform(dock).GridUid ?? throw new InvalidOperationException("Шлюз недоступен.");
        var config = SelectedDockConfig(grid, target, dock) ?? throw new InvalidOperationException("Шаттл не помещается у выбранного шлюза.");
        _shuttles.FTLDock((grid, Transform(grid)), config);
        RemComp<ParkingStagingSnapshotComponent>(grid);
        ship.Parked = false;
        EntityManager.System<Content.Server._DeepLagoon.Cleanup.LooseItemCleanupSystem>().OnRecall(grid);
        ship.AutoParkingNoticePending = false;
        ship.ParkingCharacter = context.Character;
        if (ship.ReturnStation is { } former && Exists(former) && HasComp<StationDataComponent>(former))
            _stations.AddGridToStation(former, grid);
        else
            _shipyard.RegisterParkingStation(grid);
        _salvage.RestoreGridExpeditions(grid, ship.ExpeditionsEnabled);
        ship.ReturnStation = null;
        _ownership.RegisterShipOwnership(grid, context.Session);
        if (_parkingMaps.Remove(grid, out var parking) && Exists(parking)) Del(parking);
        if (AutoParkingDebugEnabled)
            Log.Info($"Shuttle {ToPrettyString(grid)} recalled through the parking console at {ToPrettyString(_stations.GetOwningStation(context.Console))}.");
    }
    private async Task RedeemStored(Context context, Guid slotId, NetEntity? dock, bool preserveUpgrades, Guid shift)
    {
        if (OwnedShip(context) != null) throw new InvalidOperationException("Сначала сохраните действующий шаттл с ID-карты.");
        // Reject an absent/occupied berth before reading and materializing the saved
        // ship. Exact hull clearance is still checked with the restored grid below.
        if (dock == null || !AvailableDocks(context.Console).Any(d => d.Entity == dock))
            throw new InvalidOperationException("Выберите свободный шлюз.");
        var user = context.Session.UserId.UserId;
        var original = (await _store.ReadPreviewAsync(user, slotId)).Ship!;
        if (shift != _shift || GetContext(context.Console, context.Actor)?.Card != context.Card)
            throw new InvalidOperationException("Доступ к парковке изменился.");
        var recovery = await PrepareStoredParkingRecovery(context, original);
        if (shift != _shift || GetContext(context.Console, context.Actor)?.Card != context.Card)
            throw new InvalidOperationException("Доступ к парковке изменился.");
        var stored = recovery.Ship;
        if (stored.PurchasedWithVoucher) throw new InvalidOperationException("Ваучерный шаттл недоступен для выдачи.");
        if (!recovery.Legacy) ValidateStoredParkingOrigin(context.Actor, stored);
        CheckParkingFleetLimit(stored.Vessel, stored.Identity);
        var slot = await _store.BeginRedeemAsync(user, slotId, context.Character, shift, _timing.RealTime, preserveUpgrades);
        if (shift != _shift || GetContext(context.Console, context.Actor)?.Card != context.Card)
            throw new InvalidOperationException("Доступ к парковке изменился.");
        var freeReturn = slot.Phase == "stored";
        var snapshot = slot.Ship!;
        var compensation = _store.CompensationSlot(user, slotId);
        var restoration = await RestoreStoredGrid(context, shift, snapshot,
            compensation == null && snapshot.UpgradesPreserved && (freeReturn || !slot.PreserveUpgrades));
        var grid = restoration.Grid!.Value;
        try
        {
            var restored = Comp<ParkingShuttleComponent>(grid);
            if (restored.ParkingProfile != recovery.SourceProfile)
                throw new InvalidDataException("Профиль снимка не совпадает с происхождением сохранения.");
            if (stored.OwnerProfile != recovery.SourceProfile)
            {
                restored.ParkingProfile = stored.OwnerProfile;
                restored.ParkingCharacter = context.Character;
                if (recovery.Legacy) restored.OriginFaction = stored.OriginFaction;
            }
            if (!recovery.Legacy) ValidateParkingOrigin(context.Actor, restored);
            CheckVoucherParkingAllowed(grid);
            if (restored.Identity != snapshot.Identity || restored.OwnerAccount != user || restored.OriginalPrice != snapshot.OriginalPrice)
                throw new InvalidDataException("Метаданные снимка не совпадают с сохранением.");
            CheckEmpty(grid);
            // Check berth before charging; check it again after the asynchronous bank transaction.
            if (dock == null || !AvailableDocks(context.Console).Any(d => d.Entity == dock)) throw new InvalidOperationException("Выберите свободный шлюз.");
            var dockUid = GetEntity(dock.Value);
            var target = Transform(dockUid).GridUid;
            if (target == null || SelectedDockConfig(grid, target.Value, dockUid) == null) throw new InvalidOperationException("Шаттл не помещается у выбранного шлюза.");
            if (!freeReturn && !slot.Paid)
            {
                if (HasComp<Content.Shared._Mono.Traits.Physical.IronmanComponent>(context.Actor)) throw new InvalidOperationException("Этот персонаж не может оплачивать выкуп.");
                var balance = await _database.PayParkingAsync(context.Session.UserId, context.Character, slot.RedemptionPrice, slot.Redemption);
                await WaitForSaveWriter();
                _store.MarkPaid(user, slotId);
                if (_preferences.TryGetCachedPreferences(context.Session.UserId, out var prefs) && prefs.Characters.TryGetValue(context.Character, out var character)
                    && character is HumanoidCharacterProfile profile)
                    await _preferences.SetProfile(context.Session.UserId, context.Character, profile.WithBankBalance(balance), persist: false);
                if (Exists(context.Actor)) _bank.SetConfirmedBankBalance(context.Actor, balance);
            }
            await WaitForSaveWriter();
            if (shift != _shift || _ticker.RunLevel == GameRunLevel.PostRound
                || GetContext(context.Console, context.Actor)?.Card != context.Card || OwnedShip(context) != null || !Exists(grid))
                throw new InvalidOperationException(freeReturn ? "Условия изменились. Повторите возврат шаттла."
                    : "Условия изменились. Оплата учтена; повторите выкуп тем же персонажем.");
            restored.OwnerName = Name(context.Actor);
            _shipyard.BindParkingDeed(grid, context.Card, snapshot.Name, restored.OwnerName);
            Deliver(context, grid, dock, recovery.Legacy);
            // Restore voucher restrictions in the same main-thread publication, not on a later timer tick.
            if (compensation?.Voucher == true)
            {
                restored.PurchasedWithVoucher = true;
                _shipyard.MarkParkingVoucher(grid, context.Card);
                EntityManager.System<Content.Server._DeepLagoon.PersonalStorage.CrashShipRecoverySystem>().Register(grid, context.Actor);
            }
            // Synchronous transition before the next game tick can expose the restored grid to clients.
            if (freeReturn)
                _store.CompleteFreeReturn(user, slotId, snapshot, shift, _timing.RealTime);
            else
                _store.CompleteRedeem(user, slotId);
            _activeShips[snapshot.Identity] = grid;
            EntityManager.System<Content.Server._DeepLagoon.Performance.StagedMapDeletionSystem>().Queue(restoration.Map);
        }
        catch
        {
            if (TryComp<ShuttleDeedComponent>(context.Card, out var deed) && deed.ShuttleUid == grid) RemComp<ShuttleDeedComponent>(context.Card);
            DiscardStoredRestoration(restoration);
            throw;
        }
    }
}
