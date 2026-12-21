using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.Performance;
using Content.Shared._DeepLagoon.ShuttleParking;
using Robust.Shared.EntitySerialization;
using Robust.Shared.EntitySerialization.Systems;

namespace Content.Server._DeepLagoon.ShuttleParking;

public sealed partial class ParkingSystem
{
    // Reserve before reading snapshot blobs, not just before allocating ECS data.
    // A burst of buyers must not start hundreds of large DB reads/YAML parsers.
    private readonly SemaphoreSlim _storedRedemptionGate = new(1, 1);
    private StoredRestoration? _storedRestoration;

    private sealed class StoredRestoration(Context context, Guid shift, EntityUid map,
        MapLoaderSystem.IncrementalGridLoad load, bool resetEquipment, bool discardFactionServers)
    {
        public readonly Context Context = context;
        public readonly Guid Shift = shift;
        public readonly EntityUid Map = map;
        public readonly MapLoaderSystem.IncrementalGridLoad Load = load;
        public readonly bool ResetEquipment = resetEquipment;
        public readonly bool DiscardFactionServers = discardFactionServers;
        public readonly TaskCompletionSource<StoredRestoration> Completion = new();
        public IEnumerator<bool>? Equipment;
        public EntityUid? Grid;
    }

    private async Task Redeem(Context context, Guid slotId, NetEntity? dock, bool preserveUpgrades)
    {
        var shift = _shift;
        await _storedRedemptionGate.WaitAsync();
        try
        {
            if (shift != _shift || _ticker.RunLevel == Content.Server.GameTicking.GameRunLevel.PostRound ||
                GetContext(context.Console, context.Actor)?.Card != context.Card)
                throw new InvalidOperationException("Доступ к парковке изменился.");
            await RedeemStored(context, slotId, dock, preserveUpgrades, shift);
        }
        finally { _storedRedemptionGate.Release(); }
    }

    private Task<StoredRestoration> RestoreStoredGrid(Context context, Guid shift, StoredShuttle snapshot, bool resetEquipment)
    {
        if (_storedRestoration != null) throw new InvalidOperationException("Восстановление шаттла уже выполняется.");
        var map = _map.CreateMap(out var id, runMapInit: false);
        _map.SetPaused(id, true);
        EnsureComp<ParkingStagingSnapshotComponent>(map);
        EnsureComp<Content.Shared._DeepLagoon.Apartments.ApartmentIsolationComponent>(map);
        try
        {
            var load = _loader.BeginIncrementalGridLoad(id, () => new StringReader(snapshot.Grid),
                new DeserializationOptions { LogInvalidEntities = false }, allowPostMapInit: true);
            var work = _storedRestoration = new(context, shift, map, load, resetEquipment, !snapshot.IsEquipmentFrom(shift));
            return work.Completion.Task;
        }
        catch { EntityManager.System<StagedMapDeletionSystem>().Queue(map); throw; }
    }

    private void UpdateStoredRestoration()
    {
        if (_storedRestoration is not { } work) return;
        try
        {
            if (work.Shift != _shift || _ticker.RunLevel == Content.Server.GameTicking.GameRunLevel.PostRound ||
                GetContext(work.Context.Console, work.Context.Actor)?.Card != work.Context.Card || OwnedShip(work.Context) != null)
            {
                // YAML parsing cannot be preempted safely. Keep the one worker slot
                // until it ends, while doing no further ECS allocation for a closed UI.
                if (work.Load.IsReading) return;
                throw new OperationCanceledException("Доступ к парковке изменился.");
            }
            var started = Stopwatch.GetTimestamp();
            for (var i = 0; i < 64; i++)
            {
                if (work.Equipment != null)
                {
                    if (!work.Equipment.MoveNext())
                    {
                        work.Equipment.Dispose(); work.Load.Dispose(); _storedRestoration = null;
                        work.Completion.TrySetResult(work);
                        return;
                    }
                }
                else if (!work.Load.MoveNext())
                {
                    if (work.Load.Grid is not { } grid) throw new InvalidDataException("Не удалось загрузить сохранённый шаттл.");
                    work.Grid = grid.Owner;
                    EnsureComp<ParkingStagingSnapshotComponent>(grid.Owner);
                    work.Equipment = StoredRestorationEquipment(grid.Owner, work.ResetEquipment, work.DiscardFactionServers).GetEnumerator();
                }
                if (Stopwatch.GetElapsedTime(started).TotalMilliseconds >= 2) break;
            }
        }
        catch (Exception error)
        {
            _storedRestoration = null;
            DiscardStoredRestoration(work);
            work.Completion.TrySetException(error);
        }
    }

    internal IEnumerable<bool> StoredRestorationEquipment(EntityUid grid, bool reset, bool discardFactionServers)
    {
        if (discardFactionServers)
            foreach (var _ in RemoveFactionServersFromParkingSnapshot(grid)) yield return true;
        foreach (var _ in RestoreSnapshotEquipmentSteps(grid, connectDevices: true)) yield return true;
        if (reset)
        {
            foreach (var _ in NormalizeStoredEquipmentSteps(grid, new())) yield return true;
            foreach (var _ in RestoreSnapshotEquipmentSteps(grid, connectDevices: true)) yield return true;
        }
        foreach (var _ in EntityManager.System<Content.Server._Mono.ShipRepair.ShipRepairLineageSystem>().PurgeObsoleteSteps(grid)) yield return true;
    }

    private IEnumerable<bool> RemoveFactionServersFromParkingSnapshot(EntityUid grid)
    {
        var ship = Comp<ParkingShuttleComponent>(grid);
        var transfer = EntityManager.System<Persistence.FactionServerTransferSystem>();
        return transfer.RemoveFromSnapshot(grid, entity =>
        {
            if (TryComp<ParkingOriginalComponent>(entity, out var original))
                ship.OriginalItems.Remove(original.Identity);
        });
    }

    private void DiscardStoredRestoration(StoredRestoration work)
    {
        work.Equipment?.Dispose(); work.Load.Dispose();
        if (work.Grid is { } grid && Exists(grid))
        {
            // A failed post-payment publication must disappear from the playable
            // map immediately; gradual deletion alone could expose a duplicate.
            RehideFreeParkingGrid(grid, work.Map);
            _parkingMaps.Remove(grid);
            if (TryComp<ParkingShuttleComponent>(grid, out var ship) && _activeShips.GetValueOrDefault(ship.Identity) == grid)
                _activeShips.Remove(ship.Identity);
        }
        EntityManager.System<StagedMapDeletionSystem>().Queue(work.Map);
        _storedPreviewGarbage.Enqueue(work.Load.Entities.GetEnumerator());
    }

    private void StopStoredRestoration()
    {
        if (_storedRestoration is not { } work) return;
        _storedRestoration = null;
        DiscardStoredRestoration(work);
        work.Completion.TrySetException(new OperationCanceledException("Раунд завершён."));
    }
}
