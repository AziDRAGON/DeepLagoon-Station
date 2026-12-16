using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Content.Server.GameTicking;
using Content.Server._DeepLagoon.Performance;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared._Mono.Shipyard;
using Content.Shared.Mind.Components;
using Content.Shared.Shuttles.Components;
using Robust.Shared.Map.Components;
using Robust.Shared.Player;

namespace Content.Server._DeepLagoon.ShuttleParking;

public sealed partial class ParkingSystem
{
    private readonly Queue<FreeParkingCapture> _parkingEvictions = new();
    private readonly Dictionary<Guid, ParkingRetirement> _parkingRetirements = new();
    private readonly Queue<Guid> _parkingRetirementChecks = new();
    // Guest cards/cyborgs outside the stored graph keep their live IDs for this
    // round only. Never persist process-local IDs into crash recovery metadata.
    private readonly Dictionary<Guid, ParkingGuests> _parkingGuests = new();
    private TimeSpan _nextParkingEviction;
    private FreeParkingCapture? _parkingValidating;
    private IEnumerator<EntityUid>? _parkingValidation;
    private int _parkingValidated;
    private bool _parkingChanged;

    private sealed record ParkingRetirement(EntityUid Map, TaskCompletionSource Completion);
    private sealed record ParkingGuests(Guid Revision, EntityUid[] Cards, EntityUid[] Cyborgs);

    private async Task OpenParkingResident(EntityUid console, EntityUid actor)
    {
        if (_settlingRoundEndParking || _ticker.RunLevel == GameRunLevel.PostRound)
            return;

        var context = GetContext(console, actor);
        if (context == null) { await Publish(console, actor); return; }
        var user = context.Session.UserId.UserId;
        if (!_busy.Add(user)) { await Publish(console, actor); return; }
        var generation = _freeParkingGeneration;
        var message = "";
        try
        {
            await PrepareParkingProfileRecovery(context);
            await WaitForParkingRetirement(context);
            await _freeParkingRecallGate.WaitAsync();
            try
            {
                if (generation != _freeParkingGeneration || GetContext(console, actor)?.Card != context.Card ||
                    !_viewers.TryGetValue(console, out var viewers) || !viewers.Contains(actor)) return;
                if (OwnedShip(context) == null && RecoverableParking(context) != null)
                {
                    await Publish(console, actor, "Загрузка припаркованного шаттла…");
                    await LoadParkedResident(context, generation);
                }
            }
            finally { _freeParkingRecallGate.Release(); }
        }
        catch (Exception error) { message = "Не удалось загрузить шаттл. Сохранение осталось на парковке."; Log.Error($"Parking resident restore failed: {error}"); }
        finally { _busy.Remove(user); await Publish(console, actor, message); }
    }

    private bool MatchesParkedSnapshot(FreeParkingCapture work, out EntityUid map)
    {
        var grid = work.Grid;
        var snapshot = work.Snapshot;
        return _parkingMaps.TryGetValue(grid, out map) && !TerminatingOrDeleted(map) &&
            !TerminatingOrDeleted(grid) && !EntityManager.IsQueuedForDeletion(grid) &&
            !EntityManager.IsQueuedForDeletion(map) && MetaData(map).EntityPaused &&
            Transform(grid).ParentUid == map && Transform(grid).MapUid == map &&
            work.Saved && !work.Cancelled && work.Revisions?.ContainsKey(grid) == true &&
            snapshot.Identity != Guid.Empty && snapshot.Owner != Guid.Empty && snapshot.Revision != Guid.Empty &&
            _freeParkingCaptures.GetValueOrDefault(grid) == work &&
            _freeParkingRecovered.GetValueOrDefault(snapshot.Identity) == snapshot && CurrentFreeParking(snapshot) &&
            _activeShips.GetValueOrDefault(snapshot.Identity) == grid && !_parkingRetirements.ContainsKey(snapshot.Identity) &&
            TryComp<ParkingShuttleComponent>(grid, out var ship) && ship.Parked &&
            ship.Identity == snapshot.Identity && ship.OwnerAccount == snapshot.Owner &&
            (!TryComp<ShipOwnershipComponent>(grid, out var owner) || owner.OwnerUserId.UserId == snapshot.Owner);
    }

