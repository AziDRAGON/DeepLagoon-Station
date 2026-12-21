using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Content.Server.GameTicking;
using Content.Server._DeepLagoon.Performance;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared._DeepLagoon.ShuttleParking;
using Content.Server._NF.Bank;
using Robust.Shared.EntitySerialization;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Network;
using Robust.Shared.Player;

namespace Content.Server._DeepLagoon.ShuttleParking;

public sealed partial class ParkingSystem
{
    private const int FreeParkingStepsPerTick = 16;
    private static readonly TimeSpan FreeParkingBudget = TimeSpan.FromMilliseconds(.5);
    private readonly LinkedList<FreeParkingCapture> _freeParkingQueue = new();
    private readonly Dictionary<EntityUid, FreeParkingCapture> _freeParkingCaptures = new();
    private readonly Dictionary<Guid, FreeParkingSnapshot> _freeParkingRecovered = new();
    // A crash changes the process-local shift token. Stored rows imported on
    // startup still belong to this round; retain their exact revisions without
    // rewriting the once-only durable snapshot or weakening owner/faction checks.
    private readonly Dictionary<Guid, Guid> _freeParkingCrashRevisions = new();
    private Task<FreeParkingSnapshot[]>? _freeParkingIndex;
    private FreeParkingCapture? _freeParkingCapture;
    private Task? _freeParkingWrite;
    private Task<bool>? _freeParkingClaimTask;
    private readonly SemaphoreSlim _freeParkingRecallGate = new(1, 1);
    private FreeParkingRecall? _freeParkingRecall;
    private readonly Queue<IEnumerator<EntityUid>> _freeParkingGarbage = new();
    private readonly Queue<(EntityUid Console, EntityUid Actor)> _freeParkingDirty = new();
    private readonly HashSet<(EntityUid Console, EntityUid Actor)> _freeParkingDirtySet = new();
    private uint _freeParkingGeneration;
    private uint _freeParkingPublicationTick = uint.MaxValue;
    private TaskCompletionSource? _freeParkingPublicationTurn;

    private sealed class FreeParkingCapture(EntityUid grid, FreeParkingSnapshot snapshot)
    {
        public readonly EntityUid Grid = grid;
        public FreeParkingSnapshot Snapshot = snapshot;
        public Task<int?>? Profile;
        public IEnumerator<SnapshotWrite?>? Steps;
        public Task? Begin;
        public Task<bool>? Commit;
        public Dictionary<EntityUid, Robust.Shared.Timing.GameTick>? Revisions;
        public LinkedListNode<FreeParkingCapture>? QueueNode;
        public bool Cancelled, Saved;
        public string Error = "";
        public int Advances;
        public double MaximumAdvanceMs;
    }

    private sealed class FreeParkingRecall(Context context, FreeParkingSnapshot snapshot, EntityUid map,
        MapLoaderSystem.IncrementalGridLoad load)
    {
        public readonly Context Context = context;
        public readonly FreeParkingSnapshot Snapshot = snapshot;
        public readonly EntityUid Map = map;
        public readonly MapLoaderSystem.IncrementalGridLoad Load = load;
        public IEnumerator<bool>? Equipment;
        public readonly Dictionary<EntityUid, Robust.Shared.Timing.GameTick> Revisions = new();
        public readonly TaskCompletionSource<EntityUid> Completion = new();
    }

    private void InitializeFreeParkingRecovery() => _freeParkingIndex = _store.FreeParkingIndexAsync();

    private void ImportFreeParkingIndex(FreeParkingSnapshot[] snapshots)
    {
        foreach (var snapshot in snapshots)
            if (_freeParkingRecovered.TryAdd(snapshot.Identity, snapshot))
                _freeParkingCrashRevisions[snapshot.Identity] = snapshot.Revision;
    }

    private bool CurrentFreeParking(FreeParkingSnapshot snapshot) => snapshot.SavedShift == _shift ||
        _freeParkingCrashRevisions.TryGetValue(snapshot.Identity, out var revision) && revision == snapshot.Revision;

