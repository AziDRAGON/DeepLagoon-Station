using System.Linq;
using System.Numerics;
using Content.IntegrationTests.Tests.Interaction;
using Content.Server.Bed.Components;
using Content.Server.Lathe;
using Content.Server.Power.Components;
using Content.Shared.Actions;
using Content.Shared.Bed.Sleep;
using Content.Shared.Buckle;
using Content.Shared.Interaction;
using Content.Shared.Lathe;
using Content.Shared.Materials;
using Robust.Shared.GameObjects;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class BedCraftingTests : InteractionTest
{
    [TestCase("Bed", "BedsheetWhite", 2)]
    [TestCase("DoubleBed", "DoubleBedsheetWhite", 4)]
    public async Task PlayerCanBuildBedAndPlaceSheet(string bed, string sheet, int materialCount)
    {
        await StartConstruction(bed);
        await InteractUsing(Steel, materialCount);
        await InteractUsing("Cloth", materialCount);
        AssertPrototype(bed);

        var heldSheet = await PlaceInHands(sheet);
        await Interact();
        await Server.WaitAssertion(() =>
        {
            var bedTransform = SEntMan.GetComponent<TransformComponent>(STarget!.Value);
            var sheetTransform = SEntMan.GetComponent<TransformComponent>(SEntMan.GetEntity(heldSheet));
            Assert.That(bedTransform.Anchored, Is.True);
            Assert.That(Hands.ActiveHandEntity, Is.Null);
            Assert.That(sheetTransform.Coordinates, Is.EqualTo(bedTransform.Coordinates));
        });
    }

    [Test]
    public async Task UniformPrinterOffersAndPrintsBothSizes()
    {
        await SpawnTarget("UniformPrinter");
        var printer = STarget!.Value;
        var materials = SEntMan.System<SharedMaterialStorageSystem>();
        await Server.WaitPost(() =>
        {
            var power = SEntMan.GetComponent<ApcPowerReceiverComponent>(printer);
            power.NeedsPower = false;
            power.Powered = true;
            SEntMan.System<LatheSystem>().SetLatheMultipliers(printer, time: 0f);
        });

        await InteractUsing("Cloth", 45);
        await Server.WaitAssertion(() =>
            Assert.That(materials.GetMaterialAmount(printer, "Cloth"), Is.EqualTo(4500)));
        await Activate();
        await RunTicks(10);

        string[] colors = ["Black", "Blue", "Brown", "Green", "Grey", "Orange", "Purple", "Red", "White", "Yellow"];
        var recipes = colors.SelectMany(color => new[] { "Bedsheet" + color, "DoubleBedsheet" + color }).ToArray();
        await Client.WaitAssertion(() =>
        {
            Assert.That(CUiSys.TryGetUiState<LatheUpdateState>(CTarget!.Value, LatheUiKey.Key, out var state), Is.True);
            Assert.That(state!.Recipes.Select(id => id.Id), Is.SupersetOf(recipes));
        });

        foreach (var recipe in recipes)
            await SendBui(LatheUiKey.Key, new LatheQueueRecipeMessage(recipe, 1));

        await Server.WaitAssertion(() =>
        {
            var printed = SEntMan.EntityQuery<MetaDataComponent>().Select(meta => meta.EntityPrototype?.ID);
            Assert.That(printed, Is.SupersetOf(recipes));
            Assert.That(materials.GetMaterialAmount(printer, "Cloth"), Is.Zero);
        });
    }

    [Test]
    public async Task DoubleBedKeepsTheTwoOccupantsIndependent()
    {
        await SpawnTarget("DoubleBed");
        var bed = STarget!.Value;
        EntityUid first = default, second = default, third = default;
        Vector2 firstSlot = default, secondSlot = default;
        var buckle = SEntMan.System<SharedBuckleSystem>();
        var actions = SEntMan.System<SharedActionsSystem>();

        await Server.WaitAssertion(() =>
        {
            var besideBed = SEntMan.GetCoordinates(PlayerCoords);
            first = SEntMan.SpawnAtPosition("MobHuman", besideBed);
            second = SEntMan.SpawnAtPosition("MobHuman", besideBed);
            third = SEntMan.SpawnAtPosition("MobHuman", besideBed);

            SEntMan.EventBus.RaiseLocalEvent(bed, new InteractHandEvent(first, bed));
            SEntMan.EventBus.RaiseLocalEvent(bed, new InteractHandEvent(second, bed));
            SEntMan.EventBus.RaiseLocalEvent(bed, new InteractHandEvent(third, bed));

            Assert.That(buckle.IsBuckled(first), Is.True);
            Assert.That(buckle.IsBuckled(second), Is.True);
            Assert.That(buckle.IsBuckled(third), Is.False);
            firstSlot = SEntMan.GetComponent<TransformComponent>(first).LocalPosition;
            secondSlot = SEntMan.GetComponent<TransformComponent>(second).LocalPosition;
            Assert.That(firstSlot, Is.Not.EqualTo(secondSlot));
            Assert.That(HasBedSleepAction(first), Is.True);
            Assert.That(HasBedSleepAction(second), Is.True);
        });

        await RunSeconds(0.5f);
        await Server.WaitAssertion(() =>
        {
            SEntMan.EventBus.RaiseLocalEvent(bed, new InteractHandEvent(first, bed));
            Assert.That(buckle.IsBuckled(first), Is.False);
            Assert.That(HasBedSleepAction(first), Is.False);
            Assert.That(buckle.IsBuckled(second), Is.True);
            Assert.That(HasBedSleepAction(second), Is.True);
            Assert.That(SEntMan.HasComponent<HealOnBuckleHealingComponent>(bed), Is.True);

            SEntMan.EventBus.RaiseLocalEvent(bed, new InteractHandEvent(third, bed));
            Assert.That(buckle.IsBuckled(third), Is.True);
            Assert.That(SEntMan.GetComponent<TransformComponent>(third).LocalPosition, Is.EqualTo(firstSlot));
            Assert.That(SEntMan.GetComponent<TransformComponent>(second).LocalPosition, Is.EqualTo(secondSlot));
        });

        await Delete(bed);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.EntityExists(second), Is.True);
            Assert.That(SEntMan.EntityExists(third), Is.True);
            Assert.That(buckle.IsBuckled(second), Is.False);
            Assert.That(buckle.IsBuckled(third), Is.False);
        });

        bool HasBedSleepAction(EntityUid occupant) => actions.GetActions(occupant)
            .Any(action => SEntMan.GetComponent<MetaDataComponent>(action.Id).EntityPrototype?.ID == SleepingSystem.SleepActionId.Id);
    }
}