    private bool CanRetireParking(FreeParkingCapture work)
    {
        var saved = work.Snapshot;
        if (!MatchesParkedSnapshot(work, out var map) || HasComp<FTLComponent>(work.Grid) || _busy.Contains(saved.Owner) ||
            _repairJobs.ContainsKey(work.Grid) || _saveWork != null || _ticker.RunLevel != GameRunLevel.InRound) return false;
        if (_reviews.TryGetValue(saved.Owner, out var review) && review.Grid == work.Grid && review.Expires > _timing.RealTime) return false;
        if (TryComp<ShipGuestAccessComponent>(work.Grid, out var guests) && work.Revisions is { } revisions &&
            (guests.GuestIdCards.Any(revisions.ContainsKey) || guests.GuestCyborgs.Any(revisions.ContainsKey))) return false;
        foreach (var actors in _viewers.Values)
            foreach (var actor in actors)
                if (TryComp<ActorComponent>(actor, out var viewer) && viewer.PlayerSession.UserId.UserId == saved.Owner) return false;
        var jumps = AllEntityQuery<FTLComponent>();
        while (jumps.MoveNext(out var jump))
            if (Exists(jump.TargetCoordinates.EntityId) && _transform.GetMap(jump.TargetCoordinates) == map) return false;
        return true;
    }

