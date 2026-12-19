using System.Linq;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using Content.Server._DeepLagoon.Apartments;
using Content.Server._DeepLagoon.CrashRecovery;
using Content.Server._DeepLagoon.Loadouts;
using Content.Server._NF.CryoSleep;
using Content.Server.Mind;
using Content.Server.Players.PlayTimeTracking;
using Content.Server.Preferences.Managers;
using Content.Server.Station.Systems;
using Content.Server.Database;
using Content.Shared._DeepLagoon.Apartments;
using Content.Shared.GameTicking;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Inventory;
using Content.Shared.Preferences;
using Content.Shared.Preferences.Loadouts;
using Content.Shared.Roles;
using Content.Shared.Station.Components;
using Content.Shared.Storage;
using Robust.Shared.Containers;
using Robust.Shared.Enums;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Utility;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class ApartmentHubGearTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static Dictionary<string, int> ItemGraph(IEntityManager entities, EntityUid root)
    {
        var counts = new Dictionary<string, int>();
        void Visit(EntityUid item)
        {
            if (entities.HasComponent<Content.Shared.Item.ItemComponent>(item))
            {
                var prototype = entities.GetComponent<MetaDataComponent>(item).EntityPrototype!.ID;
                counts[prototype] = counts.GetValueOrDefault(prototype) + 1;
            }
            var children = entities.GetComponent<TransformComponent>(item).ChildEnumerator;
            while (children.MoveNext(out var child)) Visit(child);
        }
        Visit(root);
        return counts;
    }

    [Test]
    public async Task StoredWeaponCaseRecoverySnapshotReloadsItsGunAndMagazineLayout()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false, InLobby = true });
        var hub = await pair.CreateTestMap();
        var session = await pair.Server.AddDummySession("hub_recovery_owner");
        await PoolManager.WaitUntil(pair.Server, () => session.Status == SessionStatus.InGame);
        var scope = "test" + Guid.NewGuid().ToString("N");
        var recovery = pair.Server.EntMan.System<CrashRecoverySystem>();
        await pair.Server.WaitAssertion(() =>
        {
            pair.Server.CfgMan.SetCVar(RecoveryCVars.Scope, scope);
            pair.Server.CfgMan.SetCVar(RecoveryCVars.Enabled, true);
            pair.Server.CfgMan.SetCVar(ApartmentCVars.Enabled, true);
            pair.Server.CfgMan.SetCVar(ApartmentCVars.DefaultTemplate, "DLApartmentSmall");
        });
        await PoolManager.WaitUntil(pair.Server, () => recovery.Ready, 3600);
        EntityUid weaponCase = default;
        System.Collections.Generic.Dictionary<string, int> expected = null;
        Dictionary<string, int> graphCounts = null;
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            e.EnsureComponent<ApartmentHubComponent>(hub.Grid.Owner);
            var body = e.SpawnEntity("MobHuman", hub.GridCoords);
            pair.Server.PlayerMan.SetAttachedEntity(session, body);
            recovery.RegisterBody(body, session.UserId.UserId, 1);
            weaponCase = e.SpawnEntity("WeaponCaseAk502Registered", hub.GridCoords);
            e.System<MetaDataSystem>().SetEntityName(weaponCase, "Сохранённый кейс АК-502");
            expected = e.GetComponent<StorageComponent>(weaponCase).StoredItems.Keys
                .GroupBy(item => e.GetComponent<MetaDataComponent>(item).EntityPrototype!.ID)
                .ToDictionary(group => group.Key, group => group.Count());
            graphCounts = ItemGraph(e, weaponCase);
            Assert.That(e.System<SharedHandsSystem>().TryPickupAnyHand(body, weaponCase), Is.True);
            var apartments = e.System<ApartmentSystem>();
            Assert.That(apartments.Enter(session, session.UserId, out var message), Is.True, message);
            Assert.That(apartments.Leave(session.UserId, out message), Is.True, message);
            Assert.That(e.System<SharedContainerSystem>().TryGetContainingContainer(weaponCase, out var escrow), Is.True);
            Assert.That(escrow.ID, Is.EqualTo("apartment-gear"));
        });
        RecoveryIncident snapshot = null;
        await PoolManager.WaitUntil(pair.Server, async () =>
        {
            snapshot = await pair.Server.ResolveDependency<IServerDbManager>().ReadCrashRecovery(scope, recovery.RunIdentity);
            return snapshot.Assets.Any(asset => asset.Prototype == "WeaponCaseAk502Registered" && asset.Data.Length > 0) &&
                graphCounts.All(group => snapshot.Assets.Count(asset => asset.Prototype == group.Key && asset.Data.Length > 0) >= group.Value);
        }, 2400);
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var identity = e.GetComponent<RecoveryIdentityComponent>(weaponCase).Identity;
            var saved = snapshot.Assets.Single(asset => asset.Identity == identity);
            Assert.That(saved.Profile, Is.EqualTo(1));
            Assert.That(saved.User, Is.EqualTo(session.UserId.UserId));
            Assert.That(saved.BodyPath, Has.Length.EqualTo(1), "The case retains its original anatomical hand path.");
            Assert.That(recovery.TryLoadRecoveryEntities(snapshot.Assets, out var loaded), Is.True);
            var restored = loaded.Entities.Single(item => e.GetComponent<MetaDataComponent>(item).EntityPrototype?.ID == "WeaponCaseAk502Registered");
            Assert.That(e.GetComponent<MetaDataComponent>(restored).EntityName, Is.EqualTo("Сохранённый кейс АК-502"));
            var originalStorage = e.GetComponent<StorageComponent>(weaponCase);
            var restoredStorage = e.GetComponent<StorageComponent>(restored);
            var actual = restoredStorage.StoredItems.Keys.GroupBy(item => e.GetComponent<MetaDataComponent>(item).EntityPrototype!.ID)
                .ToDictionary(group => group.Key, group => group.Count());
            Assert.That(actual, Is.EquivalentTo(expected));
            var originalLayout = originalStorage.StoredItems.Select(entry =>
                (e.GetComponent<MetaDataComponent>(entry.Key).EntityPrototype!.ID, entry.Value)).ToArray();
            var restoredLayout = restoredStorage.StoredItems.Select(entry =>
                (e.GetComponent<MetaDataComponent>(entry.Key).EntityPrototype!.ID, entry.Value)).ToArray();
            Assert.That(restoredLayout, Is.EquivalentTo(originalLayout));
            Assert.That(ItemGraph(e, restored), Is.EquivalentTo(graphCounts), "Nested gun ammunition must not be lost or recreated twice.");
        });
        await recovery.CloseNormally();
        await recovery.StopWorker();
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task HubEscrowSurvivesReconnectAndDoesNotFollowAnotherCharacterOnTheAccount()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var station = await pair.CreateTestMap();
        var hub = await pair.CreateTestMap();
        var session = await pair.Server.AddDummySession("hub_gear_owner");
        await PoolManager.WaitUntil(pair.Server, () => session.Status == SessionStatus.InGame);
        EntityUid original = default, uniform = default, stationGate = default, hubGate = default, escrowOwner = default;
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            pair.Server.CfgMan.SetCVar(ApartmentCVars.Enabled, true);
            e.EnsureComponent<ApartmentHubComponent>(hub.Grid.Owner);
            foreach (var map in new[] { station, hub })
                for (var x = -2; x <= 2; x++) for (var y = -2; y <= 2; y++)
                    e.System<SharedMapSystem>().SetTile(map.Grid, new Vector2i(x, y), map.Tile.Tile);
            stationGate = e.SpawnEntity("DLApartmentHubGate", station.GridCoords);
            hubGate = e.SpawnEntity("DLApartmentHubGate", hub.GridCoords);
            foreach (var gate in new[] { stationGate, hubGate })
            {
                var endpoint = e.GetComponent<ApartmentHubGateComponent>(gate);
                endpoint.Station = gate == stationGate; endpoint.Group = "central"; endpoint.Route = "central";
                endpoint.Jobs.Add("Contractor");
            }
            original = e.SpawnEntity("MobHuman", station.GridCoords);
            var mind = e.System<MindSystem>().GetOrCreateMind(session.UserId);
            e.System<MindSystem>().TransferTo(mind.Owner, original);
            e.System<SharedRoleSystem>().MindAddJobRole(mind.Owner, silent: true, jobPrototype: "Contractor");
            pair.Server.PlayerMan.SetAttachedEntity(session, original);
            uniform = e.SpawnEntity("ClothingUniformJumpsuitColorBlue", station.GridCoords);
            Assert.That(e.System<InventorySystem>().TryEquip(original, uniform, "jumpsuit", force: true), Is.True);
            var transport = e.System<ApartmentHubSystem>();
            var central = e.SpawnEntity(null, MapCoordinates.Nullspace);
            e.EnsureComponent<StationMemberComponent>(station.Grid.Owner).Station = central;
            var job = e.EnsureComponent<PlayerJobComponent>(original);
            // A contractor from a station without a gate still falls back to the central group.
            job.SpawnStation = e.SpawnEntity(null, MapCoordinates.Nullspace);
            Assert.That(transport.Group(original), Is.EqualTo("central"));
            Assert.That(transport.Travel(original, stationGate), Does.Contain("назначения недоступен"));
            Assert.That(e.GetComponent<TransformComponent>(original).GridUid, Is.EqualTo(station.Grid.Owner));
            Assert.That(e.System<InventorySystem>().TryGetSlotEntity(original, "jumpsuit", out var kept), Is.True);
            Assert.That(kept, Is.EqualTo(uniform));

            job.SpawnStation = central;
            Assert.That(transport.Travel(original, stationGate), Is.Null);
            Assert.That(e.System<SharedContainerSystem>().TryGetContainingContainer(uniform, out var escrow), Is.True);
            escrowOwner = escrow.Owner;
        });
        await pair.Server.RemoveDummySession(session);
        await pair.RunTicksSync(3);
        session = await pair.Server.AddDummySession("hub_gear_owner");
        await PoolManager.WaitUntil(pair.Server, () => session.Status == SessionStatus.InGame);
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var another = e.SpawnEntity("MobHuman", hub.GridCoords);
            var mind = e.System<MindSystem>().CreateMind(null);
            e.System<MindSystem>().TransferTo(mind.Owner, another);
            e.System<SharedRoleSystem>().MindAddJobRole(mind.Owner, silent: true, jobPrototype: "Contractor");
            pair.Server.PlayerMan.SetAttachedEntity(session, another);
            Assert.That(e.System<ApartmentHubSystem>().Travel(another, hubGate), Is.Null);
            Assert.That(e.EntityExists(escrowOwner), Is.True);
            Assert.That(e.System<SharedContainerSystem>().TryGetContainingContainer(uniform, out var escrow), Is.True);
            Assert.That(escrow.Owner, Is.EqualTo(escrowOwner), "Another body on the account must not receive the original character's deposit.");
            pair.Server.PlayerMan.SetAttachedEntity(session, original);
            e.System<SharedTransformSystem>().SetCoordinates(original, e.GetComponent<TransformComponent>(hubGate).Coordinates);
            Assert.That(e.System<ApartmentHubSystem>().Travel(original, hubGate), Is.Null);
            Assert.That(e.System<InventorySystem>().TryGetSlotEntity(original, "jumpsuit", out var restored), Is.True);
            Assert.That(restored, Is.EqualTo(uniform));
            Assert.That(e.EntityExists(escrowOwner), Is.False);
        });
        await pair.CleanReturnAsync();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task LobbyWeaponCaseAndNestedContentsStayStoredUntilOutpostGate(bool handsFull)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var stationMap = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var maps = e.System<SharedMapSystem>();
            var transform = e.System<SharedTransformSystem>();
            var containers = e.System<SharedContainerSystem>();
            var hands = e.System<SharedHandsSystem>();
            var inventory = e.System<InventorySystem>();
            var apartments = e.System<ApartmentSystem>();
            pair.Server.CfgMan.SetCVar(ApartmentCVars.Enabled, true);
            pair.Server.CfgMan.SetCVar(ApartmentCVars.DefaultTemplate, "DLApartmentBasic");
            for (var x = -2; x <= 2; x++) for (var y = -2; y <= 2; y++)
                maps.SetTile(stationMap.Grid, new Vector2i(x, y), stationMap.Tile.Tile);
            maps.CreateMap(out var hubMap);
            Assert.That(e.System<MapLoaderSystem>().TryLoadGrid(hubMap,
                new ResPath("/Maps/_DeepLagoon/Apartments/apartment_hub.yml"), out var hub), Is.True);
            var hubGate = e.EntityQuery<ApartmentHubGateComponent, TransformComponent>()
                .Single(pair => pair.Item2.GridUid == hub.Value.Owner && pair.Item1.Route == "central").Item2.Owner;
            var station = e.SpawnEntity(null, MapCoordinates.Nullspace);
            e.EnsureComponent<StationMemberComponent>(stationMap.Grid.Owner).Station = station;
            var gate = e.SpawnEntity("DLApartmentHubGate", stationMap.GridCoords);
            var endpoint = e.GetComponent<ApartmentHubGateComponent>(gate);
            endpoint.Station = true; endpoint.Group = "central"; endpoint.Route = "central"; endpoint.Jobs.Add("Contractor");

            // Use the purchased lobby loadout and its actual deferred hand-spawn path.
            var session = pair.Server.PlayerMan.Sessions.Single();
            var prefs = pair.Server.ResolveDependency<IServerPreferencesManager>();
            var selected = prefs.GetPreferences(session.UserId);
            var previous = (HumanoidCharacterProfile)selected.SelectedCharacter;
            pair.Server.ResolveDependency<PlayTimeTrackingManager>().AddTimeToTracker(session, "JobPassenger", TimeSpan.FromHours(6));
            var role = new RoleLoadout("JobContractor");
            role.SelectedLoadouts["CivGunCaseSpecial"] = new() { new() { Prototype = "ContractorSpecialGunAk502" } };
            var profile = HumanoidCharacterProfile.DefaultWithSpecies("Human").WithBankBalance(previous.BankBalance)
                .WithSpawnPriorityPreference(SpawnPriorityPreference.Apartment).WithLoadout(role);
            prefs.SetProfile(session.UserId, selected.SelectedCharacterIndex, profile, persist: false).GetAwaiter().GetResult();
            var body = e.System<StationSpawningSystem>().SpawnPlayerMob(stationMap.GridCoords, "Contractor", profile, null,
                session: session, deferStartingGear: true);
            if (handsFull)
            {
                Assert.That(hands.TryPickupAnyHand(body, e.SpawnEntity("Pen", stationMap.GridCoords)), Is.True);
                Assert.That(hands.TryPickupAnyHand(body, e.SpawnEntity("Pen", stationMap.GridCoords)), Is.True);
            }
            pair.Server.PlayerMan.SetStatus(session, SessionStatus.InGame);
            var mind = e.System<MindSystem>().GetOrCreateMind(session.UserId);
            e.System<MindSystem>().TransferTo(mind.Owner, body);
            pair.Server.PlayerMan.SetAttachedEntity(session, body);
            e.System<SharedRoleSystem>().MindAddJobRole(mind.Owner, silent: true, jobPrototype: "Contractor");
            var spawned = new PlayerSpawnCompleteEvent(body, session, "Contractor", true, false, 1, station, profile);
            typeof(PersonalLoadoutSpawnSystem).GetMethod("OnSpawned", Private)!.Invoke(e.System<PersonalLoadoutSpawnSystem>(), [spawned]);
            var weaponCase = e.EntityQuery<MetaDataComponent>().Single(meta => meta.EntityPrototype?.ID == "WeaponCaseAk502Registered").Owner;
            Assert.That(hands.EnumerateHeld(body).Contains(weaponCase), Is.EqualTo(!handsFull));
            var originalHand = e.GetComponent<Content.Shared.Hands.Components.HandsComponent>(body).Hands
                .FirstOrDefault(hand => hand.Value.HeldEntity == weaponCase).Key;
            if (handsFull) Assert.That(e.GetComponent<StartingGearOverflowComponent>(body).Items, Does.Contain(weaponCase));
            var contents = e.GetComponent<StorageComponent>(weaponCase).StoredItems.ToDictionary(entry => entry.Key, entry => entry.Value);
            Assert.That(contents.Keys.Any(item => e.GetComponent<MetaDataComponent>(item).EntityPrototype?.ID == "WeaponRifleAK502Registered"), Is.True);
            var store = (IApartmentLayoutStore)typeof(ApartmentSystem).GetProperty("Store", Private)!.GetValue(apartments)!;
            store.BeginPurchase(session.UserId.UserId, "DLApartmentBasic", 0);
            store.Grant(session.UserId.UserId, "DLApartmentBasic");
            typeof(ApartmentSystem).GetMethod("OnPlayerSpawnComplete", Private)!.Invoke(apartments, [spawned]);
            Assert.That(apartments.TryGetVisit(session.UserId, out var home, out _), Is.True);
            Assert.That(containers.TryGetContainingContainer(weaponCase, out var escrow), Is.True);
            Assert.That(escrow.ID, Is.EqualTo("apartment-gear"));
            Assert.That(e.GetComponent<MetaDataComponent>(weaponCase).EntityPaused, Is.True);
            inventory.TryGetSlotEntity(body, "back", out var kitBag);
            var kit = e.EntityQuery<ApartmentChameleonGearComponent>(true).Select(comp => comp.Owner).ToArray();
            Assert.That(apartments.SetReturnPoint(session.UserId, e.GetComponent<TransformComponent>(hubGate).Coordinates), Is.True);
            Assert.That(apartments.Leave(session.UserId, out var message), Is.True, message);
            apartments.Update(0);
            Assert.That(kit.All(e.EntityExists), Is.True, "The same kit must survive the apartment-to-hub trip.");
            Assert.That(escrow.Contains(weaponCase), Is.True);
            Assert.That(e.System<CrashRecoverySystem>().CanPublishDelivery(body), Is.False);
            // Another apartment trip must reuse the deposit and kit, not escrow the temporary outfit.
            Assert.That(apartments.Enter(session, session.UserId, out message), Is.True, message);
            Assert.That(apartments.Leave(session.UserId, out message), Is.True, message);
            Assert.That(kit.All(e.EntityExists), Is.True);
            Assert.That(escrow.Contains(weaponCase), Is.True);

            var transport = e.System<ApartmentHubSystem>();
            transform.SetCoordinates(body, e.GetComponent<TransformComponent>(hubGate).Coordinates);
            transform.Unanchor(gate);
            Assert.That(transport.Travel(body, hubGate), Does.Contain("назначения недоступен"));
            Assert.That(escrow.Contains(weaponCase), Is.True);
            Assert.That(kit.All(e.EntityExists), Is.True);
            transform.AnchorEntity(gate);
            Assert.That(transport.Travel(body, hubGate), Is.Null);
            Assert.That(e.GetComponent<TransformComponent>(body).GridUid, Is.EqualTo(stationMap.Grid.Owner));
            Assert.That(e.EntityExists(escrow.Owner), Is.False);
            Assert.That(kit.All(item => !e.EntityExists(item)), Is.True);
            Assert.That(hands.EnumerateHeld(body).Contains(weaponCase) || transform.GetMapCoordinates(weaponCase) == transform.GetMapCoordinates(body), Is.True);
            if (originalHand != null)
                Assert.That(e.GetComponent<Content.Shared.Hands.Components.HandsComponent>(body).Hands[originalHand].HeldEntity, Is.EqualTo(weaponCase));
            foreach (var (item, location) in contents)
            {
                Assert.That(e.GetComponent<StorageComponent>(weaponCase).StoredItems.TryGetValue(item, out var actual), Is.True);
                Assert.That(actual, Is.EqualTo(location));
            }
            Assert.That(e.System<CrashRecoverySystem>().CanPublishDelivery(body), Is.True);
            // The very same case must survive a second station/hub round trip without duplication.
            if (!hands.EnumerateHeld(body).Contains(weaponCase))
            {
                foreach (var held in hands.EnumerateHeld(body).ToArray()) hands.TryDrop(body, held);
                Assert.That(hands.TryPickupAnyHand(body, weaponCase), Is.True);
            }
            transform.SetCoordinates(body, e.GetComponent<TransformComponent>(gate).Coordinates);
            Assert.That(transport.Travel(body, gate), Is.Null);
            Assert.That(containers.TryGetContainingContainer(weaponCase, out var secondEscrow), Is.True);
            Assert.That(secondEscrow.ID, Is.EqualTo("apartment-gear"));
            transform.SetCoordinates(body, e.GetComponent<TransformComponent>(hubGate).Coordinates);
            Assert.That(transport.Travel(body, hubGate), Is.Null);
            Assert.That(e.EntityQuery<MetaDataComponent>().Count(meta => meta.EntityPrototype?.ID == "WeaponCaseAk502Registered"), Is.EqualTo(1));
            Assert.That(e.GetComponent<StorageComponent>(weaponCase).StoredItems.Keys, Is.EquivalentTo(contents.Keys));
        });
        await pair.CleanReturnAsync();
    }
}
