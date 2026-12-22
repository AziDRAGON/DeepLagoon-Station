using System;
using System.Linq;
using Content.Server._DeepLagoon.Modsuits;
using Content.Server.Power.EntitySystems;
using Content.Server.PowerCell;
using Content.Shared.Prototypes;
using Robust.Shared.Audio.Components;
using Robust.Shared.Containers;
using Content.Shared._DeepLagoon.BodyCustomization;
using Content.Shared._DeepLagoon.Modsuits;
using Content.Shared._DeepLagoon.Radial;
using Content.Shared._Goobstation.Clothing.Components;
using Content.Shared._Goobstation.Clothing.Systems;
using Content.Shared.Actions;
using Content.Shared.Clothing.Components;
using Content.Shared.Damage.Systems;
using Content.Shared.Inventory;
using Content.Shared.Humanoid;
using Content.Shared.Humanoid.Markings;
using Robust.Shared.Prototypes;
using Robust.Client.GameObjects;
using Robust.Shared.GameObjects;
using Robust.Shared.Maths;
using Robust.Shared.Network;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class ModSuitControlTests
{
    // Four locks plus tick rounding and a client round trip.
    internal const float FullCycleWait = 3.05f;

    internal static void QuickEquip(IEntityManager em, EntityUid suit, EntityUid wearer, bool alternate = false)
    {
        var action = em.GetComponent<ModControlComponent>(suit).QuickEquipAction!.Value;
        var data = em.GetComponent<InstantActionComponent>(action);
        Assert.That(data.Event, Is.TypeOf<ModSuitActionEvent>());
        em.EventBus.RaiseLocalEvent(suit, new ModSuitActionEvent
        {
            Kind = ((ModSuitActionEvent) data.Event!).Kind,
            Performer = wearer,
            Alternate = alternate,
            Action = (action, data),
        });
    }

    [Test]
    public async Task EveryModSealsAndOpensInFourTimedSteps()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var inventory = em.System<InventorySystem>();
        var containers = em.System<SharedContainerSystem>();
        var prototypes = pair.Server.ResolveDependency<IPrototypeManager>();
        var factory = pair.Server.ResolveDependency<IComponentFactory>();
        string[] order = ["outerClothing", "head", "shoes", "gloves"];
        var checks = new System.Collections.Generic.List<Action<int, int, bool, bool>>();
        var presses = new System.Collections.Generic.List<Action>();
        var motors = new System.Collections.Generic.HashSet<EntityUid>();

        void CheckNewMotors(int expected)
        {
            var count = 0;
            var query = em.EntityQueryEnumerator<AudioComponent>();
            while (query.MoveNext(out var uid, out var audio))
            {
                if (audio.FileName == "/Audio/Mecha/mechmove03.ogg" && motors.Add(uid))
                    count++;
            }

            Assert.That(count, Is.EqualTo(expected), "One motor per moving part, none on button press.");
        }

        await pair.Server.WaitAssertion(() =>
        {
            var ids = prototypes.EnumeratePrototypes<EntityPrototype>()
                .Where(p => !p.Abstract && !pair.IsTestPrototype(p) && p.TryComp<ModControlComponent>(out _, factory))
                .Select(p => p.ID).Order().ToArray();
            Assert.That(ids, Is.Not.Empty);
            foreach (var id in ids)
            {
                var wearer = em.SpawnAttachedTo("MobHuman", map.GridCoords);
                em.System<SharedGodmodeSystem>().EnableGodmode(wearer);
                var suit = em.SpawnAttachedTo(id, map.GridCoords);
                var control = em.GetComponent<ModControlComponent>(suit);
                var seal = em.GetComponent<SealableClothingControlComponent>(suit);
                var clothes = em.GetComponent<ToggleableClothingComponent>(suit);
                var installed = control.Modules.ContainedEntities.ToArray();
                Assert.That(inventory.TryEquip(wearer, suit, "back", force: true), Is.True, id);
                if (id == "BitrunSourceObjItemModControlPreEquippedElite")
                {
                    QuickEquip(em, suit, wearer);
                    Assert.That(clothes.Container!.ContainedEntities, Has.Count.EqualTo(4), id);
                    var card = em.SpawnAttachedTo("SyndicateIDCard", map.GridCoords);
                    Assert.That(inventory.TryEquip(wearer, card, "id", force: true), Is.True, id);
                }
                if (!em.System<PowerCellSystem>().TryGetBatteryFromSlot(suit, out _, out _))
                {
                    var cell = em.SpawnAttachedTo("PowerCellHigh", map.GridCoords);
                    Assert.That(containers.Insert(cell, containers.GetContainer(suit, "cell_slot")), Is.True, id);
                }

                Assert.That(seal.PartSealingTime, Is.EqualTo(TimeSpan.FromSeconds(0.65)), id);
                Assert.That(seal.FinalSealingTime, Is.EqualTo(TimeSpan.Zero), id);
                presses.Add(() => QuickEquip(em, suit, wearer));
                checks.Add(Check);
                QuickEquip(em, suit, wearer);
                Check(0, 0, false, true);

                void Check(int sealedPieces, int equippedPieces, bool closed, bool busy)
                {
                    Assert.That(seal.IsInProcess, Is.EqualTo(busy), id);
                    Assert.That(clothes.ClothingUids.Keys.Count(part =>
                        em.GetComponent<SealableClothingComponent>(part).IsSealed), Is.EqualTo(sealedPieces), id);
                    Assert.That(seal.IsCurrentlySealed, Is.EqualTo(closed), id);
                    Assert.That(inventory.TryGetSlotEntity(wearer, "back", out var back) && back == suit, Is.True, id);
                    Assert.That(control.Modules.ContainedEntities, Is.EquivalentTo(installed), id);
                    Assert.That(clothes.ClothingUids.Count, Is.EqualTo(4), id);
                    foreach (var (part, slot) in clothes.ClothingUids)
                    {
                        var worn = order.Take(equippedPieces).Contains(slot);
                        var equipped = inventory.TryGetSlotEntity(wearer, slot, out var item) && item == part;
                        Assert.That(equipped, Is.EqualTo(worn), id + " " + slot);
                        Assert.That(clothes.Container!.ContainedEntities.Contains(part), Is.EqualTo(!worn), id);
                        Assert.That(em.GetComponent<SealableClothingComponent>(part).IsSealed, Is.EqualTo(worn), id + " " + slot);
                    }
                }
            }
        });
        // At each unlock exactly one slot must be free, in reverse order.
        foreach (var closing in new[] { true, false })
        {
            await pair.Server.WaitAssertion(() =>
            {
                if (!closing)
                    presses.ForEach(press => press());
                presses.ForEach(press => press());
                checks.ForEach(check => check(closing ? 0 : 4, closing ? 0 : 4, !closing, true));
                CheckNewMotors(0);
            });
            for (var step = 1; step <= 4; step++)
            {
                await pair.RunSeconds(step == 1 ? 0.8f : 0.67f);
                await pair.Server.WaitAssertion(() =>
                {
                    var busy = step < 4;
                    foreach (var check in checks)
                        check(closing ? step : 4 - step, closing ? step : 4 - step, closing != busy, busy);
                    CheckNewMotors(checks.Count);
                });
            }

            if (closing)
            {
                await pair.Server.WaitAssertion(() =>
                {
                    presses.ForEach(press => press());
                    checks.ForEach(check => check(4, 4, true, false));
                    CheckNewMotors(0);
                });
                await pair.RunSeconds(3.05f);
            }
        }
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task InterruptedDeploymentRestoresTheHatAndKeepsManualParts()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var inv = em.System<InventorySystem>();
        EntityUid user = default, suit = default, hat = default, gloves = default;
        await pair.Server.WaitAssertion(() =>
        {
            user = em.SpawnAttachedTo("MobHuman", map.GridCoords);
            em.System<SharedGodmodeSystem>().EnableGodmode(user);
            hat = em.SpawnAttachedTo("ClothingHeadHatHardhatYellow", map.GridCoords);
            suit = em.SpawnAttachedTo("ClothingModsuitStandartPowerCell", map.GridCoords);
            Assert.That(inv.TryEquip(user, hat, "head", force: true), Is.True);
            Assert.That(inv.TryEquip(user, suit, "back", force: true), Is.True);
            var clothes = em.GetComponent<ToggleableClothingComponent>(suit);
            gloves = clothes.ClothingUids.Single(x => x.Value == "gloves").Key;
            em.EventBus.RaiseLocalEvent(suit, new ModSuitActionEvent { Kind = ModActionKind.Deploy, Performer = user });
            em.EventBus.RaiseLocalEvent(suit, new RadialSelection(em.GetNetEntity(gloves).Id)
                { Actor = user, UiKey = ModRadialKey.Key });
            CheckOriginal();
            QuickEquip(em, suit, user);
        });
        await pair.RunSeconds(0.75f);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(inv.TryGetSlotEntity(user, "outerClothing", out _), Is.True);
            Assert.That(inv.TryGetSlotEntity(user, "head", out var item) && item == hat, Is.True);
            QuickEquip(em, suit, user);
        });
        await pair.RunSeconds(0.8f);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(inv.TryGetSlotEntity(user, "head", out var item) && item != hat, Is.True);
            em.System<SharedSealableClothingSystem>().ResetSeal((suit, em.GetComponent<SealableClothingControlComponent>(suit)));
            CheckOriginal();
        });
        await pair.RunSeconds(FullCycleWait);
        await pair.Server.WaitAssertion(() =>
        {
            CheckOriginal();
            QuickEquip(em, suit, user);
        });
        await pair.RunSeconds(FullCycleWait + 3);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.GetComponent<SealableClothingControlComponent>(suit).IsCurrentlySealed, Is.True);
            QuickEquip(em, suit, user);
            Assert.That(em.GetComponent<SealableClothingControlComponent>(suit).IsStowing, Is.True);
            Assert.That(em.System<PowerCellSystem>().TryGetBatteryFromSlot(suit, out var cell, out _), Is.True);
            em.System<BatterySystem>().SetCharge(cell!.Value, 0);
        });
        await pair.RunSeconds(0.4f);
        await pair.Server.WaitAssertion(() =>
        {
            // After the power check but before the first lock moves, the suit must already be off.
            var seal = em.GetComponent<SealableClothingControlComponent>(suit);
            Assert.That(seal.IsCurrentlySealed, Is.False);
            Assert.That(seal.IsStowing && seal.IsInProcess, Is.True);
            var parts = em.GetComponent<ToggleableClothingComponent>(suit);
            Assert.That(parts.Container!.ContainedEntities, Is.Empty);
            Assert.That(parts.ClothingUids.Keys.Any(uid => em.GetComponent<SealableClothingComponent>(uid).IsSealed), Is.False);
            QuickEquip(em, suit, user);
        });
        await pair.RunSeconds(FullCycleWait - 0.4f);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(inv.TryGetSlotEntity(user, "head", out var item) && item == hat, Is.True);
            Assert.That(em.GetComponent<ToggleableClothingComponent>(suit).Container!.ContainedEntities, Has.Count.EqualTo(4));
        });
        await pair.CleanReturnAsync();

        void CheckOriginal()
        {
            Assert.That(inv.TryGetSlotEntity(user, "head", out var item) && item == hat, Is.True);
            Assert.That(inv.TryGetSlotEntity(user, "gloves", out var pairOfGloves) && pairOfGloves == gloves, Is.True);
            Assert.That(inv.TryGetSlotEntity(user, "outerClothing", out _), Is.False);
            var parts = em.GetComponent<ToggleableClothingComponent>(suit);
            Assert.That(parts.Container!.ContainedEntities, Is.EquivalentTo(parts.ClothingUids.Keys.Where(uid => uid != gloves)));
            Assert.That(parts.ClothingUids.Keys.Any(uid => em.GetComponent<SealableClothingComponent>(uid).IsSealed), Is.False);
        }
    }

    [Test]
    public async Task InterruptedStowDoesNotCarryOverToTheNextUnseal()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var inventory = em.System<InventorySystem>();
        EntityUid wearer = default, suit = default;
        await pair.Server.WaitAssertion(() =>
        {
            wearer = em.SpawnAttachedTo("MobHuman", map.GridCoords);
            em.System<SharedGodmodeSystem>().EnableGodmode(wearer);
            suit = em.SpawnAttachedTo("ClothingModsuitStandartPowerCell", map.GridCoords);
            Assert.That(inventory.TryEquip(wearer, suit, "back", force: true), Is.True);
            QuickEquip(em, suit, wearer);
        });
        await pair.RunSeconds(FullCycleWait + 3);
        await pair.Server.WaitAssertion(() => QuickEquip(em, suit, wearer));
        await pair.RunSeconds(0.85f);
        await pair.Server.WaitAssertion(() =>
        {
            var seal = em.GetComponent<SealableClothingControlComponent>(suit);
            Assert.That(seal.IsStowing, Is.True);
            Assert.That(inventory.TryGetSlotEntity(wearer, "gloves", out _), Is.False);
            Assert.That(inventory.TryGetSlotEntity(wearer, "shoes", out _), Is.True);
            Assert.That(seal.IsInProcess, Is.True);
            em.System<SharedSealableClothingSystem>().ResetSeal((suit, seal));
            Assert.That(seal.IsStowing || seal.IsInProcess, Is.False);
            CheckOpen();
        });
        await pair.RunSeconds(FullCycleWait);
        foreach (var closing in new[] { true, false })
        {
            await pair.Server.WaitAssertion(() => em.EventBus.RaiseLocalEvent(suit,
                new ModSuitActionEvent { Kind = ModActionKind.Activate, Performer = wearer }));
            await pair.RunSeconds(FullCycleWait);
            await pair.Server.WaitAssertion(() =>
                Assert.That(em.GetComponent<SealableClothingControlComponent>(suit).IsCurrentlySealed, Is.EqualTo(closing)));
        }
        await pair.Server.WaitAssertion(CheckOpen);
        await pair.CleanReturnAsync();

        void CheckOpen()
        {
            var clothes = em.GetComponent<ToggleableClothingComponent>(suit);
            Assert.That(clothes.Container!.ContainedEntities, Is.Empty);
            foreach (var (part, slot) in clothes.ClothingUids)
            {
                Assert.That(inventory.TryGetSlotEntity(wearer, slot, out var item) && item == part, Is.True);
                Assert.That(em.GetComponent<SealableClothingComponent>(part).IsSealed, Is.False);
            }
        }
    }

    [TestCase("ClothingModsuitStandard", null)]
    [TestCase("ClothingModsuitStandartPowerCell", "head")]
    [TestCase("ClothingModsuitStandartPowerCell", "gloves")]
    [TestCase("ClothingModsuitStandartPowerCell", "outerClothing")]
    public async Task QuickEquipDoesNotSealWithoutPowerOrACompleteSet(string prototype, string missingSlot)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var inventory = em.System<InventorySystem>();
        EntityUid wearer = default, suit = default;
        await pair.Server.WaitAssertion(() =>
        {
            wearer = em.SpawnAttachedTo("MobHuman", map.GridCoords);
            em.System<SharedGodmodeSystem>().EnableGodmode(wearer);
            suit = em.SpawnAttachedTo(prototype, map.GridCoords);
            Assert.That(inventory.TryEquip(wearer, suit, "back", force: true), Is.True);
            if (missingSlot != null)
                RemovePart();
            QuickEquip(em, suit, wearer);
            var seal = em.GetComponent<SealableClothingControlComponent>(suit);
            Assert.That(seal.IsCurrentlySealed || seal.IsInProcess, Is.False);

            var clothes = em.GetComponent<ToggleableClothingComponent>(suit);
            foreach (var (part, slot) in clothes.ClothingUids)
            {
                if (!em.EntityExists(part))
                    continue;
                Assert.That(clothes.Container!.ContainedEntities, Does.Contain(part), slot);
                Assert.That(inventory.TryGetSlotEntity(wearer, slot, out _), Is.False, slot);
            }
            Assert.That(inventory.TryGetSlotEntity(wearer, "back", out var pack) && pack == suit, Is.True);
        });
        await pair.CleanReturnAsync();

        void RemovePart()
        {
            var clothes = em.GetComponent<ToggleableClothingComponent>(suit);
            em.DeleteEntity(clothes.ClothingUids.Single(part => part.Value == missingSlot).Key);
        }
    }

    [Test]
    public async Task TimedOutfitAndIndependentSealRestoreTheSameEquipmentAfterReconnect()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Destructive = true });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var inventory = em.System<InventorySystem>();
        var net = pair.Client.ResolveDependency<IClientNetManager>();
        EntityUid wearer = default, suit = default, hat = default;
        NetEntity netWearer = default, netLight = default;
        EntityUid[] parts = [], modules = [];

        await pair.Server.WaitAssertion(() =>
        {
            wearer = em.SpawnAttachedTo("MobHuman", map.GridCoords);
            em.System<SharedGodmodeSystem>().EnableGodmode(wearer);
            netWearer = em.GetNetEntity(wearer);
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), wearer);
            hat = em.SpawnAttachedTo("ClothingHeadHatHardhatYellow", map.GridCoords);
            suit = em.SpawnAttachedTo("ClothingModsuitStandartPowerCell", map.GridCoords);
            Assert.That(inventory.TryEquip(wearer, hat, "head", force: true), Is.True);
            Assert.That(inventory.TryEquip(wearer, suit, "back", force: true), Is.True);
            var control = em.GetComponent<ModControlComponent>(suit);
            parts = em.GetComponent<ToggleableClothingComponent>(suit).ClothingUids.Keys.ToArray();
            modules = control.Modules.ContainedEntities.ToArray();
            Assert.That(parts, Has.Length.EqualTo(4));
            Assert.That(modules, Is.Not.Empty);

            QuickEquip(em, suit, wearer, alternate: true);
            CheckStowed();
            QuickEquip(em, suit, wearer);
        });
        foreach (var closed in new[] { true, false, true })
        {
            await pair.RunSeconds(FullCycleWait);
            await pair.Server.WaitAssertion(() =>
            {
                CheckWorn(closed);
                SealButton(true);
                CheckWorn(closed);
                SealButton();
            });
        }
        await pair.RunSeconds(FullCycleWait);
        await pair.Server.WaitAssertion(() =>
        {
            CheckWorn(false);
            QuickEquip(em, suit, wearer);
            Assert.That(em.GetComponent<SealableClothingControlComponent>(suit).IsStowing, Is.True);
        });
        await pair.RunSeconds(1.55f);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(inventory.TryGetSlotEntity(wearer, "gloves", out _), Is.False);
            Assert.That(inventory.TryGetSlotEntity(wearer, "shoes", out _), Is.False);
            Assert.That(inventory.TryGetSlotEntity(wearer, "head", out var helmet) && helmet != hat, Is.True);
            Assert.That(inventory.TryGetSlotEntity(wearer, "outerClothing", out _), Is.True);
            QuickEquip(em, suit, wearer);
            SealButton();
        });
        await pair.RunSeconds(0.67f);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(inventory.TryGetSlotEntity(wearer, "head", out var item) && item == hat, Is.True);
            Assert.That(inventory.TryGetSlotEntity(wearer, "outerClothing", out _), Is.True);
        });
        await pair.RunSeconds(0.85f);
        await pair.Server.WaitAssertion(() =>
        {
            CheckStowed();
            Assert.That(em.System<SharedUserInterfaceSystem>().IsUiOpen(suit, ModRadialKey.Key, wearer), Is.False);
            Assert.That(inventory.TryUnequip(wearer, "back"), Is.True);
        });

        await pair.RunSeconds(3.05f);
        await pair.Server.WaitAssertion(() =>
        {
            CheckStowed();
            Assert.That(inventory.TryEquip(wearer, suit, "back", force: true), Is.True);
        });
        await pair.RunTicksSync(10);
        await pair.Client.WaitAssertion(() => PressHotbarAction());
        await pair.RunSeconds(0.6f);
        await pair.Server.WaitAssertion(() =>
            Assert.That(em.GetComponent<SealableClothingControlComponent>(suit).IsInProcess, Is.True));
        await pair.Client.WaitPost(() => net.ClientDisconnect("Reconnect while sealing a MOD"));
        await pair.RunTicksSync(10);
        await pair.Client.WaitPost(() =>
        {
            pair.Client.SetConnectTarget(pair.Server);
            net.ClientConnect(null, 0, null);
        });
        await pair.RunTicksSync(30);
        await pair.Server.WaitPost(() => pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), wearer));
        await pair.RunSeconds(2.1f);
        await pair.Server.WaitAssertion(() => CheckWorn(true));
        await pair.Server.WaitAssertion(() =>
        {
            var seal = em.GetComponent<SealableClothingControlComponent>(suit);
            Assert.That(seal.IsCurrentlySealed, Is.True);
            QuickEquip(em, suit, wearer, alternate: true);
            Assert.That(seal.IsInProcess, Is.False);

            var light = modules.Single(uid => em.GetComponent<ModModuleComponent>(uid).Mode == ModModuleMode.Flashlight);
            em.EventBus.RaiseLocalEvent(suit, new ModUiMessage(ModOperation.PinModule, em.GetNetEntity(light))
                { Actor = wearer, UiKey = ModUiKey.Key });
            netLight = em.GetNetEntity(em.GetComponent<ModModuleComponent>(light).PinnedAction!.Value);
        });
        await pair.RunTicksSync(10);
        await pair.Client.WaitAssertion(() =>
        {
            var client = pair.Client.EntMan;
            var action = client.GetEntity(netLight);
            var data = client.GetComponent<InstantActionComponent>(action);
            Assert.That(data.Toggled, Is.False);
            client.System<Content.Client.Actions.ActionsSystem>().TriggerAction(action, data);
        });
        await pair.RunSeconds(0.5f);
        await pair.Client.WaitAssertion(() => CheckLight(true));
        await pair.Server.WaitAssertion(() =>
        {
            var seal = em.GetComponent<SealableClothingControlComponent>(suit);
            var helmet = em.GetComponent<ToggleableClothingComponent>(suit).ClothingUids.Single(p => p.Value == "head").Key;
            em.EventBus.RaiseLocalEvent(suit, new ModSuitActionEvent { Kind = ModActionKind.Deploy, Performer = wearer });
            em.EventBus.RaiseLocalEvent(suit, new RadialSelection(em.GetNetEntity(helmet).Id)
                { Actor = wearer, UiKey = ModRadialKey.Key });
            Assert.That(inventory.TryGetSlotEntity(wearer, "head", out var restored), Is.True);
            Assert.That(restored, Is.EqualTo(hat));
            Assert.That(seal.IsCurrentlySealed, Is.True);
            Assert.That(em.GetComponent<SealableClothingComponent>(helmet).IsSealed, Is.False);
        });
        await pair.RunSeconds(2.6f);
        await pair.Client.WaitAssertion(() => CheckLight(false));
        await pair.Server.WaitAssertion(() => QuickEquip(em, suit, wearer));
        await pair.RunSeconds(1.2f);
        await pair.Server.WaitAssertion(() =>
        {
            var quick = em.GetComponent<ModControlComponent>(suit).QuickEquipAction!.Value;
            Assert.That(em.System<SharedActionsSystem>().ValidAction(em.GetComponent<InstantActionComponent>(quick)), Is.False);
            Assert.That(inventory.TryGetSlotEntity(wearer, "head", out var helmet), Is.True);
            Assert.That(em.GetComponent<SealableClothingComponent>(helmet!.Value).IsSealed, Is.True);
        });
        // Completing the missing helmet starts another quick-equip cooldown.
        await pair.RunSeconds(2.85f);
        await pair.Client.WaitAssertion(() => PressHotbarAction());
        await pair.RunSeconds(FullCycleWait);
        await pair.Server.WaitAssertion(CheckStowed);
        await pair.Server.WaitPost(() => pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), null));
        await pair.CleanReturnAsync();

        void CheckLight(bool expected)
        {
            var client = pair.Client.EntMan;
            Assert.That(client.GetComponent<InstantActionComponent>(client.GetEntity(netLight)).Toggled, Is.EqualTo(expected));
        }

        void PressHotbarAction()
        {
            var client = pair.Client.EntMan;
            var action = client.GetComponent<ActionsComponent>(client.GetEntity(netWearer)).Actions.Single(uid =>
                client.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID == "ActionModQuickEquip");
            var data = client.GetComponent<InstantActionComponent>(action);
            Assert.That(client.GetComponent<ModActionButtonComponent>(action).Alternate, Is.False);
            client.System<Content.Client.Actions.ActionsSystem>().TriggerAction(action, data);
        }

        void SealButton(bool alternate = false)
        {
            var id = em.GetComponent<ModControlComponent>(suit).ActivateAction!.Value;
            var button = em.GetComponent<InstantActionComponent>(id);
            Assert.That(em.GetComponent<ModActionButtonComponent>(id).Alternate, Is.False);
            em.EventBus.RaiseLocalEvent(suit, new ModSuitActionEvent
            {
                Kind = ((ModSuitActionEvent) button.Event!).Kind,
                Performer = wearer,
                Alternate = alternate,
                Action = (id, button),
            });
        }

        void CheckWorn(bool sealedState)
        {
            var seal = em.GetComponent<SealableClothingControlComponent>(suit);
            Assert.That(seal.IsInProcess, Is.False);
            Assert.That(seal.IsCurrentlySealed, Is.EqualTo(sealedState));
            var clothes = em.GetComponent<ToggleableClothingComponent>(suit);
            Assert.That(clothes.Container!.ContainedEntities, Is.Empty);
            foreach (var (part, slot) in clothes.ClothingUids)
            {
                Assert.That(inventory.TryGetSlotEntity(wearer, slot, out var item) && item == part, Is.True, slot);
                Assert.That(em.GetComponent<SealableClothingComponent>(part).IsSealed, Is.EqualTo(sealedState));
            }
        }

        void CheckStowed()
        {
            var seal = em.GetComponent<SealableClothingControlComponent>(suit);
            Assert.That(seal.IsCurrentlySealed || seal.IsInProcess, Is.False);
            Assert.That(inventory.TryGetSlotEntity(wearer, "head", out var restored), Is.True);
            Assert.That(restored, Is.EqualTo(hat));
            Assert.That(em.GetComponent<ToggleableClothingComponent>(suit).Container!.ContainedEntities, Is.EquivalentTo(parts));
            Assert.That(em.GetComponent<ModControlComponent>(suit).Modules.ContainedEntities, Is.EquivalentTo(modules));
        }
    }

    [Test]
    public async Task HardlightChoicesFollowTheCharacterAppearance()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;

        await pair.Server.WaitAssertion(() =>
        {
            var wearer = em.SpawnEntity("MobMoth", map.GridCoords);
            var appearance = em.GetComponent<HumanoidAppearanceComponent>(wearer);
            var prototypes = pair.Server.ResolveDependency<IPrototypeManager>();
            Assert.That(ModHardlightRegions.Present(appearance, prototypes),
                Is.EqualTo(ModHardlightParts.Wings | ModHardlightParts.Antennae));

            appearance.MarkingSet.RemoveCategory(MarkingCategories.HeadTop);
            em.System<SharedHumanoidAppearanceSystem>().AddMarking(wearer, "MothAntennasNone", Color.White, forced: true);
            var chest = BodyCustomizationCatalog.Default("breasts");
            chest.Enabled = true;
            appearance.BodyFeatures.Add(chest);
            var buttocks = BodyCustomizationCatalog.Default("butt");
            buttocks.Enabled = true;
            buttocks.Visibility = 0;
            appearance.BodyFeatures.Add(buttocks);

            Assert.That(ModHardlightRegions.Present(appearance, prototypes),
                Is.EqualTo(ModHardlightParts.Wings | ModHardlightParts.Breasts));

            buttocks.Visibility = 1;
            Assert.That(ModHardlightRegions.Present(appearance, prototypes),
                Is.EqualTo(ModHardlightParts.Wings | ModHardlightParts.Breasts | ModHardlightParts.Buttocks));
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task SelectPartThenActivateAndStyleHardlight()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Destructive = true });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var inventory = em.System<InventorySystem>();
        var ui = em.System<SharedUserInterfaceSystem>();
        EntityUid wearer = default, suit = default, helmet = default, chest = default, hardHat = default;
        NetEntity netWearer = default, netSuit = default;
        var color = Color.FromHex("#FF128A");
        const string hair = "HumanHairFloorlengthBedhead";
        const string hairLayer = "HumanHairFloorlengthBedhead-floorlength_bedhead";
        const string projection = "mod-hardlight/marking/" + hairLayer;

        await pair.Server.WaitAssertion(() =>
        {
            wearer = em.SpawnEntity("MobHuman", map.GridCoords);
            suit = em.SpawnEntity("ClothingModsuitStandartPowerCell", map.GridCoords);
            em.System<SharedHumanoidAppearanceSystem>().AddMarking(wearer, hair, Color.White, forced: true);
            netWearer = em.GetNetEntity(wearer);
            netSuit = em.GetNetEntity(suit);
            em.System<SharedGodmodeSystem>().EnableGodmode(wearer);
            pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), wearer);
            Assert.That(inventory.TryEquip(wearer, suit, "back", silent: true, force: true), Is.True);
            hardHat = em.SpawnEntity("ClothingHeadHatHardhatYellow", map.GridCoords);
            Assert.That(inventory.TryEquip(wearer, hardHat, "head", silent: true, force: true), Is.True);
            var clothes = em.GetComponent<ToggleableClothingComponent>(suit).ClothingUids;
            helmet = clothes.Single(part => part.Value == "head").Key;
            chest = clothes.Single(part => part.Value == "outerClothing").Key;
            Assert.That(em.GetComponent<ActionsComponent>(wearer).Actions.Select(a => em.GetComponent<MetaDataComponent>(a).EntityPrototype?.ID),
                Does.Contain("ActionModDeploy").And.Contain("ActionModActivate").And.Contain("ActionModHardlight"));

            SendAction(ModActionKind.Deploy);
            Assert.That(ui.IsUiOpen(suit, ModRadialKey.Key, wearer), Is.True);
            Assert.That(ui.TryGetUiState<AnchoredRadialState>(suit, ModRadialKey.Key, out var radial), Is.True);
            Assert.That(radial!.Anchor, Is.EqualTo(netWearer));
            Assert.That(radial.Viewer, Is.EqualTo(netWearer));
            Assert.That(em.GetComponent<HumanoidAppearanceComponent>(wearer).HiddenLayers, Does.Not.ContainKey(HumanoidVisualLayers.Hair));
            Select(em.GetNetEntity(helmet).Id);
            Assert.That(Equipped("head", helmet), Is.True);
            Assert.That(em.GetComponent<HumanoidAppearanceComponent>(wearer).HiddenLayers, Does.Not.ContainKey(HumanoidVisualLayers.Hair));
            Assert.That(Equipped("outerClothing", chest), Is.False);
            SendAction(ModActionKind.Hardlight);
            Assert.That(ui.TryGetUiState<AnchoredRadialState>(suit, ModRadialKey.Key, out var hardlight), Is.True);
            Assert.That(hardlight!.Choices.Select(c => c.Id), Is.EquivalentTo(new[] { (int) ModHardlightParts.Hair }));
            Select((int) ModHardlightParts.Tail);
            Assert.That(em.GetComponent<ModControlComponent>(suit).HardlightParts, Is.EqualTo(ModHardlightParts.None));
            Select((int) ModHardlightParts.Hair);
            SendAction(ModActionKind.HardlightStyle);
            em.EventBus.RaiseLocalEvent(suit, new ModHardlightStyleMessage("#FF128A", ModHardlightEffect.Wave)
                { Actor = wearer, UiKey = ModHardlightKey.Key });
            SendAction(ModActionKind.Activate);
            em.EventBus.RaiseLocalEvent(suit, new OpenModControlEvent { Performer = wearer });
            Assert.That(em.GetComponent<SealableClothingControlComponent>(suit).IsCurrentlySealed, Is.False);
            Assert.That(em.GetComponent<SealableClothingControlComponent>(suit).IsInProcess, Is.True);

        });

        await pair.RunSeconds(FullCycleWait);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(Equipped("outerClothing", chest), Is.False);
            Assert.That(em.GetComponent<SealableClothingComponent>(helmet).IsSealed, Is.True);
            Assert.That(em.GetComponent<HumanoidAppearanceComponent>(wearer).HiddenLayers, Does.ContainKey(HumanoidVisualLayers.Hair));
            var visual = em.GetComponent<ModHardlightVisualComponent>(wearer);
            Assert.That(visual.Parts, Is.EqualTo(ModHardlightParts.Hair));
            Assert.That(visual.Color, Is.EqualTo(color));
            Assert.That(visual.Effect, Is.EqualTo(ModHardlightEffect.Wave));
        });
        await pair.Client.WaitAssertion(() =>
        {
            var client = pair.Client.EntMan;
            var clientUi = client.System<SharedUserInterfaceSystem>();
            Assert.That(clientUi.TryGetUiState<ModUiState>(client.GetEntity(netSuit), ModUiKey.Key, out var panel), Is.True);
            Assert.That(panel!.Parts.Single(part => part.Slot == "head").Deployed, Is.True);
            Assert.That(panel.Parts.Single(part => part.Slot == "outerClothing").Deployed, Is.False);
            var sprite = client.GetComponent<SpriteComponent>(client.GetEntity(netWearer));
            Assert.That(sprite.LayerMapTryGet(hairLayer, out var hiddenHair), Is.True);
            Assert.That(sprite.LayerData[hiddenHair].Visible, Is.False);
            Assert.That(sprite.LayerMapTryGet(projection, out var projected), Is.True);
            Assert.That(sprite.LayerData[projected].Color, Is.EqualTo(color));
            Assert.That(sprite.LayerData[projected].Shader, Is.Not.Null);
            Assert.That(sprite.LayerMapTryGet("mod-hardlight/body/Chest", out _), Is.False);
        });

        await pair.Server.WaitAssertion(() =>
        {
            QuickEquip(em, suit, wearer);
            Assert.That(Equipped("outerClothing", chest), Is.False);
        });
        await pair.RunSeconds(0.75f);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(Equipped("outerClothing", chest), Is.True);
            Assert.That(Equipped("head", helmet), Is.True);
            Assert.That(inventory.TryGetSlotEntity(wearer, "shoes", out _), Is.False);
            Assert.That(inventory.TryGetSlotEntity(wearer, "gloves", out _), Is.False);
        });
        await pair.RunSeconds(1.6f);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(inventory.TryGetSlotEntity(wearer, "gloves", out _), Is.True);
            Assert.That(inventory.TryGetSlotEntity(wearer, "shoes", out _), Is.True);
            SendAction(ModActionKind.Module, alternate: true);
            var flash = em.GetComponent<ModControlComponent>(suit).Modules.ContainedEntities.Single(item =>
                em.GetComponent<ModModuleComponent>(item).Mode == ModModuleMode.Flashlight);
            Select(em.GetNetEntity(flash).Id);
            var module = em.GetComponent<ModModuleComponent>(flash);
            Assert.That(module.PinnedAction, Is.Not.Null);
            var button = em.GetComponent<InstantActionComponent>(module.PinnedAction!.Value);
            Assert.That(button.Toggled, Is.False);
            em.EventBus.RaiseLocalEvent(flash, new ModPinnedModuleEvent { Performer = wearer });
            Assert.That(module.Active, Is.True);
            Assert.That(button.Toggled, Is.True);
            SendAction(ModActionKind.Module);
            Select(em.GetNetEntity(flash).Id);
            Assert.That(module.Active, Is.False);
            Assert.That(button.Toggled, Is.False);
            em.EventBus.RaiseLocalEvent(flash, new ModPinnedModuleEvent { Performer = wearer, Alternate = true });
            Assert.That(module.PinnedAction, Is.Null);
            SendAction(ModActionKind.Activate);
        });

        await pair.RunSeconds(5);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(em.HasComponent<ModHardlightVisualComponent>(wearer), Is.False);
            Assert.That(Equipped("head", helmet), Is.True);
            Assert.That(em.GetComponent<SealableClothingComponent>(helmet).IsSealed, Is.False);
            Assert.That(Equipped("outerClothing", chest), Is.True);
        });
        await pair.Client.WaitAssertion(() =>
        {
            var client = pair.Client.EntMan;
            var sprite = client.GetComponent<SpriteComponent>(client.GetEntity(netWearer));
            Assert.That(sprite.LayerMapTryGet(projection, out _), Is.False);
        });
        await pair.Server.WaitAssertion(() => QuickEquip(em, suit, wearer));
        await pair.RunSeconds(4);
        await pair.Server.WaitAssertion(() =>
        {
            Assert.That(Equipped("head", hardHat), Is.True);
            Assert.That(em.GetComponent<HumanoidAppearanceComponent>(wearer).HiddenLayers, Does.Not.ContainKey(HumanoidVisualLayers.Hair));
            Assert.That(Equipped("outerClothing", chest), Is.False);
        });

        await pair.Server.WaitPost(() => pair.Server.PlayerMan.SetAttachedEntity(pair.Server.PlayerMan.Sessions.Single(), null));
        await pair.CleanReturnAsync();

        bool Equipped(string slot, EntityUid part) =>
            inventory.TryGetSlotEntity(wearer, slot, out var equipped) && equipped == part;

        void SendAction(ModActionKind kind, bool alternate = false) =>
            em.EventBus.RaiseLocalEvent(suit, new ModSuitActionEvent { Kind = kind, Alternate = alternate, Performer = wearer });

        void Select(int id) =>
            em.EventBus.RaiseLocalEvent(suit, new RadialSelection(id) { Actor = wearer, UiKey = ModRadialKey.Key });
    }
}
