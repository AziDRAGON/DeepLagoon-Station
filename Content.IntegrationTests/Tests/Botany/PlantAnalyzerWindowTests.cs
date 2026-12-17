using System.Globalization;
using System.Linq;
using System.Numerics;
using Content.Client.Botany.UI;
using Content.Client.Chemistry.UI;
using Content.Shared.Botany;
using Content.Shared.Botany.Components;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.FixedPoint;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.GameObjects;
using Robust.Shared.Localization;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests.Botany;

[TestFixture]
public sealed class PlantAnalyzerWindowTests
{
    [Test]
    public async Task SpecimenNameWrapsAndDoesNotRepeatTheVariety()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { InLobby = true });
        await pair.Client.WaitAssertion(() =>
        {
            var entities = pair.Client.EntMan;
            var sample = entities.SpawnEntity(null, Robust.Shared.Map.MapCoordinates.Nullspace);
            try
            {
                var metadata = entities.System<MetaDataSystem>();
                using var window = new PlantAnalyzerWindow();
                window.OpenCentered();
                var state = new BotanyAnalyzerState { Target = entities.GetNetEntity(sample), Name = "seeds-wheat-name" };
                var variety = window.FindControl<RichTextLabel>("PlantVariety");
                var name = window.FindControl<RichTextLabel>("PlantName");
                metadata.SetEntityName(sample, Loc.GetString(state.Name).ToUpperInvariant());
                window.Update(state);
                Assert.That(variety.Visible, Is.False);

                var longName = string.Join(" ", Enumerable.Repeat("Пшеница", 10));
                metadata.SetEntityName(sample, longName);
                window.Update(state);
                var size = new Vector2(740, 460);
                window.SetSize = size;
                window.Measure(size);
                window.Arrange(UIBox2.FromDimensions(Vector2.Zero, size));
                Assert.That(name.GetMessage(), Is.EqualTo(longName));
                Assert.That(variety.Visible, Is.True);
                Assert.That(name.Width, Is.LessThanOrEqualTo(248));
                Assert.That(name.Height, Is.GreaterThan(variety.Height));
                Assert.That(name.GlobalPosition.Y + name.Height, Is.LessThanOrEqualTo(variety.GlobalPosition.Y));
                window.Close();
            }
            finally
            {
                entities.DeleteEntity(sample);
            }
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ReagentViewportHasRoomForRowsWithManyMutations()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { InLobby = true });
        await pair.Client.WaitAssertion(() =>
        {
            const int reagentCount = 128;
            var reagents = pair.Client.ResolveDependency<IPrototypeManager>().EnumeratePrototypes<ReagentPrototype>()
                .Take(reagentCount)
                .ToDictionary(x => x.ID, _ => (FixedPoint2) 1);
            using var window = new PlantAnalyzerWindow();
            window.OpenCentered();
            window.Update(new BotanyAnalyzerState
            {
                Target = NetEntity.Invalid,
                Name = "seeds-ambrosiadeus-name",
                Traits = new AnalyzerTraits(108, 6, 68, 4, 11, 45),
                Baseline = new AnalyzerTraits(100, 3, 25, 10, 3, 10),
                Harvest = HarvestType.SelfHarvest,
                HasComposition = true,
                Chemicals = reagents,
                Candidates = Enumerable.Repeat("seeds-aloe-name", 64).ToList(),
            });
            var size = new Vector2(750, 500);
            window.Measure(size);
            window.Arrange(UIBox2.FromDimensions(Vector2.Zero, size));

            var chemicals = window.FindControl<ReagentDisplayControl>("Chemicals");
            Assert.That(chemicals.ChildCount, Is.EqualTo(reagentCount));
            Assert.That(chemicals.Parent, Is.TypeOf<ScrollContainer>());
            Assert.That(chemicals.Parent!.Size.Y, Is.GreaterThanOrEqualTo(chemicals.GetChild(0).Size.Y));
            Assert.That(chemicals.GetChild(0).Size.Y, Is.Positive);
            Assert.That(window.FindControl<Label>("PotencyDelta").Text, Is.EqualTo("(+35)"));
            Assert.That(window.FindControl<Label>("Age").Text, Is.EqualTo("—"));
            Assert.That(window.FindControl<BoxContainer>("Mutations").ChildCount, Is.EqualTo(64));

            window.Update(new BotanyAnalyzerState());
            Assert.That(chemicals.ChildCount, Is.EqualTo(1));
            Assert.That(window.FindControl<Label>("Potency").Text, Is.EqualTo("—"));
            Assert.That(window.FindControl<Label>("PotencyDelta").Text, Is.Empty);
            Assert.That(window.FindControl<BoxContainer>("Mutations").ChildCount, Is.EqualTo(1));
            window.Close();
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ReadingsStayInTheirColumnsWhenHeightChanges()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { InLobby = true });
        await pair.Client.WaitAssertion(() =>
        {
            var loc = pair.Client.ResolveDependency<ILocalizationManager>();
            var originalCulture = loc.DefaultCulture!;
            try
            {
                loc.SetCulture(CultureInfo.GetCultureInfo("ru-RU"));
                using var window = new PlantAnalyzerWindow();
                window.OpenCentered();
                window.Update(new BotanyAnalyzerState
                {
                    Name = "seeds-extradimensionalorange-name",
                    Traits = new AnalyzerTraits(100, 6, 25, 10, 3, 25),
                    Baseline = new AnalyzerTraits(100, 3, 25, 10, 3, 10),
                    Growth = new AnalyzerGrowth(100, 15, 6, 6, 13, true, false, 25, 1, 3),
                    HasComposition = true,
                    Chemicals =
                    {
                        ["Nutriment"] = 2,
                        ["Bicaridine"] = 2,
                        ["Kelotane"] = 2,
                        ["Desoxyephedrine"] = 3,
                        ["Vitamin"] = 1.4f,
                    },
                    Candidates = ["seeds-extradimensionalorange-name", "seeds-lemon-name", "seeds-lime-name"],
                });

                var chemicals = window.FindControl<ReagentDisplayControl>("Chemicals");
                var name = window.FindControl<RichTextLabel>("PlantName");
                var delta = window.FindControl<Label>("PotencyDelta");
                var mutations = window.FindControl<BoxContainer>("Mutations");
                Assert.That(chemicals.ChildCount, Is.EqualTo(5));
                Assert.That(mutations.ChildCount, Is.EqualTo(3));
                Assert.That(name.GetMessage(), Does.Contain("Внепространственный апельсин"));
                var rule = window.FindControl<PanelContainer>("MutationRule");
                Assert.That(rule.Visible, Is.True);
                var vitamin = chemicals.GetChild(4);
                var labels = vitamin.GetChild(0).Children.OfType<Label>().Select(label => label.Text);
                Assert.That(labels, Is.EqualTo(new[] { "1,4", "ед." }));
                // Base panel tints used to turn the custom blue backgrounds almost black.
                Assert.That(vitamin.ActualModulateSelf, Is.EqualTo(Color.White));
                Assert.That(chemicals.GetChild(3).ActualModulateSelf, Is.EqualTo(Color.White));
                var health = window.FindControl<BotanyMetricControl>("Health");
                Assert.That(health.FindControl<PanelContainer>("Surface").ActualModulateSelf, Is.EqualTo(Color.White));

                // 1366x768 at 150% UI scale leaves about 514 logical pixels of height.
                foreach (var height in new[] { 610, 513, 610 })
                {
                    var size = new Vector2(796, height);
                    window.SetSize = size;
                    window.Measure(size);
                    window.Arrange(UIBox2.FromDimensions(Vector2.Zero, size));
                    var level = window.FindControl<Label>("Mutation");
                    var modifier = window.FindControl<Label>("MutationMod");
                    Assert.That(rule.Width, Is.Positive);
                    Assert.That(rule.GlobalPosition.Y, Is.GreaterThanOrEqualTo(level.GlobalPosition.Y + level.Height));
                    Assert.That(rule.GlobalPosition.Y + rule.Height, Is.LessThanOrEqualTo(modifier.GlobalPosition.Y));
                    var bar = health.FindControl<ProgressBar>("Progress");
                    Assert.That(bar.GetChild(0).Width, Is.EqualTo(bar.Width).And.Positive);
                    Assert.That(name.GlobalPosition.X + name.Width, Is.LessThanOrEqualTo(chemicals.GlobalPosition.X));
                    Assert.That(delta.GlobalPosition.X + delta.Width, Is.LessThanOrEqualTo(chemicals.GlobalPosition.X));
                    var viewport = chemicals.Parent!;
                    Assert.That(viewport.GlobalPosition.Y + viewport.Height, Is.LessThanOrEqualTo(mutations.GlobalPosition.Y));
                    var last = chemicals.GetChild(height == 610 ? 4 : 2);
                    Assert.That(last.GlobalPosition.Y + last.Height, Is.LessThanOrEqualTo(viewport.GlobalPosition.Y + viewport.Height));
                }
                window.Close();
            }
            finally
            {
                loc.DefaultCulture = originalCulture;
            }
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task FitsViewportAtOpeningAndAfterResize()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { InLobby = true });
        await pair.Client.WaitAssertion(() =>
        {
            var root = pair.Client.ResolveDependency<IUserInterfaceManager>().WindowRoot;
            var originalSize = root.Size;
            try
            {
                foreach (var size in new[] { new Vector2(795, 610), new Vector2(750, 500), new Vector2(640, 350) })
                {
                    root.Measure(size);
                    root.Arrange(UIBox2.FromDimensions(Vector2.Zero, size));
                    using var window = new PlantAnalyzerWindow();
                    window.OpenCentered();
                    Assert.That(window.SetSize.X, Is.LessThanOrEqualTo(size.X));
                    Assert.That(window.SetSize.Y, Is.LessThanOrEqualTo(size.Y));
                    Assert.That(window.MinWidth, Is.LessThanOrEqualTo(window.MaxWidth));
                    Assert.That(window.MinHeight, Is.LessThanOrEqualTo(window.MaxHeight));

                    var narrow = new Vector2(640, 350);
                    root.Measure(narrow);
                    root.Arrange(UIBox2.FromDimensions(Vector2.Zero, narrow));
                    window.Measure(narrow);
                    window.Arrange(UIBox2.FromDimensions(Vector2.Zero, narrow));
                    Assert.That(window.SetSize, Is.EqualTo(narrow));

                    var scroll = window.FindControl<ScrollContainer>("AnalyzerScroll");
                    var chemicals = window.FindControl<ReagentDisplayControl>("Chemicals");
                    scroll.SetScrollValue(new Vector2(1000, 0));
                    Assert.That(scroll.GetScrollValue().X, Is.Positive);
                    Assert.That(chemicals.Parent!.Size.Y, Is.GreaterThanOrEqualTo(106));
                    window.Close();
                }
            }
            finally
            {
                root.Measure(originalSize);
                root.Arrange(UIBox2.FromDimensions(Vector2.Zero, originalSize));
            }
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task LocalizesWarningsAndDisplaysMutationLevelsPerTable()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { InLobby = true });
        await pair.Client.WaitAssertion(() =>
        {
            var loc = pair.Client.ResolveDependency<ILocalizationManager>();
            var originalCulture = loc.DefaultCulture!;
            try
            {
                using var window = new PlantAnalyzerWindow();
                var state = new BotanyAnalyzerState
                {
                    Growth = new AnalyzerGrowth(100, 1, 1, 2, 10, false, false, 25, 1, 3),
                    MutationLevels = [new("RandomPlantMutations", 20), new("FarmingPlantMutations", 20)],
                    Warnings = [new("botany-analyzer-low-water"), new("botany-analyzer-weeds", WeedLimit: 5)],
                };
                loc.SetCulture(CultureInfo.GetCultureInfo("en-US"));
                window.Update(state);
                Assert.That(Text("Warnings", 0), Does.Contain("Low water in the tray."));

                loc.SetCulture(CultureInfo.GetCultureInfo("ru-RU"));
                window.Update(state);
                Assert.That(Text("Warnings", 0), Does.Contain("В лотке мало воды."));
                Assert.That(Text("Warnings", 1), Does.Contain("при уровне выше").And.Contain("5"));
                Assert.That(Text("Mutations", 0), Does.Contain("Случайные мутации").And.Match(@"20.*/.*25"));
                Assert.That(Text("Mutations", 1), Does.Contain("Сельскохозяйственные мутации").And.Match(@"20.*/.*25"));
                Assert.That(window.FindControl<Label>("Mutation").Visible, Is.False);
                Assert.That(window.FindControl<PanelContainer>("MutationRule").Visible, Is.False);

                string Text(string name, int index) =>
                    ((RichTextLabel) window.FindControl<BoxContainer>(name).GetChild(index)).GetMessage() ?? string.Empty;
            }
            finally
            {
                loc.DefaultCulture = originalCulture;
            }
        });
        await pair.CleanReturnAsync();
    }
}
