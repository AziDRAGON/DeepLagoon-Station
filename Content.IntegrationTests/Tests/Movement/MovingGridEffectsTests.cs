using System.Numerics;
using System.Reflection;
using Content.IntegrationTests.Pair;
using Content.Client.Interaction;
using Content.Client.Rendering;
using Content.Client._Emberfall.Weapons.Ranged.Systems;
using Content.Client._Goobstation.Weapons.LaserPointer;
using Content.Shared._RMC14.Weapons.Ranged.Prediction;
using Content.Shared._Emberfall.Weapons.Ranged;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.Timing;
using Moq;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;

namespace Content.IntegrationTests.Tests.Movement;

[TestFixture, NonParallelizable]
public sealed class MovingGridEffectsTests
{
    private TestPair _pair = null!;

    [OneTimeSetUp]
    public async Task Setup()
    {
        _pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
    }

    [OneTimeTearDown]
    public async Task Teardown()
    {
        if (_pair != null)
            await _pair.DisposeAsync();
    }

    [TestCase(0f)]
    [TestCase(0.3f)]
    public async Task DragShadowStaysAtTheCursorAcrossGridInterpolation(float rotation)
    {
        var pair = _pair;
        await pair.Client.WaitAssertion(() =>
        {
            var em = pair.Client.EntMan;
            var maps = em.System<SharedMapSystem>();
            var transforms = em.System<TransformSystem>();
            var timing = pair.Client.ResolveDependency<IClientGameTiming>();
            var map = maps.CreateMap(out var mapId);
            var grid = maps.CreateGridEntity(mapId);
            for (var x = 0; x < 8; x++)
            for (var y = 0; y < 8; y++)
                maps.SetTile(grid, new Vector2i(x, y), new Tile(1));
            var shadow = em.SpawnEntity("dragshadow", new EntityCoordinates(map, 2, 2));
            transforms.SetParent(shadow, map);
            var drag = em.System<DragDropSystem>();
            var eyeField = typeof(DragDropSystem).GetField("_eyeManager", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var shadowField = typeof(DragDropSystem).GetField("_dragShadow", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var oldEye = eyeField.GetValue(drag);
            var oldShadow = shadowField.GetValue(drag);
            var cursorPosition = new MapCoordinates(new Vector2(2, 2), mapId);
            var eye = new Mock<IEyeManager>();
            eye.Setup(value => value.PixelToMap(It.IsAny<ScreenCoordinates>())).Returns(() => cursorPosition);
            eyeField.SetValue(drag, eye.Object);
            shadowField.SetValue(drag, shadow);
            try
            {
                var previous = Vector2.Zero;
                var previousAngle = Angle.Zero;
                for (var tick = 1; tick <= 5; tick++)
                {
                    transforms.Reset();
                    var target = new Vector2(tick * 0.1f, 0);
                    var targetAngle = new Angle(rotation * tick);
                    ClientTransformFrames.Apply(em, timing, grid,
                        (previous, previousAngle), (target, targetAngle));
                    ClientTransformFrames.AtFraction(timing, 0.5, () => transforms.FrameUpdate(0));
                    var displayed = Vector2.Lerp(previous, target, 0.5f);
                    Assert.That(Vector2.Distance(transforms.GetWorldPosition(grid.Owner), displayed), Is.LessThan(0.0001f));
                    var cursor = displayed + new Vector2(2f + tick * 0.02f, 2f);
                    cursorPosition = new MapCoordinates(cursor, mapId);
                    drag.FrameUpdate(1f / 60);
                    Assert.That(em.GetComponent<TransformComponent>(shadow).ParentUid, Is.EqualTo(map),
                        "A cursor preview must not be picked up by grid traversal");
                    Assert.That(Vector2.Distance(transforms.GetWorldPosition(shadow), cursor), Is.LessThan(0.0001f));
                    previous = target;
                    previousAngle = targetAngle;
                }
                var nextMap = maps.CreateMap(out var nextId);
                var nextCursor = new Vector2(20, 15);
                cursorPosition = new MapCoordinates(nextCursor, nextId);
                drag.FrameUpdate(1f / 60);
                Assert.That(em.GetComponent<TransformComponent>(shadow).ParentUid, Is.EqualTo(nextMap));
                Assert.That(Vector2.Distance(transforms.GetWorldPosition(shadow), nextCursor), Is.LessThan(0.0001f));
            }
            finally
            {
                eyeField.SetValue(drag, oldEye);
                shadowField.SetValue(drag, oldShadow);
            }
        });
    }

    [TestCase(0f, 0f)]
    [TestCase(1f, 0f)]
    [TestCase(-1f, 0.3f)]
    [TestCase(1f, -0.3f)]
    public async Task LaserInputAndBothRenderedEndpointsUseTheSameGridFrame(float travel, float rotation)
    {
        var pair = _pair;
        await pair.Client.WaitAssertion(() =>
        {
            var em = pair.Client.EntMan;
            var maps = em.System<SharedMapSystem>();
            var transforms = em.System<TransformSystem>();
            var timing = pair.Client.ResolveDependency<IClientGameTiming>();
            maps.CreateMap(out var mapId);
            var grid = maps.CreateGridEntity(mapId);
            maps.SetTile(grid, new Vector2i(3, 2), new Tile(1));
            var holder = em.SpawnEntity(null, new EntityCoordinates(grid, 3, 2));
            em.GetComponent<TransformComponent>(holder).GridTraversal = false;
            Assert.That(em.GetComponent<TransformComponent>(holder).GridUid, Is.EqualTo(grid.Owner));
            var nextPosition = new Vector2(travel, travel / 2f);
            ClientTransformFrames.QueuePose(em, timing, grid, nextPosition, new Angle(rotation));
            ClientTransformFrames.AtFraction(timing, 0.5, () => transforms.FrameUpdate(0));
            var expectedMatrix = Matrix3Helpers.CreateTransform(nextPosition * 0.5f, new Angle(rotation / 2f));
            Entity<TransformComponent> source = (holder, em.GetComponent<TransformComponent>(holder));
            var renderedStart = Vector2.Transform(new Vector2(3, 2), expectedMatrix);
            var cursor = Vector2.Transform(new Vector2(7, 5), expectedMatrix);
            var simulatedDirection = LaserPointerRenderCoordinates.ToSimulationDirection(transforms, source, new MapCoordinates(cursor, mapId));
            Assert.That(Vector2.Distance(simulatedDirection, cursor - renderedStart),
                Is.LessThan(0.0001f), "The ray direction must come from the interpolated source, including the grid pose.");
            var line = LaserPointerRenderCoordinates.GetLine(transforms, source, simulatedDirection);
            Assert.That(Vector2.Distance(line.Start, renderedStart), Is.LessThan(0.0001f));
            Assert.That(Vector2.Distance(line.End, cursor), Is.LessThan(0.0001f),
                "Moving or rotating the grid must not change the displayed aim point");
            Assert.That(line.End - line.Start, Is.Not.EqualTo(Vector2.Zero));
        });
    }

    [Test]
    public async Task LaserDirectionKeepsTheAimOffsetWhenTheHolderAdvancesAfterTheEyeFrame()
    {
        var pair = _pair;
        await pair.Client.WaitAssertion(() =>
        {
            var em = pair.Client.EntMan;
            var maps = em.System<SharedMapSystem>();
            var transforms = em.System<TransformSystem>();
            var map = maps.CreateMap(out var mapId);
            var remoteMap = maps.CreateMap(out var remoteMapId);
            var grid = maps.CreateGridEntity(mapId);
            maps.SetTile(grid, new Vector2i(1, 1), new Tile(1));
            var holder = em.SpawnEntity(null, new EntityCoordinates(grid, 1.5f, 1.5f));
            Entity<TransformComponent> source = (holder, em.GetComponent<TransformComponent>(holder));
            var eyeAtLastFrame = transforms.GetMapCoordinates(holder);
            var aim = new Vector2(6, -2);
            var cursor = new MapCoordinates(eyeAtLastFrame.Position + aim, mapId);
            transforms.SetLocalPosition(grid, new Vector2(1.25f, 0.75f));
            var actual = LaserPointerRenderCoordinates.ToSimulationDirection(transforms, source, cursor, eyeAtLastFrame);
            Assert.That(Vector2.Distance(actual, aim), Is.LessThan(0.0001f));

            var remoteEye = new MapCoordinates(eyeAtLastFrame.Position, remoteMapId);
            var fallback = LaserPointerRenderCoordinates.ToSimulationDirection(transforms, source, cursor, remoteEye);
            Assert.That(Vector2.Distance(fallback, aim - new Vector2(1.25f, 0.75f)), Is.LessThan(0.0001f),
                "A camera on another map must not override the holder's origin.");
            em.DeleteEntity(map);
            em.DeleteEntity(remoteMap);
        });
    }

    [TestCase(0f)]
    [TestCase(0.2f)]
    public async Task TracerSamplesDisplayedFramesRatherThanPredictionTicks(float rotation)
    {
        var pair = _pair;
        await pair.Client.WaitAssertion(() =>
        {
            var em = pair.Client.EntMan;
            var maps = em.System<SharedMapSystem>();
            var transforms = em.System<TransformSystem>();
            var timing = pair.Client.ResolveDependency<IClientGameTiming>();
            var tracers = em.System<TracerSystem>();
            maps.CreateMap(out var mapId);
            var grid = maps.CreateGridEntity(mapId);
            maps.SetTile(grid, new Vector2i(1, 1), new Tile(1));
            var projectile = em.SpawnEntity(null, new EntityCoordinates(grid, 1, 1));
            em.GetComponent<TransformComponent>(projectile).GridTraversal = false;
            Assert.That(em.GetComponent<TransformComponent>(projectile).GridUid, Is.EqualTo(grid.Owner));
            var tracer = em.AddComponent<TracerComponent>(projectile);
            tracer.Length = 100;
            for (var tick = 1; tick <= 4; tick++)
            {
                transforms.Reset();
                ClientTransformFrames.Apply(em, timing, grid,
                    (new Vector2(tick - 1, 0), new Angle(rotation * (tick - 1))),
                    (new Vector2(tick, 0), new Angle(rotation * tick)));
                ClientTransformFrames.Apply(em, timing, projectile,
                    (new Vector2(tick, 1), Angle.Zero), (new Vector2(tick + 1, 1), Angle.Zero));
                var count = tracer.Data.PositionHistory.Count;
                tracers.Update(1f / 30);
                tracers.Update(1f / 30);
                Assert.That(tracer.Data.PositionHistory.Count, Is.EqualTo(count),
                    "Replayed prediction ticks must not insert backwards segments into the trail");
                ClientTransformFrames.AtFraction(timing, 0.5, () => em.FrameUpdate(1f / 60));
                Assert.That(tracer.Data.PositionHistory.Count, Is.EqualTo(count + 1));
                var expectedGrid = Matrix3Helpers.CreateTransform(new Vector2(tick - 0.5f, 0),
                    new Angle(rotation * (tick - 0.5f)));
                var expectedPosition = Vector2.Transform(new Vector2(tick + 0.5f, 1), expectedGrid);
                Assert.That(Vector2.Distance(tracer.Data.PositionHistory[^1], expectedPosition),
                    Is.LessThan(0.0001f));
            }
            var nextMap = maps.CreateMap(out _);
            transforms.SetParent(projectile, nextMap);
            tracers.FrameUpdate(1f / 60);
            Assert.That(tracer.Data.PositionHistory.Count, Is.EqualTo(1), "A map change must not leave a cross-map trail");
        });
    }

    [Test]
    public async Task PredictedProjectileAndSnappedEffectSkipOnlyTheirOwnInterpolation()
    {
        var pair = _pair;
        await pair.Client.WaitAssertion(() =>
        {
            var em = pair.Client.EntMan;
            var maps = em.System<SharedMapSystem>();
            var transforms = em.System<TransformSystem>();
            var timing = pair.Client.ResolveDependency<IClientGameTiming>();
            var map = maps.CreateMap(out _);
            var projectile = em.SpawnEntity(null, new EntityCoordinates(map, 1, 1));
            em.AddComponent<PredictedProjectileClientComponent>(projectile);
            var effect = em.SpawnEntity(null, new EntityCoordinates(map, 4, 4));
            var child = em.SpawnEntity(null, new EntityCoordinates(effect, 0.25f, 0));
            var ordinary = em.SpawnEntity(null, new EntityCoordinates(map, 8, 8));

            ClientTransformFrames.QueuePose(em, timing, projectile, new Vector2(2, 1), Angle.Zero);
            ClientTransformFrames.QueuePose(em, timing, effect, new Vector2(5, 4), Angle.FromDegrees(60));
            ClientTransformFrames.QueuePose(em, timing, child, new Vector2(0.75f, 0), Angle.FromDegrees(20));
            ClientTransformFrames.QueuePose(em, timing, ordinary, new Vector2(9, 8), Angle.Zero);
            em.CancelVisualInterpolation(effect);

            ClientTransformFrames.AtFraction(timing, 0.5, () => em.FrameUpdate(0));
            Assert.That(Vector2.Distance(transforms.GetWorldPosition(projectile), new Vector2(1, 1)), Is.LessThan(0.0001f));
            Assert.That(Vector2.Distance(transforms.GetWorldPosition(effect), new Vector2(4, 4)), Is.LessThan(0.0001f));
            Assert.That(Vector2.Distance(transforms.GetWorldPosition(child), new Vector2(4.25f, 4)), Is.LessThan(0.0001f));
            Assert.That(transforms.GetWorldRotation(child).Theta, Is.EqualTo(0).Within(0.0001));
            Assert.That(Vector2.Distance(transforms.GetWorldPosition(ordinary), new Vector2(8.5f, 8)), Is.LessThan(0.0001f),
                "A local visual snap must leave unrelated interpolation running.");
            em.DeleteEntity(map);
        });
    }
}