    private void QueueFreeParkingSnapshot(EntityUid grid)
    {
        if (!TryComp<ParkingShuttleComponent>(grid, out var ship) || !ship.Parked || ship.ParkingCharacter < 0 ||
            _freeParkingCaptures.ContainsKey(grid) || IsVoucherPurchasedShuttle(grid)) return;
        var snapshot = new FreeParkingSnapshot(ship.Identity, ship.OwnerAccount, ship.ParkingCharacter,
            // Free recovery never consumes a paid berth; category is optional display metadata.
                Guid.NewGuid(), Name(grid), ship.OwnerName, -1, ship.OriginalPrice, "", ship.ParkingProfile, ship.OriginFaction, ship.Vessel, _shift);
        var capture = new FreeParkingCapture(grid, snapshot);
        _freeParkingCaptures.Add(grid, capture);
        capture.QueueNode = _freeParkingQueue.AddLast(capture);
    }

    private void UpdateFreeParking()
    {
        if (_freeParkingPublicationTurn is { } turn && _freeParkingPublicationTick != _timing.CurTick.Value)
        { _freeParkingPublicationTurn = null; turn.TrySetResult(); }
        if (_freeParkingDirty.TryDequeue(out var dirty))
        {
            _freeParkingDirtySet.Remove(dirty);
            _ = Publish(dirty.Console, dirty.Actor);
        }
        if (UpdateFreeParkingGarbage()) return;
        UpdateParkingRetirements();
        if (_freeParkingIndex is { IsCompleted: true } index)
        {
            _freeParkingIndex = null;
            try { ImportFreeParkingIndex(index.GetAwaiter().GetResult()); }
            catch (Exception error) { Log.Error($"Free parking recovery index unavailable: {error}"); }
        }
        if (_freeParkingRecall != null) { UpdateFreeParkingRecall(); return; }
        if (_saveWork == null && UpdateRecoveredParkingSales()) return;
        if (_saveWork != null || _ticker.RunLevel == GameRunLevel.PostRound) return;
        UpdateParkedResidency();
        if (_freeParkingCapture == null)
        {
            while (_freeParkingQueue.First is { } first)
            {
                var next = first.Value; _freeParkingQueue.RemoveFirst(); next.QueueNode = null;
                if (next.Cancelled) continue;
                _freeParkingCapture = next;
                break;
            }
        }
        if (_freeParkingCapture is not { } work) return;
        try
        {
            if (work.Cancelled || TerminatingOrDeleted(work.Grid) || !Comp<ParkingShuttleComponent>(work.Grid).Parked)
            { FinishFreeParkingCapture(work); return; }
            if (work.Snapshot.Profile <= 0)
            {
                work.Profile ??= _database.GetRecoveryProfile(work.Snapshot.Owner, work.Snapshot.Character);
                if (!work.Profile.IsCompleted) return;
                var profile = work.Profile.GetAwaiter().GetResult() ?? throw new InvalidOperationException("Персонаж владельца больше не существует.");
                work.Snapshot = work.Snapshot with { Profile = profile };
                Comp<ParkingShuttleComponent>(work.Grid).ParkingProfile = profile;
                RememberFreeParkingCard(work.Grid);
            }
            if (work.Begin == null && work.Steps == null && work.Commit == null)
            {
                work.Begin = _store.BeginFreeParkingAsync(work.Snapshot); _freeParkingWrite = work.Begin; return;
            }
            if (work.Begin is { } begin)
            {
                if (!begin.IsCompleted) return;
                begin.GetAwaiter().GetResult(); work.Begin = null;
                work.Steps = SerializeSnapshotSteps(work.Grid, recover: false, backgroundEncode: true, idleParking: true).GetEnumerator();
            }
            if (work.Commit is { } commit)
            {
                if (!commit.IsCompleted) return;
                work.Saved = commit.GetAwaiter().GetResult();
                if (!work.Saved) work.Error = "Ошибка";
                if (work.Saved) _freeParkingRecovered[work.Snapshot.Identity] = work.Snapshot;
                FinishFreeParkingCapture(work); return;
            }
            var start = Stopwatch.GetTimestamp();
            for (var step = 0; step < FreeParkingStepsPerTick; step++)
            {
                var advance = Stopwatch.GetTimestamp();
                var moved = work.Steps!.MoveNext();
                work.Advances++; work.MaximumAdvanceMs = Math.Max(work.MaximumAdvanceMs, Stopwatch.GetElapsedTime(advance).TotalMilliseconds);
                if (!moved) throw new InvalidDataException("Free-parking capture returned no snapshot.");
                if (work.Steps.Current is { } result)
                {
                    work.Steps.Dispose(); work.Steps = null;
                    work.Commit = _store.CommitFreeParkingAsync(work.Snapshot, result.Data, result.RecoveryAssets ?? []);
                    work.Revisions = result.Revisions;
                    _freeParkingWrite = work.Commit;
                    return;
                }
                if (Stopwatch.GetElapsedTime(start) >= FreeParkingBudget) break;
            }
        }
        catch (Exception error)
        {
            work.Error = "Ошибка";
            Log.Error($"Free parking capture {work.Snapshot.Identity}/{work.Snapshot.Revision} failed: {error}");
            FinishFreeParkingCapture(work);
        }
    }

