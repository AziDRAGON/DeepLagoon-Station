using System.Linq;
using Content.Server.Examine;
using Content.Server.Fluids.Components;
using Content.Server.Fluids.EntitySystems;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared.Chemistry.Components;
using Content.Shared.Chemistry.Reagent;
using Content.Shared.Coordinates;
using Content.Shared.FixedPoint;
using Content.Shared.Fluids;
using Content.Shared.Fluids.Components;
using Robust.Shared.GameObjects;
using Robust.Shared.Localization;
using Robust.Shared.Maths;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;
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
            EntityUid mixed = default, water = default, small = default, residue = default, egg = default, heated = default;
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
                    var medicine = new Solution("Benzene", FixedPoint2.New(1.3));
                    medicine.AddReagent("Bicaridine", FixedPoint2.New(1.3));
                    Assert.That(puddles.TrySpillAt(new EntityCoordinates(map.Grid.Owner, 5.5f, 0.5f),
                        medicine, out heated, sound: false), Is.True);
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
                    Assert.That(Examine(mixed), Does.Contain(ExamineText("puddle-component-examine-evaporating-partial")));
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
                    // No water remains to check on subsequent ticks.
                    Assert.That(Amount(residue, "Water"), Is.EqualTo(FixedPoint2.Zero));
                    Assert.That(Amount(residue, "Oil"), Is.EqualTo(FixedPoint2.New(0.1)));
                    Assert.That(Amount(residue, "Blood"), Is.EqualTo(FixedPoint2.New(0.1)));
                    Assert.That(entities.HasComponent<EvaporationComponent>(residue), Is.False);
                    var deadline = entities.GetComponent<PuddleComponent>(small).DryingStart;
                    // Both systems become eligible to finish this puddle on the same tick.
                    // Water enters the existing puddle via its tile reaction before the outer spill returns.
                    puddles.TrySpillAt(smallCoords, new Solution("Water", FixedPoint2.New(0.1)), out _, sound: false);
                    Assert.That(Amount(small, "Water"), Is.EqualTo(FixedPoint2.New(0.1)));
                    Assert.That(entities.GetComponent<PuddleComponent>(small).DryingStart, Is.EqualTo(deadline));
                    // The drying update must still run reactions that require only heat.
                    Assert.That(solutions.TryGetSolution(egg, "puddle", out _, out var rawEgg), Is.True);
                    rawEgg!.Temperature = 350;
                    Assert.That(solutions.TryGetSolution(heated, "puddle", out _, out var reagents), Is.True);
                    Assert.That(Amount(heated, "Lacerinol"), Is.EqualTo(FixedPoint2.Zero));
                    reagents!.Temperature = 340;
                    AdvanceTo(130.6);
                });
                await pair.RunTicksSync(1);

                await server.WaitAssertion(() =>
                {
                    Assert.That(Amount(egg, "EggCooked"), Is.EqualTo(FixedPoint2.New(1)));
                    Assert.That(Amount(heated, "Lacerinol"), Is.EqualTo(FixedPoint2.New(2)));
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
        public async Task LateMapInitUsesOnlyActiveTime()
        {
            await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
            var server = pair.Server;
            var maps = server.System<SharedMapSystem>();
            var puddles = server.System<PuddleSystem>();
            var timing = (GameTiming) server.ResolveDependency<IGameTiming>();
            await server.WaitAssertion(() =>
            {
                var original = timing.TimeBase;
                try
                {
                    maps.CreateMap(out var mapId, runMapInit: false);
                    var grid = maps.CreateGridEntity(mapId);
                    maps.SetTile(grid, Vector2i.Zero, new Tile(1));
                    var coords = new EntityCoordinates(grid.Owner, 0.5f, 0.5f);
                    Assert.That(puddles.TrySpillAt(coords, new Solution("Blood", 1), out var uid, sound: false), Is.True);
                    maps.SetPaused(mapId, true);
                    timing.TimeBase = (timing.CurTime + TimeSpan.FromSeconds(100), timing.CurTick);
                    maps.InitializeMap(mapId);
                    var start = timing.CurTime;
                    var deadline = server.EntMan.GetComponent<PuddleComponent>(uid).DryingStart;
                    Assert.That(deadline - start, Is.EqualTo(TimeSpan.FromSeconds(120)));
                    timing.TimeBase = (start + TimeSpan.FromSeconds(120), timing.CurTick);
                    puddles.Update(0);
                    Assert.That(puddles.CurrentVolume(uid), Is.EqualTo(FixedPoint2.New(0.7)));
                }
                finally
                {
                    timing.TimeBase = original;
                }
            });
            await pair.CleanReturnAsync();
        }

        [Test]
        public async Task WaterKeepsItsPhaseAcrossPauseAndRefill()
        {
            await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
            var server = pair.Server;
            var map = await pair.CreateTestMap();
            var maps = server.System<SharedMapSystem>();
            var puddles = server.System<PuddleSystem>();
            var timing = (GameTiming) server.ResolveDependency<IGameTiming>();
            await server.WaitAssertion(() =>
            {
                var original = timing.TimeBase;
                var start = timing.CurTime;
                void At(double seconds) => timing.TimeBase = (start + TimeSpan.FromSeconds(seconds), timing.CurTick);
                try
                {
                    Assert.That(puddles.TrySpillAt(map.Tile, new Solution("Water", 5), out var uid, sound: false), Is.True);
                    At(0.5);
                    var chemistry = server.System<SharedSolutionContainerSystem>();
                    Assert.That(chemistry.TryGetSolution(uid, "puddle", out var solution, out _), Is.True);
                    chemistry.RemoveAllSolution(solution.Value);
                    Assert.That(puddles.TryAddSolution(uid, new Solution("Water", 5), sound: false), Is.True);
                    maps.SetPaused(map.MapId, true);
                    At(10.5);
                    puddles.Update(0);
                    maps.SetPaused(map.MapId, false);

                    // Half a second of the original interval remains. The pause earns no extra doses.
                    At(10.9);
                    puddles.Update(0);
                    Assert.That(puddles.CurrentVolume(uid), Is.EqualTo(FixedPoint2.New(5)));
                    At(11);
                    puddles.Update(0);
                    Assert.That(puddles.CurrentVolume(uid), Is.EqualTo(FixedPoint2.New(4.7)));

                    At(11.5);
                    Assert.That(puddles.TryAddSolution(uid, new Solution("Water", 1), sound: false), Is.True);
                    puddles.Update(0);
                    Assert.That(puddles.CurrentVolume(uid), Is.EqualTo(FixedPoint2.New(5.7)));
                    At(12);
                    puddles.Update(0);
                    Assert.That(puddles.CurrentVolume(uid), Is.EqualTo(FixedPoint2.New(5.4)));

                    server.EntMan.DeleteEntity(uid);
                    At(13);
                    puddles.Update(0);
                }
                finally
                {
                    timing.TimeBase = original;
                }
            });
            await pair.CleanReturnAsync();
        }

        // Stale deadlines on a puddle that no longer opts in to drying.
        [TestPrototypes]
        private const string CustomWaterPuddle = """
            - type: entity
              id: TestPuddleCustomWaterRate
              name: water rate test
              components:
              - type: SolutionContainerManager
                solutions:
                  puddle:
                    maxVol: 20
              - type: Puddle
                dryingStart: 0
                nextDrying: 0
              - type: Evaporation
                evaporationAmount: 2
            """;

        [TestCase(false)]
        [TestCase(true)]
        public async Task DisabledDryingClearsStaleTimersAndKeepsCustomWaterRate(bool refillWhilePaused)
        {
            await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
            var server = pair.Server;
            var map = await pair.CreateTestMap();
            var entities = server.EntMan;
            var puddles = server.System<PuddleSystem>();
            var timing = (GameTiming) server.ResolveDependency<IGameTiming>();
            await server.WaitAssertion(() =>
            {
                var original = timing.TimeBase;
                var start = timing.CurTime;
                try
                {
                    var uid = entities.CreateEntityUninitialized("TestPuddleCustomWaterRate", map.GridCoords);
                    var component = entities.GetComponent<PuddleComponent>(uid);
                    Assert.That(component.DryingStart, Is.EqualTo(TimeSpan.Zero));
                    Assert.That(component.NextDrying, Is.EqualTo(TimeSpan.Zero));
                    entities.InitializeAndStartEntity(uid);

                    var mixture = new Solution("Blood", 1);
                    mixture.AddReagent("Water", FixedPoint2.New(0.1));
                    Assert.That(puddles.TryAddSolution(uid, mixture, sound: false), Is.True);
                    Assert.That(entities.GetComponent<EvaporationComponent>(uid).EvaporationAmount,
                        Is.EqualTo(FixedPoint2.New(2)));
                    timing.TimeBase = (start + TimeSpan.FromSeconds(1), timing.CurTick);
                    puddles.Update(0);
                    Assert.That(puddles.CurrentVolume(uid), Is.EqualTo(FixedPoint2.New(1)));

                    timing.TimeBase = (start + TimeSpan.FromSeconds(10), timing.CurTick);
                    var maps = server.System<SharedMapSystem>();
                    if (refillWhilePaused)
                    {
                        maps.SetPaused(map.MapId, true);
                        timing.TimeBase = (start + TimeSpan.FromSeconds(15), timing.CurTick);
                    }
                    Assert.That(puddles.TryAddSolution(uid, new Solution("Water", 1), sound: false), Is.True);
                    if (refillWhilePaused)
                    {
                        start += TimeSpan.FromSeconds(10);
                        timing.TimeBase = (start + TimeSpan.FromSeconds(10), timing.CurTick);
                        maps.SetPaused(map.MapId, false);
                    }
                    puddles.Update(0);
                    Assert.That(puddles.CurrentVolume(uid), Is.EqualTo(FixedPoint2.New(2)));
                    timing.TimeBase = (start + TimeSpan.FromSeconds(11), timing.CurTick);
                    puddles.Update(0);
                    Assert.Multiple(() =>
                    {
                        Assert.That(component.DryingStart, Is.Null);
                        Assert.That(component.NextDrying, Is.Null);
                        Assert.That(puddles.CurrentVolume(uid), Is.EqualTo(FixedPoint2.New(1.4)));
                    });
                }
                finally
                {
                    timing.TimeBase = original;
                }
            });
            await pair.CleanReturnAsync();
        }

        [TestCase(120.0)]
        [TestCase(120.01)]
        public async Task RefillingResidueKeepsTheNextDose(double firstUpdate)
        {
            await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
            var server = pair.Server;
            var map = await pair.CreateTestMap();
            var puddles = server.System<PuddleSystem>();
            var solutions = server.System<SharedSolutionContainerSystem>();
            var timing = (GameTiming) server.ResolveDependency<IGameTiming>();
            await server.WaitAssertion(() =>
            {
                var original = timing.TimeBase;
                var start = timing.CurTime;
                void At(double seconds) => timing.TimeBase = (start + TimeSpan.FromSeconds(seconds), timing.CurTick);
                try
                {
                    Assert.That(puddles.TrySpillAt(map.Tile, new Solution("Oil", FixedPoint2.New(0.2)),
                        out var uid, sound: false), Is.True);
                    At(119.5);
                    Assert.That(puddles.TryAddSolution(uid, new Solution("Water", 5), sound: false), Is.True);
                    Assert.That(solutions.TryGetSolution(uid, "puddle", out _, out var solution), Is.True);
                    At(firstUpdate);
                    puddles.Update(0);
                    Assert.That(solution.GetTotalPrototypeQuantity("Oil"), Is.EqualTo(FixedPoint2.Zero));
                    for (var i = 1; i <= 3; i++)
                    {
                        At(120 + i * 0.1);
                        Assert.That(puddles.TryAddSolution(uid, new Solution("Oil", FixedPoint2.New(0.2)),
                            sound: false), Is.True);
                        puddles.Update(0);
                        Assert.That(solution.GetTotalPrototypeQuantity("Oil"), Is.EqualTo(FixedPoint2.FromCents(20 * i)));
                    }

                    At(121);
                    puddles.Update(0);
                    Assert.That(solution.GetTotalPrototypeQuantity("Oil"), Is.EqualTo(FixedPoint2.New(0.3)));
                    Assert.That(solution.GetTotalPrototypeQuantity("Water"), Is.EqualTo(FixedPoint2.New(4.7)));

                    At(122);
                    puddles.Update(0);
                    Assert.That(solution.GetTotalPrototypeQuantity("Oil"), Is.EqualTo(FixedPoint2.Zero));
                    Assert.That(solution.GetTotalPrototypeQuantity("Water"), Is.EqualTo(FixedPoint2.New(4.4)));
                    Assert.That(server.System<SharedAppearanceSystem>()
                        .TryGetData(uid, PuddleVisuals.SolutionColor, out Color color), Is.True);
                    Assert.That(color, Is.EqualTo(solution.GetColor(server.ResolveDependency<IPrototypeManager>()).WithAlpha(0.7f)));
                }
                finally
                {
                    timing.TimeBase = original;
                }
            });
            await pair.CleanReturnAsync();
        }

        [TestCase(31, false)]
        [TestCase(31, true)]
        [TestCase(2, true)]
        public async Task DifferentBloodSamplesShareOneExactDose(int samples, bool mixed)
        {
            await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
            var server = pair.Server;
            var map = await pair.CreateTestMap();
            var puddles = server.System<PuddleSystem>();
            var timing = (GameTiming) server.ResolveDependency<IGameTiming>();
            await server.WaitAssertion(() =>
            {
                var original = timing.TimeBase;
                try
                {
                    var spill = new Solution();
                    for (var i = 0; i < samples; i++)
                    {
                        var id = new ReagentId("Blood", [new DnaData { DNA = $"sample-{i}" }]);
                        var cents = samples == 31 ? 1 : i == 0 ? 2 : 29;
                        spill.AddReagent(id, FixedPoint2.FromCents(cents));
                    }

                    if (mixed)
                        spill.AddReagent("Oil", FixedPoint2.New(0.6));
                    Assert.That(puddles.TrySpillAt(map.Tile, spill, out var uid, sound: false), Is.True);
                    Assert.That(server.System<SharedSolutionContainerSystem>()
                        .TryGetSolution(uid, "puddle", out _, out var solution), Is.True);
                    Assert.That(solution.GetTotalPrototypeQuantity("Blood"), Is.EqualTo(FixedPoint2.FromCents(31)));
                    timing.TimeBase = (server.EntMan.GetComponent<PuddleComponent>(uid).DryingStart!.Value, timing.CurTick);
                    puddles.Update(0);
                    Assert.That(solution.GetTotalPrototypeQuantity("Blood"), Is.EqualTo(FixedPoint2.FromCents(1)));
                    var blood = solution.Contents.Single(entry => entry.Reagent.Prototype == "Blood");
                    Assert.That(blood.Reagent.Data!.Single(), Is.TypeOf<DnaData>());
                    if (mixed)
                        Assert.That(solution.GetTotalPrototypeQuantity("Oil"), Is.EqualTo(FixedPoint2.New(0.3)));
                    else
                    {
                        Assert.That(server.System<SharedAppearanceSystem>()
                            .TryGetData(uid, PuddleVisuals.SolutionColor, out Color color), Is.True);
                        Assert.That(color, Is.EqualTo(server.ResolveDependency<IPrototypeManager>()
                            .Index<ReagentPrototype>(blood.Reagent.Prototype).SubstanceColor));
                    }

                    timing.TimeBase = (timing.CurTime + TimeSpan.FromSeconds(1), timing.CurTick);
                    puddles.Update(0);
                    Assert.That(server.EntMan.IsQueuedForDeletion(uid), Is.True);
                }
                finally
                {
                    timing.TimeBase = original;
                }
            });
            await pair.CleanReturnAsync();
        }

        [TestCase("Blood", 120, 64)]
        [TestCase("Water", 1, 512)]
        public async Task SimultaneousSpillsDryInBatchesWithoutDrift(string reagent, int delay, int count)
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
                var ids = new EntityUid[count];
                try
                {
                    for (var i = 0; i < ids.Length; i++)
                    {
                        var tile = new Vector2i(i % 32, i / 32);
                        maps.SetTile(map.Grid, tile, map.Tile.Tile);
                        var coords = new EntityCoordinates(map.Grid.Owner, tile.X + 0.5f, tile.Y + 0.5f);
                        Assert.That(puddles.TrySpillAt(coords, new Solution(reagent, FixedPoint2.New(i == 0 ? 0.1 : 1)),
                            out ids[i], sound: false), Is.True);
                    }

                    var deadline = start + TimeSpan.FromSeconds(delay);
                    timing.TimeBase = (deadline - TimeSpan.FromMilliseconds(500), timing.CurTick);
                    for (var i = 0; i < 90; i++)
                    {
                        Assert.That(puddles.TryAddSolution(ids[0], new Solution(reagent, FixedPoint2.FromCents(1)),
                            sound: false), Is.True);
                    }

                    server.EntMan.DeleteEntity(ids[^1]);
                    var live = ids[..^1];
                    for (var second = 0; second < 3; second++)
                    {
                        var expected = FixedPoint2.FromCents(100 - (second + 1) * 30);
                        for (var tick = 0; tick < timing.TickRate; tick++)
                        {
                            // Advance by the engine's truncated tick period, without resetting
                            // the fractional remainder at each second boundary.
                            var ticks = (second + 1) * timing.TickRate + 1 + tick;
                            timing.TimeBase = (deadline - TimeSpan.FromSeconds(1) + timing.TickPeriod * ticks,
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
                    timing.TimeBase = (server.EntMan.GetComponent<PuddleComponent>(old).DryingStart!.Value, timing.CurTick);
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
