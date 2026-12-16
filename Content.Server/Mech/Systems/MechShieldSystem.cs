using Content.Server.Mech.Components;
using Content.Shared.Construction.Components;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Damage;
using Content.Shared.FixedPoint;
using Content.Shared.Mech;
using Content.Shared.Mech.Components;
using Content.Shared.Projectiles;
using Content.Shared.Weapons.Hitscan.Components;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Containers;
using Robust.Shared.Timing;
using static Content.Shared.Mech.Components.MechShieldState;

namespace Content.Server.Mech.Systems;

public sealed class MechShieldSystem : EntitySystem
{
    private const float Interval = 0.5f;
    [Dependency] private ItemSlotsSystem _slots = default!;
    [Dependency] private MechSystem _mechs = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private SharedAudioSystem _audio = default!;

    private float _elapsed;

    public override void Initialize()
    {
        // Saved, already map-initialized mechs also need their installed parts resolved.
        SubscribeLocalEvent<MechUpgradesComponent, ComponentStartup>((uid, comp, _) => Refresh((uid, comp)));
        SubscribeLocalEvent<MechUpgradesComponent, EntInsertedIntoContainerMessage>((uid, comp, ev) =>
        {
            if (ev.Container.ID is MechUpgradesComponent.CapacitorSlot or MechUpgradesComponent.ShieldSlot)
                Refresh((uid, comp));
        });
        SubscribeLocalEvent<MechUpgradesComponent, EntRemovedFromContainerMessage>(OnRemoved);
        SubscribeLocalEvent<MechUpgradesComponent, MechShieldSetMessage>(OnSetShield);
        SubscribeLocalEvent<MechUpgradesComponent, BeforeDamageChangedEvent>(OnDamage);
    }

    private bool Generator(EntityUid uid,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out MechShieldGeneratorComponent? gen) =>
        TryComp(_slots.GetItemOrNull(uid, MechUpgradesComponent.ShieldSlot), out gen);

    private void Refresh(Entity<MechUpgradesComponent> ent)
    {
        var part = _slots.GetItemOrNull(ent, MechUpgradesComponent.CapacitorSlot);
        var tier = TryComp<MachinePartComponent>(part, out var capacitor)
            ? MechUpgradesComponent.GetTier(capacitor.Rating)
            : 0;
        if (tier != ent.Comp.Tier)
        {
            ent.Comp.Tier = tier;
            Dirty(ent);
        }

        if (!Generator(ent, out var gen))
        {
            Publish(ent, null, Missing);
            return;
        }

        gen.Remaining ??= gen.Capacity;
        Publish(ent, gen, ent.Comp.State == Missing ? Off : ent.Comp.State);
    }

    private void OnRemoved(EntityUid uid, MechUpgradesComponent comp, EntRemovedFromContainerMessage ev)
    {
        if (TerminatingOrDeleted(uid))
            return;

        if (ev.Container.ID is MechUpgradesComponent.CapacitorSlot or MechUpgradesComponent.ShieldSlot)
            Refresh((uid, comp));
        else if (comp.Enabled && TryComp<MechComponent>(uid, out var mech) &&
                 (ev.Container == mech.PilotSlot || ev.Container == mech.BatterySlot) && Generator(uid, out var gen))
            Publish((uid, comp), gen, Off);
    }

    private void OnSetShield(EntityUid uid, MechUpgradesComponent comp, MechShieldSetMessage msg)
    {
        var mech = Comp<MechComponent>(uid);
        if (!Equals(msg.UiKey, MechUiKey.Key) || mech.Broken ||
            mech.PilotSlot.ContainedEntity != msg.Actor || comp.Enabled == msg.Enabled ||
            !Generator(uid, out var gen))
            return;

        if (!msg.Enabled)
            Publish((uid, comp), gen, Off);
        else if (PayUpkeep((uid, comp), mech, gen))
            Publish((uid, comp), gen, gen.Collapsed ? Broken : Active,
                gen.Collapsed ? MechShieldEffect.None : MechShieldEffect.Activate);
    }

    private bool PayUpkeep(Entity<MechUpgradesComponent> ent, MechComponent mech, MechShieldGeneratorComponent gen)
    {
        if (!Spend(ent, mech, gen.IdlePerSecond * Interval, ent.Comp.ShieldUpkeepFactor))
            return false;

        gen.NextDrain = _timing.CurTime + TimeSpan.FromSeconds(Interval);
        return true;
    }

    private bool Spend(Entity<MechUpgradesComponent> ent, MechComponent mech, float amount, float factor,
        bool regeneration = false)
    {
        if (!mech.Broken && mech.PilotSlot.ContainedEntity != null &&
            _mechs.TryChangeEnergy(ent, -FixedPoint2.Max(0.01f, (FixedPoint2)(amount * factor)), mech))
            return true;

        if (Generator(ent, out var gen))
            Publish(ent, gen, regeneration ? ent.Comp.State : NoPower, regenerationPaused: regeneration);
        return false;
    }

