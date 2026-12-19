using System.Linq;
using System.Numerics;
using Content.Server._DeepLagoon.Modsuits;
using Content.Server.Body.Systems;
using Content.Server.Power.EntitySystems;
using Content.Server.PowerCell;
using Content.Shared._DeepLagoon.Modsuits;
using Content.Shared._Shitmed.Medical.Surgery.Wounds.Systems;
using Content.Shared._Shitmed.Targeting;
using Content.Shared.Body.Part;
using Content.Shared.Damage;
using Content.Shared.Damage.Components;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Content.Shared.Inventory;
using Content.Shared.Projectiles;
using Content.Shared.Weapons.Hitscan.Components;
using Content.Shared.Weapons.Hitscan.Events;
using Content.Shared.Weapons.Ranged.Events;
using Content.Shared.Weapons.Reflect;
using Content.Shared.Wires;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class ModArmorTests
{
    [Test]
    public async Task LaserArmorSurvivesDeploymentAndProtectsAgainstHitscan()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        EntityUid wearer = default, suit = default, module = default;

        await pair.Server.WaitAssertion(() =>
        {
            wearer = em.SpawnEntity("MobHuman", map.GridCoords);
            suit = em.SpawnEntity("ClothingModsuitStandartPowerCell", map.GridCoords);
            module = em.SpawnEntity("ModModuleLaserArmor", map.GridCoords);
            Assert.That(em.System<InventorySystem>().TryEquip(wearer, suit, "back", silent: true, force: true), Is.True);
            Assert.That(em.System<SharedHandsSystem>().TryPickupAnyHand(wearer, module), Is.True);
            var panel = em.GetComponent<WiresPanelComponent>(suit);
            var wires = em.System<SharedWiresSystem>();
            Assert.That(wires.TogglePanel(suit, panel, true, wearer), Is.True);
            em.System<SharedInteractionSystem>().InteractUsing(wearer, module, suit, map.GridCoords);
            Assert.That(wires.TogglePanel(suit, panel, false, wearer), Is.True);
            var armor = em.GetComponent<ModModuleComponent>(module);
            Assert.That(armor.Host, Is.EqualTo(suit));
            Assert.That(armor.Active, Is.False);
            Assert.That(armor.DamageCoefficients["Heat"], Is.EqualTo(0.9f));
            em.EventBus.RaiseLocalEvent(suit, new ModSuitActionEvent
            {
                Performer = wearer,
                Kind = ModActionKind.Deploy,
                Alternate = true,
            });
        });
        await pair.RunSeconds(4);
        await pair.Server.WaitAssertion(() => em.EventBus.RaiseLocalEvent(suit,
            new ModUiMessage(ModOperation.ToggleSuit) { Actor = wearer, UiKey = ModUiKey.Key }));
        await pair.RunSeconds(5);
        await pair.Server.WaitAssertion(() =>
        {
            var armor = em.GetComponent<ModModuleComponent>(module);
            Assert.That(armor.Active, Is.True);
            Assert.That(armor.DamageCoefficients["Heat"], Is.EqualTo(0.9f));
            var reflect = em.GetComponent<ReflectComponent>(suit);
            Assert.That(reflect.ReflectProb, Is.EqualTo(0.07f));
            var gun = em.SpawnEntity("WeaponLaserPistolNF", map.GridCoords);
            var body = em.GetComponent<DamageableComponent>(wearer);

            // Force both outcomes after checking the actual prototype probability.
            reflect.ReflectProb = 1;
            Assert.That(FireBeam(true), Is.Zero);
            reflect.ReflectProb = 0;
            var protectedHeat = FireBeam(false);
            Assert.That(em.System<SharedContainerSystem>().Remove(module, em.GetComponent<ModControlComponent>(suit).Modules), Is.True);
            var baseHeat = FireBeam(false);
            Assert.That(baseHeat, Is.Positive);
            Assert.That(protectedHeat, Is.EqualTo(baseHeat * 0.9f).Within(0.03f));

            float FireBeam(bool reflected)
            {
                var ray = em.SpawnEntity("RedLightLaser", map.GridCoords);
                var hit = new HitscanRaycastFiredEvent
                {
                    FromCoordinates = map.GridCoords,
                    Gun = gun,
                    Shooter = gun,
                    ShotDirection = Vector2.UnitX,
                    HitEntities = [wearer],
                    DistanceTried = 1,
                };
                var before = body.Damage["Heat"];
                em.EventBus.RaiseLocalEvent(ray, ref hit);
                Assert.That(hit.Canceled, Is.EqualTo(reflected));
                Assert.That(em.GetComponent<HitscanReflectComponent>(ray).CurrentReflections, Is.EqualTo(reflected ? 1 : 0));
                return (body.Damage["Heat"] - before).Float();
            }
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("ModModuleLaserArmor", "Heat", 0.9f, ReflectType.Energy)]
    [TestCase("ModModuleBallisticArmor", "Piercing", 0.95f, ReflectType.NonEnergy)]
    [TestCase("ModModuleMeleeArmor", "Blunt", 0.9f, ReflectType.None)]
    public async Task ArmorOnlyAppliesWhileInstalled(string prototype, string type, float coefficient, ReflectType reflects)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        EntityUid wearer = default, suit = default, module = default, bullet = default, laser = default;
        float baseBody = 0, baseLimb = 0, baseSlash = 0, baseMelee = 0, baseLaser = 0;
        var ballistic = reflects == ReflectType.NonEnergy;
        var thermal = reflects == ReflectType.Energy;

        await pair.Server.WaitAssertion(() =>
        {
            wearer = em.SpawnEntity("MobHuman", map.GridCoords);
            suit = em.SpawnEntity("ClothingModsuitStandartPowerCell", map.GridCoords);
            Assert.That(em.System<InventorySystem>().TryEquip(wearer, suit, "back", silent: true, force: true), Is.True);
            em.EventBus.RaiseLocalEvent(suit, new ModSuitActionEvent
            {
                Performer = wearer,
                Kind = ModActionKind.Deploy,
                Alternate = true,
            });
        });
        await pair.RunSeconds(4);
        await pair.Server.WaitAssertion(ToggleSuit);
        await pair.RunSeconds(5);
        await pair.Server.WaitAssertion(() =>
        {
            module = em.SpawnEntity(prototype, map.GridCoords);
            SpawnShots();
            (baseBody, baseLimb) = StrikeArm();
            baseSlash = Modified("Slash");
            baseMelee = Modified("Piercing");
            baseLaser = Modified("Heat", laser);
            Assert.That(baseBody, Is.Positive);
            Assert.That(baseLimb, Is.Positive);
            DeleteShots();
            Install();
        });

        for (var cycle = 0; cycle < 2; cycle++)
        {
            await pair.RunSeconds(1);
            await pair.Server.WaitAssertion(() =>
            {
                Assert.That(em.GetComponent<ModModuleComponent>(module).Active, Is.True);
                SpawnShots();
                var (body, limb) = StrikeArm();
                Assert.That(body, Is.EqualTo(baseBody * coefficient).Within(0.03f));
                Assert.That(limb, Is.EqualTo(baseLimb * coefficient).Within(0.03f));
                Assert.That(Modified("Slash"), Is.EqualTo(baseSlash * (reflects == ReflectType.None ? 0.9f : 1f)).Within(0.02f));
                Assert.That(Modified("Piercing"), Is.EqualTo(baseMelee));
                Assert.That(Modified("Heat", laser), Is.EqualTo(baseLaser * (thermal ? 0.9f : 1f)).Within(0.02f));

                if (cycle != 0)
                {
                    DeleteShots();
                    Assert.That(em.System<PowerCellSystem>().TryGetBatteryFromSlot(suit, out var cell, out _), Is.True);
                    em.System<BatterySystem>().SetCharge(cell!.Value, 0);
                    return;
                }

                if (reflects != ReflectType.None)
                {
                    var reflect = em.GetComponent<ReflectComponent>(suit);
                    Assert.That(reflect.Reflects, Is.EqualTo(reflects));
                    Assert.That(reflect.ReflectProb, Is.EqualTo(0.07f));
                    reflect.ReflectProb = 1;
                    reflect.Spread = Angle.Zero;
                    Assert.That(Attempt(thermal ? bullet : laser), Is.False);
                    var shot = em.SpawnEntity(thermal ? "BulletLaser" : "Bullet762x39mmFMJ", map.GridCoords);
                    var projectile = em.GetComponent<ProjectileComponent>(shot);
                    var physics = em.GetComponent<PhysicsComponent>(shot);
                    em.System<SharedPhysicsSystem>().SetLinearVelocity(shot, Vector2.UnitX * 10, body: physics);
                    projectile.RaycastResetVelocity = Vector2.UnitX * 20;
                    var result = em.System<SharedProjectileSystem>().ProjectileCollide((shot, projectile, physics), wearer);
                    Assert.That(result, Is.Null);
                    Assert.That(projectile.ProjectileSpent, Is.False);
                    Assert.That(projectile.Shooter, Is.EqualTo(wearer));
                    Assert.That(physics.LinearVelocity.X, Is.EqualTo(-20).Within(0.01f));
                    Assert.That(projectile.RaycastResetVelocity, Is.Null);
                    Assert.That(Attempt(shot), Is.False);
                    em.DeleteEntity(shot);
                }
                Assert.That(Beam(ReflectType.Energy), Is.EqualTo(thermal));
                Assert.That(Beam(ReflectType.NonEnergy), Is.False);
                Assert.That(em.System<SharedContainerSystem>().Remove(module, em.GetComponent<ModControlComponent>(suit).Modules), Is.True);
                CheckStopped();
                Assert.That(Modified("Heat", laser), Is.EqualTo(baseLaser));
                Assert.That(Modified("Slash"), Is.EqualTo(baseSlash));
                Assert.That(Modified("Piercing", bullet), Is.EqualTo(baseMelee));
                DeleteShots();
                Install();
            });
        }
        await pair.RunSeconds(1);
        await pair.Server.WaitAssertion(() =>
        {
            SpawnShots();
            CheckStopped();
            DeleteShots();
        });
        await pair.CleanReturnAsync();

        void ToggleSuit() => em.EventBus.RaiseLocalEvent(suit,
            new ModUiMessage(ModOperation.ToggleSuit) { Actor = wearer, UiKey = ModUiKey.Key });

        // Keep projectiles alive for the assertion only, before the next physics step.
        void SpawnShots()
        {
            bullet = em.SpawnEntity("Bullet762x39mmFMJ", map.GridCoords);
            laser = em.SpawnEntity("BulletLaser", map.GridCoords);
        }

        void DeleteShots()
        {
            em.DeleteEntity(bullet);
            em.DeleteEntity(laser);
        }

        void Install() => Assert.That(em.System<SharedContainerSystem>().Insert(module,
            em.GetComponent<ModControlComponent>(suit).Modules), Is.True);

        void CheckStopped()
        {
            Assert.That(em.GetComponent<ModModuleComponent>(module).Active, Is.False);
            Assert.That(em.HasComponent<ReflectComponent>(suit), Is.False);
            Assert.That(Attempt(bullet), Is.False);
            Assert.That(Beam(ReflectType.Energy), Is.False);
        }

        float Modified(string damageType, EntityUid? tool = null)
        {
            var ev = new DamageModifyEvent(new DamageSpecifier { DamageDict = { [damageType] = 20 } }, tool: tool);
            em.EventBus.RaiseLocalEvent(wearer, ev);
            return ev.Damage.GetTotal().Float();
        }

        (float Body, float Limb) StrikeArm()
        {
            var arm = em.System<BodySystem>().GetBodyChildrenOfType(wearer, BodyPartType.Arm, symmetry: BodyPartSymmetry.Left).Single().Id;
            var wounds = em.System<WoundSystem>();
            wounds.TryGetPartIntegrity(arm, out var before, out _);
            var delta = em.System<DamageableSystem>().TryChangeDamage(wearer,
                new DamageSpecifier { DamageDict = { [type] = 8 } }, canSever: false,
                targetPart: TargetBodyPart.LeftArm, tool: ballistic ? bullet : null);
            wounds.TryGetPartIntegrity(arm, out var after, out _);
            return (delta!.GetTotal().Float(), (before - after).Float());
        }

        bool Attempt(EntityUid shot)
        {
            var ev = new ProjectileReflectAttemptEvent(shot, em.GetComponent<ProjectileComponent>(shot), false);
            em.EventBus.RaiseLocalEvent(wearer, ref ev);
            return ev.Cancelled;
        }

        bool Beam(ReflectType kind)
        {
            var ev = new HitScanReflectAttemptEvent(null, laser, kind, Vector2.UnitX, false, null);
            em.EventBus.RaiseLocalEvent(wearer, ref ev);
            if (ev.Reflected)
                Assert.That(ev.Direction, Is.EqualTo(-Vector2.UnitX));
            return ev.Reflected;
        }
    }
}
