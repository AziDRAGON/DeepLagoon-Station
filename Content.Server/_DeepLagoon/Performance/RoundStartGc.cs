using System.Runtime;
using Robust.Shared.Configuration;
using Robust.Shared.Log;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Content.Server._DeepLagoon.Performance;

[CVarDefs]
public static class RoundStartGc
{
    public static readonly CVarDef<int> ThresholdMiB = CVarDef.Create(
        "game.round_start_gc_gen1_mib", 128, CVar.SERVERONLY,
        "Run one blocking collection before spawning if a map load left this many MiB in Gen1. Zero disables it.");

    internal static bool ShouldCollect(int thresholdMiB, long initialIndex, long index, long size, long fragmented)
    {
        return thresholdMiB > 0 && index > initialIndex && size - fragmented >= (long) thresholdMiB * 1024 * 1024;
    }

    // Map initialization leaves a large cohort of long-lived entities in the young generations.
    // Promote it at the loading boundary. Never schedule a deferred collection during play.
    internal static void BeforeSpawn(int thresholdMiB, long initialIndex, ISawmill log)
    {
        if (thresholdMiB <= 0 || !GCSettings.IsServerGC || GCSettings.LatencyMode == GCLatencyMode.NoGCRegion)
            return;

        var before = GC.GetGCMemoryInfo();
        var young = before.GenerationInfo[1];
        if (!ShouldCollect(thresholdMiB, initialIndex, before.Index, young.SizeAfterBytes, young.FragmentationAfterBytes))
            return;

        var pause = GC.GetTotalPauseDuration();
        var start = Stopwatch.GetTimestamp();
        // A request for Gen1 can return while a background GC is still running, leaving
        // the entire cohort in Gen1. Wait at this boundary, without forcing LOH compaction.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
        var elapsed = Stopwatch.GetElapsedTime(start);
        var paused = GC.GetTotalPauseDuration() - pause;
        var after = GC.GetGCMemoryInfo(GCKind.FullBlocking);
        log.Info($"Round pre-spawn GC: elapsed_ms={elapsed.TotalMilliseconds:F2} pause_ms={paused.TotalMilliseconds:F2} " +
                 $"previous_gc={before.Index} gen1_live_estimate={young.SizeAfterBytes - young.FragmentationAfterBytes} " +
                 $"blocking_gc={after.Index} gen1_before={after.GenerationInfo[1].SizeBeforeBytes} " +
                 $"gen1_after={after.GenerationInfo[1].SizeAfterBytes} promoted_bytes={after.PromotedBytes}");
    }
}