    private void OnDamage(Entity<MechUpgradesComponent> ent, ref BeforeDamageChangedEvent args)
    {
        if (args.Cancelled || ent.Comp.State == Missing ||
            (args.OriginFlag != DamageableSystem.DamageOriginFlag.Explosion &&
             !HasComp<ProjectileComponent>(args.Tool) && !HasComp<HitscanBasicDamageComponent>(args.Tool)))
            return;

        var damage = args.ReplacementDamage ?? args.Damage;
        var raw = damage.GetTotal().Float();
        if (raw <= 0 || !Generator(ent, out var gen))
            return;

        // A mounted, depleted generator cannot wait out its cooldown under fire by toggling off.
        gen.RechargeAt = _timing.CurTime + (gen.Collapsed ? gen.RecoveryDelay : gen.HitDelay);
        if (!ent.Comp.Enabled)
            return;
        if (gen.Collapsed)
        {
            Publish(ent, gen, Broken);
            return;
        }

        var hp = gen.Remaining ?? gen.Capacity;
        var breach = raw >= gen.BreachThreshold;
        var absorbed = breach ? raw * (1 - gen.BreachLeak) * hp / gen.Capacity : Math.Min(hp, raw);
        if (!Spend(ent, Comp<MechComponent>(ent), absorbed * gen.EnergyPerDamage, ent.Comp.ShieldFactor))
            return;

        gen.Remaining = breach ? 0 : hp - absorbed;
        gen.Collapsed = gen.Remaining <= 0;
        if (gen.Collapsed)
            gen.RechargeAt = _timing.CurTime + gen.RecoveryDelay;

        if (absorbed >= raw)
            args.Cancelled = true;
        else
            args.ReplacementDamage = damage * (1 - absorbed / raw);

        var hit = new MechShieldImpact(absorbed, gen.Collapsed, args.Tool, args.Origin);
        RaiseLocalEvent(ent.Owner, ref hit);
        Publish(ent, gen, gen.Collapsed ? Broken : Active,
            gen.Collapsed ? MechShieldEffect.Collapse : MechShieldEffect.Hit);
    }

    public override void Update(float frameTime)
    {
        _elapsed += frameTime;
        if (_elapsed < Interval)
            return;
        _elapsed %= Interval;

        var query = EntityQueryEnumerator<MechUpgradesComponent, MechComponent>();
        while (query.MoveNext(out var uid, out var upgrades, out var mech))
        {
            if (!upgrades.Enabled || !Generator(uid, out var gen))
                continue;

            Entity<MechUpgradesComponent> ent = (uid, upgrades);
            if (mech.Broken || mech.PilotSlot.ContainedEntity == null)
            {
                Publish(ent, gen, Off);
                continue;
            }

            // A half-second interval can alternate between adjacent tick counts.
            if (_timing.CurTime + _timing.TickPeriod < gen.NextDrain || !PayUpkeep(ent, mech, gen) ||
                _timing.CurTime < gen.RechargeAt || gen.Remaining is not { } hp || hp >= gen.Capacity)
                continue;

            var amount = Math.Min(gen.Capacity - hp, gen.RegenPerSecond * Interval);
            if (!Spend(ent, mech, amount * gen.EnergyPerRegen, upgrades.ShieldFactor, regeneration: true))
                continue;

            gen.Remaining = hp + amount;
            if (gen.Remaining < gen.Capacity)
                Publish(ent, gen, Recovering);
            else
            {
                gen.Collapsed = false;
                Publish(ent, gen, Active, MechShieldEffect.Restored);
            }
        }
    }

    private void Publish(Entity<MechUpgradesComponent> ent, MechShieldGeneratorComponent? gen,
        MechShieldState state, MechShieldEffect effect = MechShieldEffect.None, bool regenerationPaused = false)
    {
        var comp = ent.Comp;
        var current = (int)MathF.Ceiling(gen?.Remaining ?? 0);
        var maximum = (int)(gen?.Capacity ?? 0);
        if (comp.State == state && comp.Shield == current && comp.Maximum == maximum &&
            comp.RegenerationPaused == regenerationPaused && effect == MechShieldEffect.None)
            return;

        comp.State = state;
        comp.RegenerationPaused = regenerationPaused;
        comp.Shield = current;
        comp.Maximum = maximum;
        if (!comp.Enabled)
            comp.Effect = MechShieldEffect.None;
        else if (gen != null && effect != MechShieldEffect.None &&
                 (effect == MechShieldEffect.Collapse || _timing.CurTime >= gen.NextEffect))
        {
            comp.Effect = effect;
            comp.EffectAt = _timing.CurTime;
            gen.NextEffect = _timing.CurTime + gen.EffectInterval;
            if (effect != MechShieldEffect.Hit)
            {
                var sound = effect == MechShieldEffect.Collapse
                    ? "/Audio/Effects/teleport_departure.ogg"
                    : "/Audio/Effects/teleport_arrival.ogg";
                _audio.PlayPvs(new SoundPathSpecifier(sound), ent, AudioParams.Default.WithVolume(-8));
            }
        }

        Dirty(ent);
    }
}
