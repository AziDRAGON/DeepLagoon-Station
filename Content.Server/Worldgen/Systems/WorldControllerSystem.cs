using System.Linq;
using Content.Server._Mono.Worldgen.Components;
using Content.Server.Power.Components;
using Content.Server.Worldgen.Components;
using Content.Shared.Ghost;
using Content.Shared.Mind.Components;
using JetBrains.Annotations;
using Robust.Server.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Timing;

// Mono maint note - this system no longer exists upstream and // Mono comments are not a requirement for that reason
namespace Content.Server.Worldgen.Systems;

/// <summary>
///     This handles putting together chunk entities and notifying them about important changes.
/// </summary>
public sealed partial class WorldControllerSystem : EntitySystem
{
    [Dependency] private TransformSystem _xformSys = default!;
    [Dependency] private IGameTiming _gameTiming = default!;
    [Dependency] private ILogManager _logManager = default!;
    [Dependency] private MetaDataSystem _metaData = default!;
    [Dependency] private SharedPhysicsSystem _physics = default!;

    // <Mono>
    private const int PlayerLoadRadius = 2;
    private float _updateInterval = 1f;
    private float _updateAccumulator = 0f;
    private Dictionary<EntityUid, Dictionary<Vector2i, List<EntityUid>>> _chunksToLoad = new();
    // </Mono>
    private const int MaxPooledLoaderLists = 4096;

    private readonly Stack<List<EntityUid>> _chunkLoaderPool = new();
    private readonly HashSet<Vector2i> _predictiveCells = new();
    private readonly HashSet<(EntityUid Map, Vector2i Cell)> _immediateCells = new();
    private readonly Queue<(EntityUid Map, Vector2i Cell)> _pendingChunks = new();

    private ISawmill _sawmill = default!;

    /// <inheritdoc />
    public override void Initialize()
    {
        _sawmill = _logManager.GetSawmill("world");
        SubscribeLocalEvent<LoadedChunkComponent, ComponentStartup>(OnChunkLoadedCore);
        SubscribeLocalEvent<LoadedChunkComponent, ComponentShutdown>(OnChunkUnloadedCore);
        SubscribeLocalEvent<WorldChunkComponent, ComponentShutdown>(OnChunkShutdown);
        InitializeMonolithWorldgen();
    }

    /// <summary>
    ///     Handles deleting chunks properly.
    /// </summary>
    private void OnChunkShutdown(EntityUid uid, WorldChunkComponent component, ComponentShutdown args)
    {
        _unneededSince.Remove(uid);
        if (!TryComp<WorldControllerComponent>(component.Map, out var controller))
            return;

        if (HasComp<LoadedChunkComponent>(uid))
        {
            var ev = new WorldChunkUnloadedEvent(uid, component.Coordinates);
            RaiseLocalEvent(component.Map, ref ev);
            RaiseLocalEvent(uid, ref ev, broadcast: true);
        }

        if (controller.Chunks.TryGetValue(component.Coordinates, out var current) && current == uid)
            controller.Chunks.Remove(component.Coordinates);
    }

    private List<EntityUid> RentChunkLoaderList()
    {
        if (_chunkLoaderPool.TryPop(out var list))
            return list;

        return new List<EntityUid>(4);
    }

    private void ResetChunkDemand()
    {
        foreach (var chunks in _chunksToLoad.Values)
        {
            foreach (var loaders in chunks.Values)
            {
                if (_chunkLoaderPool.Count >= MaxPooledLoaderLists)
                    break;

                loaders.Clear();
                _chunkLoaderPool.Push(loaders);
            }
        }

        _chunksToLoad.Clear();
        _immediateCells.Clear();
    }

    /// <summary>
    ///     Handles the inner logic of loading a chunk, i.e. events.
    /// </summary>
    private void OnChunkLoadedCore(EntityUid uid, LoadedChunkComponent component, ComponentStartup args)
    {
        if (!TryComp<WorldChunkComponent>(uid, out var chunk))
            return;

        var ev = new WorldChunkLoadedEvent(uid, chunk.Coordinates);
        RaiseLocalEvent(chunk.Map, ref ev);
        RaiseLocalEvent(uid, ref ev, broadcast: true);
        //_sawmill.Debug($"Loaded chunk {ToPrettyString(uid)} at {chunk.Coordinates}");
    }

