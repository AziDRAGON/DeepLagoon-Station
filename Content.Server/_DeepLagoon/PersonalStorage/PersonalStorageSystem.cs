using System.Linq;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.CrashRecovery;
using Content.Server._NF.Bank;
using Content.Server.Database;
using Content.Server.GameTicking;
using Content.Server.Popups;
using Content.Shared._DeepLagoon.PersonalStorage;
using Content.Shared.GameTicking;
using Content.Shared.Interaction;
using Content.Shared.Interaction.Events;
using Robust.Server.GameObjects;
using Robust.Shared.Configuration;
using Robust.Shared.Containers;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using StorageClock = System.Diagnostics.Stopwatch;

namespace Content.Server._DeepLagoon.PersonalStorage;

/// <summary>Shared physical access points; all state and authorization are keyed by the acting account.</summary>
public sealed partial class PersonalStorageSystem : EntitySystem
{
    private const float TransporterRange = 10f;

    [Dependency] private IServerDbManager _db = default!;
    [Dependency] private CrashRecoverySystem _recovery = default!;
    [Dependency] private UserInterfaceSystem _ui = default!;
    [Dependency] private SharedInteractionSystem _interaction = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedContainerSystem _containers = default!;
    [Dependency] private MapSystem _maps = default!;
    [Dependency] private MapLoaderSystem _loader = default!;
    [Dependency] private PopupSystem _popup = default!;
    [Dependency] private BankSystem _bank = default!;
    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private IDependencyCollection _dependencies = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private ITileDefinitionManager _tiles = default!;
    private readonly HashSet<Guid> _busy = new();
    private readonly Dictionary<Guid, Guid> _expandTokens = new();
    private readonly HashSet<(EntityUid, EntityUid)> _reading = new();
    private readonly Dictionary<(EntityUid, EntityUid), (string Search, int Page, string Filter)> _views = new();
    private readonly Dictionary<Guid, Queue<Guid>> _withdrawQueues = new();
    private readonly Dictionary<Guid, Work> _work = new();
    private readonly HashSet<EntityUid> _reserved = new();
    private Guid? _activeLoadUser;
    private bool _cleanupNeeded = true;
    private Task<bool>? _cleanupTask;
    private TimeSpan _cleanupRetry;
    private sealed record Context(EntityUid Console, EntityUid Actor, ICommonSession Session, int Profile, int Slot, string Scope, Guid Run)
    {
        public Guid User => Session.UserId.UserId;
        public bool RequiresNearbyTerminal { get; init; }
        public bool Magnet { get; init; }
    }
    private sealed class Work(Context context, Guid request)
    {
        public readonly Context Context = context;
        public readonly Guid Request = request;
        public IEnumerator<bool> Steps = default!;
        public Task? Waiting;
        public EntityUid? Source, Staging, StagingGrid;
        public EntityCoordinates Original;
        public EntityUid? OriginalContainerOwner;
        public string? OriginalContainerId;
        public readonly List<EntityUid> Graph = new();
        public readonly HashSet<EntityUid> Reservations = new();
        public bool Committed, Released, IsDeposit, SourceHeld, CancelRequested;
        public int InvalidatedEntities;
        public bool FactionEquipmentRemoved;
        public TimeSpan RetryAt;
        public Guid ClaimedItem;
        public RecoveryExternal? Delivery;
        public bool BridgeAccepted;
        public IEnumerator<bool>? Cleanup;
#if DEEPLAGOON_ENGINE_INCREMENTAL_ENTITY_LOAD
        public MapLoaderSystem.IncrementalEntityLoad? Load;
#endif
    }

    // A deposit reserves its source before the multi-tick graph walk attaches markers.
    internal bool IsReserved(EntityUid uid)
        => _reserved.Contains(uid) || HasComp<PersonalStorageReservedComponent>(uid);

