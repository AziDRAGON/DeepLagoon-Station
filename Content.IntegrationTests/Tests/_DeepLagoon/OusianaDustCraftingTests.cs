using Content.IntegrationTests.Tests.Interaction;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.FixedPoint;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class OusianaDustCraftingTests : InteractionTest
{
    [Test]
    public async Task CraftDustWithAnIntactBowl()
    {
        const string recipe = "FoodOusianaDustBowl";
        var at = SEntMan.GetCoordinates(PlayerCoords);
        await SpawnEntity("MaterialBluespace1", at);
        await SpawnEntity("MaterialNormality1", at);
        await SpawnEntity("FoodBowlBigTrash", at);
        await CraftItem(recipe, shouldSucceed: false);

        var bowl = await SpawnEntity("FoodBowlBig", at);
        await CraftItem(recipe);
        var result = await FindEntity(recipe);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.Deleted(bowl), Is.True);
            var solutions = SEntMan.System<SharedSolutionContainerSystem>();
            Assert.That(solutions.TryGetSolution(result, "food", out _, out var food), Is.True);
            Assert.That(food!.GetTotalPrototypeQuantity("OusianaDust"), Is.EqualTo(FixedPoint2.New(5)));
        });
    }
}
