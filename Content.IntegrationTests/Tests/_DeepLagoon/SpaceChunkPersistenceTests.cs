using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Text.Json;
using Stopwatch = System.Diagnostics.Stopwatch;
using Content.IntegrationTests.Pair;
using Content.Server._DeepLagoon.Cleanup;
using Content.Server._DeepLagoon.Salvage;
using Content.Server._DeepLagoon.SpaceChunks;
using Content.Server.Shuttles.Components;
using Content.Server.Shuttles.Systems;
using Content.Shared._DeepLagoon.SpaceEnvironment;
using Content.Shared._Goobstation.Dash;
using Content.Shared._Mono.VendingMachine;
using Content.Shared.Weapons.Ranged.Components;
using Content.Shared.Actions;
using Content.Shared.Damage;
using Content.Shared.Damage.Systems;
using Content.Shared.Doors;
using Content.Shared.Doors.Components;
using Content.Shared.Doors.Systems;
using Content.Shared.Power.Components;
using Content.Shared.Salvage;
using Content.Shared.Shuttles.Components;
using Content.Shared.Shuttles.Systems;
using Content.Shared.Timing;
using Content.Shared.Stacks;
using Content.Shared.Storage;
using Robust.Shared.Audio.Components;
using Robust.Shared.Configuration;
using Robust.Shared.ContentPack;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Timing;
using Robust.Shared.Log;
using Robust.UnitTesting;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed partial class SpaceChunkPersistenceTests : RobustIntegrationTest
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    // Reuse the loaded prototype/serializer graph, as the normal integration
    // pool does. Every case gets an empty world, sessions and fresh disk scope.
    private ServerIntegrationInstance _nativeServer;

    private sealed record SpaceMap(EntityUid MapUid, MapId MapId, Entity<MapGridComponent> Grid, EntityCoordinates GridCoords, TileRef Tile);
    private sealed class Harness(ServerIntegrationInstance server) : IAsyncDisposable
    {
        public ServerIntegrationInstance Server => server;
        public Task RunTicksSync(int ticks) => server.WaitRunTicks(ticks);
        public Task CleanReturnAsync() => Task.CompletedTask;
        public async ValueTask DisposeAsync()
        {
            await server.WaitPost(() => server.EntMan.FlushEntities());
            await server.Cleanup();
        }
        public async Task<SpaceMap> CreateTestMap()
        {
            SpaceMap result = null;
            await server.WaitAssertion(() =>
            {
                var em = server.EntMan; var maps = em.System<SharedMapSystem>();
                var map = maps.CreateMap(out var id, runMapInit: true);
                var grid = maps.CreateGridEntity(id);
                var floor = new Tile(server.ResolveDependency<ITileDefinitionManager>()["Plating"].TileId);
                maps.SetTile(grid, Vector2i.Zero, floor);
                result = new(map, id, grid, new EntityCoordinates(grid, new Vector2(.5f)), maps.GetTileRef(grid, grid.Comp, Vector2i.Zero));
            });
            return result;
        }
    }
    private async Task<Harness> StartHarness(bool connected = false)
    {
        if (_nativeServer is { } existing)
        {
            if (connected) await existing.AddDummySession();
            return new(existing);
        }
        var options = new ServerIntegrationOptions
        {
            ContentStart = true, LoadTestAssembly = false, ContentAssemblies = PoolManager.Instance.ServerAssemblies,
            Options = new() { LoadConfigAndUserData = false },
        };
        foreach (var (name, value) in PoolManager.Instance.DefaultCvars) options.CVarOverrides[name] = value;
        var server = StartServer(options);
        await server.WaitIdleAsync();
        _nativeServer = server;
        if (connected) await server.AddDummySession();
        return new(server);
    }

    private sealed class DiskScope(Harness pair, IResourceManager resources, object previous, string path) : IAsyncDisposable
    {
        private bool _disposed;
        public string Path => path;
        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            await pair.Server.WaitPost(() =>
            {
                typeof(SpaceChunkSystem).GetMethod("Stop", Private)!.Invoke(pair.Server.EntMan.System<SpaceChunkSystem>(), null);
                typeof(Content.Server._DeepLagoon.Voyages.SectorExpeditionSystem).GetMethod("StopPlanetPersistence", Private)!
                    .Invoke(pair.Server.EntMan.System<Content.Server._DeepLagoon.Voyages.SectorExpeditionSystem>(), null);
                resources.GetType().GetProperty("UserData")!.SetValue(resources, previous);
            });
            // Writers may still be closing a cancelled document. Never remove
            // anything outside this fixture's explicitly allocated temporary root.
            var full = System.IO.Path.GetFullPath(path);
            if (!full.StartsWith(System.IO.Path.GetFullPath(System.IO.Path.GetTempPath()), StringComparison.OrdinalIgnoreCase) ||
                !System.IO.Path.GetFileName(full).StartsWith("DL-space-chunks-", StringComparison.Ordinal))
                throw new InvalidOperationException("Unsafe test cleanup path.");
            for (var attempt = 0; attempt < 20; attempt++)
            {
                try { Directory.Delete(full, true); return; }
                catch (IOException) { await Task.Delay(20); }
                catch (UnauthorizedAccessException) { await Task.Delay(20); }
            }
        }
    }

    private static async Task<DiskScope> UseDisk(Harness pair)
    {
        var resources = pair.Server.ResolveDependency<IResourceManager>();
        var previous = resources.UserData;
        var directory = Directory.CreateTempSubdirectory("DL-space-chunks-").FullName;
        await pair.Server.WaitPost(() => resources.GetType().GetProperty("UserData")!
            .SetValue(resources, Activator.CreateInstance(typeof(IResourceManager).Assembly.GetType("Robust.Shared.ContentPack.WritableDirProvider")!,
                new object[] { new DirectoryInfo(directory), false })));
        await pair.Server.WaitPost(() => pair.Server.EntMan.System<SpaceChunkSystem>().Log.Level = LogLevel.Debug);
        await pair.Server.WaitPost(() => pair.Server.ResolveDependency<IConfigurationManager>().SetCVar(SpaceChunkCVars.Enabled, true));
        return new(pair, resources, previous, directory);
    }

    private static async Task WaitForDamageEffects(Harness pair, EntityUid root)
    {
        // Expiring the idle timer immediately after damage can remove a transient sound mid-save.
        // The real streamer must cancel capture when the transform hierarchy changes.
        await pair.RunTicksSync(2);
        await Pump(pair, () =>
        {
            var audio = pair.Server.EntMan.EntityQueryEnumerator<AudioComponent, TransformComponent>();
            while (audio.MoveNext(out _, out _, out var transform))
            {
                if (transform.ParentUid == root || transform.GridUid == root)
                    return false;
            }

            return true;
        }, limit: pair.Server.Timing.TickRate * 10);
    }

    private static void ExpireIdle(IEntityManager em)
    {
        var system = em.System<SpaceChunkSystem>();
        var roots = (IDictionary)typeof(SpaceChunkSystem).GetField("_roots", Private)!.GetValue(system)!;
        foreach (var root in roots.Values)
            root!.GetType().GetField("Idle")!.SetValue(root, TimeSpan.FromDays(-1));
        typeof(SpaceChunkSystem).GetField("_nextScan", Private)!.SetValue(system, TimeSpan.Zero);
    }

    private static async Task Pump(Harness pair, Func<bool> condition, int limit = 2000, int pollTicks = 1,
        Func<bool> waitingForWorker = null)
    {
        var complete = false;
        var workField = typeof(SpaceChunkSystem).GetField("_work", Private)!;
        var preparationField = workField.FieldType.GetField("Preparation")!;
        var preparing = false;
        var tickDuration = TimeSpan.FromSeconds(1d / pair.Server.Timing.TickRate);
        for (var i = 0; i < limit; i += pollTicks)
        {
            await pair.Server.WaitAssertion(() =>
            {
                var system = pair.Server.EntMan.System<SpaceChunkSystem>();
                typeof(SpaceChunkSystem).GetField("_nextScan", Private)!.SetValue(system, TimeSpan.Zero);
                typeof(SpaceChunkSystem).GetField("_nextObservers", Private)!.SetValue(system, TimeSpan.Zero);
                complete = condition();
                preparing = waitingForWorker?.Invoke() == true ||
                    workField.GetValue(system) is { } active && preparationField.GetValue(active) is Task { IsCompleted: false };
            });
            if (complete) return;
            await pair.RunTicksSync(pollTicks);
            // A cold serializer compiles on a worker and posts its continuation back to the server.
            // Keep ticking at the server's cadence while it compiles, even on high-resolution timers.
            await Task.Delay(preparing ? tickDuration : TimeSpan.FromMilliseconds(1));
        }
        await pair.Server.WaitAssertion(() =>
        {
            var system = pair.Server.EntMan.System<SpaceChunkSystem>();
            Assert.Fail($"Space streaming did not finish within {limit} ticks. Residents {system.TrackedRoots}, sleeping {system.SleepingRegions}, retiring {system.RetiringEntities}.");
        });
    }

    private static Task PumpPlanetCapture(Harness pair, Func<bool> condition)
    {
        // Planet snapshots use separate workers from the space chunk streamer.
        // Give both cold writer preparation and disk I/O real time between ticks.
        var sectors = pair.Server.EntMan.System<Content.Server._DeepLagoon.Voyages.SectorExpeditionSystem>();
        var capture = sectors.GetType().GetField("_planetCapture", Private)!;
        var preparation = capture.FieldType.GetField("Preparation")!;
        var write = capture.FieldType.GetField("Write")!;
        return Pump(pair, condition, waitingForWorker: () => capture.GetValue(sectors) is { } work &&
            (preparation.GetValue(work) is Task { IsCompleted: false } ||
             write.GetValue(work) is Task { IsCompleted: false }));
    }

    private static EntityUid Named(IEntityManager em, string name) =>
        em.EntityQuery<MetaDataComponent>(true).Single(meta => meta.EntityName == name).Owner;

    private static async Task Finish(Harness pair, DiskScope disk)
    {
        await disk.DisposeAsync();
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task RestoredDashMobReusesItsSavedAction()
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap(); var em = pair.Server.EntMan;
        EntityUid moth = default;
        await pair.Server.WaitAssertion(() =>
        {
            em.DeleteEntity(map.Grid);
            em.EnsureComponent<SpaceEnvironmentComponent>(map.MapUid);
            moth = em.SpawnEntity("MobMothroach", new EntityCoordinates(map.MapUid, new Vector2(500, 500)));
            em.System<MetaDataSystem>().SetEntityName(moth, "DL-restored-dash-moth");
            em.System<MetaDataSystem>().SetEntityPaused(moth, true);
            Assert.That(em.GetComponent<DashActionComponent>(moth).ActionUid, Is.Not.Null);
            ExpireIdle(em);
        });
        await Pump(pair, () => !em.EntityExists(moth) && em.System<SpaceChunkSystem>().SleepingRegions == 1);
        await pair.Server.WaitAssertion(() =>
            Assert.That(em.System<SpaceChunkSystem>().PrepareArrival(new EntityCoordinates(map.MapUid, new Vector2(500, 500)), 64), Is.False));
        await Pump(pair, () => em.System<SpaceChunkSystem>().SleepingRegions == 0);
        await pair.Server.WaitAssertion(() =>
        {
            var restored = Named(em, "DL-restored-dash-moth");
            var dash = em.GetComponent<DashActionComponent>(restored);
            var actions = em.GetComponent<ActionsContainerComponent>(restored).Container.ContainedEntities;
            var saved = actions.Where(action => em.GetComponent<MetaDataComponent>(action).EntityPrototype?.ID == dash.ActionProto).ToArray();
            Assert.That(saved, Has.Length.EqualTo(1));
            Assert.That(dash.ActionUid, Is.EqualTo(saved[0]));
        });
        await Finish(pair, disk);
    }

    [Test]
    public async Task NewlyCreatedUnmovedGridAtOriginIsIndexedAndCanSleep()
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap(); var em = pair.Server.EntMan;
        EntityUid hull = default;
        await pair.Server.WaitAssertion(() =>
        {
            em.DeleteEntity(map.Grid);
            em.EnsureComponent<SpaceEnvironmentComponent>(map.MapUid);
            var maps = em.System<SharedMapSystem>();
            var grid = maps.CreateGridEntity(map.MapId);
            maps.SetTile(grid, Vector2i.Zero, map.Tile.Tile);
            hull = grid.Owner;
            Assert.That(em.GetComponent<TransformComponent>(hull).LocalPosition, Is.EqualTo(Vector2.Zero));
            Assert.That(em.System<SpaceChunkSystem>().TrackedRoots, Is.EqualTo(1));
            ExpireIdle(em);
        });
        await Pump(pair, () => !em.EntityExists(hull) && em.System<SpaceChunkSystem>().SleepingRegions == 1);
        await Finish(pair, disk);
    }

    [Test]
    public async Task WorldgenUnloadingRetainsModifiedDebrisAndRestoresItsOriginalSpawnPoint()
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap(); var em = pair.Server.EntMan;
        EntityUid controller = default;
        var point = new Vector2(16, 16);
        await pair.Server.WaitAssertion(() =>
        {
            em.AddComponent<Content.Server.Worldgen.Components.WorldControllerComponent>(map.MapUid);
            controller = em.System<Content.Server.Worldgen.Systems.WorldControllerSystem>().GetOrCreateChunk(Vector2i.Zero, map.MapUid)!.Value;
            var placer = em.EnsureComponent<Content.Server.Worldgen.Components.Debris.DebrisFeaturePlacerControllerComponent>(controller);
            var owner = em.AddComponent<Content.Server.Worldgen.Components.Debris.OwnedDebrisComponent>(map.Grid);
#pragma warning disable RA0002
            owner.OwningController = controller; owner.LastKey = point;
            placer.OwnedDebris[point] = map.Grid; placer.DoSpawns = false;
#pragma warning restore RA0002
            em.System<MetaDataSystem>().SetEntityName(map.Grid, "DL-modified-natural-wreck");
            em.SpawnEntity("Crowbar", map.GridCoords);
            var unload = new Content.Server.Worldgen.Systems.WorldChunkUnloadedEvent(controller, Vector2i.Zero);
            em.EventBus.RaiseLocalEvent(controller, ref unload);
            Assert.That(em.EntityExists(map.Grid), Is.True);
            ExpireIdle(em);
        });
        await Pump(pair, () => !em.EntityExists(map.Grid) && em.System<SpaceChunkSystem>().SleepingRegions == 1);
        await pair.Server.WaitAssertion(() => em.System<SpaceChunkSystem>().PrepareArrival(new EntityCoordinates(map.MapUid, Vector2.Zero), 64));
        await Pump(pair, () => em.System<SpaceChunkSystem>().SleepingRegions == 0);
        await pair.Server.WaitAssertion(() =>
        {
            var restored = Named(em, "DL-modified-natural-wreck");
            var owner = em.GetComponent<Content.Server.Worldgen.Components.Debris.OwnedDebrisComponent>(restored);
            Assert.That((owner.OwningController, owner.LastKey), Is.EqualTo((controller, point)));
            var placer = em.GetComponent<Content.Server.Worldgen.Components.Debris.DebrisFeaturePlacerControllerComponent>(controller);
            Assert.That(placer.OwnedDebris[point], Is.EqualTo(restored));
            Assert.That(placer.DoSpawns, Is.False, "A restored wreck must not be generated a second time.");
        });
        await Finish(pair, disk);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task WorldgenCleanupAllowsSpawningOnNextLoad(bool unloadBeforeCleanup)
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap(); var em = pair.Server.EntMan;
        EntityUid chunk = default;
        EntityUid[] original = [];
        await pair.Server.WaitAssertion(() =>
        {
            // Use the real placement/spawn path, with cancellation disabled so
            // this checks regeneration rather than relying on a lucky roll.
            const string chunkProto = "DLSpaceChunkCleanupTest";
            var prototypes = pair.Server.ResolveDependency<Robust.Shared.Prototypes.IPrototypeManager>();
            if (!prototypes.HasIndex<Robust.Shared.Prototypes.EntityPrototype>(chunkProto))
            {
                prototypes.LoadString("""
                    - type: entity
                      id: DLSpaceChunkCleanupTest
                      parent: WorldChunk
                      components:
                      - type: DebrisFeaturePlacerController
                        densityNoiseChannel: DensityHigh
                        randomCancelChance: 0
                        safetyZoneRadius: 0
                      - type: SimpleDebrisSelector
                        debrisTable:
                        - id: NFAsteroidDebrisSmall
                    """);
                prototypes.ResolveResults();
            }
            em.DeleteEntity(map.Grid);
            var world = em.AddComponent<Content.Server.Worldgen.Components.WorldControllerComponent>(map.MapUid);
#pragma warning disable RA0002
            world.ChunkProto = chunkProto;
#pragma warning restore RA0002
            chunk = em.System<Content.Server.Worldgen.Systems.WorldControllerSystem>()
                .GetOrCreateChunk(Vector2i.Zero, map.MapUid)!.Value;
            em.AddComponent<Content.Server.Worldgen.Components.LoadedChunkComponent>(chunk);
            var placer = em.GetComponent<Content.Server.Worldgen.Components.Debris.DebrisFeaturePlacerControllerComponent>(chunk);
            original = placer.OwnedDebris.Values.Select(uid => uid!.Value).ToArray();
            Assert.That(original, Is.Not.Empty);
            if (unloadBeforeCleanup)
                em.RemoveComponent<Content.Server.Worldgen.Components.LoadedChunkComponent>(chunk);

            // Administrative grid cleanup isolates grids before staged deletion.
            // Exercise that path as well as the ordinary ownership shutdown.
            var retired = em.System<SharedMapSystem>().CreateMap(out var retiredId);
            em.System<SharedMapSystem>().SetPaused(retiredId, true);
            foreach (var uid in original)
                em.System<SharedTransformSystem>().SetCoordinates(uid, new EntityCoordinates(retired, Vector2.Zero));
            em.System<Content.Server._DeepLagoon.Performance.StagedMapDeletionSystem>().Queue(retired);
        });
        await Pump(pair, () => original.All(uid => !em.EntityExists(uid)));
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.System<SpaceChunkSystem>().SleepingRegions, Is.Zero);
            var placer = em.GetComponent<Content.Server.Worldgen.Components.Debris.DebrisFeaturePlacerControllerComponent>(chunk);
            Assert.That(placer.OwnedDebris, Is.Empty);
            if (em.HasComponent<Content.Server.Worldgen.Components.LoadedChunkComponent>(chunk))
                em.RemoveComponent<Content.Server.Worldgen.Components.LoadedChunkComponent>(chunk);
            em.AddComponent<Content.Server.Worldgen.Components.LoadedChunkComponent>(chunk);
            var regenerated = placer.OwnedDebris.Values.Select(uid => uid!.Value).ToHashSet();
            Assert.That(regenerated, Is.Not.Empty, "Cleaning a generated cell must not leave spawning disabled forever.");
            Assert.That(regenerated.All(uid => em.EntityExists(uid)), Is.True);
            Assert.That(regenerated.Intersect(original), Is.Empty);

            // A subsequent visit must reuse survivors, including mined/modified
            // asteroids, rather than filling the cell with duplicates.
            em.RemoveComponent<Content.Server.Worldgen.Components.LoadedChunkComponent>(chunk);
            em.AddComponent<Content.Server.Worldgen.Components.LoadedChunkComponent>(chunk);
            Assert.That(placer.OwnedDebris.Values.Select(uid => uid!.Value), Is.EquivalentTo(regenerated));
        });
        await Finish(pair, disk);
    }

    [Test]
    public async Task ModifiedContentsAndBatterySurviveTwoColdRoundTrips()
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var original = map.Grid.Owner;
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(pair.Server.ResolveDependency<IConfigurationManager>().GetCVar(SpaceChunkCVars.Enabled), Is.True);
            em.EnsureComponent<SpaceEnvironmentComponent>(map.MapUid);
            em.System<SharedPhysicsSystem>().SetBodyType(map.Grid, BodyType.Static);
            em.System<MetaDataSystem>().SetEntityName(original, "DL-persistent-hull");
            em.System<SharedMapSystem>().SetTile(map.Grid, new Vector2i(1, 0), map.Tile.Tile);
            em.System<SharedMapSystem>().SetTile(map.Grid, new Vector2i(1, 0), Tile.Empty);
            em.System<SharedMapSystem>().SetTile(map.Grid, new Vector2i(2, 0), map.Tile.Tile);
            em.System<SharedTransformSystem>().SetCoordinates(original, new EntityCoordinates(map.MapUid, new Vector2(40, 30)));
            em.System<SharedTransformSystem>().SetLocalRotation(original, Angle.FromDegrees(31));
            var bag = em.SpawnEntity("ClothingBackpack", map.GridCoords);
            em.System<MetaDataSystem>().SetEntityName(bag, "DL-persistent-bag");
            var metal = em.SpawnEntity("SheetSteel", map.GridCoords);
            em.System<SharedStackSystem>().SetCount(metal, 17);
            Assert.That(em.System<SharedContainerSystem>().Insert(metal, em.GetComponent<StorageComponent>(bag).Container), Is.True);
            var battery = em.SpawnEntity("PowerCellHigh", new EntityCoordinates(original, new Vector2(2.5f, .5f)));
            em.System<Content.Server.Power.EntitySystems.BatterySystem>().SetCharge(battery, 123);
            em.System<MetaDataSystem>().SetEntityName(battery, "DL-persistent-cell");
            ExpireIdle(em);
        });
        for (var cycle = 0; cycle < 2; cycle++)
        {
            await Pump(pair, () => !em.EntityExists(original) && em.System<SpaceChunkSystem>().SleepingRegions > 0);
            await pair.Server.WaitAssertion(() => Assert.That(em.System<SpaceChunkSystem>()
                .PrepareArrival(new EntityCoordinates(map.MapUid, new Vector2(40, 30)), 64), Is.False));
            await Pump(pair, () => em.System<SpaceChunkSystem>().SleepingRegions == 0);
            await pair.Server.WaitAssertion(() =>
            {
                original = Named(em, "DL-persistent-hull");
                var transform = em.GetComponent<TransformComponent>(original);
                Assert.That(transform.MapUid, Is.EqualTo(map.MapUid));
                Assert.That(transform.LocalPosition, Is.EqualTo(new Vector2(40, 30)));
                Assert.That(transform.LocalRotation.EqualsApprox(Angle.FromDegrees(31)), Is.True);
                Assert.That(em.System<SharedMapSystem>().GetTileRef(original, em.GetComponent<MapGridComponent>(original), new Vector2i(1, 0)).Tile, Is.EqualTo(Tile.Empty));
                var contents = em.GetComponent<StorageComponent>(Named(em, "DL-persistent-bag")).Container.ContainedEntities;
                Assert.That(contents.Count, Is.EqualTo(1));
                Assert.That(em.GetComponent<StackComponent>(contents.Single()).Count, Is.EqualTo(17));
                Assert.That(em.GetComponent<BatteryComponent>(Named(em, "DL-persistent-cell")).CurrentCharge, Is.EqualTo(123));
                Assert.That(em.EntityQuery<MetaDataComponent>(true).Count(meta => meta.EntityName == "DL-persistent-hull"), Is.EqualTo(1));
                ExpireIdle(em);
            });
        }
        await Finish(pair, disk);
    }

    [Test]
    public async Task DockedHullsRestoreTheirJointAndClosedDoorsTogether()
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap(); var em = pair.Server.EntMan;
        EntityUid second = default, portA = default, portB = default;
        await pair.Server.WaitAssertion(() =>
        {
            var maps = em.System<SharedMapSystem>();
            var otherHull = maps.CreateGridEntity(map.MapId);
            second = otherHull.Owner;
            maps.SetTile(otherHull, Vector2i.Zero, map.Tile.Tile);
            em.System<SharedPhysicsSystem>().SetBodyType(map.Grid, BodyType.Static);
            em.System<SharedPhysicsSystem>().SetBodyType(otherHull, BodyType.Static);
            em.System<SharedTransformSystem>().SetCoordinates(second, new EntityCoordinates(map.MapUid, new Vector2(0, -1)));
            portA = em.SpawnEntity("AirlockShuttle", map.GridCoords);
            portB = em.SpawnEntity("AirlockShuttle", new EntityCoordinates(second, new Vector2(.5f)));
            em.System<SharedTransformSystem>().SetLocalRotation(portB, Angle.FromDegrees(180));
            em.System<MetaDataSystem>().SetEntityName(portA, "DL-dock-A");
            em.System<MetaDataSystem>().SetEntityName(portB, "DL-dock-B");
            em.System<DockingSystem>().Dock((portA, em.GetComponent<DockingComponent>(portA)), (portB, em.GetComponent<DockingComponent>(portB)));
            em.System<SharedDoorSystem>().SetState(portA, DoorState.Closed);
            em.System<SharedDoorSystem>().SetState(portB, DoorState.Closed);
            em.EnsureComponent<SpaceEnvironmentComponent>(map.MapUid);
            ExpireIdle(em);
        });
        await Pump(pair, () => !em.EntityExists(map.Grid) && !em.EntityExists(second) && em.System<SpaceChunkSystem>().SleepingRegions == 1);
        await pair.Server.WaitAssertion(() => Assert.That(em.System<SpaceChunkSystem>().PrepareArrival(new EntityCoordinates(map.MapUid, Vector2.Zero), 64), Is.False));
        await Pump(pair, () => em.System<SpaceChunkSystem>().SleepingRegions == 0);
        await pair.Server.WaitAssertion(() =>
        {
            var a = Named(em, "DL-dock-A"); var b = Named(em, "DL-dock-B");
            Assert.That(em.GetComponent<DockingComponent>(a).DockedWith, Is.EqualTo(b));
            Assert.That(em.GetComponent<DockingComponent>(b).DockedWith, Is.EqualTo(a));
            var joint = em.GetComponent<DockingComponent>(a).DockJoint;
            Assert.That(joint, Is.Not.Null);
            Assert.That(em.GetComponent<JointComponent>(em.GetComponent<TransformComponent>(a).GridUid!.Value).GetJoints.Values, Does.Contain(joint));
            Assert.That(em.GetComponent<DoorComponent>(a).State, Is.EqualTo(DoorState.Closed));
            Assert.That(em.GetComponent<DoorComponent>(b).State, Is.EqualTo(DoorState.Closed));
        });
        await Finish(pair, disk);
    }

    [TestCase("moving")]
    [TestCase("owned")]
    [TestCase("production")]
    [TestCase("offline-character")]
    public async Task ActiveAndPlayerGraphsStayResident(string reason)
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap(); var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            em.EnsureComponent<SpaceEnvironmentComponent>(map.MapUid);
            switch (reason)
            {
                case "moving":
                    var physics = em.System<SharedPhysicsSystem>();
                    physics.SetBodyType(map.Grid, BodyType.Dynamic);
                    physics.SetLinearVelocity(map.Grid, new Vector2(8, 0)); break;
                case "owned": em.EnsureComponent<Content.Shared._NF.Shipyard.Components.ShipOwnershipComponent>(map.Grid); break;
                case "production": em.SpawnEntity("DatafarmCrypto", map.GridCoords); break;
                case "offline-character": em.EnsureComponent<Content.Server._NF.Bank.BankCharacterComponent>(em.SpawnEntity("MobHumanDummy", map.GridCoords)); break;
            }
            ExpireIdle(em);
        });
        await pair.RunTicksSync(120);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.EntityExists(map.Grid), Is.True);
            Assert.That(em.System<SpaceChunkSystem>().SleepingRegions, Is.Zero);
        });
        await Finish(pair, disk);
    }

    [Test]
    public async Task FlightVectorPrefetchesColdRegionBeyondCurrentRadarHalo()
    {
        await using var pair = await StartHarness(connected: true);
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap(); var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            em.System<SharedTransformSystem>().SetCoordinates(map.Grid, new EntityCoordinates(map.MapUid, new Vector2(2100, 0)));
            em.EnsureComponent<SpaceEnvironmentComponent>(map.MapUid);
            em.SpawnEntity("Crowbar", map.GridCoords);
            ExpireIdle(em);
        });
        await Pump(pair, () => !em.EntityExists(map.Grid) && em.System<SpaceChunkSystem>().SleepingRegions == 1);
        await pair.Server.WaitAssertion(() =>
        {
            var traveler = em.SpawnEntity("Crowbar", new EntityCoordinates(map.MapUid, Vector2.Zero));
            em.System<SharedPhysicsSystem>().SetLinearVelocity(traveler, new Vector2(150, 0));
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), traveler);
            typeof(SpaceChunkSystem).GetMethod("CollectDemand", Private)!.Invoke(em.System<SpaceChunkSystem>(), null);
            typeof(SpaceChunkSystem).GetMethod("RequestDemandedRegions", Private)!.Invoke(em.System<SpaceChunkSystem>(), null);
            Assert.That(((ICollection)typeof(SpaceChunkSystem).GetField("_requestQueue", Private)!.GetValue(em.System<SpaceChunkSystem>())!).Count, Is.EqualTo(1),
                "A distant hull is requested ahead of the ship, before entering the current 1024m halo.");
        });
        await Pump(pair, () => em.System<SpaceChunkSystem>().SleepingRegions == 0);
        await Finish(pair, disk);
    }

    [Test]
    public async Task DisablingStreamingRestoresColdRegionsWithoutDuplicatingThem()
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap(); var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            em.System<MetaDataSystem>().SetEntityName(map.Grid, "DL-disabled-hull");
            em.EnsureComponent<SpaceEnvironmentComponent>(map.MapUid); ExpireIdle(em);
        });
        await Pump(pair, () => !em.EntityExists(map.Grid) && em.System<SpaceChunkSystem>().SleepingRegions == 1);
        await pair.Server.WaitAssertion(() => pair.Server.ResolveDependency<IConfigurationManager>().SetCVar(SpaceChunkCVars.Enabled, false));
        await Pump(pair, () => em.System<SpaceChunkSystem>().SleepingRegions == 0);
        await pair.Server.WaitAssertion(() => Assert.That(em.EntityQuery<MetaDataComponent>(true).Count(meta => meta.EntityName == "DL-disabled-hull"), Is.EqualTo(1)));
        await Finish(pair, disk);
    }

    [Test]
    public async Task RealFtlTransitionWaitsForColdDestinationBeforeLeavingHyperspace()
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var target = await pair.CreateTestMap(); var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            em.EnsureComponent<SpaceEnvironmentComponent>(target.MapUid);
            em.System<MetaDataSystem>().SetEntityName(target.Grid, "DL-ftl-wreck");
            ExpireIdle(em);
        });
        await Pump(pair, () => !em.EntityExists(target.Grid) && em.System<SpaceChunkSystem>().SleepingRegions == 1);
        var origin = await pair.CreateTestMap();
        FTLComponent flight = null;
        await pair.Server.WaitAssertion(() =>
        {
            var shuttles = em.System<ShuttleSystem>();
            var ship = em.EnsureComponent<ShuttleComponent>(origin.Grid);
            shuttles.FTLToCoordinates(origin.Grid, ship, new EntityCoordinates(target.MapUid, new Vector2(100, 0)), Angle.Zero,
                startupTime: 0, hyperspaceTime: 0);
            flight = em.GetComponent<FTLComponent>(origin.Grid);
            var update = typeof(ShuttleSystem).GetMethod("UpdateHyperspace", Private)!;
            flight.StateTime = StartEndTime.FromCurTime(pair.Server.ResolveDependency<IGameTiming>(), 0);
            update.Invoke(shuttles, null);
            Assert.That(flight.State, Is.EqualTo(FTLState.Travelling));
            flight.StateTime = StartEndTime.FromCurTime(pair.Server.ResolveDependency<IGameTiming>(), 0);
            update.Invoke(shuttles, null);
            Assert.That(flight.State, Is.EqualTo(FTLState.Travelling), "The normal FTL dispatcher must wait for durable destination contents.");
            Assert.That(em.HasComponent<FTLMapComponent>(em.GetComponent<TransformComponent>(origin.Grid).MapUid), Is.True);
        });
        await Pump(pair, () => em.System<SpaceChunkSystem>().SleepingRegions == 0);
        await pair.Server.WaitAssertion(() =>
        {
            var shuttles = em.System<ShuttleSystem>();
            var update = typeof(ShuttleSystem).GetMethod("UpdateHyperspace", Private)!;
            for (var i = 0; i < 2; i++)
            {
                flight.StateTime = StartEndTime.FromCurTime(pair.Server.ResolveDependency<IGameTiming>(), 0);
                update.Invoke(shuttles, null);
            }
            Assert.That(em.GetComponent<TransformComponent>(origin.Grid).MapUid, Is.EqualTo(target.MapUid));
            Assert.That(em.EntityExists(Named(em, "DL-ftl-wreck")), Is.True);
            Assert.That(flight.State, Is.EqualTo(FTLState.Cooldown));
        });
        await Finish(pair, disk);
    }

    [Test]
    public async Task DockedShuttlesKeepTheirRelativePoseAcrossBothFtlTransitions()
    {
        await using var pair = await StartHarness();
        var origin = await pair.CreateTestMap(); var target = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan; var maps = em.System<SharedMapSystem>();
            var transforms = em.System<SharedTransformSystem>(); var shuttles = em.System<ShuttleSystem>();
            var docking = em.System<DockingSystem>(); var tow = maps.CreateGridEntity(origin.MapId);
            maps.SetTile(tow, Vector2i.Zero, origin.Tile.Tile);
            var ship = em.EnsureComponent<ShuttleComponent>(origin.Grid);
            em.EnsureComponent<ShuttleComponent>(tow);
            transforms.SetCoordinates(origin.Grid, em.GetComponent<TransformComponent>(origin.Grid),
                new EntityCoordinates(origin.MapUid, new Vector2(30,40)), rotation: new Angle(.37));
            transforms.SetCoordinates(tow, em.GetComponent<TransformComponent>(tow),
                new EntityCoordinates(origin.MapUid, new Vector2(34,42)), rotation: new Angle(.37));
            var a = em.SpawnEntity("AirlockShuttle", origin.GridCoords);
            var b = em.SpawnEntity("AirlockShuttle", new EntityCoordinates(tow, new Vector2(.5f)));
            docking.Dock((a, em.GetComponent<DockingComponent>(a)), (b, em.GetComponent<DockingComponent>(b)));
            var relativePosition = (-transforms.GetWorldRotation(origin.Grid)).RotateVec(
                transforms.GetWorldPosition(tow) - transforms.GetWorldPosition(origin.Grid));
            var relativeAngle = transforms.GetWorldRotation(tow) - transforms.GetWorldRotation(origin.Grid);
            shuttles.FTLToCoordinates(origin.Grid, ship, new EntityCoordinates(target.MapUid, new Vector2(100,50)), new Angle(.72),
                startupTime: 0, hyperspaceTime: 0);
            var ftl = em.GetComponent<FTLComponent>(origin.Grid);
            Entity<FTLComponent, ShuttleComponent> flight = (origin.Grid, ftl, ship);
            foreach (var method in new[] { "UpdateFTLStarting", "UpdateFTLArriving" })
            {
                typeof(ShuttleSystem).GetMethod(method, Private)!.Invoke(shuttles, new object[] { flight });
                var main = em.GetComponent<TransformComponent>(origin.Grid);
                Assert.That(em.GetComponent<TransformComponent>(tow).MapUid, Is.EqualTo(main.MapUid));
                var actual = (-transforms.GetWorldRotation(origin.Grid)).RotateVec(
                    transforms.GetWorldPosition(tow) - transforms.GetWorldPosition(origin.Grid));
                Assert.That(Vector2.Distance(actual, relativePosition), Is.LessThan(.001f));
                Assert.That((transforms.GetWorldRotation(tow) - transforms.GetWorldRotation(origin.Grid)).EqualsApprox(relativeAngle), Is.True);
                Assert.That(em.GetComponent<DockingComponent>(a).DockedWith, Is.EqualTo(b));
            }
            Assert.That(em.GetComponent<TransformComponent>(tow).MapUid, Is.EqualTo(target.MapUid));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task FtlBurstsDeferWholeTransitionsWithoutLosingFlightsOrCargo()
    {
        await using var pair = await StartHarness();
        var origin = await pair.CreateTestMap(); var target = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan; var maps = em.System<SharedMapSystem>();
            var shuttles = em.System<ShuttleSystem>(); var cfg = pair.Server.ResolveDependency<IConfigurationManager>();
            var before = cfg.GetCVar(ShuttleTransitionCVars.BudgetMs);
            var flights = new List<(EntityUid Grid, FTLComponent Ftl)>();
            try
            {
                cfg.SetCVar(ShuttleTransitionCVars.BudgetMs, .001f);
                for (var i = 0; i < 4; i++)
                {
                    var hull = maps.CreateGridEntity(origin.MapId);
                    maps.SetTile(hull, Vector2i.Zero, origin.Tile.Tile);
                    var ship = em.EnsureComponent<ShuttleComponent>(hull);
                    em.SpawnEntity("SheetSteel1", new EntityCoordinates(hull, new Vector2(.5f)));
                    shuttles.FTLToCoordinates(hull, ship, new EntityCoordinates(target.MapUid, new Vector2(100*i,100)), Angle.Zero,
                        startupTime: 0, hyperspaceTime: 30);
                    flights.Add((hull, em.GetComponent<FTLComponent>(hull)));
                }
                var update = typeof(ShuttleSystem).GetMethod("UpdateHyperspace", Private)!;
                update.Invoke(shuttles, null);
                Assert.That(flights.Count(f => f.Ftl.State == FTLState.Travelling), Is.EqualTo(1));
                for (var i = 0; i < 4; i++) update.Invoke(shuttles, null);
                Assert.That(flights.All(f => f.Ftl.State == FTLState.Travelling), Is.True);
                foreach (var flight in flights)
                {
                    flight.Ftl.State = FTLState.Arriving;
                    flight.Ftl.StateTime = StartEndTime.FromCurTime(pair.Server.ResolveDependency<IGameTiming>(), 0);
                }
                update.Invoke(shuttles, null);
                Assert.That(flights.Count(f => f.Ftl.State == FTLState.Cooldown), Is.EqualTo(1));
                for (var i = 0; i < 4; i++) update.Invoke(shuttles, null);
                Assert.That(flights.All(f => em.GetComponent<TransformComponent>(f.Grid).MapUid == target.MapUid), Is.True);
                Assert.That(em.EntityQuery<StackComponent>(true).Count(s => em.GetComponent<MetaDataComponent>(s.Owner).EntityPrototype?.ID == "SheetSteel1"), Is.EqualTo(4));
            }
            finally { cfg.SetCVar(ShuttleTransitionCVars.BudgetMs, before); }
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task CorruptSnapshotKeepsItsAuthorityAndCanBeRetriedAfterRepair()
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap(); var em = pair.Server.EntMan;
        object region = null; string file = null; byte[] saved = null;
        await pair.Server.WaitAssertion(() =>
        {
            em.EnsureComponent<SpaceEnvironmentComponent>(map.MapUid);
            em.System<MetaDataSystem>().SetEntityName(map.Grid, "DL-retry-hull"); ExpireIdle(em);
        });
        await Pump(pair, () => !em.EntityExists(map.Grid) && em.System<SpaceChunkSystem>().SleepingRegions == 1);
        LogLevel? previous = null;
        await pair.Server.WaitAssertion(() =>
        {
            var system = em.System<SpaceChunkSystem>();
            region = ((IDictionary)typeof(SpaceChunkSystem).GetField("_cold", Private)!.GetValue(system)!).Values.Cast<object>().Single();
            file = (string)region.GetType().GetField("File")!.GetValue(region)!;
            saved = File.ReadAllBytes(file); File.WriteAllText(file, "corrupt fixture document");
            File.WriteAllText(file + ".bak", "corrupt fixture backup");
            previous = system.Log.Level; system.Log.Level = LogLevel.Fatal; // Only the deliberately injected read failure is expected.
            Assert.That(system.PrepareArrival(new EntityCoordinates(map.MapUid, Vector2.Zero), 64), Is.False);
        });
        try
        {
            await Pump(pair, () => (TimeSpan)region.GetType().GetField("Retry")!.GetValue(region)! > TimeSpan.Zero);
            EntityUid independent = default;
            await pair.Server.WaitAssertion(() =>
            {
                var streaming = em.System<SpaceChunkSystem>();
                Assert.That(streaming.SleepingRegions, Is.EqualTo(1));
                Assert.That(File.Exists(file), Is.True);
                Assert.That(em.EntityQuery<MetaDataComponent>(true).Any(m => m.EntityName == "DL-retry-hull"), Is.False);
                for (var i = 0; i < 100; i++)
                    Assert.That(streaming.PrepareArrival(new EntityCoordinates(map.MapUid, Vector2.Zero), 64), Is.False);
                Assert.That(((ICollection)typeof(SpaceChunkSystem).GetField("_urgentRequestQueue", Private)!.GetValue(streaming)!).Count, Is.EqualTo(1));
                independent = em.SpawnEntity("Crowbar", new EntityCoordinates(map.MapUid, new Vector2(8192)));
                ExpireIdle(em);
            });
            await Pump(pair, () => !em.EntityExists(independent) && em.System<SpaceChunkSystem>().SleepingRegions == 2);
            await pair.Server.WaitAssertion(() =>
            {
                var streaming = em.System<SpaceChunkSystem>();
                Assert.That(streaming.RetiringEntities, Is.Zero);
                Assert.That(streaming.PrepareArrival(new EntityCoordinates(map.MapUid, new Vector2(8192)), 64), Is.False);
                File.WriteAllBytes(file, saved); region.GetType().GetField("Retry")!.SetValue(region, TimeSpan.Zero);
            });
        }
        finally { await pair.Server.WaitPost(() => em.System<SpaceChunkSystem>().Log.Level = previous); }
        await Pump(pair, () => em.System<SpaceChunkSystem>().SleepingRegions == 0);
        await pair.Server.WaitAssertion(() => Assert.That(em.EntityExists(Named(em, "DL-retry-hull")), Is.True));
        await Finish(pair, disk);
    }

    [Test]
    public async Task AChangeDuringCaptureRetainsTheOriginalAndUnpausesIt()
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap(); var em = pair.Server.EntMan;
        var field = typeof(SpaceChunkSystem).GetField("_work", Private)!;
        await pair.Server.WaitAssertion(() =>
        {
            em.EnsureComponent<SpaceEnvironmentComponent>(map.MapUid);
            for (var i = 0; i < 30; i++) em.SpawnEntity(null, map.GridCoords);
            ExpireIdle(em);
        });
        await Pump(pair, () => field.GetValue(em.System<SpaceChunkSystem>()) is { } work &&
            (bool)work.GetType().GetField("Watching")!.GetValue(work)!);
        await pair.Server.WaitAssertion(() => em.System<MetaDataSystem>().SetEntityName(map.Grid, "Changed during snapshot"));
        await Pump(pair, () => field.GetValue(em.System<SpaceChunkSystem>()) == null && !em.GetComponent<MetaDataComponent>(map.Grid).EntityPaused);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.EntityExists(map.Grid), Is.True);
            Assert.That(em.GetComponent<MetaDataComponent>(map.Grid).EntityName, Is.EqualTo("Changed during snapshot"));
            Assert.That(em.System<SpaceChunkSystem>().SleepingRegions, Is.Zero);
        });
        await Finish(pair, disk);
    }

    // The caller owns a destructive pair so crew and their ship stay alive through the disk cycle.
    internal static async Task<EntityUid> RoundTripForRevisit(ServerIntegrationInstance server, EntityUid surface)
    {
        var pair = new Harness(server);
        await using var disk = await UseDisk(pair);
        var em = server.EntMan;
        var sectors = em.System<Content.Server._DeepLagoon.Voyages.SectorExpeditionSystem>();
        var type = sectors.GetType();
        var key = ("DL-test-revisit", 1);
        object Field(string name) => type.GetField(name, Private)!.GetValue(sectors)!;
        bool CanRetire() => (bool)type.GetMethod("CanRetireSector", Private)!.Invoke(sectors, new object[] { key.Item1 })!;
        await server.WaitAssertion(() =>
        {
            var mission = em.GetComponent<Content.Server.Salvage.Expeditions.SalvageExpeditionComponent>(surface);
            mission.Stage = Content.Shared.Salvage.Expeditions.ExpeditionStage.Running;
            mission.Completed = true;
            em.System<Content.Server.Salvage.SalvageSystem>().RestoreSettledSectorSurface(surface, true);
            ((HashSet<EntityUid>)Field("_retainedPlanets")).Add(surface);
            ((IDictionary)Field("_planetMaps"))[key] = surface;
            ((IDictionary)Field("_landingOrigins"))[surface] = new Vector2(10, 10);
            ((IDictionary)Field("_planetIdleSince"))[surface] = TimeSpan.FromDays(-1);
            Assert.That(CanRetire(), Is.False);
            type.GetMethod("QueueIdlePlanetSnapshots", Private)!.Invoke(sectors, null);
        });
        await PumpPlanetCapture(pair, () => !em.EntityExists(surface) && ((IDictionary)Field("_sleepingPlanets")).Contains(key));
        Task restore = null;
        await server.WaitAssertion(() =>
        {
            Assert.That(CanRetire(), Is.True);
            restore = (Task)type.GetMethod("RestoreSleepingPlanet", Private)!.Invoke(sectors, new object[] { key })!;
            Assert.That(CanRetire(), Is.False);
        });
        await Pump(pair, () => restore.IsCompleted);
        await restore;
        EntityUid restored = default;
        await server.WaitAssertion(() =>
        {
            restored = (EntityUid)((IDictionary)Field("_planetMaps"))[key]!;
            Assert.That(restored, Is.Not.EqualTo(surface));
            Assert.That(CanRetire(), Is.False);
            Assert.That((bool)type.GetMethod("CanJoinPlanet", Private)!.Invoke(sectors, new object[] { restored })!, Is.True);
        });
        return restored;
    }

    [Test]
    public async Task PausedPlanetPreservesVelocityUntilItWakes()
    {
        await using var pair = await StartHarness();
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var uid = em.SpawnEntity("Crowbar", map.GridCoords);
            var body = em.GetComponent<PhysicsComponent>(uid);
            var physics = em.System<SharedPhysicsSystem>();
            var friction = em.System<Content.Shared.Friction.TileFrictionController>();
            var maps = em.System<SharedMapSystem>();
            var velocity = new Vector2(5, 0);
            physics.SetBodyType(uid, BodyType.KinematicController, body: body);
            physics.SetLinearVelocity(uid, velocity, body: body);

            maps.SetPaused(map.MapId, true);
            friction.UpdateBeforeSolve(false, 1f / 30);
            Assert.That(body.LinearVelocity, Is.EqualTo(velocity));

            maps.SetPaused(map.MapId, false);
            friction.UpdateBeforeSolve(false, 1f / 30);
            Assert.That(body.LinearVelocity.Length(), Is.LessThan(velocity.Length()));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task PausedPlanetFreezesInternalBatteriesUntilItWakes()
    {
        await using var pair = await StartHarness();
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        BatteryComponent battery = null;
        ApcPowerReceiverBatteryComponent backup = null;
        await pair.Server.WaitAssertion(() =>
        {
            var uid = em.SpawnEntity(null, map.GridCoords);
            var receiver = em.EnsureComponent<Content.Server.Power.Components.ApcPowerReceiverComponent>(uid);
            receiver.NeedsPower = true;
            receiver.Load = 5;
            battery = em.EnsureComponent<BatteryComponent>(uid);
            backup = em.EnsureComponent<ApcPowerReceiverBatteryComponent>(uid);
#pragma warning disable RA0002 // Seed a disconnected device before the first simulation tick.
            battery.MaxCharge = battery.CurrentCharge = 100;
#pragma warning restore RA0002
            em.System<SharedMapSystem>().SetPaused(map.MapId, true);
        });
        await pair.RunTicksSync(30);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(battery.CurrentCharge, Is.EqualTo(100));
            Assert.That(backup.Enabled, Is.False);
            em.System<SharedMapSystem>().SetPaused(map.MapId, false);
        });
        await pair.RunTicksSync(30);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(battery.CurrentCharge, Is.LessThan(100));
            Assert.That(backup.Enabled, Is.True);
        });
        await pair.CleanReturnAsync();
    }

    [TestCase(false), TestCase(true)]
    public async Task EmptyPlanetRoundTripKeepsMissionProgressLootAndRemovedTiles(bool pathSong)
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap(); var em = pair.Server.EntMan;
        var type = typeof(Content.Server._DeepLagoon.Voyages.SectorExpeditionSystem);
        var system = em.System<Content.Server._DeepLagoon.Voyages.SectorExpeditionSystem>();
        object Field(string name) => type.GetField(name, Private)!.GetValue(system)!;
        var key = ("DL-test-surface", 1);
        string selectedSong = null;
        EntityUid originalHelper = default;
        EntityUid takenLoot = default;
        EntityUid vendorGrid = default;
        long lootDue = 0;
        var partialChunk = new Vector2i(128, 128);
        await pair.Server.WaitAssertion(() =>
        {
            // Planet terrain is a map-grid, rather than a second movable hull.
            var maps = em.System<SharedMapSystem>();
            var floor = map.Tile.Tile;
            em.DeleteEntity(map.Grid);
            var terrain = em.EnsureComponent<MapGridComponent>(map.MapUid);
            maps.SetTile(map.MapUid, terrain, Vector2i.Zero, floor);
            var mission = em.AddComponent<Content.Server.Salvage.Expeditions.SalvageExpeditionComponent>(map.MapUid);
            mission.MissionParams = new Content.Shared.Salvage.Expeditions.SalvageMissionParams
                { Index = 42, Seed = 71, MissionType = Content.Shared.Salvage.SalvageMissionType.Elimination };
            mission.Stage = Content.Shared.Salvage.Expeditions.ExpeditionStage.Running;
            mission.Completed = true; mission.ObjectivesTotal = 5; mission.ObjectivesCompleted = 3; mission.RewardAmount = 12345;
            mission.MissionDuration = TimeSpan.FromMinutes(6);
            if (pathSong) mission.SelectedSong = new Robust.Shared.Audio.ResolvedPathSpecifier("/Audio/Misc/notice1.ogg");
            selectedSong = mission.SelectedSong.ToString();
            em.System<Content.Server.Salvage.SalvageSystem>().RestoreSettledSectorSurface(map.MapUid, true);
            var npc = em.SpawnEntity(null, new EntityCoordinates(map.MapUid, new Vector2(.5f)));
            em.System<MetaDataSystem>().SetEntityName(npc, "DL-planet-steering");
            em.EnsureComponent<Content.Server.NPC.Components.NPCSteeringComponent>(npc).DoAfterId = new(npc, 17);
            var creature = em.SpawnEntity("MobHorrorExpeditions", new EntityCoordinates(map.MapUid, new Vector2(.5f)));
            em.System<MetaDataSystem>().SetEntityName(creature, "DL-planet-creature");
            originalHelper = em.GetComponent<ActionGunComponent>(creature).Gun!.Value;
            Assert.That(em.GetComponent<TransformComponent>(originalHelper).MapUid, Is.Null);
            var wall = em.SpawnEntity("WallSolid", new EntityCoordinates(map.MapUid, new Vector2(.5f)));
            em.System<MetaDataSystem>().SetEntityName(wall, "DL-damaged-planet-wall");
            em.System<DamageableSystem>().TryChangeDamage(wall,
                new DamageSpecifier { DamageDict = new() { ["Blunt"] = 7 } }, ignoreResistances: true);
            Assert.That(em.GetComponent<DamageableComponent>(wall).TotalDamage.Float(), Is.EqualTo(7));
            var loot = em.SpawnEntity("Crowbar", new EntityCoordinates(map.MapUid, new Vector2(.5f)));
            em.System<SharedTransformSystem>().SetCoordinates(loot, new EntityCoordinates(map.MapUid, new Vector2(.6f)));
            lootDue = em.GetComponent<LooseItemCleanupComponent>(loot).Due;
            em.System<MetaDataSystem>().SetEntityName(loot, "DL-planet-loot");
            em.EnsureComponent<ExpeditionLootOriginComponent>(loot).Expedition = map.MapUid;
            em.EnsureComponent<VendingMachinePurchaseComponent>(loot).PurchaseGrid = map.MapUid;
            var otherMap = maps.CreateMap();
            vendorGrid = maps.CreateGridEntity(em.GetComponent<MapComponent>(otherMap).MapId).Owner;
            takenLoot = em.SpawnEntity("Crowbar", new EntityCoordinates(otherMap, new Vector2(.5f)));
            em.System<MetaDataSystem>().SetEntityName(takenLoot, "DL-taken-planet-loot");
            var importedCell = em.SpawnEntity("PowerCellMedium", new EntityCoordinates(map.MapUid, new Vector2(.5f)));
            em.System<MetaDataSystem>().SetEntityName(importedCell, "DL-imported-planet-cell");
            var foreignOrigin = em.EnsureComponent<ExpeditionLootOriginComponent>(importedCell);
            var purchase = em.EnsureComponent<VendingMachinePurchaseComponent>(importedCell);
            purchase.PurchaseGrid = vendorGrid;
            purchase.OriginalPurchasePrice = 712.5;
            foreignOrigin.Expedition = otherMap;
            foreignOrigin.Difficulty = DifficultyRating.Hazardous;
            foreignOrigin.MaximumTier = 4;
            var biome = em.AddComponent<Content.Shared.Parallax.Biomes.BiomeComponent>(map.MapUid);
            biome.Enabled = false;
            // Recreate authoritative runtime registries without generating terrain
            // or inferring fresh scenery from already modified objects.
#pragma warning disable RA0002
            biome.Seed = 71;
            biome.ModifiedTiles[Vector2i.Zero] = [new Vector2i(1, 0)];
            biome.LoadedChunks.Add(Vector2i.Zero);
            var biomes = em.System<Content.Server.Parallax.BiomeSystem>();
            biomes.RestoreResumingChunks(map.MapUid, [partialChunk]);
            Assert.That(biomes.CanPersistRuntimeBiome(map.MapUid), Is.True);
            biome.LoadedEntities[Vector2i.Zero] = new() { [loot] = Vector2i.Zero, [takenLoot] = new Vector2i(2, 0) };
#pragma warning restore RA0002
            maps.SetTile(map.MapUid, terrain, new Vector2i(1, 0), floor);
            maps.SetTile(map.MapUid, terrain, new Vector2i(1, 0), Tile.Empty);
            ((HashSet<EntityUid>)Field("_retainedPlanets")).Add(map.MapUid);
            ((IDictionary)Field("_planetMaps"))[key] = map.MapUid;
            ((IDictionary)Field("_landingOrigins"))[map.MapUid] = new Vector2(19, 23);
            ((IDictionary)Field("_planetIdleSince"))[map.MapUid] = TimeSpan.FromDays(-1);
            maps.SetPaused(map.MapId, true);
            type.GetMethod("QueueIdlePlanetSnapshots", Private)!.Invoke(system, null);
            Assert.That(purchase.PurchaseGrid, Is.EqualTo(vendorGrid));
        });
        await PumpPlanetCapture(pair, () => !em.EntityExists(map.MapUid) && ((IDictionary)Field("_sleepingPlanets")).Count == 1);
        if (pathSong)
        {
            // Exercise the same mission and loot assertions using only the verified backup.
            var file = Directory.GetFiles(disk.Path, "*.yml", SearchOption.AllDirectories).Single();
            Assert.That(File.Exists(file + ".bak"), Is.True);
            File.WriteAllText(file, "damaged planet primary");
        }
        Task restore = null;
        await pair.Server.WaitAssertion(() => restore = (Task)type.GetMethod("RestoreSleepingPlanet", Private)!.Invoke(system, new object[] { key })!);
        await Pump(pair, () => restore.IsCompleted);
        await restore;
        await pair.Server.WaitAssertion(() =>
        {
            var restored = (EntityUid)((IDictionary)Field("_planetMaps"))[key]!;
            Assert.That(restored, Is.Not.EqualTo(map.MapUid));
            var npc = Named(em, "DL-planet-steering");
            Assert.That(em.GetComponent<Content.Server.NPC.Components.NPCSteeringComponent>(npc).DoAfterId, Is.Null);
            var action = em.GetComponent<ActionGunComponent>(Named(em, "DL-planet-creature"));
            Assert.That(em.EntityExists(originalHelper), Is.False);
            Assert.That(em.EntityExists(action.Gun), Is.True);
            Assert.That(em.GetComponent<TransformComponent>(action.Gun!.Value).MapUid, Is.Null);
            Assert.That(em.GetComponent<TransformComponent>(action.ActionEntity!.Value).MapUid, Is.EqualTo(restored));
            var mission = em.GetComponent<Content.Server.Salvage.Expeditions.SalvageExpeditionComponent>(restored);
            Assert.That((mission.MissionParams.Seed, mission.Completed, mission.ObjectivesTotal, mission.ObjectivesCompleted, mission.RewardAmount), Is.EqualTo((71, true, 5, 3, 12345)));
            Assert.That(em.System<Content.Server.Salvage.SalvageSystem>().IsSettledSectorSurface(restored), Is.True);
            Assert.That(mission.SelectedSong.ToString(), Is.EqualTo(selectedSong));
            var wall = Named(em, "DL-damaged-planet-wall");
            Assert.That(em.GetComponent<TransformComponent>(wall).MapUid, Is.EqualTo(restored));
            Assert.That(em.GetComponent<DamageableComponent>(wall).Damage.DamageDict["Blunt"].Float(), Is.EqualTo(7));
            Assert.That(em.GetComponent<DamageableComponent>(wall).TotalDamage.Float(), Is.EqualTo(7));
            var biome = em.GetComponent<Content.Shared.Parallax.Biomes.BiomeComponent>(restored);
            Assert.That(biome.Seed, Is.EqualTo(71));
            Assert.That(biome.LoadedChunks, Does.Contain(Vector2i.Zero));
            Assert.That(biome.ModifiedTiles[Vector2i.Zero], Is.EquivalentTo(new[] { new Vector2i(1, 0), new Vector2i(2, 0) }));
            Assert.That(biome.LoadedEntities[Vector2i.Zero].Keys, Is.EquivalentTo(new[] { Named(em, "DL-planet-loot") }));
            Assert.That(Named(em, "DL-taken-planet-loot"), Is.EqualTo(takenLoot), "Taken scenery must not respawn when the planet returns.");
            var imported = Named(em, "DL-imported-planet-cell");
            var purchase = em.GetComponent<VendingMachinePurchaseComponent>(imported);
            Assert.That(purchase.PurchaseGrid, Is.EqualTo(vendorGrid));
            Assert.That(purchase.OriginalPurchasePrice, Is.EqualTo(712.5));
            Assert.That(em.GetComponent<VendingMachinePurchaseComponent>(Named(em, "DL-planet-loot")).PurchaseGrid, Is.EqualTo(restored));
            Assert.That(em.GetComponent<LooseItemCleanupComponent>(Named(em, "DL-planet-loot")).Due, Is.EqualTo(lootDue));
            Assert.That(em.HasComponent<LooseItemCleanupComponent>(imported), Is.False);
            Assert.That(em.System<Content.Server.Parallax.BiomeSystem>().CaptureResumingChunks(restored), Is.EquivalentTo(new[] { partialChunk }));
            Assert.That(mission.SnapshotResumingChunks, Is.Null);
            Assert.That(mission.SnapshotPurchaseGrids, Is.Null);
            var importedOrigin = em.GetComponent<ExpeditionLootOriginComponent>(imported);
            Assert.That(em.GetComponent<TransformComponent>(imported).MapUid, Is.EqualTo(restored));
            Assert.That(importedOrigin.Expedition, Is.EqualTo(EntityUid.Invalid));
            Assert.That((importedOrigin.Difficulty, importedOrigin.MaximumTier),
                Is.EqualTo((DifficultyRating.Hazardous, 4)));
            var localOrigin = em.GetComponent<ExpeditionLootOriginComponent>(Named(em, "DL-planet-loot"));
            Assert.That(localOrigin.Expedition, Is.EqualTo(restored));
            var tracking = (IDictionary)typeof(Content.Server.Parallax.BiomeSystem).GetField("_generatedEntityTiles", Private)!
                .GetValue(em.System<Content.Server.Parallax.BiomeSystem>())!;
            Assert.That(tracking.Contains(Named(em, "DL-planet-loot")), Is.True);
            Assert.That(em.GetComponent<TransformComponent>(Named(em, "DL-planet-loot")).MapUid, Is.EqualTo(restored));
            var grid = em.GetComponent<TransformComponent>(Named(em, "DL-planet-loot")).GridUid!.Value;
            Assert.That(em.System<SharedMapSystem>().GetTileRef(grid, em.GetComponent<MapGridComponent>(grid), new Vector2i(1, 0)).Tile, Is.EqualTo(Tile.Empty));
        });
        await Finish(pair, disk);
    }

    [TestCase(false), TestCase(true)]
    [Explicit("Local cold-set CPU/memory benchmark; includes real disk persistence, no rendered/network clients.")]
    public async Task ColdSetLoadAndMemoryMeasurement(bool enabled)
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap(); var em = pair.Server.EntMan;
        var originals = new List<EntityUid>();
        const int grids = 48, items = 256;
        await pair.Server.WaitAssertion(() =>
        {
            pair.Server.ResolveDependency<IConfigurationManager>().SetCVar(SpaceChunkCVars.Enabled, enabled);
            em.DeleteEntity(map.Grid);
            em.EnsureComponent<SpaceEnvironmentComponent>(map.MapUid);
            var maps = em.System<SharedMapSystem>();
            for (var index = 0; index < grids; index++)
            {
                var grid = maps.CreateGridEntity(map.MapId);
                originals.Add(grid.Owner);
                em.System<SharedTransformSystem>().SetCoordinates(grid.Owner, new EntityCoordinates(map.MapUid, new Vector2(index * 4096, 0)));
                for (var i = 0; i < items; i++)
                {
                    maps.SetTile(grid, new Vector2i(i % 16, i / 16), map.Tile.Tile);
                    em.SpawnEntity("SheetSteel1", new EntityCoordinates(grid, new Vector2(i % 16 + .5f, i / 16 + .5f)));
                }
            }
        });
        await pair.RunTicksSync(30);
        await pair.Server.WaitAssertion(() => Assert.That(em.System<SpaceChunkSystem>().TrackedRoots,
            Is.EqualTo(enabled ? grids : 0), "Every newly created unmoved hull must be indexed before benchmarking eviction."));
        object Memory(string stage)
        {
            using var process = Process.GetCurrentProcess(); process.Refresh();
            return new { stage, managed = GC.GetTotalMemory(false), rss = process.WorkingSet64, privateBytes = process.PrivateMemorySize64,
                allocations = GC.GetTotalAllocatedBytes(true), gen2 = GC.CollectionCount(2), entities = em.Count<MetaDataComponent>(),
                cold = em.System<SpaceChunkSystem>().SleepingRegions, roots = em.System<SpaceChunkSystem>().TrackedRoots };
        }
        async Task<object> Measure(string stage)
        {
            var samples = new List<double>(); var before = GC.GetTotalAllocatedBytes(true);
            using var process = Process.GetCurrentProcess();
            var cpu = process.TotalProcessorTime;
            for (var i = 0; i < 10; i++)
            {
                var timer = Stopwatch.StartNew(); await pair.RunTicksSync(30);
                samples.Add(timer.Elapsed.TotalMilliseconds / 30);
            }
            process.Refresh();
            return new { stage, meanTickWithHarnessMs = samples.Average(), maxBatchTickMs = samples.Max(),
                cpuMsPerTick = (process.TotalProcessorTime - cpu).TotalMilliseconds / 300,
                allocatedBytes = GC.GetTotalAllocatedBytes(true) - before };
        }
        object beforeMemory = null, afterMemory = null, afterGc = null;
        // Comparable retained-heap endpoints; collections are outside timing.
        await pair.Server.WaitAssertion(() => { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); beforeMemory = Memory("resident"); });
        var beforeTicks = await Measure("resident");
        var eviction = Stopwatch.StartNew();
        if (enabled)
        {
            await pair.Server.WaitAssertion(() => ExpireIdle(em));
            await Pump(pair, () => originals.All(uid => !em.EntityExists(uid)) && em.System<SpaceChunkSystem>().SleepingRegions == grids, 30000);
        }
        eviction.Stop();
        await pair.Server.WaitAssertion(() => afterMemory = Memory("after-idle"));
        var afterTicks = await Measure("after-idle");
        // Diagnostic GC follows the timed work. RSS is not interpreted as retained heap.
        await pair.Server.WaitAssertion(() => { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); afterGc = Memory("diagnostic-gc"); });
        var result = new { enabled, grids, itemsPerGrid = items, connectedClients = 0, mode = "native integration server, uncapped ticks, no rendered client", beforeTicks, afterTicks,
            evictionMs = eviction.Elapsed.TotalMilliseconds, beforeMemory, afterMemory, afterGc };
        var output = Environment.GetEnvironmentVariable("DEEPLAGOON_CHUNK_BENCH_OUTPUT");
        var json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
        TestContext.Out.WriteLine(json);
        if (!string.IsNullOrEmpty(output)) File.WriteAllText(output, json);
        await Finish(pair, disk);
    }

    [Test, Explicit("Short local transfer/restore measurement; no network clients or production access.")]
    public async Task ShortTransferAndRestoreMeasurement()
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap(); var em = pair.Server.EntMan;
        var hulls = new List<EntityUid>(); var transfer = new List<double>(); double transferCpuMs = 0;
        EntityUid other = default;
        await pair.Server.WaitAssertion(() =>
        {
            pair.Server.ResolveDependency<IConfigurationManager>().SetCVar(SpaceChunkCVars.Enabled, false);
            em.DeleteEntity(map.Grid);
            em.EnsureComponent<SpaceEnvironmentComponent>(map.MapUid);
            var maps = em.System<SharedMapSystem>(); other = maps.CreateMap();
            for (var index = 0; index < 4; index++)
            {
                var grid = maps.CreateGridEntity(map.MapId); hulls.Add(grid);
                em.System<MetaDataSystem>().SetEntityName(grid, $"DL-short-transfer-{index}");
                for (var i = 0; i < 256; i++)
                {
                    maps.SetTile(grid, new Vector2i(i % 16, i / 16), map.Tile.Tile);
                    em.SpawnEntity("SheetSteel1", new EntityCoordinates(grid, new Vector2(i % 16 + .5f, i / 16 + .5f)));
                }
            }
        });
        await pair.RunTicksSync(3);
        await pair.Server.WaitAssertion(() =>
        {
            var transforms = em.System<SharedTransformSystem>();
            using var measuredProcess = Process.GetCurrentProcess();
            var cpuAt = measuredProcess.TotalProcessorTime;
            for (var repeat = 0; repeat < 100; repeat++)
            {
                var target = repeat % 2 == 0 ? other : map.MapUid;
                foreach (var hull in hulls)
                {
                    var watch = Stopwatch.StartNew();
                    transforms.SetCoordinates(hull, em.GetComponent<TransformComponent>(hull), new EntityCoordinates(target, new Vector2(100000, -100000)), rotation: new Angle(.37));
                    watch.Stop(); if (repeat >= 2) transfer.Add(watch.Elapsed.TotalMilliseconds);
                }
            }
            measuredProcess.Refresh(); transferCpuMs = (measuredProcess.TotalProcessorTime - cpuAt).TotalMilliseconds;
            for (var i = 0; i < hulls.Count; i++)
                transforms.SetCoordinates(hulls[i], em.GetComponent<TransformComponent>(hulls[i]), new EntityCoordinates(map.MapUid, new Vector2(i * 4096, 0)), rotation: Angle.Zero);
            em.DeleteEntity(other);
        });
        // Let traversal, atmosphere and navigation settle after the measured
        // teleports before asking the native snapshot guard to freeze the graph.
        await pair.RunTicksSync(30);
        await pair.Server.WaitAssertion(() =>
        {
            pair.Server.ResolveDependency<IConfigurationManager>().SetCVar(SpaceChunkCVars.Enabled, true);
            ExpireIdle(em);
        });
        await Pump(pair, () => em.System<SpaceChunkSystem>().SleepingRegions == 4 && hulls.All(u => !em.EntityExists(u)), 3000);
        var loadTicks = 0; var phaseTicks = new Dictionary<string, int>(); var maxPrefetch = 0;
        using var loadProcess = Process.GetCurrentProcess(); var loadCpuAt = loadProcess.TotalProcessorTime;
        var elapsed = Stopwatch.StartNew();
        await pair.Server.WaitAssertion(() => pair.Server.ResolveDependency<IConfigurationManager>().SetCVar(SpaceChunkCVars.Enabled, false));
        var done = false;
        for (; loadTicks < 3000 && !done; loadTicks++)
        {
            await pair.RunTicksSync(1); await Task.Delay(1);
            await pair.Server.WaitAssertion(() =>
            {
                var chunks = em.System<SpaceChunkSystem>();
                if (typeof(SpaceChunkSystem).GetField("_prefetchedRegions", Private) is { } prefetchedField)
                {
                    var count = ((IDictionary)prefetchedField.GetValue(chunks)!).Count;
                    Assert.That(count, Is.LessThanOrEqualTo(2)); maxPrefetch = Math.Max(maxPrefetch, count);
                }
                var work = typeof(SpaceChunkSystem).GetField("_load", Private)!.GetValue(chunks);
                var phase = work == null ? "queue/wake" : "load";
                if (work != null)
                {
                    var reader = work.GetType().GetField("Reader")!.GetValue(work)!;
                    phase = reader.GetType().GetProperty("Phase")?.GetValue(reader)?.ToString() ?? phase;
                }
                phaseTicks[phase] = phaseTicks.GetValueOrDefault(phase) + 1;
                done = chunks.SleepingRegions == 0 && em.Count<MapGridComponent>() == 4 &&
                    ((Queue<EntityUid>)typeof(SpaceChunkSystem).GetField("_wake", Private)!.GetValue(chunks)!).Count == 0;
            });
        }
        elapsed.Stop(); loadProcess.Refresh(); var loadCpuMs = (loadProcess.TotalProcessorTime - loadCpuAt).TotalMilliseconds;
        Assert.That(done, Is.True);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.EntityQuery<StackComponent>(true).Count(s => em.GetComponent<MetaDataComponent>(s.Owner).EntityPrototype?.ID == "SheetSteel1"), Is.EqualTo(1024));
            for (var i = 0; i < 4; i++) Assert.That(em.GetComponent<TransformComponent>(Named(em, $"DL-short-transfer-{i}")).MapUid, Is.EqualTo(map.MapUid));
        });
        transfer.Sort();
        var report = JsonSerializer.Serialize(new { primary = 1024, grids = 4, transferMeanMs = transfer.Average(),
            transferP95Ms = transfer[(int)(transfer.Count * .95)], transferMaxMs = transfer[^1], transferCpuMs,
            transferCalls = 400, loadTicks, loadCpuMs,
            loadWallMs = elapsed.Elapsed.TotalMilliseconds, phaseTicks, maxPrefetch, budgetMs = .5 }, new JsonSerializerOptions { WriteIndented = true });
        TestContext.Out.WriteLine(report);
        var output = Environment.GetEnvironmentVariable("DEEPLAGOON_SHORT_TRANSFER_OUTPUT");
        if (!string.IsNullOrEmpty(output)) File.WriteAllText(output, report);
        await Finish(pair, disk);
    }

    [Test, Explicit("Local repeated disk restore and retained-memory measurement.")]
    public async Task RepeatedColdSetRestorationMeasuresMemoryWithoutDuplicatingObjects()
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap(); var em = pair.Server.EntMan;
        const int grids = 8, items = 64;
        await pair.Server.WaitAssertion(() =>
        {
            em.DeleteEntity(map.Grid);
            em.EnsureComponent<SpaceEnvironmentComponent>(map.MapUid);
            var maps = em.System<SharedMapSystem>();
            for (var index = 0; index < grids; index++)
            {
                var grid = maps.CreateGridEntity(map.MapId);
                em.System<SharedPhysicsSystem>().SetBodyType(grid, BodyType.Static);
                em.System<SharedTransformSystem>().SetCoordinates(grid.Owner, new EntityCoordinates(map.MapUid, new Vector2(index * 4096, 0)));
                em.System<MetaDataSystem>().SetEntityName(grid.Owner, $"DL-restore-cycle-{index}");
                for (var i = 0; i < items; i++)
                {
                    maps.SetTile(grid, new Vector2i(i % 8, i / 8), map.Tile.Tile);
                    em.SpawnEntity("SheetSteel1", new EntityCoordinates(grid, new Vector2(i % 8 + .5f, i / 8 + .5f)));
                }
            }
        });
        await pair.RunTicksSync(30);
        int expected = 0;
        var natural = Environment.GetEnvironmentVariable("DEEPLAGOON_CHUNK_BENCH_NATURAL_GC") == "1";
        var pollTicks = natural ? 16 : 1;
        object Memory(string stage)
        {
            if (!natural || stage is "initial-resident" or "final-diagnostic")
            {
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            }
            using var process = Process.GetCurrentProcess(); process.Refresh();
            var gc = GC.GetGCMemoryInfo();
            return new { stage, managed = GC.GetTotalMemory(false), rss = process.WorkingSet64,
                privateBytes = process.PrivateMemorySize64, committedHeap = gc.TotalCommittedBytes,
                heapAtLastCollection = gc.HeapSizeBytes, fragmentationAtLastCollection = gc.FragmentedBytes,
                gen2 = GC.CollectionCount(2), allocations = GC.GetTotalAllocatedBytes(true),
                entities = em.Count<MetaDataComponent>(),
                grids = em.Count<MapGridComponent>(), maps = em.Count<MapComponent>(), cold = em.System<SpaceChunkSystem>().SleepingRegions };
        }
        object resident = null;
        await pair.Server.WaitAssertion(() => { expected = em.Count<MetaDataComponent>(); resident = Memory("initial-resident"); });
        var cycles = new List<object>();
        // Longer local runs distinguish first-use caches from per-cycle growth.
        var repetitions = int.TryParse(Environment.GetEnvironmentVariable("DEEPLAGOON_CHUNK_BENCH_CYCLES"), out var requested)
            ? Math.Clamp(requested, 3, 120) : 3;
        for (var cycle = 0; cycle < repetitions; cycle++)
        {
            await pair.Server.WaitAssertion(() =>
            {
                pair.Server.ResolveDependency<IConfigurationManager>().SetCVar(SpaceChunkCVars.Enabled, true);
                ExpireIdle(em);
            });
            var saving = Stopwatch.StartNew();
            await Pump(pair, () => em.System<SpaceChunkSystem>().SleepingRegions == grids && em.Count<MetaDataComponent>() == 1, 4000, pollTicks);
            saving.Stop();
            object cold = null;
            await pair.Server.WaitAssertion(() => cold = Memory("cold"));
            var loading = Stopwatch.StartNew();
            await pair.Server.WaitAssertion(() => pair.Server.ResolveDependency<IConfigurationManager>().SetCVar(SpaceChunkCVars.Enabled, false));
            await Pump(pair, () => em.System<SpaceChunkSystem>().SleepingRegions == 0 && em.Count<MapGridComponent>() == grids && em.Count<MapComponent>() == 1 &&
                ((Queue<EntityUid>)typeof(SpaceChunkSystem).GetField("_wake", Private)!.GetValue(em.System<SpaceChunkSystem>())!).Count == 0, 4000, pollTicks);
            // The real idle interval is 120 seconds. Let restored physics finish
            // its first frames before this fixture artificially expires that
            // interval again; a changed snapshot correctly stays resident.
            await pair.RunTicksSync(30);
            loading.Stop();
            object restored = null;
            await pair.Server.WaitAssertion(() =>
            {
                Assert.That(em.Count<MetaDataComponent>(), Is.EqualTo(expected), "Repeated restore must not add or lose runtime children.");
                for (var index = 0; index < grids; index++)
                {
                    var hull = Named(em, $"DL-restore-cycle-{index}");
                    Assert.That(em.GetComponent<TransformComponent>(hull).MapUid, Is.EqualTo(map.MapUid));
                    Assert.That(em.GetComponent<TransformComponent>(hull).LocalPosition, Is.EqualTo(new Vector2(index * 4096, 0)));
                }
                restored = Memory("restored");
            });
            cycles.Add(new { cycle = cycle + 1, saveMs = saving.Elapsed.TotalMilliseconds, restoreMs = loading.Elapsed.TotalMilliseconds, cold, restored });
        }
        object final = null;
        if (natural)
            await pair.Server.WaitAssertion(() => final = Memory("final-diagnostic"));
        var result = new { grids, itemsPerGrid = items, connectedClients = 0, expectedEntities = expected,
            mode = "native integration server, diagnostic GC outside timing", natural, pollTicks, resident, cycles, final };
        var json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
        TestContext.Out.WriteLine(json);
        var output = Environment.GetEnvironmentVariable("DEEPLAGOON_CHUNK_BENCH_OUTPUT");
        if (!string.IsNullOrEmpty(output)) File.WriteAllText(output, json);
        await Finish(pair, disk);
    }
}
