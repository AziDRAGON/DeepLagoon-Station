using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using Content.Server._Mono.Cleanup;
using Content.Server.Shuttles.Systems;
using Content.Shared.Inventory;
using Content.Shared.Storage;
using Robust.Server;
using Robust.Shared;
using Robust.Shared.Containers;
using Robust.Shared.EntitySerialization;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.Enums;
using Robust.Shared.GameObjects;
using Robust.Shared.Log;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Random;
using FrameEventArgs = Robust.Shared.Timing.FrameEventArgs;
using Robust.Shared.Threading;
using Robust.Shared.Utility;

namespace Content.IntegrationTests.Tests._DeepLagoon;

/// <summary>
/// Manual, unpaced server profile. Dummy channels exercise PVS but skip wire encoding and
/// acknowledge immediately. Use the engine serialization and transport profiles separately.
/// </summary>
[TestFixture, NonParallelizable]
public sealed class LongRoundLoadTest
{
    private readonly record struct HeapSample(int Step, long Index, int Generation, bool Background,
        bool Compacted, long Heap, long Fragmented, long Committed, long Gen2, long Gen2Free,
        long Loh, long LohFree, long Managed, long Rss, long Pause1Ticks, long Pause2Ticks);

    [Test, Explicit("Compare retained network dictionary capacity after a complete grid load.")]
    public async Task HokkaidoNetworkCapacity()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var server = pair.Server;
        var map = await pair.CreateTestMap();
        await server.WaitAssertion(() =>
        {
            var entities = server.EntMan;
            var loader = entities.System<MapLoaderSystem>();
            var field = typeof(MetaDataComponent).GetField("NetComponents", BindingFlags.Instance | BindingFlags.NonPublic)!;
            server.ResolveDependency<IRobustRandom>().SetSeed(240);
            for (var pass = 0; pass < 6; pass++)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                Assert.That(loader.TryLoadGrid(map.MapId, new ResPath("/Maps/_Mono/POI/hokkaido.yml"),
                    out var grid, offset: new Vector2(3000, 7000)), Is.True);
                var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                var uid = grid!.Value.Owner;
                long slots = 0, used = 0, count = 0;
                var query = entities.AllEntityQueryEnumerator<TransformComponent, MetaDataComponent>();
                while (query.MoveNext(out _, out var transform, out var metadata))
                {
                    if (transform.GridUid != uid)
                        continue;
                    var components = (Dictionary<ushort, IComponent>) field.GetValue(metadata)!;
                    slots += components.EnsureCapacity(0);
                    used += components.Count;
                    count++;
                }
                Assert.That(count, Is.GreaterThan(1000));
                TestContext.Out.WriteLine("NET_CAPACITY " + JsonSerializer.Serialize(new { pass, allocated, slots, used, count }));
                entities.DeleteEntity(uid);
            }
        });
        await pair.CleanReturnAsync();
    }

    [Test, Explicit("Isolated map-index construction profile. Run alone in Release with server GC.")]
    public async Task RepeatedHokkaidoMapReads()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        await pair.Server.WaitAssertion(() =>
        {
            var server = pair.Server;
            var deps = server.ResolveDependency<IEntitySystemManager>().DependencyCollection;
            var loader = server.EntMan.System<MapLoaderSystem>();
            Assert.That(loader.TryReadFile(new ResPath("/Maps/_Mono/POI/hokkaido.yml"), out var data), Is.True);

            // Reuse the parsed file. Exercise real map readers and their temporary
            // indexes without parsing YAML, spawning entities or advancing simulation.
            EntityDeserializer Read()
            {
                var reader = new EntityDeserializer(deps, data!, DeserializationOptions.Default);
                if (!reader.TryProcessData())
                    throw new InvalidDataException("Failed to process Hokkaido");
                return reader;
            }

            var size = Read().YamlEntities.Count;
            Assert.That(size, Is.GreaterThan(1000));
            const int reads = 4096;
            var held = new EntityDeserializer[16];
            for (var i = 0; i < held.Length; i++)
                held[i] = Read();
            var index = GC.GetGCMemoryInfo().Index;
            var gen2 = GC.CollectionCount(2);
            var peakLohFree = 0L;
            var peakFree = 0L;
            var peakPause = TimeSpan.Zero;
            var total = GC.GetTotalPauseDuration();
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var started = Stopwatch.GetTimestamp();
            long count = 0;
            for (var i = 0; i < reads; i++)
            {
                var reader = Read();
                count += reader.YamlEntities.Count;
                // Stagger the lifetimes of concurrent map readers.
                if (i % 7 == 0)
                    held[i % held.Length] = reader;
                var info = GC.GetGCMemoryInfo();
                if (index == info.Index)
                    continue;
                index = info.Index;
                peakFree = Math.Max(peakFree, info.FragmentedBytes);
                peakLohFree = Math.Max(peakLohFree, info.GenerationInfo[3].FragmentationAfterBytes);
                foreach (var pause in info.PauseDurations)
                    if (pause > peakPause)
                        peakPause = pause;
            }
            GC.KeepAlive(held);
            var result = new
            {
                reads, size, bytes = GC.GetAllocatedBytesForCurrentThread() - allocated,
                ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds, gen2 = GC.CollectionCount(2) - gen2,
                pauseMs = (GC.GetTotalPauseDuration() - total).TotalMilliseconds,
                observedMaxMs = peakPause.TotalMilliseconds, peakFree, peakLohFree, rss = Environment.WorkingSet,
            };
            TestContext.Out.WriteLine("MAP_READ_PROFILE " + JsonSerializer.Serialize(result));
            Assert.That(count, Is.EqualTo((long) size * reads));
        });
        await pair.CleanReturnAsync();
    }

    [Test, Explicit("Run alone in Release. DL_LOAD_OUTPUT optionally stores raw stopwatch samples.")]
    public async Task Hokkaido64Sessions()
    {
        const int count = 64;
        // A longer warmup lets a profile isolate steady state from map-load collections.
        var warmup = int.Parse(Environment.GetEnvironmentVariable("DL_LOAD_WARMUP") ?? "150");
        Assert.That(warmup, Is.InRange(1, 108000));
        var workers = int.Parse(Environment.GetEnvironmentVariable("DL_LOAD_WORKERS") ?? "6");
        Assert.That(workers, Is.InRange(1, 32));
        var ticks = int.Parse(Environment.GetEnvironmentVariable("DL_LOAD_TICKS") ?? "900");
        Assert.That(ticks, Is.InRange(1, 108000));

        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var server = pair.Server;
        var map = await pair.CreateTestMap();
        var sessions = await server.AddDummySessions(count);
        foreach (var session in sessions)
            await PoolManager.WaitUntil(server, () => session.Status == SessionStatus.InGame, 600);

        // Changing the grid workload is opt-in. Repeat both variants with the same
        // controls. The map load itself runs outside the frame timer, so measure it separately.
        var moving = int.Parse(Environment.GetEnvironmentVariable("DL_LOAD_MOVING_GRIDS") ?? "0");
        var turnover = int.Parse(Environment.GetEnvironmentVariable("DL_LOAD_GRID_CHURN") ?? "0");
        Assert.That(moving, Is.InRange(0, 2048));
        Assert.That(turnover, Is.Zero.Or.InRange(30, 108000));
        var roots = new EntityUid[moving];
        var churnTimes = new List<double>();
        var histories = new List<int>();
        var heap = new List<HeapSample>();
        var previousIndex = -1L;
        var bodies = new EntityUid[count];
        var bags = new EntityUid[count];
        var pens = new EntityUid[count];
        var origins = new EntityCoordinates[count];
        var samples = new long[ticks][];
        var elapsed = new long[ticks];
        var pauseTicks = new long[ticks];
        var previousPause = TimeSpan.Zero;
        var players = new int[ticks];
        var asyncPvs = new bool[ticks];
        var step = -warmup;
        object loop = null!;
        EventInfo tick = null!;
        EventHandler<FrameEventArgs> capture = null!;
        string[] phases = null!;

        await server.WaitAssertion(() =>
        {
            // NUnit retains every line until the end of the run. Keep warnings and
            // failures without measuring the growth of its debug output buffer.
            server.ResolveDependency<ILogManager>().RootSawmill.Level = LogLevel.Warning;
            server.CfgMan.SetCVar(CVars.ThreadParallelCount, workers);
            Assert.That(server.ResolveDependency<IParallelManager>().ParallelProcessCount, Is.EqualTo(workers));
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, true);
            Assert.That(server.CfgMan.GetCVar(CVars.NetTickrate), Is.EqualTo(30));
            server.ResolveDependency<IRobustRandom>().SetSeed(240);
            var e = server.EntMan;
            var loader = e.System<MapLoaderSystem>();
            var names = (System.Collections.IDictionary) typeof(ShuttleConsoleSystem)
                .GetField("_hullEntityNames", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(e.System<ShuttleConsoleSystem>())!;
            var maps = e.System<SharedMapSystem>();
            var transforms = e.System<SharedTransformSystem>();
            var inventory = e.System<InventorySystem>();
            var containers = e.System<SharedContainerSystem>();
            for (var side = 0; side < 2; side++)
            {
                Assert.That(loader.TryLoadGrid(map.MapId, new ResPath("/Maps/_Mono/POI/hokkaido.yml"),
                    out var grid, offset: new Vector2(1676 + 400 * side, 5505)), Is.True);
                var (uid, gridComp) = grid!.Value;
                e.EnsureComponent<CleanupImmuneComponent>(uid);
                var free = new List<Vector2>();
                foreach (var tile in maps.GetAllTiles(uid, gridComp))
                {
                    var anchored = maps.GetAnchoredEntities(uid, gridComp, tile.GridIndices);
                    if (!anchored.MoveNext())
                        free.Add(new Vector2(tile.GridIndices.X + 0.5f, tile.GridIndices.Y + 0.5f));
                }
                free.Sort((a, b) => a.X == b.X ? a.Y.CompareTo(b.Y) : a.X.CompareTo(b.X));
                Assert.That(free.Count, Is.GreaterThanOrEqualTo(count / 2));
                for (var j = 0; j < count / 2; j++)
                {
                    var i = side * count / 2 + j;
                    origins[i] = new EntityCoordinates(uid, free[j * free.Count / (count / 2)]);
                    bodies[i] = e.SpawnEntity("MobHuman", origins[i]);
                    server.PlayerMan.SetAttachedEntity(sessions[i], bodies[i]);
                    bags[i] = e.SpawnEntity("ClothingBackpack", origins[i]);
                    pens[i] = e.SpawnEntity("Pen", origins[i]);
                    Assert.That(inventory.TryEquip(bodies[i], bags[i], "back", force: true), Is.True);
                    Assert.That(containers.Insert(pens[i], e.GetComponent<StorageComponent>(bags[i]).Container), Is.True);
                }
            }

            for (var i = 0; i < roots.Length; i++)
            {
                var root = maps.CreateGridEntity(map.MapId);
                maps.SetTile(root, Vector2i.Zero, map.Tile.Tile);
                // Keep the synthetic workload constant past the debris cleanup interval.
                e.EnsureComponent<CleanupImmuneComponent>(root.Owner);
                roots[i] = root;
                transforms.SetLocalPosition(root, new Vector2(5000 + 16 * i, 1000));
            }

            EntityUid? replacement = null;
            // Read the engine's private telemetry here only. Avoid synchronous test-thread
            // round trips and log/file writes inside the tick callback.
            var host = server.ResolveDependency<IBaseServer>();
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            loop = host.GetType().GetField("_mainLoop", flags)!.GetValue(host)!;
            var timing = host.GetType().GetField("_tickTiming", flags)!.GetValue(host)!;
            var type = timing.GetType();
            var start = type.GetField("_start", flags)!;
            var playerCount = type.GetField("_players", flags)!;
            var asyncFlag = type.GetField("_asyncPvs", flags)!;
            var durations = (long[]) type.GetField("_sample", flags)!.GetValue(timing)!;
            phases = (string[]) type.GetField("PhaseNames", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            for (var i = 0; i < ticks; i++)
                samples[i] = new long[durations.Length];

            tick = loop.GetType().GetEvent("Tick")!;
            capture = (_, _) =>
            {
                if (step >= 0 && step < ticks)
                {
                    elapsed[step] = Stopwatch.GetTimestamp() - (long) start.GetValue(timing)!;
                    var pause = GC.GetTotalPauseDuration();
                    pauseTicks[step] = (pause - previousPause).Ticks;
                    if (pause != previousPause || step % 150 == 0 || step == ticks - 1)
                    {
                        var info = GC.GetGCMemoryInfo();
                        var generations = info.GenerationInfo;
                        var pauses = info.PauseDurations;
                        if (info.Index != previousIndex || step % 150 == 0 || step == ticks - 1)
                        {
                            heap.Add(new HeapSample(step, info.Index, info.Generation, info.Concurrent,
                                info.Compacted, info.HeapSizeBytes, info.FragmentedBytes, info.TotalCommittedBytes,
                                generations[2].SizeAfterBytes, generations[2].FragmentationAfterBytes,
                                generations[3].SizeAfterBytes, generations[3].FragmentationAfterBytes,
                                GC.GetTotalMemory(false), Environment.WorkingSet, pauses[0].Ticks, pauses[1].Ticks));
                            previousIndex = info.Index;
                        }
                    }
                    previousPause = pause;
                    players[step] = (int) playerCount.GetValue(timing)!;
                    asyncPvs[step] = (bool) asyncFlag.GetValue(timing)!;
                    durations.CopyTo(samples[step], 0);
                }
                // Vary positions within each free tile. This is a repeatable stream of
                // dirty transforms, not human movement input or client prediction.
                for (var i = 0; i < count; i++)
                    transforms.SetLocalPosition(bodies[i], origins[i].Position + new Vector2(0.18f * MathF.Sin((step + i) * 0.2f), 0));
                for (var i = 0; i < roots.Length; i++)
                    transforms.SetLocalPosition(roots[i], new Vector2(5000 + 16 * i, 1000 + (step & 7)));
                if (turnover != 0 && step >= 0 && step % turnover == 0)
                {
                    var loadStart = Stopwatch.GetTimestamp();
                    if (replacement is { } old)
                        e.DeleteEntity(old);
                    Assert.That(loader.TryLoadGrid(map.MapId, new ResPath("/Maps/_Mono/POI/hokkaido.yml"),
                        out var grid, offset: new Vector2(3000, 7000)), Is.True);
                    replacement = grid!.Value.Owner;
                    churnTimes.Add(Stopwatch.GetElapsedTime(loadStart).TotalMilliseconds);
                    histories.Add(names.Count);
                }
                step++;
            };
            tick.AddEventHandler(loop, capture);
        });

        using var process = Process.GetCurrentProcess();
        var output = Environment.GetEnvironmentVariable("DL_LOAD_OUTPUT");
        var log = pair.ServerLogHandler;
        var writer = log.ActiveContext!;
        if (output is { Length: > 0 })
        {
            File.WriteAllText(output + ".progress", string.Empty);
            log.ActivateContext(TextWriter.Null);
        }
        try
        {
            await server.WaitRunTicks(warmup);
            // Optional control for promotion of the initial prototype and map graph.
            // Account for this intervention separately. Never used by a game server.
            var tenureWarmup = Environment.GetEnvironmentVariable("DL_LOAD_TENURE_WARMUP") == "1";
            var beforeTenure = GC.GetTotalPauseDuration();
            if (tenureWarmup)
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            var warmupCollectionMs = (GC.GetTotalPauseDuration() - beforeTenure).TotalMilliseconds;
            var initialRss = Environment.WorkingSet;
            var initialManaged = GC.GetTotalMemory(false);
            var gen0 = GC.CollectionCount(0);
            var gen1 = GC.CollectionCount(1);
            var gen2 = GC.CollectionCount(2);
            var allocated = GC.GetTotalAllocatedBytes(true);
            var pause = previousPause = GC.GetTotalPauseDuration();
            var cpu = process.TotalProcessorTime;
            var started = Stopwatch.GetTimestamp();
            // Bound the time until a logged server error is surfaced. NUnit otherwise
            // retains the entire output and the pool stores each failure until teardown.
            for (var done = 0; done < ticks; done += 300)
            {
                await server.WaitRunTicks(Math.Min(300, ticks - done));
                if (step != Math.Min(done + 300, ticks))
                    Assert.Fail($"Unexpected simulation step {step} after batch starting at {done}");
                if (log.FailingLogs.Count != 0)
                    Assert.Fail($"Server error at step {step}: {log.FailingLogs[0]}");
                if (output is { Length: > 0 })
                    File.AppendAllText(output + ".progress", JsonSerializer.Serialize(new
                    {
                        step, managed = GC.GetTotalMemory(false), rss = Environment.WorkingSet,
                        history = histories.LastOrDefault(), heap = heap.LastOrDefault(),
                    }) + Environment.NewLine);
            }
            var wall = Stopwatch.GetElapsedTime(started);
            var stats = new
            {
                ticks, warmup, workers, moving, turnover, tenureWarmup, warmupCollectionMs,
                sessions = count, frequency = Stopwatch.Frequency,
                wallMs = wall.TotalMilliseconds, cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds,
                pauseMs = (GC.GetTotalPauseDuration() - pause).TotalMilliseconds,
                allocatedBytes = GC.GetTotalAllocatedBytes(true) - allocated,
                peakBytes = process.PeakWorkingSet64,
                initialRss, finalRss = Environment.WorkingSet,
                initialManaged, finalManaged = GC.GetTotalMemory(false),
                gen0 = GC.CollectionCount(0) - gen0, gen1 = GC.CollectionCount(1) - gen1, gen2 = GC.CollectionCount(2) - gen2,
                maxPauseSumPerTickMs = TimeSpan.FromTicks(pauseTicks.Max()).TotalMilliseconds,
            };
            TestContext.Out.WriteLine("HOKKAIDO_PROFILE " + JsonSerializer.Serialize(stats));
            if (output is { Length: > 0 })
                File.WriteAllText(output, JsonSerializer.Serialize(new { stats, phases, elapsed, samples, players, asyncPvs, pauseTicks, heap, churnTimes, histories }));
        }
        finally
        {
            log.ActivateContext(writer);
            await server.WaitPost(() => tick.RemoveEventHandler(loop, capture));
        }

        Assert.That(step, Is.EqualTo(ticks));
        Assert.That(churnTimes.Count, Is.EqualTo(turnover == 0 ? 0 : (ticks + turnover - 1) / turnover));
        Assert.That(players, Is.All.EqualTo(count));
        Assert.That(elapsed, Is.All.GreaterThan(0));
        Assert.That(asyncPvs, Is.All.True);
        await server.WaitAssertion(() =>
        {
            var e = server.EntMan;
            for (var i = 0; i < count; i++)
            {
                Assert.That(sessions[i].AttachedEntity, Is.EqualTo(bodies[i]));
                Assert.That(e.GetComponent<TransformComponent>(bodies[i]).ParentUid, Is.EqualTo(origins[i].EntityId));
                Assert.That(e.GetComponent<TransformComponent>(bags[i]).ParentUid, Is.EqualTo(bodies[i]));
                Assert.That(e.GetComponent<StorageComponent>(bags[i]).Container.Contains(pens[i]), Is.True);
            }
        });
        await pair.CleanReturnAsync();
    }
}
