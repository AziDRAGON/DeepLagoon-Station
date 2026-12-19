using System.Linq;
using System.Numerics;
using Content.IntegrationTests.Tests.Interaction;
using Content.Shared.Construction.Prototypes;
using Content.Shared.Construction.Steps;
using Content.Shared.Tag;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests.Construction.Interaction;

public sealed class CorpsmanGlassesTests : InteractionTest
{
    private const string Recipe = "ClothingEyesGlassesCorpsman";
    private const string Sunglasses = "ClothingEyesGlassesSunglasses";
    private const string MedSec = "ClothingEyesHudMedSec";

    [Test]
    public async Task MenuAndIngredients()
    {
        var recipe = Client.ResolveDependency<IPrototypeManager>().Index<ConstructionPrototype>(Recipe);
        Assert.That(recipe.Hide, Is.False);
        Assert.That(recipe.EntityWhitelist, Is.Null);
        Assert.That(recipe.Category, Is.EqualTo("construction-category-clothing"));
        await Client.WaitPost(() => { CConSys.GetGuide(recipe); });
        await RunTicks(10);
        await Client.WaitPost(() => Assert.That(CConSys.GetGuide(recipe), Is.Not.Null));

        var graph = ProtoMan.Index<ConstructionGraphPrototype>(recipe.Graph);
        var steps = graph.Nodes[recipe.StartNode].GetEdge(recipe.TargetNode)!.Steps;
        Assert.That(steps.Select(step => step.DoAfter), Is.EqualTo(new[] { 5f, 5f, 5f }));
        var visor = (TagConstructionGraphStep) steps[1];
        var coords = SEntMan.GetCoordinates(TargetCoords);
        var combined = await SpawnEntity(MedSec, coords);
        var medical = await SpawnEntity("ClothingEyesHudMedical", coords);
        var security = await SpawnEntity("ClothingEyesHudSecurity", coords);
        var omni = await SpawnEntity("ClothingEyesHudOmni", coords);
        await Server.WaitPost(() =>
        {
            Assert.That(visor.EntityValid(medical, SEntMan, Factory), Is.False);
            Assert.That(visor.EntityValid(security, SEntMan, Factory), Is.False);
            Assert.That(visor.EntityValid(omni, SEntMan, Factory), Is.False);
            Assert.That(visor.EntityValid(combined, SEntMan, Factory), Is.True);
            Assert.That(ProtoMan.HasIndex<TagPrototype>("HudMedicalSecurity"), Is.True);
            Assert.That(SEntMan.System<TagSystem>().HasTag(combined, "PetWearable"), Is.True);
        });
    }

    [TestCase("ClothingEyesHudMedical", Sunglasses, 5)]
    [TestCase("ClothingEyesHudSecurity", Sunglasses, 5)]
    [TestCase(MedSec, "ClothingEyesGlassesCheapSunglasses", 5)]
    [TestCase(MedSec, Sunglasses, 4)]
    public async Task RejectInvalidInputs(string visor, string glasses, int amount)
    {
        var coords = SEntMan.GetCoordinates(TargetCoords);
        await SpawnEntity(visor, coords);
        await SpawnEntity((Cable, amount), coords);
        await SpawnEntity(glasses, coords);
        await RunTicks(5);
        await CraftItem(Recipe, shouldSucceed: false);
        await AssertEntityLookup(visor, glasses, (Cable, amount));
        Assert.That(await FindEntity(Recipe, shouldSucceed: false), Is.EqualTo(default(EntityUid)));
    }

    [Test]
    public async Task OutOfReach()
    {
        var coords = SEntMan.GetCoordinates(PlayerCoords);
        await SpawnEntity(Sunglasses, coords);
        await SpawnEntity(MedSec, coords.Offset(new Vector2(4, 0)));
        await SpawnEntity((Cable, 5), coords);
        await RunTicks(5);
        await CraftItem(Recipe, shouldSucceed: false);
        await AssertEntityLookup(Sunglasses, MedSec, (Cable, 5));
        Assert.That(await FindEntity(Recipe, shouldSucceed: false), Is.EqualTo(default(EntityUid)));
    }

    [Test]
    public async Task CraftOnceWithSpareCable()
    {
        var coords = SEntMan.GetCoordinates(TargetCoords);
        await SpawnEntity(Sunglasses, coords);
        await SpawnEntity(MedSec, coords);
        await SpawnEntity((Cable, 7), coords);
        await RunTicks(5);
        await CraftItem(Recipe);
        await Drop();
        await AssertEntityLookup(Recipe, (Cable, 2));
    }

    [Test]
    public async Task CancelAndRetry()
    {
        await CraftItem(Recipe, shouldSucceed: false);
        var coords = SEntMan.GetCoordinates(TargetCoords);
        await SpawnEntity((Cable, 5), coords);
        var visor = await SpawnEntity(MedSec, coords);
        var glasses = await SpawnEntity(Sunglasses, coords);
        await RunTicks(5);

        await Client.WaitPost(() => CConSys.TryStartItemConstruction(Recipe));
        await RunTicks(10);
        Assert.That(ActiveDoAfters.Count(), Is.EqualTo(1));
        await CancelDoAfters();
        await AssertEntityLookup(MedSec, Sunglasses, (Cable, 5));
        Assert.That(await FindEntity(Recipe, shouldSucceed: false), Is.EqualTo(default(EntityUid)));

        await CraftItem(Recipe);
        Assert.That(SEntMan.Deleted(visor), Is.True);
        Assert.That(SEntMan.Deleted(glasses), Is.True);
        await CraftItem(Recipe, shouldSucceed: false);
        await Drop();
        await AssertEntityLookup(Recipe);
    }
}
