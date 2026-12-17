using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Content.Server.Database;
using Content.Server.Research.Disk;
using Content.Server.GameTicking;
using Content.Server.Mind;
using Content.Server._DeepLagoon.CrashRecovery;
using Content.Shared._DeepLagoon.Apartments;
using Content.Shared.Storage;
using Content.Server.Storage.Components;
using Content.Shared.Clothing.Components;
using Content.Shared.Clothing.EntitySystems;
using Content.Shared.Inventory;
using Content.Shared.Implants.Components;
using Content.Server._DeepLagoon.Modsuits;
using Robust.Shared.Console;
using Robust.Server.Console;
using Robust.Shared.Containers;
using Content.Shared.GameTicking;
using Robust.Shared.Asynchronous;
using Robust.Shared.GameObjects;
using Moq;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class CrashRecoveryStartupIntegrationTests : PersonalStorageServerTest
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [TestCase(false)]
    [TestCase(true)]
    public async Task CrashItemsGiveSkipsExistingItemsAndRechecksBeforeDelivery(bool allExist)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var map = await pair.CreateTestMap();
        var server = pair.Server;
        var recovery = server.EntMan.System<CrashRecoverySystem>();
        var ticker = server.EntMan.System<GameTicker>();
        var type = typeof(CrashRecoverySystem);
        var scope = "test" + Guid.NewGuid().ToString("N");
        var player = pair.Player!;
        var user = player.UserId.UserId;
        const int profile = 123;
        var disk = new RecoveryAsset(Guid.NewGuid(), 1, user, profile, 0, "ResearchDisk", RecoveryLocation.Carried, null, [], "", "research", 2_631_230);
        var bag = new RecoveryAsset(Guid.NewGuid(), 1, user, profile, 1, "ClothingBackpack", RecoveryLocation.Carried, null, [], "uid: 1\ncomponents: []\n");
        var child = new RecoveryAsset(Guid.NewGuid(), 1, user, profile, 2, "Pen", RecoveryLocation.Carried, bag.Identity, ["storagebase"], "uid: 2\ncomponents: []\n");
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(RecoveryCVars.Scope, scope);
            server.CfgMan.SetCVar(RecoveryCVars.Enabled, true);
        });
        await PoolManager.WaitUntil(server, () => recovery.Ready, 1800);
        await server.WaitAssertion(() =>
        {
            var em = server.EntMan;
            var body = em.SpawnEntity("MobHumanDummy", map.GridCoords);
            var minds = em.System<MindSystem>();
            minds.TransferTo(minds.GetOrCreateMind(player.UserId).Owner, body);
            recovery.RegisterBody(body, user, profile);
            var boot = new RecoveryBoot([new(new(Guid.NewGuid(), "crashed", DateTime.UtcNow, 236), [disk, bag, child], [])]);
            type.GetMethod("StartIncidentPreparation", Private)!.Invoke(recovery, [boot]);
            type.GetField("_incidentsPrepared", Private)!.SetValue(recovery, false);
        });
        await PoolManager.WaitUntil(server, () => recovery.Ready, 1800);

        var db = new Mock<IServerDbManager>();
        var claims = new System.Collections.Generic.List<ManualRecoveryRequest>();
        db.Setup(m => m.IssuedRecoveryProfiles(scope, 236, user)).ReturnsAsync(Array.Empty<int>());
        db.Setup(m => m.ExistingRecoveryAssets(scope, recovery.RunIdentity, It.IsAny<Guid[]>()))
            .ReturnsAsync(allExist ? new[] { disk.Identity, bag.Identity, child.Identity } : new[] { disk.Identity });
        db.Setup(m => m.ClaimManualRecovery(scope, It.IsAny<Guid>(), recovery.RunIdentity, user, profile, 240, profile,
                It.IsAny<ManualRecoveryRequest>()))
            .Returns((string _, Guid _, Guid _, Guid _, int _, int _, int _, ManualRecoveryRequest request) =>
            {
                claims.Add(request);
                return claims.Count == 1
                    ? Task.FromException<RecoveryClaim>(new ManualRecoveryConflictException([bag.Identity]))
                    : Task.FromResult(new RecoveryClaim(0, request.Assets));
            });
        var shell = new Mock<IConsoleShell>();
        var database = type.GetField("_db", Private)!;
        var originalDatabase = database.GetValue(recovery);
        var runLevel = typeof(GameTicker).GetField("_runLevel", Private)!;
        var round = typeof(SharedGameTicker).GetProperty(nameof(GameTicker.RoundId))!;
        var originalRound = ticker.RoundId;
        try
        {
            await server.WaitAssertion(() =>
            {
                runLevel.SetValue(ticker, GameRunLevel.InRound);
                round.SetValue(ticker, 240);
                database.SetValue(recovery, db.Object);
                var console = server.ResolveDependency<IServerConsoleHost>();
                console.AvailableCommands["crashitems"].Execute(shell.Object, "", ["give", "236", player.Name, "123"]);
            });
            await PoolManager.WaitUntil(server, () => shell.Invocations.Any(call =>
                call.Arguments.Count > 0 && call.Arguments[0] is string value &&
                value.Contains(allExist ? "остаётся доступной" : "Выдано за №236")), 1800);
            await server.WaitAssertion(() =>
            {
                var crates = server.EntMan.EntityQuery<RecoveryEscrowComponent, EntityStorageComponent>(includePaused: true)
                    .Where(e => e.Item1.User == user).Select(e => e.Item2).ToArray();
                if (allExist)
                {
                    Assert.That(claims, Is.Empty);
                    Assert.That(crates, Is.Empty);
                    shell.Verify(s => s.WriteError(It.Is<string>(v => v.Contains("записей: 3"))), Times.Once);
                    return;
                }
                Assert.That(claims, Has.Count.EqualTo(2));
                Assert.That(claims[0].Assets.Select(a => a.Identity), Is.EquivalentTo(new[] { bag.Identity, child.Identity }));
                Assert.That(claims[1].Assets.Single().Identity, Is.EqualTo(child.Identity));
                var delivered = crates.Single().Contents.ContainedEntities.Single();
                Assert.That(server.EntMan.GetComponent<RecoveryIdentityComponent>(delivered).Identity, Is.EqualTo(child.Identity));
                Assert.That(server.EntMan.EntityQuery<RecoveryIdentityComponent>(includePaused: true)
                    .Where(c => c.Identity == disk.Identity || c.Identity == bag.Identity || c.Identity == child.Identity)
                    .Select(c => c.Identity), Is.EqualTo(new[] { child.Identity }));
                shell.Verify(s => s.WriteLine(It.Is<string>(v => v.Contains("пропущено уже существующих записей: 2"))), Times.Once);
            });
        }
        finally
        {
            await server.WaitAssertion(() =>
            {
                database.SetValue(recovery, originalDatabase);
                runLevel.SetValue(ticker, GameRunLevel.PreRoundLobby);
                round.SetValue(ticker, originalRound);
            });
        }
        await recovery.CloseNormally();
        await recovery.StopWorker();
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ManualCrateRebuildsMissingModAndRetractsAnOrphanedHelmetWithoutDuplicatingParts()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true, Connected = false });
        var map = await pair.CreateTestMap();
        var server = pair.Server;
        var em = server.EntMan;
        var recovery = em.System<CrashRecoverySystem>();
        var user = Guid.NewGuid();
        var control = Guid.NewGuid();
        var helmet = Guid.NewGuid();
        var suit = Guid.NewGuid();
        var head = Guid.NewGuid();
        var data = new[]
        {
            new RecoveryAsset(control, 1, user, 123, 1, "ClothingModsuitHeadOfSecurityPowerCell", RecoveryLocation.Destroyed, null, [], ""),
            new RecoveryAsset(helmet, 1, user, 123, 2, "ClothingModsuitHelmetHeadOfSecurity", RecoveryLocation.Carried, null, ["head"],
                $"uid: 2\nmapInit: true\ncomponents:\n- type: AttachedClothing\n  attachedUid: !recovery-ref {control:N}\n"),
            new RecoveryAsset(suit, 1, user, 123, 3, "ClothingOuterHardsuitNfsdSheriff", RecoveryLocation.Carried, null, ["outerClothing"],
                $"uid: 3\nmapInit: true\ncomponents:\n- type: ToggleableClothing\n  clothingUids:\n    recovery-ref:{Guid.NewGuid():N}: head\n"),
            new RecoveryAsset(head, 1, user, 123, 4, "ClothingHeadHelmetHardsuitNfsdSheriff", RecoveryLocation.Carried, null, ["head"],
                $"uid: 4\nmapInit: true\ncomponents:\n- type: AttachedClothing\n  attachedUid: !recovery-ref {suit:N}\n"),
            new RecoveryAsset(Guid.NewGuid(), 1, user, 123, 6, "SadTromboneImplant", RecoveryLocation.Carried, null, ["implant"],
                "uid: 6\nmapInit: true\ncomponents: []\n"),
            new RecoveryAsset(Guid.NewGuid(), 1, user, 123, 5, "ResearchDisk", RecoveryLocation.Carried, null, [], "", "research", 7654),
        };
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(RecoveryCVars.Scope, "test" + Guid.NewGuid().ToString("N"));
            server.CfgMan.SetCVar(RecoveryCVars.Enabled, true);
        });
        await PoolManager.WaitUntil(server, () => recovery.Ready, 1800);
        await server.WaitAssertion(() =>
        {
            var body = em.SpawnEntity("MobHumanDummy", map.GridCoords);
            var boot = new RecoveryBoot([new(new(Guid.NewGuid(), "crashed", DateTime.UtcNow, 241), data, [])]);
            var type = typeof(CrashRecoverySystem);
            type.GetMethod("StartIncidentPreparation", Private)!.Invoke(recovery, new object[] { boot });
            type.GetField("_incidentsPrepared", Private)!.SetValue(recovery, false);
            recovery.RegisterBody(body, user, 123);
        });
        await PoolManager.WaitUntil(server, () => recovery.Ready, 1800);
        await server.WaitAssertion(() =>
        {
            var type = typeof(CrashRecoverySystem);
            var sources = (IList) type.GetField("_manualSources", Private)!.GetValue(recovery)!;
            Assert.That(sources.Count, Is.EqualTo(1));
            Assert.That(((IList) type.GetField("_bundles", Private)!.GetValue(recovery)!).Count, Is.Zero);
            Assert.That(em.EntityQuery<RecoveryIdentityComponent>(includePaused: true).Any(x => x.Identity == helmet), Is.False);
            var bundle = sources[0]!;
            var fields = bundle.GetType();
            fields.GetField("Assets")!.SetValue(bundle, RecoveryArchive.Unpack((byte[]) fields.GetField("Packed")!.GetValue(bundle)!));
            var body = em.SpawnEntity("MobHumanDummy", map.GridCoords);
            fields.GetField("Body")!.SetValue(bundle, body);
            var issue = fields.GetField("Manual")!;
            issue.SetValue(bundle, Activator.CreateInstance(issue.FieldType, Mock.Of<IConsoleShell>(), "console", false));
            var workType = type.GetNestedType("RestoreWork", BindingFlags.NonPublic)!;
            var work = Activator.CreateInstance(workType, bundle)!;
            var steps = (IEnumerable) type.GetMethod("PrepareBundle", Private)!.Invoke(recovery, new[] { work })!;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            foreach (var _ in steps)
            {
                if (watch.Elapsed > TimeSpan.FromSeconds(30)) Assert.Fail("Timed out preparing manual crate");
                System.Threading.Thread.Yield();
            }
            var queue = type.GetField("_deliveries", Private)!.GetValue(recovery)!;
            queue.GetType().GetMethod("Clear")!.Invoke(queue, null);
            var crate = (EntityUid) fields.GetField("Crate")!.GetValue(bundle)!;
            var contents = em.GetComponent<EntityStorageComponent>(crate).Contents;
            Assert.That(contents.ContainedEntities, Has.Count.EqualTo(4), "Two complete suits, a packed implant and a disk.");
            var tool = contents.ContainedEntities.Single(em.HasComponent<ImplanterComponent>);
            Assert.That(em.GetComponent<ImplanterComponent>(tool).CurrentMode, Is.EqualTo(ImplanterToggleMode.Inject));
            var implant = em.System<SharedContainerSystem>().GetContainer(tool, ImplanterComponent.ImplanterSlotId).ContainedEntities.Single();
            Assert.That(em.GetComponent<SubdermalImplantComponent>(implant).ImplantedEntity, Is.Null);
            var disk = contents.ContainedEntities.Single(em.HasComponent<ResearchDiskComponent>);
            Assert.That(em.GetComponent<ResearchDiskComponent>(disk).Points, Is.EqualTo(7654));
            foreach (var root in contents.ContainedEntities.Where(em.HasComponent<ToggleableClothingComponent>).ToArray())
            {
                var toggle = em.System<ToggleableClothingSystem>();
                var mod = em.HasComponent<ModControlComponent>(root);
                var parts = toggle.GetAttachedClothingsList(root)!;
                Assert.That(parts, Has.Count.EqualTo(mod ? 4 : 3));
                Assert.That(toggle.GetAttachedToggleStatus(root), Is.EqualTo(ToggleableClothingAttachedStatus.NoneToggled));
                var original = parts.Single(p => em.GetComponent<RecoveryIdentityComponent>(p).Identity == (mod ? helmet : head));
                if (mod)
                {
                    Assert.That(em.GetComponent<ModControlComponent>(root).Modules.Count, Is.Zero);
                    Assert.That(em.System<SharedContainerSystem>().GetContainer(root, ModControlComponent.CoreSlot).Count, Is.EqualTo(1));
                    Assert.That(em.System<SharedContainerSystem>().GetContainer(root, "cell_slot").Count, Is.EqualTo(1));
                }
                Assert.That(em.System<SharedContainerSystem>().Remove(root, contents, force: true), Is.True);
                Assert.That(em.System<InventorySystem>().TryEquip(body, root, mod ? "back" : "outerClothing", force: true), Is.True);
                var clothing = em.GetComponent<ToggleableClothingComponent>(root);
                Assert.That(toggle.SetPartDeployed(body, (root, clothing), original, true), Is.True);
                Assert.That(toggle.SetPartDeployed(body, (root, clothing), original, false), Is.True);
            }
        });
        await recovery.CloseNormally();
        await recovery.StopWorker();
        await pair.CleanReturnAsync();
    }

    [TestCase("startup", false)]
    [TestCase("post-round", true)]
    [TestCase("immediate-restart", true)]
    public Task OnlyActualRoundCompletionCancelsOutstandingCompensation(string lifecycle, bool completed)
        => AssertRoundCompletion(lifecycle, completed, insurance: true);

    [Test]
    public Task WarehouseJournalClosesAtNormalRoundCompletionWithInsuranceDisabled()
        => AssertRoundCompletion("post-round", completed: true, insurance: false);

    private async Task AssertRoundCompletion(string lifecycle, bool completed, bool insurance)
    {
        var (server, _) = await StartStorageServer();
        var scope = "test" + Guid.NewGuid().ToString("N");
        var recovery = server.EntMan.System<CrashRecoverySystem>();
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(RecoveryCVars.Scope, scope);
            server.CfgMan.SetCVar(RecoveryCVars.Enabled, insurance);
        });
        await PoolManager.WaitUntil(server, () => recovery.Ready, 600);
        var run = recovery.RunIdentity;
        await server.WaitAssertion(() =>
        {
            var e = server.EntMan;
            if (lifecycle != "startup")
                e.EventBus.RaiseEvent(EventSource.Local, new GameRunLevelChangedEvent(GameRunLevel.PreRoundLobby, GameRunLevel.InRound));
            if (lifecycle == "post-round")
                e.EventBus.RaiseEvent(EventSource.Local, new GameRunLevelChangedEvent(GameRunLevel.InRound, GameRunLevel.PostRound));
            if (lifecycle == "immediate-restart")
                e.EventBus.RaiseEvent(EventSource.Local, new GameRunLevelChangedEvent(GameRunLevel.InRound, GameRunLevel.PreRoundLobby));
            e.EventBus.RaiseEvent(EventSource.Local, new RoundRestartCleanupEvent());
            var tasks = server.ResolveDependency<ITaskManager>();
            tasks.BlockWaitOnTask(recovery.CloseNormally());
            var read = server.ResolveDependency<IServerDbManager>().ReadCrashRecovery(scope, run);
            tasks.BlockWaitOnTask(read);
            var incident = read.GetAwaiter().GetResult();
            Assert.That(incident.Run.State, Is.EqualTo("closed"));
            Assert.That(incident.Run.RoundCompleted, Is.EqualTo(completed));
        });
        await recovery.StopWorker();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RoundCompletionSurvivesAPendingStopOrFailedClose(bool failedClose)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true, Connected = false });
        var scope = "test" + Guid.NewGuid().ToString("N");
        var recovery = pair.Server.EntMan.System<CrashRecoverySystem>();
        await pair.Server.WaitAssertion(() =>
        {
            pair.Server.CfgMan.SetCVar(RecoveryCVars.Scope, scope);
            pair.Server.CfgMan.SetCVar(RecoveryCVars.Enabled, true);
        });
        await PoolManager.WaitUntil(pair.Server, () => recovery.Ready, 600);
        await pair.Server.WaitAssertion(() =>
        {
            var database = typeof(CrashRecoverySystem).GetField("_db", Private)!;
            var original = (IServerDbManager) database.GetValue(recovery)!;
            var pending = new TaskCompletionSource();
            var calls = new System.Collections.Generic.List<bool>();
            var mock = new Mock<IServerDbManager>();
            mock.Setup(db => db.CloseCrashRecovery(scope, recovery.RunIdentity, It.IsAny<bool>()))
                .Returns((string _, Guid _, bool endRound) =>
                {
                    calls.Add(endRound);
                    return calls.Count > 1 ? Task.CompletedTask : failedClose
                        ? Task.FromException(new InvalidOperationException("temporary database failure")) : pending.Task;
                });
            database.SetValue(recovery, mock.Object);
            var tasks = pair.Server.ResolveDependency<ITaskManager>();
            try
            {
                if (failedClose)
                {
                    Assert.ThrowsAsync<InvalidOperationException>(() => recovery.CloseNormally(endRound: true));
                    tasks.BlockWaitOnTask(recovery.CloseNormally());
                    Assert.That(calls, Is.EqualTo(new[] { true, true }));
                }
                else
                {
                    _ = recovery.CloseNormally();
                    var completion = recovery.CloseNormally(endRound: true);
                    Assert.That(completion.IsCompleted, Is.False);
                    pending.SetResult();
                    tasks.BlockWaitOnTask(completion);
                    Assert.That(calls, Is.EqualTo(new[] { false, true }));
                }
            }
            finally
            {
                database.SetValue(recovery, original);
                tasks.BlockWaitOnTask(original.CloseCrashRecovery(scope, recovery.RunIdentity, endRound: true));
            }
        });
        await recovery.StopWorker();
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task OfflineOwnersMultipleRootsPrepareIncrementallyWithoutConsumingTheIncident()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true, Connected = false });
        CrashRecoverySystem recovery = default!;
        var user = Guid.NewGuid(); var run = Guid.NewGuid();
        var bag = Guid.NewGuid(); var disk = Guid.NewGuid(); var loose = Guid.NewGuid(); var fallback = Guid.NewGuid();
        var generic = Guid.NewGuid(); var detachedOrgan = Guid.NewGuid();
        var assets = new[]
        {
            new RecoveryAsset(bag, 1, user, 123, 1, "ClothingBackpack", RecoveryLocation.Carried, null, [],
                "uid: 1\ncomponents:\n- type: ContainerContainer\n  containers:\n    storagebase: !type:Container\n      ents: [2]\n"),
            new RecoveryAsset(disk, 1, user, 123, 2, "ResearchDisk", RecoveryLocation.Carried, bag, ["storagebase"],
                "uid: 2\ncomponents:\n- type: ResearchDisk\n  points: 47382\n"),
            new RecoveryAsset(loose, 1, user, 123, 3, "Pen", RecoveryLocation.Carried, null, [], "uid: 3\ncomponents: []\n"),
            new RecoveryAsset(fallback, 1, user, 123, 4, "SignalTrigger", RecoveryLocation.Carried, null, [], ""),
            new RecoveryAsset(generic, 1, user, 123, 5, "", RecoveryLocation.Carried, null, [], "uid: 5\ncomponents:\n- type: Item\n"),
            new RecoveryAsset(detachedOrgan, 1, user, 123, 6, "OrganSpaceAnimalHeart", RecoveryLocation.Carried, null, [],
                "uid: 6\nmapInit: true\ncomponents:\n- type: Organ\n  body: invalid\n  originalBody: invalid\n- type: Metabolizer\n  nextUpdate: 0.9526364\n"),
        };
        await pair.Server.WaitAssertion(() =>
        {
            pair.Server.CfgMan.SetCVar(RecoveryCVars.Scope, "test" + Guid.NewGuid().ToString("N"));
            pair.Server.CfgMan.SetCVar(RecoveryCVars.Enabled, true);
            recovery = pair.Server.EntMan.System<CrashRecoverySystem>();
        });
        await PoolManager.WaitUntil(pair.Server, () => recovery.Ready, 600);
        await pair.Server.WaitAssertion(() =>
        {
            var prepared = (Array) typeof(CrashRecoverySystem).GetMethod("BuildIncidentBundles", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, new object[] { new RecoveryBoot([new(new(run, "crashed", DateTime.UtcNow), assets, [])]), new System.Collections.Generic.HashSet<Guid>() })!;
            var bundles = (IList) typeof(CrashRecoverySystem).GetField("_bundles", Private)!.GetValue(recovery)!;
            var queue = typeof(CrashRecoverySystem).GetField("_restore", Private)!.GetValue(recovery)!;
            foreach (var bundle in prepared)
            {
                bundles.Add(bundle);
                queue.GetType().GetMethod("Enqueue")!.Invoke(queue, new[] { bundle });
            }
            Assert.That(recovery.Ready, Is.False);
        });
        await PoolManager.WaitUntil(pair.Server, () => recovery.Ready, 1800);
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var restored = e.EntityQuery<RecoveryIdentityComponent>(includePaused: true).Where(identity => assets.Any(asset => asset.Identity == identity.Identity))
                .ToDictionary(identity => identity.Identity, identity => identity.Owner);
            Assert.That(restored.Keys, Is.EquivalentTo(assets.Select(asset => asset.Identity)));
            Assert.That(e.GetComponent<ResearchDiskComponent>(restored[disk]).Points, Is.EqualTo(47382));
            Assert.That(e.GetComponent<StorageComponent>(restored[bag]).Container.ContainedEntities, Does.Contain(restored[disk]));
            Assert.That(e.GetComponent<TransformComponent>(restored[bag]).ParentUid,
                Is.EqualTo(e.GetComponent<TransformComponent>(restored[loose]).ParentUid));
            Assert.That(e.GetComponent<MetaDataComponent>(restored[loose]).EntityPaused, Is.True);
            var bundles = (IList) typeof(CrashRecoverySystem).GetField("_bundles", Private)!.GetValue(recovery)!;
            Assert.That(bundles[0]!.GetType().GetField("Claim")!.GetValue(bundles[0]), Is.Null,
                "Preparing an offline owner's inventory must never acknowledge its entitlement.");
            // A crash between a virtual-storage debit and publication must preserve nested contents too.
            var bridge = recovery.CaptureExternalDelivery(user, 123, new[] { restored[bag], restored[disk] })!;
            Assert.That(recovery.TryLoadRecoveryEntities(bridge.Assets, out var reloaded), Is.True);
            var restoredBag = reloaded!.Entities.Single(uid => e.HasComponent<StorageComponent>(uid));
            var nested = e.GetComponent<StorageComponent>(restoredBag).Container.ContainedEntities;
            Assert.That(nested, Has.Count.EqualTo(1));
            Assert.That(e.GetComponent<ResearchDiskComponent>(nested.Single()).Points, Is.EqualTo(47382));
        });
        await recovery.CloseNormally(); await recovery.StopWorker();
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ApartmentAndElevatorHoldCompensationBeforeTheDurableClaim()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true, Connected = false });
        var map = await pair.CreateTestMap();
        var startupRecovery = pair.Server.EntMan.System<CrashRecoverySystem>();
        await pair.Server.WaitAssertion(() =>
        {
            pair.Server.CfgMan.SetCVar(RecoveryCVars.Scope, "test" + Guid.NewGuid().ToString("N"));
            pair.Server.CfgMan.SetCVar(RecoveryCVars.Enabled, true);
        });
        await PoolManager.WaitUntil(pair.Server, () => startupRecovery.Ready, 3600);
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var recovery = e.System<CrashRecoverySystem>();
            var body = e.SpawnEntity("MobHumanDummy", map.GridCoords);
            var user = Guid.NewGuid();
            var prepared = (Array) typeof(CrashRecoverySystem).GetMethod("BuildIncidentBundles", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, new object[] { new RecoveryBoot([new(new(Guid.NewGuid(), "crashed", DateTime.UtcNow),
                    [new(Guid.NewGuid(), 1, user, 123, 1, "Pen", RecoveryLocation.Carried, null, [], "uid: 1\ncomponents: []\n")], [])]),
                    new System.Collections.Generic.HashSet<Guid>() })!;
            var bundle = prepared.GetValue(0)!;
            bundle.GetType().GetField("Body")!.SetValue(bundle, body);
            var queue = typeof(CrashRecoverySystem).GetField("_deliveries", Private)!.GetValue(recovery)!;
            queue.GetType().GetMethod("Enqueue")!.Invoke(queue, new[] { bundle });
            var process = typeof(CrashRecoverySystem).GetMethod("ProcessDelivery", Private)!;
            var database = typeof(CrashRecoverySystem).GetField("_db", Private)!;
            var original = database.GetValue(recovery);
            var calls = 0;
            var mock = new Mock<IServerDbManager>();
            mock.Setup(db => db.ClaimCrashRecovery(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Guid>(),
                    It.IsAny<int>(), It.IsAny<Guid[]>(), It.IsAny<Guid[]>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<Guid[]>(), It.IsAny<bool>()))
                .Returns(() => { calls++; return Task.FromResult(new RecoveryClaim(0, [])); });
            database.SetValue(recovery, mock.Object);
            try
            {
            e.EnsureComponent<ApartmentResidentComponent>(body);
            process.Invoke(recovery, null);
            Assert.That(calls, Is.Zero, "Apartment gear replacement must happen before any durable claim.");
            e.RemoveComponent<ApartmentResidentComponent>(body);
            e.EnsureComponent<ApartmentTripPendingComponent>(body);
            process.Invoke(recovery, null);
            Assert.That(calls, Is.Zero, "Transit has not finished restoring the apartment escrow yet.");
            e.RemoveComponent<ApartmentTripPendingComponent>(body);
            e.EnsureComponent<Content.Server._DeepLagoon.Apartments.ApartmentHubComponent>(map.Grid.Owner);
            process.Invoke(recovery, null);
            Assert.That(calls, Is.Zero, "Leaving the apartment for its hub must not publish the saved gear yet.");
            e.RemoveComponent<Content.Server._DeepLagoon.Apartments.ApartmentHubComponent>(map.Grid.Owner);
            process.Invoke(recovery, null);
            Assert.That(calls, Is.EqualTo(1));
            }
            finally
            {
                database.SetValue(recovery, original);
                queue.GetType().GetMethod("Clear")!.Invoke(queue, null);
            }
        });
        await startupRecovery.CloseNormally();
        await startupRecovery.StopWorker();
        await pair.CleanReturnAsync();
    }
}