    private void FinishFreeParkingCapture(FreeParkingCapture work)
    {
        work.Steps?.Dispose(); work.Steps = null;
        work.Begin = null; work.Commit = null; work.Profile = null;
        if (work.Saved && !work.Cancelled) _parkingEvictions.Enqueue(work);
        if (_freeParkingCapture == work) _freeParkingCapture = null;
        if (!work.Cancelled) Log.Info($"Free parking capture {work.Snapshot.Identity}: saved={work.Saved}; state={work.Error}; advances={work.Advances}; max_advance_ms={work.MaximumAdvanceMs:F3}");
        foreach (var (console, actors) in _viewers)
            foreach (var actor in actors)
                if (TryComp<ActorComponent>(actor, out var owner) && owner.PlayerSession.UserId.UserId == work.Snapshot.Owner &&
                    _freeParkingDirtySet.Add((console, actor))) _freeParkingDirty.Enqueue((console, actor));
    }

    private string FreeParkingStatus(EntityUid grid) => _freeParkingCaptures.TryGetValue(grid, out var work)
        ? work.Error.Length > 0 ? work.Error : work.Saved ? "Сохранён" : "Сохранение"
        : "Сохранение";

    private async Task CancelFreeParkingSnapshot(EntityUid grid)
    {
        if (_freeParkingCaptures.Remove(grid, out var work))
        {
            work.Cancelled = true;
            work.Revisions = null;
            if (work.QueueNode is { } node) { _freeParkingQueue.Remove(node); work.QueueNode = null; }
            if (_freeParkingCapture == work) FinishFreeParkingCapture(work);
            else { work.Steps?.Dispose(); work.Steps = null; }
            var suspend = _store.SuspendFreeParkingAsync(work.Snapshot.Identity, work.Snapshot.Revision);
            _freeParkingWrite = suspend;
            if (await suspend is { } previous) _freeParkingRecovered[previous.Identity] = previous;
        }
        else if (TryComp<ParkingShuttleComponent>(grid, out var ship) && _freeParkingRecovered.TryGetValue(ship.Identity, out var snapshot))
        {
            var suspend = _store.SuspendFreeParkingAsync(snapshot.Identity, snapshot.Revision);
            _freeParkingWrite = suspend; await suspend;
        }
    }

