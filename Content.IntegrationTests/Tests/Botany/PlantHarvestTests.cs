using System.Linq;
using Content.Client.Botany;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.Botany.Components;
using Content.Shared.Botany.Events;
using Content.Shared.Botany.Items.Components;
using Content.Shared.Botany.Systems;
using Content.Shared.Botany.Traits.Components;
using Content.Shared.Tools.Components;
using Content.Shared.Tools.Systems;
using Content.Shared.Interaction;
using Content.IntegrationTests.Tests.Interaction;
using Robust.Shared.GameObjects;
using Robust.Shared.Input;
using Robust.Client.GameObjects;

namespace Content.IntegrationTests.Tests.Botany;

[TestFixture]
public sealed class PlantHarvestTests
{
    [Test]
    public async Task TrayHarvestPreservesShovelInteraction()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var user = entities.SpawnEntity("MobHuman", map.GridCoords);
            var tray = entities.SpawnEntity("hydroponicsTray", map.GridCoords);
            var plant = entities.SpawnEntity("TomatoPlants", map.GridCoords);
            entities.System<PlantTraySystem>().PlantingPlantInTray(tray, plant);
            entities.AddComponent<PlantTraitLigneousComponent>(plant);
            var holder = entities.GetComponent<PlantHolderComponent>(plant);
            holder.ReadyForHarvest = true;

            var shovel = entities.SpawnEntity("NFShovel", map.GridCoords);
            var tools = entities.System<SharedToolSystem>();
            var modes = entities.GetComponent<MultipleToolComponent>(shovel).Entries;
            for (var i = 0; i < modes.Length && !tools.HasQuality(shovel, "Sawing"); i++)
                tools.CycleMultipleTool(shovel);
            Assert.That(tools.HasQuality(shovel, "Sawing"), Is.True);

            var interaction = entities.System<SharedInteractionSystem>();
            var hatchet = entities.SpawnEntity("HydroponicsToolHatchet", map.GridCoords);
            interaction.InteractUsing(user, hatchet, tray, map.GridCoords);
            interaction.InteractUsing(user, hatchet, tray, map.GridCoords);
            Assert.That(entities.EntityQuery<ProduceComponent>().Count(), Is.EqualTo(2));
            Assert.That(entities.IsQueuedForDeletion(plant), Is.False);
            Assert.That(holder.ReadyForHarvest, Is.False);

            holder.ReadyForHarvest = true;
            interaction.InteractUsing(user, shovel, tray, map.GridCoords);
            Assert.That(entities.IsQueuedForDeletion(plant), Is.True);
            interaction.InteractUsing(user, hatchet, tray, map.GridCoords);
            Assert.That(entities.EntityQuery<ProduceComponent>().Count(), Is.EqualTo(2));
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("AmbrosiaVulgarisPlants")]
    [TestCase("AmbrosiaDeusPlants")]
    public async Task AmbrosiaHarvestContainsDesoxyephedrine(string prototype)
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var plant = entities.SpawnEntity(prototype, map.GridCoords);
            entities.System<BotanySystem>().SpawnProduce(plant, map.GridCoords, 1);
            var produce = entities.EntityQuery<ProduceComponent>().Single(item => item.PlantProtoId?.Id == prototype);
            Assert.That(entities.System<SharedSolutionContainerSystem>().TryGetSolution(produce.Owner, produce.TargetSolution, out _, out var solution), Is.True);
            Assert.That(solution!.GetReagentQuantity(new ReagentId("Desoxyephedrine", null)).Float(), Is.EqualTo(2f));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task HarvestSpawnsProduceAndStartsNextProductionCycle()
    {
        await using var pair = await PoolManager.GetServerClient();
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var tray = entities.SpawnEntity("hydroponicsTray", map.GridCoords);
            var plant = entities.SpawnEntity("TomatoPlants", map.GridCoords);
            var user = entities.SpawnEntity(null, map.GridCoords);
            entities.System<PlantTraySystem>().PlantingPlantInTray(tray, plant);
            var holder = entities.GetComponent<PlantHolderComponent>(plant);
            var data = entities.GetComponent<PlantComponent>(plant);
            var harvest = entities.System<PlantHarvestSystem>();
            holder.Age = 20;
            holder.ReadyForHarvest = true;

            var interact = new InteractHandEvent(user, plant);
            entities.EventBus.RaiseLocalEvent(plant, interact);

            Assert.That(interact.Handled, Is.True);
            Assert.That(holder.ReadyForHarvest, Is.False);
            Assert.That(holder.LastHarvest, Is.EqualTo(holder.Age));
            var produce = entities.EntityQuery<ProduceComponent>().ToArray();
            Assert.That(produce, Has.Length.EqualTo(data.Yield));
            foreach (var item in produce)
            {
                var prototype = item.PlantProtoId;
                Assert.That(prototype.ToString(), Is.EqualTo("TomatoPlants"));
                Assert.That(item.PlantData, Is.Not.Null);
                Assert.That(entities.GetComponent<PlantComponent>(item.PlantData!.Value).Potency, Is.EqualTo(data.Potency));
                Assert.That(entities.System<SharedSolutionContainerSystem>().TryGetSolution(item.Owner, item.TargetSolution, out _, out var solution), Is.True);
                Assert.That(solution!.Volume.Float(), Is.GreaterThan(0));
            }

            Assert.That(harvest.TryHandleHarvest(plant, user), Is.False);
            Assert.That(entities.EntityQuery<ProduceComponent>().Count(), Is.EqualTo(data.Yield));

            holder.Age += (int) data.Production + 1;
            var grow = new PlantGrowEvent(tray);
            entities.EventBus.RaiseLocalEvent(plant, ref grow);
            Assert.That(holder.ReadyForHarvest, Is.True);
            Assert.That(harvest.TryHandleHarvest(plant, user), Is.True);
            Assert.That(holder.ReadyForHarvest, Is.False);
            Assert.That(entities.EntityQuery<ProduceComponent>().Count(), Is.EqualTo(data.Yield * 2));
        });
        await pair.CleanReturnAsync();
    }
}

