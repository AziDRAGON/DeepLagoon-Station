using Content.Server.Worldgen.Components;
using Content.Server.Worldgen.Components.Carvers;
using Content.Server.Worldgen.Components.Debris;
using Robust.Shared.Random;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Content.Server.Worldgen.Systems;

public sealed partial class WorldControllerSystem
{
    [Dependency] private IRobustRandom _chunkRandom = default!;
    [Dependency] private IComponentFactory _chunkComponents = default!;

    // One entry per standard cell, independent of how often the cell is visited.
    // New entries and rechecks always have the same delay, so FIFO is sufficient.
    private static readonly TimeSpan EmptyChunkGrace = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ChunkCheckBudget = TimeSpan.FromMilliseconds(.125);
    private readonly Queue<(EntityUid Id, TimeSpan Due)> _chunkChecks = new();

    private void EvictUnusedChunks(TimeSpan now)
    {
        if (!_chunkChecks.TryPeek(out var first) || first.Due > now)
            return;

        var start = Stopwatch.GetTimestamp();
        for (var i = 0; i < 32 && _chunkChecks.TryPeek(out var check) && check.Due <= now; i++)
        {
            _chunkChecks.Dequeue();
            var uid = check.Id;
            if (!TerminatingOrDeleted(uid) && !EntityManager.IsQueuedForDeletion(uid) &&
                TryComp<WorldChunkComponent>(uid, out var chunk))
            {
                if (CanEvictChunk(uid, chunk, now))
                {
                    // This is an empty marker in nullspace. Finish removing it
                    // before a later request can acquire a doomed chunk UID.
                    Del(uid);
                }
                else
                    _chunkChecks.Enqueue((uid, now + EmptyChunkGrace));
            }

            if (Stopwatch.GetElapsedTime(start) >= ChunkCheckBudget)
                break;
        }
    }

    private bool CanEvictChunk(EntityUid uid, WorldChunkComponent chunk, TimeSpan now)
    {
        if (now - chunk.LastUnload < EmptyChunkGrace || HasComp<LoadedChunkComponent>(uid))
            return false;

        // World chunks live in nullspace and outlive their map. A missing map
        // releases its empty markers, but never invalidates the ownership checks.
        if (!TerminatingOrDeleted(chunk.Map))
        {
            if (!TryComp<WorldControllerComponent>(chunk.Map, out var controller) ||
                controller.ChunkProto.Id != "WorldChunk" || controller.ChunkNoiseSeed == null ||
                !controller.Chunks.TryGetValue(chunk.Coordinates, out var current) || current != uid ||
                _chunksToLoad.TryGetValue(chunk.Map, out var demand) && demand.ContainsKey(chunk.Coordinates))
                return false;
        }

        var transform = Transform(uid);
        if (transform.MapUid != null || transform.ParentUid.IsValid() || transform.ChildCount != 0 ||
            MetaData(uid).EntityPrototype is not { ID: "WorldChunk" } prototype)
            return false;

        // A null slot is a reservation for an unloaded graph. Recreating that
        // controller could spawn duplicate debris before its snapshot returns.
        if (TryComp<DebrisFeaturePlacerControllerComponent>(uid, out var placer) &&
            (placer.OwnedDebris.Count != 0 || !placer.DoSpawns))
            return false;

        foreach (var component in AllComps(uid))
        {
            if (component is MetaDataComponent or TransformComponent or WorldChunkComponent or
                NoiseIndexComponent or DebrisFeaturePlacerControllerComponent or
                SimpleDebrisSelectorComponent or NoiseDrivenDebrisSelectorComponent or NoiseRangeCarverComponent)
                continue;

            // Only marker defaults and the reproducible biome components above
            // can be rebuilt. A mod adding any other state opts the cell out.
            if (!prototype.Components.ContainsKey(_chunkComponents.GetRegistration(component.GetType()).Name))
                return false;
        }
        return true;
    }
}
