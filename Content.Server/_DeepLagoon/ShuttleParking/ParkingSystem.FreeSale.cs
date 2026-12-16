using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.Performance;
using Robust.Shared.EntitySerialization;
using Robust.Shared.EntitySerialization.Systems;

namespace Content.Server._DeepLagoon.ShuttleParking;

public sealed partial class ParkingSystem
{
    private readonly Queue<FreeParkingSettlement> _freeSaleQueue = new();
    private readonly HashSet<(Guid Identity, Guid Revision)> _freeSaleQueued = new();
    private Task<FreeParkingSettlement[]>? _freeSaleIndex;
    private bool _freeSaleScanRequested = true;
    private TimeSpan _freeSaleRetry;
    private RecoveredParkingWork? _freeSale;

    private sealed class RecoveredParkingWork(FreeParkingSettlement settlement, Task<FreeParkingRead> read)
    {
        public readonly FreeParkingSnapshot Snapshot = settlement.Snapshot;
        public readonly FreeParkingDisposition Disposition = settlement.Disposition;
        public readonly Task<FreeParkingRead> Read = read;
        public EntityUid? Map;
        public MapLoaderSystem.IncrementalGridLoad? Load;
        public IEnumerator<bool>? Steps;
        public Task<bool>? DispositionUpdate;
        public Guid? Slot;
        public SavePlan? Plan;
        public int? Price;
        public Task? Commit;
    }

    public bool IsParkingValuationGrid(EntityUid grid) => _freeSale is { } sale &&
        (sale.Load?.Entities.Contains(grid) == true || sale.Map is { } map && Transform(grid).MapUid == map);

    private void RequestRecoveredParkingSaleScan() => _freeSaleScanRequested = true;

    /// <summary>
    /// Shares the free-parking ECS step budget: the caller runs no capture or recall alongside this work.
    /// File reads, parsing and the durable sale/payout transaction run off the simulation thread.
    /// </summary>
    private bool UpdateRecoveredParkingSales()
    {
        if (_freeSaleScanRequested && _freeSaleIndex == null && _timing.RealTime >= _freeSaleRetry)
        {
            _freeSaleScanRequested = false;
            _freeSaleIndex = _store.PendingFreeParkingSettlementsAsync();
        }
        if (_freeSaleIndex is { IsCompleted: true } index)
        {
            _freeSaleIndex = null;
            try
            {
                foreach (var settlement in index.GetAwaiter().GetResult())
                    if (_freeSaleQueued.Add((settlement.Snapshot.Identity, settlement.Snapshot.Revision)))
                        _freeSaleQueue.Enqueue(settlement);
            }
            catch (Exception error)
            {
                RetryRecoveredParkingSales();
                Log.Error($"Recovered parking sale index unavailable: {error}");
            }
        }
        if (_freeSale == null && _freeSaleQueue.TryDequeue(out var next))
            _freeSale = new RecoveredParkingWork(next, _store.ReadFreeParkingAsync(next.Snapshot));
        if (_freeSale is not { } work) return false;
        try
        {
            if (work.Commit is { } commit)
            {
                if (!commit.IsCompleted) return true;
                commit.GetAwaiter().GetResult();
                if (work.Plan is { } plan)
                {
                    Log.Info($"Transferred parked shuttle {work.Snapshot.Identity} into paid slot {work.Slot} for {work.Snapshot.Owner}.");
                    try { RecordPaidSave(plan); }
                    catch (Exception error) { Log.Error($"Paid parking transfer {work.Snapshot.Identity} committed, but post-save accounting failed: {error}"); }
                }
                else
                    Log.Info($"Sold recovered parked shuttle {work.Snapshot.Identity} for {work.Price} credits to {work.Snapshot.Owner} profile {work.Snapshot.Profile}.");
                ForgetFreeParkingAfterPaidSave(work.Snapshot.Identity);
                _nextPayoutRetry = TimeSpan.Zero;
                FinishRecoveredParkingSale(work);
                return true;
            }
            if (work.DispositionUpdate is { } update)
            {
                if (!update.IsCompleted) return true;
                if (!update.GetAwaiter().GetResult()) throw new InvalidDataException("Round-end parking snapshot changed.");
                work.DispositionUpdate = null;
            }
            if (work.Load == null)
            {
                if (!work.Read.IsCompleted) return true;
                var read = work.Read.GetAwaiter().GetResult();
                if (work.Snapshot.Profile <= 0) throw new InvalidDataException("Recovered sale has no immutable owner profile.");
                work.Map = _map.CreateMap(out var mapId, runMapInit: false);
                _map.SetPaused(mapId, true);
                EnsureComp<ParkingStagingSnapshotComponent>(work.Map.Value);
                work.Load = _loader.BeginIncrementalGridLoad(mapId, () => new StringReader(read.Grid),
                    new DeserializationOptions { LogInvalidEntities = false }, allowPostMapInit: true);
            }
            var start = Stopwatch.GetTimestamp();
            for (var step = 0; step < FreeParkingStepsPerTick; step++)
            {
                if (work.Steps != null)
                {
                    if (!work.Steps.MoveNext())
                    {
                        var snapshot = work.Snapshot;
                        if (work.Slot is { } slot && work.Plan is { } plan)
                            work.Commit = _store.SaveRoundEndAsync(snapshot.Owner, slot, plan.Stored, plan.Payout, snapshot);
                        else if (work.Price is { } price)
                        {
                            var payout = new ParkingPayout(snapshot.Identity, snapshot.Owner, snapshot.Character, price,
                                snapshot.Profile, new Dictionary<string, long> { ["Industry"] = price });
                            work.Commit = _store.CommitFreeParkingSaleAsync(snapshot, payout);
                        }
                        else
                            throw new InvalidDataException("Round-end parking work returned no result.");
                        _freeParkingWrite = work.Commit;
                        return true;
                    }
                }
                else if (!work.Load.MoveNext())
                {
                    if (work.Load.Grid is not { } grid || work.Load.RequiresSynchronousLoad)
                        throw new InvalidDataException("Recovered sale requires a complete incremental grid load.");
                    EnsureComp<ParkingStagingSnapshotComponent>(grid.Owner);
                    PrepareRecoveredSettlement(work, grid.Owner);
                    return true;
                }
                if (Stopwatch.GetElapsedTime(start) >= FreeParkingBudget) break;
            }
        }
        catch (Exception error)
        {
            Log.Error($"Round-end parking settlement {work.Snapshot.Identity}/{work.Snapshot.Revision} is pending: {error}");
            FinishRecoveredParkingSale(work);
            RetryRecoveredParkingSales();
        }
        return true;
    }