    private FreeParkingSnapshot? RecoverableParking(Context context)
    {
        if (!TryComp<BankCharacterComponent>(context.Actor, out var character)) return null;
        var owned = _freeParkingRecovered.Values.Where(snapshot => CurrentFreeParking(snapshot) && snapshot.Owner == context.Session.UserId.UserId &&
            (snapshot.Character == context.Character || AdoptsParkingProfile(context, snapshot.Profile)) &&
            CanAccessParkingOrigin(snapshot.Owner, AdoptsParkingProfile(context, snapshot.Profile) ? character.Profile : snapshot.Profile, snapshot.OriginFaction,
                character.User, character.Profile, GetParkingOriginFaction(context.Actor), snapshot.Vessel) && !_activeShips.ContainsKey(snapshot.Identity));
        if (TryComp<ParkingDeedIdentityComponent>(context.Card, out var deed) && deed.Owner == character.User && deed.Profile == character.Profile)
            return owned.FirstOrDefault(snapshot => snapshot.Identity == deed.Identity);
        return owned.FirstOrDefault();
    }

    private void RememberFreeParkingCard(EntityUid grid, EntityUid? card = null)
    {
        var ship = Comp<ParkingShuttleComponent>(grid);
        card ??= CompOrNull<ShuttleDeedComponent>(grid)?.DeedHolder;
        if (card is not { } identity || TerminatingOrDeleted(identity)) return;
        var deed = EnsureComp<ParkingDeedIdentityComponent>(identity);
        deed.Identity = ship.Identity; deed.Owner = ship.OwnerAccount; deed.Profile = ship.ParkingProfile;
    }

    private async Task RecallParked(Context context, Robust.Shared.GameObjects.NetEntity? dock)
    {
        var generation = _freeParkingGeneration;
        await WaitForParkingRetirement(context);
        await _freeParkingRecallGate.WaitAsync();
        try
        {
            if (generation != _freeParkingGeneration) throw new OperationCanceledException("Parking lifecycle ended.");
            await RecallParkedCore(context, dock, generation);
        }
        finally { _freeParkingRecallGate.Release(); }
    }

    private async Task RecallParkedCore(Context context, Robust.Shared.GameObjects.NetEntity? dock, uint generation)
    {
        if (OwnedShip(context) == null) await LoadParkedResident(context, generation);
        if (OwnedShip(context) is { } live)
        {
            if (!Comp<ParkingShuttleComponent>(live).Parked) throw new InvalidOperationException("Шаттл не находится на парковке.");
            CheckVoucherParkingAllowed(live); ValidateParkingOrigin(context.Actor, Comp<ParkingShuttleComponent>(live));
            await CancelFreeParkingSnapshot(live);
            if (generation != _freeParkingGeneration || TerminatingOrDeleted(live))
                throw new OperationCanceledException("Parking lifecycle ended.");
            var snapshot = _freeParkingRecovered.GetValueOrDefault(Comp<ParkingShuttleComponent>(live).Identity);
            CheckParkingFleetLimit(Comp<ParkingShuttleComponent>(live).Vessel, Comp<ParkingShuttleComponent>(live).Identity);
            var claimed = false;
            if (snapshot != null)
            {
                var claim = _freeParkingClaimTask = _store.ClaimFreeParkingAsync(snapshot);
                try { claimed = await claim; }
                finally { if (_freeParkingClaimTask == claim) _freeParkingClaimTask = null; }
            }
            if (snapshot != null && !claimed) throw new InvalidOperationException("Снимок парковки изменился.");
            try
            {
                if (generation != _freeParkingGeneration) throw new OperationCanceledException("Parking lifecycle ended.");
                await WaitFreeParkingPublicationTurn();
                if (generation != _freeParkingGeneration || GetContext(context.Console, context.Actor)?.Card != context.Card) throw new InvalidOperationException("Доступ к парковке изменился.");
                ValidateParkingOrigin(context.Actor, Comp<ParkingShuttleComponent>(live));
                Deliver(context, live, dock);
                if (snapshot != null) CompleteFreeParkingPublication(snapshot);
            }
            catch
            {
                if (generation == _freeParkingGeneration) RehideFreeParkingGrid(live);
                if (claimed) await _store.AbortFreeParkingClaimAsync(snapshot!);
                if (generation == _freeParkingGeneration) QueueFreeParkingSnapshot(live);
                throw;
            }
            return;
        }
        throw new InvalidOperationException("На карте нет вашего припаркованного шаттла.");
    }

