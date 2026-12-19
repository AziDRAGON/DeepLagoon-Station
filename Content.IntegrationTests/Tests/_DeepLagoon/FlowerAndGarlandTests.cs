using System.Linq;
using System.Numerics;
using Content.IntegrationTests.Tests.Interaction;
using Content.Server._DeepLagoon.Construction;
using Content.Shared.Verbs;
using Robust.Client.GameObjects;
using Robust.Shared.GameObjects;
using Robust.Shared.Localization;
using Robust.Shared.Maths;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class FlowerAndGarlandTests : InteractionTest
{
    [TestCase("DLBouquetMixed")]
    [TestCase("DLBouquetSunflower")]
    [TestCase("DLBouquetPoppy")]
    [TestCase("DLBouquetRose")]
    public async Task SixFlowersMakeTheSelectedBouquet(string prototype)
    {
        var at = SEntMan.GetCoordinates(PlayerCoords);
        var flowers = new EntityUid[6];
        for (var i = 0; i < 5; i++)
            flowers[i] = await SpawnEntity(i % 2 == 0 ? "FoodPoppy" : "FoodLily", at);

        await CraftItem(prototype, shouldSucceed: false);
        flowers[5] = await SpawnEntity("FoodLily", at);
        await CraftItem(prototype);
        await FindEntity(prototype);
        await Server.WaitAssertion(() => Assert.That(flowers.All(f => SEntMan.Deleted(f)), Is.True));
    }

    [TestCase("DLGarlandMulticolor")]
    [TestCase("DLGarlandYellow")]
    public async Task GarlandRecipe(string prototype)
    {
        var at = SEntMan.GetCoordinates(PlayerCoords);
        await SpawnEntity((Cable, 3), at);
        await CraftItem(prototype, shouldSucceed: false);
        var bulb = await SpawnEntity("LightBulb", at);
        await CraftItem(prototype);
        await FindEntity(prototype);
        await Server.WaitAssertion(() => Assert.That(SEntMan.Deleted(bulb), Is.True));
        await AssertEntityLookup();
    }

    [TestCase("DLGarlandMulticolor")]
    [TestCase("DLGarlandYellow")]
    public async Task HangToggleTakeDownAndLoseSupport(string prototype)
    {
        var wall = await SpawnTarget("WallSolid");
        var net = await PlaceInHands(prototype, enableToggleable: false);
        var item = SEntMan.GetEntity(net);
        var wallUid = SEntMan.GetEntity(wall);
        var xform = SEntMan.GetComponent<TransformComponent>(item);
        var light = SEntMan.GetComponent<Robust.Server.GameObjects.PointLightComponent>(item);
        var color = light.Color;
        Assert.That(color, Is.Not.EqualTo(Color.White));
        Assert.That(light.Enabled, Is.True);

        await UseInHand();
        await RunTicks(5);
        Assert.That(light.Enabled, Is.False);
        await Interact();
        Assert.That(Hands.ActiveHandEntity, Is.Null);
        Assert.That(xform.Anchored, Is.True);
        Assert.That(SEntMan.GetComponent<WallAttachmentComponent>(item).Support, Is.EqualTo(wallUid));
        Assert.That(light.Offset, Is.Not.EqualTo(Vector2.Zero));

        async Task CheckState(bool enabled)
        {
            await RunTicks(10);
            Assert.That(light.Enabled, Is.EqualTo(enabled));
            Assert.That(light.Color, Is.EqualTo(color));
            Assert.That(xform.Anchored, Is.True);
            await Client.WaitAssertion(() =>
            {
                var sprite = CEntMan.GetComponent<SpriteComponent>(CEntMan.GetEntity(net));
                var layer = sprite[sprite.LayerMapGet("lights")];
                if (prototype == "DLGarlandYellow")
                    Assert.That(layer.Color, Is.EqualTo(enabled ? Color.White : Color.FromHex("#666666")));
                else
                    Assert.That(layer.RsiState.Name, Is.EqualTo(enabled ? "on" : "off"));
            });
        }

        await CheckState(false);
        await Interact(net, TargetCoords);
        await CheckState(true);
        await Interact(net, TargetCoords);
        await CheckState(false);

        await Server.WaitAssertion(() =>
        {
            var verbs = SEntMan.System<SharedVerbSystem>();
            var remove = verbs.GetLocalVerbs(item, SPlayer, typeof(Verb))
                .Single(v => v.Text == Loc.GetString("dl-garland-remove"));
            verbs.ExecuteVerb(remove, SPlayer, item);
            Assert.That(Hands.ActiveHandEntity, Is.EqualTo(item));
            Assert.That(light.Offset, Is.EqualTo(Vector2.Zero));
            Assert.That(xform.Anchored, Is.False);
        });

        await Interact();
        Assert.That(xform.Anchored, Is.True);
        await Server.WaitPost(() => SEntMan.DeleteEntity(wallUid));
        await RunTicks(5);
        Assert.That(SEntMan.EntityExists(item), Is.True);
        Assert.That(xform.Anchored, Is.False);
        Assert.That(light.Offset, Is.EqualTo(Vector2.Zero));
    }
}
