using Content.Shared._DeepLagoon.LostFound;
using Content.Server._DeepLagoon.Performance;
using Content.Server.DeviceNetwork.Systems;
using Content.Shared.DeviceNetwork.Components;
using Content.Shared.GameTicking;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Mind.Components;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Server._DeepLagoon.LostFound;

public sealed record LostFoundEntry(Guid Id, string Name, string Prototype, int Count,
    TimeSpan? Remaining, TimeSpan Reserved, string Area);

/// <summary>
/// Round-local, off-world storage. All deadlines use one monotonically advancing
/// service clock so a broken or missing terminal suspends every record at once.
/// </summary>
public sealed partial class LostFoundStorageSystem : EntitySystem
{
    [Dependency] private IGameTiming _clock = default!;
    [Dependency] private LostFoundTerminalSystem _terminal = default!;
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private StagedMapDeletionSystem _retirement = default!;
    [Dependency] private DeviceNetworkSystem _devices = default!;

    private static readonly TimeSpan Reservation = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    private sealed record Stored(Snapshot Data, string Area, EntityUid? Mind, TimeSpan At);
    private readonly Dictionary<Guid, Stored> _stored = new();
    private readonly Dictionary<NetUserId, Dictionary<Guid, Stored>> _shuttleStored = new();
    private readonly SortedSet<(TimeSpan Due, Guid Id)> _expiry = new();
    private TimeSpan _last, _uptime;
    private bool _online, _busy;
    public int Collected { get; private set; }
    public int Returned { get; private set; }
    public int Expired { get; private set; }

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<RoundRestartCleanupEvent>(_ => Reset());
    }

    private void Reset()
    {
        ResetCollection();
        _stored.Clear();
        _shuttleStored.Clear();
        _expiry.Clear();
        Collected = Returned = Expired = 0;
        _last = _uptime = TimeSpan.Zero;
        _online = false;
    }

    public override void Update(float frameTime)
    {
        if (_stored.Count > 0) Advance(_clock.RealTime);
        UpdateCollection();
    }

    internal void Advance(TimeSpan now)
    {
        if (_busy || now < _last) return;
        var available = _terminal.IsAvailable();
        if (available && _online) _uptime += now - _last;
        _online = available;
        _last = now;
        while (_expiry.Count > 0 && _expiry.Min.Due <= _uptime)
        {
            var next = _expiry.Min;
            _expiry.Remove(next);
            if (_stored.Remove(next.Id)) Expired++;
        }
    }

    // Synchronous seeding for round-trip tests. The bot uses BeginCollection so
    // neither snapshot preparation nor the probe can monopolize a simulation tick.
    internal bool TryStore(EntityUid terminal, EntityUid item, EntityUid? mind, string area)
    {
        if (_busy || IsCollecting || !CanCapture(terminal, item, out var graph)) return false;
        Advance(_clock.RealTime);
        _busy = true;
        try
        {
            Snapshot? data = null;
            foreach (var _ in CaptureSteps(item, graph, value => data = value)) { }
            var probe = Restore(data!);
            Del(probe);
            return CanCapture(terminal, item, out var current) && graph.SetEquals(current) &&
                   Commit(item, mind, area, data!);
        }
        catch (Exception ex)
        {
            Log.Debug($"Lost property rejected {item}: {ex.Message}");
            return false;
        }
        finally
        {
            _busy = false;
        }
    }

    private bool CanCapture(EntityUid terminal, EntityUid item, out HashSet<EntityUid> graph, EntityUid? sourceGrid = null)
    {
        graph = [];
        return _terminal.IsOperational(terminal) && Inspect(item, out graph) &&
               Transform(item).GridUid == (sourceGrid ?? Transform(terminal).GridUid) &&
               !_retirement.IsItemRetirementProtected(item);
    }

    // Only called while _busy blocks all reads and claims. Reserve the record before
    // deletion, rolling it back if the live copy could not be retired.
    private bool Commit(EntityUid item, EntityUid? mind, string area, Snapshot data, NetUserId? shuttleOwner = null)
    {
        var id = Guid.NewGuid();
        var due = (_uptime + Lifetime, id);
        var stored = _stored;
        if (shuttleOwner is { } owner && !_shuttleStored.TryGetValue(owner, out stored))
            _shuttleStored.Add(owner, stored = new());
        stored.Add(id, new Stored(data, area, mind, _uptime));
        try
        {
            if (shuttleOwner == null)
                _expiry.Add(due);
            Del(item);
        }
        finally
        {
            if (!TerminatingOrDeleted(item))
            {
                stored.Remove(id);
                _expiry.Remove(due);
            }
        }
        if (!stored.ContainsKey(id)) return false;
        Collected++;
        return true;
    }

    private TimeSpan Reserved(Stored entry) =>
        entry.Mind != null && _uptime < entry.At + Reservation ? entry.At + Reservation - _uptime : TimeSpan.Zero;

    private bool Visible(Stored entry, EntityUid user) =>
        Reserved(entry) == TimeSpan.Zero ||
        entry.Mind is { } mind && CompOrNull<MindContainerComponent>(user)?.Mind == mind;

    private Dictionary<Guid, Stored>? ItemsFor(EntityUid user, LostFoundTab tab) => tab switch
    {
        LostFoundTab.Outpost => _stored,
        LostFoundTab.Shuttle when TryComp<ActorComponent>(user, out var actor) =>
            _shuttleStored.GetValueOrDefault(actor.PlayerSession.UserId),
        _ => null,
    };

    public IReadOnlyList<LostFoundEntry> Available(EntityUid terminal, EntityUid user, LostFoundTab tab = LostFoundTab.Outpost)
    {
        Advance(_clock.RealTime);
        if (_busy || !_terminal.IsOperational(terminal) || TerminatingOrDeleted(user) || ItemsFor(user, tab) is not { } stored)
            return [];
        var result = new List<LostFoundEntry>();
        foreach (var (id, entry) in stored)
        {
            if (!Visible(entry, user)) continue;
            var root = entry.Data.Root;
            result.Add(new LostFoundEntry(id, root.Name, root.Prototype!, root.Count,
                tab == LostFoundTab.Outpost ? entry.At + Lifetime - _uptime : null, Reserved(entry), entry.Area));
        }
        return result;
    }

    public bool TryClaim(EntityUid terminal, EntityUid user, Guid id, out string message, LostFoundTab tab = LostFoundTab.Outpost)
    {
        Advance(_clock.RealTime);
        message = Loc.GetString("dl-lost-found-unavailable-item");
        if (_busy || !_terminal.IsOperational(terminal) || TerminatingOrDeleted(user) ||
            EntityManager.IsQueuedForDeletion(user) || ItemsFor(user, tab) is not { } stored ||
            !stored.TryGetValue(id, out var entry) || !Visible(entry, user))
            return false;

        message = Loc.GetString("dl-lost-found-free-hand");
        if (!_hands.TryGetEmptyHand(user, out var hand)) return false;

        // Component startup and pickup events are synchronous and can re-enter
        // this system. Never expose a second copy, even on a failed hand insert.
        _busy = true;
        EntityUid? staged = null;
        try
        {
            message = Loc.GetString("dl-lost-found-retry");
            var root = Restore(entry.Data);
            staged = root;
            if (!_terminal.IsOperational(terminal) || !ReferenceEquals(ItemsFor(user, tab), stored) || !Visible(entry, user) ||
                !_hands.TryPickup(user, root, hand, animate: false) || hand.HeldEntity != root)
                return false;

            staged = null;
            stored.Remove(id);
            if (tab == LostFoundTab.Outpost)
                _expiry.Remove((entry.At + Lifetime, id));
            Returned++;
            message = Loc.GetString("dl-lost-found-issued");
            if (TryComp<DeviceNetworkComponent>(root, out var device))
                _devices.RestoreDeviceConnection(root, device);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning($"Lost property claim {id}: {ex.Message}");
            return !stored.ContainsKey(id);
        }
        finally
        {
            if (staged is { } uid && !TerminatingOrDeleted(uid)) Del(uid);
            _busy = false;
        }
    }
}