    // Never hold the shared deserialization gate while a protected original
    // is still retiring. Other owners must remain able to recall their ships.
    private Task WaitForParkingRetirement(Context context)
    {
        if (OwnedShip(context) != null || RecoverableParking(context) is not { } snapshot ||
            !_parkingRetirements.TryGetValue(snapshot.Identity, out var retiring))
            return Task.CompletedTask;

        EntityManager.System<StagedMapDeletionSystem>().Prioritize(retiring.Map);
        return retiring.Completion.Task;
    }

    // Shared by recall and the parking UI: restoring a resident graph does not consume
    // the durable snapshot or deliver the ship. Only the publication claim does that.
    private async Task LoadParkedResident(Context context, uint generation)
    {
        if (OwnedShip(context) != null) return;
        {
            var snapshot = RecoverableParking(context) ?? throw new InvalidOperationException("На карте нет вашего припаркованного шаттла.");
            // Selection may have changed while waiting for the gate. Never
            // materialize a second hull before the original is gone.
            if (_parkingRetirements.ContainsKey(snapshot.Identity))
                throw new InvalidOperationException("Выгрузка шаттла ещё не завершена. Повторите запрос позже.");
            var read = await _store.ReadFreeParkingAsync(snapshot);
            var yaml = read.Grid;
            if (generation != _freeParkingGeneration || GetContext(context.Console, context.Actor)?.Card != context.Card || OwnedShip(context) != null)
                throw new InvalidOperationException("Доступ к парковке изменился.");
            var map = _map.CreateMap(out var mapId, runMapInit: false); _map.SetPaused(mapId, true);
            EnsureComp<ParkingStagingSnapshotComponent>(map);
            var load = _loader.BeginIncrementalGridLoad(mapId, () => new StringReader(yaml),
                new DeserializationOptions { LogInvalidEntities = false }, allowPostMapInit: true);
            var recall = _freeParkingRecall = new FreeParkingRecall(context, snapshot, map, load);
            var grid = await recall.Completion.Task;
            try
            {
                var ship = Comp<ParkingShuttleComponent>(grid);
                CheckVoucherParkingAllowed(grid);
                if (ship.ParkingProfile != snapshot.Profile || ship.OriginFaction != snapshot.OriginFaction || ship.Identity != snapshot.Identity || ship.OwnerAccount != snapshot.Owner || !ship.Parked || OwnedShip(context) != null)
                    throw new InvalidDataException("Free-parking snapshot ownership mismatch.");
                if (AdoptsParkingProfile(context, snapshot.Profile))
                    ship.ParkingProfile = Comp<BankCharacterComponent>(context.Actor).Profile;
                ValidateParkingOrigin(context.Actor, ship);
                CheckParkingFleetLimit(snapshot.Vessel, snapshot.Identity);
                await WaitFreeParkingPublicationTurn();
                if (generation != _freeParkingGeneration || GetContext(context.Console, context.Actor)?.Card != context.Card || OwnedShip(context) != null)
                    throw new InvalidOperationException("Доступ к парковке изменился.");
                ValidateParkingOrigin(context.Actor, ship);
                ship.ParkingCharacter = context.Character;
                _activeShips[snapshot.Identity] = grid;
                _parkingMaps[grid] = map;
                _shipyard.BindParkingDeed(grid, context.Card, snapshot.Name, Name(context.Actor));
                RestoreResidentParkingGuests(grid, snapshot);
                RememberFreeParkingCard(grid, context.Card);
                // Merely opening the UI must not rewrite the durable snapshot. Keep
                // the post-normalization fingerprint; actual repairs replace it normally.
                recall.Revisions[grid] = MetaData(grid).EntityLastModifiedTick;
                var resident = new FreeParkingCapture(grid, snapshot) { Saved = true, Revisions = recall.Revisions };
                _freeParkingCaptures.Add(grid, resident);
                _parkingEvictions.Enqueue(resident);
            }
            catch
            {
                if (_activeShips.GetValueOrDefault(snapshot.Identity) == grid) _activeShips.Remove(snapshot.Identity);
                if (TryComp<ShuttleDeedComponent>(context.Card, out var deed) && deed.ShuttleUid == grid) RemComp<ShuttleDeedComponent>(context.Card);
                RehideFreeParkingGrid(grid, map);
                EntityManager.System<StagedMapDeletionSystem>().Queue(grid);
                if (_parkingMaps.Remove(grid, out var hiddenMap)) EntityManager.System<StagedMapDeletionSystem>().Queue(hiddenMap);
                EntityManager.System<StagedMapDeletionSystem>().Queue(map);
                _freeParkingGarbage.Enqueue(load.Entities.GetEnumerator());
                throw;
            }
        }
    }

