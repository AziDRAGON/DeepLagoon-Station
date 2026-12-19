using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using Content.Shared.Inventory;
using Content.Shared.Storage;
using Robust.Server;
using Robust.Shared;
using Robust.Shared.Containers;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.Enums;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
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
    [Test, Explicit("Run alone in Release. DL_LOAD_OUTPUT optionally stores raw stopwatch samples.")]
    public async Task Hokkaido64Sessions()
    {
        const int count = 64;
        const int warmup = 150;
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

        var bodies = new EntityUid[count];
        var bags = new EntityUid[count];
        var pens = new EntityUid[count];
        var origins = new EntityCoordinates[count];
        var samples = new long[ticks][];
        var elapsed = new long[ticks];
        var players = new int[ticks];
        var asyncPvs = new bool[ticks];
        var step = -warmup;
        object loop = null!;
        EventInfo tick = null!;
        EventHandler<FrameEventArgs> capture = null!;
        string[] phases = null!;

        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(CVars.ThreadParallelCount, workers);
            Assert.That(server.ResolveDependency<IParallelManager>().ParallelProcessCount, Is.EqualTo(workers));
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, true);
            Assert.That(server.CfgMan.GetCVar(CVars.NetTickrate), Is.EqualTo(30));
            server.ResolveDependency<IRobustRandom>().SetSeed(240);
            var e = server.EntMan;
            var loader = e.System<MapLoaderSystem>();
            var maps = e.System<SharedMapSystem>();
            var transforms = e.System<SharedTransformSystem>();
            var inventory = e.System<InventorySystem>();
            var containers = e.System<SharedContainerSystem>();
            for (var side = 0; side < 2; side++)
            {
                Assert.That(loader.TryLoadGrid(map.MapId, new ResPath("/Maps/_Mono/POI/hokkaido.yml"),
                    out var grid, offset: new Vector2(1676 + 400 * side, 5505)), Is.True);
                var (uid, gridComp) = grid!.Value;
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

            // Read the engine's private telemetry here only. Avoid synchronous test-thread
            // round trips and log/file writes inside the measured window.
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
                    players[step] = (int) playerCount.GetValue(timing)!;
                    asyncPvs[step] = (bool) asyncFlag.GetValue(timing)!;
                    durations.CopyTo(samples[step], 0);
                }
                // Vary positions within each free tile. This is a repeatable stream of
                // dirty transforms, not human movement input or client prediction.
                for (var i = 0; i < count; i++)
                    transforms.SetLocalPosition(bodies[i], origins[i].Position + new Vector2(0.18f * MathF.Sin((step + i) * 0.2f), 0));
                step++;
            };
            tick.AddEventHandler(loop, capture);
        });

        using var process = Process.GetCurrentProcess();
        try
        {
            await server.WaitRunTicks(warmup);
            var allocated = GC.GetTotalAllocatedBytes(true);
            var pause = GC.GetTotalPauseDuration();
            var cpu = process.TotalProcessorTime;
            var started = Stopwatch.GetTimestamp();
            await server.WaitRunTicks(ticks);
            var wall = Stopwatch.GetElapsedTime(started);
            var stats = new
            {
                ticks, warmup, workers, sessions = count, frequency = Stopwatch.Frequency,
                wallMs = wall.TotalMilliseconds, cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds,
                pauseMs = (GC.GetTotalPauseDuration() - pause).TotalMilliseconds,
                allocatedBytes = GC.GetTotalAllocatedBytes(true) - allocated,
                peakBytes = process.PeakWorkingSet64,
            };
            TestContext.Out.WriteLine("HOKKAIDO_PROFILE " + JsonSerializer.Serialize(stats));
            if (Environment.GetEnvironmentVariable("DL_LOAD_OUTPUT") is { Length: > 0 } path)
                File.WriteAllText(path, JsonSerializer.Serialize(new { stats, phases, elapsed, samples, players, asyncPvs }));
        }
        finally
        {
            await server.WaitPost(() => tick.RemoveEventHandler(loop, capture));
        }

        Assert.That(step, Is.EqualTo(ticks));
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
