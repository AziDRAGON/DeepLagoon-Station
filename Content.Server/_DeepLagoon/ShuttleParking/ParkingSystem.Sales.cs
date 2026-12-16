using System.Linq;
using System.IO;
using Content.Server._NF.GameRule;
using Content.Server.Cargo.Systems;
using Content.Server.GameTicking;
using Content.Server._DeepLagoon.Economy;
using Robust.Shared.Network;

namespace Content.Server._DeepLagoon.ShuttleParking;

public sealed partial class ParkingSystem
{
    [Dependency] private PricingSystem _pricing = default!;
    private TimeSpan _nextPayoutRetry;
    private bool _summaryBackfillWarning;
    private bool _settlingRoundEndParking;

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        UpdateSnapshotCloneWorkers();
        if (!_summaryBackfillWarning && _store.SummaryBackfillError is { } summaryError)
        {
            _summaryBackfillWarning = true;
            Log.Warning($"Parking metadata backfill failed; snapshot reads remain available: {summaryError}");
        }
        UpdateStoredRestoration();
        UpdateStoredPreviews();
        UpdateSaveWork();
        UpdateFreeParking();
        UpdateStoredVoucherSales();
        UpdateShipyardRepairs();
        if (_ticker.RunLevel == GameRunLevel.InRound)
            UpdateAutoParking(_timing.CurTime);
        else if (_autoParking.Count > 0)
            ClearAutoParking();

        if (_timing.RealTime < _nextPayoutRetry)
            return;

