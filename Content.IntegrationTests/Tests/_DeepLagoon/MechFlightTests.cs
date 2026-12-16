using System.Linq;
using System.Numerics;
using Content.Client.Mech.Ui;
using Content.Server.Atmos.EntitySystems;
using Content.Server.Gravity;
using Content.Server.Physics.Controllers;
using Content.Server.Mech.Systems;
using Content.Shared.Atmos;
using Content.Shared.CombatMode;
using Content.Shared.Damage;
using Content.Shared.Damage.Components;
using Content.Shared.Gravity;
using Content.Shared.Mech;
using Content.Shared.Projectiles;
using Content.Shared.Shuttles.BUIStates;
using Content.Shared.Weapons.Ranged.Components;
using Content.Server.Shuttles.Systems;
using Content.Shared.Mech.Components;
using Content.Shared.Mech.EntitySystems;
using Content.Shared.Movement.Components;
using Content.Shared.Movement.Systems;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.GameObjects;
using Robust.Shared.Localization;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Events;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class MechFlightTests
{
    [Test]
    public async Task HullDamageDoesNotReachPilotAndBreakingTheHullEjectsThem()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false });
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var hull = entities.SpawnEntity("MechRipley", map.GridCoords);
            var pilot = entities.SpawnEntity("MobHuman", map.GridCoords);
            Assert.That(entities.System<MechSystem>().TryInsert(hull, pilot), Is.True);
            var damage = entities.System<DamageableSystem>();
            var pilotDamage = entities.GetComponent<DamageableComponent>(pilot);
            var integrity = entities.GetComponent<MechComponent>(hull).Integrity;
            foreach (var (projectile, type) in new[] { ("BulletPistol", "Piercing"), ("BulletLaser", "Heat"), ("BulletRocket", "Blunt") })
            {
                var tool = entities.SpawnEntity(projectile, MapCoordinates.Nullspace);
                var hit = new DamageSpecifier { DamageDict = { [type] = 8 } };
                damage.TryChangeDamage(hull, hit, true, tool: tool);
                Assert.That(damage.TryChangeDamage(pilot, hit, true, tool: tool), Is.Null);
                entities.DeleteEntity(tool);
            }
            var explosion = new DamageSpecifier { DamageDict = { ["Blunt"] = 8 } };
            damage.TryChangeDamage(hull, explosion, true, originFlag: DamageableSystem.DamageOriginFlag.Explosion);
            damage.TryChangeDamage(hull, explosion, true); // The impact system applies untagged blunt damage.
            Assert.That(entities.GetComponent<MechComponent>(hull).Integrity, Is.LessThan(integrity));
            Assert.That(damage.TryChangeDamage(pilot, explosion, true,
                originFlag: DamageableSystem.DamageOriginFlag.Explosion), Is.Null);
            Assert.That(pilotDamage.TotalDamage.Float(), Is.Zero);

            damage.TryChangeDamage(pilot, new DamageSpecifier { DamageDict = { ["Poison"] = 4 } }, true);
            var ownDamage = pilotDamage.TotalDamage;
            Assert.That(ownDamage.Float(), Is.GreaterThan(0));
            damage.TryChangeDamage(hull, new DamageSpecifier { DamageDict = { ["Structural"] = 2000 } }, true);
            Assert.That(entities.HasComponent<MechPilotComponent>(pilot), Is.False);
            Assert.That(pilotDamage.TotalDamage, Is.EqualTo(ownDamage));
            damage.TryChangeDamage(pilot, explosion, true, originFlag: DamageableSystem.DamageOriginFlag.Explosion);
            Assert.That(pilotDamage.TotalDamage, Is.GreaterThan(ownDamage));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task BroadswordUsesInfantryInputInSpaceAndRetainsRadar()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        EntityUid mech = default;
        await pair.Server.WaitAssertion(() =>
        {
            var at = new EntityCoordinates(map.MapUid, 100, 100);
            mech = em.SpawnEntity("AFInterceptorBattery", at);
            Assert.That(em.System<MechSystem>().TryInsert(mech, em.SpawnEntity("MobHuman", at)), Is.True);
            Assert.That(em.HasComponent<MechRadarComponent>(mech), Is.True);
            Assert.That(em.HasComponent<MechSpaceFlightComponent>(mech), Is.False);
            Assert.That(em.GetComponent<PhysicsComponent>(mech).BodyType, Is.EqualTo(BodyType.KinematicController));
            em.System<MoverController>().SetVelocityDirection((mech, em.GetComponent<InputMoverComponent>(mech)),
                Direction.North, 0, true);
        });
        await pair.Server.WaitRunTicks(30);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.GetComponent<PhysicsComponent>(mech).LinearVelocity.Y, Is.Positive);
            em.System<MoverController>().SetVelocityDirection((mech, em.GetComponent<InputMoverComponent>(mech)),
                Direction.North, 0, false);
        });
        await pair.Server.WaitRunTicks(90);
        await pair.Server.WaitAssertion(() =>
            Assert.That(em.GetComponent<PhysicsComponent>(mech).LinearVelocity.Length(), Is.LessThan(0.1f)));
        await pair.CleanReturnAsync();
    }

    [TestCase("AFInterceptorM")]
    [TestCase("AFFlail")]
    public async Task RepeatedLandingOnAMovingDeckKeepsGroundInput(string chassis)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false });
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var physics = entities.System<SharedPhysicsSystem>();
            var transform = entities.System<SharedTransformSystem>();
            var maps = entities.System<SharedMapSystem>();
            var gravity = entities.System<GravitySystem>();
            var gridBody = entities.GetComponent<PhysicsComponent>(map.Grid);
            physics.SetBodyType(map.Grid, BodyType.Kinematic, body: gridBody);
            physics.SetLinearVelocity(map.Grid, new Vector2(4, 1), body: gridBody);
            gravity.EnableGravity(map.Grid);

            var otherGrid = maps.CreateGridEntity(map.MapId);
            transform.SetCoordinates(otherGrid, new EntityCoordinates(map.MapUid, 20f, 20f));
            var otherDeck = new EntityCoordinates(otherGrid, 0.5f, 0.5f);
            maps.SetTile(otherGrid, otherGrid.Comp, otherDeck, map.Tile.Tile);
            physics.SetBodyType(otherGrid, BodyType.Kinematic);
            physics.SetLinearVelocity(otherGrid, new Vector2(-3, 2));
            gravity.EnableGravity(otherGrid);
            var mech = entities.SpawnEntity(chassis, map.GridCoords);
            var pilot = entities.SpawnEntity("MobHuman", map.GridCoords);
            Assert.That(entities.System<MechSystem>().TryInsert(mech, pilot), Is.True);
            var body = entities.GetComponent<PhysicsComponent>(mech);
            var flight = entities.GetComponent<MechSpaceFlightComponent>(mech);
            var mover = entities.GetComponent<InputMoverComponent>(mech);
            mover.HeldMoveButtons = MoveButtons.Right;
            Assert.That(body.FixedRotation, Is.True);

            for (var i = 0; i < 3; i++)
            {
                transform.SetCoordinates(mech, new EntityCoordinates(map.MapUid, 50, 50));
                Assert.That(flight.Active, Is.True);
                Assert.That(body.FixedRotation, Is.False);
                physics.SetBodyStatus(mech, body, BodyStatus.InAir);
                physics.SetAngularVelocity(mech, 2f);
                transform.SetCoordinates(mech, i % 2 == 0 ? otherDeck : map.GridCoords);
                Assert.That(flight.Active, Is.False);
                Assert.That(body.FixedRotation, Is.True);
                Assert.That(body.BodyStatus, Is.EqualTo(BodyStatus.OnGround));
                Assert.That(body.AngularVelocity, Is.Zero);
                Assert.That(mover.HeldMoveButtons, Is.EqualTo(MoveButtons.Right));
            }
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task FlightCapabilityAndSpeedAreDefinedByChassis()
    {
        await using var pair = await PoolManager.GetServerClient();
        var prototypes = pair.Server.ResolveDependency<IPrototypeManager>();

        await pair.Server.WaitAssertion(() =>
        {
            var referenceSpeed = ShuttleFlightLimits.MaxSpeed(3f, 100f);
            foreach (var id in new[] { "MechRipley", "MechRipley2", "MechClarke", "MechGygax",
                "MechDurand", "AFInterceptor", "AFInterceptorBattery" })
            {
                Assert.That(prototypes.Index<EntityPrototype>(id).Components.ContainsKey("MechSpaceFlight"), Is.False, id);
            }

            foreach (var id in new[] { "AFInterceptorTSF", "AFInterceptorPDV", "AFInterceptorM", "AFInterceptorMTSF",
                         "AFInterceptorMPDV", "AFFlail", "AFFlailTSF", "AFFlailPDV", "AFFlailE", "AFFlailETSF",
                "AFFlailEPDV" })
            {
                var flight = (MechSpaceFlightComponent) prototypes.Index<EntityPrototype>(id).Components["MechSpaceFlight"].Component;
                Assert.That(flight.Active, Is.False, id);
                Assert.That(flight.MaxSpeed, Is.InRange(referenceSpeed, referenceSpeed * 1.35f), id);
                Assert.That(flight.MaxSpeed / flight.ForwardAcceleration, Is.InRange(1.3f, 2f), id);
                Assert.That(flight.MaxSpeed / flight.BrakeAcceleration, Is.InRange(0.75f, 1.25f), id);
                Assert.That(flight.EnergyPerSecond, Is.InRange(3f, 3.6f), id);
            }

            var flail = (MechSpaceFlightComponent) prototypes.Index<EntityPrototype>("AFFlail").Components["MechSpaceFlight"].Component;
            foreach (var id in new[] { "AFMace", "AFMaceTSF", "AFMacePDV" })
            {
                var proto = prototypes.Index<EntityPrototype>(id);
                var flight = (MechSpaceFlightComponent) proto.Components["MechSpaceFlight"].Component;
                Assert.That(flight.MaxSpeed, Is.EqualTo(130f), id);
                Assert.That(flight.ForwardAcceleration, Is.EqualTo(100f), id);
                Assert.That(flight.MaxAngularSpeed, Is.EqualTo(flail.MaxAngularSpeed), id);
                Assert.That(flight.AngularAcceleration, Is.EqualTo(flail.AngularAcceleration), id);
                Assert.That(flight.AngularBrakeAcceleration, Is.EqualTo(flail.AngularBrakeAcceleration), id);
                Assert.That(flight.EnergyPerSecond, Is.EqualTo(flail.EnergyPerSecond * 1.5f), id);
                Assert.That(((MechComponent) proto.Components["Mech"].Component).MaxEquipmentAmount, Is.EqualTo(2), id);
            }
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ChassisBalanceAppliesToFactionVariantsAndMaceAcceptsTwoWeapons()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        var prototypes = pair.Server.ResolveDependency<IPrototypeManager>();
        await pair.Server.WaitAssertion(() =>
        {
            foreach (var (baseId, integrity) in new[] { ("AFFlail", 7000), ("AFFlailE", 8000),
                         ("AFMace", 4500), ("AFInterceptorM", 3550), ("AFInterceptor", 1750) })
            {
                foreach (var suffix in new[] { "", "TSF", "PDV" })
                {
                    var proto = prototypes.Index<EntityPrototype>(baseId + suffix);
                    var mech = (MechComponent) proto.Components["Mech"].Component;
                    Assert.That(mech.MaxIntegrity.Int(), Is.EqualTo(integrity), proto.ID);
                    Assert.That(proto.Components.ContainsKey("RadarInterference"), Is.EqualTo(baseId == "AFFlailE"), proto.ID);
                }
            }

            var space = new EntityCoordinates(map.MapUid, 1000f, 1000f);
            var mace = entities.SpawnEntity("AFMace", space);
            var weapon1 = entities.SpawnEntity("HeavyMechCannon", space);
            var weapon2 = entities.SpawnEntity("HeavyMechRPG", space);
            var weapon3 = entities.SpawnEntity("HeavyMechProjector", space);
            var system = entities.System<MechSystem>();
            system.InsertEquipment(mace, weapon1);
            system.InsertEquipment(mace, weapon2);
            system.InsertEquipment(mace, weapon3);
            Assert.That(entities.GetComponent<MechComponent>(mace).EquipmentContainer.ContainedEntities,
                Is.EquivalentTo(new[] { weapon1, weapon2 }));
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("AFFlail", 7000, 10000)]
    [TestCase("AFFlailE", 8000, 12000)]
    [TestCase("AFMace", 4500, 8000)]
    public async Task S4ChassisSpawnAtFullIntegrityAndBreakAtTheNewThresholds(string chassis, int maximum, int destruction)
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var damage = entities.System<DamageableSystem>();
            foreach (var suffix in new[] { "", "TSF", "PDV" })
            {
                var id = chassis + suffix;
                var uid = entities.SpawnEntity(id, map.GridCoords);
                var mech = entities.GetComponent<MechComponent>(uid);
                Assert.That(mech.MaxIntegrity.Int(), Is.EqualTo(maximum), id);
                Assert.That(mech.Integrity, Is.EqualTo(mech.MaxIntegrity), id);

                void Damage(int amount)
                {
                    damage.TryChangeDamage(uid, new DamageSpecifier { DamageDict = new() { ["Structural"] = amount } },
                        ignoreResistances: true, ignoreGlobalModifiers: true);
                }

                Damage(maximum - 1);
                Assert.That(mech.Integrity.Int(), Is.EqualTo(1), id);
                Assert.That(mech.Broken, Is.False, id);

                Damage(1);
                Assert.That(mech.Integrity.Int(), Is.Zero, id);
                Assert.That(mech.Broken, Is.True, id);

                Damage(destruction - maximum - 1);
                Assert.That(entities.EntityExists(uid) && !entities.IsQueuedForDeletion(uid), Is.True, id);

                Damage(1);
                Assert.That(entities.Deleted(uid) || entities.IsQueuedForDeletion(uid), Is.True, id);
            }
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task S4MechPanelShowsFullAndDamagedIntegrityFromTheServer()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = true });
        var map = await pair.CreateTestMap();
        var server = pair.Server.EntMan;
        var ui = pair.Client.ResolveDependency<IUserInterfaceManager>();
        EntityUid mech = default;
        await pair.Server.WaitAssertion(() =>
        {
            mech = server.SpawnEntity("AFFlailE", map.GridCoords);
            var pilot = server.SpawnEntity("MobHuman", map.GridCoords);
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), pilot);
            Assert.That(server.System<MechSystem>().TryInsert(mech, pilot), Is.True);
            server.EventBus.RaiseLocalEvent(mech, new MechOpenUiEvent { Performer = pilot });
        });

        async Task AssertHull(int current)
        {
            await pair.RunTicksSync(60);
            await pair.Client.WaitAssertion(() =>
            {
                var panel = ui.WindowRoot.Children.OfType<MechMenu>().Single();
                Assert.That(panel.FindControl<Label>("Hull").Text,
                    Is.EqualTo(Loc.GetString("mech-panel-hull", ("value", current), ("max", 8000))));
                Assert.That(panel.FindControl<ProgressBar>("HullBar").Value, Is.EqualTo(current / 8000f).Within(0.001f));
            });
        }

        await AssertHull(8000);
        await pair.Server.WaitAssertion(() =>
        {
            server.System<DamageableSystem>().TryChangeDamage(mech,
                new DamageSpecifier { DamageDict = new() { ["Structural"] = 2000 } },
                ignoreResistances: true, ignoreGlobalModifiers: true);
        });
        await AssertHull(6000);
        await pair.CleanReturnAsync();
    }

    [TestCase("AFFlail", 2f)]
    [TestCase("AFMace", 1.4f)]
    public async Task PoweredFlightBrakesAndSwitchesToEmergencyDriveAfterBatteryRemoval(string chassis, float accelerationSeconds)
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var server = pair.Server;
        var entities = server.EntMan;
        var physics = entities.System<SharedPhysicsSystem>();
        var mechSystem = entities.System<MechSystem>();
        var tickRate = (int) server.ResolveDependency<IGameTiming>().TickRate;
        EntityUid mech = default;
        MechSpaceFlightComponent flight = default!;

        await server.WaitAssertion(() =>
        {
            var space = new EntityCoordinates(map.MapUid, 1000f, 1000f);
            mech = entities.SpawnEntity(chassis, space);
            var pilot = entities.SpawnEntity("MobHuman", space);
            var battery = entities.SpawnEntity("PowerCellHigh", space);
            mechSystem.InsertBattery(mech, battery);
            Assert.That(mechSystem.TryInsert(mech, pilot), Is.True);
            flight = entities.GetComponent<MechSpaceFlightComponent>(mech);
            flight.Active = true;
            flight.HeldButtons = ShuttleButtons.StrafeUp;
        });

        await server.WaitRunTicks((int)Math.Ceiling(tickRate * accelerationSeconds));
        await server.WaitAssertion(() =>
        {
            Assert.That(physics.GetMapLinearVelocity(mech).Length(), Is.EqualTo(flight.MaxSpeed).Within(0.5f));
            physics.SetAngularVelocity(mech, 4f);
            flight.HeldButtons = ShuttleButtons.Brake;
        });

        await server.WaitRunTicks(tickRate * 2);
        await server.WaitAssertion(() =>
        {
            Assert.That(physics.GetMapLinearVelocity(mech).Length(), Is.LessThan(0.2f));
            Assert.That(physics.GetMapAngularVelocity(mech), Is.EqualTo(0f).Within(0.1f));
            mechSystem.RemoveBattery(mech);
            physics.SetLinearVelocity(mech, Vector2.UnitX * 10f);
            physics.SetAngularVelocity(mech, 2f);
            flight.HeldButtons = ShuttleButtons.Brake;
        });

        await server.WaitRunTicks(tickRate);
        await server.WaitAssertion(() =>
        {
            var expectedSpeed = 10f - flight.BrakeAcceleration * 0.1f;
            Assert.That(physics.GetMapLinearVelocity(mech).X, Is.EqualTo(expectedSpeed).Within(0.4f));
            Assert.That(physics.GetMapAngularVelocity(mech), Is.EqualTo(0f).Within(0.1f));
            physics.SetLinearVelocity(mech, Vector2.Zero);
            flight.HeldButtons = ShuttleButtons.StrafeUp | ShuttleButtons.RotateLeft;
        });

        await server.WaitRunTicks(tickRate * 2);
        await server.WaitAssertion(() =>
        {
            Assert.That(physics.GetMapLinearVelocity(mech).Length(), Is.EqualTo(5f).Within(0.15f));
            Assert.That(physics.GetMapAngularVelocity(mech), Is.EqualTo(flight.MaxAngularSpeed * 0.2f).Within(0.1f));
            Assert.That(entities.GetComponent<MechComponent>(mech).Energy.Int(), Is.Zero);
            mechSystem.InsertBattery(mech, entities.SpawnEntity("PowerCellHigh", new EntityCoordinates(map.MapUid, 1000f, 1000f)));
            flight.HeldButtons = ShuttleButtons.StrafeUp;
        });

        await server.WaitRunTicks(tickRate / 2);
        await server.WaitAssertion(() => Assert.That(physics.GetMapLinearVelocity(mech).Length(), Is.GreaterThan(5f)));

        await pair.CleanReturnAsync();
    }

    [TestCase("AFInterceptorM", false)]
    [TestCase("AFFlail", true)]
    public async Task EjectingInGridGravityLocksTheHullAndClearsInput(string chassis, bool moving)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Destructive = true });
        var map = await pair.CreateTestMap();
        var server = pair.Server.EntMan;
        var client = pair.Client.EntMan;
        var physics = server.System<SharedPhysicsSystem>();
        var mechs = server.System<MechSystem>();
        EntityUid mech = default, pilot = default;
        Angle beforeMove = default;
        Angle afterEject = default;
        await pair.Server.WaitAssertion(() =>
        {
            server.System<GravitySystem>().EnableGravity(map.Grid);
            var origin = map.GridCoords.Offset(new Vector2(0.5f, 0.5f));
            mech = server.SpawnEntity(chassis, origin);
            pilot = server.SpawnEntity("MobHuman", origin);
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), pilot);
            mechs.InsertBattery(mech, server.SpawnEntity("PowerCellHigh", origin));
            Assert.That(mechs.TryInsert(mech, pilot), Is.True);
            Assert.That(server.GetComponent<PhysicsComponent>(mech).FixedRotation, Is.True);
            beforeMove = server.GetComponent<TransformComponent>(mech).LocalRotation;
        });
        var netMech = server.GetNetEntity(mech);
        await pair.RunTicksSync(20);

        if (moving)
        {
            await pair.Server.WaitAssertion(() =>
                server.GetComponent<InputMoverComponent>(mech).HeldMoveButtons = MoveButtons.Right);
            await pair.RunTicksSync(5);
        }

        await pair.Server.WaitAssertion(() =>
        {
            var flight = server.GetComponent<MechSpaceFlightComponent>(mech);
            var body = server.GetComponent<PhysicsComponent>(mech);
            var mover = server.GetComponent<InputMoverComponent>(mech);
            Assert.That(flight.Active, Is.False);
            afterEject = server.GetComponent<TransformComponent>(mech).LocalRotation;
            if (moving)
            {
                Assert.That(afterEject, Is.Not.EqualTo(beforeMove), "Ground movement must still turn the chassis.");
                Assert.That(body.LinearVelocity.Length(), Is.GreaterThan(0));
                physics.SetAngularVelocity(mech, 1.5f);
                flight.HeldButtons = ShuttleButtons.StrafeUp | ShuttleButtons.RotateLeft | ShuttleButtons.Brake;
                mover.CurTickSprintMovement = Vector2.UnitX;
            }

            Assert.That(mechs.TryEject(mech), Is.True);
            Assert.That(body.FixedRotation, Is.True);
            Assert.That(body.AngularVelocity, Is.Zero);
            Assert.That(flight.HeldButtons, Is.EqualTo(ShuttleButtons.None));
            Assert.That(mover.HeldMoveButtons, Is.EqualTo(MoveButtons.None));
            Assert.That(mover.CurTickSprintMovement, Is.EqualTo(Vector2.Zero));

            var position = server.GetComponent<TransformComponent>(mech).Coordinates;
            var other = server.SpawnEntity(chassis, position.Offset(new Vector2(-2.5f, 0.5f)));
            physics.SetLinearVelocity(other, new Vector2(12f, 0f));
            physics.ApplyLinearImpulse(mech, Vector2.UnitX * body.Mass, Vector2.UnitY);
            Assert.That(body.AngularVelocity, Is.Zero, "An off-center impulse must not spin the hull.");
        });

        await pair.RunTicksSync(24);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(server.GetComponent<PhysicsComponent>(mech).AngularVelocity, Is.Zero);
            Assert.That(server.GetComponent<TransformComponent>(mech).LocalRotation, Is.EqualTo(afterEject));
            Assert.That(mechs.TryInsert(mech, pilot), Is.True);
            Assert.That(server.GetComponent<MechSpaceFlightComponent>(mech).Active, Is.False);
        });
        await pair.Client.WaitAssertion(() =>
        {
            var body = client.GetComponent<PhysicsComponent>(client.GetEntity(netMech));
            Assert.That(body.FixedRotation, Is.True);
            Assert.That(body.AngularVelocity, Is.Zero);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task GravityChangesResetFlightAndSpaceEjectionPreservesMomentum()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Destructive = true });
        var map = await pair.CreateTestMap();
        var server = pair.Server.EntMan;
        var client = pair.Client.EntMan;
        var physics = server.System<SharedPhysicsSystem>();
        var mechs = server.System<MechSystem>();
        var gravity = server.System<GravitySystem>();
        EntityUid mech = default;
        EntityUid observer = default;
        EntityUid parked = default;
        Angle rotationAtExit = default;
        Angle serverRotation = default;
        await pair.Server.WaitAssertion(() =>
        {
            var space = new EntityCoordinates(map.MapUid, 50f, 50f);
            mech = server.SpawnEntity("AFMace", space);
            parked = server.SpawnEntity("AFInterceptorM", map.GridCoords);
            observer = server.SpawnEntity("MobHuman", space);
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), observer);
            Assert.That(mechs.TryInsert(mech, observer), Is.True);
            server.EnsureComponent<GravityComponent>(map.MapUid);
        });
        var netMech = server.GetNetEntity(mech);
        await pair.RunTicksSync(20);
        await pair.Server.WaitAssertion(() =>
        {
            var body = server.GetComponent<PhysicsComponent>(mech);
            var flight = server.GetComponent<MechSpaceFlightComponent>(mech);
            Assert.That(flight.Active, Is.True);
            Assert.That(body.FixedRotation, Is.False);
            var parkedBody = server.GetComponent<PhysicsComponent>(parked);
            Assert.That(parkedBody.FixedRotation, Is.False);
            physics.SetAngularVelocity(mech, 2f);
            physics.SetBodyStatus(mech, body, BodyStatus.InAir);
            flight.HeldButtons = ShuttleButtons.RotateLeft | ShuttleButtons.StrafeUp | ShuttleButtons.Brake;

            gravity.EnableGravity(map.MapUid);
            Assert.Multiple(() =>
            {
                Assert.That(gravity.EntityGridOrMapHaveGravity(parked), Is.True);
                Assert.That(parkedBody.FixedRotation, Is.True);
                Assert.That(body.FixedRotation, Is.True, "The piloted mech is off-grid.");
                Assert.That(body.BodyStatus, Is.EqualTo(BodyStatus.OnGround));
                Assert.That(body.AngularVelocity, Is.Zero);
                Assert.That(flight.Active, Is.False);
                Assert.That(flight.HeldButtons, Is.EqualTo(ShuttleButtons.None));
            });
        });
        await pair.RunTicksSync(20);
        await pair.Client.WaitAssertion(() =>
        {
            var uid = client.GetEntity(netMech);
            Assert.That(client.GetComponent<PhysicsComponent>(uid).FixedRotation, Is.True);
            Assert.That(client.GetComponent<MechSpaceFlightComponent>(uid).Active, Is.False);
        });

        await pair.Server.WaitAssertion(() =>
        {
            gravity.RefreshGravity(map.MapUid);
            Assert.That(server.GetComponent<PhysicsComponent>(parked).FixedRotation, Is.False);
            Assert.That(server.GetComponent<PhysicsComponent>(mech).FixedRotation, Is.False);
            Assert.That(gravity.IsWeightless(mech), Is.True);
        });
        await pair.RunTicksSync(20);
        await pair.Server.WaitAssertion(() =>
        {
            var body = server.GetComponent<PhysicsComponent>(mech);
            var flight = server.GetComponent<MechSpaceFlightComponent>(mech);
            Assert.That(flight.Active, Is.True);
            Assert.That(flight.HeldButtons, Is.EqualTo(ShuttleButtons.None));
            physics.SetLinearVelocity(mech, new Vector2(4f, -2f));
            physics.SetAngularVelocity(mech, 2f);
            Assert.That(mechs.TryEject(mech), Is.True);
            rotationAtExit = server.GetComponent<TransformComponent>(mech).LocalRotation;
            Assert.That(flight.Active, Is.False);
            Assert.That(body.LinearVelocity, Is.EqualTo(new Vector2(4f, -2f)));
            Assert.That(body.AngularVelocity, Is.EqualTo(2f));
        });
        await pair.RunTicksSync(20);
        await pair.Server.WaitAssertion(() =>
        {
            var body = server.GetComponent<PhysicsComponent>(mech);
            Assert.That(body.AngularVelocity, Is.EqualTo(2f).Within(0.15f));
            Assert.That(body.LinearVelocity.X, Is.EqualTo(4f).Within(0.3f));
            serverRotation = server.GetComponent<TransformComponent>(mech).LocalRotation;
            Assert.That(Math.Abs(Angle.ShortestDistance(rotationAtExit, serverRotation).Theta), Is.GreaterThan(0.3));
        });
        await pair.Client.WaitAssertion(() =>
        {
            var uid = client.GetEntity(netMech);
            var rotation = client.GetComponent<TransformComponent>(uid).LocalRotation;
            Assert.That(client.GetComponent<PhysicsComponent>(uid).FixedRotation, Is.False);
            Assert.That(Math.Abs(Angle.ShortestDistance(rotation, serverRotation).Theta), Is.LessThan(0.2));
        });
        await pair.CleanReturnAsync();
    }

    [TestCase(40f, 0f, -60f, 0f, 1f)] // Head-on.
    [TestCase(80f, 0f, 40f, 0f, 1.4285714f)] // Pursuit.
    [TestCase(0f, 60f, 0f, -20f, 3.3333333f)] // Crossing at high lateral speed.
    [TestCase(0f, 60f, 0f, 20f, 2.1821789f)] // Target changes course.
    [TestCase(0f, 0f, -100f, 0f, 1f)] // Linear solution when speeds match.
    public void BallisticLeadMatchesTheInterceptInMapSpace(float mechX, float mechY, float targetX, float targetY, float time)
    {
        var origin = new Vector2(80f, 50f);
        var target = origin + new Vector2(200f, 0f);
        var inherited = new Vector2(mechX, mechY);
        var targetVelocity = new Vector2(targetX, targetY);
        Assert.That(MechBallisticsSystem.TryIntercept(origin, inherited, target, targetVelocity, 100f, 5f, null, out var aim), Is.True);
        var projectileVelocity = Vector2.Normalize(aim - origin) * 100f + inherited;
        Assert.That(Vector2.Distance(origin + projectileVelocity * time, target + targetVelocity * time), Is.LessThan(0.001f));
    }

    [Test]
    public void BallisticLeadHonorsLifetimeAndActualMapRange()
    {
        var destination = Vector2.UnitX * 200f;
        var inherited = Vector2.UnitX * 100f;
        Assert.That(MechBallisticsSystem.TryIntercept(Vector2.Zero, inherited, destination, Vector2.Zero, 100f, 0.9f, null, out _), Is.False);
        Assert.That(MechBallisticsSystem.TryIntercept(Vector2.Zero, inherited, destination, Vector2.Zero, 100f, 5f, 199f, out _), Is.False);
        Assert.That(MechBallisticsSystem.TryIntercept(Vector2.Zero, inherited, destination, Vector2.Zero, 100f, 0.1f, 201f, out _), Is.True);
        Assert.That(MechBallisticsSystem.TryIntercept(Vector2.Zero, Vector2.Zero, destination, Vector2.UnitY * 101f, 100f, 5f, null, out _), Is.False);
    }

    [Test]
    public async Task PilotHasCabinPressureAndCanAimAtDistantRadarContact()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var server = pair.Server;
        var entities = server.EntMan;

        await server.WaitAssertion(() =>
        {
            var space = new EntityCoordinates(map.MapUid, 1000f, 1000f);
            var mech = entities.SpawnEntity("AFFlail", space);
            var pilot = entities.SpawnEntity("MobHuman", space);
            var collision = new PreventCollideEvent(mech, pilot,
                entities.GetComponent<PhysicsComponent>(mech),
                entities.GetComponent<PhysicsComponent>(pilot), null!, null!);
            entities.EventBus.RaiseLocalEvent(mech, ref collision);
            Assert.That(collision.Cancelled, Is.True, "A pedestrian must be able to cross the mech.");

            var system = entities.System<MechSystem>();
            system.InsertBattery(mech, entities.SpawnEntity("PowerCellHigh", space));
            Assert.That(system.TryInsert(mech, pilot), Is.True);
            var air = entities.System<AtmosphereSystem>().GetContainingMixture(pilot);
            Assert.That(air?.Pressure, Is.EqualTo(Atmospherics.OneAtmosphere).Within(1));
            Assert.That(air!.GetMoles(Gas.Oxygen) / air.TotalMoles, Is.EqualTo(Atmospherics.OxygenStandard).Within(0.001));

            var weapon = entities.SpawnEntity("HeavyMechCannon", space);
            system.InsertEquipment(mech, weapon);
            entities.GetComponent<MechComponent>(mech).CurrentSelectedEquipment = weapon;
            entities.System<SharedCombatModeSystem>().SetInCombatMode(pilot, true);
            var target = new EntityCoordinates(map.MapUid, 1064f, 1048f);
            var msg = new MechRadarFireMessage(entities.GetNetCoordinates(target), entities.GetNetEntity(weapon))
            {
                UiKey = RadarConsoleUiKey.Key,
                Actor = pilot,
            };
            var gun = entities.GetComponent<GunComponent>(weapon);
            var before = gun.NextFire;
            entities.EventBus.RaiseLocalEvent(mech, msg);
            Assert.That(gun.NextFire, Is.GreaterThan(before), "The selected cannon must fire.");
            var projectile = entities.EntityQuery<ProjectileComponent>().First(p => p.Weapon == weapon);
            var velocity = entities.GetComponent<PhysicsComponent>(projectile.Owner).LinearVelocity;
            Assert.That(Vector2.Dot(Vector2.Normalize(velocity), new Vector2(0.8f, 0.6f)), Is.GreaterThan(0.97f));
            Assert.That(gun.ShootCoordinates, Is.Not.Null);
            var direction = Vector2.Normalize(gun.ShootCoordinates!.Value.Position - space.Position);
            Assert.That(Vector2.Distance(direction, new Vector2(0.8f, 0.6f)), Is.LessThan(0.001f));
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ImpactDamageUsesClosingSpeedRatherThanWorldSpeed()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        var server = pair.Server;
        var entities = server.EntMan;
        var physics = entities.System<SharedPhysicsSystem>();
        EntityUid coastingA = default, coastingB = default, headOnA = default, headOnB = default;

        await server.WaitAssertion(() =>
        {
            coastingA = entities.SpawnEntity("AFMace", new EntityCoordinates(map.MapUid, 1000f, 1000f));
            coastingB = entities.SpawnEntity("AFMace", new EntityCoordinates(map.MapUid, 1002.7f, 1000f));
            headOnA = entities.SpawnEntity("AFMace", new EntityCoordinates(map.MapUid, 1100f, 1000f));
            headOnB = entities.SpawnEntity("AFMace", new EntityCoordinates(map.MapUid, 1102.7f, 1000f));
            // Two mechs in infantry mode do not collide. Compare closing speeds in flight mode.
            foreach (var uid in new[] { coastingA, coastingB, headOnA, headOnB })
                entities.GetComponent<MechSpaceFlightComponent>(uid).Active = true;

            physics.SetLinearVelocity(coastingA, Vector2.UnitY * 60f);
            physics.SetLinearVelocity(coastingB, Vector2.UnitY * 60f);
            physics.SetLinearVelocity(headOnA, Vector2.UnitX * 54f);
            physics.SetLinearVelocity(headOnB, -Vector2.UnitX * 54f);
        });

        await server.WaitRunTicks(12);
        await server.WaitAssertion(() =>
        {
            foreach (var uid in new[] { coastingA, coastingB })
            {
                var mech = entities.GetComponent<MechComponent>(uid);
                Assert.That(mech.Integrity, Is.EqualTo(mech.MaxIntegrity));
            }

            foreach (var uid in new[] { headOnA, headOnB })
                Assert.That(!entities.TryGetComponent<MechComponent>(uid, out var mech) ||
                    mech.Integrity < mech.MaxIntegrity, Is.True, "A head-on collision must damage the chassis.");
        });

        await pair.CleanReturnAsync();
    }
}
