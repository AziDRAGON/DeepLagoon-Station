using System.Linq;
using System.Numerics;
using Content.Server.Decals;
using Content.Server.Explosion.EntitySystems;
using Content.Server.Fluids.EntitySystems;
using Content.Shared.Chemistry.Components;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.FixedPoint;
using Content.Shared.Fluids.Components;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class CleanerGrenadeTests
{
    [TestCase("CleanerGrenade")]
    [TestCase("CleanerGrenadeLaunched")]
    public async Task FoamCleansSpillsButLeavesWashableArt(string prototype)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var tile = map.Tile;
            var corner = new EntityCoordinates(tile.GridUid, (Vector2) tile.GridIndices);
            var center = corner.Offset(new Vector2(.5f));
            var decals = entities.System<DecalSystem>();
            Assert.That(decals.TryAddDecal("heart", corner, out var art, cleanable: true));
            var puddles = entities.System<PuddleSystem>();
            var spill = new Solution("Blood", FixedPoint2.New(5));
            spill.AddReagent("Slime", FixedPoint2.New(5));
            Assert.That(puddles.TrySpillAt(center, spill, out var puddle));

            entities.System<TriggerSystem>().Trigger(entities.SpawnEntity(prototype, center));

            var name = entities.GetComponent<PuddleComponent>(puddle).SolutionName;
            Assert.That(entities.System<SharedSolutionContainerSystem>().TryGetSolution(puddle, name, out _, out var liquid));
            Assert.That(liquid!.GetTotalPrototypeQuantity("Water"), Is.EqualTo(FixedPoint2.New(10)));
            Assert.That(liquid.GetTotalPrototypeQuantity("Blood"), Is.EqualTo(FixedPoint2.Zero));
            Assert.That(liquid.GetTotalPrototypeQuantity("Slime"), Is.EqualTo(FixedPoint2.Zero));
            Assert.That(decals.GetDecalsInRange(tile.GridUid, corner.Position).Single().Index, Is.EqualTo(art), "Foam erased the drawing");

            puddles.TrySpillAt(center, new Solution("SpaceCleaner", FixedPoint2.New(5)), out _);
            Assert.That(decals.GetDecalsInRange(tile.GridUid, corner.Position), Is.Empty, "Ordinary cleaner must still remove washable art");
        });
        await pair.CleanReturnAsync();
    }
}