        _nextPayoutRetry = _timing.RealTime + TimeSpan.FromMinutes(1);
        PayPendingSales();
    }

    public void SellParkedShuttles()
    {
        if (_settlingRoundEndParking)
            return;

        _settlingRoundEndParking = true;
        try { SettleParkedShuttles(); }
        finally { _settlingRoundEndParking = false; }
    }

    private void SettleParkedShuttles()
    {
        DrainSaveWork();
        var captures = _freeParkingCaptures.ToDictionary();
        StopFreeParking();
        if (_freeParkingIndex is { } index)
        {
            ImportFreeParkingIndex(index.GetAwaiter().GetResult());
            _freeParkingIndex = null;
        }

        // Read after stopping the writer so a capture that committed just before the
        // boundary is visible even if its ECS continuation has not run yet.
        var snapshots = _store.ReadFreeParkingForRoundEnd().Where(CurrentFreeParking).ToDictionary(snapshot => snapshot.Identity);

        foreach (var grid in _parkingMaps.Keys.ToArray())
        {
            if (TerminatingOrDeleted(grid) || !TryComp<ParkingShuttleComponent>(grid, out var ship) || !ship.Parked)
                continue;

            snapshots.Remove(ship.Identity, out var backup);
            var capture = captures.GetValueOrDefault(grid);
            try
            {
                if (_store.FindStoredPaidSlot(ship.OwnerAccount, ship.Identity) is { } alreadySaved)
                {
                    _store.FinishSave(ship.OwnerAccount, alreadySaved);
                    RemoveParkedShip(grid, ship);
                    continue;
                }

                var category = _store.FindFreePaidSlot(ship.OwnerAccount, 0).HasValue ? GetCategory(grid) : (int?) null;
                if (category is { } size && _store.FindFreePaidSlot(ship.OwnerAccount, size) is { } slot)
                {
                    QueueResidentParkingTransfer(grid, ship, slot, size, capture, backup);
                    RemoveParkedShip(grid, ship);
                    continue;
                }

                var price = _shipyard.AppraiseParkedShuttle(grid);
                if (backup != null || capture != null)
                {
                    var revisions = new HashSet<(Guid Identity, Guid Revision)>();
                    if (backup != null) revisions.Add((backup.Identity, backup.Revision));
                    if (capture != null) revisions.Add((capture.Snapshot.Identity, capture.Snapshot.Revision));
                    _store.InvalidateFreeParkingAsync(revisions.ToArray()).GetAwaiter().GetResult();
                }
                if (price > 0)
                {
                    var payout = new ParkingPayout(ship.Identity, ship.OwnerAccount, ship.ParkingCharacter, price);
                    if (EntityManager.System<Content.Server._DeepLagoon.Economy.SectorEconomySystem>().Enabled) payout = PrepareEconomyPayout(payout);
                    _store.QueuePayout(payout);
                }

                RemoveParkedShip(grid, ship);
                ForgetFreeParkingAfterPaidSave(ship.Identity);
                Log.Info($"Sold parked shuttle {ship.Identity} for {price} credits to {ship.OwnerAccount}.");
            }
            catch (Exception e)
            {
                Log.Error($"Failed to settle parked shuttle {ship.Identity}: {e}");
            }
        }

        var remaining = snapshots.Values.Where(snapshot => !_activeShips.ContainsKey(snapshot.Identity))
            .Select(snapshot => new FreeParkingSettlement(snapshot,
                _store.FindFreePaidSlot(snapshot.Owner, Math.Max(0, snapshot.Category)).HasValue
                    ? FreeParkingDisposition.Settlement
                    : FreeParkingDisposition.Sale)).ToArray();
        if (remaining.Length > 0)
        {
            if (!_store.MarkFreeParkingDispositionsAsync(remaining).GetAwaiter().GetResult())
                throw new InvalidDataException("A round-end free-parking snapshot changed during settlement.");
            foreach (var settlement in remaining)
                ForgetFreeParkingAfterPaidSave(settlement.Snapshot.Identity);
        }

        RequestRecoveredParkingSaleScan();
        PayPendingSales();
    }

    private void QueueResidentParkingTransfer(EntityUid grid, ParkingShuttleComponent ship, Guid slot, int category,
        FreeParkingCapture? capture, FreeParkingSnapshot? backup)
    {
        if (backup is { } saved && (saved.Owner != ship.OwnerAccount || saved.OriginFaction != ship.OriginFaction))
            backup = null;

        if (backup != null && backup.Profile == ship.ParkingProfile && backup.Character == ship.ParkingCharacter &&
            capture?.Snapshot.Revision == backup.Revision && capture.Revisions is { } revisions)
        {
            var entities = Descendants(grid, IsParkingAudio).ToArray();
            if (entities.Length == revisions.Count &&
                entities.All(entity => revisions.TryGetValue(entity, out var revision) && MetaData(entity).EntityLastModifiedTick == revision))
            {
                QueueRoundEndParking(backup, FreeParkingDisposition.Settlement);
                return;
            }
        }

        try
        {
            if (ship.ParkingProfile <= 0)
            {
                var profile = _database.GetRecoveryProfile(ship.OwnerAccount, ship.ParkingCharacter);
                _economyTasks.BlockWaitOnTask(profile);
                ship.ParkingProfile = profile.GetAwaiter().GetResult() ??
                    throw new InvalidDataException("Parked shuttle has no owner profile.");
            }

            var snapshot = new FreeParkingSnapshot(ship.Identity, ship.OwnerAccount, ship.ParkingCharacter, Guid.NewGuid(),
                Name(grid), ship.OwnerName, category, ship.OriginalPrice, "", ship.ParkingProfile, ship.OriginFaction, ship.Vessel, _shift);
            var raw = SerializeSnapshotSteps(grid, recover: false, backgroundEncode: false, idleParking: true).Last()!;
            _store.BeginFreeParkingAsync(snapshot).GetAwaiter().GetResult();
            if (!_store.CommitFreeParkingAsync(snapshot, raw.Data, raw.RecoveryAssets ?? [], settleAtRoundEnd: true).GetAwaiter().GetResult())
                throw new InvalidDataException("Round-end free-parking snapshot changed during capture.");
            ForgetFreeParkingAfterPaidSave(ship.Identity);
        }
        catch (Exception error)
        {
            if (backup != null)
            {
                // Preserve the last complete revision and retry the paid write, even if the
                // originally available slot has since been taken.
                QueueRoundEndParking(backup, FreeParkingDisposition.Transfer);
                Log.Error($"Round-end capture failed for {ship.Identity}; revision {backup.Revision} retained: {error}");
                return;
            }

            Log.Warning($"Round-end free-parking capture failed for {ship.Identity}; trying the paid write directly: {error}");
            CheckEmpty(grid);
            var filtered = FilteredSnapshotSteps(grid, backgroundEncode: false, preserveUpgrades: true).Last()!;
            var plan = PrepareRoundEndSave(grid, ship.OwnerAccount, ship.ParkingCharacter, filtered);
            _store.SaveRoundEndAsync(ship.OwnerAccount, slot, plan.Stored, plan.Payout, null).GetAwaiter().GetResult();
            try { RecordPaidSave(plan); }
            catch (Exception accountingError) { Log.Error($"Paid parking transfer {ship.Identity} committed, but post-save accounting failed: {accountingError}"); }
            ForgetFreeParkingAfterPaidSave(ship.Identity);
        }
    }

    private void QueueRoundEndParking(FreeParkingSnapshot snapshot, FreeParkingDisposition disposition)
    {
        if (!_store.MarkFreeParkingDispositionAsync(snapshot, disposition).GetAwaiter().GetResult())
            throw new InvalidDataException($"Round-end parking snapshot {snapshot.Identity}/{snapshot.Revision} changed.");
        ForgetFreeParkingAfterPaidSave(snapshot.Identity);
    }

    private SavePlan PrepareRoundEndSave(EntityUid grid, Guid owner, int character, FilteredSnapshotResult snapshot)
    {
        var ship = Comp<ParkingShuttleComponent>(grid);
        CheckVoucherParkingAllowed(grid);
        if (ship.OwnerAccount != owner || ship.ParkingProfile <= 0 || string.IsNullOrEmpty(ship.OriginFaction))
            throw new InvalidDataException("Parked shuttle has no verified owner profile and origin.");

        var plan = PrepareSavePlan(grid, owner, character, Guid.Empty, snapshot);
        if (plan.Payout is { } payout && EntityManager.System<SectorEconomySystem>().Enabled)
            plan = AssignSaveReceipt(plan, payout, ship.ParkingProfile);
        return plan;
    }

    private void PayPendingSales()
    {
        if ((_saveWork?.Finish ?? _saveWork?.Commit) is { IsCompleted: false }) return;
        foreach (var payout in _store.PendingPayouts())
            PaySale(payout);
    }

    private bool PaySale(ParkingPayout payout)
    {
        if (payout.ProfileId > 0)
        {
            QueueEconomyPayout(payout);
            return false;
        }
        var user = new NetUserId(payout.Owner);
        try
        {
            if (_bank.CreditParkingSale(user, payout.Character, payout.Amount, payout.Id) is not { } credit)
                return false;

            EntityManager.System<NFAdventureRuleSystem>().RecordParkingBalance(user, credit.Character, credit.Balance);
            _store.FinishPayout(payout.Id);
            EntityManager.System<Content.Server._DeepLagoon.Procurement.ProcurementSystem>()
                .RecordParkingPayment(payout.Id, payout.Owner, payout.Character, payout.Amount, credit.Balance);
            return true;
        }
        catch (Exception e)
        {
            Log.Error($"Parking payout {payout.Id} for {user} is pending: {e}");
            return false;
        }
    }
}