    /// <summary>
    ///     Handles the inner logic of unloading a chunk, i.e. events.
    /// </summary>
    private void OnChunkUnloadedCore(EntityUid uid, LoadedChunkComponent component, ComponentShutdown args)
    {
        if (!TryComp<WorldChunkComponent>(uid, out var chunk))
            return;

        if (Terminating(uid))
            return; // SAFETY: This is in case a loaded chunk gets deleted, to avoid double unload.

        chunk.LastUnload = _gameTiming.RealTime;
        var ev = new WorldChunkUnloadedEvent(uid, chunk.Coordinates);
        if (!TerminatingOrDeleted(chunk.Map))
            RaiseLocalEvent(chunk.Map, ref ev);
        RaiseLocalEvent(uid, ref ev);
        //_sawmill.Debug($"Unloaded chunk {ToPrettyString(uid)} at {coords}");
    }

    /// <inheritdoc />
    public override void Update(float frameTime)
    {
        EvictUnusedChunks(_gameTiming.RealTime);
        _updateAccumulator += frameTime;
        var adaptive = EntityManager.System<Content.Server._DeepLagoon.Performance.AdaptiveLoadSystem>();
        var interval = _updateInterval / (float)adaptive.BackgroundFactor;
        if (_adaptiveWorldgenInterval > 0 && _adaptiveWorldgenInterval != interval)
            _updateAccumulator = Math.Min(_updateAccumulator, interval);
        _adaptiveWorldgenInterval = interval;
        if (_updateAccumulator < interval)
        {
            if (EntityManager.System<Content.Server._DeepLagoon.SpaceChunks.SpaceChunkSystem>().Enabled)
                LoadPendingChunks();
            else
                _pendingChunks.Clear();
            return;
        }
        _updateAccumulator -= interval;
        if (adaptive.Enabled) _updateAccumulator = Math.Min(_updateAccumulator, interval);

        //there was a to-do here about every frame alloc but it turns out it's a nothing burger here.
        ResetChunkDemand();

        var controllerEnum = EntityQueryEnumerator<WorldControllerComponent>();
        while (controllerEnum.MoveNext(out var uid, out _))
        {
            _chunksToLoad[uid] = new Dictionary<Vector2i, List<EntityUid>>();
        }

        if (_chunksToLoad.Count == 0 && EntityManager.Count<LoadedChunkComponent>() == 0)
            return;

        CollectActiveHelmGrids();

        var loaderEnum = EntityQueryEnumerator<WorldLoaderComponent, TransformComponent>();

        while (loaderEnum.MoveNext(out var uid, out var worldLoader, out var xform))
        {
            if (worldLoader.Disabled) // Frontier: disable world loading
                continue; // Frontier

            if (IsIdleHelm(uid, xform))
                continue;

            // Mono edit
            TryAddChunkLoader(uid, xform, (int) Math.Ceiling(worldLoader.Radius / (float) WorldGen.ChunkSize) + 1);
        }

        var mindEnum = EntityQueryEnumerator<MindContainerComponent, TransformComponent>();
        var chunkLoaderEnum = EntityQueryEnumerator<ChunkLoaderComponent, TransformComponent>();
        var ghostQuery = GetEntityQuery<GhostComponent>();

        // Mindful entities get special privilege as they're always a player and we don't want the illusion being broken around them.
        while (mindEnum.MoveNext(out var uid, out var mind, out var xform))
        {
            if (!mind.HasMind)
                continue;

            if (ghostQuery.HasComponent(uid))
                continue;

            // Mono edit
            TryAddChunkLoader(uid, xform, PlayerLoadRadius);
        }

        // Mono edit - Component for loading chunks.
        while (chunkLoaderEnum.MoveNext(out var uid, out var load, out var xform))
        {
            if (load.RequirePower && TryComp<ApcPowerReceiverComponent>(uid, out var receiver))
            {
                if (!receiver.Powered)
                    continue;
            }

            TryAddChunkLoader(uid, xform, (int) Math.Ceiling(load.LoadingDistance / (float) WorldGen.ChunkSize) + 1);
        }
        // Mono edit end.

        var loadedEnum = EntityQueryEnumerator<LoadedChunkComponent, WorldChunkComponent>();
        var chunksUnloaded = 0;

        // Make sure these chunks get unloaded at the end of the tick.
        while (loadedEnum.MoveNext(out var uid, out var loaded, out var chunk))
        {
            var hasController = _chunksToLoad.TryGetValue(chunk.Map, out var demand);
            var needed = demand?.ContainsKey(chunk.Coordinates) == true;
            if (!needed)
                loaded.Loaders = null;

            if (!hasController || ShouldUnload(uid, needed))
            {
                _unneededSince.Remove(uid);
                RemCompDeferred<LoadedChunkComponent>(uid);
                chunksUnloaded++;
            }
        }

        if (chunksUnloaded > 0)
            _sawmill.Debug($"Queued {chunksUnloaded} chunks for unload.");

        LogChunkCount();

        if (_chunksToLoad.All(x => x.Value.Count == 0))
            return;

        var startTime = _gameTiming.RealTime;
        var count = 0;
        var loadedQuery = GetEntityQuery<LoadedChunkComponent>();
        var controllerQuery = GetEntityQuery<WorldControllerComponent>();
        var streaming = EntityManager.System<Content.Server._DeepLagoon.SpaceChunks.SpaceChunkSystem>().Enabled;
        _pendingChunks.Clear();
        foreach (var (map, chunks) in _chunksToLoad)
        {
            var controller = controllerQuery.GetComponent(map);
            foreach (var (chunk, loaders) in chunks)
            {
                // Refresh resident demand immediately. New generation is bounded
                // separately so lookahead cannot generate an entire flight path
                // in one frame. Nearby cells always precede distant prefetch.
                if (streaming && (!controller.Chunks.TryGetValue(chunk, out var existing) || !loadedQuery.HasComponent(existing)))
                {
                    if (_immediateCells.Contains((map, chunk))) _pendingChunks.Enqueue((map, chunk));
                    continue;
                }
                var ent = GetOrCreateChunk(chunk, map, controller); // Ensure everything loads.
                LoadedChunkComponent? c = null;
                if (ent is not null && !loadedQuery.TryGetComponent(ent.Value, out c))
                {
                    c = AddComp<LoadedChunkComponent>(ent.Value);
                    count += 1;
                }

                if (c is not null)
                {
                    c.Loaders ??= new List<EntityUid>(loaders.Count);
                    c.Loaders.Clear();
                    c.Loaders.AddRange(loaders);
                }
            }
        }

        if (streaming)
        {
            foreach (var (map, chunks) in _chunksToLoad)
            {
                var controller = controllerQuery.GetComponent(map);
                foreach (var chunk in chunks.Keys)
                    if (!_immediateCells.Contains((map, chunk)) &&
                        (!controller.Chunks.TryGetValue(chunk, out var existing) || !loadedQuery.HasComponent(existing)))
                        _pendingChunks.Enqueue((map, chunk));
            }
            LoadPendingChunks();
        }

        if (count > 0)
        {
            var timeSpan = _gameTiming.RealTime - startTime;
            _sawmill.Debug($"Loaded {count} chunks in {timeSpan.TotalMilliseconds:N2}ms.");
        }
    }

