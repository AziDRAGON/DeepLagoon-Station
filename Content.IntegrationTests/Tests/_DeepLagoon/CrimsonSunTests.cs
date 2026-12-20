#nullable enable

using System;
using System.Linq;
using System.Threading.Tasks;
using Content.Client._DeepLagoon.WebUI;
using Content.Client.Lobby.UI.Loadouts;
using Content.Server._DeepLagoon.Loadouts;
using Content.Server._DeepLagoon.PersonalStorage;
using Content.Server.Cargo.Systems;
using Content.Shared._DeepLagoon.Loadouts;
using Content.Shared.Actions;
using Content.Shared.CCVar;
using Content.Shared.Clothing.Components;
using Content.Shared.GameTicking;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Inventory;
using Content.Shared.Item;
using Content.Shared.Preferences;
using Content.Shared.Preferences.Loadouts;
using Content.Shared.Storage;
using Content.Shared.Storage.EntitySystems;
using Content.Shared.Tag;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class CrimsonSunTests
{
    private const string Id = "DLLoadoutCrimsonSun";

    private static HumanoidCharacterProfile Selected(string? slot = null)
    {
        var role = new RoleLoadout(PersonalLoadoutSystem.Role);
        role.SelectedLoadouts[Id] = [new Loadout { Prototype = Id, Customization = new() { Slot = slot } }];
        return HumanoidCharacterProfile.DefaultWithSpecies("Human").WithLoadout(role);
    }

    [Test]
    public async Task PrivateBladeIsIssuedOnceAndRecalledOnlyByOriginalBody()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var server = pair.Server;
        var map = await pair.CreateTestMap();
        await server.WaitPost(() => server.ResolveDependency<IConfigurationManager>().SetCVar(CCVars.PersonalLoadoutsEnabled, true));
        await pair.RunTicksSync(2);
        await pair.Client.WaitAssertion(() =>
        {
            var em = pair.Client.EntMan;
            var session = pair.Client.ResolveDependency<Robust.Client.Player.IPlayerManager>().LocalSession!;
            var loadouts = em.System<PersonalLoadoutSystem>();
            var profile = HumanoidCharacterProfile.DefaultWithSpecies("Human");
            Assert.That(loadouts.Catalogue(profile, "Passenger", session).Any(x => x.ID == Id), Is.False);
            loadouts.SetAccess(session.UserId, [Id]);
            using var editor = new PersonalLoadoutEditor { TguiMode = true };
            editor.ProfileChanged += changed => profile = changed;
            var dummy = em.Spawn("MobHumanDummy");
            Assert.That(TguiActionData.TryParse("{\"id\":\"" + Id + "\"}", out var args), Is.True);
            foreach (var slot in new[] { "belt", "back" })
            {
                editor.Refresh(profile, "Passenger", session);
                if (slot == "back")
                    Assert.That(editor.SelectTguiSlot(dummy, slot), Is.True);
                Assert.That(editor.HandleTguiAction("select", args!), Is.True);
                Assert.That(loadouts.GetSelections(profile).Single(x => x.Prototype.Id == Id).Customization?.Slot, Is.EqualTo(slot));
            }
            em.DeleteEntity(dummy);
        });
        await server.WaitAssertion(() =>
        {
            var session = server.PlayerMan.Sessions.Single();
            var em = server.EntMan;
            var loadouts = em.System<PersonalLoadoutSystem>();
            var equipment = em.System<PersonalLoadoutEquipSystem>();
            var inventory = em.System<InventorySystem>();
            var hands = em.System<SharedHandsSystem>();
            var actions = em.System<SharedActionsSystem>();
            var prototype = server.ResolveDependency<IPrototypeManager>().Index<LoadoutPrototype>(Id);
            var profile = Selected();
            Assert.That(prototype.PersonalCost, Is.Zero);
            Assert.That(loadouts.CanUse(prototype, profile, "Passenger", session, out _), Is.False);
            loadouts.SetAccess(session.UserId, [Id]);
            Assert.That(loadouts.CanUse(prototype, profile, "Captain", session, out _), Is.True);
            Assert.That(loadouts.PersonalSlot(profile, prototype), Is.EqualTo("belt"));

            EntityUid Spawn(string id) => em.SpawnAtPosition(id, map.GridCoords);
            var dummy = Spawn("MobHumanDummy");
            Assert.That(equipment.Apply(dummy, Selected("back"), "Passenger", session, preview: true), Is.Empty);
            Assert.That(inventory.TryGetSlotEntity(dummy, "back", out var preview), Is.True);
            Assert.That(em.GetComponent<CrimsonSunComponent>(preview!.Value).Action, Is.Null);
            em.DeleteEntity(dummy);

            var owner = Spawn("MobHuman");
            var other = em.SpawnAtPosition("MobHuman", map.GridCoords.Offset(new System.Numerics.Vector2(20, 0)));
            Assert.That(equipment.Apply(owner, profile, "Passenger", session), Is.Empty);
            Assert.That(inventory.TryGetSlotEntity(owner, "belt", out var equipped), Is.True);
            var blade = equipped!.Value;
            var item = em.GetComponent<ItemComponent>(blade);
            Assert.That(item.Size.Id, Is.EqualTo("Normal"));
            Assert.That(item.Shape, Is.EqualTo(new[] { new Box2i(0, 0, 0, 3) }));
            Assert.That(em.GetComponent<ClothingComponent>(blade).Slots, Is.EqualTo(SlotFlags.BELT | SlotFlags.BACK));
            Assert.That(em.System<PricingSystem>().GetPrice(blade), Is.Zero);
            Assert.That(em.System<TagSystem>().HasTag(blade, "VT7"), Is.False);
            Assert.That(em.System<TagSystem>().HasTag(blade, "EnergySword"), Is.False);
            Assert.That(PersonalStorageCapture.Forbidden(em, blade), Is.True);
            Assert.That(PersonalStorageCapture.Forbidden(em, Spawn("WeaponMurasama")), Is.False);

            var actionId = em.GetComponent<CrimsonSunComponent>(blade).Action!.Value;
            var action = em.GetComponent<InstantActionComponent>(actionId);
            Assert.That(action.AttachedEntity, Is.EqualTo(owner));
            void Recall() => actions.PerformAction(owner, em.GetComponent<ActionsComponent>(owner),
                actionId, action, action.Event, server.ResolveDependency<IGameTiming>().CurTime, predicted: false);

            var tool = Spawn("Crowbar");
            Assert.That(hands.TryPickupAnyHand(owner, tool), Is.True);
            Assert.That(hands.TryPickupAnyHand(owner, Spawn("Wrench")), Is.True);
            Recall();
            Assert.That(action.Cooldown, Is.Null);
            Assert.That(inventory.TryGetSlotEntity(owner, "belt", out var stillEquipped) && stillEquipped == blade, Is.True);
            em.DeleteEntity(tool);
            Recall();
            Assert.That(hands.IsHolding(owner, blade), Is.True);
            Assert.That(action.Cooldown!.Value.End - action.Cooldown.Value.Start, Is.EqualTo(TimeSpan.FromSeconds(10)));
            actions.ClearCooldown(actionId);
            var cleared = action.Cooldown;
            Recall();
            Assert.That(action.Cooldown, Is.EqualTo(cleared), "An already held blade must not restart cooldown");

            var bag = Spawn("ClothingBackpack");
            Assert.That(em.System<SharedStorageSystem>().Insert(bag, blade, out _, playSound: false), Is.True);
            var capture = new PersonalStorageCapture(em, IoCManager.Instance!);
            Assert.Throws<InvalidOperationException>(() => capture.Discover(bag, []).ToArray());
            Recall();
            Assert.That(hands.IsHolding(owner, blade), Is.True);
            Assert.That(em.GetComponent<StorageComponent>(bag).Container.ContainedEntities, Is.Empty);

            actions.ClearCooldown(actionId);
            Assert.That(hands.TryPickupAnyHand(other, blade), Is.True);
            loadouts.ForgetAccess(session.UserId);
            loadouts.SetAccess(session.UserId, [Id]);
            Assert.That(equipment.UsableSelections(Selected(), "Captain", session), Is.Empty);
            Assert.That(action.AttachedEntity, Is.EqualTo(owner));
            Recall();
            Assert.That(hands.IsHolding(owner, blade), Is.True);
            Assert.That(hands.IsHolding(other, blade), Is.False);

            actions.ClearCooldown(actionId);
            Assert.That(hands.TryDrop(owner, blade), Is.True);
            Recall();
            Assert.That(hands.IsHolding(owner, blade), Is.True);

            em.DeleteEntity(blade);
            Assert.That(actions.GetActions(owner).Any(a => a.Id == actionId), Is.False);
            Assert.That(equipment.UsableSelections(Selected(), "Passenger", session), Is.Empty);

            em.EventBus.RaiseEvent(EventSource.Local, new RoundRestartCleanupEvent());
            Assert.That(equipment.Apply(other, Selected("back"), "Passenger", session), Is.Empty);
            Assert.That(inventory.TryGetSlotEntity(other, "back", out var next), Is.True);
            Assert.That(em.GetComponent<CrimsonSunComponent>(next!.Value).Action, Is.Not.Null);
        });
        await pair.CleanReturnAsync();
    }
}
