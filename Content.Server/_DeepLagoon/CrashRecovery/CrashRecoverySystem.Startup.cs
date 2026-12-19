using System.Linq;
using System.Threading.Tasks;
using Content.Server.Chat.Managers;
using Content.Server._DeepLagoon.Apartments;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Server.Database;
using Content.Shared._DeepLagoon.Apartments;
using Robust.Server.Player;
using Robust.Shared.Prototypes;

namespace Content.Server._DeepLagoon.CrashRecovery;

public sealed partial class CrashRecoverySystem
{
    [Dependency] private IPrototypeManager _prototypeManager = default!;
    [Dependency] private IPlayerManager _recoveryPlayers = default!;
    [Dependency] private IChatManager _recoveryChat = default!;
    private readonly RecoveryStartupGate _startupGate = new();
    private bool _incidentsPrepared;
    private Task<Bundle[]>? _preparation;
    private RecoveryBoot? _preparationSource;
    private TimeSpan _prepareRetryAt, _nextReadyNotice;
    private bool _startupWaitNotified, _startupTimeoutNotified;
    private readonly HashSet<Guid> _readyNotified = new(), _parkingNotified = new();
    private Task<Dictionary<Guid, string[]>>? _parkingNamesRead;
    private Dictionary<Guid, string[]> _parkingNames = new();

    public bool CanStartRound()
    {
        if (Ready) return true;
        if (!_startupWaitNotified)
        {
            _startupWaitNotified = true;
            foreach (var session in _recoveryPlayers.Sessions)
                _recoveryChat.DispatchServerMessage(session, Loc.GetString("dl-recovery-lobby-preparing"));
        }
        if (!_startupGate.MayStart(Ready, _timing.RealTime)) return false;
        if (!_startupTimeoutNotified)
        {
            _startupTimeoutNotified = true;
            Log.Warning("Recovery preparation exceeded 60 seconds; starting the round with unissued entitlements retained.");
            foreach (var session in _recoveryPlayers.Sessions)
                _recoveryChat.DispatchServerMessage(session, Loc.GetString("dl-recovery-lobby-deferred"));
        }
        return true;
    }

    /// <summary>Do not acknowledge or spawn compensation while apartment entry can sequester its gear.</summary>
    public bool CanDeliverCompensation(EntityUid body) => _enabled && CanPublishDelivery(body);

    public bool CanPublishDelivery(EntityUid body) => !TerminatingOrDeleted(body) &&
        !HasComp<ApartmentResidentComponent>(body) && !HasComp<ApartmentTripPendingComponent>(body) &&
        !HasComp<Content.Server._DeepLagoon.Apartments.ApartmentHubComponent>(Transform(body).GridUid);

    private void ResetStartup()
    {
        _startupGate.Reset();
        _manualSources.Clear();
        _manualBusy.Clear();
        _incidentsPrepared = false;
        // Outstanding workers own detached input and their own SQLite connections. Ignore old-run results.
        if (_preparation != null) ObservePreparation(_preparation);
        _preparation = null;
        _preparationSource = null;
        _prepareRetryAt = _nextReadyNotice = TimeSpan.Zero;
        _startupWaitNotified = _startupTimeoutNotified = false;
        _readyNotified.Clear(); _parkingNotified.Clear(); _parkingNames.Clear();
        if (_parkingNamesRead != null) ObservePreparation(_parkingNamesRead);
        _parkingNamesRead = null;
    }

    private static void ObservePreparation(Task task) => _ = task.ContinueWith(
        completed => { _ = completed.Exception; }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);

    private void StartIncidentPreparation(RecoveryBoot boot)
    {
        // Manual shuttle compensation uses crash evidence independently of automatic equipment insurance.
        EntityManager.System<ParkingSystem>().RegisterShuttleCompensationCrashes(boot.CrashedRuns ?? [], boot.CrashedShips ?? []);
        _parkingNamesRead = EntityManager.System<ParkingSystem>().ReadStoredShipNamesAsync();
        if (boot.Incidents.Length == 0) { _incidentsPrepared = true; return; }
        _preparationSource = boot;
        BeginIncidentWorker();
    }