    private async Task WaitFreeParkingPublicationTurn()
    {
        if (_freeParkingPublicationTick == _timing.CurTick.Value)
        { _freeParkingPublicationTurn = new TaskCompletionSource(); await _freeParkingPublicationTurn.Task; }
        _freeParkingPublicationTick = _timing.CurTick.Value;
    }

    private void CompleteFreeParkingPublication(FreeParkingSnapshot snapshot)
    {
        var start = Stopwatch.GetTimestamp();
        _freeParkingWrite = _store.CompleteFreeParkingClaim(snapshot);
        _freeParkingRecovered.Remove(snapshot.Identity);
        _freeParkingCrashRevisions.Remove(snapshot.Identity);
        _parkingGuests.Remove(snapshot.Identity);
        Log.Info($"Free parking publication {snapshot.Identity}: fence_ms={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F3}");
    }

    private void RehideFreeParkingGrid(EntityUid grid, EntityUid? privateMap = null)
    {
        if (TerminatingOrDeleted(grid)) return;
        var map = privateMap ?? _parkingMaps.GetValueOrDefault(grid);
        if (!map.IsValid() || TerminatingOrDeleted(map))
        { map = _map.CreateMap(out var mapId, runMapInit: false); _map.SetPaused(mapId, true); }
        _docking.UndockDocks(grid);
        if (_stations.GetOwningStation(grid) is { } station) _stations.RemoveGridFromStation(station, grid);
        _transform.SetCoordinates(grid, new EntityCoordinates(map, System.Numerics.Vector2.Zero));
        Comp<ParkingShuttleComponent>(grid).Parked = true;
        _parkingMaps[grid] = map;
    }

    private void UpdateFreeParkingRecall()
    {
        var work = _freeParkingRecall!;
        try
        {
            if (GetContext(work.Context.Console, work.Context.Actor)?.Card != work.Context.Card)
                throw new OperationCanceledException("Доступ к парковке изменился.");
            var start = Stopwatch.GetTimestamp();
            for (var step = 0; step < FreeParkingStepsPerTick; step++)
            {
                if (work.Equipment != null)
                {
                    if (!work.Equipment.MoveNext())
                    {
                        work.Equipment.Dispose(); work.Load.Dispose(); _freeParkingRecall = null;
                        work.Completion.TrySetResult(work.Load.Grid!.Value.Owner); return;
                    }
                }
                else if (!work.Load.MoveNext())
                {
                    if (work.Load.Grid is not { } grid) throw new InvalidDataException("Не удалось загрузить припаркованный шаттл.");
                    EnsureComp<ParkingStagingSnapshotComponent>(grid.Owner);
                    work.Equipment = RestoreFreeParkingResidentSteps(work, grid.Owner).GetEnumerator();
                }
                if (Stopwatch.GetElapsedTime(start) >= FreeParkingBudget) break;
            }
        }
        catch (Exception error)
        {
            work.Equipment?.Dispose(); work.Load.Dispose(); _freeParkingRecall = null;
            _freeParkingGarbage.Enqueue(work.Load.Entities.GetEnumerator());
            EntityManager.System<StagedMapDeletionSystem>().Queue(work.Map);
            work.Completion.TrySetException(error);
        }
    }

