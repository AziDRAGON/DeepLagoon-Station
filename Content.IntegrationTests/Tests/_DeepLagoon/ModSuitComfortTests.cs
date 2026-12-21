using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Content.Client.Actions;
using Content.Client.Gameplay;
using Content.Client.UserInterface.Systems.Actions;
using Content.Client.UserInterface.Systems.Actions.Controls;
using Content.Client._DeepLagoon.Modsuits;
using Content.Server._DeepLagoon.Modsuits;
using Content.Shared._DeepLagoon.Modsuits;
using Content.Shared._DeepLagoon.Radial;
using Content.Shared._Goobstation.Clothing.Components;
using Content.Shared.Access.Systems;
using Content.Shared.Actions;
using Content.Shared.Clothing.Components;
using Content.Shared.Damage.Systems;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Input;
using Content.Shared.Inventory;
using Content.Shared.Storage;
using Content.Shared.Wires;
using Robust.Client.Input;
using Robust.Client.State;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Configuration;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Input;
using Robust.Shared.Localization;
using Robust.Shared.Network;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class ModSuitComfortTests
{
    [Test]
    public async Task RoundLayoutPreservesOrdinaryActionsBeyondDigitsAndIgnoresOtherRounds()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Destructive = true });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var ce = pair.Client.EntMan;
        var controller = pair.Client.ResolveDependency<IUserInterfaceManager>().GetUIController<ActionUIController>();
        var config = pair.Client.ResolveDependency<IConfigurationManager>();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        EntityUid user = default;
        await pair.Server.WaitAssertion(() =>
        {
            user = em.SpawnAttachedTo("MobHuman", map.GridCoords);
            em.System<SharedGodmodeSystem>().EnableGodmode(user);
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), user);
            for (var i = 0; i < 12; i++)
                em.System<SharedActionsSystem>().AddAction(user, "ActionToggleInternals");
        });
        await pair.RunTicksSync(16);
        await pair.Client.WaitPost(() => pair.Client.ResolveDependency<IStateManager>().RequestStateChange<GameplayState>());
        await pair.RunTicksSync(5);
        await pair.Client.WaitAssertion(() =>
        {
            var bar = (ActionButtonContainer) typeof(ActionUIController).GetField("_container", flags)!.GetValue(controller)!;
            EntityUid?[] Order() => bar.GetButtons().Select(b => b.ActionId).ToArray();
            var original = Order();
            Assert.That(original.Length, Is.GreaterThanOrEqualTo(12));
            Assert.That(original[10], Is.Not.Null);
            Assert.That(original[11], Is.Not.Null);
            Assert.That(typeof(ActionUIController).GetMethod("TryMoveBarAction", flags)!
                .Invoke(controller, new object[] { original[10]!.Value, bar[11] }), Is.True);
            ce.System<ActionsSystem>().LinkAllActions();
            var swapped = original.ToArray();
            (swapped[10], swapped[11]) = (swapped[11], swapped[10]);
            Assert.That(Order(), Is.EqualTo(swapped));
            Assert.That(config.GetCVar(RoundHotbarCVars.Scope), Is.Not.Empty);
            config.SetCVar(RoundHotbarCVars.Scope, "previous-round");
            ce.System<ActionsSystem>().LinkAllActions();
            Assert.That(Order(), Is.EqualTo(original));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task PartsMenuAloneCanOpenAndCloseTheHelmetOverAHat()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Destructive = true });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var inventory = em.System<InventorySystem>();
        EntityUid user = default, suit = default, hat = default, helmet = default;
        NetEntity menu = default;
        await pair.Server.WaitAssertion(() =>
        {
            user = em.SpawnAttachedTo("MobHuman", map.GridCoords);
            em.System<SharedGodmodeSystem>().EnableGodmode(user);
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), user);
            hat = em.SpawnAttachedTo("ClothingHeadHatHardhatYellow", map.GridCoords);
            Assert.That(inventory.TryEquip(user, hat, "head", force: true), Is.True);
            suit = em.SpawnAttachedTo("ClothingModsuitStandard", map.GridCoords);
            Assert.That(inventory.TryEquip(user, suit, "back", force: true), Is.True);
            helmet = em.GetComponent<ToggleableClothingComponent>(suit).ClothingUids.Single(x => x.Value == "head").Key;
            menu = em.GetNetEntity(em.GetComponent<ModControlComponent>(suit).DeployAction!.Value);
        });
        await pair.RunTicksSync(12);
        await pair.Client.WaitAssertion(() =>
        {
            var client = pair.Client.EntMan;
            var actions = client.System<ActionsSystem>();
            var id = client.GetEntity(menu);
            var data = client.GetComponent<InstantActionComponent>(id);
            Assert.That(client.GetComponent<ModActionButtonComponent>(id).Alternate, Is.False);
            Assert.That(actions.GetClientActions().Any(a =>
                client.GetComponent<MetaDataComponent>(a.Id).EntityPrototype?.ID == "ActionModHelmet"), Is.False);
            actions.TriggerAction(id, data);
        });
        await pair.RunSeconds(0.5f);
        await pair.Server.WaitAssertion(() =>
        {
            var ui = em.System<SharedUserInterfaceSystem>();
            foreach (var expected in new[] { helmet, hat })
            {
                Assert.That(ui.IsUiOpen(suit, ModRadialKey.Key, user), Is.True);
                em.EventBus.RaiseLocalEvent(suit, new RadialSelection(em.GetNetEntity(helmet).Id)
                    { Actor = user, UiKey = ModRadialKey.Key });
                Assert.That(inventory.TryGetSlotEntity(user, "head", out var item), Is.True);
                Assert.That(item, Is.EqualTo(expected));
                foreach (var slot in new[] { "outerClothing", "gloves", "shoes" })
                    Assert.That(inventory.TryGetSlotEntity(user, slot, out _), Is.False, slot);
                Assert.That(em.GetComponent<SealableClothingControlComponent>(suit).IsCurrentlySealed, Is.False);
            }
            Assert.That(ui.IsUiOpen(suit, ModRadialKey.Key, user), Is.False);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ServiceHintsFollowTheActualContentsAndRespectAccess()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Destructive = true });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var inventory = em.System<InventorySystem>();
        var containers = em.System<SharedContainerSystem>();
        EntityUid user = default, suit = default, bag = default, fixedModule = default, pen = default, card = default;
        NetEntity netSuit = default, netBag = default, netPen = default, light = default, jet = default, shield = default;
        ModUiState unchanged = null!;
        await pair.Server.WaitAssertion(() =>
        {
            user = em.SpawnAttachedTo("MobHuman", map.GridCoords);
            em.System<SharedGodmodeSystem>().EnableGodmode(user);
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), user);
            suit = em.SpawnAttachedTo("BitrunSourceObjItemModControlPreEquippedElite", map.GridCoords);
            netSuit = em.GetNetEntity(suit);
            Assert.That(inventory.TryEquip(user, suit, "back", force: true), Is.True);
            var modules = em.GetComponent<ModControlComponent>(suit).Modules.ContainedEntities;
            EntityUid Find(string type) => modules.Single(uid =>
                em.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID == "BitrunSourceObjItemModModule" + type);
            bag = Find("StorageSyndicate");
            fixedModule = Find("Night");
            netBag = em.GetNetEntity(bag);
            light = em.GetNetEntity(Find("Flashlight"));
            jet = em.GetNetEntity(Find("JetpackAdvanced"));
            shield = em.GetNetEntity(Find("EmpShield"));
            var panel = em.GetComponent<WiresPanelComponent>(suit);
            card = em.SpawnAttachedTo("SyndicateIDCard", map.GridCoords);
            Assert.That(inventory.TryEquip(user, card, "id", force: true), Is.True);
            Assert.That(em.System<SharedWiresSystem>().TogglePanel(suit, panel, true, user), Is.True);
            pen = em.SpawnAttachedTo("Pen", map.GridCoords);
            netPen = em.GetNetEntity(pen);
            Assert.That(containers.Insert(pen, em.GetComponent<StorageComponent>(bag).Container), Is.True);
            em.EventBus.RaiseLocalEvent(suit, new OpenModControlEvent { Performer = user });
        });

        await pair.RunSeconds(0.55f);
        await pair.Client.WaitAssertion(() => CheckPanel(true));
        await pair.Server.WaitAssertion(() =>
        {
            // The elite kit pins the jetpack and jump jets on its first module update.
            unchanged = em.GetComponent<ModLinkComponent>(suit).LastState!;
            Assert.That(unchanged.Modules.Count(module => module.Pinned), Is.EqualTo(2));
        });
        await pair.RunSeconds(0.55f);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.GetComponent<ModLinkComponent>(suit).LastState, Is.SameAs(unchanged));
            Eject(fixedModule);
            Eject(bag);
            var pocket = em.GetComponent<StorageComponent>(bag).Container;
            Assert.That(em.GetComponent<ModControlComponent>(suit).Modules.Count, Is.EqualTo(12));
            Assert.That(pocket.ContainedEntities, Is.EquivalentTo(new[] { pen }));
            em.EventBus.RaiseLocalEvent(suit, new ModUiMessage(ModOperation.ToggleModule, netBag)
                { Actor = user, UiKey = ModUiKey.Key });
            Assert.That(em.System<SharedUserInterfaceSystem>().IsUiOpen(bag, StorageComponent.StorageUiKey.Key, user), Is.True);
        });
        await pair.RunTicksSync(16);
        await pair.Client.WaitAssertion(() => pair.Client.EntMan.RaisePredictiveEvent(
            new StorageInteractWithItemEvent(netPen, netBag)));
        await pair.RunSeconds(0.55f);
        await pair.Client.WaitAssertion(() => CheckPanel(false));
        await pair.Server.WaitAssertion(() =>
        {
            var modules = em.GetComponent<ModControlComponent>(suit).Modules;
            var hands = em.System<SharedHandsSystem>();
            Assert.That(hands.IsHolding(user, pen), Is.True);
            Assert.That(modules.Count, Is.EqualTo(12));
            Assert.That(inventory.TryUnequip(user, "id"), Is.True);
            Assert.That(em.System<AccessReaderSystem>().IsAllowed(user, suit), Is.False);
            Eject(bag);
            Assert.That(modules.Contains(bag), Is.True);
            Assert.That(inventory.TryEquip(user, card, "id", force: true), Is.True);
            Assert.That(em.System<AccessReaderSystem>().IsAllowed(user, suit), Is.True);
            var panel = em.GetComponent<WiresPanelComponent>(suit);
            var wires = em.System<SharedWiresSystem>();
            Assert.That(wires.TogglePanel(suit, panel, false, user), Is.True);
            Eject(bag);
            Assert.That(modules.Contains(bag), Is.True);
            Assert.That(wires.TogglePanel(suit, panel, true, user), Is.True);
            Eject(bag);
            Eject(bag);
            Assert.That(modules.Count, Is.EqualTo(11));
            Assert.That(modules.Contains(bag), Is.False);
            Assert.That(modules.Contains(fixedModule), Is.True);
            Assert.That(hands.IsHolding(user, bag) && hands.IsHolding(user, pen), Is.True);
        });
        await pair.CleanReturnAsync();

        void Eject(EntityUid module) =>
            em.EventBus.RaiseLocalEvent(suit, new ModUiMessage(ModOperation.RemoveModule, em.GetNetEntity(module))
                { Actor = user, UiKey = ModUiKey.Key });

        void CheckPanel(bool full)
        {
            var c = pair.Client.EntMan;
            Assert.That(c.System<SharedUserInterfaceSystem>().TryGetUiState<ModUiState>(
                c.GetEntity(netSuit), ModUiKey.Key, out var state), Is.True);
            Assert.That(state!.Service, Is.True);
            ModModuleEntry Entry(NetEntity id) => state.Modules.Single(module => module.Id == id);
            Assert.That(state.Modules.Count(m => m.Removal == ModRemovalStatus.BuiltIn), Is.EqualTo(5));
            Assert.That(Entry(netBag).Removal, Is.EqualTo(full ? ModRemovalStatus.StorageOccupied : ModRemovalStatus.Available));
            Assert.That(Entry(light).ActiveDraw, Is.EqualTo(15f));
            Assert.That(Entry(jet).ActiveDraw, Is.EqualTo(2.5f));
            Assert.That(Entry(shield).IdleDraw, Is.EqualTo(15f));
            Assert.That(Entry(shield).ActiveDraw, Is.EqualTo(15f));
            var ui = pair.Client.ResolveDependency<IUserInterfaceManager>();
            var window = ui.WindowRoot.Children.OfType<ModWindow>().Single();
            var controls = Descendants(window).ToArray();
            var tabs = controls.OfType<TabContainer>().First();
            Assert.That(tabs.ChildCount, Is.EqualTo(3));
            Assert.That(tabs.CurrentTab, Is.EqualTo(full ? 0 : 2));
            Assert.That(Descendants(tabs.GetChild(0)).OfType<ProgressBar>().Any(), Is.True);
            Assert.That(Descendants(tabs.GetChild(1)).OfType<Button>().Any(b =>
                b.Text == Loc.GetString("mod-panel-pin")), Is.True);
            Assert.That(Descendants(tabs.GetChild(1)).OfType<Button>().Any(b =>
                b.Text == Loc.GetString("mod-module-remove")), Is.False);
            tabs.CurrentTab = 2;
            Assert.That(controls.OfType<Label>().Count(label => label.Text == Loc.GetString("mod-module-built-in")), Is.EqualTo(5));
            Assert.That(controls.OfType<Label>().Any(label => label.Text == Loc.GetString("mod-module-empty-first")), Is.EqualTo(full));
            Assert.That(controls.OfType<Button>().Count(b => b.Text == Loc.GetString("mod-module-remove")), Is.EqualTo(full ? 6 : 7));
        }

        static IEnumerable<Control> Descendants(Control root)
        {
            foreach (var child in root.Children)
            {
                yield return child;
                foreach (var nested in Descendants(child))
                    yield return nested;
            }
        }
    }

    [Test]
    public async Task HotbarRemembersTheModuleTypeAcrossUnpinAndSuitChangeWithoutGrantingOrReplacingActions()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Destructive = true });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var inventory = em.System<InventorySystem>();
        var ce = pair.Client.EntMan;
        var controller = pair.Client.ResolveDependency<IUserInterfaceManager>().GetUIController<ActionUIController>();
        var config = pair.Client.ResolveDependency<IConfigurationManager>();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var barField = typeof(ActionUIController).GetField("_container", flags)!;
        ActionButtonContainer bar = null!;
        EntityUid user = default, suit = default, light = default, ordinary = default;
        NetEntity quick = default, partsMenu = default, pin = default, existing = default;
        await pair.Server.WaitAssertion(() =>
        {
            user = em.SpawnAttachedTo("MobHuman", map.GridCoords);
            em.System<SharedGodmodeSystem>().EnableGodmode(user);
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), user);
            Equip("ClothingModsuitStandartPowerCell");
            Pin();
        });
        await pair.RunTicksSync(16);
        await EnterGameplay();
        await pair.Client.WaitAssertion(() =>
        {
            Move(partsMenu, 2);
            Move(quick, 3);
            Move(pin, 4);
            var saved = config.GetCVar(RoundHotbarCVars.Slots).Split(',');
            Assert.That(saved[2], Is.EqualTo("ActionModDeploy"));
            Assert.That(saved[3], Is.EqualTo("ActionModQuickEquip"));
            Assert.That(saved[4], Is.EqualTo("ModModuleFlashlight"));
            ce.System<ActionsSystem>().LinkAllActions();
            CheckSlots();
            PressSuitKey();
            PressSuitKey();
        });
        foreach (var worn in new[] { true, false })
        {
            await pair.RunSeconds(ModSuitControlTests.FullCycleWait);
            await pair.Server.WaitAssertion(() =>
            {
                CheckOutfit(worn);
                ModSuitControlTests.QuickEquip(em, suit, user);
                Assert.That(em.GetComponent<SealableClothingControlComponent>(suit).IsInProcess, Is.False);
            });
            await pair.Client.WaitAssertion(() =>
            {
                CheckSlots();
                var data = ce.GetComponent<InstantActionComponent>(ce.GetEntity(quick));
                Assert.That(data.Toggled, Is.EqualTo(worn));
                Assert.That(data.IconOn, Is.Not.Null);
                Assert.That(data.Cooldown, Is.Not.Null);
                var cooldown = data.Cooldown!.Value;
                Assert.That(cooldown.End - cooldown.Start, Is.EqualTo(TimeSpan.FromSeconds(3)));
                Assert.That(ce.System<ActionsSystem>().ValidAction(data), Is.False);
                PressSuitKey();
                PressSuitKey();
            });
            await pair.RunSeconds(1.5f);
            await pair.Client.WaitAssertion(() =>
            {
                var data = ce.GetComponent<InstantActionComponent>(ce.GetEntity(quick));
                Assert.That(ce.System<ActionsSystem>().ValidAction(data), Is.False);
                PressSuitKey();
            });
            await pair.RunSeconds(1.45f);
            await pair.Server.WaitAssertion(() => CheckOutfit(worn));
            await pair.Client.WaitAssertion(() =>
            {
                var data = ce.GetComponent<InstantActionComponent>(ce.GetEntity(quick));
                Assert.That(ce.System<ActionsSystem>().ValidAction(data), Is.True);
                if (worn)
                {
                    PressSuitKey();
                    PressSuitKey();
                }
                else
                    Unpin();
            });
        }
        await pair.RunSeconds(0.5f);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(inventory.TryGetSlotEntity(user, "head", out _), Is.False);
            Assert.That(em.GetComponent<ModModuleComponent>(light).PinnedAction, Is.Null);
            ordinary = em.System<SharedActionsSystem>().AddAction(user, "ActionToggleInternals")!.Value;
            existing = em.GetNetEntity(ordinary);
        });
        await pair.RunTicksSync(12);
        await pair.Client.WaitAssertion(() =>
        {
            Assert.That(bar[4].ActionId, Is.Null);
            Assert.That(bar.GetButtons().Count(b => b.ActionId == ce.GetEntity(existing)), Is.EqualTo(1));
        });
        var first = pin;
        await pair.Server.WaitAssertion(Pin);
        await pair.RunTicksSync(12);
        await pair.Client.WaitAssertion(() =>
        {
            Assert.That(pin, Is.Not.EqualTo(first));
            CheckSlots();
            Assert.That(bar.GetButtons().Count(b => b.ActionId == ce.GetEntity(existing)), Is.EqualTo(1));
            // A deliberate swap still takes precedence, including after relinking.
            Move(existing, 4);
            ce.System<ActionsSystem>().LinkAllActions();
            Assert.That(bar[4].ActionId, Is.EqualTo(ce.GetEntity(existing)));
            Assert.That(bar.GetButtons().Count(b => b.ActionId == ce.GetEntity(pin)), Is.EqualTo(1));
            Move(pin, 4);
            CheckSlots();
            Unpin();
        });
        await pair.RunTicksSync(12);
        await pair.Server.WaitAssertion(() =>
        {
            em.System<SharedActionsSystem>().RemoveAction(ordinary);
            Assert.That(inventory.TryUnequip(user, "back"), Is.True);
        });
        await pair.RunTicksSync(12);
        await pair.Client.WaitAssertion(() =>
        {
            Assert.That(bar.GetButtons().Any(b => b.ActionId is {} id && ce.HasComponent<ModActionButtonComponent>(id)), Is.False);
        });
        await pair.Server.WaitAssertion(() => Equip("ClothingModsuitCivilian"));
        await pair.RunTicksSync(12);
        await pair.Client.WaitAssertion(() =>
        {
            Assert.That(bar[2].ActionId, Is.EqualTo(ce.GetEntity(partsMenu)));
            Assert.That(bar[3].ActionId, Is.EqualTo(ce.GetEntity(quick)));
        });
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.GetComponent<ModModuleComponent>(light).PinnedAction, Is.Null);
            Pin();
        });
        await pair.RunTicksSync(12);
        await pair.Client.WaitAssertion(CheckSlots);
        var net = pair.Client.ResolveDependency<IClientNetManager>();
        await pair.Client.WaitPost(() => net.ClientDisconnect("Reconnect with a pinned MOD module"));
        await pair.RunTicksSync(10);
        await pair.Client.WaitPost(() =>
        {
            pair.Client.SetConnectTarget(pair.Server);
            net.ClientConnect(null, 0, null);
        });
        await pair.RunTicksSync(30);
        await pair.Server.WaitPost(() => pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), user));
        await pair.RunTicksSync(16);
        await EnterGameplay();
        await pair.Client.WaitAssertion(CheckSlots);
        await pair.Server.WaitAssertion(() =>
        {
            var module = em.GetComponent<ModModuleComponent>(light);
            Assert.That(module.Active, Is.False);
            Assert.That(inventory.TryUnequip(user, "back"), Is.True);
            var other = em.SpawnAttachedTo("MobHuman", map.GridCoords);
            Assert.That(inventory.TryEquip(other, suit, "back", force: true), Is.True);
            Assert.That(module.PinnedAction, Is.Null);
            Assert.That(em.GetComponent<ActionsComponent>(other).Actions.Any(id =>
                em.GetComponent<MetaDataComponent>(id).EntityPrototype?.ID == "ActionModPinnedModule"), Is.False);
            Equip("ClothingModsuitStandartPowerCell");
            Pin();
        });
        await pair.RunTicksSync(16);
        await pair.Client.WaitAssertion(CheckSlots);
        await pair.CleanReturnAsync();

        async Task EnterGameplay()
        {
            var states = pair.Client.ResolveDependency<IStateManager>();
            await pair.Client.WaitPost(() => states.RequestStateChange<GameplayState>());
            await pair.RunTicksSync(5);
            await pair.Client.WaitAssertion(() =>
            {
                bar = (ActionButtonContainer) barField.GetValue(controller)!;
                Assert.That(bar, Is.Not.Null);
            });
        }

        void Equip(string proto)
        {
            suit = em.SpawnAttachedTo(proto, map.GridCoords);
            Assert.That(inventory.TryEquip(user, suit, "back", force: true), Is.True);
            var control = em.GetComponent<ModControlComponent>(suit);
            quick = em.GetNetEntity(control.QuickEquipAction!.Value);
            partsMenu = em.GetNetEntity(control.DeployAction!.Value);
            light = control.Modules.ContainedEntities.Single(id => em.GetComponent<ModModuleComponent>(id).Mode == ModModuleMode.Flashlight);
        }

        void Pin()
        {
            em.EventBus.RaiseLocalEvent(suit, new ModUiMessage(ModOperation.PinModule, em.GetNetEntity(light))
                { Actor = user, UiKey = ModUiKey.Key });
            pin = em.GetNetEntity(em.GetComponent<ModModuleComponent>(light).PinnedAction!.Value);
        }

        void Unpin()
        {
            var id = ce.GetEntity(pin);
            ce.System<ActionsSystem>().TriggerAction(id, ce.GetComponent<InstantActionComponent>(id), alternate: true);
        }

        void CheckOutfit(bool worn)
        {
            Assert.That(inventory.TryGetSlotEntity(user, "back", out var pack) && pack == suit, Is.True);
            var parts = em.GetComponent<ToggleableClothingComponent>(suit);
            Assert.That(parts.ClothingUids.Count, Is.EqualTo(4));
            foreach (var (part, slot) in parts.ClothingUids)
            {
                var inSlot = inventory.TryGetSlotEntity(user, slot, out var item) && item == part;
                Assert.That(inSlot, Is.EqualTo(worn), slot);
                Assert.That(parts.Container!.ContainedEntities.Contains(part), Is.EqualTo(!worn), slot);
                Assert.That(em.GetComponent<SealableClothingComponent>(part).IsSealed, Is.EqualTo(worn), slot);
            }
            var control = em.GetComponent<ModControlComponent>(suit);
            Assert.That(control.Modules.Contains(light), Is.True);
            var seal = em.GetComponent<SealableClothingControlComponent>(suit);
            Assert.That(seal.IsInProcess, Is.False);
            Assert.That(seal.IsCurrentlySealed, Is.EqualTo(worn));
        }

        void PressSuitKey()
        {
            var key = ContentKeyFunctions.Hotbar4;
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

        object Invoke(string method, params object[] args) =>
            typeof(ActionUIController).GetMethod(method, flags)!.Invoke(controller, args);

        void Move(NetEntity action, int index)
        {
            Assert.That(Invoke("TryMoveBarAction", ce.GetEntity(action), bar[index]), Is.True);
            Invoke("OnActionsUpdated");
        }

        void CheckSlots()
        {
            Assert.That(bar[2].ActionId, Is.EqualTo(ce.GetEntity(partsMenu)));
            Assert.That(bar[3].ActionId, Is.EqualTo(ce.GetEntity(quick)));
            Assert.That(bar[4].ActionId, Is.EqualTo(ce.GetEntity(pin)));
            var actions = bar.GetButtons().Where(b => b.ActionId != null).Select(b => b.ActionId).ToArray();
            Assert.That(actions.Distinct().Count(), Is.EqualTo(actions.Length));
        }
    }
}
