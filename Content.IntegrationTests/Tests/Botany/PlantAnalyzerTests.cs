using System.Globalization;
using System.Linq;
using System.Numerics;
using Content.Client.Botany.UI;
using Content.Client.Chemistry.UI;
using Content.IntegrationTests.Tests.Interaction;
using Content.Shared.Botany;
using Content.Shared.Botany.Components;
using Content.Shared.Botany.Items.Components;
using Content.Shared.Botany.Systems;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Interaction;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.GameObjects;
using Robust.Shared.Localization;
using Robust.Shared.Maths;

namespace Content.IntegrationTests.Tests.Botany;

[TestFixture]
public sealed class PlantAnalyzerTests : InteractionTest
{
    [Test]
    public async Task TrayWindowShowsLocalizedResourcesAndEmptySoil()
    {
        var tray = await SpawnTarget("hydroponicsTray");
        await Client.WaitAssertion(() =>
        {
            var loc = Client.ResolveDependency<ILocalizationManager>();
            var original = loc.DefaultCulture!;
            try
            {
                loc.SetCulture(CultureInfo.GetCultureInfo("ru-RU"));
                using var window = new PlantTrayWindow();
                window.OpenCentered();
                window.Update(ToClient(tray));
                var water = window.FindControl<BotanyMetricControl>("Water");
                var weeds = window.FindControl<BotanyMetricControl>("Weeds");
                var pests = window.FindControl<BotanyMetricControl>("Pests");
                var toxins = window.FindControl<BotanyMetricControl>("Toxins");
                var reagents = window.FindControl<ReagentDisplayControl>("Reagents");
                Assert.That(weeds.FindControl<Label>("Title").Text, Is.EqualTo("Сорняки"));
                Assert.That(pests.FindControl<Label>("Title").Text, Is.EqualTo("Вредители"));
                Assert.That(reagents.GetChild(0), Is.TypeOf<Label>());
                Assert.That(((Label) reagents.GetChild(0)).Text, Is.EqualTo("В лотке нет реагентов."));

                foreach (var size in new[] { new Vector2(710, 430), new Vector2(640, 350), new Vector2(710, 430) })
                {
                    window.SetSize = size;
                    window.Measure(size);
                    window.Arrange(UIBox2.FromDimensions(Vector2.Zero, size));
                    var bar = water.FindControl<ProgressBar>("Progress");
                    Assert.That(bar.Height, Is.Positive.And.LessThanOrEqualTo(6));
                    Assert.That(toxins.Width, Is.GreaterThan(weeds.Width));
                    Assert.That(toxins.GlobalPosition.Y + toxins.Height, Is.LessThanOrEqualTo(reagents.GlobalPosition.Y));
                    Assert.That(reagents.Parent!.Height, Is.GreaterThanOrEqualTo(84));
                    Assert.That(window.FindControl<ScrollContainer>("TrayScroll").HScrollEnabled, Is.EqualTo(size.X < 654));
                }
                window.Close();
            }
            finally
            {
                loc.DefaultCulture = original;
            }
        });
    }

