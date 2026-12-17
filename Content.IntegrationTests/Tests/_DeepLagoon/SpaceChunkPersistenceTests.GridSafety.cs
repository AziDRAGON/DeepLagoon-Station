using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.Cleanup;
using Content.Server._DeepLagoon.Performance;
using Content.Server._DeepLagoon.PersonalStorage;
using Content.Server._DeepLagoon.SpaceChunks;
using Content.Server._Mono.Cleanup;
using Content.Server._Mono.GridClaimer;
using Content.Server.StationEvents.Components;
using Content.Shared._DeepLagoon.SpaceEnvironment;
using Content.Shared.Stacks;
using Content.Shared.Storage;
using Robust.Server.Physics;
using Robust.Shared.Containers;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

public sealed partial class SpaceChunkPersistenceTests
{
    private static void PlantClaimFlag(IEntityManager em, SpaceMap map)
    {
        var flag = em.SpawnEntity("BannerNanotrasen", map.GridCoords);
        var transform = em.GetComponent<TransformComponent>(flag);
        if (!transform.Anchored)
            em.System<SharedTransformSystem>().AnchorEntity(flag);
        Assert.That(transform.Anchored, Is.True);
        var claim = em.EnsureComponent<GridClaimerComponent>(flag);
        em.System<GridClaimerSystem>().ClaimGrid(map.Grid.Owner, (flag, claim));
        Assert.That(em.GetComponent<ClaimableGridComponent>(map.Grid).Claimed, Is.True);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task FlagOrAdminKeepCancelsAutomaticCleanupAndPreventsChunkCapture(bool flag)
    {
        await using var pair = await StartHarness();
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var grid = map.Grid.Owner;
        await pair.Server.WaitAssertion(() =>
        {
            em.EnsureComponent<SpaceEnvironmentComponent>(map.MapUid);
            var state = em.EnsureComponent<GridCleanupGridComponent>(grid);
            state.CleanupAccumulator = TimeSpan.MaxValue;
            var retirement = em.System<StagedMapDeletionSystem>();
            Assert.That(retirement.QueueGridCleanup(grid), Is.True);
            if (flag)
                PlantClaimFlag(em, map);
            else
                em.System<AdminCleanupSystem>().Execute(null, ["keep", em.GetNetEntity(grid).ToString()]);

            var cleanup = em.System<GridCleanupSystem>();
            Assert.That(cleanup.CanContinueGridCleanup(grid, beforeFirstBranch: false), Is.False);
            for (var i = 0; i < 10 && retirement.IsPending(grid); i++)
                retirement.Update(0f);
            Assert.That(retirement.IsPending(grid), Is.False);
            Assert.That(em.EntityExists(grid), Is.True);
            Assert.That(cleanup.ShouldCleanupGrid(grid), Is.False);
            Assert.That(typeof(SpaceChunkSystem).GetMethod("EligibleRoot", Private)!
                .Invoke(em.System<SpaceChunkSystem>(), new object[] { grid, map.MapUid }), Is.False);
        });
    }

    [Test]
    public async Task SavedClaimSurvivesReparentingToRestoredGrid()
    {
        await using var pair = await StartHarness();
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            PlantClaimFlag(em, map);
            var loader = em.System<MapLoaderSystem>();
            using var saved = new StringWriter();
            Assert.That(loader.TrySaveGrid(map.Grid.Owner, saved), Is.True);
            em.DeleteEntity(map.Grid);
            using var reader = new StringReader(saved.ToString());
            Assert.That(loader.TryLoadGrid(map.MapId, reader, "claim flag safety", out var loaded), Is.True);
            var grid = loaded!.Value.Owner;
            var claim = em.GetComponent<ClaimableGridComponent>(grid);
            var flag = claim.ClaimedBy.Single();
            Assert.That(em.GetComponent<GridClaimerComponent>(flag).ClaimingGrid, Is.EqualTo(grid));
            Assert.That(em.System<AgeCleanupSystem>().IsKeptGrid(grid), Is.True);
            em.System<SharedTransformSystem>().Unanchor(flag);
            Assert.That(claim.Claimed, Is.False);
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task DroneSplitKeepsDepositedCargoSeparateFromOriginalEquipment(bool packed)
    {
        await using var pair = await StartHarness();
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var age = em.System<AgeCleanupSystem>();
            var maps = em.System<SharedMapSystem>();
            var source = em.EnsureComponent<NpcDroneCleanupComponent>(map.Grid);
            source.Defeated = true;
            var original = em.SpawnEntity("SheetSteel", map.GridCoords);
            em.System<SharedStackSystem>().SetCount(original, 1);
            age.RegisterDroneStock(map.Grid.Owner, source);
            var part = maps.CreateGridEntity(map.MapId);
            maps.SetTile(part, Vector2i.Zero, map.Tile.Tile);
            var coords = new EntityCoordinates(part.Owner, new Vector2(.5f));
            em.System<SharedTransformSystem>().SetCoordinates(original, coords);
            var steel = em.SpawnEntity("SheetSteel", coords);
            var cargo = steel;
            if (packed)
            {
                cargo = em.SpawnEntity("ClothingBackpack", coords);
                Assert.That(em.System<SharedContainerSystem>().Insert(steel,
                    em.GetComponent<StorageComponent>(cargo).Container), Is.True);
            }

            var split = new PostGridSplitEvent(map.Grid.Owner, part.Owner);
            em.EventBus.RaiseLocalEvent(map.Grid.Owner, ref split);
            var timer = em.GetComponent<AgeCleanupComponent>(part);
            timer.Due = pair.Server.ResolveDependency<IGameTiming>().CurTime;
            Assert.That(age.IsDue(part), Is.False);
            Assert.That(age.DeleteEligible([em.GetNetEntity(part.Owner)]), Is.Zero);
            Assert.That(em.EntityExists(steel), Is.True);
            Assert.That(age.CanContinueDroneCleanup(part, beforeFirstBranch: true), Is.False);
            em.System<SharedTransformSystem>().SetCoordinates(cargo, map.GridCoords);
            Assert.That(age.IsDue(part), Is.True, "Only stock equipment remains on the fragment.");
            em.System<SharedStackSystem>().SetCount(original, 2);
            Assert.That(age.IsDue(part), Is.False, "Added units are cargo, even when merged into NPC stock.");
        });
    }