    private IEnumerable<bool> RestoreFreeParkingResidentSteps(FreeParkingRecall work, EntityUid grid)
    {
        if (work.Snapshot.SavedShift != _shift)
            foreach (var _ in RemoveFactionServersFromParkingSnapshot(grid)) yield return true;
        foreach (var _ in RestoreSnapshotEquipmentSteps(grid, connectDevices: true)) yield return true;
        foreach (var entity in Descendants(grid, IsParkingAudio))
        {
            work.Revisions.Add(entity, MetaData(entity).EntityLastModifiedTick);
            yield return true;
        }
    }

    private void StopFreeParking()
    {
        _freeParkingGeneration++;
        StopParkingResidency();
        StopRecoveredParkingSales();
        _freeParkingPublicationTurn?.TrySetCanceled(); _freeParkingPublicationTurn = null;
        // The claim may have acquired the writer while its main-thread continuation was still queued.
        // Settle its database task before trying to abort the claim or writing the disposition.
        if (_freeParkingClaimTask is { } claim)
        {
            try { claim.GetAwaiter().GetResult(); }
            catch (Exception error) { Log.Error($"Free parking claim failed at the lifecycle boundary: {error}"); }
        }
        _store.AbortAnyFreeParkingClaimAsync().GetAwaiter().GetResult();
        if (_freeParkingRecall is { } recall)
        {
            recall.Equipment?.Dispose(); recall.Load.Dispose(); _freeParkingRecall = null;
            _freeParkingGarbage.Enqueue(recall.Load.Entities.GetEnumerator());
            EntityManager.System<StagedMapDeletionSystem>().Queue(recall.Map);
            recall.Completion.TrySetException(new OperationCanceledException("Parking lifecycle ended."));
        }
        foreach (var capture in _freeParkingCaptures.Values)
        { capture.Cancelled = true; capture.Steps?.Dispose(); capture.Steps = null; }
        _freeParkingCapture = null; _freeParkingQueue.Clear();
        _freeParkingDirty.Clear(); _freeParkingDirtySet.Clear();
        // Explicit lifecycle boundary only: never block the simulation update on disk.
        try { _freeParkingWrite?.GetAwaiter().GetResult(); }
        catch (Exception error) { Log.Error($"Free parking final write failed: {error}"); }
        _freeParkingCaptures.Clear();
    }

    private bool TryCopyFreeParkingVesselReservations(Dictionary<Guid, string> destination)
    {
        if (_freeParkingIndex != null) return false;
        foreach (var snapshot in _freeParkingRecovered.Values)
            if (CurrentFreeParking(snapshot) && !string.IsNullOrEmpty(snapshot.Vessel)) destination[snapshot.Identity] = snapshot.Vessel;
        foreach (var capture in _freeParkingCaptures.Values)
            if (!string.IsNullOrEmpty(capture.Snapshot.Vessel)) destination[capture.Snapshot.Identity] = capture.Snapshot.Vessel;
        _store.CopyPendingFreeParkingVessels(destination);
        return true; // Confirmed sales do not reserve the active fleet quota.
    }

    private void ForgetFreeParkingAfterPaidSave(Guid identity)
    { _freeParkingRecovered.Remove(identity); _freeParkingCrashRevisions.Remove(identity); _parkingGuests.Remove(identity); }

    private bool UpdateFreeParkingGarbage()
    {
        var start = Stopwatch.GetTimestamp();
        for (var step = 0; step < FreeParkingStepsPerTick && _freeParkingGarbage.TryPeek(out var entities); step++)
        {
            if (!entities.MoveNext()) { entities.Dispose(); _freeParkingGarbage.Dequeue(); continue; }
            EntityManager.System<StagedMapDeletionSystem>().Queue(entities.Current);
            if (Stopwatch.GetElapsedTime(start) >= FreeParkingBudget) break;
        }
        return _freeParkingGarbage.Count > 0;
    }
}