    [Test]
    public async Task SwitchBetweenTraySeedAndProduce()
    {
        var analyzer = await PlaceInHands("PlantAnalyzer", enableToggleable: false);
        var tray = await SpawnTarget("hydroponicsTray");
        await Scan(tray);
        await Client.WaitAssertion(() =>
            Assert.That(UiMan.WindowRoot.Children.OfType<PlantAnalyzerWindow>(), Is.Empty));
        var seeds = NetEntity.Invalid;
        var plant = EntityUid.Invalid;
        var produce = NetEntity.Invalid;
        await Server.WaitAssertion(() =>
        {
            var coords = SEntMan.GetCoordinates(TargetCoords);
            plant = SEntMan.SpawnEntity("AloePlants", coords);
            SEntMan.System<PlantTraySystem>().PlantingPlantInTray(ToServer(tray), plant);
            var holder = SEntMan.GetComponent<PlantHolderComponent>(plant);
            holder.NextUpdate = TimeSpan.MaxValue;
            holder.ImproperHeat = true;
            var gases = SEntMan.System<SharedPlantConsumeExudeGasSystem>();
            gases.MutateRandomConsumeGasses(plant, 0.5f);
            gases.MutateRandomExudeGasses(plant, 0.6f);
            var botany = SEntMan.System<BotanySystem>();
            botany.SpawnProduce(plant, coords, 1);
            var query = SEntMan.EntityQueryEnumerator<ProduceComponent>();
            Assert.That(query.MoveNext(out var fruit, out _), Is.True);
            produce = SEntMan.GetNetEntity(fruit);

            var ambrosia = SEntMan.SpawnEntity("AmbrosiaDeusPlants", coords);
            SEntMan.System<PlantSystem>().AdjustPotency(ambrosia, 35);
            var data = SEntMan.GetComponent<PlantDataComponent>(ambrosia);
            seeds = SEntMan.GetNetEntity(botany.SpawnSeedPacket(data, "AmbrosiaDeusPlants", ambrosia, coords, SPlayer));
        });

        await Scan(tray);
        await Client.WaitAssertion(() =>
        {
            var state = Read();
            Assert.That(state.Growth?.Stage, Is.EqualTo(1));
            Assert.That(state.Warnings, Does.Contain(new AnalyzerWarning("plant-component-improper-heat-warning")));
            Assert.That(state.Consumed.Values.Single(), Is.EqualTo(0.5f));
            Assert.That(state.Exuded.Values.Single(), Is.EqualTo(6f));
            Assert.That(state.Chemicals["Dermaline"].Float(), Is.EqualTo(2));
        });

        await Server.WaitPost(() =>
        {
            var holder = SEntMan.GetComponent<PlantHolderComponent>(plant);
            holder.Age = 15;
            holder.ReadyForHarvest = true;
            SEntMan.Dirty(plant, holder);
        });
        await RunTicks(5);
        await Client.WaitAssertion(() => Assert.That(Read().Growth?.Ready, Is.True));

        await Server.WaitAssertion(() =>
        {
            var uid = ToServer(tray);
            var solutions = SEntMan.System<SharedSolutionContainerSystem>();
            var soil = SEntMan.GetComponent<PlantTrayComponent>(uid).SoilSolutionName;
            Assert.That(solutions.TryGetSolution(uid, soil, out var solution, out _), Is.True);
            Assert.That(solutions.TryAddReagent(solution!.Value, "UnstableMutagen", 1), Is.True);
            SEntMan.System<PlantTraySystem>().UpdateReagents(uid);
        });
        await RunTicks(5);
        await Client.WaitAssertion(() => Assert.That(Read().MutationLevels, Is.EqualTo(new[]
        {
            new AnalyzerMutationLevel("RandomPlantMutations", 1),
        })));

        await Server.WaitAssertion(() =>
        {
            var holder = SEntMan.System<PlantHolderSystem>();
            holder.AdjustsMutationLevel(plant, "RandomPlantMutations", 19);
            holder.AdjustsMutationLevel(plant, "FarmingPlantMutations", 20);
        });
        await RunTicks(5);
        await Client.WaitAssertion(() =>
        {
            var state = Read();
            Assert.That(state.Growth?.MaxLevel, Is.EqualTo(25));
            Assert.That(state.MutationLevels, Is.EquivalentTo(new[]
            {
                new AnalyzerMutationLevel("RandomPlantMutations", 20),
                new AnalyzerMutationLevel("FarmingPlantMutations", 20),
            }));
        });

        await Scan(seeds);
        await Client.WaitAssertion(() =>
        {
            var state = Read();
            Assert.That(state.Growth, Is.Null);
            Assert.That(state.MutationLevels, Is.Empty);
            Assert.That(state.Warnings.Any(warning => warning.Key == "plant-component-improper-heat-warning"), Is.False);
            Assert.That(state.Consumed, Is.Empty);
            Assert.That(state.Exuded, Is.Empty);
            Assert.That(state.Traits?.Potency, Is.EqualTo(45));
            Assert.That(state.Baseline?.Potency, Is.EqualTo(10));
            Assert.That(state.Chemicals, Has.Count.EqualTo(4));
            Assert.That(state.Chemicals["SpaceDrugs"].Float(), Is.EqualTo(3.25f));
        });

        await Scan(produce);
        await Client.WaitAssertion(() =>
        {
            var state = Read();
            Assert.That(state.Growth, Is.Null);
            Assert.That(state.IsProduce, Is.True);
            Assert.That(state.Chemicals, Has.Count.EqualTo(2));
            Assert.That(state.Chemicals["Aloe"].Float(), Is.EqualTo(2));
        });

        await Server.WaitAssertion(() =>
        {
            var fruit = ToServer(produce);
            var solutions = SEntMan.System<SharedSolutionContainerSystem>();
            var name = SEntMan.GetComponent<ProduceComponent>(fruit).TargetSolution;
            Assert.That(solutions.TryGetSolution(fruit, name, out var solution, out _), Is.True);
            Assert.That(solutions.RemoveReagent(solution!.Value, "Aloe", 1), Is.True);
        });
        await RunTicks(5);
        await Client.WaitAssertion(() => Assert.That(Read().Chemicals["Aloe"].Float(), Is.EqualTo(1)));

        var wheat = await SpawnTarget("WheatBushel");
        await Scan(wheat);
        await Client.WaitAssertion(() =>
        {
            var window = UiMan.WindowRoot.Children.OfType<PlantAnalyzerWindow>().Single();
            var variety = window.FindControl<RichTextLabel>("PlantVariety");
            Assert.That(window.FindControl<RichTextLabel>("PlantName").GetMessage(),
                Is.EqualTo(Loc.GetString("ent-WheatBushel")).IgnoreCase);
            Assert.That(variety.Visible, Is.True);
            Assert.That(variety.GetMessage(), Is.EqualTo(Loc.GetString("botany-analyzer-variety",
                ("variety", Loc.GetString("seeds-wheat-name")))));
        });

        var mushroom = await SpawnTarget("FoodSpaceshroom");
        await Scan(mushroom);
        await Client.WaitAssertion(() =>
        {
            var state = Read();
            Assert.That(state.IsProduce, Is.True);
            Assert.That(state.HasComposition, Is.True);
            Assert.That(state.Traits, Is.Null);
            Assert.That(state.Chemicals["Nutriment"].Float(), Is.GreaterThanOrEqualTo(3));
            Assert.That(state.Chemicals.ContainsKey("Aloe"), Is.False);
            var window = UiMan.WindowRoot.Children.OfType<PlantAnalyzerWindow>().Single();
            Assert.That(window.FindControl<RichTextLabel>("PlantName").GetMessage(),
                Is.EqualTo(Loc.GetString("ent-FoodSpaceshroom")).IgnoreCase);
            var variety = window.FindControl<RichTextLabel>("PlantVariety");
            Assert.That(variety.Visible, Is.False);
            Assert.That(variety.GetMessage(), Is.Null.Or.Empty);
        });

        await Server.WaitAssertion(() =>
        {
            var fruit = ToServer(mushroom);
            var solutions = SEntMan.System<SharedSolutionContainerSystem>();
            Assert.That(solutions.TryGetSolution(fruit, "food", out var solution, out _), Is.True);
            Assert.That(solutions.RemoveReagent(solution!.Value, "Vitamin", 2), Is.True);
        });
        await RunTicks(5);
        await Client.WaitAssertion(() => Assert.That(Read().Chemicals.ContainsKey("Vitamin"), Is.False));

        await Server.WaitPost(() => SEntMan.DeleteEntity(ToServer(mushroom)));
        await RunTicks(6);
        await Client.WaitAssertion(() =>
            Assert.That(UiMan.WindowRoot.Children.OfType<PlantAnalyzerWindow>(), Is.Empty));

        async Task Scan(NetEntity target)
        {
            await Server.WaitAssertion(() =>
            {
                var device = ToServer(analyzer);
                var ev = new AfterInteractEvent(SPlayer, device, ToServer(target), SEntMan.GetCoordinates(TargetCoords), true);
                SEntMan.EventBus.RaiseLocalEvent(device, ev);
                Assert.That(ev.Handled, Is.True);
            });
            await RunTicks(36);
        }

        BotanyAnalyzerState Read()
        {
            Assert.That(CUiSys.TryGetUiState<BotanyAnalyzerState>(ToClient(analyzer), PlantAnalyzerUiKey.Key,
                out var state), Is.True);
            Assert.That(UiMan.WindowRoot.Children.OfType<PlantAnalyzerWindow>().Count(), Is.EqualTo(1));
            return state!;
        }
    }
}
