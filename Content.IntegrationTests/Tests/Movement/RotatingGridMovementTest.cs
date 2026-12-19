using System.Numerics;
using Robust.Client.GameObjects;
using Robust.Client.GameStates;
using Robust.Client.Timing;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Input;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;

namespace Content.IntegrationTests.Tests.Movement;

public sealed class RotatingGridMovementTest : MovementTest
{
    protected override int Tiles => 16;
    protected override bool AddWalls => false;

    [TestCase(0f, 1f)]
    [TestCase(12f, 0f)]
    [TestCase(-12f, 0f)]
    public async Task PredictedPlayerStaysInDeckSpaceWhileGroundStatusChanges(float speed, float angularSpeed)
    {
        await RunTicks(10);
        await Client.WaitAssertion(() =>
        {
            var physics = CEntMan.System<SharedPhysicsSystem>();
            var player = CEntMan.GetComponent<TransformComponent>(CPlayer);
            var body = CEntMan.GetComponent<PhysicsComponent>(CPlayer);
            var grid = player.ParentUid;
            var transforms = CEntMan.System<TransformSystem>();
            var timing = Client.ResolveDependency<IClientGameTiming>();
            var start = player.LocalPosition;
            var gridTransform = CEntMan.GetComponent<TransformComponent>(grid);
            var position = gridTransform.LocalPosition;
            var rotation = gridTransform.LocalRotation;
            // 299 interpolates in parent space. Exercise the frame itself, including leaving
            // the ground and landing, instead of querying the removed map correction hook.
            foreach (var status in new[] { BodyStatus.OnGround, BodyStatus.InAir, BodyStatus.OnGround })
            {
                physics.SetBodyStatus(CPlayer, body, status);
                physics.SetAngularVelocity(grid, angularSpeed);
                physics.SetLinearVelocity(grid, new Vector2(speed, 0));
                var nextPosition = position + new Vector2(speed * TickPeriod, 0);
                var nextRotation = rotation + new Angle(angularSpeed * TickPeriod);
                transforms.Reset();
                ClientTransformFrames.Apply(CEntMan, timing, grid, (position, rotation), (nextPosition, nextRotation));
                ClientTransformFrames.AtFraction(timing, 0.5, () => transforms.FrameUpdate(0));
                Assert.That(Vector2.Distance(gridTransform.LocalPosition, Vector2.Lerp(position, nextPosition, 0.5f)),
                    Is.LessThan(0.001f));
                Assert.That(Math.Abs(Angle.ShortestDistance(gridTransform.LocalRotation, Angle.Lerp(rotation, nextRotation, 0.5f)).Theta),
                    Is.LessThan(0.001));
                var local = Vector2.Transform(transforms.GetWorldPosition(player), transforms.GetInvWorldMatrix(grid));
                Assert.That(Vector2.Distance(local, start), Is.LessThan(0.001f));
                Assert.That(player.ParentUid, Is.EqualTo(grid));
                Assert.That(body.Predict, Is.True);
                position = nextPosition;
                rotation = nextRotation;
            }
        });
    }

    [TestCase(0.02f, 0f)]
    [TestCase(-0.02f, 0f)]
    [TestCase(0f, 12f)]
    [TestCase(0f, -12f)]
    [TestCase(0f, 100f)]
    [TestCase(0f, -100f)]
    public async Task ReconciliationDoesNotDragPlayerAcrossTheDeck(float rotation, float speed)
    {
        await RunTicks(10);
        await Client.WaitAssertion(() =>
        {
            var transforms = CEntMan.System<TransformSystem>();
            var timing = Client.ResolveDependency<IClientGameTiming>();
            var physics = CEntMan.System<SharedPhysicsSystem>();
            var player = CEntMan.GetComponent<TransformComponent>(CPlayer);
            var grid = player.ParentUid;
            var start = new Vector2(10.5f, 0.5f);
            transforms.SetLocalPosition(CPlayer, start);
            physics.SetAngularVelocity(grid, rotation * 30);
            physics.SetLinearVelocity(grid, new Vector2(speed, 0));
            transforms.Reset();

            var gridTransform = CEntMan.GetComponent<TransformComponent>(grid);
            var translation = speed == 0 ? 0.1f : speed * TickPeriod;
            var shift = new Vector2(translation, 0);
            var turn = new Angle(rotation);
            var current = gridTransform.LocalPosition + shift;
            var currentAngle = gridTransform.LocalRotation + turn;
            ClientTransformFrames.Apply(CEntMan, timing, grid, (current, currentAngle), (current + shift, currentAngle + turn));
            ClientTransformFrames.Apply(CEntMan, timing, CPlayer, (start, player.LocalRotation),
                (start + new Vector2(0.1f, 0), player.LocalRotation));
            ClientTransformFrames.AtFraction(timing, 0.5, () => transforms.FrameUpdate(0));

            var deck = transforms.GetWorldPositionRotation(grid);
            var local = (-deck.WorldRotation).RotateVec(transforms.GetWorldPosition(CPlayer) - deck.WorldPosition);
            Assert.That(local.Y, Is.EqualTo(start.Y).Within(0.001f),
                "A server update must not pull the rendered player sideways across the moving deck.");
            Assert.That(local.X, Is.EqualTo(start.X + 0.05f).Within(0.001f),
                "Only the player's interpolated local movement may change the deck coordinate.");
            Assert.That(CEntMan.GetComponent<PhysicsComponent>(CPlayer).Predict, Is.True);
            Assert.That(Client.ResolveDependency<IClientGameStateManager>().IsPredictionEnabled, Is.True);
        });
    }

