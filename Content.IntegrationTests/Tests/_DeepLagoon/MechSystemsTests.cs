using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Content.Client.Mech;
using Content.Server._DeepLagoon.Cleanup;
using MechSystem = Content.Server.Mech.Systems.MechSystem;
using FeedbackSystem = Content.Client.Mech.MechCombatFeedbackSystem;
using Content.Server._Mono.Projectiles.TargetSeeking;
using Content.Server.Explosion.EntitySystems;
using Content.Server.Lathe;
using Content.Server.Mech.Components;
using Content.Server.Mech.Systems;
using Content.Server.Power.EntitySystems;
using Content.Server.Research.Systems;
using Content.Server.Weapons.Ranged.Systems;
using Content.Shared._Mono.Company;
using Content.Shared._DeepLagoon.Performance;
using Content.Shared.CombatMode;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Damage;
using Content.Shared.Emp;
using Content.Shared.Explosion.Components;
using Content.Shared.Mech;
using Content.Shared.Mech.Components;
using Content.Shared.Mech.EntitySystems;
using Content.Shared.Power.Components;
using Content.Shared.Projectiles;
using Content.Shared.Research.Components;
using Content.Shared.Research.Prototypes;
using Content.Shared.Shuttles.BUIStates;
using Content.Shared.Weapons.Ranged.Components;
using Content.Shared.Weapons.Ranged.Events;
using Robust.Shared.GameObjects;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Prototypes;
using Robust.Shared.Spawners;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class MechSystemsTests
{
    [TestCase("AFFlail", "MediumMechDMR", true)]
    [TestCase("AFMace", "MediumMechTOW", true)]
    [TestCase("AFInterceptorM", "MediumMechCoilgun", true)]
    [TestCase("AFMace", "LightMechaSMG", true)]
    [TestCase("AFInterceptorM", "HeavyMechCannon", false)]
    [TestCase("AFInterceptor", "HeavyMechCannon", false)]
    public async Task WeaponCompatibilityFollowsHardpointClass(string chassis, string weapon, bool fits)
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var mech = entities.SpawnEntity(chassis, map.GridCoords);
            var gun = entities.SpawnEntity(weapon, map.GridCoords);
            entities.System<MechSystem>().InsertEquipment(mech, gun);
            Assert.That(entities.GetComponent<MechComponent>(mech).EquipmentContainer.Contains(gun), Is.EqualTo(fits));
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("Flail", "PortableFission")]
    [TestCase("PortableFission", "Flail")]
    public async Task FuelCellRecipeRequiresBothResearchPrerequisites(string first, string second)
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        var tech = pair.Server.ResolveDependency<IPrototypeManager>().Index<TechnologyPrototype>("MechFuelCells");
        await pair.Server.WaitAssertion(() =>
        {
            var lathe = entities.SpawnEntity("ExosuitFabricator", map.GridCoords);
            var database = entities.EnsureComponent<TechnologyDatabaseComponent>(lathe);
            var researchServer = entities.SpawnEntity("ResearchAndDevelopmentServer", map.GridCoords.Offset(Vector2.UnitX));
            var research = entities.System<ResearchSystem>();
            var fabrication = entities.System<LatheSystem>();
            research.Sync(lathe, researchServer, database);
            Assert.That(tech.Cost, Is.EqualTo(80000));
            research.AddTechnology(lathe, "Broadsword", database);
            research.AddTechnology(lathe, first, database);
            Assert.That(research.IsTechnologyAvailable(database, tech), Is.False);
            Assert.That(fabrication.TryGetAvailableRecipes(lathe, out var before), Is.True);
            Assert.That(before!.Any(recipe => recipe.Id == "PowerCageMech"), Is.False);

            research.AddTechnology(lathe, second, database);
            Assert.That(research.IsTechnologyAvailable(database, tech), Is.True);
            Assert.That(fabrication.TryGetAvailableRecipes(lathe, out var prerequisitesOnly), Is.True);
            Assert.That(prerequisitesOnly!.Any(recipe => recipe.Id == "PowerCageMech"), Is.False);

            research.AddTechnology(lathe, tech, database);
            Assert.That(fabrication.TryGetAvailableRecipes(lathe, out var after), Is.True);
            Assert.That(after!.Any(recipe => recipe.Id == "PowerCageMech"), Is.True);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task FuelCellSynchronizesIdleChargeAndKeepsItsEmpLockAfterReinsertion()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var server = pair.Server;
        var entities = server.EntMan;
        var timing = server.ResolveDependency<IGameTiming>();
        EntityUid cell = default, mech = default;
        await server.WaitAssertion(() =>
        {
            var position = new EntityCoordinates(map.MapUid, 28, 28);
            var system = entities.System<MechSystem>();
            var emp = entities.System<SharedEmpSystem>();
            var battery = entities.System<BatterySystem>();
            mech = entities.SpawnEntity("AFFlail", position);
            cell = entities.SpawnEntity("PowerCageMech", position);
            system.InsertBattery(mech, cell);
            var chassis = entities.GetComponent<MechComponent>(mech);
            var fuel = entities.GetComponent<MechFuelCellComponent>(cell);
            Assert.That(chassis.MaxEnergy.Int(), Is.EqualTo(10000));

            battery.SetCharge(cell, 9000);
            Assert.That(chassis.Energy.Int(), Is.EqualTo(9000));
            battery.SetCharge(cell, 10000);
            for (var hit = 1; hit <= 3; hit++)
            {
                emp.EmpPulse(position, 2, 10000, TimeSpan.FromSeconds(1));
                Assert.That(chassis.Energy.Int(), Is.EqualTo(10000 - hit * 2000));
                Assert.That(fuel.EmpHits, Is.EqualTo(hit));
            }

            Assert.That(chassis.PowerDisabledUntil - timing.CurTime, Is.EqualTo(TimeSpan.FromSeconds(40)));
            Assert.That(system.TryChangeEnergy(mech, -1), Is.False);
            Assert.That(battery.TryUseCharge(cell, 1), Is.False);
            system.RemoveBattery(mech);
            system.InsertBattery(mech, cell);
            Assert.That(chassis.IsPowerDisabled(timing.CurTime), Is.True);

            emp.TryEmpEffects(mech, 10000, TimeSpan.FromSeconds(1));
            Assert.That(chassis.Energy.Int(), Is.Zero);
            Assert.That(chassis.PowerDisabledUntil - timing.CurTime, Is.EqualTo(TimeSpan.FromSeconds(60)));
            Assert.That(fuel.RechargeBlockedUntil, Is.EqualTo(chassis.PowerDisabledUntil));
            Assert.That(battery.TrySetCharge(cell, 1000), Is.False);
            Assert.That(battery.ChangeCharge(cell, 1000), Is.Zero);
            battery.AddCharge(cell, 1000);
            battery.SetCharge(cell, 1000);
            Assert.That(chassis.Energy.Int(), Is.Zero);
        });
        await server.WaitRunTicks(timing.TickRate * 30);
        await server.WaitAssertion(() =>
        {
            Assert.That(entities.GetComponent<MechComponent>(mech).Energy.Int(), Is.Zero);
        });
        await server.WaitRunTicks(timing.TickRate * 32);
        await server.WaitAssertion(() =>
        {
            var chassis = entities.GetComponent<MechComponent>(mech);
            Assert.That(chassis.IsPowerDisabled(timing.CurTime), Is.False);
            Assert.That(chassis.Energy.Int(), Is.Positive, "Passive recharge must resume.");
            entities.System<BatterySystem>().SetCharge(cell, 10000);
            entities.System<SharedEmpSystem>().TryEmpEffects(cell, 10000, TimeSpan.FromSeconds(1));
            Assert.That(chassis.Energy.Int(), Is.EqualTo(8000), "After 60 seconds, a new pulse counts as the first hit.");
        });
        await pair.CleanReturnAsync();
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task CrossingDeckEdgeActivatesFlightAndReturningRestoresInfantryMode(bool powered)
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        var transform = entities.System<SharedTransformSystem>();
        var physics = entities.System<SharedPhysicsSystem>();
        EntityUid mech = default;
        await pair.Server.WaitAssertion(() =>
        {
            mech = entities.SpawnEntity("AFFlail", map.GridCoords);
            var pilot = entities.SpawnEntity("MobHuman", map.GridCoords);
            var system = entities.System<MechSystem>();
            if (powered)
                system.InsertBattery(mech, entities.SpawnEntity("PowerCellHigh", map.GridCoords));
            Assert.That(system.TryInsert(mech, pilot), Is.True);
        });
        await pair.Server.WaitRunTicks(4);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(entities.GetComponent<MechSpaceFlightComponent>(mech).Active, Is.False);
            transform.SetCoordinates(mech, new EntityCoordinates(map.MapUid, 32, 32));
            physics.SetLinearVelocity(mech, new Vector2(2, 0));
        });
        await pair.Server.WaitRunTicks(4);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(entities.GetComponent<MechSpaceFlightComponent>(mech).Active, Is.True);
            Assert.That(physics.GetMapLinearVelocity(mech).X, Is.EqualTo(2).Within(0.05));
            transform.SetCoordinates(mech, map.GridCoords);
            physics.SetLinearVelocity(mech, Vector2.Zero);
        });
        await pair.Server.WaitRunTicks(4);
        await pair.Server.WaitAssertion(() => Assert.That(entities.GetComponent<MechSpaceFlightComponent>(mech).Active, Is.False));
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task TowFiredFromRadarLocksOntoMovingMech()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        EntityUid missile = default, target = default;
        await pair.Server.WaitAssertion(() =>
        {
            var origin = new EntityCoordinates(map.MapUid, 1000, 1000);
            var destination = origin.Offset(new Vector2(250, 0));
            target = entities.SpawnEntity("AFMace", destination);
            entities.System<SharedPhysicsSystem>().SetLinearVelocity(target, new Vector2(0, 12));
            var mech = entities.SpawnEntity("AFInterceptorM", origin);
            var pilot = entities.SpawnEntity("MobHuman", origin);
            var weapon = entities.SpawnEntity("MediumMechTOW", origin);
            PrepareMech(entities, mech, pilot, weapon, origin);
            FireFromRadar(entities, mech, pilot, weapon, destination);
            missile = entities.EntityQuery<ProjectileComponent>().Single(p => p.Weapon == weapon).Owner;
        });
        await pair.Server.WaitRunTicks(30);
        await pair.Server.WaitAssertion(() =>
        {
            var seeker = entities.GetComponent<TargetSeekingComponent>(missile);
            Assert.That(seeker.CurrentTarget, Is.EqualTo(target));
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("MediumMechCoilgun", 1300f, true, 0f)]
    [TestCase("MediumMechCoilgun", 1300f, false, 50f)]
    [TestCase("MediumMechDMR", 2300f, true, 50f)]
    [TestCase("MediumMechDMR", 2300f, false, 0f)]
    public async Task MediumProjectileReachesItsRange(string prototype, float range, bool useRadar, float chassisSpeed)
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        var tickRate = pair.Server.ResolveDependency<IGameTiming>().TickRate;
        var origin = new EntityCoordinates(map.MapUid, 1000, 1000);
        EntityUid projectile = default;
        var speed = 0f;
        await pair.Server.WaitAssertion(() =>
        {
            var mech = entities.SpawnEntity("AFFlail", origin);
            var pilot = entities.SpawnEntity("MobHuman", origin);
            var weapon = entities.SpawnEntity(prototype, origin);
            PrepareMech(entities, mech, pilot, weapon, origin);
            var battery = entities.System<BatterySystem>();
            battery.SetCharge(weapon, 0);
            var physics = entities.System<SharedPhysicsSystem>();
            physics.SetLinearVelocity(mech, new Vector2(chassisSpeed, 0));
            var target = origin.Offset(new Vector2(range, 0));
            var gun = entities.GetComponent<GunComponent>(weapon);
            if (useRadar)
                FireFromRadar(entities, mech, pilot, weapon, target);
            else
                entities.System<GunSystem>().AttemptShoot(mech, weapon, gun, target);
            projectile = entities.EntityQuery<ProjectileComponent>().Single(p => p.Weapon == weapon).Owner;
            speed = physics.GetMapLinearVelocity(projectile).Length();
            Assert.That(speed * entities.GetComponent<TimedDespawnComponent>(projectile).Lifetime, Is.EqualTo(range).Within(0.01));
            // One DMR round costs 120 even when its 200-unit buffer starts empty.
            var expectedCost = prototype == "MediumMechCoilgun" ? 266f : 79.8f;
            Assert.That(entities.GetComponent<MechComponent>(mech).Energy.Float(),
                Is.EqualTo(10000 - expectedCost).Within(0.02f));
        });

        var flightTicks = (int)Math.Floor(range / speed * tickRate);
        await pair.Server.WaitRunTicks(flightTicks - 3);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(entities.EntityExists(projectile), Is.True);
            var distance = Vector2.Distance(entities.System<SharedTransformSystem>().GetWorldPosition(projectile), origin.Position);
            Assert.That(distance, Is.InRange(range - 5 * speed / tickRate, range));
        });
        await pair.Server.WaitRunTicks(8);
        await pair.Server.WaitAssertion(() => Assert.That(entities.EntityExists(projectile), Is.False));
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task S4AttemptsAndShotsDoNotFillPortableWeaponBattery()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var origin = new EntityCoordinates(map.MapUid, 1000, 1000);
            var target = origin.Offset(Vector2.UnitX * 100);
            var mech = em.SpawnEntity("AFFlail", origin);
            var gun = em.SpawnEntity("MediumMechDMR", origin);
            PrepareMech(em, mech, em.SpawnEntity("MobHuman", origin), gun, origin);
            var power = em.System<BatterySystem>();
            var chassis = em.GetComponent<MechComponent>(mech);
            power.SetCharge(chassis.BatterySlot.ContainedEntity!.Value, 100);
            power.SetCharge(gun, 0);
            var battery = em.GetComponent<BatteryComponent>(gun);
            int Projectiles() => em.EntityQuery<ProjectileComponent>().Count(p => p.Weapon == gun);
            Assert.That(Projectiles(), Is.Zero);
            Assert.That(Ammo(em, gun).Count, Is.EqualTo(1));
            var guns = em.System<GunSystem>();
            var weapon = em.GetComponent<GunComponent>(gun);
            weapon.NextFire = pair.Server.ResolveDependency<IGameTiming>().CurTime + TimeSpan.FromSeconds(1);
            guns.AttemptShoot(mech, gun, weapon, target);
            Assert.That(Projectiles(), Is.Zero);
            Assert.That(chassis.Energy.Float(), Is.EqualTo(100));
            Assert.That(battery.CurrentCharge, Is.Zero);
            weapon.NextFire = TimeSpan.Zero;
            guns.AttemptShoot(mech, gun, weapon, target);
            Assert.That(Projectiles(), Is.EqualTo(1));
            Assert.That(Ammo(em, gun).Count, Is.Zero);
            Assert.That(chassis.Energy.Float(), Is.EqualTo(20.2f).Within(0.02f));
            Assert.That(battery.CurrentCharge, Is.Zero);

            em.System<MechSystem>().RemoveEquipment(mech, gun);
            Assert.That(Projectiles(), Is.EqualTo(1));
            Assert.That(Ammo(em, gun).Count, Is.Zero);
            var other = em.SpawnEntity("AFInterceptorM", origin);
            PrepareMech(em, other, em.SpawnEntity("MobHuman", origin), gun, origin);
            var s3 = em.GetComponent<MechComponent>(other);
            Assert.That(s3.EquipmentContainer.Contains(gun), Is.True);
            power.SetCharge(s3.BatterySlot.ContainedEntity!.Value, 0);
            Assert.That(Projectiles(), Is.EqualTo(1));
            Assert.That(Ammo(em, gun).Count, Is.Zero);
            weapon.NextFire = TimeSpan.Zero;
            guns.AttemptShoot(other, gun, weapon, target);
            Assert.That(Projectiles(), Is.EqualTo(1));
            Assert.That(battery.CurrentCharge, Is.Zero);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task S4PilotReceivesBatchedCombatFeedbackAndResetsOnExit()
    {
        await using var pair = await PoolManager.GetServerClient(
            new PoolSettings { Destructive = true, Connected = true });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var events = new List<MechCombatFeedback>();
        EntityUid mech = default, pilot = default, gun = default;
        var at = new EntityCoordinates(map.MapUid, 100, 100);
        await pair.Client.WaitAssertion(() => pair.Client.EntMan.System<FeedbackSystem>().Feedback += events.Add);
        await pair.Server.WaitAssertion(() =>
        {
            mech = em.SpawnEntity("AFFlail", at);
            pilot = em.SpawnEntity("MobHuman", at);
            gun = em.SpawnEntity("HeavyMechCannon", at);
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), pilot);
            PrepareMech(em, mech, pilot, gun, at);
        });
        await pair.RunTicksSync(30);
        await pair.Server.WaitAssertion(() =>
        {
            var origin = em.SpawnEntity("MobHuman", at.Offset(Vector2.UnitY * 6));
            var damage = em.System<DamageableSystem>();
            var hit = new DamageSpecifier { DamageDict = { ["Blunt"] = 50 } };
            for (var i = 0; i < 4; i++)
                damage.TryChangeDamage(mech, hit, true, origin: origin, ignoreGlobalModifiers: true);
            var other = em.SpawnEntity("AFFlail", at.Offset(-Vector2.UnitX * 8));
            damage.TryChangeDamage(other, hit, true, origin: origin, ignoreGlobalModifiers: true);
            FireFromRadar(em, mech, pilot, gun, at.Offset(Vector2.UnitX * 100));
        });
        await pair.RunTicksSync(24);
        await pair.Client.WaitAssertion(() =>
        {
            var hit = events.Single(e => e.Cue == MechCombatCue.HullHit);
            Assert.That(hit.Amount, Is.EqualTo(200));
            Assert.That(hit.WorldDirection.Y, Is.GreaterThan(0.99f));
            Assert.That(hit.ScreenDirection.Length(), Is.EqualTo(1).Within(0.001));
            Assert.That(events.Single(e => e.Cue == MechCombatCue.Shot).Amount, Is.EqualTo(1));
        });
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.System<ItemSlotsSystem>().TryInsert(mech, MechUpgradesComponent.ShieldSlot,
                em.SpawnEntity("MechShieldGenerator", at), null), Is.True);
            em.EventBus.RaiseLocalEvent(mech, new MechShieldSetMessage(true) { Actor = pilot, UiKey = MechUiKey.Key });
            em.System<DamageableSystem>().TryChangeDamage(mech,
                new DamageSpecifier { DamageDict = { ["Blunt"] = 1800 } }, true,
                originFlag: DamageableSystem.DamageOriginFlag.Explosion);
        });
        await pair.RunTicksSync(24);
        await pair.Client.WaitAssertion(() =>
        {
            Assert.That(events.Single(e => e.Cue == MechCombatCue.ShieldHit).Amount, Is.EqualTo(1440).Within(0.1));
            Assert.That(events.Count(e => e.Cue == MechCombatCue.ShieldCollapse), Is.EqualTo(1));
        });
        await pair.Server.WaitAssertion(() => Assert.That(em.System<MechSystem>().TryEject(mech), Is.True));
        await pair.RunTicksSync(20);
        await pair.Client.WaitAssertion(() =>
        {
            Assert.That(events.Last().Cue, Is.EqualTo(MechCombatCue.Reset));
            pair.Client.EntMan.System<FeedbackSystem>().Feedback -= events.Add;
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task S4ClientAmmoTracksExternalPowerAndCapacitor()
    {
        await using var pair = await PoolManager.GetServerClient(
            new PoolSettings { Destructive = true, Connected = true });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var client = pair.Client.EntMan;
        EntityUid mech = default;
        NetEntity netGun = default;
        await pair.Server.WaitAssertion(() =>
        {
            mech = em.SpawnEntity("AFFlail", map.GridCoords);
            var pilot = em.SpawnEntity("MobHuman", map.GridCoords);
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), pilot);
            var gun = em.SpawnEntity("MediumMechDMR", map.GridCoords);
            var system = em.System<MechSystem>();
            var cell = em.SpawnEntity("PowerCellHigh", map.GridCoords);
            system.InsertBattery(mech, cell);
            Assert.That(system.TryInsert(mech, pilot), Is.True);
            system.InsertEquipment(mech, gun);
            em.System<BatterySystem>().SetCharge(gun, 0);
            em.System<BatterySystem>().SetCharge(cell, 100);
            netGun = em.GetNetEntity(gun);
        });
        await pair.RunTicksSync(30);
        await pair.Client.WaitAssertion(() => Assert.That(Ammo(client, client.GetEntity(netGun)).Count, Is.EqualTo(1)));
        await pair.Server.WaitAssertion(() =>
        {
            var cap = em.SpawnEntity("QuadraticCapacitorStockPart", map.GridCoords);
            Assert.That(em.System<ItemSlotsSystem>().TryInsert(mech,
                MechUpgradesComponent.CapacitorSlot, cap, null), Is.True);
        });
        await pair.RunTicksSync(30);
        await pair.Client.WaitAssertion(() => Assert.That(Ammo(client, client.GetEntity(netGun)).Count, Is.EqualTo(2)));
        await pair.CleanReturnAsync();
    }

    private static GetAmmoCountEvent Ammo(IEntityManager em, EntityUid gun)
    {
        var ammo = new GetAmmoCountEvent();
        em.EventBus.RaiseLocalEvent(gun, ref ammo);
        return ammo;
    }

    [Test]
    public async Task S4CapacitorChangesActualShotCostAndRejectsUnderfundedShots()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var launch = new EntityCoordinates(map.MapUid, 1000, 1000);
            var slots = entities.System<ItemSlotsSystem>();
            foreach (var (name, tier, factor, shield) in new[]
                     {
                         ("CapacitorStockPart", 1, 1f, 1f),
                         ("AdvancedCapacitorStockPart", 2, 0.85f, 0.92f),
                         ("SuperCapacitorStockPart", 3, 0.70f, 0.84f),
                         ("QuadraticCapacitorStockPart", 4, 0.55f, 0.75f),
                     })
            {
                launch = launch.Offset(new Vector2(0, 10));
                var mech = entities.SpawnEntity("AFFlail", launch);
                var pilot = entities.SpawnEntity("MobHuman", launch);
                var weapon = entities.SpawnEntity("MediumMechDMR", launch);
                PrepareMech(entities, mech, pilot, weapon, launch);
                var cap = entities.SpawnEntity(name, launch);
                const string slot = MechUpgradesComponent.CapacitorSlot;
                var upgrades = entities.GetComponent<MechUpgradesComponent>(mech);
                Assert.That(slots.TryInsert(mech, slot, cap, pilot), Is.False);
                Assert.That(slots.TryInsert(mech, slot, cap, null), Is.True);
                Assert.That(slots.TryEject(mech, slot, null, out var removed), Is.True);
                Assert.That(removed, Is.EqualTo(cap));
                Assert.That(upgrades.WeaponFactor, Is.EqualTo(1f));
                Assert.That(slots.TryInsert(mech, slot, cap, null), Is.True);
                Assert.That(upgrades.Tier, Is.EqualTo(tier));
                Assert.That(upgrades.ShieldFactor, Is.EqualTo(shield));
                var chassis = entities.GetComponent<MechComponent>(mech);
                var battery = chassis.BatterySlot.ContainedEntity!.Value;
                var cost = 120 * 0.95f * 0.7f * factor;
                var power = entities.System<BatterySystem>();
                var target = launch.Offset(new Vector2(500, 0));
                power.SetCharge(battery, cost - 1);
                Assert.That(Ammo(entities, weapon).Count, Is.Zero, name);
                var gun = entities.GetComponent<GunComponent>(weapon);
                var next = gun.NextFire;
                entities.System<GunSystem>().AttemptShoot(mech, weapon, gun, target);
                Assert.That(gun.NextFire, Is.EqualTo(next));
                Assert.That(chassis.Energy.Float(), Is.EqualTo(cost - 1).Within(0.02));
                power.SetCharge(battery, cost * 3 + 1);
                Assert.That(Ammo(entities, weapon).Count, Is.EqualTo(3), name);
                power.SetCharge(battery, cost + 1);
                Assert.That(Ammo(entities, weapon).Count, Is.EqualTo(1), name);
                FireFromRadar(entities, mech, pilot, weapon, target);
                Assert.That(gun.NextFire, Is.GreaterThan(next));
                entities.System<GunSystem>().AttemptShoot(mech, weapon, gun, target);
                Assert.That(chassis.Energy.Float(), Is.EqualTo(1).Within(0.02));
                Assert.That(Ammo(entities, weapon).Count, Is.Zero, name);
            }
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("AFInterceptorM", "MediumMechDMR", 200f, 1f)]
    [TestCase("AFFlailPDV", "MediumMechDMR", 120f, 0.7f)]
    [TestCase("AFFlailETSF", "LightMechaAutocannon", 60f, 0.7f)]
    [TestCase("AFMace", "HeavyMechCannon", 100f, 0.7f)]
    public async Task MountedWeaponsUseTheChassisEnergyDiscount(string chassis, string weaponPrototype, float cost, float discount)
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var launch = new EntityCoordinates(map.MapUid, 1000, 1000);
            var mech = entities.SpawnEntity(chassis, launch);
            var pilot = entities.SpawnEntity("MobHuman", launch);
            var weapon = entities.SpawnEntity(weaponPrototype, launch);
            PrepareMech(entities, mech, pilot, weapon, launch);
            var chassisComponent = entities.GetComponent<MechComponent>(mech);
            Assert.That(chassisComponent.EquipmentContainer.Contains(weapon), Is.True);
            var battery = entities.GetComponent<BatteryComponent>(weapon);
            entities.System<BatterySystem>().SetCharge(weapon, battery.MaxCharge - cost);
            var previousEnergy = chassisComponent.Energy;
            FireFromRadar(entities, mech, pilot, weapon, launch.Offset(new Vector2(500, 0)));
            Assert.That(entities.GetComponent<GunComponent>(weapon).NextFire, Is.GreaterThan(TimeSpan.Zero));
            Assert.That((previousEnergy - chassisComponent.Energy).Float(), Is.EqualTo(cost * 0.95f * discount).Within(0.02f));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task RavagerSpeedAndLeadUseTheOriginalRange()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var launch = new EntityCoordinates(map.MapUid, 1000, 1000);
            var mech = entities.SpawnEntity("AFFlail", launch);
            var pilot = entities.SpawnEntity("MobHuman", launch);
            var weapon = entities.SpawnEntity("HeavyMechProjector", launch);
            PrepareMech(entities, mech, pilot, weapon, launch);
            var gun = entities.GetComponent<GunComponent>(weapon);
            Assert.That(gun.ProjectileSpeedModified, Is.EqualTo(110.4f));
            var ballistics = entities.System<MechBallisticsSystem>();
            var distance = 96f * 20.83f;
            Assert.That(ballistics.TryGetAim(mech, (weapon, gun), launch.Position + new Vector2(distance - 1f, 0), Vector2.Zero, out _), Is.True);
            Assert.That(ballistics.TryGetAim(mech, (weapon, gun), launch.Position + new Vector2(distance + 1f, 0), Vector2.Zero, out _), Is.False);

            var crossing = launch.Position + new Vector2(800f, 0f);
            var crossingSpeed = Vector2.UnitY * 50f;
            Assert.That(ballistics.TryGetAim(mech, (weapon, gun), crossing, crossingSpeed, out var aim), Is.True);
            FireFromRadar(entities, mech, pilot, weapon, new EntityCoordinates(map.MapUid, aim));
            var projectile = entities.EntityQuery<ProjectileComponent>().Single(p => p.Weapon == weapon).Owner;
            var velocity = entities.System<SharedPhysicsSystem>().GetMapLinearVelocity(projectile);
            var lifetime = entities.GetComponent<TimedDespawnComponent>(projectile).Lifetime;
            Assert.That(velocity.Length() * lifetime, Is.EqualTo(distance).Within(0.02f));
            var time = (crossing.X - launch.X) / velocity.X;
            Assert.That(Vector2.Distance(launch.Position + velocity * time, crossing + crossingSpeed * time), Is.LessThan(1f));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task MetronomeFiresImmediatelyThenAtItsReducedRateFromRadar()
    {
        const float fireRate = 3.06f;
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var server = pair.Server;
        var entities = server.EntMan;
        var timing = server.ResolveDependency<IGameTiming>();
        var origin = new EntityCoordinates(map.MapUid, 1000, 1000);
        var target = origin.Offset(new Vector2(800f, 0f));
        EntityUid mech = default, pilot = default, gun = default;
        await server.WaitAssertion(() =>
        {
            mech = entities.SpawnEntity("AFFlail", origin);
            pilot = entities.SpawnEntity("MobHuman", origin);
            gun = entities.SpawnEntity("HeavyMechCannon", origin);
            PrepareMech(entities, mech, pilot, gun, origin);
            Assert.That(entities.GetComponent<GunComponent>(gun).SelectedMode, Is.EqualTo(SelectiveFire.FullAuto));
            Assert.That(entities.GetComponent<GunComponent>(gun).FireRateModified, Is.EqualTo(fireRate));
        });

        var shots = new List<TimeSpan>();
        for (var tick = 0; tick <= timing.TickRate + 1; tick++)
        {
            await server.WaitAssertion(() =>
            {
                FireFromRadar(entities, mech, pilot, gun, target);
                var count = entities.EntityQuery<ProjectileComponent>().Count(p => p.Weapon == gun);
                Assert.That(count, Is.InRange(shots.Count, shots.Count + 1));
                if (count > shots.Count)
                    shots.Add(timing.CurTime);

                if (tick == 0)
                    Assert.That(count, Is.EqualTo(1), "The initial click must fire immediately.");
            });
            await server.WaitRunTicks(1);
        }

        Assert.That(shots, Has.Count.EqualTo(4));
        for (var shot = 1; shot < shots.Count; shot++)
            Assert.That((shots[shot] - shots[0]).TotalSeconds, Is.EqualTo(shot / (double) fireRate).Within(1d / timing.TickRate + 0.0001));

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task MechAmmoDamageIsLocalAndHeavyShotsDamageMaulerArmor()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var mapId = entities.GetComponent<TransformComponent>(map.MapUid).MapID;
            Assert.That(entities.System<MapLoaderSystem>().TryLoadGrid(mapId,
                new ResPath("/SharedMaps/_Mono/Shuttles/World/mauler.yml"), out var drone), Is.True);
            Assert.That(drone, Is.Not.Null);
            var mauler = drone!.Value.Owner;
            var walls = entities.EntityQuery<MetaDataComponent, TransformComponent>()
                .Where(entry => entry.Item2.GridUid == mauler)
                .ToLookup(entry => entry.Item1.EntityPrototype?.ID);
            var hull = walls["WallPlastitanium"].Take(2).Select(entry => entry.Item1.Owner).ToArray();
            var plating = hull[0];
            var wall = walls["WallReinforced"].First().Item1.Owner;
            var space = new EntityCoordinates(map.MapUid, 1000, 1000);
            var girder = entities.SpawnEntity("ReinforcedGirder", map.GridCoords);
            var human = entities.SpawnEntity("MobHuman", space);
            var projectiles = entities.System<SharedProjectileSystem>();

            Assert.That(Hit("MechMetronomeProjectile", girder).GetTotal().Float(), Is.Positive);
            Assert.That(Hit("MechMetronomeProjectile", human).DamageDict.ContainsKey("Structural"), Is.False);

            var wallHit = Hit("MechMetronomeProjectile", wall);
            Assert.That(wallHit.DamageDict["Structural"].Float(), Is.GreaterThan(250f));
            var firstPlatingHit = Hit("MechMetronomeProjectile", plating);
            Assert.That(firstPlatingHit.GetTotal().Float(), Is.GreaterThanOrEqualTo(500f));
            for (var shot = 1; shot < 6 && !IsBreached(); shot++)
                Assert.That(Hit("MechMetronomeProjectile", plating).GetTotal().Float(), Is.Positive);
            Assert.That(IsBreached(), Is.True, "The cannon should breach Mauler armor in six hits or fewer.");
            Assert.That(Hit("MechRavagerProjectile", hull[1]).DamageDict["Structural"].Float(), Is.GreaterThan(170f));

            var prototypes = pair.Server.ResolveDependency<IPrototypeManager>();
            AssertDamage("280mmRocket", ("Structural", 718.75f), ("Blunt", 143.75f), ("Heat", 71.88f));
            AssertDamage("MechMetronomeProjectile", ("Structural", 780f), ("Piercing", 187.2f), ("Blunt", 156f));
            AssertDamage("MechRavagerProjectile", ("Structural", 904.8f), ("Heat", 113.1f), ("Radiation", 56.55f));
            AssertDamage("MechTOWMissile", ("Structural", 240f), ("Blunt", 210f), ("Heat", 60f));
            AssertDamage("120mmBulletHE", ("Structural", 250f), ("Piercing", 60f), ("Blunt", 50f));
            AssertDamage("MechMediumPlasmaProjectile", ("Structural", 400f), ("Heat", 50f), ("Radiation", 25f));
            AssertDamage("ShipMissileASM150", ("Structural", 200f), ("Blunt", 175f), ("Heat", 50f));

            bool IsBreached() => entities.IsQueuedForDeletion(plating) || entities.Deleted(plating);

            DamageSpecifier Hit(string ammo, EntityUid target)
            {
                var projectile = entities.SpawnEntity(ammo, space);
                return projectiles.ProjectileCollide((projectile, entities.GetComponent<ProjectileComponent>(projectile),
                    entities.GetComponent<PhysicsComponent>(projectile)), target)!;
            }

            void AssertDamage(string ammo, params (string Type, float Value)[] expected)
            {
                var prototype = prototypes.Index<EntityPrototype>(ammo);
                Assert.That(prototype.TryComp<ProjectileComponent>(out var projectile, entities.ComponentFactory), Is.True);
                foreach (var (type, value) in expected)
                    Assert.That(projectile!.Damage.DamageDict[type].Float(), Is.EqualTo(value), $"{ammo}: {type}");
            }
        });
        await pair.CleanReturnAsync();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task MechExplosiveAmmoScalesDamageOnceWithoutChangingBlastCoverage(bool micro)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        var server = pair.Server;
        var entities = server.EntMan;
        var samples = new List<(string Ammo, EntityUid[] Baseline, EntityUid[] Boosted, float Multiplier)>();
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(MonolithPerformanceCVars.MicroExplosions, micro);
            server.CfgMan.SetCVar(MonolithPerformanceCVars.MicroExplosionMaxTotal, 200f);
            server.CfgMan.SetCVar(MonolithPerformanceCVars.MicroExplosionMaxTile, 100f);
            var maps = entities.System<SharedMapSystem>();
            var transform = entities.System<SharedTransformSystem>();
            var explosions = entities.System<ExplosionSystem>();
            var floor = new Tile(server.ResolveDependency<ITileDefinitionManager>()["Plating"].TileId);
            var position = 0f;
            foreach (var (ammo, multiplier) in new[] { ("280mmRocket", 1.15f), ("MechMetronomeProjectile", 1.3f), ("MechRavagerProjectile", 1.3f) })
                samples.Add((ammo, Detonate(ammo, multiplier, true), Detonate(ammo, multiplier, false), multiplier));

            EntityUid[] Detonate(string ammo, float multiplier, bool baseline)
            {
                var grid = maps.CreateGridEntity(map.MapId);
                position += 48f;
                transform.SetCoordinates(grid, new EntityCoordinates(map.MapUid, position, 1000f));
                var tiles = new List<(Vector2i, Tile)>();
                for (var x = -6; x <= 9; x++)
                for (var y = -5; y <= 5; y++)
                    tiles.Add((new Vector2i(x, y), floor));
                maps.SetTiles(grid, tiles);

                var probes = new EntityUid[10];
                for (var i = 0; i < probes.Length; i++)
                {
                    probes[i] = entities.SpawnEntity(null, new EntityCoordinates(grid, i + 0.5f, 0.5f));
                    entities.AddComponent<DamageableComponent>(probes[i]);
                }

                var projectile = entities.SpawnEntity(ammo, new EntityCoordinates(grid, 0.5f, 0.5f));
                var explosive = entities.GetComponent<ExplosiveComponent>(projectile);
                Assert.That(explosive.DamageMultiplier, Is.EqualTo(multiplier), ammo);
                if (baseline)
                    explosive.DamageMultiplier = 1f;
                explosions.TriggerExplosive(projectile);
                return probes;
            }
        });

        await server.WaitRunTicks(120);
        await server.WaitAssertion(() =>
        {
            foreach (var (ammo, baseline, boosted, multiplier) in samples)
            {
                Assert.That(entities.GetComponent<DamageableComponent>(baseline[0]).TotalDamage.Float(), Is.Positive, ammo);
                Assert.That(entities.GetComponent<DamageableComponent>(baseline[^1]).TotalDamage.Int(), Is.Zero, ammo);
                for (var i = 0; i < baseline.Length; i++)
                {
                    var before = entities.GetComponent<DamageableComponent>(baseline[i]).TotalDamage.Float();
                    var after = entities.GetComponent<DamageableComponent>(boosted[i]).TotalDamage.Float();
                    Assert.That(after > 0f, Is.EqualTo(before > 0f), $"{ammo}, tile {i}, blast coverage");
                    Assert.That(after, Is.EqualTo(before * multiplier).Within(0.1f), $"{ammo}, tile {i}, blast damage");
                }
            }
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("SpawnDroneWasp")]
    [TestCase("SpawnDroneMauler")]
    [TestCase("SpawnDroneQuake")]
    public async Task BazookaAcquiresAndKeepsLockOnAHostileGrid(string prototype)
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        EntityUid rocket = default, target = default;
        await pair.Server.WaitAssertion(() =>
        {
            var transform = entities.System<SharedTransformSystem>();
            target = SpawnDrone(entities, prototype, new EntityCoordinates(map.MapUid, 1000, 1000));
            var destination = entities.System<MechBallisticsSystem>().GetContactPosition(target, entities.GetComponent<PhysicsComponent>(target));
            // Start at 330 m and 70 degrees, outside the new sector. Move the target in after launch.
            var offset = Angle.FromDegrees(70).ToVec() * 330f;
            var launch = new EntityCoordinates(map.MapUid, destination - offset);
            rocket = entities.SpawnEntity("280mmRocket", launch);
            transform.SetWorldRotation(rocket, Angle.FromWorldVec(Vector2.UnitX));
            transform.SetCoordinates(map.Grid.Owner, launch.Offset(new Vector2(80, 15)));
            entities.SpawnEntity("NpcStationAiRammer", map.GridCoords); // An AI marker on a neutral grid must not attract the rocket.
            var seeker = entities.GetComponent<TargetSeekingComponent>(rocket);
            Assert.That(seeker.DetectionRange, Is.EqualTo(400f));
            Assert.That(seeker.ScanArc, Is.EqualTo(120f));
            Assert.That(seeker.TurnRate!.Value.Theta, Is.EqualTo(225d));
            Assert.That(seeker.AcquisitionInterval, Is.EqualTo(0.1f));
            Assert.That(seeker.MaxSpeed, Is.EqualTo(165.6f));
            Assert.That(entities.GetComponent<TimedDespawnComponent>(rocket).Lifetime * seeker.MaxSpeed, Is.EqualTo(18.9f * 144f).Within(0.01f));
        });

        await pair.Server.WaitRunTicks(1);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(entities.GetComponent<TargetSeekingComponent>(rocket).CurrentTarget, Is.Null);
            var transform = entities.System<SharedTransformSystem>();
            var shift = (Angle.FromDegrees(50).ToVec() - Angle.FromDegrees(70).ToVec()) * 330f;
            transform.SetCoordinates(target, new EntityCoordinates(map.MapUid, transform.GetWorldPosition(target) + shift));
        });

        var tickRate = pair.Server.ResolveDependency<IGameTiming>().TickRate;
        await pair.Server.WaitRunTicks((int) Math.Ceiling(tickRate * 0.1));
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(entities.GetComponent<TargetSeekingComponent>(rocket).CurrentTarget, Is.EqualTo(target));
            var transform = entities.System<SharedTransformSystem>();
            transform.SetCoordinates(target, new EntityCoordinates(map.MapUid, transform.GetWorldPosition(rocket) + Vector2.UnitY * 330f));
            entities.System<SharedPhysicsSystem>().SetLinearVelocity(target, Vector2.UnitY * 100f);
        });
        await pair.Server.WaitRunTicks(tickRate / 2);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(entities.GetComponent<TargetSeekingComponent>(rocket).CurrentTarget, Is.EqualTo(target));
            var speed = entities.System<SharedPhysicsSystem>().GetMapLinearVelocity(rocket);
            Assert.That(speed.Y, Is.Positive);
            Assert.That(speed.Length(), Is.LessThanOrEqualTo(165.61f));
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("SpawnDroneWasp", 0f, false)]
    [TestCase("SpawnDroneMauler", 75f, false)]
    [TestCase("SpawnDroneQuake", 45f, true)]
    public async Task BazookaHitsTheHullEvenAfterAnOvershoot(string prototype, float targetSpeed, bool overshoot)
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var server = pair.Server;
        var entities = server.EntMan;
        var physics = entities.System<SharedPhysicsSystem>();
        var tickRate = server.ResolveDependency<IGameTiming>().TickRate;
        EntityUid rocket = default, target = default;
        Dictionary<EntityUid, float> hullBefore = new();
        await server.WaitAssertion(() =>
        {
            var transform = entities.System<SharedTransformSystem>();
            target = SpawnDrone(entities, prototype, new EntityCoordinates(map.MapUid, 1000, 1000));
            var center = entities.System<MechBallisticsSystem>().GetContactPosition(target, entities.GetComponent<PhysicsComponent>(target));
            var offset = overshoot ? Vector2.UnitX * 55f : -Angle.FromDegrees(40).ToVec() * 315f;
            rocket = entities.SpawnEntity("280mmRocket", new EntityCoordinates(map.MapUid, center + offset));
            transform.SetWorldRotation(rocket, Angle.FromWorldVec(Vector2.UnitX));
            var seeker = entities.GetComponent<TargetSeekingComponent>(rocket);
            if (overshoot)
            {
                seeker.Launched = true;
                entities.System<TargetSeekingSystem>().SetSeekerTarget((rocket, seeker), target);
            }
            physics.SetLinearVelocity(rocket, Vector2.UnitX * (overshoot ? seeker.MaxSpeed : 28.75f));
            physics.SetLinearVelocity(target, Vector2.UnitY * targetSpeed);
            if (targetSpeed > 0f)
                physics.SetAngularVelocity(target, 0.2f);

            hullBefore = entities.EntityQuery<DamageableComponent, TransformComponent>()
                .Where(entry => entry.Item2.GridUid == target && entry.Item2.Anchored && entities.HasComponent<FixturesComponent>(entry.Item1.Owner))
                .ToDictionary(entry => entry.Item1.Owner, entry => entry.Item1.TotalDamage.Float());
            Assert.That(hullBefore, Is.Not.Empty);
        });

        var firstSample = Math.Max(1, tickRate / 10);
        await server.WaitRunTicks(firstSample);
        await server.WaitAssertion(() =>
        {
            Assert.That(entities.GetComponent<TargetSeekingComponent>(rocket).CurrentTarget, Is.EqualTo(target));
            var point = entities.GetComponent<BazookaFlightComponent>(rocket).HullPoint;
            Assert.That(point, Is.Not.Null);
            Assert.That(entities.GetComponent<TransformComponent>(point!.Value.EntityId).GridUid, Is.EqualTo(target));
            if (overshoot)
                Assert.That(physics.GetMapLinearVelocity(rocket).Length(), Is.LessThan(155f), "A sharp return turn must shed speed.");
        });

        await server.WaitRunTicks(tickRate * 6);
        await server.WaitAssertion(() =>
        {
            Assert.That(entities.EntityExists(rocket), Is.False, "The rocket should reach the hull before its 16-second timeout.");
            Assert.That(hullBefore.Any(entry => !entities.EntityExists(entry.Key) ||
                entities.GetComponent<DamageableComponent>(entry.Key).TotalDamage.Float() > entry.Value), Is.True);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task BazookaPrioritizesTheRadarContactAndReacquiresAfterItsLoss()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        EntityUid rocket = default, intended = default, nearer = default;
        await pair.Server.WaitAssertion(() =>
        {
            var launch = new EntityCoordinates(map.MapUid, 1000, 1000);
            intended = SpawnDrone(entities, "SpawnDroneMauler", launch.Offset(new Vector2(1000, 5)));
            nearer = SpawnDrone(entities, "SpawnDroneWasp", launch.Offset(new Vector2(250, 0)));
            var ally = SpawnDrone(entities, "SpawnDroneQuake", launch.Offset(new Vector2(150, 5)));
            var mech = entities.SpawnEntity("AFFlail", launch);
            var pilot = entities.SpawnEntity("MobHuman", launch);
            entities.EnsureComponent<CompanyComponent>(ally).CompanyName = "TSF";
            entities.EnsureComponent<CompanyComponent>(pilot).CompanyName = "TSF";
            var weapon = entities.SpawnEntity("HeavyMechRPG", launch);
            PrepareMech(entities, mech, pilot, weapon, launch);
            var ballistics = entities.System<MechBallisticsSystem>();
            var hull = ballistics.GetContactPosition(intended, entities.GetComponent<PhysicsComponent>(intended));
            var allyCenter = ballistics.GetContactPosition(ally, entities.GetComponent<PhysicsComponent>(ally));
            Assert.That(entities.System<TargetSeekingSystem>().GetPriorityShuttleTarget(mech, entities.GetNetEntity(ally),
                new MapCoordinates(launch.Position, map.MapId), new MapCoordinates(allyCenter, map.MapId), 5220f), Is.Null);
            FireFromRadar(entities, mech, pilot, weapon, new EntityCoordinates(map.MapUid, hull + Vector2.UnitY * 7f), intended);
            rocket = entities.EntityQuery<ProjectileComponent>().Single(projectile => projectile.Weapon == weapon).Owner;
            Assert.That(entities.GetComponent<TargetSeekingComponent>(rocket).CurrentTarget, Is.EqualTo(intended));
            Assert.That(entities.GetComponent<GunComponent>(weapon).Target, Is.Null);
        });
        await pair.Server.WaitRunTicks(1);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(entities.GetComponent<TargetSeekingComponent>(rocket).CurrentTarget, Is.EqualTo(intended));
            entities.GetComponent<NpcDroneCleanupComponent>(intended).Defeated = true;
        });
        await pair.Server.WaitRunTicks(5);
        await pair.Server.WaitAssertion(() =>
            Assert.That(entities.GetComponent<TargetSeekingComponent>(rocket).CurrentTarget, Is.EqualTo(nearer)));

        await pair.CleanReturnAsync();
    }

    private static EntityUid SpawnDrone(IEntityManager entities, string prototype, EntityCoordinates coordinates)
    {
        var existing = entities.EntityQuery<NpcDroneCleanupComponent>().Select(drone => drone.Owner).ToHashSet();
        entities.SpawnEntity(prototype, coordinates);
        var grid = entities.EntityQuery<NpcDroneCleanupComponent>().Single(drone => !existing.Contains(drone.Owner));
        Assert.That(grid.Cores, Is.Not.Empty, prototype);
        return grid.Owner;
    }

    [Test]
    public async Task RadarCorrectsShotsOnlyForAnUnoccupiedActiveDroneNearTheCursor()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = true });
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var ballistics = entities.System<MechBallisticsSystem>();
            var physics = entities.System<SharedPhysicsSystem>();
            var grid = map.Grid.Owner;
            var position = ballistics.GetContactPosition(grid, entities.GetComponent<PhysicsComponent>(grid));
            var origin = new EntityCoordinates(map.MapUid, position - Vector2.UnitX * 210f);
            var mech = entities.SpawnEntity("AFFlail", origin);
            var pilot = entities.SpawnEntity("MobHuman", origin);
            var weapon = entities.SpawnEntity("HeavyMechCannon", origin);
            PrepareMech(entities, mech, pilot, weapon, origin);
            physics.SetLinearVelocity(mech, Vector2.UnitY * 50f);

            var gun = entities.GetComponent<GunComponent>(weapon);
            var radar = entities.GetComponent<MechRadarComponent>(mech);
            var cursor = new EntityCoordinates(map.MapUid, position);
            Assert.That(ballistics.TryGetAim(mech, (weapon, gun), position, Vector2.Zero, out var lead), Is.True);
            Assert.That(Vector2.Distance(lead, position), Is.GreaterThan(8f));

            CheckShot(cursor, position); // An ordinary hull is visual only.
            var drone = entities.AddComponent<NpcDroneCleanupComponent>(grid);
            drone.Cores.Add(entities.SpawnEntity("NpcStationAiRammer", map.GridCoords));
            CheckShot(cursor, lead);
            CheckShot(new EntityCoordinates(map.MapUid, lead + Vector2.UnitY), lead);
            var outside = cursor.Offset(Vector2.UnitY * 9f);
            CheckShot(outside, outside.Position);

            drone.Defeated = true;
            CheckShot(cursor, position);
            drone.Defeated = false;
            var passenger = entities.SpawnEntity("MobHuman", map.GridCoords);
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), passenger);
            CheckShot(cursor, position);

            void CheckShot(EntityCoordinates target, Vector2 expected)
            {
                radar.NextRadarFireAttempt = default;
                gun.NextFire = default;
                physics.SetLinearVelocity(mech, Vector2.UnitY * 50f);
                FireFromRadar(entities, mech, pilot, weapon, target, grid);
                Assert.That(Vector2.Distance(gun.ShootCoordinates!.Value.Position, expected), Is.LessThan(0.05f));
                var projectile = entities.EntityQuery<ProjectileComponent>().Where(p => p.Weapon == weapon).MaxBy(p => p.Owner.Id)!;
                var mapVelocity = physics.GetMapLinearVelocity(projectile.Owner);
                var direction = Vector2.Normalize(expected - origin.Position);
                Assert.That(Vector2.Distance(mapVelocity, direction * gun.ProjectileSpeedModified + Vector2.UnitY * 50f), Is.LessThan(5f));
            }
        });
        await pair.CleanReturnAsync();
    }

    private static void PrepareMech(IEntityManager entities, EntityUid mech, EntityUid pilot, EntityUid weapon, EntityCoordinates origin)
    {
        var system = entities.System<MechSystem>();
        system.InsertBattery(mech, entities.SpawnEntity("PowerCageMech", origin));
        Assert.That(system.TryInsert(mech, pilot), Is.True);
        system.InsertEquipment(mech, weapon);
        entities.GetComponent<MechComponent>(mech).CurrentSelectedEquipment = weapon;
        entities.System<SharedCombatModeSystem>().SetInCombatMode(pilot, true);
    }

    private static void FireFromRadar(IEntityManager entities, EntityUid mech, EntityUid pilot, EntityUid weapon, EntityCoordinates target,
        EntityUid? candidate = null)
    {
        var message = new MechRadarFireMessage(entities.GetNetCoordinates(target), entities.GetNetEntity(weapon), entities.GetNetEntity(candidate))
        {
            Actor = pilot,
            UiKey = RadarConsoleUiKey.Key,
        };
        entities.EventBus.RaiseLocalEvent(mech, message);
    }
}
