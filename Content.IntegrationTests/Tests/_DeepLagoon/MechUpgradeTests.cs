using System.IO;
using System.Linq;
using System.Numerics;
using Content.Client.Mech.Ui;
using Content.Server.Explosion.EntitySystems;
using Content.Server.Lathe;
using Content.Server.Mech.Components;
using Content.Server.Mech.Systems;
using Content.Server.Power.Components;
using Content.Shared.Power.Components;
using Content.Server.Power.EntitySystems;
using Content.Server.Research.Systems;
using Content.Server.Weapons.Ranged.Systems;
using Content.Shared.Construction;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Damage;
using Content.Shared.Explosion.Components;
using Content.Shared.Mech;
using Content.Shared.Mech.Components;
using Content.Shared.Projectiles;
using Content.Shared.Research.Components;
using Content.Shared.Research.Prototypes;
using Content.Shared.Weapons.Ranged.Components;
using Content.Shared.Wires;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class MechUpgradeTests
{
    private const string Shield = MechUpgradesComponent.ShieldSlot;
    private const int Capacity = 2400;

    // BaseMech opts out of map saves. Exercise the component lifecycle without
    // changing the production rules for parking and space chunk snapshots.
    [TestPrototypes]
    private const string SavableMech = """
        - type: entity
          id: DLTestSavableS4
          parent: AFFlail
          save: true
        """;

    [Test]
    public async Task InstalledPartsRequireOpenServicePanelAndSurviveOnSavableChassis()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var mech = em.SpawnEntity("DLTestSavableS4", map.GridCoords);
            var tech = em.SpawnEntity("MobHuman", map.GridCoords);
            var module = em.SpawnEntity("MechShieldGenerator", map.GridCoords);
            var part = em.SpawnEntity("SuperCapacitorStockPart", map.GridCoords);
            var slots = em.System<ItemSlotsSystem>();
            var panel = em.GetComponent<WiresPanelComponent>(mech);
            Assert.That(slots.TryInsert(mech, Shield, module, tech), Is.False);
            Assert.That(em.System<SharedWiresSystem>().TogglePanel(mech, panel, true, tech), Is.True);
            Assert.That(slots.TryInsert(mech, Shield, module, tech), Is.True);
            Assert.That(slots.TryInsert(mech, MechUpgradesComponent.CapacitorSlot, part, tech), Is.True);
            Assert.That(em.System<SharedWiresSystem>().TogglePanel(mech, panel, false, tech), Is.True);
            Assert.That(slots.TryEject(mech, Shield, tech, out _), Is.False);
            var loader = em.System<MapLoaderSystem>();
            using var writer = new StringWriter();
            Assert.That(loader.TrySaveEntity(mech, writer), Is.True);
            Assert.That(loader.TryLoadEntity(new StringReader(writer.ToString()),
                "S4 with service parts", out var copy), Is.True);
            var restored = copy!.Value.Owner;
            var upgrades = em.GetComponent<MechUpgradesComponent>(restored);
            Assert.That(slots.GetItemOrNull(restored, Shield), Is.Not.Null.And.Not.EqualTo(module));
            Assert.That(upgrades.State, Is.EqualTo(MechShieldState.Off));
            Assert.That(upgrades.Shield, Is.EqualTo(Capacity));
            Assert.That(upgrades.Tier, Is.EqualTo(3));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ShieldAbsorbsOnceAndKeepsCooldownOnReinstallAndSave()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var clock = pair.Server.ResolveDependency<IGameTiming>();
        await pair.Server.WaitAssertion(() =>
        {
            var slots = em.System<ItemSlotsSystem>();
            var mechs = em.System<MechSystem>();
            var damage = em.System<DamageableSystem>();
            var mech = em.SpawnEntity("AFMace", map.GridCoords);
            var other = em.SpawnEntity("AFInterceptorM", map.GridCoords);
            Assert.That(em.HasComponent<MechUpgradesComponent>(other), Is.False);
            var pilot = em.SpawnEntity("MobHuman", map.GridCoords);
            var cell = em.SpawnEntity("PowerCageMech", map.GridCoords);
            mechs.InsertBattery(mech, cell);
            Assert.That(mechs.TryInsert(mech, pilot), Is.True);
            var module = em.SpawnEntity("MechShieldGenerator", map.GridCoords);
            var gen = em.GetComponent<MechShieldGeneratorComponent>(module);
            Assert.That(gen.BreachThreshold, Is.EqualTo(1800));
            Assert.That(gen.RegenPerSecond, Is.EqualTo(100));
            var upgrades = em.GetComponent<MechUpgradesComponent>(mech);
            var hull = em.GetComponent<MechComponent>(mech);
            var hp = hull.Integrity;
            Assert.That(slots.TryInsert(mech, Shield, module, null), Is.True);
            Assert.That(slots.TryInsert(mech, Shield,
                em.SpawnEntity("MechShieldGenerator", map.GridCoords), null), Is.False);
            SetShield(em, mech, other, true);
            Assert.That(upgrades.Enabled, Is.False);
            var energy = hull.Energy;
            SetShield(em, mech, pilot, true);
            Assert.That(upgrades.State, Is.EqualTo(MechShieldState.Active));
            SetShield(em, mech, pilot, true);
            SetShield(em, mech, other, false);
            Assert.That(upgrades.State, Is.EqualTo(MechShieldState.Active));
            Assert.That((energy - hull.Energy).Float(), Is.EqualTo(11));
            var hit = new DamageSpecifier { DamageDict = { ["Blunt"] = 100 } };
            foreach (var id in new[]
                     {
                         "BulletPistol", "BulletLaser", "RedLightLaser", "BulletRocket", "MechMediumPlasmaProjectile"
                     })
            {
                var tool = em.SpawnEntity(id, MapCoordinates.Nullspace);
                Assert.That(damage.TryChangeDamage(mech, hit, true, tool: tool), Is.Null);
                Assert.That(damage.TryChangeDamage(pilot, hit, true, tool: tool), Is.Null);
            }
            damage.TryChangeDamage(mech, hit, true, originFlag: DamageableSystem.DamageOriginFlag.Explosion);
            Assert.That(hull.Integrity, Is.EqualTo(hp));
            Assert.That(upgrades.Shield, Is.EqualTo(Capacity - 600));
            Assert.That((gen.RechargeAt - clock.CurTime).TotalSeconds, Is.EqualTo(5));
            Assert.That((energy - hull.Energy).Float(), Is.EqualTo(59));
            damage.TryChangeDamage(mech, hit, true, ignoreGlobalModifiers: true);
            Assert.That((hp - hull.Integrity).Float(), Is.EqualTo(100));
            Assert.That(upgrades.Shield, Is.EqualTo(Capacity - 600));
            var bullet = em.SpawnEntity("BulletPistol", MapCoordinates.Nullspace);
            for (var i = 0; i < 4; i++)
                damage.TryChangeDamage(mech, hit * 4f, true, tool: bullet);
            damage.TryChangeDamage(mech, hit, true, tool: bullet);
            damage.TryChangeDamage(mech, hit * 2f, true, ignoreGlobalModifiers: true, tool: bullet);
            Assert.That((hp - hull.Integrity).Float(), Is.EqualTo(200).Within(0.02));
            Assert.That(gen.Collapsed, Is.True);
            var until = gen.RechargeAt;
            Assert.That((until - clock.CurTime).TotalSeconds, Is.EqualTo(20));
            SetShield(em, mech, pilot, false);
            SetShield(em, mech, pilot, false);
            Assert.That(upgrades.State, Is.EqualTo(MechShieldState.Off));
            gen.NextEffect = TimeSpan.Zero;
            SetShield(em, mech, pilot, true);
            Assert.That(upgrades.Effect, Is.EqualTo(MechShieldEffect.None));
            Assert.That(upgrades.State, Is.EqualTo(MechShieldState.Broken));
            Assert.That(slots.TryEject(mech, Shield, null, out var returned), Is.True);
            Assert.That(returned, Is.EqualTo(module));
            Assert.That(upgrades.State, Is.EqualTo(MechShieldState.Missing));
            Assert.That(slots.TryInsert(mech, Shield, module, null), Is.True);
            SetShield(em, mech, pilot, true);
            Assert.That(upgrades.State, Is.EqualTo(MechShieldState.Broken));
            Assert.That(gen.RechargeAt, Is.EqualTo(until));
            Assert.That(slots.TryEject(mech, Shield, null, out _), Is.True);
            var loader = em.System<MapLoaderSystem>();
            using var writer = new StringWriter();
            Assert.That(loader.TrySaveEntity(module, writer), Is.True);
            Assert.That(loader.TryLoadEntity(new StringReader(writer.ToString()),
                "mech shield", out var copy), Is.True);
            var saved = em.GetComponent<MechShieldGeneratorComponent>(copy!.Value.Owner);
            Assert.That(saved.Remaining, Is.Zero);
            Assert.That(saved.Collapsed, Is.True);
            Assert.That(saved.RechargeAt, Is.EqualTo(until).Within(TimeSpan.FromMilliseconds(1)));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task CapacitorDiscountsUpkeepSeparatelyFromAbsorptionAndRegeneration()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var mech = em.SpawnEntity("AFFlail", map.GridCoords);
            var pilot = em.SpawnEntity("MobHuman", map.GridCoords);
            em.System<MechSystem>().InsertBattery(mech, em.SpawnEntity("PowerCageMech", map.GridCoords));
            Assert.That(em.System<MechSystem>().TryInsert(mech, pilot), Is.True);
            var hull = em.GetComponent<MechComponent>(mech);
            var module = em.SpawnEntity("MechShieldGenerator", map.GridCoords);
            var slots = em.System<ItemSlotsSystem>();
            Assert.That(slots.TryInsert(mech, Shield, module, null), Is.True);
            var gen = em.GetComponent<MechShieldGeneratorComponent>(module);
            var system = em.System<MechShieldSystem>();
            var hit = new DamageSpecifier { DamageDict = { ["Blunt"] = 50 } };
            const string slot = MechUpgradesComponent.CapacitorSlot;
            foreach (var (part, upkeep, active) in new[]
                     {
                         ("CapacitorStockPart", 22f, 1f),
                         ("AdvancedCapacitorStockPart", 17.6f, 0.92f),
                         ("SuperCapacitorStockPart", 13.2f, 0.84f),
                         ("QuadraticCapacitorStockPart", 8.8f, 0.75f),
                         (string.Empty, 22f, 1f),
                     })
            {
                if (part.Length != 0)
                    Assert.That(slots.TryInsert(mech, slot, em.SpawnEntity(part, map.GridCoords), null), Is.True);

                // Activation and the next half-second payment cover one second of upkeep.
                var before = hull.Energy;
                SetShield(em, mech, pilot, true);
                gen.NextDrain = TimeSpan.Zero;
                system.Update(0.5f);
                Assert.That((before - hull.Energy).Float(), Is.EqualTo(upkeep).Within(0.02f), part);

                before = hull.Energy;
                em.System<DamageableSystem>().TryChangeDamage(mech, hit, true,
                    originFlag: DamageableSystem.DamageOriginFlag.Explosion);
                Assert.That(gen.Remaining, Is.EqualTo(Capacity - 50));
                Assert.That((before - hull.Energy).Float(), Is.EqualTo(4f * active).Within(0.02f), part);

                before = hull.Energy;
                gen.NextDrain = gen.RechargeAt = TimeSpan.Zero;
                system.Update(0.5f);
                Assert.That(gen.Remaining, Is.EqualTo(Capacity));
                Assert.That((before - hull.Energy).Float(), Is.EqualTo(upkeep / 2 + 5f * active).Within(0.02f), part);
                SetShield(em, mech, pilot, false);
                if (part.Length != 0)
                    Assert.That(slots.TryEject(mech, slot, null, out _), Is.True);
            }
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task HeavyMechHitsAreAbsorbedOnceAndUnfundedShieldCannotAbsorb()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            foreach (var name in new[]
                     {
                         "280mmRocket", "MechRavagerProjectile", "MechTOWMissile", "MechMetronomeProjectile"
                     })
            {
                var mech = em.SpawnEntity("AFFlail", map.GridCoords);
                var pilot = em.SpawnEntity("MobHuman", map.GridCoords);
                var cell = em.SpawnEntity("PowerCageMech", map.GridCoords);
                em.System<MechSystem>().InsertBattery(mech, cell);
                Assert.That(em.System<MechSystem>().TryInsert(mech, pilot), Is.True);
                var module = em.SpawnEntity("MechShieldGenerator", map.GridCoords);
                var slots = em.System<ItemSlotsSystem>();
                Assert.That(slots.TryInsert(mech, Shield, module, null), Is.True);
                Assert.That(slots.TryInsert(mech, MechUpgradesComponent.CapacitorSlot,
                    em.SpawnEntity("QuadraticCapacitorStockPart", map.GridCoords), null), Is.True);
                var upgrades = em.GetComponent<MechUpgradesComponent>(mech);
                var hull = em.GetComponent<MechComponent>(mech);
                var energy = hull.Energy;
                SetShield(em, mech, pilot, true);
                var tool = em.SpawnEntity(name, MapCoordinates.Nullspace);
                var hit = em.GetComponent<ProjectileComponent>(tool).Damage;
                var raw = hit.GetTotal().Float();
                var supported = em.GetComponent<DamageableComponent>(mech).Damage.DamageDict;
                var hullDamage = hit.DamageDict.Where(p => supported.ContainsKey(p.Key)).Sum(p => p.Value.Float());
                var system = em.System<DamageableSystem>();
                var before = hull.Integrity;
                system.TryChangeDamage(mech, hit, true, ignoreGlobalModifiers: true, tool: tool);
                Assert.That(upgrades.State, Is.EqualTo(MechShieldState.Active), name);
                Assert.That(hull.Integrity, Is.EqualTo(before), name);
                Assert.That(upgrades.Shield, Is.EqualTo((int)MathF.Ceiling(Capacity - raw)), name);
                Assert.That((energy - hull.Energy).Float(), Is.EqualTo(4.4f + raw * 0.08f * 0.75f).Within(0.03));

                // A breach passes 20% at full charge and more through an already depleted field.
                var breach = new DamageSpecifier { DamageDict = { ["Blunt"] = 1800 } };
                system.TryChangeDamage(mech, breach, true, ignoreGlobalModifiers: true, tool: tool);
                Assert.That(upgrades.State, Is.EqualTo(MechShieldState.Broken), name);
                var leaked = 1800 * (1 - 0.8f * (Capacity - raw) / Capacity);
                Assert.That((before - hull.Integrity).Float(), Is.EqualTo(leaked).Within(0.05));
                Assert.That(slots.TryEject(mech, Shield, null, out _), Is.True);
                Assert.That(slots.TryInsert(mech, Shield,
                    em.SpawnEntity("MechShieldGenerator", map.GridCoords), null), Is.True);
                SetShield(em, mech, pilot, true);
                em.System<BatterySystem>().SetCharge(cell, 1);
                before = hull.Integrity;
                system.TryChangeDamage(mech, hit, true, ignoreGlobalModifiers: true, tool: tool);
                Assert.That(upgrades.State, Is.EqualTo(MechShieldState.NoPower));
                Assert.That((before - hull.Integrity).Float(), Is.EqualTo(hullDamage).Within(0.05));
                Assert.That(upgrades.Shield, Is.EqualTo(Capacity));
            }
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task MechShieldPausesUnfundedRegenerationButStillAbsorbs()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var at = map.GridCoords;
            var mech = em.SpawnEntity("AFFlail", at);
            var pilot = em.SpawnEntity("MobHuman", at);
            var cell = em.SpawnEntity("PowerCageMech", at);
            em.System<MechSystem>().InsertBattery(mech, cell);
            Assert.That(em.System<MechSystem>().TryInsert(mech, pilot), Is.True);
            var module = em.SpawnEntity("MechShieldGenerator", at);
            Assert.That(em.System<ItemSlotsSystem>().TryInsert(mech, Shield, module, null), Is.True);
            var gen = em.GetComponent<MechShieldGeneratorComponent>(module);
            var field = em.GetComponent<MechUpgradesComponent>(mech);
            SetShield(em, mech, pilot, true);
            var damage = em.System<DamageableSystem>();
            var hit = new DamageSpecifier { DamageDict = { ["Blunt"] = 50 } };
            var tool = em.SpawnEntity("BulletPistol", MapCoordinates.Nullspace);
            damage.TryChangeDamage(mech, hit, true, tool: tool);
            em.System<BatterySystem>().SetCharge(cell, 15); // 11 upkeep, 4 absorption, 5 regeneration
            gen.NextDrain = gen.RechargeAt = TimeSpan.Zero;
            em.System<MechShieldSystem>().Update(0.5f);
            Assert.That(field.RegenerationPaused, Is.True);
            Assert.That(field.Enabled, Is.True);
            Assert.That(field.Shield, Is.EqualTo(Capacity - 50));
            Assert.That(damage.TryChangeDamage(mech, hit, true, tool: tool), Is.Null);
            Assert.That(field.Shield, Is.EqualTo(Capacity - 100));
            damage.TryChangeDamage(mech, hit, true, tool: tool);
            Assert.That(field.State, Is.EqualTo(MechShieldState.NoPower));
            Assert.That(field.Enabled, Is.False);
            Assert.That(field.RegenerationPaused, Is.False);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ShardPhysicalContactTriggersExactlyOneBlastAndImpact()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        EntityUid mech = default;
        ExplosiveComponent explosive = default!;
        await pair.Server.WaitAssertion(() =>
        {
            var at = new EntityCoordinates(map.MapUid, 100.5f, 100.5f);
            mech = em.SpawnEntity("AFFlail", at);
            var pilot = em.SpawnEntity("MobHuman", at);
            em.System<MechSystem>().InsertBattery(mech, em.SpawnEntity("PowerCageMech", at));
            Assert.That(em.System<MechSystem>().TryInsert(mech, pilot), Is.True);
            Assert.That(em.System<ItemSlotsSystem>().TryInsert(mech, Shield,
                em.SpawnEntity("MechShieldGenerator", at), null), Is.True);
            SetShield(em, mech, pilot, true);
            // Start in contact on the same tile. The outer edge of the 1.4 m hull
            // can be outside the small blast's center tile.
            var round = em.SpawnEntity("ShipShardProjectile", at.Offset(-Vector2.UnitX * 0.2f));
            explosive = em.GetComponent<ExplosiveComponent>(round);
            Assert.That(explosive.Exploded, Is.False);
            em.System<SharedPhysicsSystem>().SetLinearVelocity(round, Vector2.UnitX);
        });
        await pair.Server.WaitRunTicks(pair.Server.ResolveDependency<IGameTiming>().TickRate * 2);
        await pair.Server.WaitAssertion(() =>
        {
            var field = em.GetComponent<MechUpgradesComponent>(mech);
            Assert.That(explosive.Exploded, Is.True);
            Assert.That(field.Shield, Is.EqualTo(Capacity - 400 - 30));
            var hull = em.GetComponent<MechComponent>(mech);
            Assert.That(hull.Integrity, Is.EqualTo(hull.MaxIntegrity));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task DroneRoundsApplyOneImpactAndOnlyTheirOwnBlast()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var shots = new[]
        {
            (Gun: "WeaponTurretM25", Direct: 1675, Blast: 0, Hits: 2),
            (Gun: "WeaponTurretPinhole", Direct: 700, Blast: 75, Hits: 4),
            (Gun: "WeaponTurretShard", Direct: 400, Blast: 30, Hits: 6),
        };
        var targets = new EntityUid[shots.Length];
        var ammoTypes = new EntProtoId[shots.Length];
        var impacts = new DamageSpecifier[shots.Length];
        await pair.Server.WaitAssertion(() =>
        {
            var guns = em.System<GunSystem>();
            for (var i = 0; i < shots.Length; i++)
            {
                var (name, direct, blast, _) = shots[i];
                var at = new EntityCoordinates(map.MapUid, 100.5f + i * 50, 100.5f);
                var mech = targets[i] = em.SpawnEntity("AFFlail", at);
                em.System<MechSystem>().InsertBattery(mech, em.SpawnEntity("PowerCageMech", at));
                var pilot = em.SpawnEntity("MobHuman", at);
                Assert.That(em.System<MechSystem>().TryInsert(mech, pilot), Is.True);
                Assert.That(em.System<ItemSlotsSystem>().TryInsert(mech, Shield,
                    em.SpawnEntity("MechShieldGenerator", at), null), Is.True);
                SetShield(em, mech, pilot, true);

                // Use the installed provider and actual gun modifier. Resolve both contact
                // effects at the same point without depending on aim or frame timing.
                var from = at.Offset(new Vector2(-12, 0));
                var gun = em.SpawnEntity(name, from);
                var ammo = ammoTypes[i] = em.GetComponent<ProjectileBatteryAmmoProviderComponent>(gun).Prototype;
                var round = em.SpawnEntity(ammo, from);
                guns.Shoot(gun, em.GetComponent<GunComponent>(gun), [(round, guns.EnsureShootable(round))],
                    from, at, out _);
                var projectile = em.GetComponent<ProjectileComponent>(round);
                Assert.That(projectile.Damage.GetTotal().Float(), Is.EqualTo(direct), name);
                impacts[i] = new DamageSpecifier(projectile.Damage);
                em.System<SharedTransformSystem>().SetCoordinates(round, at);
                Assert.That(em.HasComponent<ExplosiveComponent>(round), Is.EqualTo(blast > 0), name);
                if (blast > 0)
                    em.System<ExplosionSystem>().TriggerExplosive(round, delete: false);
                em.System<SharedProjectileSystem>().ProjectileCollide(
                    (round, projectile, em.GetComponent<PhysicsComponent>(round)), mech);
                Assert.That(em.GetComponent<MechUpgradesComponent>(mech).Shield, Is.EqualTo(Capacity - direct), name);
            }
        });
        await pair.Server.WaitRunTicks(pair.Server.ResolveDependency<IGameTiming>().TickRate * 2);
        await pair.Server.WaitAssertion(() =>
        {
            for (var i = 0; i < shots.Length; i++)
            {
                var (name, direct, blast, hits) = shots[i];
                var hull = em.GetComponent<MechComponent>(targets[i]);
                var field = em.GetComponent<MechUpgradesComponent>(targets[i]);
                Assert.That(field.Shield, Is.EqualTo(Capacity - direct - blast), name);
                Assert.That(hull.Integrity, Is.EqualTo(hull.MaxIntegrity), name);

                // Replay the measured packets separately, with no recharge between hits.
                var damage = em.System<DamageableSystem>();
                var tool = em.SpawnEntity(ammoTypes[i], MapCoordinates.Nullspace);
                var explosion = new DamageSpecifier
                {
                    DamageDict = { ["Heat"] = blast / 3, ["Blunt"] = blast / 3, ["Piercing"] = blast / 3 },
                };
                for (var n = 2; n <= hits; n++)
                {
                    Assert.That(field.State, Is.EqualTo(MechShieldState.Active), name);
                    damage.TryChangeDamage(targets[i], impacts[i], true, tool: tool);
                    if (blast > 0)
                        damage.TryChangeDamage(targets[i], explosion, true,
                            originFlag: DamageableSystem.DamageOriginFlag.Explosion);
                }
                Assert.That(field.State, Is.EqualTo(MechShieldState.Broken), name);
            }
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ShieldRechargesAfterQuietPeriodAndUpdatesPilotPanel()
    {
        await using var pair = await PoolManager.GetServerClient(
            new PoolSettings { Destructive = true, Connected = true });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var ui = pair.Client.ResolveDependency<IUserInterfaceManager>();
        var timing = pair.Server.ResolveDependency<IGameTiming>();
        EntityUid mech = default;
        await pair.Server.WaitAssertion(() =>
        {
            mech = em.SpawnEntity("AFFlailE", map.GridCoords);
            var pilot = em.SpawnEntity("MobHuman", map.GridCoords);
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), pilot);
            var cell = em.SpawnEntity("PowerCageMech", map.GridCoords);
            em.System<BatterySystem>().SetCharge(cell, 5000);
            em.System<MechSystem>().InsertBattery(mech, cell);
            Assert.That(em.System<MechSystem>().TryInsert(mech, pilot), Is.True);
            var module = em.SpawnEntity("MechShieldGenerator", map.GridCoords);
            Assert.That(em.System<ItemSlotsSystem>().TryInsert(mech, Shield, module, null), Is.True);
            SetShield(em, mech, pilot, true);
            em.EventBus.RaiseLocalEvent(mech, new MechOpenUiEvent { Performer = pilot });
            Assert.That(em.System<ItemSlotsSystem>().TryInsert(mech, MechUpgradesComponent.CapacitorSlot,
                em.SpawnEntity("QuadraticCapacitorStockPart", map.GridCoords), null), Is.True);
            var hull = em.GetComponent<MechComponent>(mech);
            var before = hull.Integrity;
            Hit();
            Assert.That((before - hull.Integrity).Float(), Is.EqualTo(360).Within(0.02));
        });
        await pair.RunTicksSync(timing.TickRate * 2);
        await pair.Client.WaitAssertion(() =>
        {
            var panel = ui.WindowRoot.Children.OfType<MechMenu>().Single();
            Assert.That(panel.FindControl<ProgressBar>("ShieldBar").Value, Is.Zero);
            Assert.That(panel.FindControl<Button>("ShieldToggle").VisibleInTree, Is.True);
            var bonuses = panel.FindControl<Label>("Capacitor").Text;
            Assert.That(bonuses, Does.Contain("45%").And.Contain("60%"));
            Assert.That(panel.FindControl<Label>("ShieldEfficiency").Text, Does.Contain("25%"));
        });
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.System<ItemSlotsSystem>().TryEject(mech,
                MechUpgradesComponent.CapacitorSlot, null, out _), Is.True);
            Hit();
        });
        await pair.RunTicksSync(timing.TickRate * 19);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.GetComponent<MechUpgradesComponent>(mech).Shield, Is.Zero);
            Assert.That(em.GetComponent<MechComponent>(mech).Energy.Float(), Is.GreaterThan(5000));
        });
        await pair.RunTicksSync(timing.TickRate * 4);
        await pair.Client.WaitAssertion(() =>
        {
            var panel = ui.WindowRoot.Children.OfType<MechMenu>().Single();
            Assert.That(panel.FindControl<ProgressBar>("ShieldBar").Value, Is.InRange(0.06f, 0.17f));
            Assert.That(panel.FindControl<Label>("ShieldEfficiency").Visible, Is.False);
        });
        await pair.RunTicksSync(timing.TickRate * 22);
        await pair.Server.WaitAssertion(() =>
        {
            var upgrades = em.GetComponent<MechUpgradesComponent>(mech);
            Assert.That(upgrades.Shield, Is.EqualTo(Capacity));
            Assert.That(upgrades.State, Is.EqualTo(MechShieldState.Active));
            Assert.That(em.GetComponent<MechComponent>(mech).Energy.Float(), Is.LessThan(5400));
        });
        await pair.CleanReturnAsync();

        void Hit() => em.System<DamageableSystem>().TryChangeDamage(mech,
            new DamageSpecifier { DamageDict = { ["Blunt"] = 1800 } }, true,
            originFlag: DamageableSystem.DamageOriginFlag.Explosion);
    }

    [Test]
    public async Task RepairUsesOnlyApcSurplusAfterChargingAndOtherLoads()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        EntityUid source = default, station = default, neighbor = default, mech = default;
        await pair.Server.WaitAssertion(() =>
        {
            for (var x = 0; x < 7; x++)
            {
                em.System<SharedMapSystem>().SetTile(map.Grid, new Vector2i(x, 0), map.Tile.Tile);
                Spawn("CableApcExtension", x);
            }
            source = Spawn("APCBasic", 0);
            station = Spawn("MechChargingStation", 1);
            neighbor = Spawn("MechChargingStation", 6);
            var battery = em.System<BatterySystem>();
            battery.SetMaxCharge(source, 10_000_000);
            battery.SetCharge(source, 10_000_000);
            var supply = em.GetComponent<PowerNetworkBatteryComponent>(source);
            supply.MaxSupply = 10_500;
            supply.NetworkBattery.SupplyRampTolerance = 20_000;
            var at = new EntityCoordinates(map.Grid.Owner, 2.5f, 0.5f);
            mech = em.SpawnEntity("AFMace", at);
            var cell = em.SpawnEntity("PowerCellHigh", at);
            battery.SetCharge(cell, 100);
            em.System<MechSystem>().InsertBattery(mech, cell);
            em.System<DamageableSystem>().TryChangeDamage(mech,
                new DamageSpecifier { DamageDict = { ["Structural"] = 500 } }, true, ignoreGlobalModifiers: true);
            Assert.That(em.System<ItemSlotsSystem>().TryInsert(station, "mech-repair",
                em.SpawnEntity("MechRepairBoard", at), null), Is.True);
        });
        await pair.Server.WaitRunTicks(120);
        await pair.Server.WaitAssertion(() =>
        {
            var hull = em.GetComponent<MechComponent>(mech);
            Assert.That(hull.Energy.Float(), Is.GreaterThan(100));
            Assert.That((hull.MaxIntegrity - hull.Integrity).Float(), Is.EqualTo(500));
            Assert.That(em.GetComponent<ApcPowerReceiverComponent>(station).PowerReceived, Is.EqualTo(10_000));
            Assert.That(em.GetComponent<ApcPowerReceiverComponent>(neighbor).PowerReceived, Is.EqualTo(200));
            em.GetComponent<PowerNetworkBatteryComponent>(source).MaxSupply = 12_000;
        });
        await pair.Server.WaitRunTicks(120);
        await pair.Server.WaitAssertion(() =>
        {
            var hull = em.GetComponent<MechComponent>(mech);
            Assert.That((hull.MaxIntegrity - hull.Integrity).Float(), Is.LessThan(500));
            Assert.That(em.GetComponent<ApcPowerReceiverComponent>(station).PowerReceived, Is.EqualTo(11_000));
            Assert.That(em.GetComponent<ApcPowerReceiverComponent>(neighbor).PowerReceived, Is.EqualTo(200));
            em.GetComponent<PowerNetworkBatteryComponent>(source).MaxSupply = 10_500;
        });
        await pair.Server.WaitRunTicks(120);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.GetComponent<MechChargerComponent>(station).RepairLoad, Is.Zero);
            Assert.That(em.GetComponent<ApcPowerReceiverComponent>(station).PowerReceived, Is.EqualTo(10_000));
            Assert.That(em.GetComponent<ApcPowerReceiverComponent>(neighbor).PowerReceived, Is.EqualTo(200));
            Assert.That(em.System<ItemSlotsSystem>().TryEject(station, "mech-repair", null, out _), Is.True);
            em.GetComponent<PowerNetworkBatteryComponent>(source).MaxSupply = 20_000;
            var cell = em.GetComponent<MechComponent>(mech).BatterySlot.ContainedEntity!.Value;
            em.System<BatterySystem>().SetCharge(cell, em.GetComponent<BatteryComponent>(cell).MaxCharge);
        });
        await pair.Server.WaitRunTicks(60);
        await pair.Server.WaitAssertion(() =>
        {
            // Both boards start together with enough spare power for two requests but only one damaged hull.
            var first = em.GetComponent<MechChargerComponent>(station);
            var second = em.GetComponent<MechChargerComponent>(neighbor);
            second.Range = 4f;
            foreach (var uid in new[] { station, neighbor })
            {
                Assert.That(em.System<ItemSlotsSystem>().TryInsert(uid, "mech-repair",
                    em.SpawnEntity("MechRepairBoard", map.GridCoords), null), Is.True);
            }
            var receiver = em.GetComponent<ApcPowerReceiverComponent>(station);
            var other = em.GetComponent<ApcPowerReceiverComponent>(neighbor);
            var hull = em.GetComponent<MechComponent>(mech);
            Assert.That(hull.Integrity, Is.LessThan(hull.MaxIntegrity));
            Assert.That(receiver.PowerReceived, Is.EqualTo(200));
            Assert.That(other.PowerReceived, Is.EqualTo(200));
            em.System<BatterySystem>().SetCharge(hull.BatterySlot.ContainedEntity!.Value, 100);
            em.System<MechChargerSystem>().Update(0.5f);
            Assert.That(first.HullInRange && second.HullInRange, Is.True);
            var repairs = first.RepairLoad + second.RepairLoad;
            Assert.That(receiver.Load + other.Load - repairs, Is.EqualTo(10_200));
            Assert.That(repairs, Is.EqualTo(1000));
        });
        await pair.Server.WaitRunTicks(120);
        await pair.Server.WaitAssertion(() =>
        {
            var first = em.GetComponent<ApcPowerReceiverComponent>(station);
            var second = em.GetComponent<ApcPowerReceiverComponent>(neighbor);
            Assert.That(first.PowerReceived + second.PowerReceived, Is.EqualTo(11_200));
            Assert.That(em.GetComponent<MechComponent>(mech).Energy.Float(), Is.GreaterThan(100));
        });
        await pair.CleanReturnAsync();

        EntityUid Spawn(string prototype, int x)
        {
            var uid = em.SpawnEntity(prototype, new EntityCoordinates(map.Grid.Owner, x + 0.5f, 0.5f));
            em.System<SharedTransformSystem>().AnchorEntity(uid);
            return uid;
        }
    }

    [Test]
    public async Task RepairRequiresBoardPowerAndRangeAndSharesOneBudget()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var center = map.GridCoords.Offset(new Vector2(0.5f));
            var station = em.SpawnEntity("MechChargingStation", center);
            var charger = em.GetComponent<MechChargerComponent>(station);
            var receiver = em.GetComponent<ApcPowerReceiverComponent>(station);
            var slots = em.System<ItemSlotsSystem>();
            var board = em.SpawnEntity("MechRepairBoard", center);
            var near = new EntityCoordinates(map.MapUid, 1.5f, 0.5f);
            var mech = em.SpawnEntity("AFMace", near);
            var pilot = em.SpawnEntity("MobHuman", near);
            Assert.That(em.System<MechSystem>().TryInsert(mech, pilot), Is.True);
            var damage = em.System<DamageableSystem>();
            damage.TryChangeDamage(mech, new DamageSpecifier { DamageDict = { ["Structural"] = 100, ["Blunt"] = 2 } },
                true, ignoreGlobalModifiers: true);
            damage.TryChangeDamage(pilot, new DamageSpecifier { DamageDict = { ["Poison"] = 4 } }, true);
            var pilotDamage = em.GetComponent<DamageableComponent>(pilot).TotalDamage;
            var hull = em.GetComponent<MechComponent>(mech);
            var start = hull.Integrity;
            var service = em.System<MechChargerSystem>();
            receiver.NetworkLoad.ReceivingPower = 20000;
            service.Update(0.5f);
            Assert.That(hull.Integrity, Is.EqualTo(start));
            const string slot = "mech-repair";
            Assert.That(slots.TryInsert(station, slot, board, null), Is.True);
            var spare = em.SpawnEntity("MechRepairBoard", center);
            Assert.That(slots.TryInsert(station, slot, spare, null), Is.False);
            receiver.NetworkLoad.ReceivingPower = 1000;
            service.Update(0.5f);
            Assert.That(hull.Integrity, Is.EqualTo(start));
            Assert.That(receiver.Load, Is.EqualTo(200));
            Assert.That(charger.WaitingForRepairPower, Is.True);
            receiver.NetworkLoad.ReceivingPower = 20000;
            var rate = new[] { 5, 8, 12, 16 };
            for (var tier = 1; tier <= 4; tier++)
            {
                charger.CapacitorTier = tier;
                var before = hull.Integrity;
                service.Update(0.5f);
                Assert.That((hull.Integrity - before).Float(), Is.EqualTo(rate[tier - 1] * 0.5f));
                Assert.That(receiver.Load, Is.EqualTo(200 + rate[tier - 1] * 200));
            }
            var cell = em.SpawnEntity("PowerCellHigh", near);
            em.System<BatterySystem>().SetCharge(cell, 1000);
            em.System<MechSystem>().InsertBattery(mech, cell);
            var hp = hull.Integrity;
            receiver.NetworkLoad.ReceivingPower = 16000;
            service.Update(0.5f);
            Assert.That(receiver.Load, Is.EqualTo(16000));
            Assert.That(hull.Energy.Float(), Is.EqualTo(1040));
            Assert.That(hull.Integrity, Is.EqualTo(hp));
            receiver.NetworkLoad.ReceivingPower = 20000;
            service.Update(0.5f);
            Assert.That(receiver.Load, Is.EqualTo(19200));
            Assert.That(hull.Energy.Float(), Is.EqualTo(1080));
            Assert.That((hull.Integrity - hp).Float(), Is.EqualTo(8));
            Assert.That(slots.TryEject(station, slot, null, out var returned), Is.True);
            Assert.That(returned, Is.EqualTo(board));
            Assert.That(receiver.Load, Is.EqualTo(16000));
            hp = hull.Integrity;
            service.Update(0.5f);
            Assert.That(hull.Integrity, Is.EqualTo(hp));
            Assert.That(slots.TryInsert(station, slot, board, null), Is.True);
            receiver.NetworkLoad.ReceivingPower = 0;
            service.Update(0.5f);
            Assert.That(hull.Integrity, Is.EqualTo(hp));
            receiver.NetworkLoad.ReceivingPower = 20000;
            var transform = em.System<SharedTransformSystem>();
            transform.SetCoordinates(mech, near.Offset(Vector2.UnitX * 4));
            service.Update(0.5f);
            Assert.That(hull.Integrity, Is.EqualTo(hp));
            transform.SetCoordinates(mech, near);
            var duplicate = em.SpawnEntity("MechChargingStation", center);
            Assert.That(slots.TryInsert(duplicate, slot, spare, null), Is.True);
            em.GetComponent<ApcPowerReceiverComponent>(duplicate).NetworkLoad.ReceivingPower = 20000;
            em.GetComponent<MechChargerComponent>(duplicate).CapacitorTier = 4;
            service.Update(0.5f);
            Assert.That((hull.Integrity - hp).Float(), Is.EqualTo(8));
            for (var i = 0; i < 15; i++)
                service.Update(0.5f);
            Assert.That(hull.Integrity, Is.EqualTo(hull.MaxIntegrity));
            Assert.That(charger.RepairLoad, Is.Zero);
            Assert.That(em.GetComponent<DamageableComponent>(pilot).TotalDamage, Is.EqualTo(pilotDamage));
            em.EventBus.RaiseLocalEvent(station, new MachineDeconstructedEvent());
            Assert.That(slots.GetItemOrNull(station, slot), Is.Null);
            Assert.That(em.EntityExists(board), Is.True);
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("MechCompactFields", "MechFuelCells", "ExosuitFabricator", "MechShieldGenerator", 45000)]
    [TestCase("MechAutomatedMaintenance", "MechChargingStations", "CircuitImprinter", "MechRepairBoard", 30000)]
    public async Task UpgradeRecipesRequireResearch(string id, string prerequisite,
        string machine, string item, int cost)
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var prototypes = pair.Server.ResolveDependency<IPrototypeManager>();
        var tech = prototypes.Index<TechnologyPrototype>(id);
        var positions = prototypes.EnumeratePrototypes<TechnologyPrototype>().ToLookup(t => t.Position, t => t.ID);
        foreach (var name in new[] { id, prerequisite })
        {
            var node = prototypes.Index<TechnologyPrototype>(name);
            Assert.That(positions[node.Position], Is.EquivalentTo(new[] { name }), name);
        }
        if (item == "MechShieldGenerator")
        {
            var materials = pair.Server.ResolveDependency<IPrototypeManager>()
                .Index<LatheRecipePrototype>(item).Materials;
            Assert.That(materials.Count, Is.EqualTo(9));
            Assert.That(materials["Steel"], Is.EqualTo(3000));
            Assert.That(materials["Glass"], Is.EqualTo(2000));
            Assert.That(materials["Plasteel"], Is.EqualTo(2500));
            Assert.That(materials["Plastitanium"], Is.EqualTo(1000));
            Assert.That(materials["Plasma"], Is.EqualTo(1500));
            Assert.That(materials["Uranium"], Is.EqualTo(1000));
            Assert.That(materials["Silver"], Is.EqualTo(1000));
            Assert.That(materials["Gold"], Is.EqualTo(1000));
            Assert.That(materials["UraniumFissile"], Is.EqualTo(300));
        }
        await pair.Server.WaitAssertion(() =>
        {
            var lathe = em.SpawnEntity(machine, map.GridCoords);
            var database = em.EnsureComponent<TechnologyDatabaseComponent>(lathe);
            var server = em.SpawnEntity("ResearchAndDevelopmentServer", map.GridCoords.Offset(Vector2.UnitX));
            var research = em.System<ResearchSystem>();
            var fabrication = em.System<LatheSystem>();
            research.Sync(lathe, server, database);
            Assert.That(tech.Cost, Is.EqualTo(cost));
            Assert.That(tech.Tier, Is.EqualTo(4));
            Assert.That(research.IsTechnologyAvailable(database, tech), Is.False);
            research.AddTechnology(lathe, prerequisite, database);
            Assert.That(research.IsTechnologyAvailable(database, tech), Is.True);
            Assert.That(fabrication.TryGetAvailableRecipes(lathe, out var before), Is.True);
            Assert.That(before!.Any(r => r.Id == item), Is.False);
            research.AddTechnology(lathe, tech, database);
            Assert.That(fabrication.TryGetAvailableRecipes(lathe, out var after), Is.True);
            Assert.That(after!.Any(r => r.Id == item), Is.True);
        });
        await pair.CleanReturnAsync();
    }

    private static void SetShield(IEntityManager em, EntityUid mech, EntityUid actor, bool enabled) =>
        em.EventBus.RaiseLocalEvent(mech, new MechShieldSetMessage(enabled) { Actor = actor, UiKey = MechUiKey.Key });
}
