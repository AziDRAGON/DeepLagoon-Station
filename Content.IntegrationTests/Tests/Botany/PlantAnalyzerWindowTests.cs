using System.Linq;
using System.Numerics;
using Content.Client.Botany.UI;
using Content.Client.Chemistry.UI;
using Content.Shared.Botany;
using Content.Shared.Botany.Components;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.FixedPoint;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.GameObjects;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests.Botany;

[TestFixture]
public sealed class PlantAnalyzerWindowTests
{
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
}
