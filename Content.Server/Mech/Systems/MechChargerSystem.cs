using Content.Server.Construction;
using Content.Server.Mech.Components;
using Content.Server.Power.Components;
using Content.Server.Power.EntitySystems;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Damage;
using Content.Shared.FixedPoint;
using Robust.Shared.Containers;
using Content.Shared.Examine;
using Content.Shared.Interaction;
using Content.Shared.Mech;
using Content.Shared.Mech.Components;
using Content.Shared.Power;
using Content.Shared.Power.Components;

namespace Content.Server.Mech.Systems;

public sealed partial class MechChargerSystem : EntitySystem
{
    private const float Interval = 0.5f;
    private const string RepairSlot = "mech-repair";

    [Dependency] private DamageableSystem _damage = default!;
    [Dependency] private ItemSlotsSystem _slots = default!;
    [Dependency] private BatterySystem _battery = default!;
    [Dependency] private PowerNetSystem _powerNet = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private SharedAppearanceSystem _appearance = default!;
    [Dependency] private SharedInteractionSystem _interaction = default!;
    [Dependency] private SharedTransformSystem _transform = default!;

    private readonly HashSet<Entity<MechComponent>> _nearby = new();
    private readonly HashSet<EntityUid> _chargeClaims = new();
    private readonly List<(EntityUid Uid, MechChargerComponent Charger, ApcPowerReceiverComponent Power)>
        _idleStations = new();
    private readonly HashSet<EntityUid> _repaired = new();
    private readonly List<Entity<DamageableComponent>> _repairCandidates = new();
    private readonly List<Entity<DamageableComponent>> _damaged = new();
    private readonly List<ChargingTarget> _targets = new();
    private readonly List<(EntityUid Uid, MechChargerComponent Charger, ApcPowerReceiverComponent Power,
        int Start, int End, bool Underfunded)> _repairRequests = new();
    private float _elapsed;
    private long _chargeRequestOrder;

    private readonly record struct ChargingTarget(EntityUid Cell, BatteryComponent Battery, float Missing);

    public override void Initialize()
    {
        SubscribeLocalEvent<MechChargerComponent, ComponentStartup>(OnStartup);
        SubscribeLocalEvent<MechChargerComponent, RefreshPartsEvent>(OnPartsRefreshed);
        SubscribeLocalEvent<MechChargerComponent, ExaminedEvent>(OnExamined);
        SubscribeLocalEvent<MechChargerComponent, AnchorStateChangedEvent>(OnAnchorChanged);
        SubscribeLocalEvent<MechChargerComponent, PowerChangedEvent>(OnPowerChanged);
        SubscribeLocalEvent<MechChargerComponent, EntRemovedFromContainerMessage>(OnRemoved);
    }

    private void OnRemoved(EntityUid uid, MechChargerComponent charger, EntRemovedFromContainerMessage ev)
    {
        if (ev.Container.ID != RepairSlot || TerminatingOrDeleted(uid))
            return;

        if (TryComp<ApcPowerReceiverComponent>(uid, out var power))
            power.Load = Math.Max(0, power.Load - charger.RepairLoad);
        charger.RepairLoad = 0;
        charger.WaitingForRepairPower = false;
        SetRepairing(uid, charger, false);
    }

    private static float RepairRate(MechChargerComponent charger)
    {
        var rates = charger.RepairRates;
        var index = Math.Clamp(charger.CapacitorTier - 1, 0, rates.Length - 1);
        var lower = (int)index;
        return rates[lower] + (rates[(int)MathF.Ceiling(index)] - rates[lower]) * (index - lower);
    }

    private static float ChargeRate(MechChargerComponent charger) =>
        charger.BaseChargeRate + charger.ChargeRatePerTier * (charger.CapacitorTier - 1f);

