using System.Collections.Generic;
using Stopwatch = System.Diagnostics.Stopwatch;
using System.Linq;
using Content.Server.Power.Components;
using Content.Server._DeepLagoon.Diagnostics;
using Content.Shared.Item.ItemToggle;
using Content.Shared.Storage.Components;
using Content.Shared.Storage.EntitySystems;
using Robust.Shared.GameObjects;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class MagnetScanLoadTest
{
    [Test, Explicit("Isolated dense deck benchmark. Run alone in Release.")]
    public async Task DenseDeckScanBursts()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        var e = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var timing = pair.Server.ResolveDependency<IGameTiming>();
            var pickup = e.System<MagnetPickupSystem>();
            var magnets = new List<MagnetPickupComponent>();
            for (var i = 0; i < 48; i++)
            {
                var uid = e.SpawnEntity("MachineOreMagnet", map.GridCoords);
                var power = e.GetComponent<ApcPowerReceiverComponent>(uid);
                power.NeedsPower = false;
                power.Powered = true;
                Assert.That(e.System<ItemToggleSystem>().TryActivate((uid, null)), Is.True);
                magnets.Add(e.GetComponent<MagnetPickupComponent>(uid));
            }

            // Non-ore items force a full traversal and must remain on deck.
            for (var i = 0; i < 4500; i++)
                e.SpawnEntity("Pen", map.GridCoords);

            // Advance deadlines instead of stepping physics with thousands of overlapping bodies.
            var period = timing.TickPeriod;
            var cycle = (int) Math.Ceiling(1d / period.TotalSeconds);
            var cycles = int.Parse(Environment.GetEnvironmentVariable("DL_MAGNET_CYCLES") ?? "6");
            Assert.That(cycles, Is.InRange(1, 120));
            var samples = new double[cycle * cycles];
            var scans = 0;
            var peak = 0;
            long allocated = 0;
            var pause = TimeSpan.Zero;
            var observed = TimeSpan.Zero;
            var maxPause = 0d;
            var collections = 0;
            var rss = 0L;
            var peakRss = 0L;
            for (var tick = -cycle; tick < samples.Length; tick++)
            {
                if (tick == 0)
                {
                    allocated = GC.GetAllocatedBytesForCurrentThread();
                    observed = pause = GC.GetTotalPauseDuration();
                    collections = GC.CollectionCount(0);
                    peakRss = rss = Environment.WorkingSet;
                }

                var due = 0;
                foreach (var magnet in magnets)
                {
                    if (magnet.NextScan <= timing.CurTime)
                        due++;
                }
                var start = Stopwatch.GetTimestamp();
                pickup.Update(0);
                if (tick >= 0)
                {
                    samples[tick] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    peak = Math.Max(peak, due);
                    scans += due;
                    if ((tick + 1) % cycle == 0)
                        peakRss = Math.Max(peakRss, Environment.WorkingSet);
                    var current = GC.GetTotalPauseDuration();
                    if (current != observed)
                    {
                        maxPause = Math.Max(maxPause,
                            PerformanceMonitorSystem.MaxPauseInInterval(current - observed, GC.GetGCMemoryInfo().PauseDurations));
                        observed = current;
                    }
                }
                foreach (var magnet in magnets)
                    magnet.NextScan -= period;
            }
            allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
            pause = GC.GetTotalPauseDuration() - pause;
            collections = GC.CollectionCount(0) - collections;
            Array.Sort(samples);
            TestContext.Out.WriteLine($"DENSE_MAGNET scans={scans} peak={peak} total_ms={samples.Sum():F2} p99_ms={samples[(int)(samples.Length * .99)]:F2} max_ms={samples[^1]:F2} bytes={allocated} pause_ms={pause.TotalMilliseconds:F2} max_observed={maxPause:F2} collections={collections} rss_start={rss} rss_peak={peakRss}");
            Assert.That(scans, Is.EqualTo(magnets.Count * cycles));
            Assert.That(peak, Is.LessThanOrEqualTo(4));
        });
        await pair.CleanReturnAsync();
    }
}
