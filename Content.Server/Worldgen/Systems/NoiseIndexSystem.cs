using System.Numerics;
using Content.Server.Worldgen.Components;
using Content.Server.Worldgen.Prototypes;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;

namespace Content.Server.Worldgen.Systems;

/// <summary>
///     This handles the noise index.
/// </summary>
public sealed partial class NoiseIndexSystem : EntitySystem
{
    [Dependency] private IPrototypeManager _prototype = default!;
    [Dependency] private IRobustRandom _random = default!;

    /// <summary>
    ///     Gets a particular noise channel from the index on the given entity.
    /// </summary>
    /// <param name="holder">The holder of the index</param>
    /// <param name="protoId">The channel prototype ID</param>
    /// <returns>An initialized noise generator</returns>
    public NoiseGenerator Get(EntityUid holder, string protoId)
    {
        var idx = EnsureComp<NoiseIndexComponent>(holder);
        if (idx.Generators.TryGetValue(protoId, out var generator))
            return generator;
        var proto = _prototype.Index<NoiseChannelPrototype>(protoId);
        var seed = TryComp<WorldChunkComponent>(holder, out var chunk) &&
                   TryComp<WorldControllerComponent>(chunk.Map, out var world) &&
                   world.ChunkNoiseSeed is { } mapSeed && world.ChunkProto.Id == "WorldChunk" &&
                   MetaData(holder).EntityPrototype?.ID == "WorldChunk"
            ? ChannelSeed(mapSeed, chunk.Coordinates, protoId)
            : _random.Next();
        var gen = new NoiseGenerator(proto, seed);
        idx.Generators[protoId] = gen;
        return gen;
    }

    // FNV-1a incorporates the channel name without depending on the process's
    // randomized string hash. Visiting cells or channels in a different order
    // must not change the selected biome or the density values on a revisit.
    private static int ChannelSeed(int mapSeed, Vector2i cell, string channel)
    {
        unchecked
        {
            var hash = (2166136261u ^ (uint)mapSeed) * 16777619u;
            hash = (hash ^ (uint)cell.X) * 16777619u;
            hash = (hash ^ (uint)cell.Y) * 16777619u;
            foreach (var c in channel)
                hash = (hash ^ c) * 16777619u;
            return (int)(hash & int.MaxValue);
        }
    }

    /// <summary>
    ///     Attempts to evaluate the given noise channel using the generator on the given entity.
    /// </summary>
    /// <param name="holder">The holder of the index</param>
    /// <param name="protoId">The channel prototype ID</param>
    /// <param name="coords">The coordinates to evaluate at</param>
    /// <returns>The result of evaluation</returns>
    public float Evaluate(EntityUid holder, string protoId, Vector2 coords)
    {
        var gen = Get(holder, protoId);
        return gen.Evaluate(coords);
    }
}