    private void UpdateParkedResidency()
    {
        if (_parkingValidating == null)
        {
            if (_timing.RealTime < _nextParkingEviction || !_parkingEvictions.TryDequeue(out var next)) return;
            _nextParkingEviction = _timing.RealTime + TimeSpan.FromSeconds(1);
            if (next.Cancelled || TerminatingOrDeleted(next.Grid)) return;
            if (!CanRetireParking(next)) { _parkingEvictions.Enqueue(next); return; }
            if (next.Revisions == null) return;
            _parkingValidating = next;
            _parkingChanged = false;
            EntityManager.EntityDirtied += OnParkingValidationChanged;
            EntityManager.EntityInitialized += OnParkingValidationChanged;
            EntityManager.EntityDeleted += OnParkingValidationChanged;
            _parkingValidation = Descendants(next.Grid, IsParkingAudio).GetEnumerator();
            _parkingValidated = 0;
        }
        var work = _parkingValidating;
        if (_parkingChanged) { RefreshChangedParkingSnapshot(); return; }
        if (!CanRetireParking(work)) { FinishParkingValidation(retry: true); return; }
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < FreeParkingStepsPerTick; i++)
        {
            if (!_parkingValidation!.MoveNext())
            {
                if (_parkingValidated != work.Revisions!.Count) { RefreshChangedParkingSnapshot(); return; }
                FinishParkingValidation(retry: !RetireParking(work));
                return;
            }
            var uid = _parkingValidation.Current;
            // A loose deed can refer to a different live hull. The ordinary map
            // normalization intentionally removes deeds; never unload such cargo.
            if (uid != work.Grid && TryComp<ShuttleDeedComponent>(uid, out var deed) && deed.ShuttleUid is { } target && Exists(target))
            { FinishParkingValidation(retry: false); return; }
            if (TerminatingOrDeleted(uid) || !work.Revisions!.TryGetValue(uid, out var revision) ||
                MetaData(uid).EntityLastModifiedTick != revision || HasComp<ActorComponent>(uid) || IsParkingOccupant(uid) ||
                HasComp<Content.Server._NF.Bank.BankCharacterComponent>(uid) ||
                uid != work.Grid && HasComp<MapGridComponent>(uid))
            {
                // Never delete a graph which changed after its durable snapshot.
                Log.Warning($"Parking eviction cancelled: snapshot {work.Snapshot.Identity} no longer matches entity {uid}.");
                RefreshChangedParkingSnapshot(); return;
            }
            _parkingValidated++;
            if (Stopwatch.GetElapsedTime(started) >= FreeParkingBudget) return;
        }
    }

    private void FinishParkingValidation(bool retry)
    {
        EntityManager.EntityDirtied -= OnParkingValidationChanged;
        EntityManager.EntityInitialized -= OnParkingValidationChanged;
        EntityManager.EntityDeleted -= OnParkingValidationChanged;
        _parkingValidation?.Dispose(); _parkingValidation = null;
        if (retry && _parkingValidating is { } work) _parkingEvictions.Enqueue(work);
        _parkingValidating = null;
    }

    private void OnParkingValidationChanged(Entity<MetaDataComponent> entity)
    {
        if (_parkingValidating is not { } work) return;
        if (work.Revisions?.ContainsKey(entity.Owner) == true ||
            TryComp<TransformComponent>(entity, out var transform) && transform.GridUid == work.Grid) _parkingChanged = true;
    }

    private void RefreshChangedParkingSnapshot()
    {
        var work = _parkingValidating;
        FinishParkingValidation(retry: false);
        if (work != null) _ = RecaptureChangedParking(work, _freeParkingGeneration);
    }

    private async Task RecaptureChangedParking(FreeParkingCapture work, uint generation)
    {
        try
        {
            if (!_freeParkingCaptures.TryGetValue(work.Grid, out var current) || current != work || work.Cancelled) return;
            await CancelFreeParkingSnapshot(work.Grid);
            if (generation == _freeParkingGeneration && !TerminatingOrDeleted(work.Grid)) QueueFreeParkingSnapshot(work.Grid);
        }
        catch (Exception error) { Log.Error($"Parking recapture failed; resident shuttle retained: {error}"); }
    }

    private bool RetireParking(FreeParkingCapture work)
    {
        var grid = work.Grid;
        var deletion = EntityManager.System<StagedMapDeletionSystem>();
        // Only the verified original, alone on its private map, can transfer
        // ownership to the durable snapshot. Keep all other ship guards intact.
        if (!MatchesParkedSnapshot(work, out var map) || Transform(map).ChildCount != 1 ||
            deletion.IsPending(grid) || deletion.IsPending(map) || deletion.IsRetirementProtected(grid))
            return false;

        deletion.Queue(map);
        if (!deletion.IsPending(map)) return false;
        RememberFreeParkingCard(grid);
        if (TryComp<ShipGuestAccessComponent>(grid, out var guests))
            _parkingGuests[work.Snapshot.Identity] = new(work.Snapshot.Revision, guests.GuestIdCards.ToArray(), guests.GuestCyborgs.ToArray());
        var cards = new List<EntityUid>();
        var deeds = AllEntityQuery<ShuttleDeedComponent>();
        while (deeds.MoveNext(out var uid, out var deed)) if (uid != grid && deed.ShuttleUid == grid) cards.Add(uid);
        foreach (var card in cards) { RememberFreeParkingCard(grid, card); RemComp<ShuttleDeedComponent>(card); }
        _shipyard.DetachShuttleFragments(grid);
        _activeShips.Remove(work.Snapshot.Identity);
        _parkingMaps.Remove(grid);
        _freeParkingCaptures.Remove(grid);
        _parkingRetirements.Add(work.Snapshot.Identity, new(map, new TaskCompletionSource()));
        _parkingRetirementChecks.Enqueue(work.Snapshot.Identity);
        work.Revisions = null;
        RemComp<ShipOwnershipComponent>(grid);
        Log.Info($"Parked shuttle {work.Snapshot.Identity} unloaded to durable snapshot {work.Snapshot.Revision}.");
        return true;
    }

    private void UpdateParkingRetirements()
    {
        var count = Math.Min(16, _parkingRetirementChecks.Count);
        for (var i = 0; i < count && _parkingRetirementChecks.TryDequeue(out var id); i++)
        {
            if (!_parkingRetirements.TryGetValue(id, out var work)) continue;
            if (Exists(work.Map)) { _parkingRetirementChecks.Enqueue(id); continue; }
            _parkingRetirements.Remove(id); work.Completion.TrySetResult();
        }
    }

    private void StopParkingResidency()
    {
        FinishParkingValidation(retry: false); _parkingEvictions.Clear();
        foreach (var retirement in _parkingRetirements.Values) retirement.Completion.TrySetCanceled();
        _parkingRetirements.Clear(); _parkingRetirementChecks.Clear(); _parkingGuests.Clear();
    }

    private void RestoreResidentParkingGuests(EntityUid grid, FreeParkingSnapshot snapshot)
    {
        if (!_parkingGuests.TryGetValue(snapshot.Identity, out var saved) || saved.Revision != snapshot.Revision) return;
        var guests = EnsureComp<ShipGuestAccessComponent>(grid);
        foreach (var card in saved.Cards) if (!TerminatingOrDeleted(card)) guests.GuestIdCards.Add(card);
        foreach (var cyborg in saved.Cyborgs) if (!TerminatingOrDeleted(cyborg)) guests.GuestCyborgs.Add(cyborg);
        Dirty(grid, guests);
    }
}
