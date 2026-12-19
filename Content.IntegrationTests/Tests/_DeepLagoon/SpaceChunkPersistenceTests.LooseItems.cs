using System.Numerics;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.Cleanup;
using Content.Server._DeepLagoon.SpaceChunks;
using Content.Shared.Chemistry.EntitySystems;
using Content.Shared._DeepLagoon.SpaceEnvironment;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared.Stacks;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Containers;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Components;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

public sealed partial class SpaceChunkPersistenceTests
{
    [Test]
    public async Task IsolatedSteelCannotBeAdoptedByPassingGridOrHoldItsTravel()
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var chunks = em.System<SpaceChunkSystem>();
        var point = new Vector2(30.5f, .5f);
        var steelLocation = new EntityCoordinates(map.MapUid, point);
        EntityUid original = default, stage = default;
        await pair.Server.WaitAssertion(() =>
        {
            em.EnsureComponent<ShipOwnershipComponent>(map.Grid);
            em.EnsureComponent<SpaceEnvironmentComponent>(map.MapUid);
            original = em.SpawnEntity("SheetSteel1", steelLocation);
            em.System<MetaDataSystem>().SetEntityName(original, "DL-retiring-steel");
            ExpireIdle(em);
        });

        await Pump(pair, () => chunks.IsRetiring(original) &&
            chunks.IsStagingMap(em.GetComponent<TransformComponent>(original).MapUid));
        await pair.Server.WaitAssertion(() =>
        {
            var xform = em.GetComponent<TransformComponent>(original);
            stage = xform.ParentUid;
            Assert.That(em.IsPaused(original), Is.True);
            Assert.That(chunks.PrepareArrival(steelLocation, 32), Is.True);

            var control = em.SpawnEntity("SheetSteel1", steelLocation);
            em.System<MetaDataSystem>().SetEntityPaused(control, true);
            em.System<SharedTransformSystem>().SetCoordinates(map.Grid, new EntityCoordinates(map.MapUid, point - new Vector2(.5f)));
            var traversal = em.System<SharedGridTraversalSystem>();
            var controlXform = em.GetComponent<TransformComponent>(control);
            traversal.CheckTraversal(control, controlXform, map.MapUid);
            Assert.That(controlXform.ParentUid, Is.EqualTo(map.Grid.Owner),
                "The moving-grid broadphase can reparent a paused loose item on the live map.");
            traversal.CheckTraversal(original, xform, stage);
            Assert.That(xform.ParentUid, Is.EqualTo(stage));
            Assert.That(em.IsPaused(original), Is.True);
            em.DeleteEntity(control);

            var held = (Dictionary<EntityUid, (EntityUid Map, Box2 Bounds)>) typeof(SpaceChunkSystem)
                .GetField("_held", Private)!.GetValue(chunks)!;
            held[map.Grid.Owner] = (map.MapUid, Box2.CenteredAround(point, new Vector2(32)));
            em.System<MetaDataSystem>().SetEntityPaused(map.Grid, true);
            chunks.Update(0);
            Assert.That(held.ContainsKey(map.Grid.Owner), Is.False);
            Assert.That(em.IsPaused(map.Grid), Is.False);
        });