[TestFixture]
public sealed class PlantHarvestInteractionTests : InteractionTest
{
    [Test]
    public async Task ClientClickHarvestsPlantAndUpdatesItsState()
    {
        await SpawnTarget("TomatoPlants");
        await Server.WaitPost(() =>
        {
            var plant = STarget!.Value;
            var tray = SEntMan.SpawnEntity("hydroponicsTray", SEntMan.GetCoordinates(TargetCoords));
            SEntMan.System<PlantTraySystem>().PlantingPlantInTray(tray, plant);
            var holder = SEntMan.GetComponent<PlantHolderComponent>(plant);
            holder.Age = 20;
            holder.ReadyForHarvest = true;
            holder.NextUpdate = TimeSpan.MaxValue;
            SEntMan.Dirty(plant, holder);
        });
        await RunTicks(5);
        await Client.WaitAssertion(() =>
        {
            var sprite = CEntMan.GetComponent<SpriteComponent>(CTarget!.Value);
            Assert.That(sprite[sprite.LayerMapGet(PlantLayers.Plant)].RsiState.Name, Is.EqualTo("harvest"));
        });
        await PressKey(EngineKeyFunctions.Use);
        await RunTicks(5);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<PlantHolderComponent>(STarget!.Value).ReadyForHarvest, Is.False);
            Assert.That(SEntMan.EntityQuery<ProduceComponent>().Count(), Is.EqualTo(2));
        });
        await Client.WaitAssertion(() =>
        {
            Assert.That(CEntMan.GetComponent<PlantHolderComponent>(CTarget!.Value).ReadyForHarvest, Is.False);
            Assert.That(CEntMan.EntityQuery<ProduceComponent>().Count(), Is.EqualTo(2));
            var sprite = CEntMan.GetComponent<SpriteComponent>(CTarget.Value);
            Assert.That(sprite[sprite.LayerMapGet(PlantLayers.Plant)].RsiState.Name, Is.EqualTo("stage-6"));
        });
    }

    [TestCase("HydroponicsToolScythe", false, true)]
    [TestCase("HydroponicsToolScythe", true, false)]
    [TestCase("HydroponicsToolHatchet", true, true)]
    [TestCase(null, true, false)]
    [TestCase("KitchenKnife", true, false)]
    [TestCase("Saw", true, true)]
    public async Task HarvestWithTool(string tool, bool woody, bool canHarvest)
    {
        await SpawnTarget("TomatoPlants");
        await Server.WaitPost(() =>
        {
            var plant = STarget!.Value;
            var tray = SEntMan.SpawnEntity("hydroponicsTray", SEntMan.GetCoordinates(TargetCoords));
            SEntMan.System<PlantTraySystem>().PlantingPlantInTray(tray, plant);
            if (woody)
                SEntMan.AddComponent<PlantTraitLigneousComponent>(plant);

            var holder = SEntMan.GetComponent<PlantHolderComponent>(plant);
            holder.Age = 20;
            holder.ReadyForHarvest = true;
            holder.NextUpdate = TimeSpan.MaxValue;
            SEntMan.Dirty(plant, holder);
        });
        if (tool != null)
            await PlaceInHands(tool);
        await RunTicks(5);
        await PressKey(EngineKeyFunctions.Use);
        await RunTicks(5);
        await Server.WaitAssertion(() =>
        {
            Assert.That(SEntMan.GetComponent<PlantHolderComponent>(STarget!.Value).ReadyForHarvest, Is.EqualTo(!canHarvest));
            Assert.That(SEntMan.EntityQuery<ProduceComponent>().Count(), Is.EqualTo(canHarvest ? 2 : 0));
        });
        await Client.WaitAssertion(() =>
        {
            Assert.That(CEntMan.GetComponent<PlantHolderComponent>(CTarget!.Value).ReadyForHarvest, Is.EqualTo(!canHarvest));
            Assert.That(CEntMan.EntityQuery<ProduceComponent>().Count(), Is.EqualTo(canHarvest ? 2 : 0));
            var popups = CEntMan.System<Content.Client.Popups.PopupSystem>().CursorLabels;
            Assert.That(popups.Sum(label => label.Repeats), Is.EqualTo(canHarvest || tool == null ? 1 : 0));
        });
    }
}
