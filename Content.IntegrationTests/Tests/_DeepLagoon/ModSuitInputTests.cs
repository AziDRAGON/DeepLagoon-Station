using System;
using System.Linq;
using System.Reflection;
using Content.Client.Actions;
using Content.Client.Gameplay;
using Content.Client.Inventory;
using Content.Client.UserInterface.Systems.Actions.Controls;
using Content.Client.UserInterface.Systems.Actions;
using Content.Server._DeepLagoon.Modsuits;
using Content.Shared.Actions;
using Content.Shared.Damage;
using Content.Shared.Input;
using Content.Shared.Inventory;
using Content.Shared.Storage;
using Content.Shared._DeepLagoon.Modsuits;
using Content.Shared._Mono.PersonalShield;
using Robust.Client.Input;
using Robust.Client.State;
using Robust.Client.UserInterface;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Input;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class ModSuitInputTests
{
    [Test]
    public async Task ShieldChargesAbsorbsAndBreaks()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        EntityUid user = default, suit = default, module = default;
        await pair.Server.WaitAssertion(() =>
        {
            user = em.SpawnEntity("MobHuman", map.GridCoords);
            suit = em.SpawnEntity("ClothingModsuitStandartPowerCell", map.GridCoords);
            module = em.SpawnEntity("ModModuleEnergyShield", map.GridCoords);
            var modules = em.GetComponent<ModControlComponent>(suit).Modules;
            Assert.That(em.System<SharedContainerSystem>().Insert(module, modules), Is.True);
            Assert.That(em.System<InventorySystem>().TryEquip(user, suit, "back", force: true), Is.True);
            ModSuitControlTests.QuickEquip(em, suit, user);
        });
        await pair.RunSeconds(ModSuitControlTests.FullCycleWait);
        await pair.Server.WaitAssertion(Toggle);
        await pair.RunSeconds(3.2f);
        await pair.Server.WaitAssertion(() =>
        {
            var shield = em.GetComponent<PersonalShieldComponent>(suit);
            Assert.That(shield.IsUp, Is.True);
            var damage = em.System<DamageableSystem>();
            damage.TryChangeDamage(user, new DamageSpecifier { DamageDict = { ["Heat"] = 5 } });
            Assert.That(shield.Runtime.Charge, Is.EqualTo(30).Within(0.1));
            damage.TryChangeDamage(user, new DamageSpecifier { DamageDict = { ["Heat"] = 50 } });
            Assert.That(shield.IsUp, Is.False);
            Toggle();
            Assert.That(em.GetComponent<ModModuleComponent>(module).Active, Is.False);
        });
        await pair.RunSeconds(23);
        await pair.Server.WaitAssertion(() =>
        {
            Toggle();
            Assert.That(em.HasComponent<PersonalShieldComponent>(suit), Is.False);
        });
        await pair.RunSeconds(3);
        await pair.Server.WaitAssertion(Toggle);
        await pair.RunSeconds(3.2f);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.GetComponent<PersonalShieldComponent>(suit).IsUp, Is.True);
            Toggle();
            Assert.That(em.HasComponent<PersonalShieldComponent>(suit), Is.False);
        });
        await pair.CleanReturnAsync();

        void Toggle() => em.EventBus.RaiseLocalEvent(suit,
            new ModUiMessage(ModOperation.ToggleModule, em.GetNetEntity(module)) { Actor = user, UiKey = ModUiKey.Key });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task WornModuleOpensFromHotkeyAndSlot(bool keyboard)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Destructive = true });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var ce = pair.Client.EntMan;
        EntityUid user = default, bag = default;
        await pair.Server.WaitAssertion(() =>
        {
            user = em.SpawnEntity("MobHuman", map.GridCoords);
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), user);
            var suit = em.SpawnEntity("ClothingModsuitMining", map.GridCoords);
            Assert.That(em.System<InventorySystem>().TryEquip(user, suit, "back", force: true), Is.True);
            bag = em.GetComponent<ModControlComponent>(suit).Modules.ContainedEntities.Single(uid =>
                em.GetComponent<ModModuleComponent>(uid).Family == "storage");
        });
        await pair.RunTicksSync(16);
        await pair.Client.WaitAssertion(() =>
        {
            var inv = ce.System<ClientInventorySystem>();
            Assert.That(inv.TryGetSlotEntity(pair.Client.PlayerMan.LocalEntity!.Value, "back", out var back), Is.True);
            Assert.That(inv.HasSlotStorage(back), Is.True);
        });
        foreach (var open in new[] { true, false })
        {
            await pair.Client.WaitPost(() =>
            {
                if (keyboard)
                    OpenBackpack();
                else
                    ce.System<ClientInventorySystem>().UIInventoryStorageActivate("back");
            });
            await pair.RunTicksSync(12);
            await pair.Server.WaitAssertion(() => Assert.That(em.System<SharedUserInterfaceSystem>()
                .IsUiOpen(bag, StorageComponent.StorageUiKey.Key, user), Is.EqualTo(open)));
        }
        await pair.CleanReturnAsync();

        void OpenBackpack()
        {
            var key = ContentKeyFunctions.OpenBackpack;
            var input = pair.Client.ResolveDependency<IInputManager>();
            var id = input.NetworkBindMap.KeyFunctionID(key);
            var timing = pair.Client.ResolveDependency<IGameTiming>();
            var player = pair.Client.PlayerMan.LocalEntity!.Value;
            foreach (var state in new[] { BoundKeyState.Down, BoundKeyState.Up })
            {
                var message = new ClientFullInputCmdMessage(timing.CurTick, timing.TickFraction, id)
                {
                    State = state,
                    Coordinates = ce.GetComponent<TransformComponent>(player).Coordinates,
                    Uid = player,
                };
                ce.System<Robust.Client.GameObjects.InputSystem>().HandleInputCommand(pair.Client.Session, key, message);
            }
        }
    }

    [Test]
    public async Task PinFromOpenPanelAddsButtonToLiveBar()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Destructive = true });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var ce = pair.Client.EntMan;
        var controller = pair.Client.ResolveDependency<IUserInterfaceManager>().GetUIController<ActionUIController>();
        EntityUid user = default, suit = default, bag = default;
        NetEntity netSuit = default, netBag = default, pin = default;
        await pair.Server.WaitAssertion(() =>
        {
            user = em.SpawnEntity("MobHuman", map.GridCoords);
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), user);
            suit = em.SpawnEntity("ClothingModsuitStandartPowerCell", map.GridCoords);
            Assert.That(em.System<InventorySystem>().TryEquip(user, suit, "back", force: true), Is.True);
            bag = em.GetComponent<ModControlComponent>(suit).Modules.ContainedEntities.Single(uid =>
                em.GetComponent<ModModuleComponent>(uid).Family == "storage");
            netSuit = em.GetNetEntity(suit);
            netBag = em.GetNetEntity(bag);
        });
        await pair.RunTicksSync(16);
        await pair.Client.WaitPost(() => pair.Client.ResolveDependency<IStateManager>().RequestStateChange<GameplayState>());
        await pair.RunTicksSync(5);
        await pair.Server.WaitAssertion(() =>
            Assert.That(em.System<SharedUserInterfaceSystem>().TryOpenUi(suit, ModUiKey.Key, user), Is.True));
        await pair.RunTicksSync(10);
        await pair.Client.WaitPost(() => ce.System<SharedUserInterfaceSystem>().ClientSendUiMessage(
            ce.GetEntity(netSuit), ModUiKey.Key, new ModUiMessage(ModOperation.PinModule, netBag)));
        await pair.RunTicksSync(12);
        await pair.Server.WaitAssertion(() =>
        {
            var action = em.GetComponent<ModModuleComponent>(bag).PinnedAction;
            Assert.That(action, Is.Not.Null);
            pin = em.GetNetEntity(action!.Value);
        });
        await pair.Client.WaitAssertion(() =>
        {
            var bar = (ActionButtonContainer) typeof(ActionUIController)
                .GetField("_container", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(controller)!;
            var id = ce.GetEntity(pin);
            Assert.That(bar.GetButtons().Count(b => b.ActionId == id), Is.EqualTo(1));

            // Simulate a client missing the slot while the action is still granted.
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(ActionUIController).GetMethod("OnActionRemoved", flags)!.Invoke(controller, new object[] { id });
            typeof(ActionUIController).GetMethod("OnActionsUpdated", flags)!.Invoke(controller, null);
            Assert.That(bar.GetButtons().Count(b => b.ActionId == id), Is.EqualTo(1));
        });

        foreach (var open in new[] { true, false })
        {
            await pair.Client.WaitPost(() =>
            {
                var id = ce.GetEntity(pin);
                ce.System<ActionsSystem>().TriggerAction(id, ce.GetComponent<InstantActionComponent>(id));
            });
            await pair.RunTicksSync(12);
            await pair.Server.WaitAssertion(() => Assert.That(em.System<SharedUserInterfaceSystem>()
                .IsUiOpen(bag, StorageComponent.StorageUiKey.Key, user), Is.EqualTo(open)));
        }

        await pair.Server.WaitPost(() => em.System<SharedActionsSystem>().RemoveAction(em.GetEntity(pin)));
        await pair.RunSeconds(0.55f);
        await pair.Client.WaitAssertion(() =>
        {
            var ui = ce.System<SharedUserInterfaceSystem>();
            Assert.That(ui.TryGetUiState<ModUiState>(ce.GetEntity(netSuit), ModUiKey.Key, out var state), Is.True);
            Assert.That(state!.Modules.Single(entry => entry.Id == netBag).Pinned, Is.False);
            ui.ClientSendUiMessage(ce.GetEntity(netSuit), ModUiKey.Key, new ModUiMessage(ModOperation.PinModule, netBag));
        });
        await pair.RunTicksSync(12);
        await pair.Server.WaitAssertion(() =>
        {
            var action = em.GetComponent<ModModuleComponent>(bag).PinnedAction!.Value;
            Assert.That(em.GetComponent<InstantActionComponent>(action).AttachedEntity, Is.EqualTo(user));
        });
        await pair.CleanReturnAsync();
    }
}