    [Test]
    public async Task UntouchedQuakeStockDoesNotPreventCleanupButDepositedCargoDoes()
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            CreateDroneCell(pair, map, "SpawnDroneQuake");
            var grid = DroneGrids(em, map.MapUid).Single();
            var drone = em.GetComponent<NpcDroneCleanupComponent>(grid);
            Assert.That(drone.StockIdentity, Is.Not.EqualTo(Guid.Empty));
            Assert.That(DroneGraph(em, grid).Any(uid => em.HasComponent<NpcDroneStockComponent>(uid)), Is.True);
            foreach (var core in drone.Cores.ToArray())
                em.DeleteEntity(core);
            var age = em.System<AgeCleanupSystem>();
            var timer = em.GetComponent<AgeCleanupComponent>(grid);
            timer.Due = pair.Server.ResolveDependency<IGameTiming>().CurTime;
            Assert.That(age.IsDue(grid), Is.True, "The original black box and installed parts belong to the NPC.");
            var added = em.SpawnEntity("ClothingBackpackDroneLootT22", new EntityCoordinates(grid, Vector2.Zero));
            Assert.That(age.IsDue(grid), Is.False, "An identical prototype brought later is not NPC stock.");
            em.DeleteEntity(added);
            Assert.That(age.IsDue(grid), Is.True);
        });
        await Finish(pair, disk);
    }

    [Test]
    public async Task RemovingAppraisedMasterPreservesClaimedFragmentAndItsCargo()
    {
        await using var pair = await StartHarness();
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            PlantClaimFlag(em, map);
            var cargo = em.SpawnEntity("Crowbar", map.GridCoords);
            var maps = em.System<SharedMapSystem>();
            var master = maps.CreateGridEntity(map.MapId);
            maps.SetTile(master, Vector2i.Zero, map.Tile.Tile);
            em.System<SharedTransformSystem>().SetCoordinates(master, new EntityCoordinates(map.MapUid, new Vector2(30)));
            em.EnsureComponent<LinkedLifecycleGridParentComponent>(master).LinkedEntities.Add(map.Grid.Owner);
            em.EnsureComponent<LinkedLifecycleGridChildComponent>(map.Grid).LinkedUid = master.Owner;
            var state = em.EnsureComponent<GridCleanupGridComponent>(master);
            state.CleanupAccumulator = TimeSpan.MaxValue;
            state.IgnorePrice = state.IgnorePowered = state.IgnoreIFF = true;
            var deletion = em.System<StagedMapDeletionSystem>();
            Assert.That(deletion.QueueGridCleanup(master.Owner), Is.True);
            for (var i = 0; i < 10 && em.EntityExists(master); i++) deletion.Update(0);
            Assert.That(em.EntityExists(master), Is.False);
            Assert.That(em.EntityExists(map.Grid) && em.EntityExists(cargo), Is.True);
            Assert.That(em.HasComponent<LinkedLifecycleGridChildComponent>(map.Grid), Is.False);
            Assert.That(em.System<AgeCleanupSystem>().IsKeptGrid(map.Grid.Owner), Is.True);
        });
    }

    [Test]
    public async Task OrdinaryLowValueGridProtectsReservedItemsEvenWhenPriceIsIgnored()
    {
        await using var pair = await StartHarness();
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var grid = map.Grid.Owner;
            var state = em.EnsureComponent<GridCleanupGridComponent>(grid);
            state.CleanupAccumulator = TimeSpan.MaxValue;
            state.IgnorePrice = state.IgnorePowered = state.IgnoreIFF = true;
            var cargo = em.SpawnEntity("Crowbar", map.GridCoords);
            var cleanup = em.System<GridCleanupSystem>();
            Assert.That(cleanup.CanContinueGridCleanup(grid, beforeFirstBranch: true), Is.True);
            em.EnsureComponent<Content.Server._DeepLagoon.PersonalStorage.PersonalStorageReservedComponent>(cargo);
            Assert.That(cleanup.CanContinueGridCleanup(grid, beforeFirstBranch: true), Is.False);
            Assert.That(state.CleanupAccumulator, Is.EqualTo(TimeSpan.Zero));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task LateReservationOrTopUpProtectsExistingCargoWithoutParentChange(bool reservation)
    {
        await using var pair = await StartHarness();
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var state = em.EnsureComponent<GridCleanupGridComponent>(map.Grid);
            state.CleanupAccumulator = TimeSpan.MaxValue;
            state.IgnorePrice = state.IgnorePowered = state.IgnoreIFF = true;
            var stacks = new List<EntityUid>();
            for (var i = 0; i < 160; i++)
                stacks.Add(em.SpawnEntity("SheetSteel1", map.GridCoords));
            var deletion = em.System<StagedMapDeletionSystem>();
            Assert.That(deletion.QueueGridCleanup(map.Grid), Is.True);
            for (var i = 0; i < 10 && stacks.All(uid => em.EntityExists(uid)); i++)
                deletion.Update(0);
            Assert.That(stacks.Any(uid => !em.EntityExists(uid)), Is.True);
            var stack = stacks.First(uid => em.EntityExists(uid));
            var reserved = (HashSet<EntityUid>)typeof(PersonalStorageSystem).GetField("_reserved", Private)!
                .GetValue(em.System<PersonalStorageSystem>())!;
            try
            {
                if (reservation)
                    Assert.That(reserved.Add(stack), Is.True);
                else
                    em.System<SharedStackSystem>().SetCount(stack, 2);
                for (var i = 0; i < 200 && deletion.IsPending(map.Grid); i++) deletion.Update(0);
                Assert.That(deletion.IsPending(map.Grid), Is.False);
                Assert.That(em.EntityExists(stack) && em.EntityExists(map.Grid), Is.True);
            }
            finally { reserved.Remove(stack); }
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task CargoDepositedAfterFirstDestructiveBranchCancelsAutomaticCleanup(bool drone)
    {
        await using var pair = await StartHarness();
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var grid = map.Grid.Owner;
        await pair.Server.WaitAssertion(() =>
        {
            for (var i = 0; i < 300; i++)
                em.SpawnEntity(null, map.GridCoords);
            if (drone)
            {
                em.EnsureComponent<NpcDroneCleanupComponent>(grid).Defeated = true;
                var age = em.EnsureComponent<AgeCleanupComponent>(grid);
                age.Kind = AgeCleanupKind.DefeatedDrone;
                age.Due = pair.Server.ResolveDependency<IGameTiming>().CurTime;
            }
            else
            {
                var state = em.EnsureComponent<GridCleanupGridComponent>(grid);
                state.CleanupAccumulator = TimeSpan.MaxValue;
                state.IgnorePowered = state.IgnoreIFF = state.IgnorePrice = true;
            }

            var retirement = em.System<StagedMapDeletionSystem>();
            var start = retirement.DeletedBranches;
            Assert.That(retirement.QueueGridCleanup(grid), Is.True);
            for (var i = 0; i < 10 && retirement.DeletedBranches == start; i++)
                retirement.Update(0);
            Assert.That(retirement.DeletedBranches, Is.GreaterThan(start));
            Assert.That(retirement.IsPending(grid), Is.True);
            var beforeCargo = retirement.DeletedBranches;
            var bag = em.SpawnEntity("ClothingBackpack", map.GridCoords);
            var steel = em.SpawnEntity("SheetSteel", map.GridCoords);
            Assert.That(em.System<SharedContainerSystem>().Insert(steel,
                em.GetComponent<StorageComponent>(bag).Container), Is.True);
            for (var i = 0; i < 10 && retirement.IsPending(grid); i++)
                retirement.Update(0);
            Assert.That(retirement.IsPending(grid), Is.False);
            Assert.That(retirement.DeletedBranches, Is.EqualTo(beforeCargo));
            Assert.That(em.EntityExists(grid) && em.EntityExists(bag) && em.EntityExists(steel), Is.True);
            if (drone)
                Assert.That(em.System<AgeCleanupSystem>().IsDue(grid), Is.False);
            else
            {
                var state = em.GetComponent<GridCleanupGridComponent>(grid);
                state.CleanupAccumulator = TimeSpan.MaxValue;
                Assert.That(em.System<GridCleanupSystem>().CanContinueGridCleanup(grid, beforeFirstBranch: true), Is.False);
                Assert.That(state.CleanupAccumulator, Is.EqualTo(TimeSpan.Zero));
            }
        });
    }
}
