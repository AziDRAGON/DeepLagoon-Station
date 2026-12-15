using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Content.Server._DeepLagoon.Apartments;
using Content.Server.Mind;
using Content.Server.Research.Disk;
using Content.Server.Atmos.EntitySystems;
using Content.Shared.Atmos;
using Content.Shared._DeepLagoon.Apartments;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Inventory;
using Content.Shared.Roles;
using Content.Shared.Storage;
using Robust.Shared.Containers;
using Robust.Shared.Enums;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Log;
using Robust.Shared.Asynchronous;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class ApartmentGearUnloadTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static void Maintain(ApartmentSystem apartments, ApartmentSystem.Instance room)
    {
        room.IdleSince = TimeSpan.FromSeconds(-10000);
        typeof(ApartmentSystem).GetField("_nextUpdate", Private)!.SetValue(apartments, TimeSpan.Zero);
        apartments.Update(0);
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public Task GearAndTemporaryContainerContentsSurviveActualApartmentDeletion(bool dropBackpack, bool failSave)
        => RunScenario(dropBackpack, failSave, false);

    [Test]
    public Task RoundEndSavesApartmentCargoAndReleasesItsTransientGridWithoutPersistingLoadout()
        => RunScenario(false, false, true);

    [Test]
    public Task StaleStoragePositionsDoNotBlockGateReturnOrChangeRestoredContents()
        => RunScenario(false, false, false, staleStoragePositions: true);

    private async Task RunScenario(bool dropBackpack, bool failSave, bool finishRound, bool staleStoragePositions = false)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var station = await pair.CreateTestMap();
        var hub = await pair.CreateTestMap();
        var e = pair.Server.EntMan;
        var apartments = e.System<ApartmentSystem>();
        EntityUid body = default, hubGate = default, weaponCase = default, kitBag = default, purchase = default;
        ApartmentSystem.Instance originalRoom = null;
        Dictionary<EntityUid, ItemStorageLocation> originalContents = null;
        ItemStorageLocation purchaseLocation = default;
        EntityUid[] staleItems = [];
        const string purchaseName = "Квартирная коробка после выгрузки";
        await pair.Server.WaitAssertion(() =>
        {
            pair.Server.CfgMan.SetCVar(ApartmentCVars.Enabled, true);
            pair.Server.CfgMan.SetCVar(ApartmentCVars.DefaultTemplate, "DLApartmentSmall");
            pair.Server.CfgMan.SetCVar(ApartmentCVars.EmptyTimeout, 1);
            e.EnsureComponent<ApartmentHubComponent>(hub.Grid.Owner);
            foreach (var map in new[] { station, hub })
            {
                var air = new GasMixture(2500) { Temperature = 293.15f };
                air.SetMoles(Gas.Oxygen, 22); air.SetMoles(Gas.Nitrogen, 82);
                e.System<AtmosphereSystem>().SetMapAtmosphere(map.MapUid, false, air);
                for (var x = -2; x <= 2; x++) for (var y = -2; y <= 2; y++)
                    e.System<SharedMapSystem>().SetTile(map.Grid, new Vector2i(x, y), map.Tile.Tile);
            }
            var stationGate = e.SpawnEntity("DLApartmentHubGate", station.GridCoords);
            hubGate = e.SpawnEntity("DLApartmentHubGate", hub.GridCoords);
            foreach (var gate in new[] { stationGate, hubGate })
            {
                var endpoint = e.GetComponent<ApartmentHubGateComponent>(gate);
                endpoint.Station = gate == stationGate; endpoint.Group = "central"; endpoint.Route = "central";
                endpoint.Jobs.Add("Contractor");
            }
            var session = pair.Server.PlayerMan.Sessions.Single();
            pair.Server.PlayerMan.SetStatus(session, SessionStatus.InGame);
            body = e.SpawnEntity("MobHuman", station.GridCoords);
            var mind = e.System<MindSystem>().GetOrCreateMind(session.UserId);
            e.System<MindSystem>().TransferTo(mind.Owner, body);
            e.System<SharedRoleSystem>().MindAddJobRole(mind.Owner, silent: true, jobPrototype: "Contractor");
            pair.Server.PlayerMan.SetAttachedEntity(session, body);
            weaponCase = e.SpawnEntity("WeaponCaseAk502Registered", station.GridCoords);
            originalContents = e.GetComponent<StorageComponent>(weaponCase).StoredItems.ToDictionary(item => item.Key, item => item.Value);
            Assert.That(e.System<SharedHandsSystem>().TryPickupAnyHand(body, weaponCase), Is.True);
            Assert.That(e.System<ApartmentHubSystem>().Travel(body, stationGate), Is.Null);
            Assert.That(apartments.Enter(session, session.UserId, out var message), Is.True, message);
            Assert.That(apartments.TryGetVisit(session.UserId, out originalRoom, out _), Is.True);
            Assert.That(e.System<InventorySystem>().TryGetSlotEntity(body, "back", out var bag), Is.True);
            kitBag = bag.Value;
            purchase = e.SpawnEntity("BoxCardboard", new EntityCoordinates(originalRoom.Grid, 2.5f, 2.5f));
            e.System<MetaDataSystem>().SetEntityName(purchase, purchaseName);
            var disk = e.SpawnEntity("ResearchDisk", new EntityCoordinates(originalRoom.Grid, 2.5f, 2.5f));
            e.GetComponent<ResearchDiskComponent>(disk).Points = 47382;
            var containers = e.System<SharedContainerSystem>();
            var purchaseStorage = e.GetComponent<StorageComponent>(purchase);
            Assert.That(containers.Insert(disk, purchaseStorage.Container), Is.True);
            if (staleStoragePositions)
            {
                var location = new ItemStorageLocation(Angle.Zero, new Vector2i(1, 0));
                Assert.That(e.System<Content.Shared.Storage.EntitySystems.SharedStorageSystem>()
                    .TrySetItemStorageLocation(disk, purchase, location), Is.True);
                // These live items stay in the original weapon case in escrow, outside the snapshot.
                staleItems = originalContents.Keys.Take(2).ToArray();
                Assert.That(staleItems, Has.Length.EqualTo(2));
                foreach (var item in staleItems)
                    purchaseStorage.StoredItems.Add(item, originalContents[item]);
            }
            purchaseLocation = purchaseStorage.StoredItems[disk];
            Assert.That(containers.Insert(purchase, containers.EnsureContainer<Container>(kitBag, "test-return-cargo")), Is.True);
            if (dropBackpack)
                Assert.That(e.System<InventorySystem>().TryUnequip(body, "back", out _, force: true, silent: true), Is.True);
            Assert.That(apartments.SetReturnPoint(session.UserId, e.GetComponent<TransformComponent>(hubGate).Coordinates), Is.True);
            Assert.That(apartments.Leave(session.UserId, out message), Is.True, message);
            Assert.That(originalRoom.Frozen, Is.True);
            if (!failSave) Maintain(apartments, originalRoom);
        });
        if (!failSave)
        {
            await PoolManager.WaitUntil(pair.Server, () => !e.EntityExists(originalRoom.Grid), 3600);
            await pair.Server.WaitAssertion(() =>
            {
                Assert.That(apartments.Instances.ContainsKey(originalRoom.Owner), Is.False);
                Assert.That(e.EntityExists(kitBag), Is.True, "The backpack itself must outlive the grid.");
                Assert.That(e.EntityExists(purchase), Is.True);
                Assert.That(e.GetComponent<StorageComponent>(purchase).Container.ContainedEntities, Has.Count.EqualTo(1));
                Assert.That(e.System<SharedContainerSystem>().TryGetContainingContainer(weaponCase, out var escrow), Is.True);
                Assert.That(escrow.ID, Is.EqualTo("apartment-gear"));
                if (dropBackpack)
                {
                    Assert.That(e.GetComponent<ApartmentChameleonGearComponent>(kitBag).Stowed, Is.True);
                    var session = pair.Server.PlayerMan.Sessions.Single();
                    Assert.That(apartments.Enter(session, session.UserId, out var message), Is.True, message);
                    Assert.That(apartments.TryGetVisit(session.UserId, out var reloaded, out _), Is.True);
                    Assert.That(e.GetComponent<TransformComponent>(kitBag).GridUid, Is.EqualTo(reloaded.Grid));
                    Assert.That(e.System<InventorySystem>().TryEquip(body, kitBag, "back", force: true), Is.True);
                    Assert.That(apartments.Leave(session.UserId, out message), Is.True, message);
                    Maintain(apartments, reloaded);
                    originalRoom = reloaded;
                }
            });
            if (dropBackpack) await PoolManager.WaitUntil(pair.Server, () => !e.EntityExists(originalRoom.Grid), 3600);
        }
        if (finishRound)
        {
            await pair.Server.WaitAssertion(() =>
            {
                typeof(ApartmentSystem).GetMethod("FinishApartmentRound", Private)!.Invoke(apartments, null);
                var store = (IApartmentLayoutStore)typeof(ApartmentSystem).GetProperty("Store", Private)!.GetValue(apartments);
                var snapshot = store.LoadSnapshot(originalRoom.Owner.UserId, originalRoom.Template.ID);
                Assert.That(snapshot.Grid, Does.Contain(purchaseName).And.Not.Contain("WeaponCaseAk502Registered"));
                Assert.That(apartments.Instances.ContainsKey(originalRoom.Owner), Is.False);
                Assert.That(((IEnumerable<ApartmentSystem.Instance>)typeof(ApartmentSystem).GetField("_retiring", Private)!.GetValue(apartments))
                    .Any(candidate => candidate.Owner == originalRoom.Owner), Is.False);
                Assert.That(e.System<SharedContainerSystem>().TryGetContainingContainer(weaponCase, out var escrow), Is.True);
                Assert.That(escrow.ID, Is.EqualTo("apartment-gear"));
                var session = pair.Server.PlayerMan.Sessions.Single();
                Assert.That(apartments.Enter(session, session.UserId, out var message), Is.True, message);
                Assert.That(apartments.TryGetVisit(session.UserId, out var room, out _), Is.True);
                var returned = e.EntityQuery<StorageComponent, MetaDataComponent, TransformComponent>()
                    .Single(item => item.Item2.EntityName == purchaseName && item.Item3.GridUid == room.Grid).Item2.Owner;
                var disk = e.GetComponent<StorageComponent>(returned).Container.ContainedEntities.Single();
                Assert.That(e.GetComponent<ResearchDiskComponent>(disk).Points, Is.EqualTo(47382));
                Assert.That(apartments.Leave(session.UserId, out message), Is.True, message);
                Assert.That(e.System<ApartmentHubSystem>().Travel(body, hubGate), Is.Null);
                Assert.That(e.GetComponent<TransformComponent>(body).GridUid, Is.EqualTo(station.Grid.Owner));
            });
            await pair.CleanReturnAsync();
            return;
        }
        if (failSave)
        {
            await pair.Server.WaitAssertion(() =>
            {
                originalRoom.RetrySaveAt = TimeSpan.FromDays(10000);
                var level = pair.ServerLogHandler.FailureLevel;
                try
                {
                    pair.ServerLogHandler.FailureLevel = LogLevel.Fatal; // Intentional storage refusal.
                    Assert.That(e.System<ApartmentHubSystem>().Travel(body, hubGate), Is.Null);
                }
                finally { pair.ServerLogHandler.FailureLevel = level; }
                Assert.That(e.GetComponent<TransformComponent>(body).GridUid, Is.EqualTo(hub.Grid.Owner));
                Assert.That(e.EntityExists(purchase), Is.True, "A failed save cannot delete cargo.");
                Assert.That(e.EntityExists(kitBag), Is.True);
                Assert.That(e.System<SharedContainerSystem>().TryGetContainingContainer(weaponCase, out var escrow), Is.True);
                Assert.That(escrow.ID, Is.EqualTo("apartment-gear"));
                originalRoom.RetrySaveAt = TimeSpan.Zero;
            });
        }
        await pair.Server.WaitAssertion(() => Assert.That(e.System<ApartmentHubSystem>().Travel(body, hubGate), Is.Null));
        await pair.Server.WaitAssertion(() =>
        {
            // Cold writer compilation uses wall-clock worker time. Burst-running simulation
            // ticks can exhaust a tick-only timeout before the write worker even gets CPU.
            var deposits = (System.Collections.IDictionary)typeof(ApartmentSystem).GetField("_residentialGear", Private)!.GetValue(apartments);
            var deposit = deposits[body];
            var task = deposit?.GetType().GetField("HomeReturnTask")!.GetValue(deposit) as Task;
            if (task != null) pair.Server.ResolveDependency<ITaskManager>().BlockWaitOnTask(task);
        });
        try
        {
            await PoolManager.WaitUntil(pair.Server, () => e.GetComponent<TransformComponent>(body).GridUid == station.Grid.Owner &&
                !e.HasComponent<ApartmentTripPendingComponent>(body), 3600);
        }
        catch
        {
            await pair.Server.WaitAssertion(() =>
            {
                var deposits = (System.Collections.IDictionary)typeof(ApartmentSystem).GetField("_residentialGear", Private)!.GetValue(apartments);
                var deposit = deposits[body];
                var task = deposit?.GetType().GetField("HomeReturnTask")!.GetValue(deposit) as Task<bool>;
                Assert.Fail($"Gate did not finish: coordinates={e.GetComponent<TransformComponent>(body).Coordinates}, " +
                    $"mob={e.GetComponent<Content.Shared.Mobs.Components.MobStateComponent>(body).CurrentState}, " +
                    $"pending={e.HasComponent<ApartmentTripPendingComponent>(body)}, returnTask={task?.Status}, " +
                    $"saved={(task?.IsCompletedSuccessfully == true ? task.GetAwaiter().GetResult().ToString() : "pending")}.");
            });
            throw;
        }
        ApartmentSystem.Instance deliveryRoom = null;
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(e.EntityExists(kitBag), Is.False);
            Assert.That(e.EntityExists(weaponCase), Is.True);
            foreach (var item in originalContents)
                Assert.That(e.GetComponent<StorageComponent>(weaponCase).StoredItems[item.Key], Is.EqualTo(item.Value));
            foreach (var item in staleItems)
            {
                Assert.That(e.GetComponent<StorageComponent>(weaponCase).Container.Contains(item), Is.True);
                Assert.That(e.GetComponent<StorageComponent>(purchase).StoredItems[item], Is.EqualTo(originalContents[item]));
            }
            var rooms = apartments.Instances.Values.Concat((IEnumerable<ApartmentSystem.Instance>)typeof(ApartmentSystem).GetField("_retiring", Private)!.GetValue(apartments));
            deliveryRoom = rooms.Single(room => room.Owner == originalRoom.Owner && room.Template.ID == originalRoom.Template.ID);
            var store = (IApartmentLayoutStore)typeof(ApartmentSystem).GetProperty("Store", Private)!.GetValue(apartments);
            var snapshot = store.LoadSnapshot(deliveryRoom.Owner.UserId, deliveryRoom.Template.ID);
            Assert.That(snapshot.Grid, Does.Contain(purchaseName));
            Assert.That(snapshot.Grid, Does.Not.Contain("WeaponCaseAk502Registered"), "Round loadout must not become persistent apartment property.");
            Assert.That(snapshot.Grid, Does.Contain("ApartmentReturnBuffer"), "The durable receipt must survive a crash before the next checkpoint.");
            if (failSave)
            {
                // Simulate losing the ECS copy immediately after the receipt commits,
                // without replacing that receipt with a later floor-only snapshot.
                ((IDictionary<Robust.Shared.Network.NetUserId, ApartmentSystem.Instance>)apartments.Instances).Remove(deliveryRoom.Owner);
                ((ICollection<ApartmentSystem.Instance>)typeof(ApartmentSystem).GetField("_retiring", Private)!.GetValue(apartments)).Remove(deliveryRoom);
                e.DeleteEntity(deliveryRoom.Grid);
            }
            else Maintain(apartments, deliveryRoom);
        });
        await PoolManager.WaitUntil(pair.Server, () => !e.EntityExists(deliveryRoom.Grid), 3600);
        await pair.Server.WaitAssertion(() =>
        {
            var session = pair.Server.PlayerMan.Sessions.Single();
            Assert.That(apartments.Enter(session, session.UserId, out var message), Is.True, message);
            Assert.That(apartments.TryGetVisit(session.UserId, out var room, out _), Is.True);
            var returned = e.EntityQuery<StorageComponent, MetaDataComponent, TransformComponent>()
                .Single(item => item.Item2.EntityName == purchaseName && item.Item3.GridUid == room.Grid).Item2.Owner;
            var restoredStorage = e.GetComponent<StorageComponent>(returned);
            var disk = restoredStorage.Container.ContainedEntities.Single();
            Assert.That(e.GetComponent<ResearchDiskComponent>(disk).Points, Is.EqualTo(47382));
            Assert.That(restoredStorage.StoredItems.Keys, Is.EquivalentTo(new[] { disk }));
            Assert.That(restoredStorage.StoredItems[disk], Is.EqualTo(purchaseLocation));
            Assert.That(e.EntityQuery<ApartmentReturnBufferComponent>(), Is.Empty);
            Assert.That(apartments.Leave(session.UserId, out message), Is.True, message);
        });
        await pair.CleanReturnAsync();
    }
}