        await Pump(pair, () => !em.EntityExists(original) && chunks.SleepingRegions == 0 && !em.EntityExists(stage));
        await pair.Server.WaitAssertion(() =>
        {
            var restored = Named(em, "DL-retiring-steel");
            Assert.That(em.GetComponent<StackComponent>(restored).Count, Is.EqualTo(1));
            Assert.That(em.GetComponent<TransformComponent>(restored).MapUid, Is.EqualTo(map.MapUid));
            Assert.That(em.System<SharedSolutionContainerSystem>().TryGetSolution(restored, "steel", out _), Is.True);
        });
        await Finish(pair, disk);
    }

    [Test]
    public async Task LatePhysicsStartsDebrisClockButLoadedCrateCannotExpire()
    {
        await using var pair = await StartHarness();
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var age = em.System<AgeCleanupSystem>();
            var space = new EntityCoordinates(map.MapUid, new Vector2(100));
            var machine = em.SpawnEntity(null, space);
            em.EnsureComponent<PhysicsComponent>(machine);
            var crate = em.SpawnEntity("CrateGenericSteel", space);
            var cargo = em.SpawnEntity("Crowbar", space);
            var containers = em.System<SharedContainerSystem>();
            var storage = containers.EnsureContainer<Container>(crate, "test-cargo");
            Assert.That(containers.Insert(cargo, storage), Is.True);
            var timer = typeof(AgeCleanupSystem).GetField("_nextPass", Private)!;
            for (var i = 0; i < 20 && (!em.HasComponent<AgeCleanupComponent>(machine) ||
                                      !em.HasComponent<AgeCleanupComponent>(crate)); i++)
            {
                timer.SetValue(age, TimeSpan.Zero);
                age.Update(0);
            }
            var machineAge = em.GetComponent<AgeCleanupComponent>(machine);
            Assert.That(machineAge.Due - machineAge.Since, Is.EqualTo(TimeSpan.FromMinutes(15)));
            em.GetComponent<AgeCleanupComponent>(crate).Due = pair.Server.ResolveDependency<IGameTiming>().CurTime;
            Assert.That(age.IsDue(crate), Is.False);
            Assert.That(em.System<Content.Server._Mono.Cleanup.SpaceCleanupSystem>().ShouldCleanupSpaceEntity(crate), Is.False);
            Assert.That(em.EntityExists(cargo), Is.True);
        });
    }

    [Test]
    public async Task AProtectedNeighbourDoesNotBlockIndependentObjectsInTheSameCell()
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        EntityUid item = default;
        await pair.Server.WaitAssertion(() =>
        {
            em.EnsureComponent<SpaceEnvironmentComponent>(map.MapUid);
            var occupant = em.SpawnEntity(null, map.GridCoords);
            em.AddComponent<Content.Server._NF.Bank.BankCharacterComponent>(occupant).User = Guid.NewGuid();
            item = em.SpawnEntity("Crowbar", new EntityCoordinates(map.MapUid, new Vector2(12, 12)));
            ExpireIdle(em);
        });
        await Pump(pair, () => !em.EntityExists(item) && em.System<SpaceChunkSystem>().SleepingRegions == 1);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.EntityExists(map.Grid), Is.True);
            Assert.That(em.IsPaused(map.Grid), Is.False);
            Assert.That(em.System<SpaceChunkSystem>().RetiringEntities, Is.Zero);
        });
        await Finish(pair, disk);
    }

    [Test]
    public async Task ColdSpacePreservesMovedItemDeadlineAndDoesNotAgeUntouchedLoot()
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        EntityUid original = default, untouched = default;
        long due = 0;
        await pair.Server.WaitAssertion(() =>
        {
            em.DeleteEntity(map.Grid);
            em.EnsureComponent<SpaceEnvironmentComponent>(map.MapUid);
            original = em.SpawnEntity("Screwdriver", new EntityCoordinates(map.MapUid, new Vector2(500)));
            untouched = em.SpawnEntity("Crowbar", new EntityCoordinates(map.MapUid, new Vector2(505)));
            em.System<MetaDataSystem>().SetEntityName(original, "DL-cold-moved");
            em.System<MetaDataSystem>().SetEntityName(untouched, "DL-cold-untouched");
            em.System<SharedTransformSystem>().SetCoordinates(original, new EntityCoordinates(map.MapUid, new Vector2(501)));
            due = em.GetComponent<LooseItemCleanupComponent>(original).Due;
            Assert.That(em.HasComponent<LooseItemCleanupComponent>(untouched), Is.False);
            ExpireIdle(em);
        });
        await Pump(pair, () => !em.EntityExists(original) && !em.EntityExists(untouched) &&
                              em.System<SpaceChunkSystem>().SleepingRegions > 0);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.System<LooseItemCleanupSystem>().ScheduledCount, Is.Zero);
            Assert.That(em.System<SpaceChunkSystem>().PrepareArrival(new EntityCoordinates(map.MapUid, new Vector2(500)), 64), Is.False);
        });
        await Pump(pair, () => em.System<SpaceChunkSystem>().SleepingRegions == 0 &&
                              !em.IsPaused(Named(em, "DL-cold-moved")));
        await pair.Server.WaitAssertion(() =>
        {
            var recovered = Named(em, "DL-cold-moved");
            var loot = Named(em, "DL-cold-untouched");
            Assert.That(em.GetComponent<LooseItemCleanupComponent>(recovered).Due, Is.EqualTo(due));
            Assert.That(em.HasComponent<LooseItemCleanupComponent>(loot), Is.False);
            var cleanup = em.System<LooseItemCleanupSystem>();
            cleanup.ProcessDue(due - 1);
            Assert.That(em.EntityExists(recovered), Is.True);
            cleanup.ProcessDue(due);
            Assert.That(em.EntityExists(recovered), Is.False);
            Assert.That(em.EntityExists(loot), Is.True);
        });
        await Finish(pair, disk);
    }
}