    private void PrepareRecoveredSettlement(RecoveredParkingWork work, EntityUid grid)
    {
        var snapshot = work.Snapshot;
        if (work.Disposition != FreeParkingDisposition.Sale)
        {
            var ship = Comp<ParkingShuttleComponent>(grid);
            if (ship.Identity != snapshot.Identity || ship.OwnerAccount != snapshot.Owner || ship.ParkingProfile != snapshot.Profile ||
                ship.OriginFaction != snapshot.OriginFaction || !ship.Parked)
                throw new InvalidDataException("Round-end parking snapshot ownership mismatch.");
            work.Slot = _store.FindFreePaidSlot(snapshot.Owner, GetCategory(grid));
            if (work.Slot == null && work.Disposition == FreeParkingDisposition.Transfer)
                throw new InvalidOperationException("The attempted transfer is waiting for a suitable paid slot.");
            if (work.Disposition == FreeParkingDisposition.Settlement)
            {
                var disposition = work.Slot.HasValue ? FreeParkingDisposition.Transfer : FreeParkingDisposition.Sale;
                work.DispositionUpdate = _store.MarkFreeParkingDispositionAsync(snapshot, disposition);
                _freeParkingWrite = work.DispositionUpdate;
            }
        }

        work.Steps = work.Slot.HasValue
            ? PrepareRoundEndTransfer(work, grid).GetEnumerator()
            : _shipyard.AppraiseParkedShuttleSteps(grid, price => work.Price = price).GetEnumerator();
    }

    private IEnumerable<bool> PrepareRoundEndTransfer(RecoveredParkingWork work, EntityUid grid)
    {
        foreach (var step in RestoreSnapshotEquipmentSteps(grid, connectDevices: false))
            yield return step;
        foreach (var snapshot in FilteredSnapshotSteps(grid, backgroundEncode: true, preserveUpgrades: true))
        {
            if (snapshot != null)
                work.Plan = PrepareRoundEndSave(grid, work.Snapshot.Owner, work.Snapshot.Character, snapshot);
            yield return true;
        }
    }

    private void RetryRecoveredParkingSales()
    {
        _freeSaleRetry = _timing.RealTime + TimeSpan.FromSeconds(30);
        _freeSaleScanRequested = true;
    }

    private void FinishRecoveredParkingSale(RecoveredParkingWork work)
    {
        work.Steps?.Dispose();
        work.Load?.Dispose();
        // Some entities have not been parented yet when a cooperative load is cancelled. Delete the
        // complete allocation set as well as the staging map, using the same bounded garbage queue.
        if (work.Load != null) _freeParkingGarbage.Enqueue(work.Load.Entities.GetEnumerator());
        if (work.Map is { } map) EntityManager.System<StagedMapDeletionSystem>().Queue(map);
        _freeSaleQueued.Remove((work.Snapshot.Identity, work.Snapshot.Revision));
        if (_freeSale == work) _freeSale = null;
    }

    private void StopRecoveredParkingSales()
    {
        if (_freeSale is { } work)
        {
            ObserveAbandonedSaleTask(work.Read);
            if (work.DispositionUpdate != null) ObserveAbandonedSaleTask(work.DispositionUpdate);
            if (work.Commit != null) ObserveAbandonedSaleTask(work.Commit);
            FinishRecoveredParkingSale(work);
        }
        if (_freeSaleIndex != null) ObserveAbandonedSaleTask(_freeSaleIndex);
        _freeSaleIndex = null;
        _freeSaleQueue.Clear();
        _freeSaleQueued.Clear();
        _freeSaleScanRequested = true;
        _freeSaleRetry = TimeSpan.Zero;
    }

    private static void ObserveAbandonedSaleTask(Task task)
    {
        _ = task.ContinueWith(failed => { _ = failed.Exception; },
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
    }
}
