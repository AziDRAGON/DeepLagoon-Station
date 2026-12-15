using System;
using System.Linq;
using System.Numerics;
using Content.Server._DeepLagoon.Construction;
using Content.Server._DeepLagoon.Mining;
using Content.Server._Goobstation.PairedExtendable.Systems;
using Content.Server.Storage.Components;
using Content.Shared._Crescent.Hardpoints;
using Content.Shared._Goobstation.MantisBlades;
using Content.Shared.Access.Components;
using Content.Shared.Access.Systems;
using Content.Shared.Body.Part;
using Content.Shared.Body.Systems;
using Content.Shared.Emp;
using Content.Shared.DoAfter;
using Content.Shared.Hands.Components;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Content.Shared.Prototypes;
using Content.Shared.RCD;
using Content.Shared.RCD.Components;
using Content.Shared.RCD.Systems;
using Content.Shared.Verbs;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Localization;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class FeedbackInteractionTests
{
    [Test]
    public async Task MmcConsoleAcceptsMieyoAndIndustrialAltClickOpensHatchInsteadOfMagnet()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var console = e.SpawnEntity("ComputerCargoBountyMMC", map.GridCoords);
            var normal = e.SpawnEntity("ComputerCargoBounty", map.GridCoords);
            var access = e.System<AccessReaderSystem>();
            Assert.That(access.IsAllowed(["Mieyo"], [], console, e.GetComponent<AccessReaderComponent>(console)), Is.True);
            Assert.That(access.IsAllowed(["Mieyo"], [], normal, e.GetComponent<AccessReaderComponent>(normal)), Is.False);
            Assert.That(access.IsAllowed([], [], console, e.GetComponent<AccessReaderComponent>(console)), Is.False);
            e.DeleteEntity(console);
            e.DeleteEntity(normal);
            var actor = e.SpawnEntity("MobHuman", map.GridCoords.Offset(-Vector2.UnitX));
            foreach (var prototype in new[] { "IndustrialFurnaceEconomy", "PrecisionAssemblerEconomy" })
            {
                var machine = e.SpawnEntity(prototype, map.GridCoords);
                var storage = e.GetComponent<EntityStorageComponent>(machine);
                var verbs = e.System<SharedVerbSystem>();
                var alternate = verbs.GetLocalVerbs(machine, actor, typeof(AlternativeVerb), force: true).ToArray();
                Assert.That(alternate.Count(v => v.Text == Loc.GetString(storage.Open ? "industrial-machine-close" : "industrial-machine-open")), Is.EqualTo(1));
                Assert.That(alternate.Any(v => v.Text == Loc.GetString("magnet-pickup-component-enable-verb") || v.Text == Loc.GetString("magnet-pickup-component-disable-verb")), Is.False);
                Assert.That(e.HasComponent<MaterialStorageMagnetPickupComponent>(machine), Is.False);
                var actions = verbs.GetLocalVerbs(machine, actor, typeof(InteractionVerb), force: true);
                Assert.That(actions.Any(v => v.Text == Loc.GetString("magnet-pickup-component-enable-verb") ||
                    v.Text == Loc.GetString("magnet-pickup-component-disable-verb")), Is.False);
                var before = storage.Open;
                alternate.Single(v => v.Text == Loc.GetString(before ? "industrial-machine-close" : "industrial-machine-open")).Act!();
                Assert.That(storage.Open, Is.EqualTo(!before));
                e.DeleteEntity(machine);
            }
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task OnlyOreProcessorsInheritLatheMagnets()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        await pair.Server.WaitAssertion(() =>
        {
            var prototypes = pair.Server.ResolveDependency<IPrototypeManager>();
            var factory = pair.Server.ResolveDependency<IComponentFactory>();
            var magneticLathes = prototypes.EnumeratePrototypes<EntityPrototype>()
                .Where(proto => !proto.Abstract && proto.HasComponent<MaterialStorageMagnetPickupComponent>(factory))
                .Where(proto => prototypes.EnumerateAllParents<EntityPrototype>(proto.ID).Any(parent => parent.id == "BaseLathe"))
                .Select(proto => proto.ID);

            Assert.That(magneticLathes, Is.EquivalentTo(new[] { "OreProcessor", "OreProcessorIndustrial" }));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task WallDevicesDetachWithTheirWallButFloorMountedVariantsStayAnchored()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var map = await pair.CreateTestMap();
        foreach (var prototype in new[] { "SignalButton", "SignalSwitch", "FireAlarm", "APCBasic" })
        {
            EntityUid device = default;
            await pair.Server.WaitAssertion(() =>
            {
                var e = pair.Server.EntMan;
                var transform = e.System<SharedTransformSystem>();
                var attachment = e.System<WallAttachmentSystem>();
                var wall = e.SpawnEntity("WallSolid", map.GridCoords);
                device = e.SpawnEntity(prototype, map.GridCoords);
                transform.AnchorEntity(device);
                attachment.Update(0);
                Assert.That(e.GetComponent<WallAttachmentComponent>(device).Support, Is.EqualTo(wall), prototype);
                Assert.That(e.HasComponent<Content.Shared.RCD.Components.RCDDeconstructableComponent>(device), Is.True);
                e.DeleteEntity(wall);
                Assert.That(e.EntityExists(device), Is.True);
                Assert.That(e.GetComponent<TransformComponent>(device).Anchored, Is.False, prototype);
                Assert.That(e.GetComponent<WallAttachmentComponent>(device).RequireWall, Is.False, prototype);
            });
            await pair.RunTicksSync(3);
            await pair.Server.WaitAssertion(() =>
            {
                var e = pair.Server.EntMan;
                var completed = new Content.Shared._DeepLagoon.Construction.WallAttachmentToolDoAfterEvent(true);
                completed.DoAfter = new Content.Shared.DoAfter.DoAfter(0, new DoAfterArgs(e, device, TimeSpan.Zero, completed, device), TimeSpan.Zero);
                e.EventBus.RaiseLocalEvent(device, completed);
                Assert.That(completed.Handled, Is.True, prototype);
                e.System<WallAttachmentSystem>().Update(0);
                Assert.That(e.GetComponent<TransformComponent>(device).Anchored, Is.True, $"{prototype}: floor-mounted devices must allow reattachment without a wall.");
                e.DeleteEntity(device);
            });
        }
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task DrillSiteDrillsCannotBeRemovedButOtherDrillsAreUnaffected()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var drill = e.SpawnEntity("StationLaserDrill", map.GridCoords);
            var user = e.SpawnEntity("MobHuman", map.GridCoords.Offset(-Vector2.UnitX));
            var tool = e.SpawnEntity("Wrench", map.GridCoords);
            var ordinary = new Content.Shared.Construction.Components.UnanchorAttemptEvent(user, tool);
            e.EventBus.RaiseLocalEvent(drill, ordinary);
            Assert.That(ordinary.Cancelled, Is.False);
            Assert.That(e.HasComponent<Content.Shared._Mono.NoDeconstruct.NoDeconstructComponent>(drill), Is.False);
            e.AddComponent<DrillSiteEquipmentProtectionComponent>(map.Grid.Owner);
            e.System<DrillSiteEquipmentSystem>().Update(0);
            var protectedAttempt = new Content.Shared.Construction.Components.UnanchorAttemptEvent(user, tool);
            e.EventBus.RaiseLocalEvent(drill, protectedAttempt);
            Assert.That(protectedAttempt.Cancelled, Is.True);
            Assert.That(e.HasComponent<Content.Shared._Mono.NoDeconstruct.NoDeconstructComponent>(drill), Is.True);
            Assert.That(e.HasComponent<Content.Server.Destructible.DestructibleComponent>(drill), Is.True);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task RcdCanRemoveEmptyMountButCannotRemoveAnOccupiedMount()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var map = await pair.CreateTestMap();
        EntityUid mount = default, actor = default, rcd = default, occupied = default;
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            actor = e.SpawnEntity("MobHuman", map.GridCoords);
            mount = e.SpawnEntity("HardpointBallisticSuperlight", map.GridCoords);
            rcd = e.SpawnEntity("RCD", map.GridCoords);
            Assert.That(e.System<SharedHandsSystem>().TryPickupAnyHand(actor, rcd), Is.True);
            e.EventBus.RaiseLocalEvent(rcd, new RCDSystemMessage("Deconstruct"));
            occupied = e.SpawnEntity("SheetSteel1", map.GridCoords);
            e.GetComponent<HardpointComponent>(mount).anchoring = occupied;
            var attempt = new AfterInteractEvent(actor, rcd, mount, map.GridCoords, true);
            e.EventBus.RaiseLocalEvent(rcd, attempt);
        });
        await pair.RunTicksSync(240);
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            Assert.That(e.EntityExists(mount), Is.True);
            e.GetComponent<HardpointComponent>(mount).anchoring = null;
            e.EventBus.RaiseLocalEvent(rcd, new AfterInteractEvent(actor, rcd, mount, map.GridCoords, true));
        });
        await pair.RunTicksSync(240);
        await pair.Server.WaitAssertion(() => Assert.That(pair.Server.EntMan.EntityExists(mount), Is.False));
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task TwoImplantsShareOneActionAndUseOnlyTheEmptyActiveHandWithEmpAndRemovalChecks()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        var map = await pair.CreateTestMap();
        EntityUid actor = default, left = default, right = default;
        await pair.Server.WaitPost(() =>
        {
            var e = pair.Server.EntMan;
            actor = e.SpawnEntity("MobHuman", map.GridCoords);
            var arms = e.System<SharedBodySystem>().GetBodyChildrenOfType(actor, BodyPartType.Arm).ToArray();
            left = arms.Single(p => p.Component.Symmetry == BodyPartSymmetry.Left).Id;
            right = arms.Single(p => p.Component.Symmetry == BodyPartSymmetry.Right).Id;
            e.AddComponent<MantisBladeArmComponent>(left);
            e.AddComponent<MantisBladeArmComponent>(right);
        });
        await pair.RunTicksSync(3);
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var control = e.GetComponent<MantisBladeControlsComponent>(actor);
            Assert.That(e.EntityExists(control.Action), Is.True);
            Assert.That(e.GetComponent<MantisBladeArmComponent>(left).ActionUid, Is.Null);
            Assert.That(e.GetComponent<MantisBladeArmComponent>(right).ActionUid, Is.Null);
            var hands = e.GetComponent<HandsComponent>(actor);
            var hand = hands.Hands.Values.Single(h => h.Location == HandLocation.Left);
            e.System<SharedHandsSystem>().TrySetActiveHand(actor, hand.Name);
            Assert.That(e.System<SharedHandsSystem>().TryUseItemInHand(actor), Is.True);
            Assert.That(hand.HeldEntity, Is.EqualTo(e.GetComponent<MantisBladeArmComponent>(left).BladeUid));
            Assert.That(hand.HeldEntity, Is.Not.Null);
            Assert.That(e.GetComponent<MantisBladeArmComponent>(right).BladeUid, Is.Null);
        });
        await pair.RunTicksSync(75);
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var action = new ToggleActiveMantisBladeEvent();
            e.EventBus.RaiseLocalEvent(actor, action);
            Assert.That(action.Handled, Is.True);
            Assert.That(e.GetComponent<HandsComponent>(actor).ActiveHandEntity, Is.Null);
        });
        await pair.RunTicksSync(75);
        await pair.Server.WaitAssertion(() =>
        {
            var e = pair.Server.EntMan;
            var hands = e.GetComponent<HandsComponent>(actor);
            e.System<SharedHandsSystem>().TrySetActiveHand(actor, hands.Hands.Values.Single(h => h.Location == HandLocation.Right).Name);
            var wrench = e.SpawnEntity("Wrench", map.GridCoords);
            Assert.That(e.System<SharedHandsSystem>().TryPickupAnyHand(actor, wrench), Is.True);
            var action = new ToggleActiveMantisBladeEvent(); e.EventBus.RaiseLocalEvent(actor, action);
            Assert.That(action.Handled, Is.False);
            Assert.That(hands.ActiveHandEntity, Is.EqualTo(wrench));
            e.DeleteEntity(wrench);
            e.EnsureComponent<EmpDisabledComponent>(right);
            Assert.That(e.System<SharedHandsSystem>().TryUseItemInHand(actor), Is.False);
            Assert.That(hands.ActiveHandEntity, Is.Null);
            e.RemoveComponent<MantisBladeArmComponent>(left);
            e.RemoveComponent<MantisBladeArmComponent>(right);
        });
        await pair.RunTicksSync(3);
        await pair.Server.WaitAssertion(() => Assert.That(pair.Server.EntMan.HasComponent<MantisBladeControlsComponent>(actor), Is.False));
        await pair.CleanReturnAsync();
    }
}