    private void OnPartsRefreshed(EntityUid uid, MechChargerComponent charger, RefreshPartsEvent args)
    {
        var tiers = 0;
        var count = 0;
        foreach (var state in args.Parts)
        {
            if (state.Part.PartType.Id != "Capacitor")
                continue;

            var tier = MechUpgradesComponent.GetTier(state.Part.Rating);
            var quantity = state.Quantity();
            tiers += tier * quantity;
            count += quantity;
        }

        charger.CapacitorTier = count > 0 ? (float)tiers / count : 1f;
    }

    private void OnStartup(EntityUid uid, MechChargerComponent charger, ComponentStartup args)
    {
        if (TryComp<ApcPowerReceiverComponent>(uid, out var power))
            SetInactive(uid, charger, power);
    }

    private void OnAnchorChanged(EntityUid uid, MechChargerComponent charger, ref AnchorStateChangedEvent args)
    {
        if (TryComp<ApcPowerReceiverComponent>(uid, out var power))
            SetInactive(uid, charger, power);
    }

    private void OnPowerChanged(EntityUid uid, MechChargerComponent charger, ref PowerChangedEvent args)
    {
        if (TryComp<ApcPowerReceiverComponent>(uid, out var power) && !CanOperate(uid, charger, power))
            SetInactive(uid, charger, power);
    }

    private void OnExamined(EntityUid uid, MechChargerComponent charger, ExaminedEvent args)
    {
        var status = charger.State switch
        {
            MechChargerState.Idle => "mech-charger-state-idle",
            MechChargerState.Charging => "mech-charger-state-charging",
            MechChargerState.Unpowered => "mech-charger-state-unpowered",
            _ => "mech-charger-state-off",
        };
        args.PushMarkup(Loc.GetString("mech-charger-examine",
            ("status", Loc.GetString(status)), ("range", charger.Range),
            ("count", charger.ChargingCount), ("rate", MathF.Round(ChargeRate(charger), 1)),
            ("tier", MathF.Round(charger.CapacitorTier, 1))));
        if (_slots.GetItemOrNull(uid, RepairSlot) == null)
        {
            args.PushMarkup(Loc.GetString("mech-repair-missing"));
            return;
        }

        var repair = charger.State is MechChargerState.Off or MechChargerState.Unpowered ? status :
            charger.Repairing ? "mech-repair-active" :
            charger.WaitingForRepairPower ? "mech-repair-insufficient" :
            charger.HullInRange ? "mech-repair-finished" : "mech-charger-state-idle";
        args.PushMarkup(Loc.GetString("mech-repair-examine",
            ("rate", RepairRate(charger)), ("status", Loc.GetString(repair))));
    }

    public override void Update(float frameTime)
    {
        _elapsed += frameTime;
        if (_elapsed < Interval)
            return;

        _elapsed %= Interval;
        _chargeClaims.Clear();
        _repaired.Clear();
        var query = EntityQueryEnumerator<MechChargerComponent, ApcPowerReceiverComponent>();
        while (query.MoveNext(out var uid, out var charger, out var power))
        {
            if (!CanOperate(uid, charger, power))
                SetInactive(uid, charger, power);
            else if (power.NeedsPower && power.PowerReceived <= charger.IdlePower)
                _idleStations.Add((uid, charger, power));
            else
                ChargeNearby(uid, charger, power);
        }

        // Powered stations have already claimed their cells. Among idle stations, let the
        // least recent requester try first so a starved APC cannot monopolize a shared mech.
        if (_idleStations.Count > 1)
            _idleStations.Sort(static (a, b) => a.Charger.LastChargeRequest.CompareTo(b.Charger.LastChargeRequest));
        foreach (var (uid, charger, power) in _idleStations)
        {
            if (!TerminatingOrDeleted(uid) && CanOperate(uid, charger, power))
                ChargeNearby(uid, charger, power);
        }
        _idleStations.Clear();

        // Publish every station's charging demand before reserving optional power.
        // GetNetworkSparePower includes the requests already admitted on the same APC.
        foreach (var (uid, charger, power, start, end, underfunded) in _repairRequests)
        {
            if (TerminatingOrDeleted(uid) || !CanOperate(uid, charger, power) ||
                _slots.GetItemOrNull(uid, RepairSlot) == null)
                continue;

            var demand = 0f;
            for (var i = start; i < end; i++)
            {
                var target = _repairCandidates[i];
                if (_repaired.Contains(target.Owner) || TerminatingOrDeleted(target.Owner))
                    continue;
                _damaged.Add(target);
                demand += target.Comp.TotalDamage.Float();
            }

            RepairNearby(uid, charger, power, demand, underfunded);
            _damaged.Clear();
        }
        _repairCandidates.Clear();
        _repairRequests.Clear();
        _chargeClaims.Clear();
        _repaired.Clear();
    }