    public bool Available => _recovery.ExternalDeliveriesReady
#if !DEEPLAGOON_ENGINE_INCREMENTAL_ENTITY_LOAD
        && false
#endif
        ;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<PersonalStorageTerminalComponent, BoundUIOpenedEvent>((uid, component, ev) => _ = Publish(uid, ev.Actor));
        SubscribeLocalEvent<PersonalStorageTerminalComponent, BoundUIClosedEvent>((uid, component, ev) => _views.Remove((uid, ev.Actor)));
        SubscribeLocalEvent<PersonalStorageTerminalComponent, PersonalStorageAction>(OnAction);
        SubscribeLocalEvent<PersonalStorageTerminalComponent, InteractUsingEvent>(OnDepositUsing,
            before: new[] { typeof(Content.Shared.Storage.EntitySystems.SharedStorageSystem) });
        SubscribeLocalEvent<PersonalStorageTransporterComponent, AfterInteractEvent>(OnTransport);
        InitializePurchasesAndVouchers();
        InitializeUpgrades();
        SubscribeLocalEvent<PersonalStorageMechStateComponent, ComponentStartup>(OnMechStateStartup);
        SubscribeLocalEvent<PersonalStorageReservedComponent, GettingInteractedWithAttemptEvent>(
            (Entity<PersonalStorageReservedComponent> entity, ref GettingInteractedWithAttemptEvent ev) => ev.Cancelled = true);
        SubscribeLocalEvent<PersonalStorageReservedComponent, GettingUsedAttemptEvent>(
            (uid, component, ev) => ev.Cancel());
        SubscribeLocalEvent<PersonalStorageReservedComponent, BoundUserInterfaceMessageAttempt>(
            (Entity<PersonalStorageReservedComponent> entity, ref BoundUserInterfaceMessageAttempt ev) => ev.Cancel());
        SubscribeLocalEvent<RoundRestartCleanupEvent>(_ =>
        {
            _expandTokens.Clear(); _issuedVouchers.Clear(); _voucherRetryAfter.Clear();
            _views.Clear(); _withdrawQueues.Clear();
            _cleanupNeeded = true;
            // Let an in-flight transaction acknowledge its actual outcome before choosing cleanup.
            foreach (var work in _work.Values) work.CancelRequested = true;
        });
    }

    private Context? GetContext(EntityUid console, EntityUid actor, bool requireTerminal = true)
    {
        if (TryComp<ActorComponent>(actor, out var attached))
        {
            // A present bank marker is authoritative even when an old recovery marker differs.
            if (HasComp<BankCharacterComponent>(actor) && !_recovery.TryRegisterBankBody(actor, attached.PlayerSession.UserId.UserId))
                return null;
        }
        if (!Available || TerminatingOrDeleted(console) || TerminatingOrDeleted(actor) ||
            requireTerminal && !HasComp<PersonalStorageTerminalComponent>(console) ||
            !TryComp<ActorComponent>(actor, out var session) || !_interaction.InRangeUnobstructed(actor, console) ||
            !TryComp<RecoveryBodyComponent>(actor, out var body) || body.User != session.PlayerSession.UserId.UserId)
            return null;
        if (TryComp<PersonalStorageTerminalComponent>(console, out var terminal) &&
            terminal.StorageOwner != Guid.Empty && terminal.StorageOwner != body.User) return null;
        if (TryComp<PersonalStorageTransporterComponent>(console, out var transporter) &&
            transporter.StorageOwner != Guid.Empty && transporter.StorageOwner != body.User) return null;
        return new(console, actor, session.PlayerSession, body.Profile, body.Slot,
            _cfg.GetCVar(RecoveryCVars.Scope), _recovery.RunIdentity);
    }

    private bool StillValid(Context context) => Available && _recovery.RunIdentity == context.Run &&
        context.Session.AttachedEntity == context.Actor && !TerminatingOrDeleted(context.Actor) &&
        !TerminatingOrDeleted(context.Console) &&
        (context.Magnet ? IsOwnedTerminal(context.Console, context.User) : _interaction.InRangeUnobstructed(context.Actor, context.Console)) &&
        (!TryComp<PersonalStorageTerminalComponent>(context.Console, out var terminal) ||
            terminal.StorageOwner == Guid.Empty || terminal.StorageOwner == context.User);

    private bool HasNearbyTerminal(EntityUid transporter)
    {
        if (TerminatingOrDeleted(transporter) || !TryComp<PersonalStorageTransporterComponent>(transporter, out var device)) return false;
        // Map coordinates include grid movement and rotation, including access across different grids.
        var position = _transform.GetMapCoordinates(transporter);
        if (position.MapId == MapId.Nullspace) return false;
        var query = EntityQueryEnumerator<PersonalStorageTerminalComponent, TransformComponent, MetaDataComponent>();
        while (query.MoveNext(out var uid, out var terminal, out var transform, out var metadata))
        {
            if (device.Link == Guid.Empty && terminal.Link != Guid.Empty) continue;
            if (device.Link != Guid.Empty && (terminal.Link != device.Link || terminal.StorageOwner != device.StorageOwner)) continue;
            if (TerminatingOrDeleted(uid) || metadata.EntityPaused || _containers.IsEntityOrParentInContainer(uid)) continue;
            var terminalPosition = _transform.GetMapCoordinates(transform);
            if (terminalPosition.MapId == position.MapId &&
                (terminalPosition.Position - position.Position).LengthSquared() <= TransporterRange * TransporterRange)
                return true;
        }
        return false;
    }

    private void RequireTransporterAccess(Context context)
    {
        if (context.RequiresNearbyTerminal && (!StillValid(context) || !HasNearbyTerminal(context.Console)))
            throw new InvalidOperationException("storage_transporter_out_of_range");
    }

    private async Task Publish(EntityUid console, EntityUid actor, string message = "", int page = -1)
    {
        if (!_reading.Add((console, actor))) return;
        try
        {
            if (!_ui.IsUiOpen(console, PersonalStorageUiKey.Key, actor)) return;
            var state = new PersonalStorageUpdate { Message = message };
            if (GetContext(console, actor) is { } context)
            {
                var account = await _db.GetPersonalStorageAsync(context.Scope, context.Run, context.User);
                if (!StillValid(context)) return;
                if (!_expandTokens.TryGetValue(context.User, out var token)) _expandTokens[context.User] = token = Guid.NewGuid();
                state.Available = true; state.Capacity = account.Capacity; state.Count = account.Catalog.Length;
                state.MagnetAvailable = IsOwnedTerminal(console, context.User);
                state.MagnetEnabled = state.MagnetAvailable && Comp<PersonalStorageTerminalComponent>(console).MagnetEnabled;
                state.Busy = _busy.Contains(context.User); state.ExpandToken = token;
                var view = _views.GetValueOrDefault((console, actor));
                var filtered = account.Catalog.Where(i => (string.IsNullOrEmpty(view.Search) ||
                    i.Name.Contains(view.Search, StringComparison.OrdinalIgnoreCase)) &&
                    (string.IsNullOrEmpty(view.Filter) || view.Filter == "all" || StorageCategory(i.Prototype) == view.Filter)).ToArray();
                state.Matches = filtered.Length;
                state.Pages = Math.Max(1, (state.Matches + 49) / 50); state.Page = Math.Clamp(page < 0 ? view.Page : page, 0, state.Pages - 1);
                state.Items = filtered.Skip(state.Page * 50).Take(50).Select(i =>
                    new PersonalStorageItemView(i.Id, i.Prototype, i.Name, i.Quantity, i.State != "stored",
                        i.Contents?.Select(c => new PersonalStorageContentView(c.Prototype, c.Name, c.Quantity)).ToArray())).ToList();
            }
            else state.Message = "dl-storage-unavailable";
            if (_ui.IsUiOpen(console, PersonalStorageUiKey.Key, actor))
                _ui.ServerSendUiMessage(console, PersonalStorageUiKey.Key, state, actor);
        }
        catch (Exception error) { Log.Error($"Personal storage UI failed: {error}"); }
        finally { _reading.Remove((console, actor)); }
    }

    private async void OnAction(EntityUid uid, PersonalStorageTerminalComponent component, PersonalStorageAction args)
    {
        if (GetContext(uid, args.Actor) is not { } context || !_ui.IsUiOpen(uid, PersonalStorageUiKey.Key, args.Actor)) return;
        if (args.Action == "refresh")
        {
            var filter = args.Filter is "container" or "gear" or "material" or "equipment" ? args.Filter : "all";
            _views[(uid, args.Actor)] = ((args.Search ?? "")[..Math.Min(args.Search?.Length ?? 0, 100)], Math.Max(0, args.Page), filter);
            await Publish(uid, args.Actor, page: args.Page); return;
        }
        if (args.Action == "magnet" && IsOwnedTerminal(uid, context.User))
        {
            component.MagnetEnabled = !component.MagnetEnabled;
            component.NextMagnet = _timing.RealTime + TimeSpan.FromSeconds(5);
            await Publish(uid, args.Actor); return;
        }
        if (_busy.Contains(context.User)) { await Publish(uid, args.Actor, "dl-storage-busy"); return; }
        if (args.Action == "withdraw")
        {
            if (args.Item == Guid.Empty || args.Request == Guid.Empty) return;
            Start(context, args.Request, work => Withdraw(work, args.Item));
            return;
        }
        if (args.Action == "withdrawSelected")
        {
            if (_work.Count >= 8) { await Publish(uid, args.Actor, "dl-storage-busy"); return; }
            var ids = args.Items.Where(id => id != Guid.Empty).Distinct().Take(50).ToArray();
            if (ids.Length == 0) return;
            _withdrawQueues[context.User] = new Queue<Guid>(ids.Skip(1));
            Start(context, Guid.NewGuid(), work => Withdraw(work, ids[0]));
            return;
        }
        if (args.Action != "expand" || args.Request == Guid.Empty || _expandTokens.GetValueOrDefault(context.User) != args.Request) return;
        _busy.Add(context.User);
        var message = "dl-storage-expanded";
        try
        {
            await _db.ExpandPersonalStorageAsync(context.Scope, context.Run, context.User, args.Request);
            _expandTokens.Remove(context.User);
        }
        catch (InsufficientLagoonCoinsException) { message = "dl-storage-insufficient-coins"; }
        catch (Exception error) { message = "dl-storage-error"; Log.Error($"Storage expansion failed: {error}"); }
        finally { _busy.Remove(context.User); }
        await Publish(uid, args.Actor, message);
    }

    private void OnDepositUsing(EntityUid uid, PersonalStorageTerminalComponent component, InteractUsingEvent args)
    {
        if (args.Handled || HasComp<PersonalStorageUpgradeComponent>(args.Used) || GetContext(uid, args.User) is not { } context) return;
        args.Handled = true;
        Start(context, Guid.NewGuid(), work => Deposit(work, args.Used));
    }

    private void OnTransport(EntityUid uid, PersonalStorageTransporterComponent component, AfterInteractEvent args)
    {
        if (args.Handled || !args.CanReach || args.Target is not { } target ||
            GetContext(uid, args.User, requireTerminal: false) is not { } context ||
            !_interaction.InRangeUnobstructed(args.User, target)) return;
        args.Handled = true;
        if (!HasNearbyTerminal(uid))
        {
            Notice(context, "dl-storage-transporter-out-of-range");
            return;
        }
        Start(context with { RequiresNearbyTerminal = true }, Guid.NewGuid(), work => Deposit(work, target));
    }

    private void Start(Context context, Guid request, Func<Work, IEnumerable<bool>> steps)
    {
        if (_work.Count >= 8 || !_busy.Add(context.User)) { Notice(context, "dl-storage-busy"); return; }
        var work = new Work(context, request); work.Steps = steps(work).GetEnumerator();
        _work.Add(context.User, work); Notice(context, "dl-storage-working");
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        UpdatePurchaseNotes();
        UpdateStorageCleanup();
        UpdateMagnets();
        var started = StorageClock.GetTimestamp();
        foreach (var work in _work.Values.ToArray())
        {
            if (work.RetryAt > _timing.RealTime) continue;
            if (work.Waiting is { IsCompleted: false }) continue;
            for (var step = 0; step < 16 && StorageClock.GetElapsedTime(started).TotalMilliseconds < 1; step++)
            {
                try
                {
                    if (work.Cleanup != null)
                    {
                        if (work.Cleanup.MoveNext()) continue;
                        Finish(work); break;
                    }
                    if (work.Steps.MoveNext())
                    {
                        if (work.Waiting is { IsCompleted: false }) break;
#if DEEPLAGOON_ENGINE_INCREMENTAL_ENTITY_LOAD
                        if (work.Load is { Completed: false, Phase: Robust.Shared.EntitySerialization.GridLoadPhase.Read }) break;
#endif
                        continue;
                    }
                    var message = work.FactionEquipmentRemoved ? "dl-storage-faction-equipment-expired"
                        : work.InvalidatedEntities > 0 ? "dl-storage-srd-invalidated" : "dl-storage-done";
                    Notice(work.Context, message);
                    work.Cleanup = Retire(work).GetEnumerator();
                }
                catch (Exception error)
                {
                    _withdrawQueues.Remove(work.Context.User);
                    if (work.Context.Magnet && TryComp<PersonalStorageTerminalComponent>(work.Context.Console, out var magnet))
                    {
                        if (error is InvalidOperationException { Message: "storage_full" }) magnet.MagnetEnabled = false;
                        if (work.Source is { } rejected)
                        {
                            if (magnet.MagnetRejected.Count >= 128) magnet.MagnetRejected.Clear();
                            magnet.MagnetRejected[rejected] = _timing.RealTime + TimeSpan.FromMinutes(1);
                        }
                    }
                    var cleanupFailed = work.Cleanup != null;
                    work.Cleanup?.Dispose();
                    if (error is InvalidOperationException business && business.Message.StartsWith("storage_"))
                        Log.Debug($"Storage operation {work.Request} rejected: {business.Message}");
                    else Log.Error($"Storage operation {work.Request} failed (committed={work.Committed}): {error}");
                    Notice(work.Context, error is InvalidOperationException && error.Message.StartsWith("storage_")
                        ? "dl-" + error.Message.Replace('_', '-') : "dl-storage-error");
                    work.Cleanup = Retire(work).GetEnumerator();
                    work.RetryAt = cleanupFailed ? _timing.RealTime + TimeSpan.FromSeconds(2) : default;
                    break;
                }
            }
        }
    }

    private void Notice(Context context, string key)
    {
        if (TerminatingOrDeleted(context.Actor)) return;
        if (!context.Magnet) _popup.PopupEntity(Loc.GetString(key), context.Actor, context.Actor);
        if (!TerminatingOrDeleted(context.Console)) _ = Publish(context.Console, context.Actor, key);
    }

    private void Finish(Work work)
    {
        work.Steps.Dispose(); work.Cleanup?.Dispose();
        foreach (var uid in work.Reservations) _reserved.Remove(uid);
        if (_activeLoadUser == work.Context.User) _activeLoadUser = null;
        _work.Remove(work.Context.User); _busy.Remove(work.Context.User);
        if (_withdrawQueues.TryGetValue(work.Context.User, out var queue))
        {
            if (queue.TryDequeue(out var next) && StillValid(work.Context) &&
                _ui.IsUiOpen(work.Context.Console, PersonalStorageUiKey.Key, work.Context.Actor))
                Start(work.Context, Guid.NewGuid(), itemWork => Withdraw(itemWork, next));
            else _withdrawQueues.Remove(work.Context.User);
        }
        _ = Publish(work.Context.Console, work.Context.Actor);
    }

    private void UpdateStorageCleanup()
    {
        if (_cleanupTask is { IsCompleted: true } completed)
        {
            _cleanupTask = null;
            try { _cleanupNeeded = completed.GetAwaiter().GetResult(); _cleanupRetry = _timing.RealTime + TimeSpan.FromSeconds(.1); }
            catch (Exception error) { Log.Warning($"Storage cleanup retained its durable cursor: {error.Message}"); _cleanupRetry = _timing.RealTime + TimeSpan.FromSeconds(5); }
        }
        if (_cleanupNeeded && _cleanupTask == null && Available && _timing.RealTime >= _cleanupRetry)
            _cleanupTask = _db.CleanupPersonalStorageAsync(_cfg.GetCVar(RecoveryCVars.Scope));
    }
}