    [TestCase(0f, 0)]
    [TestCase(8f, 0)]
    [TestCase(-8f, 0)]
    [TestCase(0f, 8)]
    [TestCase(8f, 8)]
    [TestCase(-8f, 8)]
    public async Task WalkingDoesNotDriftSideways(float angularVelocity, int predictionTicks)
    {
        await Client.WaitPost(() => Client.CfgMan.SetCVar(CVars.NetPredictTickBias, predictionTicks));
        Vector2 start = default;
        await Server.WaitPost(() =>
        {
            var grid = MapData.Grid;
            for (var x = -16; x <= 16; x++)
            for (var y = -4; y <= 4; y++)
                MapSystem.SetTile(grid, new Vector2i(x, y), new Tile(TileMan[Plating].TileId));
            var physics = SEntMan.System<SharedPhysicsSystem>();
            var body = SEntMan.GetComponent<PhysicsComponent>(grid);
            physics.SetBodyType(grid, BodyType.Dynamic, body: body);
            physics.SetFixedRotation(grid, false, body: body);
            physics.SetLinearDamping(grid, body, 0f);
            physics.SetAngularDamping(grid, body, 0f);
            physics.SetLinearVelocity(grid, new Vector2(40, 15), body: body);
            physics.SetAngularVelocity(grid, angularVelocity, body: body);
            SEntMan.SpawnEntity("WallSolid", new EntityCoordinates(grid, 13.5f, 0.5f));
            // Exercise the deck away from the centre of rotation as on a real shuttle.
            start = new Vector2(10.5f, 0.5f);
            Transform.SetLocalPosition(SPlayer, start);
        });
        await RunTicks(10);
        await SetKey(EngineKeyFunctions.MoveRight, BoundKeyState.Down);
        for (var tick = 0; tick < 30; tick++)
        {
            await RunTicks(1);
            await Client.WaitAssertion(() =>
            {
                var xform = CEntMan.GetComponent<TransformComponent>(CPlayer);
                Assert.That(xform.LocalPosition.Y, Is.EqualTo(start.Y).Within(0.05f),
                    $"Prediction must remain on the deck at tick {tick}, not just after reconciliation");
                var transforms = CEntMan.System<TransformSystem>();
                transforms.FrameUpdate(TickPeriod);
                var gridPose = transforms.GetWorldPositionRotation(xform.ParentUid);
                var renderedLocal = (-gridPose.WorldRotation).RotateVec(
                    transforms.GetWorldPosition(CPlayer) - gridPose.WorldPosition);
                Assert.That(renderedLocal.Y, Is.EqualTo(start.Y).Within(0.05f),
                    $"Rendered prediction must remain on the deck at tick {tick}");
                Assert.That(renderedLocal.X, Is.InRange(start.X - 0.05f, 13.05f),
                    $"Rendered prediction must not cross the wall at tick {tick}");
            });
        }
        await SetKey(EngineKeyFunctions.MoveRight, BoundKeyState.Up);
        await Server.WaitAssertion(() =>
        {
            var xform = SEntMan.GetComponent<TransformComponent>(SPlayer);
            Assert.That(xform.ParentUid, Is.EqualTo(MapData.Grid.Owner));
            Assert.That(xform.LocalPosition.X, Is.GreaterThan(start.X + 1f));
            Assert.That(xform.LocalPosition.Y, Is.EqualTo(start.Y).Within(0.05f));
        });
        await Client.WaitAssertion(() =>
        {
            var xform = CEntMan.GetComponent<TransformComponent>(CPlayer);
            Assert.That(xform.LocalPosition.Y, Is.EqualTo(start.Y).Within(0.05f),
                "Client prediction must agree with movement along the deck");
        });
    }
}
