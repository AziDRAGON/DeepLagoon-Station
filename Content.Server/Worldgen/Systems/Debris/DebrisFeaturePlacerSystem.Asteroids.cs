using System.Numerics;
using Content.Server._DeepLagoon.SpaceChunks;
using Content.Server._DeepLagoon.SpaceEnvironment;
using Content.Server._NF.Worldgen.Components.Debris;
using Content.Server.Worldgen.Components;
using Content.Server.Worldgen.Components.Debris;
using Robust.Shared.Configuration;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server.Worldgen.Systems.Debris;

// Server-only markers are inherited by the actual grids, independent of their
// current worldgen owner. ECS counts include paused and retiring instances.
[RegisterComponent]
public sealed partial class WorldgenAsteroidComponent : Component;

[RegisterComponent]
public sealed partial class WorldgenWreckComponent : Component;

public sealed partial class DebrisFeaturePlacerSystem
{
    [Dependency] private IConfigurationManager _config = default!;
    [Dependency] private IPrototypeManager _prototypes = default!;
    [Dependency] private IGameTiming _clock = default!;

    private readonly record struct DeferredAsteroid(EntityUid Chunk, EntityUid Map, Vector2 Point, string Prototype);
    private readonly Dictionary<EntityUid, (LinkedListNode<EntityUid> Node, Queue<DeferredAsteroid> Rolls)> _deferredAsteroids = new();
    private readonly LinkedList<EntityUid> _waitingControllers = new();
    private TimeSpan _nextLimitLog;
    private int _limit;

    public int ResidentAsteroids => Count<WorldgenAsteroidComponent>() + Count<SpaceChromiteAsteroidComponent>();
    public int ResidentWrecks => Count<WorldgenWreckComponent>() + Count<SpaceBlueWreckComponent>() +
                                 Count<SpaceDerelictComponent>();

    private void InitializeAsteroidLimit()
    {
        Subs.CVar(_config, SpaceChunkCVars.AsteroidLimit, value => _limit = Math.Max(0, value), true);
        SubscribeLocalEvent<DebrisFeaturePlacerControllerComponent, ComponentShutdown>(OnPlacerShutdown);
    }

    private void OnPlacerShutdown(EntityUid uid, DebrisFeaturePlacerControllerComponent component, ComponentShutdown args)
        => CancelDeferredAsteroids(uid);

    private void CancelDeferredAsteroids(EntityUid controller)
    {
        if (_deferredAsteroids.Remove(controller, out var waiting))
            _waitingControllers.Remove(waiting.Node);
    }

    public bool CanGenerateAsteroid()
    {
        var count = ResidentAsteroids;
        if (count < _limit)
            return true;

        if (_clock.RealTime >= _nextLimitLog)
        {
            _nextLimitLog = _clock.RealTime + TimeSpan.FromMinutes(1);
            _sawmill.Info($"Asteroid generation paused: resident={count} limit={_limit} wrecks={ResidentWrecks} deferred_chunks={_deferredAsteroids.Count}");
        }
        return false;
    }

    private bool DeferAsteroid(EntityUid controller, EntityUid chunk, EntityUid map, Vector2 point, string prototype)
    {
        if (ResidentAsteroids < _limit ||
            !HasComp<WorldgenAsteroidComponent>(_prototypes.Index<EntityPrototype>(prototype)) ||
            CanGenerateAsteroid())
            return false;

        // Preserve the original roll. Never keep or lock a world chunk just to spawn new debris.
        if (!_deferredAsteroids.TryGetValue(controller, out var waiting))
            _deferredAsteroids.Add(controller, waiting = (_waitingControllers.AddLast(controller), new()));
        waiting.Rolls.Enqueue(new(chunk, map, point, prototype));
        return true;
    }

    public override void Update(float frameTime)
    {
        // At most one delayed placement per tick, including after a large unload.
        if (_waitingControllers.First is not { } node || !CanGenerateAsteroid())
            return;

        // Rotate even when a map is paused or waiting for a saved region.
        // Unloading a controller removes its node and all rolls in O(1).
        _waitingControllers.RemoveFirst();
        _waitingControllers.AddLast(node);
        var controller = node.Value;
        var queue = _deferredAsteroids[controller].Rolls;
        var request = queue.Peek();

        if (!TryComp<DebrisFeaturePlacerControllerComponent>(controller, out var placer) ||
            !HasComp<LoadedChunkComponent>(request.Chunk) ||
            !TryComp<WorldChunkComponent>(request.Chunk, out var world) || world.Map != request.Map ||
            !TryComp<MapComponent>(request.Map, out var map) ||
            TerminatingOrDeleted(controller) || TerminatingOrDeleted(request.Chunk))
        {
            CancelDeferredAsteroids(controller);
            return;
        }
        if (map.MapPaused || EntityManager.System<SpaceChunkSystem>().DeferWorldgen(request.Chunk))
            return;

        queue.Dequeue();
        if (queue.Count == 0)
            CancelDeferredAsteroids(controller);
        if (placer.OwnedDebris.ContainsKey(request.Point) ||
            HasCollisions(map.MapId, Box2.UnitCentered.Enlarged(placer.SafetyZoneRadius).Translated(request.Point)))
            return;

        // Probability carvers already accepted this placement on the original roll.
        SpawnDebris(controller, placer, request.Point, new EntityCoordinates(request.Map, request.Point), request.Prototype);
    }

    private static void ReleaseSlot(DebrisFeaturePlacerControllerComponent placer, Vector2 key, EntityUid uid)
    {
        if (placer.OwnedDebris.TryGetValue(key, out var owner) && owner == uid)
            placer.OwnedDebris.Remove(key);
    }

    private static void RegisterSlot(EntityUid controller, DebrisFeaturePlacerControllerComponent placer,
        EntityUid uid, OwnedDebrisComponent owned, Vector2 key)
    {
        // Tables and moving grids can occupy the same point. Keep both sides
        // consistent so that shutdown cannot orphan a grid or erase a neighbour.
        while (placer.OwnedDebris.ContainsKey(key))
            key.X = MathF.BitIncrement(key.X);
        placer.OwnedDebris.Add(key, uid);
        owned.OwningController = controller;
        owned.LastKey = key;
    }

    private void SpawnDebris(EntityUid controller, DebrisFeaturePlacerControllerComponent placer,
        Vector2 point, EntityCoordinates coordinates, string prototype)
    {
        var spawned = Spawn(prototype, coordinates);
        foreach (var grid in ResolveSpawnedDebris(spawned))
        {
            RegisterSlot(controller, placer, grid, EnsureComp<OwnedDebrisComponent>(grid), point);
            EnsureComp<SpaceDebrisComponent>(grid);
        }
    }
}
