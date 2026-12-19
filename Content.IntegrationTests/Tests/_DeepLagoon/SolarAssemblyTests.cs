using System.Linq;
using Content.IntegrationTests.Tests.Interaction;
using Content.Shared.Stacks;
using Robust.Shared.GameObjects;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class SolarAssemblyTests : InteractionTest
{
    [TestCase("SheetPGlass", "SolarPanelPlasma")]
    [TestCase("SheetUGlass", "SolarPanelUranium")]
    [TestCase("SheetGlass", "SolarPanel")]
    public async Task GlassSelectsOnePanel(string glass, string panel)
    {
        // Bare plating also accepts glass as a floor tile.
        await SetTile(Floor, grid: MapData.Grid);
        await SpawnTarget("SolarAssembly");
        AssertAnchored();
        await InteractUsing((glass, 1));
        AssertPrototype("SolarAssembly");
        Assert.That(SEntMan.GetComponent<StackComponent>(Hands.ActiveHandEntity!.Value).Count, Is.EqualTo(1));

        var stack = ToServer(await PlaceInHands(glass, 4));
        await Interact();
        AssertPrototype(panel);
        AssertAnchored();
        Assert.That(SEntMan.GetComponent<StackComponent>(stack).Count, Is.EqualTo(2));

        var built = Target;
        await Interact();
        Assert.That(Target, Is.EqualTo(built));
        Assert.That(SEntMan.GetComponent<StackComponent>(stack).Count, Is.EqualTo(2));
        await Server.WaitAssertion(() => Assert.That(SEntMan.EntityQuery<MetaDataComponent>()
            .Count(m => m.EntityPrototype?.ID is "SolarPanelPlasma" or "SolarPanelUranium" or "SolarPanel"), Is.EqualTo(1)));
    }

    [Test]
    public async Task TrackerStartsWithElectronics()
    {
        await SpawnTarget("SolarAssembly");
        await InteractUsing("SolarTrackerElectronics");
        await InteractUsing(("SheetGlass", 2));
        AssertPrototype("SolarTracker");
        Assert.That(Hands.ActiveHandEntity, Is.Null);
    }

    [Test]
    public async Task InvalidMaterialAndLooseFrameKeepTheSheets()
    {
        await SetTile(Floor, grid: MapData.Grid);
        await SpawnTarget("SolarAssembly");
        await InteractUsing(("SheetRGlass", 2));
        AssertPrototype("SolarAssembly");
        Assert.That(SEntMan.GetComponent<StackComponent>(Hands.ActiveHandEntity!.Value).Count, Is.EqualTo(2));
        await InteractUsing("Wrench");
        AssertAnchored(false);
        await InteractUsing(("SheetPGlass", 2));
        AssertPrototype("SolarAssembly");
        Assert.That(SEntMan.GetComponent<StackComponent>(Hands.ActiveHandEntity!.Value).Count, Is.EqualTo(2));
    }
}
