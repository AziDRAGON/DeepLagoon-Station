using System.Numerics;
using Content.Server._Mono.Projectiles.TargetSeeking;
using Content.Shared.Damage;
using Content.Shared.Mech;
using Content.Shared.Mech.Components;
using Content.Shared.Mech.Equipment.Components;
using Content.Shared.Projectiles;
using Content.Shared.Tag;
using Content.Shared.Power.Components;
using Content.Shared.Weapons.Ranged.Systems;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Player;

namespace Content.Server.Mech.Systems;

[ByRefEvent]
public readonly record struct MechShieldImpact(float Amount, bool Collapsed, EntityUid? Tool, EntityUid? Origin);

public sealed class MechCombatFeedbackSystem : EntitySystem
{
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedPhysicsSystem _physics = default!;
    [Dependency] private TagSystem _tags = default!;

    private readonly Dictionary<EntityUid, MechCombatPulse> _pending = new();
    private float _elapsed;

    public override void Initialize()
    {
        SubscribeLocalEvent<MechUpgradesComponent, DamageChangedEvent>(OnDamage, before: [typeof(MechSystem)]);
        SubscribeLocalEvent<MechUpgradesComponent, MechShieldImpact>(OnShield);
        SubscribeLocalEvent<MechUpgradesComponent, EntityStartedBeingSeekedTargetEvent>(OnLock);
        SubscribeLocalEvent<BatteryComponent, GunShotEvent>(OnShot);
        SubscribeLocalEvent<MechPilotComponent, ComponentRemove>(OnExit);
    }

    private void OnExit(EntityUid uid, MechPilotComponent pilot, ComponentRemove args)
    {
        if (_pending.TryGetValue(pilot.Mech, out var pulse) && pulse.Pilot == GetNetEntity(uid))
            _pending.Remove(pilot.Mech);
    }

    private MechCombatPulse? Batch(EntityUid uid)
    {
        if (!TryComp<MechComponent>(uid, out var mech) || mech.Broken ||
            mech.PilotSlot?.ContainedEntity is not { } pilot || !HasComp<ActorComponent>(pilot))
            return null;

        var recipient = GetNetEntity(pilot);
        if (!_pending.TryGetValue(uid, out var pulse) || pulse.Pilot != recipient)
            _pending[uid] = pulse = new MechCombatPulse(GetNetEntity(uid), recipient);
        return pulse;
    }

    private void OnDamage(EntityUid uid, MechUpgradesComponent upgrades, DamageChangedEvent args)
    {
        if (!TryComp<MechComponent>(uid, out var mech))
            return;

        // Run before MechSystem applies the new hull state. Matches its integrity
        // calculation even when a caller changed total damage without a DamageDelta.
        var max = mech.MaxIntegrity.Float();
        var next = Math.Clamp(max - args.Damageable.TotalDamage.Float(), 0f, max);
        var damage = mech.Integrity.Float() - next;
        if (damage <= 0f || Batch(uid) is not { } pulse)
            return;

        pulse.HullDamage += damage;
        pulse.HullSource += Source(uid, args.Tool, args.Origin) * damage;
    }

    private void OnShield(Entity<MechUpgradesComponent> ent, ref MechShieldImpact hit)
    {
        if (Batch(ent.Owner) is not { } pulse)
            return;

        pulse.ShieldDamage += hit.Amount;
        pulse.Collapsed |= hit.Collapsed;
        pulse.ShieldSource += Source(ent.Owner, hit.Tool, hit.Origin) * hit.Amount;
    }

    private Vector2 Source(EntityUid mech, EntityUid? tool, EntityUid? origin)
    {
        if (tool is { } projectile && HasComp<ProjectileComponent>(projectile) &&
            HasComp<PhysicsComponent>(projectile))
        {
            var incoming = _physics.GetMapLinearVelocity(mech) - _physics.GetMapLinearVelocity(projectile);
            if (incoming.LengthSquared() > 0.001f)
                return Vector2.Normalize(incoming);
        }

        if (origin is not { } source || !Exists(source) || Transform(source).MapID != Transform(mech).MapID)
            return Vector2.Zero;

        return Unit(_transform.GetWorldPosition(source) - _transform.GetWorldPosition(mech));
    }

    private static Vector2 Unit(Vector2 direction) =>
        direction.LengthSquared() > 0.001f ? Vector2.Normalize(direction) : Vector2.Zero;

    private void OnShot(Entity<BatteryComponent> gun, ref GunShotEvent shot)
    {
        if (!TryComp<MechEquipmentComponent>(gun.Owner, out var equipment) ||
            equipment.EquipmentOwner is not { } mech || !HasComp<MechUpgradesComponent>(mech) ||
            Batch(mech) is not { } pulse)
            return;

        var strength = _tags.HasTag(gun.Owner, "HeavyMechMount") ? 1f :
            _tags.HasTag(gun.Owner, "MediumMechMount") ? 0.55f : 0.28f;
        if (strength < pulse.Recoil)
            return;

        pulse.Recoil = strength;
        pulse.Aim = Unit(_transform.ToMapCoordinates(shot.ToCoordinates).Position - _transform.GetWorldPosition(mech));
    }

    private void OnLock(Entity<MechUpgradesComponent> ent, ref EntityStartedBeingSeekedTargetEvent args)
    {
        if (!args.Exposed || !TryComp<ProjectileComponent>(args.Seeker.Owner, out var projectile) ||
            projectile.Shooter is not { } shooter || shooter == ent.Owner ||
            Comp<MechComponent>(ent).PilotSlot.ContainedEntity is not { } pilot || shooter == pilot ||
            Batch(ent.Owner) is not { } pulse)
            return;

        pulse.Locked = true;
        pulse.LockSource = Source(ent.Owner, null, args.Seeker.Owner);
    }

    public override void Update(float frameTime)
    {
        _elapsed += frameTime;
        if (_elapsed < 0.1f)
            return;

        _elapsed %= 0.1f;
        foreach (var (uid, pulse) in _pending)
        {
            if (TryComp<MechComponent>(uid, out var mech) && !mech.Broken &&
                mech.PilotSlot.ContainedEntity is { } pilot && GetNetEntity(pilot) == pulse.Pilot &&
                TryComp<ActorComponent>(pilot, out var actor))
                RaiseNetworkEvent(pulse, actor.PlayerSession);
        }
        _pending.Clear();
    }
}
