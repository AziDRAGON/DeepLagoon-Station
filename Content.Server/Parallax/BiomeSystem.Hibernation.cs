using System.Linq;
using Content.Server._DeepLagoon.Voyages;
using Content.Shared.Parallax.Biomes;

namespace Content.Server.Parallax;

public sealed partial class BiomeSystem
{
    // Explicit generation/preload work is still allowed to finish. Empty retained
    // surfaces need neither observer streaming nor repeated chunk unload requests:
    // their complete state is persisted by the sector system instead.
    private bool IdleSavedSurface(EntityUid uid) => EntityManager.System<SectorExpeditionSystem>().SuspendPlanetStreaming(uid);

    internal bool CanPersistRuntimeBiome(EntityUid uid)
    {
        if (!TryComp<BiomeComponent>(uid, out var biome)) return true;
        return _loadingChunk?.Request.Biome != biome && _unloadingChunk?.Request.Biome != biome &&
               _markerScan?.Request.Biome != biome && !_markerChunks.ContainsKey(biome) &&
               !_pendingMarkerPreloads.Keys.Any(request => request.Biome == biome);
    }

    // An interrupted unload waits for the next visit. Idle surfaces suppress streaming,
    // so waiting for this set to drain before saving would keep them resident forever.
    internal List<Vector2i> CaptureResumingChunks(EntityUid uid)
    {
        var biome = Comp<BiomeComponent>(uid);
        return _resumingChunks.Where(r => r.Biome == biome).Select(r => r.Chunk).ToList();
    }

    internal void RestoreResumingChunks(EntityUid uid, List<Vector2i> chunks)
    {
        var biome = Comp<BiomeComponent>(uid);
        var grid = Comp<Robust.Shared.Map.Components.MapGridComponent>(uid);
        foreach (var chunk in chunks)
            _resumingChunks.Add(new ChunkRequest(uid, biome, grid, chunk));
    }

    /// <summary>Rebuild indexes without rerunning MapInit, templates or loot generation.</summary>
    internal IEnumerable<bool> RestoreRuntimeBiomeTracking(EntityUid uid)
    {
        if (!TryComp<BiomeComponent>(uid, out var biome)) yield break;
        foreach (var entities in biome.LoadedEntities.Values)
            foreach (var (entity, tile) in entities)
            {
                if (!TerminatingOrDeleted(entity)) _generatedEntityTiles[entity] = (biome, tile);
                // Do not infer an "unchanged scenery" baseline from restored objects:
                // an already damaged/mined object must never become fresh scenery.
                yield return true;
            }
    }
}
