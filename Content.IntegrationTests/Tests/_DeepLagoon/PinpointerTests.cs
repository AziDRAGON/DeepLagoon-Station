using System.Linq;
using Content.Server._DeepLagoon.Shipyard;
using Content.Server.Body.Systems;
using Content.Server.Pinpointer;
using Content.Server.Store.Systems;
using Content.Shared.Beeper.Components;
using Content.Shared.Body.Part;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Content.Shared.Inventory;
using Content.Shared.Item.ItemToggle;
using Content.Shared.Pinpointer;
using Content.Shared.Sticky.Components;
using Content.Shared.Sticky.Systems;
using Content.Shared.Storage.EntitySystems;
using Content.Shared.Store.Components;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class PinpointerTests
{
    [Test]
    public async Task ManualLinkSurvivesConcealmentAndSurgery()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false });
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;

        await pair.Server.WaitAssertion(() =>
        {
            var user = entities.SpawnEntity("MobHuman", map.GridCoords);
            var patient = entities.SpawnEntity("MobHuman", map.GridCoords);
            var pointer = entities.SpawnEntity("PinpointerUniversalDebug", map.GridCoords);
            var pack = entities.SpawnEntity("ClothingBackpack", map.GridCoords);
            var tool = entities.SpawnEntity("Screwdriver", map.GridCoords);
            var pinpointers = entities.System<PinpointerSystem>();
            var appearance = entities.System<SharedAppearanceSystem>();
            var inventory = entities.System<InventorySystem>();
            var hands = entities.System<SharedHandsSystem>();
            var storage = entities.System<SharedStorageSystem>();
            var body = entities.System<BodySystem>();
            var head = body.GetBodyChildrenOfType(patient, BodyPartType.Head).Single().Id;
            var brain = body.GetPartOrgans(head).Single(organ => organ.Component.SlotId == "brain").Id;

            Assert.That(body.RemoveOrgan(brain), Is.True);
            Assert.That(hands.TryPickup(user, pointer, checkActionBlocker: false), Is.True);
            entities.EventBus.RaiseLocalEvent(pointer, new AfterInteractEvent(user, pointer, brain, map.GridCoords, true));
            entities.EventBus.RaiseLocalEvent(pointer, new ActivateInWorldEvent(user, pointer, true));
            AssertTracking(brain, true);
            Assert.That(body.InsertOrgan(head, brain, "brain"), Is.True);
            AssertTracking(brain, false);
            Assert.That(body.RemoveOrgan(brain), Is.True);
            AssertTracking(brain, true);
            Assert.That(body.InsertOrgan(head, brain, "brain"), Is.True);
            Assert.That(hands.TryDrop(user, pointer, checkActionBlocker: false), Is.True);

            Assert.That(inventory.TryEquip(user, pack, "back", force: true), Is.True);
            pinpointers.SetTarget(pointer, pack, manuallyLinked: true);
            AssertTracking(pack, true);

            pinpointers.SetTarget(pointer, tool, manuallyLinked: true);
            Assert.That(hands.TryPickup(user, tool, checkActionBlocker: false), Is.True);
            AssertTracking(tool, true);
            Assert.That(hands.TryDrop(user, tool, checkActionBlocker: false), Is.True);
            Assert.That(inventory.TryEquip(user, tool, "pocket1", force: true), Is.True);
            AssertTracking(tool, false);
            Assert.That(inventory.TryUnequip(user, "pocket1", force: true), Is.True);
            AssertTracking(tool, true);
            Assert.That(storage.Insert(pack, tool, out _, playSound: false), Is.True);
            AssertTracking(tool, false);

            void AssertTracking(EntityUid target, bool visible)
            {
                pinpointers.Update(0);
                var component = entities.GetComponent<PinpointerComponent>(pointer);
                Assert.That(component.Target, Is.EqualTo(target));
                Assert.That(component.HasTarget, Is.EqualTo(visible));
                Assert.That(pinpointers.HasManualLink(target), Is.True);
                Assert.That(appearance.TryGetData<Distance>(pointer, PinpointerVisuals.TargetDistance, out var distance), Is.True);
                Assert.That(distance, Is.EqualTo(component.DistanceToTarget));
            }
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task AttachedJammerBlocksBothEndsOfAnAutomaticLink()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false });
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;

        await pair.Server.WaitAssertion(() =>
        {
            var user = entities.SpawnEntity("MobHuman", At(0));
            var pointer = entities.SpawnEntity("PinpointerNuclear", At(20));
            var disk = entities.SpawnEntity("NukeDisk", At(0));
            var pack = entities.SpawnEntity("ClothingBackpack", At(0));
            var jammer = entities.SpawnEntity("OverwatchJammer", At(0));
            var pinpointers = entities.System<PinpointerSystem>();
            var transform = entities.System<SharedTransformSystem>();
            var sticky = entities.System<StickySystem>();
            var stickyComponent = entities.GetComponent<StickyComponent>(jammer);
            var tracking = entities.GetComponent<PinpointerComponent>(pointer);

            Assert.That(entities.System<SharedStorageSystem>().Insert(pack, disk, out _, playSound: false), Is.True);
            entities.EventBus.RaiseLocalEvent(pointer, new ActivateInWorldEvent(user, pointer, true));
            AssertTracking(true);

            sticky.StickToEntity((jammer, stickyComponent), user, user);
            Assert.That(stickyComponent.StuckTo, Is.EqualTo(user));
            AssertTracking(false);

            transform.SetCoordinates(pack, At(20));
            transform.SetCoordinates(pointer, At(6));
            AssertTracking(false);
            transform.SetCoordinates(pointer, At(6.125f));
            AssertTracking(true);

            transform.SetCoordinates(pointer, At(0));
            AssertTracking(false);
            sticky.UnstickFromEntity((jammer, stickyComponent), user);
            AssertTracking(true);

            void AssertTracking(bool visible)
            {
                pinpointers.Update(0);
                Assert.That(tracking.Target, Is.EqualTo(disk));
                Assert.That(tracking.HasTarget, Is.EqualTo(visible));
                Assert.That(pinpointers.HasManualLink(disk), Is.False);
            }
        });

        await pair.CleanReturnAsync();
        EntityCoordinates At(float x) => new(map.MapUid, x, 0);
    }

    [Test]
    public async Task DetectorUsesNearestActiveSignalAndKeepsManualScanIndependent()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false });
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;
        EntityUid detector = default;
        EntityUid pointer = default;
        EntityUid nearPointer = default;
        EntityUid nearTarget = default;
        EntityUid farTarget = default;
        EntityUid jammer = default;
        EntityUid user = default;

        await pair.Server.WaitAssertion(() =>
        {
            detector = entities.SpawnEntity("PinpointerDetector", At(0));
            pointer = entities.SpawnEntity("PinpointerUniversal", At(20));
            nearPointer = entities.SpawnEntity("PinpointerUniversal", At(20));
            farTarget = entities.SpawnEntity("Screwdriver", At(5));
            nearTarget = entities.SpawnEntity("Wrench", At(2));
            jammer = entities.SpawnEntity("OverwatchJammer", At(6));
            user = entities.SpawnEntity("MobHuman", At(6));

            var pinpointers = entities.System<PinpointerSystem>();
            pinpointers.SetTarget(pointer, farTarget, manuallyLinked: true);
            pinpointers.SetTarget(nearPointer, nearTarget, manuallyLinked: true);
            pinpointers.TogglePinpointer(pointer);
            Assert.That(entities.System<ItemToggleSystem>().TryActivate(detector), Is.True);
        });

        await WaitForScan();
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(Beeper().IsMuted, Is.False);
            Assert.That(Beeper().Interval, Is.EqualTo(TimeSpan.FromSeconds(1.5)));
            entities.System<PinpointerSystem>().TogglePinpointer(nearPointer);
        });

        await WaitForScan();
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(Beeper().IsMuted, Is.False);
            Assert.That(Beeper().Interval, Is.EqualTo(TimeSpan.FromSeconds(0.75)));
            entities.System<StickySystem>().StickToEntity((jammer, entities.GetComponent<StickyComponent>(jammer)), user, user);
        });

        await WaitForScan();
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(Beeper().IsMuted, Is.True);
            var pinpointers = entities.System<PinpointerSystem>();
            var scan = new AfterInteractEvent(user, detector, farTarget, At(5), true);
            entities.EventBus.RaiseLocalEvent(detector, scan);
            Assert.That(scan.Handled, Is.True);
            Assert.That(pinpointers.HasManualLink(farTarget), Is.True);
            pinpointers.TogglePinpointer(pointer);
            Assert.That(pinpointers.HasManualLink(farTarget), Is.True);
            pinpointers.SetTarget(pointer, nearTarget, manuallyLinked: true);
            Assert.That(pinpointers.HasManualLink(farTarget), Is.False);
        });

        await pair.CleanReturnAsync();
        EntityCoordinates At(float x) => new(map.MapUid, x, 0);
        BeeperComponent Beeper() => entities.GetComponent<BeeperComponent>(detector);
        Task WaitForScan() => pair.Server.WaitRunTicks(pair.Server.Timing.TickRate / 2);
    }

    [TestCase("VendingMachineUndergroundRequisitions", "UplinkUndergroundPinpointerDetector", "Telecrystal", 5)]
    [TestCase("VendingMachinePDVUplink", "UplinkPDVPinpointerDetector", "Doubloon", 2)]
    [TestCase("VendingMachineTSFMCUplink", "UplinkTSFPinpointerDetector", "FederationMilitaryCredit", 2)]
    public async Task DetectorIsInTheTargetStoreCatalog(string prototype, string listingId, string currency, int price)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false });
        var map = await pair.CreateTestMap();
        var entities = pair.Server.EntMan;

        await pair.Server.WaitAssertion(() =>
        {
            var vend = entities.SpawnEntity(prototype, map.GridCoords);
            var store = entities.GetComponent<StoreComponent>(vend);
            if (prototype == "VendingMachineUndergroundRequisitions")
            {
                store.FullListingsCatalog.RemoveWhere(listing => listing.ID == listingId);
                entities.RemoveComponent<UndergroundRequisitionsComponent>(vend);
                entities.AddComponent<UndergroundRequisitionsComponent>(vend);
            }

            var detector = entities.System<StoreSystem>().GetAvailableListings(vend, vend, store)
                .Single(item => item.ProductEntity?.Id == "PinpointerDetector");
            Assert.That(detector.ID, Is.EqualTo(listingId));
            Assert.That(detector.OriginalCost[currency].Int(), Is.EqualTo(price));
        });

        await pair.CleanReturnAsync();
    }
}
