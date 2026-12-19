using Content.Server._DeepLagoon.Weapons;
using Content.Shared.Armor;
using Content.Shared.Damage;
using Content.Shared.Inventory;
using Content.Shared.Projectiles;
using Content.Shared.Weapons.Ranged.Components;
using Content.Shared.Weapons.Ranged.Events;
using Content.Shared.Weapons.Reflect;

namespace Content.Server._DeepLagoon.Modsuits;

public sealed partial class ModSystem
{
    [Dependency] private ReflectSystem _reflect = default!;

    private void InitializeArmor()
    {
        SubscribeLocalEvent<ModControlComponent, InventoryRelayedEvent<DamageModifyEvent>>(OnDamageModify);
        // Reflection attempts target the wearer once, before damage is distributed to body parts.
        SubscribeLocalEvent<InventoryComponent, ProjectileReflectAttemptEvent>(OnModProjectile, after: [typeof(ReflectSystem)]);
        SubscribeLocalEvent<InventoryComponent, HitScanReflectAttemptEvent>(OnModHitscan, after: [typeof(ReflectSystem)]);
    }

    private bool IsBullet(EntityUid tool)
    {
        // NonEnergy is also the default on some non-ballistic projectiles (e.g. tasers).
        return TryComp<ProjectileComponent>(tool, out var projectile) &&
               TryComp<ReflectiveComponent>(tool, out var type) && type.Reflective == ReflectType.NonEnergy &&
               !HasComp<LaserProjectileWindowComponent>(tool) &&
               (projectile.Damage.DamageDict.GetValueOrDefault("Piercing") > 0 ||
                projectile.Damage.DamageDict.GetValueOrDefault("Blunt") > 0);
    }

    private void OnDamageModify(Entity<ModControlComponent> suit, ref InventoryRelayedEvent<DamageModifyEvent> args)
    {
        var hit = args.Args;
        if (!IsSealed(suit) || hit.Tool is {} tool && TryComp<DamageArmorOverrideComponent>(tool, out var bypass) && bypass.IgnoreArmor)
            return;

        foreach (var uid in suit.Comp.Modules.ContainedEntities)
        {
            if (!TryComp<ModModuleComponent>(uid, out var module) || !module.Active || module.Host != suit.Owner)
                continue;

            DamageModifierSet modifiers;
            if (module.BulletDamageCoefficient is {} coefficient)
            {
                if (hit.Tool is not {} shot || !IsBullet(shot))
                    continue;

                modifiers = new DamageModifierSet();
                foreach (var type in hit.Damage.DamageDict.Keys)
                    modifiers.Coefficients[type] = coefficient;
            }
            else if (module.DamageCoefficients.Count > 0)
                modifiers = new DamageModifierSet { Coefficients = module.DamageCoefficients };
            else
                continue;

            hit.Damage = DamageSpecifier.ApplyModifierSet(hit.Damage,
                DamageSpecifier.PenetrateArmor(modifiers, hit.ArmorPenetration));
        }
    }

    private bool TryGetModReflector(EntityUid wearer, out Entity<ReflectComponent> reflector)
    {
        reflector = default;
        if (!_inventory.TryGetSlotEntity(wearer, "back", out var suit) ||
            !TryComp<ModControlComponent>(suit, out var control) ||
            !TryComp<ReflectComponent>(suit, out var reflect) || !IsSealed(suit.Value))
            return false;

        foreach (var uid in control.Modules.ContainedEntities)
        {
            if (!TryComp<ModModuleComponent>(uid, out var module) || !module.Active ||
                module.Host != suit || !module.AppliedEffects.Contains(reflect))
                continue;

            reflector = (suit.Value, reflect);
            return true;
        }

        return false;
    }

    private void OnModProjectile(Entity<InventoryComponent> wearer, ref ProjectileReflectAttemptEvent args)
    {
        if (args.Cancelled || args.Component.ProjectileSpent || args.Component.ReflectionCount != 0 ||
            !TryGetModReflector(wearer, out var reflector))
            return;

        var eligible = reflector.Comp.Reflects switch
        {
            ReflectType.Energy => HasComp<LaserProjectileWindowComponent>(args.ProjUid),
            ReflectType.NonEnergy => IsBullet(args.ProjUid),
            _ => false,
        };
        if (eligible && _reflect.TryReflectProjectile(wearer, reflector, args.ProjUid, args.Component, reflector.Comp))
            args.Cancelled = true;
    }

    private void OnModHitscan(Entity<InventoryComponent> wearer, ref HitScanReflectAttemptEvent args)
    {
        if (args.Reflected || args.Reflective != ReflectType.Energy ||
            !TryGetModReflector(wearer, out var reflector) || reflector.Comp.Reflects != ReflectType.Energy ||
            !_reflect.TryReflectHitscan(wearer, reflector, args.Shooter, args.SourceItem, args.Direction, args.Damage, out var direction))
            return;

        args.Direction = direction.Value;
        args.Reflected = true;
    }
}