    private bool CanOperate(EntityUid uid, MechChargerComponent charger, ApcPowerReceiverComponent power) =>
        Transform(uid).Anchored && !power.PowerDisabled && charger.BaseChargeRate > 0f &&
        (!power.NeedsPower || power.PowerReceived >= charger.IdlePower);

    private void SetInactive(EntityUid uid, MechChargerComponent charger, ApcPowerReceiverComponent power)
    {
        charger.ChargingCount = 0;
        charger.RepairLoad = 0;
        charger.WaitingForRepairPower = false;
        charger.HullInRange = false;
        SetRepairing(uid, charger, false);
        var off = power.PowerDisabled || !Transform(uid).Anchored;
        power.Load = off ? 0f : charger.IdlePower;
        SetState(uid, charger, off ? MechChargerState.Off :
            CanOperate(uid, charger, power) ? MechChargerState.Idle : MechChargerState.Unpowered);
    }

    private void ChargeNearby(EntityUid uid, MechChargerComponent charger, ApcPowerReceiverComponent power)
    {
        var origin = _transform.GetMapCoordinates(uid);
        _lookup.GetEntitiesInRange(origin, charger.Range, _nearby, LookupFlags.Dynamic | LookupFlags.Sundries);
        var demand = 0f;
        var start = _repairCandidates.Count;
        var repair = _slots.GetItemOrNull(uid, RepairSlot) != null;
        charger.HullInRange = false;
        foreach (var (mech, component) in _nearby)
        {
            if (component.Broken || TerminatingOrDeleted(mech) || EntityManager.IsQueuedForDeletion(mech))
                continue;

            var cell = component.BatterySlot.ContainedEntity;
            var battery = CompOrNull<BatteryComponent>(cell);
            var charging = !_chargeClaims.Contains(mech) && cell is { } id && battery != null &&
                battery.CurrentCharge < battery.MaxCharge && _battery.CanRecharge(id);
            if (!repair && !charging)
                continue;

            var target = _transform.GetMapCoordinates(mech);
            if (!_interaction.InRangeUnobstructed(origin, target, charger.Range, predicate: hit => hit == uid || hit == mech))
                continue;

            if (repair && TryComp<DamageableComponent>(mech, out var hull))
            {
                charger.HullInRange = true;
                if (hull.TotalDamage > 0)
                    _repairCandidates.Add((mech, hull));
            }

            if (!charging || cell is not { } batteryId || battery == null)
                continue;

            var missing = battery.MaxCharge - battery.CurrentCharge;
            // Claim when requesting power, even during the first interval before delivery.
            _chargeClaims.Add(mech);
            _targets.Add(new(batteryId, battery, missing));
            demand += missing;
        }
        _nearby.Clear();

        var rate = ChargeRate(charger);
        var budget = rate * Interval;
        var activePower = Math.Max(1f, charger.BaseActivePower * (rate / charger.BaseChargeRate) - charger.IdlePower);
        var received = power.NeedsPower ? Math.Clamp((power.PowerReceived - charger.IdlePower) / activePower, 0f, 1f) : 1f;
        var underfunded = power.NeedsPower && power.PowerReceived < power.Load;
        charger.RepairLoad = 0;
        power.Load = charger.IdlePower + activePower * Math.Min(demand / budget, 1f);
        if (demand > 0)
            charger.LastChargeRequest = ++_chargeRequestOrder;

        var remaining = budget * received;
        charger.ChargingCount = 0;
        // Fill the smallest deficits first so a nearly full mech does not waste its share.
        _targets.Sort(static (a, b) => a.Missing.CompareTo(b.Missing));
        for (var i = 0; i < _targets.Count && remaining > 0f; i++)
        {
            var target = _targets[i];
            var amount = Math.Min(target.Missing, remaining / (_targets.Count - i));
            if (!_battery.TrySetCharge(target.Cell, target.Battery.CurrentCharge + amount, target.Battery))
                continue;

            remaining -= amount;
            charger.ChargingCount++;
        }
        _targets.Clear();

        charger.WaitingForRepairPower = false;
        if (_repairCandidates.Count > start)
            _repairRequests.Add((uid, charger, power, start, _repairCandidates.Count, underfunded));
        else
            SetRepairing(uid, charger, false);
        SetState(uid, charger, charger.ChargingCount > 0 ? MechChargerState.Charging : MechChargerState.Idle);
    }

