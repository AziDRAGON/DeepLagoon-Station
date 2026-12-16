using Content.Shared.Chemistry.Components;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Examine;
using Content.Shared.FixedPoint;
using Content.Shared.Interaction;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Components;

namespace Content.Server._DeepLagoon.CryptoFarm;

public sealed partial class CryptoFarmSystem
{
    private const string LubricantReagent = "SpaceLube";
    private const string CoolantReagent = "DLCryptoSyntheticCoolant";
    private const double CoolantEpsilon = 0.0000001;
    [Dependency] private SharedSolutionContainerSystem _coolantSolutions = default!;

    /// <summary>
    /// Called inside the existing active ItemMiner loop, after power and anchoring checks.
    /// Store fractional units to avoid losing precision every simulation tick.
    /// Ordinary lubricant is used first. No additional per-entity timer or Update is needed.
    /// </summary>
    public static bool ConsumeCoolant(CryptoFarmComponent farm, double seconds, CryptoFarmSettings? settings = null)
    {
        var balance = settings ?? CryptoFarmSettings.Default;
        var available = farm.GetRemainingCoolantSeconds(balance);
        if (!double.IsFinite(seconds) || seconds < 0 || available <= CoolantEpsilon)
            return false;
        if (seconds == 0)
            return true;

        var canCompleteFrame = seconds <= available + CoolantEpsilon;
        var lubricantUsed = Math.Min(farm.LubricantUnits, seconds / balance.LubricantSecondsPerUnit);
        farm.LubricantUnits = Math.Max(0, farm.LubricantUnits - lubricantUsed);
        seconds = Math.Max(0, seconds - lubricantUsed * balance.LubricantSecondsPerUnit);
        farm.CoolantUnits = Math.Max(0, farm.CoolantUnits - seconds / balance.CoolantSecondsPerUnit);

        if (farm.GetRemainingCoolantSeconds(balance) <= CoolantEpsilon)
        {
            farm.LubricantUnits = 0;
            farm.CoolantUnits = 0;
        }
        return canCompleteFrame;
    }

    private bool TryRefuel(EntityUid uid, CryptoFarmComponent farm, InteractUsingEvent args)
    {
        // Only normal, manually held solution-transfer containers can refill this reservoir.
        if (!TryComp<SolutionTransferComponent>(args.Used, out var transfer) || !transfer.CanSend ||
            !_coolantSolutions.TryGetDrainableSolution(args.Used, out var source, out var solution))
            return false;

        args.Handled = true;
        if (!_hands.IsHolding(args.User, args.Used, out _) ||
            !_interaction.InRangeUnobstructed(args.User, uid) ||
            !TryComp<MobStateComponent>(args.User, out var state) || state.CurrentState != MobState.Alive)
            return true;

        var attempt = new SolutionTransferAttemptEvent(args.Used, uid);
        RaiseLocalEvent(args.Used, ref attempt);
        if (attempt.CancelReason is { } reason)
        {
            _popups.PopupEntity(reason, uid, args.User);
            return true;
        }

        if (solution.Volume <= 0)
        {
            CoolantPopup("source-empty", uid, args.User);
            return true;
        }

        var lubricant = solution.GetTotalPrototypeQuantity(LubricantReagent);
        var coolant = solution.GetTotalPrototypeQuantity(CoolantReagent);
        if (lubricant + coolant != solution.Volume)
        {
            CoolantPopup("invalid", uid, args.User);
            return true;
        }

        // Round available volume down to the solution system's hundredth-unit precision.
        // Never round up: a fractional remaining amount must not overfill the reservoir.
        var free = Math.Max(0, GetSettings().Capacity - farm.CoolantVolume);
        var capacity = FixedPoint2.FromHundredths((int)Math.Floor(free * 100 + 0.00000001));
        if (capacity <= 0)
        {
            CoolantPopup("full", uid, args.User);
            return true;
        }
        var amount = FixedPoint2.Min(capacity, FixedPoint2.Min(solution.Volume, transfer.TransferAmount));
        if (amount <= 0)
            return true;

        // Split the real solution: credit only what was actually removed, including mixed liquids.
        var removed = _coolantSolutions.SplitSolution(source.Value, amount);
        farm.LubricantUnits += removed.GetTotalPrototypeQuantity(LubricantReagent).Double();
        farm.CoolantUnits += removed.GetTotalPrototypeQuantity(CoolantReagent).Double();
        _popups.PopupEntity(Loc.GetString("dl-crypto-farm-coolant-filled", ("amount", removed.Volume)), uid, args.User);
        return true;
    }

    private void ExamineCoolant(CryptoFarmComponent farm, ExaminedEvent args)
    {
        var balance = GetSettings();
        var remaining = farm.GetRemainingCoolantSeconds(balance);
        args.PushText(Loc.GetString("dl-crypto-farm-coolant-status",
            ("volume", Math.Round(farm.CoolantVolume, 2)),
            ("capacity", Math.Round(balance.Capacity, 2)),
            ("lubricant", Math.Round(farm.LubricantUnits, 2)),
            ("coolant", Math.Round(farm.CoolantUnits, 2)),
            ("minutes", (int)Math.Ceiling(remaining / 60))));
        if (remaining <= CoolantEpsilon)
            args.PushText(Loc.GetString("dl-crypto-farm-coolant-empty"));
        else if (farm.CoolantVolume < balance.Capacity * 0.2)
            args.PushText(Loc.GetString("dl-crypto-farm-coolant-low"));
    }

    private void CoolantPopup(string key, EntityUid uid, EntityUid user)
        => _popups.PopupEntity(Loc.GetString("dl-crypto-farm-coolant-" + key), uid, user);
}