    private void LoadPendingChunks()
    {
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        for (var processed = 0; processed < 4 && _pendingChunks.TryDequeue(out var pending); processed++)
        {
            if (!_chunksToLoad.TryGetValue(pending.Map, out var demand) || !demand.TryGetValue(pending.Cell, out var loaders) ||
                TerminatingOrDeleted(pending.Map) || !TryComp<WorldControllerComponent>(pending.Map, out var controller)) continue;
            if (GetOrCreateChunk(pending.Cell, pending.Map, controller) is not { } uid) continue;
            var loaded = EnsureComp<LoadedChunkComponent>(uid);
            loaded.Loaders ??= new List<EntityUid>(loaders.Count);
            loaded.Loaders.Clear(); loaded.Loaders.AddRange(loaders);
            // A single native generation step is atomic. Stop between cells;
            // never accumulate missed work into a catch-up burst.
            if (System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 1) break;
        }
    }

    public bool TryGetExistingChunk(
    Vector2i chunk,
    WorldControllerComponent controller,
    out EntityUid entity)
    {
        return controller.Chunks.TryGetValue(chunk, out entity);
    }

    /// <summary>
    ///     Attempts to get a chunk, creating it if it doesn't exist.
    /// </summary>
    /// <param name="chunk">Chunk coordinates to get the chunk entity for.</param>
    /// <param name="map">Map the chunk is in.</param>
    /// <param name="controller">The controller this chunk belongs to.</param>
    /// <returns>A chunk, if available.</returns>
    [Pure]
    public EntityUid? GetOrCreateChunk(Vector2i chunk, EntityUid map, WorldControllerComponent? controller = null)
    {
        if (!Resolve(map, ref controller))
            throw new Exception($"Tried to use {ToPrettyString(map)} as a world map, without actually being one.");

        if (controller.Chunks.TryGetValue(chunk, out var ent))
            return ent;
        return CreateChunkEntity(chunk, map, controller);
    }

