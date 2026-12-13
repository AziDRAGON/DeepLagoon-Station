using Content.Server.Mech.Equipment.Components;
using Content.Server.Mech.Systems;
using Content.Server.Power.EntitySystems;
using Content.Shared._Mono.ArmorPiercing;
using Content.Shared.Damage;
using Content.Shared.Mech.Components;
using Content.Shared.Mech.EntitySystems;
using Content.Shared.Mech.Equipment.Components;
using Content.Shared.Power.Components;
using Content.Shared.Projectiles;
using Content.Shared.Weapons.Ranged.Events;
using Content.Shared.Weapons.Ranged.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Spawners;

namespace Content.Server.Mech.Equipment.EntitySystems;
public sealed partial class MechGunSystem : EntitySystem
{
    [Dependency] private MechSystem _mech = default!;
    [Dependency] private BatterySystem _battery = default!;
    [Dependency] private SharedPhysicsSystem _physics = default!;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<MechEquipmentComponent, HandleMechEquipmentBatteryEvent>(OnHandleMechEquipmentBattery);
        SubscribeLocalEvent<MechEquipmentComponent, AmmoShotEvent>(OnAmmoShot);
        SubscribeLocalEvent<MechArmoredHullDamageComponent, ProjectileHitEvent>(OnArmoredHullHit);
    }

    private void OnArmoredHullHit(EntityUid uid, MechArmoredHullDamageComponent component, ref ProjectileHitEvent args)
    {
        if (!TryComp<ArmorThicknessComponent>(args.Target, out var armor) || armor.CanBePierced ||
            Transform(args.Target).GridUid == null || !args.Damage.DamageDict.TryGetValue("Structural", out var structural))
            return;

        var damage = new DamageSpecifier(args.Damage);
        damage.DamageDict["Structural"] = structural + component.StructuralBonus;
        args.Damage = damage;
    }

    private void OnAmmoShot(EntityUid uid, MechEquipmentComponent weapon, AmmoShotEvent args)
    {
        if (weapon.ProjectileRange is not { } range)
            return;

        foreach (var projectile in args.FiredProjectiles)
        {
            if (!TryComp<TimedDespawnComponent>(projectile, out var despawn))
                continue;

            // Use launch speed in the map frame, including inherited mech velocity.
            var speed = _physics.GetMapLinearVelocity(projectile).Length();
            if (speed > 0.01f)
                despawn.Lifetime = range / speed;
        }
    }

    // Mono: changed
    private void OnHandleMechEquipmentBattery(EntityUid uid, MechEquipmentComponent component, HandleMechEquipmentBatteryEvent args)
    {
        if (!component.EquipmentOwner.HasValue
            || !TryComp<MechComponent>(component.EquipmentOwner.Value, out var mech)
            || !TryComp<BatteryComponent>(uid, out var battery)
        )
            return;

        // S4 pays when ammo is issued. An attempt can be repeated while the gun is on cooldown.
        if (TryComp<MechUpgradesComponent>(component.EquipmentOwner.Value, out var upgrades))
        {
            BatteryAmmoProviderComponent? provider = CompOrNull<ProjectileBatteryAmmoProviderComponent>(uid);
            provider ??= CompOrNull<HitscanBatteryAmmoProviderComponent>(uid);
            if (provider != null)
            {
                if (mech.Energy < _mech.ShotCost(mech, upgrades, provider.FireCost))
                    args.Cancelled = true;
                else
                    _battery.SetCharge(uid, battery.MaxCharge, battery);
                return;
            }
        }

        var maxCharge = battery.MaxCharge;
        var currentCharge = battery.CurrentCharge;

        var chargeDelta = maxCharge - currentCharge;

        if (!_mech.TryChangeEnergy(component.EquipmentOwner.Value, -chargeDelta * 0.95f * mech.WeaponEnergyUseMultiplier, mech))
            return;

        _battery.SetCharge(uid, battery.MaxCharge, battery);
    }
}
