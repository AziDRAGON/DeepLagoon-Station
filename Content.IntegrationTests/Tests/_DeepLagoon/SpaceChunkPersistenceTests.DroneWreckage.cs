using System;
using System.Linq;
using Content.Server._DeepLagoon.Cleanup;
using Content.Server._DeepLagoon.Performance;
using Content.Server.Construction;
using Content.Server.Destructible;
using Content.Server.Destructible.Thresholds.Behaviors;
using Robust.Shared.GameObjects;

namespace Content.IntegrationTests.Tests._DeepLagoon;

public sealed partial class SpaceChunkPersistenceTests
{
    [Test]
    public async Task DroneWreckageInheritsOnlyOnDamage()
    {
        await using var pair = await StartHarness();
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var first = em.SpawnAttachedTo("Grille", map.GridCoords);
            var second = em.SpawnAttachedTo("MachineFrame", map.GridCoords);
            var third = em.SpawnAttachedTo("Grille", map.GridCoords);
            DefeatDrone(em, map);
            var drone = em.GetComponent<NpcDroneCleanupComponent>(map.Grid);
            var damage = em.System<DestructibleSystem>();
            void Break(EntityUid uid, string node) => em.GetComponent<DestructibleComponent>(uid).Thresholds
                .SelectMany(t => t.Behaviors).OfType<ChangeConstructionNodeBehavior>()
                .Single(b => b.Node == node).Execute(uid, damage);
            Break(first, "grilleBroken");
            Break(second, "missingWires");
            var remnants = DroneGraph(em, map.Grid.Owner).Where(uid =>
                em.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID is "GrilleBroken" or "UnfinishedMachineFrame").ToArray();
            Assert.That(remnants, Has.Length.EqualTo(2));
            foreach (var uid in remnants)
                Assert.That(em.GetComponent<NpcDroneStockComponent>(uid).Identity, Is.EqualTo(drone.StockIdentity));

            em.System<ConstructionSystem>().ChangeNode(third, null, "grilleBroken");
            var added = em.SpawnAttachedTo("Grille", map.GridCoords);
            Break(added, "grilleBroken");
            var unknown = DroneGraph(em, map.Grid.Owner).Where(uid => !remnants.Contains(uid) &&
                em.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID == "GrilleBroken").ToArray();
            Assert.That(unknown, Has.Length.EqualTo(2));
            foreach (var uid in unknown)
                Assert.That(em.HasComponent<NpcDroneStockComponent>(uid), Is.False);
        });
    }

    [Test]
    public async Task DroneWreckageSpawnDoesNotReclaimPlayerProperty()
    {
        await using var pair = await StartHarness();
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var wall = em.SpawnAttachedTo("WallSolid", map.GridCoords);
            DefeatDrone(em, map);
            var stock = em.GetComponent<NpcDroneStockComponent>(wall);
            var spawn = new SpawnEntitiesBehavior { Offset = 0, Spawn = { ["Girder"] = new(1, 1) } };
            spawn.Execute(wall, em.System<DestructibleSystem>());
            var girder = DroneGraph(em, map.Grid.Owner).Single(uid =>
                em.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID == "Girder");
            Assert.That(em.GetComponent<NpcDroneStockComponent>(girder).Identity, Is.EqualTo(stock.Identity));
            var other = em.SpawnAttachedTo("Girder", map.GridCoords);
            var age = em.System<AgeCleanupSystem>();
            var engine = em.SpawnAttachedTo("SmallThruster", map.GridCoords);
            age.InheritDroneWreckage(wall, engine);
            Assert.That(em.HasComponent<NpcDroneStockComponent>(engine), Is.False);
            stock.Identity = Guid.Empty;
            age.InheritDroneWreckage(wall, other);
            Assert.That(em.HasComponent<NpcDroneStockComponent>(other), Is.False);
            em.EnsureComponent<NpcDroneStockComponent>(other).Identity = Guid.Empty;
            age.InheritDroneWreckage(girder, other);
            Assert.That(em.GetComponent<NpcDroneStockComponent>(other).Identity, Is.EqualTo(Guid.Empty));
        });
    }

    [Test]
    public async Task DroneWreckageProtectedFrameBacksOffWithoutChangingDeadline()
    {
        await using var pair = await StartHarness();
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var timer = DefeatDrone(em, map);
            timer.Due = TimeSpan.Zero;
            var grid = map.Grid.Owner;
            var frame = em.SpawnAttachedTo("MachineFrame", map.GridCoords);
            var queue = em.System<StagedMapDeletionSystem>();
            var age = em.System<AgeCleanupSystem>();
            DrainPriorityTestQueue(queue);
            Assert.That(queue.QueueGridCleanup(grid), Is.True);
            DrainPriorityTestQueue(queue);
            Assert.That(em.EntityExists(frame), Is.True);
            Assert.That(timer.Due, Is.EqualTo(TimeSpan.Zero));
            Assert.That(age.DroneCargoRetryDue(grid, timer), Is.False);
            timer.CargoRetryAt = TimeSpan.Zero;
            Assert.That(age.DroneCargoRetryDue(grid, timer), Is.True);
            age.RecordBlockedDrone(grid, false);
            Assert.That(age.DroneCargoRetryDue(grid, timer), Is.True);
            age.RecordBlockedDrone(grid, true);
            em.DeleteEntity(frame);
            Assert.That(age.DroneCargoRetryDue(grid, timer), Is.True);
            Assert.That(queue.QueueGridCleanup(grid), Is.True);
            DrainPriorityTestQueue(queue);
            Assert.That(em.EntityExists(grid), Is.False);
        });
    }
}