    /// <summary>
    ///     Constructs a new chunk entity, attaching it to the map.
    /// </summary>
    /// <param name="chunkCoords">The coordinates the new chunk should be initialized for.</param>
    /// <param name="map"></param>
    /// <param name="controller"></param>
    /// <returns></returns>
    private EntityUid CreateChunkEntity(Vector2i chunkCoords, EntityUid map, WorldControllerComponent controller)
    {
        var chunk = Spawn(controller.ChunkProto, MapCoordinates.Nullspace);
        StartupChunkEntity(chunk, chunkCoords, map, controller);
        _metaData.SetEntityName(chunk, $"Chunk {chunkCoords.X}/{chunkCoords.Y}");
        return chunk;
    }

    private void StartupChunkEntity(EntityUid chunk, Vector2i coords, EntityUid map,
        WorldControllerComponent controller)
    {
        if (!TryComp<WorldChunkComponent>(chunk, out var chunkComponent))
        {
            _sawmill.Error($"Chunk {ToPrettyString(chunk)} is missing WorldChunkComponent.");
            return;
        }

        ref var chunks = ref controller.Chunks;

        chunks[coords] = chunk; // Add this entity to chunk index.
        chunkComponent.Coordinates = coords;
        chunkComponent.Map = map;
        if (controller.ChunkProto.Id == "WorldChunk")
        {
            controller.ChunkNoiseSeed ??= _chunkRandom.Next();
            _chunkChecks.Enqueue((chunk, _gameTiming.RealTime + EmptyChunkGrace));
        }
        var ev = new WorldChunkAddedEvent(chunk, coords);
        RaiseLocalEvent(map, ref ev, broadcast: true);
    }

    /// <summary>
    /// Mono edit - This method will try to add entity to LoadedChunkComponent. If it fails - method returns False.
    /// </summary>
    /// <param name="uid"></param>
    /// <param name="xform"></param>
    /// <param name="_chunksToLoad"></param>
    /// <param name="radius"></param>
    /// <returns></returns>
    private bool TryAddChunkLoader(
        EntityUid uid,
        TransformComponent xform,
        int radius)
    {
        var mapOrNull = xform.MapUid;
        if (mapOrNull is null)
            return false;

        var map = mapOrNull.Value;
        if (!_chunksToLoad.TryGetValue(map, out var set))
            return false;

        var wc = _xformSys.GetWorldPosition(xform);
        // Mono - load ahead a little
        var mapVel = _physics.GetMapLinearVelocity(uid, xform: xform);
        var lookahead = EntityManager.System<Content.Server._DeepLagoon.SpaceChunks.SpaceChunkSystem>().Lookahead;
        var samples = Math.Clamp((int)MathF.Ceiling(mapVel.Length() * lookahead / WorldGen.ChunkSize), 1, 64);
        _predictiveCells.Clear();
        for (var sample = 0; sample <= samples; sample++)
        {
            var coords = WorldGen.WorldToChunkCoords(wc + mapVel * (lookahead * sample / samples));
            var chunks = new GridPointsNearEnumerator(coords.Floored(), radius);

            while (chunks.MoveNext(out var chunk))
            {
                if (sample == 0) _immediateCells.Add((map, chunk.Value));
                if (!_predictiveCells.Add(chunk.Value)) continue;
                if (!set.TryGetValue(chunk.Value, out var loaders))
                {
                    loaders = RentChunkLoaderList();
                    set[chunk.Value] = loaders;
                }

                loaders.Add(uid);
            }
        }

        return true;
    }
}

/// <summary>
///     A directed event fired when a chunk is initially set up in the world. The chunk is not loaded at this point.
/// </summary>
[ByRefEvent]
[PublicAPI]
public readonly record struct WorldChunkAddedEvent(EntityUid Chunk, Vector2i Coords);

/// <summary>
///     A directed event fired when a chunk is loaded into the world, i.e. a player or other world loader has entered vicinity.
/// </summary>
[ByRefEvent]
[PublicAPI]
public readonly record struct WorldChunkLoadedEvent(EntityUid Chunk, Vector2i Coords);

/// <summary>
///     A directed event fired when a chunk is unloaded from the world, i.e. no world loaders remain nearby.
/// </summary>
[ByRefEvent]
[PublicAPI]
public readonly record struct WorldChunkUnloadedEvent(EntityUid Chunk, Vector2i Coords);
