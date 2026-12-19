using System.Numerics;
using Content.Client.Gameplay;
using Content.IntegrationTests.Tests.Movement;
using Robust.Client.GameObjects;
using Robust.Client.State;
using Robust.Client.Timing;
using Robust.Shared.GameObjects;
using Robust.Shared.Graphics;
using Robust.Shared.Map;
using Robust.Shared.Maths;

namespace Content.IntegrationTests.Tests.Interaction.Click;

public sealed class ContainerClickPriorityTest : InteractionTest
{
    protected override string PlayerPrototype => "ContainerClickPriorityTestMob";

    [TestPrototypes]
    private const string Prototypes = """
        - type: entity
          parent: InteractionTestMob
          id: ContainerClickPriorityTestMob
          components:
          - type: Sprite
            sprite: Structures/Storage/Crates/generic.rsi
            state: closed
            drawdepth: Mobs
          - type: Clickable
            bounds:
              all: "-0.4,-0.4,0.4,0.4"
        """;

    [Test]
    public async Task CrateNorthOfPlayerWinsWhenBothCaptureCursor()
    {
        var states = Client.ResolveDependency<IStateManager>();
        var eye = new Eye();
        var crateOffset = new Vector2(0, 0.25f);

        await Client.WaitAssertion(() =>
        {
            var state = (GameplayState) states.CurrentState;
            Assert.That(state.GetClickedEntity(Cursor(), eye), Is.EqualTo(CPlayer));
        });

        NetEntity crate = default;
        await Server.WaitPost(() =>
        {
            var uid = SEntMan.SpawnEntity("CrateGenericSteel", SEntMan.GetCoordinates(PlayerCoords).Offset(crateOffset));
            crate = SEntMan.GetNetEntity(uid);
        });
        await Pair.ReallyBeIdle(5);

        await Client.WaitAssertion(() =>
        {
            var state = (GameplayState) states.CurrentState;
            var cursor = Cursor();
            Assert.That(state.GetClickableEntities(cursor, eye), Does.Contain(CPlayer));
            Assert.That(state.GetClickedEntity(cursor, eye), Is.EqualTo(CEntMan.GetEntity(crate)));
        });

        MapCoordinates Cursor()
        {
            var player = CEntMan.System<SharedTransformSystem>().GetMapCoordinates(CPlayer);
            return new MapCoordinates(player.Position + crateOffset, player.MapId);
        }
    }

    [Test]
    public async Task ClickAtInterpolatedGridPositionFindsTheDisplayedSprite()
    {
        await Client.WaitAssertion(() =>
        {
            var state = (GameplayState) Client.ResolveDependency<IStateManager>().CurrentState;
            var timing = Client.ResolveDependency<IClientGameTiming>();
            var transforms = CEntMan.System<TransformSystem>();
            var player = CEntMan.GetComponent<TransformComponent>(CPlayer);
            var grid = CEntMan.GetComponent<TransformComponent>(ToClient(SEntMan.GetNetEntity(MapData.Grid)));
            if (player.ParentUid != grid.Owner)
                transforms.SetParent(CPlayer, grid.Owner);
            var oldCursor = transforms.GetMapCoordinates(CPlayer);
            var shift = new Vector2(1.6f, -0.5f);
            var turn = Angle.FromDegrees(50);
            var expectedMatrix = Matrix3Helpers.CreateTransform(grid.LocalPosition + shift * 0.75f,
                grid.LocalRotation + turn * 0.75f);
            var cursor = new MapCoordinates(Vector2.Transform(player.LocalPosition, expectedMatrix), oldCursor.MapId);
            var eye = new Eye();

            transforms.Reset();
            ClientTransformFrames.QueuePose(CEntMan, timing, grid.Owner, grid.LocalPosition + shift, grid.LocalRotation + turn);
            ClientTransformFrames.AtFraction(timing, 0.75, () => CEntMan.FrameUpdate(0));

            Assert.That(Vector2.Distance(transforms.GetWorldPosition(player), cursor.Position), Is.LessThan(0.0001f));
            Assert.That(state.GetClickedEntity(cursor, eye), Is.EqualTo(CPlayer));
            Assert.That(state.GetClickableEntities(oldCursor, eye), Does.Not.Contain(CPlayer));
        });
    }
}
