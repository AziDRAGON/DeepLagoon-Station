using System.Linq;
using System.Numerics;
using Content.Client.Actions;
using Content.Shared._CE.ZLevels.Core.Components;
using Content.Shared.Chasm;
using Content.Shared.Inventory;
using Content.Shared.Throwing;
using Robust.Shared.GameObjects;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;

namespace Content.IntegrationTests.Tests.Movement;

public sealed class JumpBootsTest : MovementTest
{
    protected override int Tiles => 7;

    [TestCase(false)]
    [TestCase(true)]
    public async Task JumpClearsChasmFromRest(bool verticalMap)
    {
        var start = Transform.GetWorldPosition(SPlayer);
        await Server.WaitAssertion(() =>
        {
            if (verticalMap)
                SEntMan.EnsureComponent<CEZMapComponent>(MapData.MapUid);

            var coords = SEntMan.GetCoordinates(PlayerCoords);
            var boots = SEntMan.SpawnAtPosition("ClothingShoesBootsJump", coords);
            Assert.That(SEntMan.System<InventorySystem>().TryEquip(SPlayer, boots, "shoes"), Is.True);
            SEntMan.SpawnAtPosition("FloorChasmEntity", coords.Offset(Vector2.UnitX * 2));
            Transform.SetLocalRotation(SPlayer, Vector2.UnitX.ToWorldAngle());
        });
        await RunTicks(10);

        await Client.WaitAssertion(() =>
        {
            var actions = CEntMan.System<ActionsSystem>();
            var jump = actions.GetActions(CPlayer).Single(a =>
                CEntMan.GetComponent<MetaDataComponent>(a.Id).EntityPrototype?.ID == "ActionGravityJump");
            actions.TriggerAction(jump.Id, jump.Comp);
        });

        await RunTicks(7);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<PhysicsComponent>(SPlayer).BodyStatus, Is.EqualTo(BodyStatus.InAir));
            Assert.That(Transform.GetWorldPosition(SPlayer).X - start.X, Is.GreaterThan(1.5f));
        });

        await RunTicks(23);
        var end = Transform.GetWorldPosition(SPlayer);
        Assert.That(end.X - start.X, Is.InRange(3.5f, 4.6f));
        Assert.That(SEntMan.HasComponent<ChasmFallingComponent>(SPlayer), Is.False);
        Assert.That(SEntMan.HasComponent<ThrownItemComponent>(SPlayer), Is.False);
        Assert.That(SEntMan.GetComponent<PhysicsComponent>(SPlayer).BodyStatus, Is.EqualTo(BodyStatus.OnGround));
        Assert.That(CEntMan.System<SharedTransformSystem>().GetWorldPosition(CPlayer).X, Is.EqualTo(end.X).Within(0.05f));
    }
}
