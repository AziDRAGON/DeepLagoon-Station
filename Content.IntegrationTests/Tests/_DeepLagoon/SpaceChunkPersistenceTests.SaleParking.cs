using System;
using System.Collections;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.Cleanup;
using Content.Server._DeepLagoon.Performance;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Server._NF.Bank;
using Content.Server._NF.Shipyard.Systems;
using Content.Server.Shuttles.Components;
using Content.Server.StationEvents.Components;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared.Mind;
using Content.Shared.Roles;
using Moq;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.UnitTesting;

namespace Content.IntegrationTests.Tests._DeepLagoon;

public sealed partial class SpaceChunkPersistenceTests
{
    [Test]
    public async Task CommittedSalePreservesTowedFragmentAndCargo()
    {
        await using var pair = await StartHarness();
        var home = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var maps = em.System<SharedMapSystem>();
            var map = maps.CreateMap(out var id, runMapInit: false);
            var sold = maps.CreateGridEntity(id).Owner;
            em.AddComponent<ShipOwnershipComponent>(sold);
            var fragment = home.Grid.Owner;
            var cargo = em.SpawnEntity("SpaceCash", home.GridCoords);
            Assert.That(em.GetComponent<ShipyardSellConditionComponent>(cargo).PreserveOnSale, Is.True);
            var tug = maps.CreateGridEntity(home.MapId).Owner;
            em.AddComponent<ShipOwnershipComponent>(tug);
            var port = em.SpawnEntity(null, new EntityCoordinates(tug, Vector2.Zero));
            var dock = em.AddComponent<DockingComponent>(em.SpawnEntity(null, home.GridCoords));
            dock.DockedWith = port;
            em.AddComponent<LinkedLifecycleGridParentComponent>(sold).LinkedEntities.Add(fragment);
            em.AddComponent<LinkedLifecycleGridChildComponent>(fragment).LinkedUid = sold;
            Assert.That(em.System<AgeCleanupSystem>().IsUnclaimedCleanupGrid(fragment), Is.False);

            var sale = typeof(ShipyardSystem).GetNestedType("CrashSale", BindingFlags.NonPublic)!;
            var work = Activator.CreateInstance(sale, sold, home.GridCoords, Guid.NewGuid())!;
            sale.GetField("Map")!.SetValue(work, map);
            sale.GetField("Committed")!.SetValue(work, true);
            typeof(ShipyardSystem).GetMethod("RetireSaleMap", Private)!.Invoke(em.System<ShipyardSystem>(), [work]);
            var deletion = em.System<StagedMapDeletionSystem>();
            for (var i = 0; i < 20 && em.EntityExists(map); i++) deletion.Update(0);

            Assert.That(em.EntityExists(sold) || em.EntityExists(map), Is.False);
            Assert.That(em.EntityExists(fragment) && em.EntityExists(cargo) && em.EntityExists(tug), Is.True);
            Assert.That(em.GetComponent<TransformComponent>(cargo).GridUid, Is.EqualTo(fragment));
            Assert.That(em.HasComponent<LinkedLifecycleGridChildComponent>(fragment), Is.False);
            Assert.That(dock.DockedWith, Is.EqualTo(port));
            dock.DockedWith = null;
        });
    }

    [TestCase("saved")]
    [TestCase("unsaved")]
    [TestCase("staleRevision")]
    [TestCase("differentOwner")]
    [TestCase("secondHull")]
    public async Task ParkingOnlyRetiresTheVerifiedOriginal(string scenario)
    {
        await using var pair = await StartHarness();
        var home = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var maps = em.System<SharedMapSystem>();
            var grid = home.Grid.Owner;
            var parking = em.System<ParkingSystem>();
            var type = typeof(ParkingSystem);
            IDictionary Registry(string field) => (IDictionary)type.GetField(field, Private)!.GetValue(parking)!;
            var shift = (Guid)type.GetField("_shift", Private)!.GetValue(parking)!;
            var snapshot = new FreeParkingSnapshot(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(),
                "test", "owner", -1, 42, "hash", SavedShift: shift);
            var owner = em.AddComponent<ShipOwnershipComponent>(grid);
            owner.OwnerUserId = new NetUserId(scenario == "differentOwner" ? Guid.NewGuid() : snapshot.Owner);
            var ship = em.AddComponent<ParkingShuttleComponent>(grid);
            ship.Identity = snapshot.Identity;
            ship.OwnerAccount = snapshot.Owner;
            ship.Parked = true;
            if (scenario == "secondHull") maps.CreateGridEntity(home.MapId);
            maps.SetPaused(home.MapId, true);
            var capture = type.GetNestedType("FreeParkingCapture", BindingFlags.NonPublic)!;
            var work = Activator.CreateInstance(capture, grid, snapshot)!;
            capture.GetField("Saved")!.SetValue(work, scenario != "unsaved");
            capture.GetField("Revisions")!.SetValue(work, new Dictionary<EntityUid, GameTick>
            {
                [grid] = em.GetComponent<MetaDataComponent>(grid).EntityLastModifiedTick,
            });
            Registry("_parkingMaps").Add(grid, home.MapUid);
            Registry("_activeShips").Add(snapshot.Identity, grid);
            Registry("_freeParkingCaptures").Add(grid, work);
            Registry("_freeParkingRecovered").Add(snapshot.Identity,
                scenario == "staleRevision" ? snapshot with { Revision = Guid.NewGuid() } : snapshot);
            var retiring = Registry("_parkingRetirements");
            try
            {
                var deletion = em.System<StagedMapDeletionSystem>();
                type.GetMethod("RetireParking", Private)!.Invoke(parking, [work]);
                if (scenario != "saved")
                {
                    Assert.That(em.HasComponent<ShipOwnershipComponent>(grid), Is.True);
                    Assert.That(Registry("_activeShips")[snapshot.Identity], Is.EqualTo(grid));
                    Assert.That(retiring.Contains(snapshot.Identity) || deletion.IsPending(home.MapUid), Is.False);
                    return;
                }

                Assert.That(em.HasComponent<ShipOwnershipComponent>(grid), Is.False);
                var retirement = retiring[snapshot.Identity]!;
                var completion = (TaskCompletionSource)retirement.GetType().GetProperty("Completion")!.GetValue(retirement)!;
                var update = type.GetMethod("UpdateParkingRetirements", Private)!;
                update.Invoke(parking, null);
                Assert.That(completion.Task.IsCompleted, Is.False);
                for (var i = 0; i < 20 && em.EntityExists(home.MapUid); i++) deletion.Update(0);
                update.Invoke(parking, null);
                Assert.That(em.EntityExists(grid) || em.EntityExists(home.MapUid), Is.False);
                Assert.That(completion.Task.IsCompletedSuccessfully, Is.True);
                Assert.That(retiring.Contains(snapshot.Identity) || Registry("_activeShips").Contains(snapshot.Identity), Is.False);
                Assert.That(Registry("_freeParkingRecovered")[snapshot.Identity], Is.EqualTo(snapshot));
            }
            finally
            {
                Registry("_parkingMaps").Remove(grid);
                Registry("_activeShips").Remove(snapshot.Identity);
                Registry("_freeParkingCaptures").Remove(grid);
                Registry("_freeParkingRecovered").Remove(snapshot.Identity);
                retiring.Remove(snapshot.Identity);
            }
        });
    }

    [Test]
    public async Task ParkingRecallWaitingForOneHullLeavesTheSharedGateFree()
    {
        await using var pair = await StartHarness();
        var home = await pair.CreateTestMap();
        // This scenario needs an account ID only. A dummy network connection
        // also runs asynchronous login/logout in the next fixture's world.
        var user = new NetUserId(Guid.NewGuid());
        var session = Mock.Of<ICommonSession>(s => s.UserId == user);
        Task recall = null!;
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var parking = em.System<ParkingSystem>();
            var type = typeof(ParkingSystem);
            var actor = em.SpawnEntity("MobHumanDummy", home.GridCoords);
            var character = em.EnsureComponent<BankCharacterComponent>(actor);
            character.User = session.UserId.UserId;
            character.Profile = 42;
            var mind = em.System<SharedMindSystem>().CreateMind(null);
            em.System<SharedMindSystem>().TransferTo(mind, actor);
            em.System<SharedRoleSystem>().MindAddJobRole(mind, silent: true, jobPrototype: "Contractor");
            var snapshot = new FreeParkingSnapshot(Guid.NewGuid(), character.User, 1, Guid.NewGuid(), "test",
                "owner", -1, 42, "hash", character.Profile, parking.GetParkingOriginFaction(actor),
                SavedShift: (Guid)type.GetField("_shift", Private)!.GetValue(parking)!);
            var recovered = (IDictionary)type.GetField("_freeParkingRecovered", Private)!.GetValue(parking)!;
            var retiring = (IDictionary)type.GetField("_parkingRetirements", Private)!.GetValue(parking)!;
            var completion = new TaskCompletionSource();
            var retirement = type.GetNestedType("ParkingRetirement", BindingFlags.NonPublic)!;
            var context = Activator.CreateInstance(type.GetNestedType("Context", BindingFlags.NonPublic)!,
                actor, actor, actor, session, snapshot.Character)!;
            recovered.Add(snapshot.Identity, snapshot);
            retiring.Add(snapshot.Identity, Activator.CreateInstance(retirement, home.MapUid, completion));
            try
            {
                recall = (Task)type.GetMethod("RecallParked", Private)!.Invoke(parking, [context, null])!;
                Assert.That(recall.IsCompleted, Is.False);
                var gate = (SemaphoreSlim)type.GetField("_freeParkingRecallGate", Private)!.GetValue(parking)!;
                Assert.That(gate.CurrentCount, Is.EqualTo(1));
            }
            finally
            {
                completion.TrySetCanceled();
                retiring.Remove(snapshot.Identity);
                recovered.Remove(snapshot.Identity);
            }
        });
        await PoolManager.WaitUntil(pair.Server, () => recall.IsCompleted);
        Assert.That(recall.IsCanceled, Is.True);
    }
}