    private void RepairNearby(EntityUid uid, MechChargerComponent charger, ApcPowerReceiverComponent power,
        float repairDemand, bool underfunded)
    {
        // Only spend power actually delivered above the charging load.
        var repairBudget = Math.Min(repairDemand, RepairRate(charger) * Interval);
        var watts = repairBudget / Interval * charger.WattsPerRepair;
        var funded = !power.NeedsPower || power.PowerReceived >= power.Load + watts;
        var repaired = funded && repairBudget > 0 ? Repair((FixedPoint2)repairBudget).Float() : 0f;
        charger.WaitingForRepairPower = !funded && repairBudget > 0;
        SetRepairing(uid, charger, repaired > 0);

        var next = Math.Min(repairBudget, repairDemand - repaired);
        if (next <= 0 || underfunded || funded && repaired <= 0)
            return;

        var request = next / Interval * charger.WattsPerRepair;
        if (power.NeedsPower)
        {
            var spare = power.Provider?.Net is { } net
                ? _powerNet.GetNetworkSparePower(net)
                : power.PowerReceived - power.Load;
            if (spare < request)
                return;
        }

        charger.RepairLoad = request;
        power.Load += request;
        // Claim the targets even on the first cycle while waiting for APC delivery.
        foreach (var target in _damaged)
            _repaired.Add(target.Owner);
    }

    private FixedPoint2 Repair(FixedPoint2 budget)
    {
        _damaged.Sort(static (a, b) => a.Comp.TotalDamage.CompareTo(b.Comp.TotalDamage));
        var initial = budget;
        for (var i = 0; i < _damaged.Count && budget > 0; i++)
        {
            var (uid, hull) = _damaged[i];
            if (TerminatingOrDeleted(uid) || EntityManager.IsQueuedForDeletion(uid) ||
                !TryComp<MechComponent>(uid, out var mech) || mech.Broken)
                continue;

            var share = budget / (_damaged.Count - i);
            var healing = new DamageSpecifier();
            foreach (var (type, value) in hull.Damage.DamageDict)
            {
                if (value <= 0)
                    continue;
                var amount = FixedPoint2.Min(value, share);
                healing.DamageDict[type] = -amount;
                share -= amount;
                if (share <= 0)
                    break;
            }

            var delta = _damage.TryChangeDamage(uid, healing, ignoreResistances: true,
                interruptsDoAfters: false, damageable: hull, ignoreGlobalModifiers: true);
            if (delta == null || delta.GetTotal() >= 0)
                continue;

            budget += delta.GetTotal();
            _repaired.Add(uid);
        }
        return initial - budget;
    }

    private void SetRepairing(EntityUid uid, MechChargerComponent charger, bool repairing)
    {
        if (charger.Repairing == repairing)
            return;

        charger.Repairing = repairing;
        _appearance.SetData(uid, MechChargerVisuals.Repairing, repairing);
    }

    private void SetState(EntityUid uid, MechChargerComponent charger, MechChargerState state)
    {
        if (charger.State == state)
            return;

        charger.State = state;
        _appearance.SetData(uid, MechChargerVisuals.State, state);
    }
}
