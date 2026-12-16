using System.Linq;
using Content.Server.Examine;
using Content.Server.Fluids.Components;
using Content.Server.Fluids.EntitySystems;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Chemistry.Components;
using Content.Shared.Coordinates;
using Content.Shared.FixedPoint;
using Content.Shared.Fluids.Components;
using Robust.Shared.GameObjects;
using Robust.Shared.Localization;
using Robust.Shared.Maths;
using Robust.Shared.Map;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.IntegrationTests.Tests.Fluids
{
    [TestFixture]
    [TestOf(typeof(PuddleComponent))]
    public sealed class PuddleTest
    {
        [Test]
        public async Task TilePuddleTest()
        {
            await using var pair = await PoolManager.GetServerClient();
            var server = pair.Server;

            var testMap = await pair.CreateTestMap();

            var spillSystem = server.System<PuddleSystem>();

            await server.WaitAssertion(() =>
            {
                var solution = new Solution("Water", FixedPoint2.New(20));
                var tile = testMap.Tile;
                var gridUid = tile.GridUid;
                var (x, y) = tile.GridIndices;
                var coordinates = new EntityCoordinates(gridUid, x, y);

                Assert.That(spillSystem.TrySpillAt(coordinates, solution, out _), Is.True);
            });
            await pair.RunTicksSync(5);

            await pair.CleanReturnAsync();
        }

        [Test]
        public async Task PuddlesDryAfterTwoUnpausedMinutes()
        {
            await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
            var server = pair.Server;
            var map = await pair.CreateTestMap();
            var entities = server.EntMan;
            var puddles = server.System<PuddleSystem>();
            var maps = server.System<SharedMapSystem>();
            var solutions = server.System<SharedSolutionContainerSystem>();
            var examine = server.System<ExamineSystem>();
            var timing = (GameTiming) server.ResolveDependency<IGameTiming>();
            EntityUid mixed = default, water = default, small = default, residue = default, egg = default;
            TimeSpan start = default;
            var smallCoords = new EntityCoordinates(map.Grid.Owner, 4.5f, 0.5f);
            var originalTimeBase = timing.TimeBase;

            FixedPoint2 Amount(EntityUid puddle, string reagent)
            {
                Assert.That(solutions.TryGetSolution(puddle, "puddle", out _, out var solution), Is.True);
                return solution!.GetTotalPrototypeQuantity(reagent);
            }

            void AdvanceTo(double seconds) =>
                timing.TimeBase = (start + TimeSpan.FromSeconds(seconds), timing.CurTick);

            string Examine(EntityUid puddle) => examine.GetExamineText(puddle, puddle).ToString();

            string ExamineText(string key, params (string, object)[] args) =>
                FormattedMessage.FromMarkupOrThrow(Loc.GetString(key, args)).ToString();

            try
            {
                await server.WaitAssertion(() =>
                {
                    for (var x = 0; x <= 6; x++)
                        maps.SetTile(map.Grid, new Vector2i(x, 0), map.Tile.Tile);

                    start = timing.CurTime;
                    Assert.That(puddles.TrySpillAt(new EntityCoordinates(map.Grid.Owner, 1.5f, 0.5f),
                        new Solution("Egg", FixedPoint2.New(1.3)), out egg, sound: false), Is.True);
                    var mixture = new Solution("Blood", FixedPoint2.New(2));
                    mixture.AddReagent("Oil", FixedPoint2.New(2));
                    mixture.AddReagent("Water", FixedPoint2.New(5));
                    Assert.That(puddles.TrySpillAt(new EntityCoordinates(map.Grid.Owner, 0.5f, 0.5f),
                        mixture, out mixed, sound: false), Is.True);
                    Assert.That(puddles.TrySpillAt(new EntityCoordinates(map.Grid.Owner, 2.5f, 0.5f),
                        new Solution("Water", FixedPoint2.New(5)), out water, sound: false), Is.True);
                    Assert.That(puddles.TrySpillAt(smallCoords,
                        new Solution("Oil", FixedPoint2.New(0.1)), out small, sound: false), Is.True);
                    var residueMixture = new Solution("Water", FixedPoint2.New(0.1));
                    residueMixture.AddReagent("Blood", FixedPoint2.New(0.1));
                    residueMixture.AddReagent("Oil", FixedPoint2.New(0.1));
                    Assert.That(puddles.TrySpillAt(new EntityCoordinates(map.Grid.Owner, 6.5f, 0.5f),
                        residueMixture, out residue, sound: false), Is.True);
                    Assert.That(entities.GetComponent<PuddleComponent>(mixed).DryingStart,
                        Is.EqualTo(start + TimeSpan.FromSeconds(120)));
                    Assert.That(Examine(mixed), Does.Contain(ExamineText("dl-puddle-drying-countdown", ("seconds", 120))));
                    Assert.That(Examine(water), Does.Contain(ExamineText("puddle-component-examine-evaporating")));

                    AdvanceTo(118);
                    maps.SetPaused(map.MapId, true);
                    AdvanceTo(128);
                });
                await pair.RunTicksSync(1);

                await server.WaitAssertion(() =>
                {
                    Assert.That(Amount(mixed, "Blood"), Is.EqualTo(FixedPoint2.New(2)));
                    Assert.That(Amount(mixed, "Water"), Is.EqualTo(FixedPoint2.New(5)));
                    Assert.That(Examine(mixed), Does.Contain(ExamineText("dl-puddle-drying-countdown", ("seconds", 2))));
                    maps.SetPaused(map.MapId, false);

                    AdvanceTo(129.5);
                });
                await pair.RunTicksSync(1);

                FixedPoint2 waterBeforeDrying = default;
                FixedPoint2 mixedWaterBeforeDrying = default;
                await server.WaitAssertion(() =>
                {
                    Assert.That(Amount(mixed, "Blood"), Is.EqualTo(FixedPoint2.New(2)));
                    Assert.That(Amount(mixed, "Oil"), Is.EqualTo(FixedPoint2.New(2)));
                    Assert.That(Amount(small, "Oil"), Is.EqualTo(FixedPoint2.New(0.1)));
                    waterBeforeDrying = Amount(water, "Water");
                    mixedWaterBeforeDrying = Amount(mixed, "Water");
                    Assert.That(waterBeforeDrying, Is.EqualTo(FixedPoint2.New(4.7)));
                    Assert.That(mixedWaterBeforeDrying, Is.EqualTo(waterBeforeDrying));
                    // The water is gone here, but the normal evaporation tick is still scheduled.
                    Assert.That(Amount(residue, "Water"), Is.EqualTo(FixedPoint2.Zero));
                    Assert.That(Amount(residue, "Oil"), Is.EqualTo(FixedPoint2.New(0.1)));
                    Assert.That(Amount(residue, "Blood"), Is.EqualTo(FixedPoint2.New(0.1)));
                    Assert.That(entities.HasComponent<EvaporationComponent>(residue), Is.True);
                    var deadline = entities.GetComponent<PuddleComponent>(small).DryingStart;
                    // Both systems become eligible to finish this puddle on the same tick.
                    // Water enters the existing puddle via its tile reaction before the outer spill returns.
                    puddles.TrySpillAt(smallCoords, new Solution("Water", FixedPoint2.New(0.1)), out _, sound: false);
                    Assert.That(Amount(small, "Water"), Is.EqualTo(FixedPoint2.New(0.1)));
                    Assert.That(entities.GetComponent<PuddleComponent>(small).DryingStart, Is.EqualTo(deadline));
                    // The drying update must still run reactions that require only heat.
                    Assert.That(solutions.TryGetSolution(egg, "puddle", out _, out var rawEgg), Is.True);
                    rawEgg!.Temperature = 350;
                    AdvanceTo(130.6);
                });
                await pair.RunTicksSync(1);

                await server.WaitAssertion(() =>
                {
                    Assert.That(Amount(egg, "EggCooked"), Is.EqualTo(FixedPoint2.New(1)));
                    Assert.That(Amount(mixed, "Blood"), Is.EqualTo(FixedPoint2.New(1.7)));
                    Assert.That(Amount(mixed, "Oil"), Is.EqualTo(FixedPoint2.New(1.7)));
                    Assert.That(Amount(mixed, "Water"), Is.EqualTo(mixedWaterBeforeDrying - FixedPoint2.New(0.3)));
                    Assert.That(Amount(water, "Water"), Is.EqualTo(waterBeforeDrying - FixedPoint2.New(0.3)));
                    Assert.That(Examine(mixed), Does.Contain(ExamineText("dl-puddle-drying")));
                    Assert.That(entities.EntityExists(small), Is.False);
                    Assert.That(entities.EntityExists(residue), Is.False);
                    Assert.That(entities.EntityQuery<EvaporationSparkleComponent, TransformComponent>()
                        .Count(entry => entry.Item2.GridUid == map.Grid.Owner), Is.EqualTo(2));
                });
            }
            finally
            {
                await server.WaitPost(() => timing.TimeBase = originalTimeBase);
            }

            await pair.CleanReturnAsync();
        }

        [Test]
        public async Task SimultaneousSpillsDryInBatchesWithoutDrift()
        {
            await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
            var server = pair.Server;
            var map = await pair.CreateTestMap();
            var puddles = server.System<PuddleSystem>();
            var maps = server.System<SharedMapSystem>();
            var timing = (GameTiming) server.ResolveDependency<IGameTiming>();

            await server.WaitAssertion(() =>
            {
                var original = timing.TimeBase;
                var start = timing.CurTime;
                var ids = new EntityUid[64];
                try
                {
                    for (var i = 0; i < ids.Length; i++)
                    {
                        maps.SetTile(map.Grid, new Vector2i(i, 0), map.Tile.Tile);
                        var coords = new EntityCoordinates(map.Grid.Owner, i + 0.5f, 0.5f);
                        Assert.That(puddles.TrySpillAt(coords, new Solution("Blood", FixedPoint2.New(i == 0 ? 0.1 : 1)),
                            out ids[i], sound: false), Is.True);
                    }

                    timing.TimeBase = (start + TimeSpan.FromSeconds(119), timing.CurTick);
                    for (var i = 0; i < 90; i++)
                    {
                        Assert.That(puddles.TryAddSolution(ids[0], new Solution("Blood", FixedPoint2.FromCents(1)),
                            sound: false), Is.True);
                    }

                    server.EntMan.DeleteEntity(ids[^1]);
                    var live = ids[..^1];
                    var deadline = start + TimeSpan.FromSeconds(120);
                    for (var second = 0; second < 3; second++)
                    {
                        var expected = FixedPoint2.FromCents(100 - (second + 1) * 30);
                        for (var tick = 0; tick < timing.TickRate; tick++)
                        {
                            timing.TimeBase = (deadline + TimeSpan.FromSeconds(second) + timing.TickPeriod * tick,
                                timing.CurTick);
                            puddles.Update(0);
                            if (tick == 0)
                                Assert.That(live.Count(uid => puddles.CurrentVolume(uid) == expected),
                                    Is.InRange(1, live.Length - 1));
                        }

                        Assert.That(live.Select(uid => puddles.CurrentVolume(uid)), Is.All.EqualTo(expected));
                        if (second != 0)
                            continue;

                        // Pause after the first batch has been rescheduled, then resume just before the next dose.
                        maps.SetPaused(map.MapId, true);
                        var pause = TimeSpan.FromSeconds(10);
                        timing.TimeBase = (timing.CurTime + pause, timing.CurTick);
                        puddles.Update(0);
                        maps.SetPaused(map.MapId, false);
                        deadline += pause;
                        puddles.Update(0);
                        Assert.That(live.Select(uid => puddles.CurrentVolume(uid)), Is.All.EqualTo(expected));
                    }
                }
                finally
                {
                    timing.TimeBase = original;
                }
            });
            await pair.CleanReturnAsync();
        }

        [Test]
        public async Task SpillOnDryingTickSurvivesDeletion()
        {
            await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
            var server = pair.Server;
            var map = await pair.CreateTestMap();
            var puddles = server.System<PuddleSystem>();
            var timing = (GameTiming) server.ResolveDependency<IGameTiming>();
            EntityUid fresh = default;
            await server.WaitAssertion(() =>
            {
                var original = timing.TimeBase;
                try
                {
                    Assert.That(puddles.TrySpillAt(map.Tile, new Solution("Blood", FixedPoint2.New(0.1)),
                        out var old, sound: false), Is.True);
                    timing.TimeBase = (server.EntMan.GetComponent<PuddleComponent>(old).DryingStart, timing.CurTick);
                    puddles.Update(0);
                    Assert.That(server.EntMan.IsQueuedForDeletion(old), Is.True);

                    // A later system spills on this tile before the engine flushes queued deletions.
                    puddles.TrySpillAt(map.Tile, new Solution("Blood", FixedPoint2.New(2)), out _, sound: false);
                    Assert.That(puddles.TryGetPuddle(map.Tile, out fresh), Is.True);
                    Assert.That(fresh, Is.Not.EqualTo(old));
                    Assert.That(server.EntMan.GetComponent<PuddleComponent>(fresh).DryingStart,
                        Is.EqualTo(timing.CurTime + TimeSpan.FromSeconds(120)));
                }
                finally
                {
                    timing.TimeBase = original;
                }
            });
            await pair.RunTicksSync(2);
            await server.WaitAssertion(() =>
            {
                Assert.That(server.EntMan.EntityExists(fresh), Is.True);
                Assert.That(puddles.CurrentVolume(fresh), Is.EqualTo(FixedPoint2.New(2)));
            });
            await pair.CleanReturnAsync();
        }

        [Test]
        public async Task SpaceNoPuddleTest()
        {
            await using var pair = await PoolManager.GetServerClient();
            var server = pair.Server;

            var testMap = await pair.CreateTestMap();
            var grid = testMap.Grid;

            var entitySystemManager = server.ResolveDependency<IEntitySystemManager>();
            var spillSystem = server.System<PuddleSystem>();
            var mapSystem = server.System<SharedMapSystem>();

            // Remove all tiles
            await server.WaitPost(() =>
            {
                var tiles = mapSystem.GetAllTiles(grid.Owner, grid.Comp).ToArray();
                foreach (var tile in tiles)
                {
                    mapSystem.SetTile(grid, tile.GridIndices, Tile.Empty);
                }
            });

            await pair.RunTicksSync(5);

            await server.WaitAssertion(() =>
            {
                var coordinates = grid.Owner.ToCoordinates();
                var solution = new Solution("Water", FixedPoint2.New(20));

                Assert.That(spillSystem.TrySpillAt(coordinates, solution, out _), Is.False);
            });

            await pair.CleanReturnAsync();
        }
    }
}
