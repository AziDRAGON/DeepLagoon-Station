using System.Numerics;
using System;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.Cleanup;
using Content.Server._DeepLagoon.SpaceChunks;
using Content.Shared._DeepLagoon.SpaceEnvironment;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Containers;
using Robust.Shared.Physics.Components;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

public sealed partial class SpaceChunkPersistenceTests
{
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
