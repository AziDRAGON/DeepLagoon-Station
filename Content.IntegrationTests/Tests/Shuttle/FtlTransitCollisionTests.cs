using System.Collections.Generic;
using System.Numerics;
using Content.Server.Physics.Controllers;
using Content.Server.Shuttles.Components;
using Content.Server.Shuttles.Systems;
using Content.Shared.Movement.Systems;
using Content.Shared.Shuttles.Components;
using Content.Shared.Shuttles.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Events;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests.Shuttle;

[TestFixture]
public sealed class FtlTransitCollisionTests
{
    [Test]
    public async Task HeldPilotInputOnlyAffectsNormalFlight()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false, Destructive = true });
        var origin = await pair.CreateTestMap();
        var destination = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        EntityUid pilot = default;
        var rate = (int) pair.Server.ResolveDependency<IGameTiming>().TickRate;
        await pair.Server.WaitAssertion(() =>
        {
            var engine = entities.SpawnEntity(null, origin.GridCoords);
            var transforms = entities.System<SharedTransformSystem>();
            transforms.SetLocalRotation(engine, Angle.FromDegrees(90));
            transforms.AnchorEntity(engine);
            entities.AddComponent<ThrusterComponent>(engine);
            pilot = entities.SpawnEntity(null, origin.GridCoords);
            entities.AddComponent<PilotComponent>(pilot).HeldButtons = ShuttleButtons.StrafeRight;
            entities.System<MoverController>().AddPilot(origin.Grid, pilot);
            entities.System<ShuttleSystem>().FTLToCoordinates(origin.Grid,
                entities.GetComponent<ShuttleComponent>(origin.Grid),
                new EntityCoordinates(destination.MapUid, 100, 100), Angle.Zero, 1, 8);
        });

        async Task Check(int ticks, FTLState phase, bool controllable)
        {
            await pair.RunTicksSync(ticks);
            await pair.Server.WaitAssertion(() =>
            {
                Assert.That(entities.GetComponent<FTLComponent>(origin.Grid).State, Is.EqualTo(phase));
                if (phase == FTLState.Arriving)
                    Assert.That(entities.GetComponent<ShuttleComponent>(origin.Grid).ThrustDirections,
                        Is.EqualTo(DirectionFlag.South));
                var velocity = entities.GetComponent<PhysicsComponent>(origin.Grid).LinearVelocity;
                if (controllable)
                    Assert.That(velocity.X, Is.Positive);
                else
                    Assert.That(velocity, Is.EqualTo(new Vector2(0, 20)));
            });
        }

        await Check(rate / 2, FTLState.Starting, true);
        await Check(rate, FTLState.Travelling, false);
        await Check(4 * rate, FTLState.Arriving, false);
        await Check(4 * rate, FTLState.Cooldown, true);
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task TransitSpacingIncludesRotatedDockedHull()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false, Destructive = true });
        var origin = await pair.CreateTestMap();
        var destination = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        EntityUid tow = default;
        EntityUid other = default;
        await pair.Server.WaitAssertion(() =>
        {
            var maps = entities.System<SharedMapSystem>();
            var transforms = entities.System<SharedTransformSystem>();
            var shuttles = entities.System<ShuttleSystem>();
            var trailer = maps.CreateGridEntity(origin.MapId);
            tow = trailer.Owner;
            var independent = maps.CreateGridEntity(origin.MapId);
            other = independent.Owner;

            // When the leader turns to zero in transit, the tow extends to its right.
            transforms.SetLocalRotation(origin.Grid, Angle.FromDegrees(90));
            transforms.SetLocalPosition(tow, new Vector2(-1, 1));
            transforms.SetLocalPosition(other, new Vector2(300, 0));
            var tiles = new List<(Vector2i, Tile)>();
            for (var y = 0; y < 110; y++)
                tiles.Add((new Vector2i(0, y), origin.Tile.Tile));
            maps.SetTiles(trailer, tiles);
            maps.SetTile(independent, Vector2i.Zero, origin.Tile.Tile);
            var a = entities.SpawnEntity("AirlockShuttle", new EntityCoordinates(origin.Grid, .5f, .5f));
            var b = entities.SpawnEntity("AirlockShuttle", new EntityCoordinates(tow, .5f, .5f));
            transforms.SetLocalRotation(a, Angle.FromDegrees(90));
            entities.System<DockingSystem>().Dock((a, entities.GetComponent<DockingComponent>(a)),
                (b, entities.GetComponent<DockingComponent>(b)));
            shuttles.FTLToCoordinates(origin.Grid, entities.GetComponent<ShuttleComponent>(origin.Grid),
                new EntityCoordinates(destination.MapUid, 200, 200), Angle.Zero, 0, 20);
            shuttles.FTLToCoordinates(other, entities.GetComponent<ShuttleComponent>(other),
                new EntityCoordinates(destination.MapUid, 500, 200), Angle.Zero, .2f, 20);
        });
        await pair.RunTicksSync(pair.Server.ResolveDependency<IGameTiming>().TickRate);
        await pair.Server.WaitAssertion(() =>
        {
            var transforms = entities.System<SharedTransformSystem>();
            Box2 Bounds(EntityUid grid) => transforms.GetWorldMatrix(grid)
                .TransformBox(entities.GetComponent<MapGridComponent>(grid).LocalAABB);
            Assert.That(entities.GetComponent<FTLComponent>(tow).LinkedShuttle, Is.EqualTo(origin.Grid.Owner));
            Assert.That(entities.GetComponent<FTLComponent>(other).State, Is.EqualTo(FTLState.Travelling));
            Assert.That(Bounds(other).Left - Bounds(tow).Right, Is.EqualTo(100f).Within(.05f));
        });
        await pair.CleanReturnAsync();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task TransitHullIsolationEndsWhenTheShuttleLeavesHyperspace(bool reverse)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var transit = await pair.CreateTestMap();
        var destination = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var maps = entities.System<SharedMapSystem>();
            var transforms = entities.System<SharedTransformSystem>();
            entities.AddComponent<FTLMapComponent>(transit.MapUid);
            var other = maps.CreateGridEntity(transit.MapId);

            bool Prevented(EntityUid a, EntityUid b)
            {
                var ev = new PreventCollideEvent(a, b,
                    entities.GetComponent<PhysicsComponent>(a),
                    entities.GetComponent<PhysicsComponent>(b), null!, null!);
                entities.EventBus.RaiseLocalEvent(a, ref ev);
                return ev.Cancelled;
            }

            // Independent journeys (including hull fragments without an FTL component)
            // must never get as far as the solver or shuttle impact damage handler.
            Assert.That(reverse ? Prevented(other, transit.Grid) : Prevented(transit.Grid, other), Is.True);

            // Do not disable physics between the hull and loose objects on board.
            var loose = entities.SpawnEntity(null, new Robust.Shared.Map.EntityCoordinates(transit.Grid, 0, 0));
            entities.AddComponent<PhysicsComponent>(loose);
            Assert.That(Prevented(transit.Grid, loose), Is.False);

            // Arrival restores normal hull collisions immediately, even when the
            // shuttle still has an FTL component for its cooldown.
            entities.EnsureComponent<FTLComponent>(transit.Grid).State = FTLState.Cooldown;
            transforms.SetParent(transit.Grid, destination.MapUid);
            transforms.SetParent(other, destination.MapUid);
            Assert.That(reverse ? Prevented(other, transit.Grid) : Prevented(transit.Grid, other), Is.False);
        });
        await pair.CleanReturnAsync();
    }
}
