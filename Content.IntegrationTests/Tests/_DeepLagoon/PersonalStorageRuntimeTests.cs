using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.CrashRecovery;
using Content.Server._DeepLagoon.PersonalStorage;
using Content.Server._DeepLagoon.Persistence;
using Content.Server._NF.Bank;
using Content.Server.Construction;
using Content.Server.Construction.Components;
using Content.Server.Database;
using Content.Server.Preferences.Managers;
using Content.Server.Stack;
using Content.Server.Storage.Components;
using Content.Shared._DeepLagoon.PersonalStorage;
using Content.Shared.Cargo.Components;
using Content.Shared.Explosion.Components;
using Content.Shared.Interaction;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Mech.Components;
using Content.Shared.Mobs.Components;
using Content.Shared.Stacks;
using Content.Shared.Storage;
using Content.Server.Weapons.Ranged.Systems;
using Content.Shared.Weapons.Ranged.Components;
using Robust.Shared.Asynchronous;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Player;
using Robust.Shared.Log;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class PersonalStorageRuntimeTests : PersonalStorageServerTest
{
    private static readonly string[] RetainedMigrationItems =
    [
        "ClothingHeadHelmetVoidParamed",
        "AntimovCircuitBoard",
        "OverlordCircuitBoard",
        "HyperlinkBookSpaceLaw",
        "HyperlinkBookNfsdSop",
    ];

    private static T Complete<T>(ITaskManager tasks, Task<T> task) { tasks.BlockWaitOnTask(task); return task.GetAwaiter().GetResult(); }
    private static IDictionary Work(PersonalStorageSystem system) => (IDictionary)typeof(PersonalStorageSystem)
        .GetField("_work", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(system)!;

    [TestCase(true, true)]
    [TestCase(false, true)]
    [TestCase(false, false)]
    public async Task PersonalStorageRestoresNestedFactionFlatpacksAccordingToTheTransferPolicy(bool sameRound, bool blockTransfer)
    {
        var (server, map) = await StartStorageServer();
        var entities = server.EntMan;
        var session = await server.AddDummySession("faction_storage");
        var prefs = server.ResolveDependency<IServerPreferencesManager>();
        await PoolManager.WaitUntil(server, () => prefs.TryGetCachedPreferences(session.UserId, out _));
        var db = server.ResolveDependency<IServerDbManager>();
        var tasks = server.ResolveDependency<ITaskManager>();
        var scope = "storage" + Guid.NewGuid().ToString("N");
        var recovery = entities.System<CrashRecoverySystem>();
        var storage = entities.System<PersonalStorageSystem>();
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(RecoveryCVars.Scope, scope);
            server.CfgMan.SetCVar(FactionServerTransferCVars.BlockCrossRoundTransfer, blockTransfer);
        });
        await PoolManager.WaitUntil(server, () => recovery.Ready, 3600);

        EntityUid body = default, box = default;
        PersonalStorageSnapshot snapshot = null!;
        await server.WaitAssertion(() =>
        {
            var account = Complete(tasks, db.ReadEconomyAccountAsync(session.UserId.UserId, prefs.GetPreferences(session.UserId).SelectedCharacterIndex));
            body = entities.SpawnEntity("MobHumanDummy", map.GridCoords);
            entities.EnsureComponent<MobStateComponent>(body);
            server.PlayerMan.SetAttachedEntity(session, body);
            recovery.RegisterBody(body, session.UserId.UserId, account.Profile, account.Slot);
            box = entities.SpawnEntity("DLPersonalStorageBox", map.GridCoords);
            entities.System<Robust.Shared.Physics.Systems.SharedPhysicsSystem>().SetCanCollide(box, false);
            entities.System<SharedUserInterfaceSystem>().OpenUi(box, PersonalStorageUiKey.Key, body);

            var crate = entities.SpawnEntity("CrateGenericSteel", map.GridCoords);
            entities.System<MetaDataSystem>().SetEntityName(crate, "faction-storage-test-crate");
            var container = entities.GetComponent<EntityStorageComponent>(crate).Contents;
            foreach (var id in new[] { "RDServerRogueFlatpack", "ResearchAndDevelopmentServerMercFlatpack" })
                Assert.That(entities.System<SharedContainerSystem>().Insert(entities.SpawnEntity(id, map.GridCoords), container), Is.True);
            var dependencies = (IDependencyCollection) typeof(PersonalStorageSystem)
                .GetField("_dependencies", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(storage)!;
            var capture = new PersonalStorageCapture(entities, dependencies);
            var graph = new System.Collections.Generic.List<EntityUid>();
            foreach (var _ in capture.Discover(crate, graph)) { }
            foreach (var _ in capture.Capture(crate, graph, value => snapshot = value, Guid.NewGuid())) { }
            snapshot = snapshot with { SavedRun = sameRound ? recovery.RunIdentity : Guid.Empty };
            entities.DeleteEntity(crate);
        });

        var run = recovery.RunIdentity;
        await db.DepositPersonalStorageAsync(scope, run, session.UserId.UserId, snapshot, new(scope, run, []));
        await server.WaitAssertion(() => entities.EventBus.RaiseLocalEvent(box,
            new PersonalStorageAction("withdraw", Guid.NewGuid(), snapshot.Item.Id) { Actor = body, UiKey = PersonalStorageUiKey.Key }));
        await PoolManager.WaitUntil(server, () => Work(storage).Count == 0, 3600);
        Assert.That((await db.GetPersonalStorageAsync(scope, run, session.UserId.UserId)).Catalog, Is.Empty);
        await server.WaitAssertion(() =>
        {
            var crate = entities.EntityQuery<MetaDataComponent>(true).Single(meta => meta.EntityName == "faction-storage-test-crate").Owner;
            var contents = entities.GetComponent<EntityStorageComponent>(crate).Contents.ContainedEntities
                .Select(uid => entities.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID).ToArray();
            Assert.That(contents.Contains("RDServerRogueFlatpack"), Is.EqualTo(sameRound || !blockTransfer));
            Assert.That(contents, Does.Contain("ResearchAndDevelopmentServerMercFlatpack"));
        });
    }

    [TestCase(true, "WeaponTurretCharon")]
    [TestCase(false, "WeaponTurretCharon")]
    [TestCase(false, "WeaponLaserTurretApollo")]
    public async Task RealEquipmentVirtualizesAndReturnsFullStateThroughPrivateSharedAccessPoints(bool insurance, string weaponPrototype)
    {
        var (server, map) = await StartStorageServer();
        var e = server.EntMan;
        var first = await server.AddDummySession("storage_first"); var second = await server.AddDummySession("storage_second");
        var prefs = server.ResolveDependency<IServerPreferencesManager>();
        await PoolManager.WaitUntil(server, () => prefs.TryGetCachedPreferences(first.UserId, out _) && prefs.TryGetCachedPreferences(second.UserId, out _));
        var db = server.ResolveDependency<IServerDbManager>(); var tasks = server.ResolveDependency<ITaskManager>();
        var scope = "storage" + Guid.NewGuid().ToString("N");
        var recovery = e.System<CrashRecoverySystem>(); var system = e.System<PersonalStorageSystem>();
        EntityUid firstBody = default, secondBody = default, firstBox = default, secondBox = default;
        EconomyAccount firstAccount = null!, secondAccount = null!;
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(RecoveryCVars.Scope, scope); server.CfgMan.SetCVar(RecoveryCVars.Enabled, insurance);
            server.ResolveDependency<ILogManager>().GetSawmill("system.personal_storage").Level = LogLevel.Debug;
        });
        await PoolManager.WaitUntil(server, () => recovery.Ready, 3600);
        await server.WaitAssertion(() =>
        {
            firstAccount = Complete(tasks, db.ReadEconomyAccountAsync(first.UserId.UserId, prefs.GetPreferences(first.UserId).SelectedCharacterIndex));
            secondAccount = Complete(tasks, db.ReadEconomyAccountAsync(second.UserId.UserId, prefs.GetPreferences(second.UserId).SelectedCharacterIndex));
            firstBody = e.SpawnEntity("MobHumanDummy", map.GridCoords); secondBody = e.SpawnEntity("MobHumanDummy", map.GridCoords);
            e.EnsureComponent<MobStateComponent>(firstBody); e.EnsureComponent<MobStateComponent>(secondBody);
            server.PlayerMan.SetAttachedEntity(first, firstBody); server.PlayerMan.SetAttachedEntity(second, secondBody);
            var bank = e.EnsureComponent<BankCharacterComponent>(firstBody);
            bank.User = first.UserId.UserId; bank.Profile = firstAccount.Profile; bank.Slot = firstAccount.Slot;
            // Opening storage must repair a missing marker from this body's actual account.
            e.RemoveComponent<RecoveryBodyComponent>(firstBody);
            recovery.RegisterBody(secondBody, second.UserId.UserId, secondAccount.Profile, secondAccount.Slot);
            firstBox = e.SpawnEntity("DLPersonalStorageBox", map.GridCoords); secondBox = e.SpawnEntity("DLPersonalStorageBox", map.GridCoords);
            e.System<Robust.Shared.Physics.Systems.SharedPhysicsSystem>().SetCanCollide(firstBox, false);
            e.System<Robust.Shared.Physics.Systems.SharedPhysicsSystem>().SetCanCollide(secondBox, false);
            e.System<SharedUserInterfaceSystem>().OpenUi(firstBox, PersonalStorageUiKey.Key, firstBody);
            e.System<SharedUserInterfaceSystem>().OpenUi(firstBox, PersonalStorageUiKey.Key, secondBody);
            e.System<SharedUserInterfaceSystem>().OpenUi(secondBox, PersonalStorageUiKey.Key, firstBody);
            var restored = e.GetComponent<RecoveryBodyComponent>(firstBody);
            Assert.That(restored.Profile, Is.EqualTo(firstAccount.Profile));
            Assert.That(restored.User, Is.EqualTo(first.UserId.UserId));
            Assert.That(system.Available, Is.True);
            Assert.That(recovery.InsuranceEnabled, Is.EqualTo(insurance));
            var access = typeof(PersonalStorageSystem).GetMethod("GetContext", BindingFlags.Instance | BindingFlags.NonPublic)!;
            bank.User = second.UserId.UserId;
            Assert.That(access.Invoke(system, new object[] { firstBox, firstBody, true }), Is.Null,
                "A matching stale recovery marker must not override a bank identity belonging to another account.");
            bank.User = first.UserId.UserId;
            e.RemoveComponent<RecoveryBodyComponent>(firstBody);
            Assert.That(access.Invoke(system, new object[] { firstBox, firstBody, true }), Is.Not.Null);
            var kit = e.SpawnEntity("DLPersonalStoragePurchaseBundle", map.GridCoords);
            var contents = e.GetComponent<EntityStorageComponent>(kit).Contents.ContainedEntities;
            Assert.That(contents.Select(uid => e.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID),
                Is.EquivalentTo(new[] { "DLPersonalStorageBox", "DLPersonalStorageTransporter" }), "The ordinary ordered kit must actually contain both objects.");
            e.DeleteEntity(kit);
        });
        var run = recovery.RunIdentity;
        EntityUid cancelledGun = default;
        await server.WaitAssertion(() =>
        {
            cancelledGun = e.SpawnEntity("WeaponTurretCharon", map.GridCoords);
            e.System<SharedTransformSystem>().Unanchor(cancelledGun);
            e.EventBus.RaiseLocalEvent(firstBox, new InteractUsingEvent(firstBody, cancelledGun, firstBox, map.GridCoords));
        });
        await PoolManager.WaitUntil(server, () =>
        {
            if (Work(system).Count == 0) return false;
            var pending = Work(system).Values.Cast<object>().Single(); var type = pending.GetType();
            if (!(bool)type.GetField("SourceHeld")!.GetValue(pending)! || (bool)type.GetField("Committed")!.GetValue(pending)!) return false;
            type.GetField("CancelRequested")!.SetValue(pending, true); return true;
        }, 1800);
        await PoolManager.WaitUntil(server, () => Work(system).Count == 0, 1800);
        await server.WaitAssertion(() =>
        {
            Assert.That(e.EntityExists(cancelledGun), Is.True, "Cancelling a grid-bound gun before commit must leave its source intact.");
            Assert.That(e.GetComponent<TransformComponent>(cancelledGun).GridUid, Is.EqualTo(map.Grid.Owner));
            Assert.That(e.HasComponent<Content.Server.RequiresGrid.RequiresGridComponent>(cancelledGun), Is.True);
            e.DeleteEntity(cancelledGun);
        });
        Assert.That((await db.GetPersonalStorageAsync(scope, run, first.UserId.UserId)).Catalog, Is.Empty);
        EntityUid livingCrate = default, creature = default;
        await server.WaitAssertion(() =>
        {
            livingCrate = e.SpawnEntity("CrateGenericSteel", map.GridCoords);
            creature = e.SpawnEntity("MobMouse", map.GridCoords);
            Assert.That(e.System<SharedContainerSystem>().Insert(creature, e.GetComponent<EntityStorageComponent>(livingCrate).Contents), Is.True);
            e.EventBus.RaiseLocalEvent(firstBox, new InteractUsingEvent(firstBody, livingCrate, firstBox, map.GridCoords));
        });
        await PoolManager.WaitUntil(server, () => Work(system).Count == 0, 1800);
        await server.WaitAssertion(() =>
        {
            Assert.That(e.EntityExists(livingCrate) && e.EntityExists(creature), Is.True, "Rejecting nested living cargo must preserve the whole source.");
            e.DeleteEntity(livingCrate);
        });
        Assert.That((await db.GetPersonalStorageAsync(scope, run, first.UserId.UserId)).Catalog, Is.Empty);
        var roots = new System.Collections.Generic.List<(string Prototype, EntityUid Old, Guid Stored)>();
        string[] originalParts = [], originalBoards = [];
        string constructionNode = "";
        foreach (var prototype in new[] { weaponPrototype, "MicroprocessorEconomy2", "IndustrialFurnaceEconomyCompact", "CrateGenericSteel", "MechRipley" })
        {
            EntityUid root = default;
            await server.WaitAssertion(() =>
            {
                TestContext.Progress.WriteLine("Depositing " + prototype);
                root = e.SpawnEntity(prototype, map.GridCoords);
                e.System<SharedTransformSystem>().Unanchor(root);
                e.System<MetaDataSystem>().SetEntityName(root, "storage-test-" + prototype);
                if (prototype == weaponPrototype)
                {
                    var gun = e.GetComponent<GunComponent>(root);
                    gun.FireRate = 7;
                    gun.ProjectileSpeed = 23;
                    e.System<GunSystem>().RefreshModifiers((root, gun));
                    if (e.TryGetComponent<Content.Server.Power.Components.BatterySelfRechargerComponent>(root, out var recharger))
                        recharger.AutoRecharge = false;
                    if (e.HasComponent<Content.Shared.Power.Components.BatteryComponent>(root))
                        e.System<Content.Server.Power.EntitySystems.BatterySystem>().SetCharge(root, 12345);
                }
                if (prototype == "MicroprocessorEconomy2") e.System<StackSystem>().SetCount(root, 100);
                if (prototype == "MechRipley") e.GetComponent<MechComponent>(root).Integrity = 123;
                if (prototype == "IndustrialFurnaceEconomyCompact")
                {
                    var machine = e.GetComponent<MachineComponent>(root);
                    string Type(EntityUid uid) => e.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID ?? "";
                    originalParts = machine.PartContainer.ContainedEntities.Select(Type).Order().ToArray();
                    originalBoards = machine.BoardContainer.ContainedEntities.Select(Type).Order().ToArray();
                    constructionNode = e.GetComponent<ConstructionComponent>(root).Node;
                    e.EnsureComponent<StaticPriceComponent>(root).Price = 700001;
                }
                if (prototype == "CrateGenericSteel")
                {
                    var toolbox = e.SpawnEntity("ToolboxMechanical", map.GridCoords);
                    var timer = e.SpawnEntity("GrenadeFlashBang", map.GridCoords);
                    var medipen = e.SpawnEntity("SpaceMedipen", map.GridCoords);
                    var pistol = e.SpawnEntity("WeaponPistolMk58", map.GridCoords);
                    Assert.That(e.System<SharedContainerSystem>().Insert(pistol, e.GetComponent<StorageComponent>(toolbox).Container), Is.True);
                    e.EnsureComponent<ActiveTimerTriggerComponent>(timer).TimeRemaining = 123.5f;
                    Assert.That(e.System<SharedContainerSystem>().Insert(timer, e.GetComponent<StorageComponent>(toolbox).Container), Is.True);
                    Assert.That(e.System<SharedContainerSystem>().Insert(medipen, e.GetComponent<StorageComponent>(toolbox).Container), Is.True);
                    Assert.That(e.System<SharedContainerSystem>().Insert(toolbox, e.GetComponent<EntityStorageComponent>(root).Contents), Is.True);
                    foreach (var retainedPrototype in RetainedMigrationItems)
                    {
                        var retained = e.SpawnEntity(retainedPrototype, map.GridCoords);
                        Assert.That(e.System<SharedContainerSystem>().Insert(retained, e.GetComponent<EntityStorageComponent>(root).Contents), Is.True);
                    }
                }
                e.EventBus.RaiseLocalEvent(firstBox, new InteractUsingEvent(firstBody, root, firstBox, map.GridCoords));
            });
            await PoolManager.WaitUntil(server, () => Work(system).Count == 0, 3600);
            await server.WaitAssertion(() => Assert.That(e.EntityExists(root), Is.False, prototype + " must actually leave ECS after durable storage"));
            var account = await db.GetPersonalStorageAsync(scope, run, first.UserId.UserId);
            var saved = account.Catalog.Single(i => i.Prototype == prototype);
            roots.Add((prototype, root, saved.Id));
        }
        Assert.That((await db.GetPersonalStorageAsync(scope, run, first.UserId.UserId)).Catalog, Has.Length.EqualTo(5));
        Assert.That((await db.GetPersonalStorageAsync(scope, run, second.UserId.UserId)).Catalog, Is.Empty);
        // A quota failure returns the physical object to its original hand/container, without a bare actor parent.
        for (var index = 0; index < PersonalStorageOperations.InitialCapacity; index++)
        {
            const string data = "fixture: quota-reservation\n";
            var metadata = new PersonalStoredItem(Guid.NewGuid(), "Crowbar", "Quota fixture", 1, 1, PersonalStorageOperations.Hash(data));
            await db.DepositPersonalStorageAsync(scope, run, second.UserId.UserId, new(metadata, data), new(scope, run, []));
        }
        EntityUid held = default; string originalHand = "";
        await server.WaitAssertion(() =>
        {
            held = e.SpawnEntity("Crowbar", map.GridCoords);
            Assert.That(e.System<SharedHandsSystem>().TryPickupAnyHand(secondBody, held), Is.True);
            Assert.That(e.System<SharedContainerSystem>().TryGetContainingContainer(held, out var container), Is.True);
            originalHand = container!.ID;
            e.EventBus.RaiseLocalEvent(firstBox, new InteractUsingEvent(secondBody, held, firstBox, map.GridCoords));
        });
        await PoolManager.WaitUntil(server, () => Work(system).Count == 0, 1800);
        await server.WaitAssertion(() =>
        {
            Assert.That(e.EntityExists(held), Is.True);
            Assert.That(e.System<SharedContainerSystem>().TryGetContainingContainer(held, out var container), Is.True);
            Assert.That(container!.Owner, Is.EqualTo(secondBody)); Assert.That(container.ID, Is.EqualTo(originalHand));
        });
        Assert.That((await db.GetPersonalStorageAsync(scope, run, second.UserId.UserId)).Catalog, Has.Length.EqualTo(PersonalStorageOperations.InitialCapacity));
        Assert.That((await db.GetPersonalStorageAsync(scope, run, first.UserId.UserId)).Purchased, Is.False,
            "Using somebody else's box must work without a second paid entitlement.");
        // The other account cannot retrieve the first account's metadata ID from the same box.
        await server.WaitAssertion(() => e.EventBus.RaiseLocalEvent(firstBox,
            new PersonalStorageAction("withdraw", Guid.NewGuid(), roots[0].Stored) { Actor = secondBody, UiKey = PersonalStorageUiKey.Key }));
        await PoolManager.WaitUntil(server, () => Work(system).Count == 0, 600);
        Assert.That((await db.GetPersonalStorageAsync(scope, run, first.UserId.UserId)).Catalog, Has.Length.EqualTo(5));
        var retrieved = new System.Collections.Generic.HashSet<Guid>();
        foreach (var item in roots)
        {
            if (item == roots[0])
                await server.WaitAssertion(() => e.EventBus.RaiseLocalEvent(secondBox,
                    new PersonalStorageAction("withdrawSelected", Guid.NewGuid(), items: roots.Take(2).Select(root => root.Stored).ToArray())
                    { Actor = firstBody, UiKey = PersonalStorageUiKey.Key }));
            else if (item != roots[1])
                await server.WaitAssertion(() => e.EventBus.RaiseLocalEvent(secondBox,
                    new PersonalStorageAction("withdraw", Guid.NewGuid(), item.Stored) { Actor = firstBody, UiKey = PersonalStorageUiKey.Key }));
            await PoolManager.WaitUntil(server, () => Work(system).Count == 0, 3600);
            await server.WaitAssertion(() =>
            {
                var restored = e.EntityQuery<MetaDataComponent, TransformComponent>(true)
                    .Single(p => p.Item1.EntityName == "storage-test-" + item.Prototype).Item1.Owner;
                // Loose equipment can be pushed off the test map's single floor tile.
                Assert.That(e.GetComponent<TransformComponent>(restored).MapID, Is.EqualTo(map.MapId));
                Assert.That(e.GetComponent<MetaDataComponent>(restored).EntityPaused, Is.False);
                retrieved.Add(e.GetComponent<RecoveryIdentityComponent>(restored).Identity);
                if (item.Prototype == weaponPrototype)
                {
                    var gun = e.GetComponent<GunComponent>(restored);
                    Assert.That(gun.FireRate, Is.EqualTo(7));
                    Assert.That(gun.FireRateModified, Is.EqualTo(7), "Post-mapinit storage snapshots must rebuild runtime gun modifiers.");
                    Assert.That(gun.ProjectileSpeedModified, Is.EqualTo(23));
                    Assert.That(gun.SoundGunshotModified, Is.EqualTo(gun.SoundGunshot));
                    if (e.TryGetComponent<Content.Shared.Power.Components.BatteryComponent>(restored, out var battery))
                        Assert.That(battery.CurrentCharge, Is.EqualTo(12345), "Rebuilding modifiers must not refill the battery.");
                }
                if (item.Prototype == "MicroprocessorEconomy2") Assert.That(e.GetComponent<StackComponent>(restored).Count, Is.EqualTo(100));
                if (item.Prototype == "IndustrialFurnaceEconomyCompact")
                {
                    var machine = e.GetComponent<MachineComponent>(restored);
                    string Type(EntityUid uid) => e.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID ?? "";
                    Assert.That(machine.PartContainer.ContainedEntities.Select(Type).Order(), Is.EqualTo(originalParts));
                    Assert.That(machine.BoardContainer.ContainedEntities.Select(Type).Order(), Is.EqualTo(originalBoards));
                    Assert.That(e.GetComponent<ConstructionComponent>(restored).Node, Is.EqualTo(constructionNode));
                    Assert.That(e.System<ConstructionSystem>().GetCurrentNode(restored), Is.Not.Null);
                    Assert.That(e.GetComponent<StaticPriceComponent>(restored).Price, Is.EqualTo(700001));
                }
                if (item.Prototype == "CrateGenericSteel")
                {
                    var crateContents = e.GetComponent<EntityStorageComponent>(restored).Contents.ContainedEntities;
                    Assert.That(crateContents.Select(uid => e.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID),
                        Is.EquivalentTo(RetainedMigrationItems.Append("ToolboxMechanical")),
                        "Retained helmets, law boards and books must be delivered with their crate.");
                    var toolbox = crateContents.Single(uid => e.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID == "ToolboxMechanical");
                    var contents = e.GetComponent<StorageComponent>(toolbox).Container.ContainedEntities;
                    Assert.That(contents.Select(uid => e.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID),
                        Is.EquivalentTo(new[] { "GrenadeFlashBang", "SpaceMedipen", "WeaponPistolMk58" }),
                        "An active prototype must survive map migration inside a stored container.");
                    var timer = contents.Single(uid => e.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID == "GrenadeFlashBang");
                    Assert.That(e.GetComponent<ActiveTimerTriggerComponent>(timer).TimeRemaining, Is.EqualTo(123.5f).Within(.3));
                    var pistol = contents.Single(uid => e.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID == "WeaponPistolMk58");
                    var nestedGun = e.GetComponent<GunComponent>(pistol);
                    Assert.That(nestedGun.FireRateModified, Is.EqualTo(nestedGun.FireRate), "Nested guns also need their runtime modifiers restored.");
                    Assert.That(nestedGun.ProjectileSpeedModified, Is.EqualTo(nestedGun.ProjectileSpeed));
                }
                if (item.Prototype == "MechRipley")
                {
                    Assert.That(e.GetComponent<MechComponent>(restored).PilotSlot.ContainedEntity, Is.Null);
                    Assert.That(e.GetComponent<MechComponent>(restored).Integrity.Float(), Is.EqualTo(123));
                }
            });
        }
        Assert.That((await db.GetPersonalStorageAsync(scope, run, first.UserId.UserId)).Catalog, Is.Empty);
        await PoolManager.WaitUntil(server, async () =>
        {
            var incident = await db.ReadCrashRecovery(scope, run);
            return retrieved.All(id => incident.Assets.Any(a => a.Identity == id &&
                (insurance ? a.Location == RecoveryLocation.Loose : !a.Insured)));
        }, 1800);
        if (!insurance)
            await server.WaitAssertion(() =>
            {
                Assert.That(recovery.CapturedCount, Is.Zero, "Warehouse-only mode must not checkpoint worn equipment.");
                Assert.That(recovery.CanDeliverCompensation(firstBody), Is.False);
            });
        await recovery.CloseNormally(); await recovery.StopWorker();

    }
}