    private void BeginIncidentWorker()
    {
        var boot = _preparationSource!;
        // Resolve entity systems/stores on the simulation thread. Workers touch detached data only.
        var parking = EntityManager.System<ParkingSystem>().ReadRecoveryIdentitiesAsync();
        var apartments = EntityManager.System<ApartmentSystem>().ReadRecoveryIdentitiesAsync();
        _preparation = Task.Run(async () =>
        {
            await Task.WhenAll(parking, apartments);
            var persisted = await parking;
            persisted.UnionWith(await apartments);
            return BuildIncidentBundles(boot, persisted);
        });
    }

    private void PollIncidentPreparation()
    {
        if (_preparation is { IsCompleted: true } prepared)
        {
            _preparation = null;
            if (prepared.IsCompletedSuccessfully)
            {
                var entries = prepared.GetAwaiter().GetResult();
                var latest = (_preparationSource?.CrashedRuns ?? []).Select(r => r.Round)
                    .Concat(entries.Where(b => !b.Incident.TransactionsOnly).Select(b => b.Incident.Run.Round)).DefaultIfEmpty().Max();
                foreach (var bundle in entries)
                {
                    if (!bundle.Incident.TransactionsOnly)
                    {
                        if (bundle.Incident.Run.Round == latest && latest > 0 && !IsReservedRound(_scope, latest))
                            _manualSources.Add(bundle);
                        continue;
                    }
                    _bundles.Add(bundle);
                    _restore.Enqueue(bundle);
                }
                _preparationSource = null;
                _incidentsPrepared = true;
                Log.Info($"Recovery incident index prepared; profiles={_restore.Count}.");
            }
            else
            {
                Log.Warning($"Recovery preparation deferred without consuming entitlements: {prepared.Exception?.GetBaseException().Message}");
                _prepareRetryAt = _timing.RealTime + TimeSpan.FromSeconds(5);
            }
        }
        if (_open && _preparation == null && _preparationSource != null && _timing.RealTime >= _prepareRetryAt)
            BeginIncidentWorker();
    }

    private void NotifyPreparedPlayers()
    {
        if (_timing.RealTime < _nextReadyNotice) return;
        _nextReadyNotice = _timing.RealTime + TimeSpan.FromSeconds(1);
        if (_parkingNamesRead is { IsCompleted: true } names)
        {
            _parkingNamesRead = null;
            if (names.IsCompletedSuccessfully) _parkingNames = names.GetAwaiter().GetResult();
            else Log.Warning($"Parking readiness notification deferred: {names.Exception?.GetBaseException().Message}");
        }
        foreach (var session in _recoveryPlayers.Sessions)
        {
            var user = session.UserId.UserId;
            if (!_parkingNotified.Contains(user) && _parkingNames.TryGetValue(user, out var ships))
            {
                _recoveryChat.DispatchServerMessage(session, Loc.GetString("dl-recovery-parking-ready", ("ships", string.Join(", ", ships))));
                _parkingNotified.Add(user);
            }
            if (_readyNotified.Contains(user)) continue;
            var owned = _bundles.Where(bundle => bundle.Manual == null && bundle.User == user).ToArray();
            if (owned.Length == 0 || owned.Any(bundle => !bundle.Prepared)) continue;
            _recoveryChat.DispatchServerMessage(session, Loc.GetString("dl-recovery-items-ready"));
            _readyNotified.Add(user);
        }
    }
}

/// <summary>Use real elapsed time: a paused or empty lobby must not restart this deadline.</summary>
public sealed class RecoveryStartupGate
{
    private TimeSpan? _started;
    public bool MayStart(bool ready, TimeSpan now)
    {
        if (ready) return true;
        _started ??= now;
        return now - _started >= TimeSpan.FromSeconds(60);
    }
    public void Reset() => _started = null;
}
