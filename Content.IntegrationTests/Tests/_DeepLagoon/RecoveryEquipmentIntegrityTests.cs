using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.CrashRecovery;
using Content.Server._DeepLagoon.Modsuits;
using Content.Server.Hands.Systems;
using Content.Server.Database;
using Content.Shared.Actions;
using Content.Shared.Body.Components;
using Content.Shared.Body.Part;
using Content.Shared.Body.Systems;
using Content.Shared.Clothing.Components;
using Content.Shared.Hands.Components;
using Content.Shared.Inventory;
using Content.Shared._Goobstation.Clothing.Components;
using Robust.Shared.Containers;
using Robust.Shared.EntitySerialization;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.GameObjects;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class RecoveryEquipmentIntegrityTests
{
    [Test]
    public async Task ReplacingCyberneticArmKeepsDisplacedAnatomyAndRegistersTheExistingCyberneticHand()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false, InLobby = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var body = em.SpawnEntity("MobHuman", map.GridCoords);
            var bodies = em.System<SharedBodySystem>();
            var oldArm = bodies.GetBodyChildren(body).Single(p => p.Component.PartType == BodyPartType.Arm && p.Component.Symmetry == BodyPartSymmetry.Left).Id;
            var oldHand = bodies.GetBodyChildren(body).Single(p => p.Component.PartType == BodyPartType.Hand && p.Component.Symmetry == BodyPartSymmetry.Left).Id;
            var arm = em.SpawnEntity("JawsOfLifeLeftArm", map.GridCoords);
            var hand = em.SpawnEntity("LeftHandCybernetic", map.GridCoords);
            var generated = em.GetComponent<Content.Shared._Shitmed.BodyEffects.Subsystems.GenerateChildPartComponent>(arm);
            generated.Active = true; generated.ChildPart = hand;
            Assert.That(bodies.AttachPart(arm, "left hand", hand), Is.True);
            var asset = new RecoveryAsset(Guid.NewGuid(), 1, Guid.NewGuid(), 123, 1, "JawsOfLifeLeftArm", RecoveryLocation.Carried, null,
                ["body_root_part", "body_part_slot_left arm"], "uid: 1\ncomponents: []\n");
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            pair.Server.CfgMan.SetCVar(RecoveryCVars.Enabled, true);
            var recovery = em.System<CrashRecoverySystem>();
            var bundles = (Array) typeof(CrashRecoverySystem).GetMethod("BuildIncidentBundles", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, new object[] { new RecoveryBoot([new(new(Guid.NewGuid(), "crashed", DateTime.UtcNow), [asset], [])]), new HashSet<Guid>() })!;
            var bundle = bundles.GetValue(0)!;
            void Set(string name, object value) => bundle.GetType().GetField(name)!.SetValue(bundle, value);
            Set("Body", body); Set("DestinationProfile", 123); Set("Prepared", true);
            Set("DeliveryInitialized", true);
            Set("Claim", Task.FromResult(new RecoveryClaim(0, [asset])));
            Set("Acknowledgement", new TaskCompletionSource().Task);
            Set("Entities", new Dictionary<Guid, EntityUid> { [asset.Identity] = arm });
            Set("Roots", new Queue<RecoveryAsset>([asset]));
            var queue = typeof(CrashRecoverySystem).GetField("_deliveries", flags)!.GetValue(recovery)!;
            queue.GetType().GetMethod("Enqueue")!.Invoke(queue, [bundle]);
            typeof(CrashRecoverySystem).GetMethod("ProcessDelivery", flags)!.Invoke(recovery, null);
            Assert.That(em.GetComponent<BodyPartComponent>(arm).Body, Is.EqualTo(body));
            Assert.That(em.GetComponent<BodyPartComponent>(hand).Body, Is.EqualTo(body));
            Assert.That(em.GetComponent<HandsComponent>(body).Count, Is.EqualTo(2));
            foreach (var old in new[] { oldArm, oldHand })
            {
                Assert.That(em.EntityExists(old), Is.True);
                Assert.That(em.IsQueuedForDeletion(old), Is.False);
                Assert.That(em.GetComponent<BodyPartComponent>(old).Body, Is.Null);
                Assert.That(em.HasComponent<RecoveryPreservedAnatomyComponent>(old), Is.True);
                Assert.That(em.System<SharedContainerSystem>().TryGetContainingContainer(old, out var saved), Is.True);
                Assert.That(em.HasComponent<RecoveryEscrowComponent>(saved!.Owner), Is.True);
            }
            var pen = em.SpawnEntity("Pen", map.GridCoords);
            Assert.That(em.System<HandsSystem>().TryPickupAnyHand(body, pen, checkActionBlocker: false), Is.True);
            Assert.That(recovery.RepairRecoveredHands(body), Is.Zero);
            queue.GetType().GetMethod("Clear")!.Invoke(queue, null);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ExistingAnatomyRestoresMissingHandsAndCanHoldItemsWithoutDuplicatingSlots()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false, InLobby = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var body = em.SpawnEntity("MobHuman", map.GridCoords);
            var parts = em.System<SharedBodySystem>().GetBodyChildren(body).Select(p => p.Id).ToHashSet();
            em.RemoveComponent<HandsComponent>(body);
            var recovery = em.System<CrashRecoverySystem>();
            Assert.That(recovery.RepairRecoveredHands(body), Is.EqualTo(2));
            var hands = em.GetComponent<HandsComponent>(body);
            var pen = em.SpawnEntity("Pen", map.GridCoords);
            var disk = em.SpawnEntity("ResearchDisk", map.GridCoords);
            var system = em.System<HandsSystem>();
            Assert.That(system.TryPickupAnyHand(body, pen, checkActionBlocker: false), Is.True);
            Assert.That(system.TryPickupAnyHand(body, disk, checkActionBlocker: false), Is.True);
            Assert.That(recovery.RepairRecoveredHands(body), Is.Zero);
            Assert.That(hands.Hands.Values.Select(h => h.HeldEntity), Is.EquivalentTo(new EntityUid?[] { pen, disk }));
            Assert.That(em.System<SharedBodySystem>().GetBodyChildren(body).Select(p => p.Id), Is.EquivalentTo(parts));
        });
        await pair.CleanReturnAsync();
    }

    [TestCase("ClothingOuterHardsuitAshen", "outerClothing")]
    [TestCase("ClothingModsuitHeadOfSecurity", "back")]
    public async Task SavedDeployedHelmetRetainsItsControllerPartsModulesAndRuntimeActions(string prototype, string slot)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false, InLobby = true });
        var map = await pair.CreateTestMap();
        CrashRecoverySystem recovery = default!;
        await pair.Server.WaitAssertion(() =>
        {
            pair.Server.CfgMan.SetCVar(RecoveryCVars.Scope, "test" + Guid.NewGuid().ToString("N"));
            pair.Server.CfgMan.SetCVar(RecoveryCVars.Enabled, true);
            recovery = pair.Server.EntMan.System<CrashRecoverySystem>();
        });
        await PoolManager.WaitUntil(pair.Server, () => recovery.Ready, 600);
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var control = em.SpawnEntity(prototype, map.GridCoords);
            var clothing = em.GetComponent<ToggleableClothingComponent>(control);
            var originalParts = clothing.ClothingUids.Keys.ToArray();
            var modules = em.TryGetComponent<ModControlComponent>(control, out var mod) ? mod.Modules.Count : 0;
            var approved = new HashSet<EntityUid>();
            void Visit(EntityUid uid)
            {
                if (em.HasComponent<InstantActionComponent>(uid) || em.HasComponent<EntityTargetActionComponent>(uid) ||
                    em.HasComponent<WorldTargetActionComponent>(uid) || em.HasComponent<EntityWorldTargetActionComponent>(uid)) return;
                approved.Add(uid);
                var children = em.GetComponent<TransformComponent>(uid).ChildEnumerator;
                while (children.MoveNext(out var child)) Visit(child);
            }
            Visit(control);
            var wearer = em.SpawnEntity("MobHuman", map.GridCoords);
            var inventory = em.System<InventorySystem>();
            Assert.That(inventory.TryEquip(wearer, control, slot, force: true), Is.True);
            var helmet = clothing.ClothingUids.Single(p => p.Value == "head").Key;
            Assert.That(inventory.TryEquip(wearer, helmet, "head", force: true), Is.True);
            Assert.That(em.GetComponent<TransformComponent>(helmet).ParentUid, Is.EqualTo(wearer));
            var saved = recovery.CaptureExternalDelivery(Guid.NewGuid(), 123, approved)!;
            Assert.That(recovery.TryLoadRecoveryEntities(saved.Assets, out var result), Is.True);
            var restored = result!.Entities.Single(uid => em.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID == prototype);
            var linked = em.GetComponent<ToggleableClothingComponent>(restored);
            Assert.That(linked.ClothingUids.Count, Is.EqualTo(originalParts.Length));
            foreach (var part in linked.ClothingUids.Keys)
            {
                Assert.That(em.EntityExists(part), Is.True);
                Assert.That(em.GetComponent<AttachedClothingComponent>(part).AttachedUid, Is.EqualTo(restored));
            }
            if (linked.Action != null)
                Assert.That(em.HasComponent<InstantActionComponent>(linked.ActionEntity!.Value), Is.True);
            if (em.TryGetComponent<SealableClothingControlComponent>(restored, out var seal))
            {
                if (seal.SealAction != null) Assert.That(em.EntityExists(seal.SealActionEntity), Is.True);
                Assert.That(em.GetComponent<ModControlComponent>(restored).Modules.Count, Is.EqualTo(modules));
                foreach (var module in em.GetComponent<ModControlComponent>(restored).Modules.ContainedEntities)
                    Assert.That(em.GetComponent<ModModuleComponent>(module).Host, Is.EqualTo(restored));
                var newWearer = em.SpawnEntity("MobHuman", map.GridCoords);
                Assert.That(inventory.TryEquip(newWearer, restored, slot, force: true), Is.True);
                var restoredMod = em.GetComponent<ModControlComponent>(restored);
                Assert.That(em.EntityExists(restoredMod.DeployAction), Is.True);
                Assert.That(em.EntityExists(restoredMod.ActivateAction), Is.True);
                Assert.That(em.EntityExists(restoredMod.QuickEquipAction), Is.True);
                var button = em.GetComponent<InstantActionComponent>(restoredMod.QuickEquipAction!.Value);
                Assert.That(button.EntityIcon, Is.EqualTo(restored));
                Assert.That(button.Toggled, Is.False);
            }
            var count = result.Entities.Count;
            recovery.RepairRecoveredEquipment(restored);
            Assert.That(linked.ClothingUids.Count, Is.EqualTo(originalParts.Length));
            Assert.That(result.Entities.Count, Is.EqualTo(count));
            Assert.That(linked.ClothingUids.Keys.Intersect(originalParts), Is.Empty);
        });
        await recovery.CloseNormally(); await recovery.StopWorker();
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task OriginalApartmentSnapshotsLoadWithoutDroppingFurnitureOrTouchingTheExport()
    {
        var path = Environment.GetEnvironmentVariable("DL_RECOVERY_APARTMENT_EXPORT");
        if (string.IsNullOrEmpty(path)) Assert.Ignore("Set DL_RECOVERY_APARTMENT_EXPORT to the read-only original snapshot export.");
        var bytes = File.ReadAllBytes(path!);
        using var gzip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
        using var document = JsonDocument.Parse(gzip);
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false, InLobby = true });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var loader = em.System<MapLoaderSystem>();
            foreach (var saved in document.RootElement.GetProperty("apartment_snapshots").EnumerateArray())
            {
                using var data = JsonDocument.Parse(saved.GetProperty("data").GetString()!);
                using var reader = new StringReader(data.RootElement.GetProperty("Grid").GetString()!);
                Assert.That(loader.TryLoadGrid(map.MapId, reader, "original apartment integrity audit", out var grid,
                    new DeserializationOptions { StoreYamlUids = true, LogInvalidEntities = false }), Is.True, saved.GetProperty("template").GetString());
                Assert.That(grid, Is.Not.Null);
            }
        });
        Assert.That(File.ReadAllBytes(path!), Is.EqualTo(bytes));
        await pair.CleanReturnAsync();
    }
}
