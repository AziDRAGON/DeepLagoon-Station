using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.Cleanup;
using Content.Server._DeepLagoon.Performance;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Server._DeepLagoon.SpaceChunks;
using Content.Server._Mono.Cleanup;
using Content.Server._Mono.Spawning;
using Content.Server.Power.Components;
using Content.Server.Power.EntitySystems;
using Content.Server.Shuttles.Components;
using Content.Server.Spawners.Components;
using Content.Server.Worldgen.Components;
using Content.Server.Worldgen.Components.Debris;
using Content.Server.Worldgen.Systems;
using Content.Shared.Damage;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared.Damage.Systems;
using Content.Shared.Mind;
using Content.Shared.Power.Components;
using Content.Shared.Shuttles.Components;
using Content.Shared.Stacks;
using Content.Shared.Storage;
using Robust.Shared.GameObjects;
using Robust.Server.Physics;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;
using Robust.Shared.Containers;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

public sealed partial class SpaceChunkPersistenceTests
{
    private static EntityUid CreateDroneCell(Harness pair, SpaceMap map, string source)
    {
        var em = pair.Server.EntMan;
        var prototypes = pair.Server.ResolveDependency<IPrototypeManager>();
        if (!prototypes.HasIndex<EntityPrototype>("DLDroneNestedTableTest"))
        {
            prototypes.LoadString("""
                - type: noiseChannel
                  id: DLDroneSinglePointDensityTest
                  outputMultiplier: 0
                  minimum: 256
                - type: entity
                  id: DLDroneRandomTest
                  parent: MarkerBase
                  components:
                  - type: RandomSpawner
                    prototypes: [SpawnDroneMote]
                    offset: 0
                - type: entity
                  id: DLDroneNestedTableTest
                  parent: MarkerBase
                  components:
                  - type: EntityTableSpawner
                    offset: 0
                    table: !type:AllSelector
                      children:
                      - id: DLDroneRandomTest
                - type: entity
                  id: DLDroneMultipleOutputsTest
                  parent: MarkerBase
                  components:
                  - type: EntityTableSpawner
                    offset: 0
                    table: !type:AllSelector
                      children:
                      - id: SpawnDroneMote
                      - id: SpawnDroneMote
                - type: entity
                  id: DLDroneEmptyRollTest
                  parent: MarkerBase
                  components:
                  - type: RandomSpawner
                    chance: 0
                    prototypes: [SpawnDroneMote]
                """);
            prototypes.ResolveResults();
        }
        var chunkProto = "DLDroneCellTest" + source;
        if (!prototypes.HasIndex<EntityPrototype>(chunkProto))
        {
            prototypes.LoadString($"""
                - type: entity
                  id: {chunkProto}
                  parent: WorldChunk
                  components:
                  - type: DebrisFeaturePlacerController
                    densityNoiseChannel: DLDroneSinglePointDensityTest
                    randomCancelChance: 0
                    safetyZoneRadius: 0
                  - type: SimpleDebrisSelector
                    debrisTable:
                    - id: {source}
                """);
            prototypes.ResolveResults();
        }
        em.DeleteEntity(map.Grid);
        var world = em.AddComponent<WorldControllerComponent>(map.MapUid);
#pragma warning disable RA0002
        world.ChunkProto = chunkProto;
#pragma warning restore RA0002
        var chunk = em.System<WorldControllerSystem>().GetOrCreateChunk(Vector2i.Zero, map.MapUid)!.Value;
        em.AddComponent<LoadedChunkComponent>(chunk);
        return chunk;
    }

    private static HashSet<EntityUid> DroneGrids(IEntityManager em, EntityUid map)
    {
        var result = new HashSet<EntityUid>();
        var query = em.AllEntityQueryEnumerator<NpcDroneCleanupComponent, MapGridComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out _, out var transform))
            if (transform.MapUid == map) result.Add(uid);
        return result;
    }

    private static List<EntityUid> DroneGraph(IEntityManager em, EntityUid root)
    {
        var result = new List<EntityUid>();
        var pending = new Stack<EntityUid>();
        pending.Push(root);
        while (pending.TryPop(out var uid))
        {
            result.Add(uid);
            var children = em.GetComponent<TransformComponent>(uid).ChildEnumerator;
            while (children.MoveNext(out var child)) pending.Push(child);
        }
        return result;
    }

    private static void PauseDrone(IEntityManager em, EntityUid root)
    {
        foreach (var uid in DroneGraph(em, root))
            em.System<MetaDataSystem>().SetEntityPaused(uid, true);
    }

    private static void ReloadDroneCell(IEntityManager em, EntityUid chunk)
    {
        if (em.HasComponent<LoadedChunkComponent>(chunk)) em.RemoveComponent<LoadedChunkComponent>(chunk);
        em.AddComponent<LoadedChunkComponent>(chunk);
    }

    [TestCase("SpawnDroneQuake", 1)]
    [TestCase("MonoDroneSpawnerT0", 1)]
    [TestCase("MonoDroneSpawnerT1", 1)]
    [TestCase("MonoDroneSpawnerT2Inner", 1)]
    [TestCase("MonoDroneSpawnerT2Middle", 1)]
    [TestCase("MonoDroneSpawnerT2Far", 1)]
    [TestCase("DLDroneNestedTableTest", 1)]
    [TestCase("DLDroneMultipleOutputsTest", 2)]
    [TestCase("DLDroneEmptyRollTest", 0)]
    public async Task WorldgenDroneMarkersOwnTheirActualResultsWithoutDuplicateVisits(string source, int expected)
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap(); var em = pair.Server.EntMan;
        EntityUid chunk = default;
        HashSet<EntityUid> originals = null;
        await pair.Server.WaitAssertion(() =>
        {
            chunk = CreateDroneCell(pair, map, source);
            originals = DroneGrids(em, map.MapUid);
            Assert.That(originals, Has.Count.EqualTo(expected));
            var placer = em.GetComponent<DebrisFeaturePlacerControllerComponent>(chunk);
            Assert.That(placer.OwnedDebris.Values.Select(uid => uid!.Value), Is.EquivalentTo(originals));
            foreach (var uid in originals)
            {
                var owner = em.GetComponent<OwnedDebrisComponent>(uid);
                Assert.That(owner.OwningController, Is.EqualTo(chunk));
                Assert.That(placer.OwnedDebris[owner.LastKey], Is.EqualTo(uid));
                PauseDrone(em, uid);
            }
        });
        await pair.RunTicksSync(2); // Disposable markers finish their normal queued deletion.
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.Count<GridSpawnerComponent>(), Is.Zero, "Worldgen must not retain the grid-loading marker.");
            Assert.That(em.Count<RandomSpawnerComponent>(), Is.Zero);
            Assert.That(em.Count<EntityTableSpawnerComponent>(), Is.Zero);
            for (var visit = 0; visit < 2; visit++) ReloadDroneCell(em, chunk);
            Assert.That(DroneGrids(em, map.MapUid), Is.EquivalentTo(originals));
            Assert.That(em.GetComponent<DebrisFeaturePlacerControllerComponent>(chunk).OwnedDebris.Values
                .Select(uid => uid!.Value), Is.EquivalentTo(originals));
        });
        await Finish(pair, disk);
    }

    [TestCase("SpawnDroneQuake")]
    [TestCase("DLDroneNestedTableTest")]
    public async Task WorldgenDroneStateSurvivesColdRoundTripsWithoutRerolling(string source)
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap(); var em = pair.Server.EntMan;
        EntityUid chunk = default, original = default;
        int coreCount = 0;
        await pair.Server.WaitAssertion(() =>
        {
            chunk = CreateDroneCell(pair, map, source);
            original = DroneGrids(em, map.MapUid).Single();
            var graph = DroneGraph(em, original);
            var wall = graph.First(uid => em.HasComponent<DamageableComponent>(uid) &&
                em.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID.StartsWith("Wall", StringComparison.Ordinal) == true);
            em.System<DamageableSystem>().TryChangeDamage(wall,
                new DamageSpecifier { DamageDict = new() { ["Blunt"] = 7 } }, ignoreResistances: true);
            Assert.That(em.GetComponent<DamageableComponent>(wall).Damage.DamageDict["Blunt"].Float(), Is.EqualTo(7),
                "The fixture must damage the original wall before testing persistence.");
            em.System<MetaDataSystem>().SetEntityName(wall, "DL-drone-damaged-wall");
            em.System<MetaDataSystem>().SetEntityName(original, "DL-drone-saved-grid");
            coreCount = em.GetComponent<NpcDroneCleanupComponent>(original).Cores.Count;
            Assert.That(coreCount, Is.GreaterThan(0));
            em.EnsureComponent<GridCleanupGridComponent>(original).CleanupAccumulator = TimeSpan.FromSeconds(41);
            var coords = new EntityCoordinates(original, Vector2.Zero);
            var bag = em.SpawnEntity("ClothingBackpack", coords);
            em.System<MetaDataSystem>().SetEntityName(bag, "DL-drone-saved-bag");
            var steel = em.SpawnEntity("SheetSteel", coords);
            em.System<SharedStackSystem>().SetCount(steel, 17);
            Assert.That(em.System<SharedContainerSystem>().Insert(steel, em.GetComponent<StorageComponent>(bag).Container), Is.True);
            var cell = em.SpawnEntity("PowerCellHigh", coords);
            em.System<BatterySystem>().SetCharge(cell, 123);
            em.System<MetaDataSystem>().SetEntityName(cell, "DL-drone-saved-cell");
            PauseDrone(em, original); // An active, moving drone stays resident; freeze only the fixture.
        });
        await WaitForDamageEffects(pair, original);
        for (var cycle = 0; cycle < 2; cycle++)
        {
            await pair.Server.WaitAssertion(() =>
            {
                if (em.HasComponent<LoadedChunkComponent>(chunk)) em.RemoveComponent<LoadedChunkComponent>(chunk);
                ExpireIdle(em);
            });
            await Pump(pair, () => !em.EntityExists(original) && em.System<SpaceChunkSystem>().SleepingRegions == 1);
            await pair.Server.WaitAssertion(() => em.AddComponent<LoadedChunkComponent>(chunk));
            await Pump(pair, () => em.System<SpaceChunkSystem>().SleepingRegions == 0);
            await pair.Server.WaitAssertion(() =>
            {
                var restored = DroneGrids(em, map.MapUid).Single();
                Assert.That(restored, Is.Not.EqualTo(original));
                Assert.That(em.GetComponent<MetaDataComponent>(restored).EntityName, Is.EqualTo("DL-drone-saved-grid"));
                Assert.That(em.GetComponent<OwnedDebrisComponent>(restored).OwningController, Is.EqualTo(chunk));
                var drone = em.GetComponent<NpcDroneCleanupComponent>(restored);
                Assert.That(drone.Cores.Count, Is.EqualTo(coreCount));
                Assert.That(em.GetComponent<GridCleanupGridComponent>(restored).CleanupAccumulator,
                    Is.EqualTo(TimeSpan.FromSeconds(41)), "Ordinary grid cleanup progress must survive hibernation.");
                Assert.That(drone.Cores.All(uid => em.EntityExists(uid) && em.GetComponent<TransformComponent>(uid).GridUid == restored), Is.True);
                Assert.That(drone.Defeated, Is.False);
                Assert.That(em.GetComponent<DamageableComponent>(Named(em, "DL-drone-damaged-wall")).Damage.DamageDict["Blunt"].Float(), Is.EqualTo(7));
                Assert.That(em.GetComponent<DamageableComponent>(Named(em, "DL-drone-damaged-wall")).TotalDamage.Float(), Is.EqualTo(7));
                Assert.That(em.GetComponent<BatteryComponent>(Named(em, "DL-drone-saved-cell")).CurrentCharge, Is.EqualTo(123));
                var contents = em.GetComponent<StorageComponent>(Named(em, "DL-drone-saved-bag")).Container.ContainedEntities;
                Assert.That(contents.Count, Is.EqualTo(1));
                Assert.That(em.GetComponent<StackComponent>(contents.Single()).Count, Is.EqualTo(17));
                ReloadDroneCell(em, chunk);
                Assert.That(DroneGrids(em, map.MapUid), Is.EquivalentTo(new[] { restored }));
                original = restored;
            });
        }
        await Finish(pair, disk);
    }

    [Test]
    public async Task GridSpawnerOutsideWorldgenKeepsItsNormalMarkerLifecycle()
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap(); var em = pair.Server.EntMan;
        EntityUid marker = default, drone = default;
        await pair.Server.WaitAssertion(() =>
        {
            em.DeleteEntity(map.Grid);
            marker = em.SpawnEntity("SpawnDroneMote", new EntityCoordinates(map.MapUid, Vector2.Zero));
            drone = em.GetComponent<GridSpawnerComponent>(marker).SpawnedGrid!.Value;
            Assert.That(em.HasComponent<OwnedDebrisComponent>(drone), Is.False);
            PauseDrone(em, drone);
        });
        await pair.RunTicksSync(2);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.EntityExists(marker), Is.True);
            Assert.That(DroneGrids(em, map.MapUid), Is.EquivalentTo(new[] { drone }));
            Assert.That(em.HasComponent<OwnedDebrisComponent>(drone), Is.False);
        });
        await Finish(pair, disk);
    }

    [Test]
    public async Task DefeatedWorldgenDroneRemainsEligibleForTimedCleanupWithoutAnotherVisit()
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap(); var em = pair.Server.EntMan;
        EntityUid chunk = default, original = default;
        await pair.Server.WaitAssertion(() =>
        {
            chunk = CreateDroneCell(pair, map, "DLDroneNestedTableTest");
            original = DroneGrids(em, map.MapUid).Single();
            var drone = em.GetComponent<NpcDroneCleanupComponent>(original);
            Assert.That(drone.Cores, Is.Not.Empty);
            foreach (var core in drone.Cores.ToArray()) em.DeleteEntity(core);
            Assert.That(drone.Defeated, Is.True);
            em.RemoveComponent<LoadedChunkComponent>(chunk);
            ExpireIdle(em);
            Assert.That(em.System<AgeCleanupSystem>().IsUnclaimedDefeatedDrone(original), Is.True);
            Assert.That(typeof(SpaceChunkSystem).GetMethod("EligibleRoot", Private)!
                .Invoke(em.System<SpaceChunkSystem>(), new object[] { original, map.MapUid }), Is.False);
        });
        await pair.RunTicksSync(3);
        await pair.Server.WaitAssertion(() =>
        {
            var age = em.GetComponent<AgeCleanupComponent>(original);
            Assert.That(age.Kind, Is.EqualTo(AgeCleanupKind.DefeatedDrone));
            Assert.That(age.Due - age.Since, Is.EqualTo(TimeSpan.FromMinutes(15)));
            Assert.That(em.System<AgeCleanupSystem>().IsDue(original), Is.False);
            age.Due = pair.Server.ResolveDependency<IGameTiming>().CurTime;
            Assert.That(em.System<AgeCleanupSystem>().DeleteEligible([em.GetNetEntity(original)]), Is.EqualTo(1));
            Assert.That(em.System<StagedMapDeletionSystem>().IsPending(original), Is.True);
            Assert.That(em.IsQueuedForDeletion(original), Is.False);
        });
        await Pump(pair, () => !em.EntityExists(original));
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.HasComponent<LoadedChunkComponent>(chunk), Is.False);
            Assert.That(em.System<SpaceChunkSystem>().SleepingRegions, Is.Zero);
            Assert.That(em.GetComponent<DebrisFeaturePlacerControllerComponent>(chunk).OwnedDebris, Is.Empty);
            ReloadDroneCell(em, chunk);
            Assert.That(DroneGrids(em, map.MapUid).Single(), Is.Not.EqualTo(original));
        });
        await Finish(pair, disk);
    }

    [Test]
    public async Task DroneSplitClassifiesOnlyUnclaimedFragmentsWithoutLiveCoresAsWrecks()
    {
        await using var pair = await StartHarness();
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var maps = em.System<SharedMapSystem>();
            var age = em.System<AgeCleanupSystem>();
            var old = map.Grid.Owner;
            em.SpawnEntity("NpcDroneAiMedusa", map.GridCoords);
            var source = em.EnsureComponent<NpcDroneCleanupComponent>(old);
            Assert.That(source.Cores, Has.Count.EqualTo(1));

            var offset = 0;
            EntityUid Fragment(bool hasCore)
            {
                var part = maps.CreateGridEntity(map.MapId);
                em.System<SharedTransformSystem>().SetCoordinates(part.Owner,
                    new EntityCoordinates(map.MapUid, new Vector2(offset += 8, 0)));
                maps.SetTile(part, Vector2i.Zero, map.Tile.Tile);
                if (hasCore)
                    em.SpawnEntity("NpcDroneAiMedusa", new EntityCoordinates(part.Owner, new Vector2(.5f)));
                var split = new PostGridSplitEvent(old, part.Owner);
                em.EventBus.RaiseLocalEvent(old, ref split);
                return part.Owner;
            }

            var live = Fragment(true);
            Assert.That(em.GetComponent<NpcDroneCleanupComponent>(live).Cores, Has.Count.EqualTo(1));
            Assert.That(em.HasComponent<AgeCleanupComponent>(live), Is.False);
            var wreck = Fragment(false);
            Assert.That(age.IsUnclaimedDefeatedDrone(wreck), Is.True);
            Assert.That(em.GetComponent<AgeCleanupComponent>(wreck).Kind, Is.EqualTo(AgeCleanupKind.DefeatedDrone));
            Assert.That(age.IsUnclaimedDefeatedDrone(old), Is.False);

            var dock = em.AddComponent<DockingComponent>(em.SpawnEntity(null, new EntityCoordinates(wreck, new Vector2(.5f))));
            dock.DockedWith = old;
            Assert.That(age.IsUnclaimedDefeatedDrone(wreck), Is.False);
            dock.DockedWith = null;
            Assert.That(age.IsUnclaimedDefeatedDrone(wreck), Is.True);
            em.AddComponent<ParkingShuttleComponent>(wreck);
            Assert.That(age.IsUnclaimedDefeatedDrone(wreck), Is.False);

            em.AddComponent<ShipOwnershipComponent>(old);
            var claimed = Fragment(false);
            Assert.That(em.HasComponent<NpcDroneCleanupComponent>(claimed), Is.False);
            Assert.That(em.HasComponent<AgeCleanupComponent>(claimed), Is.False);
            Assert.That(em.System<GridCleanupSystem>().CanContinueGridCleanup(old, beforeFirstBranch: false), Is.False);
        });
    }

    [Test]
    public async Task CargoArrivingAfterAppraisalCancelsStaleGridRetirement()
    {
        await using var pair = await StartHarness();
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var retirement = em.System<StagedMapDeletionSystem>();
            var grid = map.Grid.Owner;
            var state = em.EnsureComponent<GridCleanupGridComponent>(grid);
            state.CleanupAccumulator = TimeSpan.MaxValue;
            state.IgnorePowered = state.IgnoreIFF = true;
            Assert.That(retirement.QueueGridCleanup(grid), Is.True);
            var cargo = em.SpawnEntity(null, map.GridCoords);
            em.EnsureComponent<Content.Shared.Cargo.Components.StaticPriceComponent>(cargo).Price = 100000;
            for (var i = 0; i < 10 && retirement.IsPending(grid); i++) retirement.Update(0);
            Assert.That(retirement.IsPending(grid), Is.False);
            Assert.That(em.EntityExists(grid) && em.EntityExists(cargo), Is.True);
        });
    }

    [Test]
    public async Task PlayerClaimBeforeFirstBranchCancelsAutomaticGridRetirement()
    {
        await using var pair = await StartHarness();
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var retirement = em.System<StagedMapDeletionSystem>();
            var cargo = em.SpawnEntity("Crowbar", map.GridCoords);
            var state = em.EnsureComponent<GridCleanupGridComponent>(map.Grid);
            state.CleanupAccumulator = TimeSpan.MaxValue;
            state.IgnorePrice = true;
            Assert.That(retirement.QueueGridCleanup(map.Grid.Owner), Is.True);
            Assert.That(em.System<GridCleanupSystem>().CanContinueGridCleanup(map.Grid.Owner, beforeFirstBranch: true), Is.True);
            em.EnsureComponent<ShipOwnershipComponent>(map.Grid);
            retirement.Update(0f);
            Assert.That(retirement.IsPending(map.Grid.Owner), Is.False);
            Assert.That(em.EntityExists(map.Grid), Is.True);
            Assert.That(em.EntityExists(cargo), Is.True);
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task GridRetirementRechecksRestoredPowerAndVisibleIffBeforeFirstBranch(bool restorePower)
    {
        await using var pair = await StartHarness();
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var retirement = em.System<StagedMapDeletionSystem>();
            var cleanup = em.System<GridCleanupSystem>();
            var grid = map.Grid.Owner;
            var cargo = em.SpawnEntity("Crowbar", map.GridCoords);
            var apc = em.GetComponent<ApcComponent>(em.SpawnEntity("APCBasic", map.GridCoords));
            apc.MainBreakerEnabled = false;
            var state = em.EnsureComponent<GridCleanupGridComponent>(grid);
            state.IgnorePrice = true;
            state.CleanupAccumulator = TimeSpan.MaxValue;
            Assert.That(cleanup.ShouldCleanupGrid(grid), Is.True);
            Assert.That(retirement.QueueGridCleanup(grid), Is.True);
            Assert.That(cleanup.CanContinueGridCleanup(grid, beforeFirstBranch: true), Is.True);
            state.CleanupAccumulator = TimeSpan.FromSeconds(1);
            Assert.That(cleanup.CanContinueGridCleanup(grid, beforeFirstBranch: true), Is.False);
            Assert.That(state.CleanupAccumulator, Is.EqualTo(TimeSpan.FromSeconds(1)));
            state.CleanupAccumulator = TimeSpan.MaxValue;
            if (restorePower)
                apc.MainBreakerEnabled = true;
            else
                em.EnsureComponent<IFFComponent>(grid);

            retirement.Update(0f);
            Assert.That(retirement.IsPending(grid), Is.False);
            Assert.That(state.CleanupAccumulator, Is.EqualTo(TimeSpan.Zero));
            Assert.That(em.EntityExists(grid), Is.True);
            Assert.That(em.EntityExists(cargo), Is.True);
        });
    }

    [Test]
    public async Task NearbyPlayerOffGridCancelsPendingCleanupBeforeFirstBranch()
    {
        await using var pair = await StartHarness();
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var retirement = em.System<StagedMapDeletionSystem>();
            var grid = map.Grid.Owner;
            var cargo = em.SpawnEntity("Crowbar", map.GridCoords);
            var state = em.EnsureComponent<GridCleanupGridComponent>(grid);
            state.IgnorePrice = true;
            state.DistanceOverride = 20;
            state.CleanupAccumulator = TimeSpan.MaxValue;
            Assert.That(em.System<GridCleanupSystem>().ShouldCleanupGrid(grid), Is.True);
            Assert.That(retirement.QueueGridCleanup(grid), Is.True);

            var player = em.SpawnEntity("MobHuman", new EntityCoordinates(map.MapUid, new Vector2(4, 0)));
            var minds = em.System<SharedMindSystem>();
            minds.TransferTo(minds.CreateMind(null), player);
            Assert.That(em.GetComponent<TransformComponent>(player).GridUid, Is.Null);
            retirement.Update(0f);
            Assert.That(retirement.IsPending(grid), Is.False);
            Assert.That(state.CleanupAccumulator, Is.EqualTo(TimeSpan.Zero));
            Assert.That(em.EntityExists(cargo), Is.True);
        });
    }

    [Test]
    public async Task WorldgenDroneCleanupAllowsANewRollOnNextLoad()
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap(); var em = pair.Server.EntMan;
        EntityUid chunk = default, original = default;
        await pair.Server.WaitAssertion(() =>
        {
            chunk = CreateDroneCell(pair, map, "DLDroneNestedTableTest");
            original = DroneGrids(em, map.MapUid).Single();
            em.RemoveComponent<LoadedChunkComponent>(chunk);
            var retired = em.System<SharedMapSystem>().CreateMap(out var id);
            em.System<SharedMapSystem>().SetPaused(id, true);
            em.System<SharedTransformSystem>().SetCoordinates(original, new EntityCoordinates(retired, Vector2.Zero));
            em.System<Content.Server._DeepLagoon.Performance.StagedMapDeletionSystem>().Queue(retired);
        });
        await Pump(pair, () => !em.EntityExists(original));
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.GetComponent<DebrisFeaturePlacerControllerComponent>(chunk).OwnedDebris, Is.Empty);
            ReloadDroneCell(em, chunk);
            var replacement = DroneGrids(em, map.MapUid).Single();
            Assert.That(replacement, Is.Not.EqualTo(original));
            Assert.That(em.GetComponent<DebrisFeaturePlacerControllerComponent>(chunk).OwnedDebris.Values.Single(), Is.EqualTo(replacement));
        });
        await Finish(pair, disk);
    }
}
