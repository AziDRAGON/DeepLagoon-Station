using System;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using System.Reflection;
using Content.Client.Lobby;
using Content.Client.Lobby.UI;
using Content.Client.Lobby.UI.Loadouts;
using Robust.Client.UserInterface;
using Content.Server._DeepLagoon.Control;
using Content.Server.Database;
using Content.Shared._DeepLagoon.Loadouts;
using Content.Shared.Preferences;
using Content.Shared.Preferences.Loadouts;
using Robust.Shared.GameObjects;
using Robust.Shared.Network;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class PrivateLoadoutTests
{
    private const string Item = "TestPrivateCaptainCoat";
    private const string Group = "DLLoadoutPortableJukebox";

    [TestPrototypes]
    private const string Prototypes = """
        - type: loadout
          id: TestPrivateCaptainCoat
          personalPrivate: true
          personalItems: [ClothingOuterCoatCapTrench]
          personalCategory: Outer
          personalExclusive: true
          personalRequirements:
          - kind: CharacterJobRequirement
            jobs: [Captain]
        - type: loadout
          id: TestPrivateOtherCoat
          personalPrivate: true
          personalItems: [ClothingOuterCoatCapTrench]
          personalCategory: Outer
          personalExclusive: true
        """;

    private static HumanoidCharacterProfile Selected()
    {
        var role = new RoleLoadout(PersonalLoadoutSystem.Role);
        role.SelectedLoadouts[Group] = [new Loadout
        {
            Prototype = Item,
            Customization = new PersonalLoadoutCustomization { Name = "My coat", Color = "#114488" }
        }];
        return HumanoidCharacterProfile.DefaultWithSpecies("Human").WithLoadout(role);
    }

    [Test]
    public async Task ControlChangesReachOnlyOwnerAndRevokeAllSlots()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var server = pair.Server;
        var db = server.ResolveDependency<IServerDbManager>();
        var user = server.PlayerMan.Sessions.Single().UserId;
        var offline = new NetUserId(Guid.NewGuid());
        var profile = HumanoidCharacterProfile.DefaultWithSpecies("Human");
        foreach (var target in new[] { user, offline })
        {
            if (await db.GetPlayerPreferencesAsync(target, default) == null)
                await db.InitPrefsAsync(target, profile, default);
            await db.UpdatePlayerRecordAsync(target, target == user ? "LiveUser" : "OfflineUser", IPAddress.Loopback, null);
        }

        async Task Change(NetUserId target, bool grant, int revision)
        {
            var request = JsonSerializer.SerializeToElement(new
            {
                action = grant ? "grant" : "revoke", item = Item, uid = target.UserId,
                expected_revision = revision, actor_name = "Test operator", comment = "test", confirmed = true
            });
            Task operation = Task.CompletedTask;
            await server.WaitPost(() => operation = server.EntMan.System<ControlApiSystem>().PrivateLoadouts(request));
            await PoolManager.WaitUntil(server, () => operation.IsCompleted, 600);
            await operation;
            await pair.RunTicksSync(5);
        }

        HumanoidProfileEditor openEditor = null;

        async Task CheckClient(bool granted)
        {
            await pair.Client.WaitAssertion(() =>
            {
                if (openEditor == null)
                {
                    var ui = pair.Client.ResolveDependency<IUserInterfaceManager>();
                    var lobby = ui.GetUIController<LobbyUIController>();
                    lobby.OpenCharacterEditor();
                    openEditor = (HumanoidProfileEditor) typeof(LobbyUIController)
                        .GetField("_profileEditor", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(lobby)!;
                    openEditor.SetProfile(profile, openEditor.CharacterSlot);
                }
                using var live = JsonDocument.Parse(openEditor.CreateTguiProfileState("equipment", false).ToString());
                Assert.That(live.RootElement.GetProperty("equipment").GetProperty("items").EnumerateArray()
                    .Any(x => x.GetProperty("id").GetString() == Item), Is.EqualTo(granted), "Open editor must invalidate its cached catalog");
                var session = pair.Client.ResolveDependency<Robust.Client.Player.IPlayerManager>().LocalSession;
                var system = pair.Client.EntMan.System<PersonalLoadoutSystem>();
                Assert.That(system.Catalogue(profile, "Captain", session).Any(x => x.ID == Item), Is.EqualTo(granted));
                Assert.That(system.Catalogue(profile, "Captain", session).Any(x => x.ID == "TestPrivateOtherCoat"), Is.False);
                using var editor = new PersonalLoadoutEditor { TguiMode = true };
                editor.Refresh(profile, "Passenger", session);
                using var state = JsonDocument.Parse(editor.CreateTguiState().ToString());
                var matches = state.RootElement.GetProperty("items").EnumerateArray()
                    .Where(x => x.GetProperty("id").GetString() == Item).ToArray();
                Assert.That(matches.Length, Is.EqualTo(granted ? 1 : 0));
                if (granted)
                {
                    Assert.That(matches[0].GetProperty("allowed").GetBoolean(), Is.False);
                    Assert.That(matches[0].GetProperty("reason").GetString(), Is.Not.Empty);
                }
            });
        }

        await server.WaitAssertion(() =>
        {
            var prototypes = server.ResolveDependency<IPrototypeManager>();
            prototypes.Index<LoadoutGroupPrototype>(Group).Loadouts.Add(Item);
            var system = server.EntMan.System<PersonalLoadoutSystem>();
            Assert.That(system.CanUse(prototypes.Index<LoadoutPrototype>(Item), profile, "Captain", null, out _), Is.False);
            Assert.That(server.EntMan.System<PersonalLoadoutEquipSystem>()
                .UsableSelections(Selected(), "Captain", server.PlayerMan.Sessions.Single()), Is.Empty);
        });
        await CheckClient(false);
        await Change(offline, true, 0);
        await CheckClient(false);
        await Change(user, true, 1);
        await CheckClient(true);
        var details = await db.GetPrivateLoadoutDetails(Item, 0);
        Assert.That(details.Owners.Select(x => x.Uid), Is.EquivalentTo(new[] { user.UserId, offline.UserId }));
        Assert.That(details.History[0].OperatorName, Is.EqualTo("Test operator"));
        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await db.ChangePrivateLoadout(Item, new PrivateLoadoutEdit(user.UserId, false, 1, "stale", "")));
        await server.WaitAssertion(() =>
        {
            var session = server.PlayerMan.Sessions.Single();
            var equipment = server.EntMan.System<PersonalLoadoutEquipSystem>();
            Assert.That(equipment.UsableSelections(Selected(), "Captain", session).Single().Prototype.ID, Is.EqualTo(Item));
            Assert.That(equipment.UsableSelections(Selected(), "Passenger", session), Is.Empty);
        });
        for (var slot = 0; slot < 2; slot++)
            await db.SaveCharacterSlotAsync(offline, Selected(), slot);
        await Change(offline, false, 2);
        var saved = await db.GetPlayerPreferencesAsync(offline, default);
        Assert.That(saved!.Characters.Count, Is.EqualTo(2));
        foreach (var character in saved.Characters.Values.Cast<HumanoidCharacterProfile>())
        {
            var role = character.Loadouts[PersonalLoadoutSystem.Role];
            Assert.That(role.SelectedLoadouts.Values.SelectMany(x => x), Is.Empty);
            Assert.That(role.Customizations[Item].Name, Is.EqualTo("My coat"));
        }
        await pair.Client.WaitAssertion(() =>
        {
            pair.Client.ResolveDependency<IPrototypeManager>().Index<LoadoutGroupPrototype>(Group).Loadouts.Add(Item);
            openEditor!.SetProfile(Selected().WithName("Unsaved draft"), openEditor.CharacterSlot);
        });
        await Change(user, false, 3);
        await CheckClient(false);
        await server.WaitAssertion(() =>
        {
            var equipment = server.EntMan.System<PersonalLoadoutEquipSystem>();
            Assert.That(equipment.UsableSelections(Selected(), "Captain", server.PlayerMan.Sessions.Single()), Is.Empty);
            server.ResolveDependency<IPrototypeManager>().Index<LoadoutGroupPrototype>(Group).Loadouts.Remove(Item);
        });
        await pair.Client.WaitAssertion(() =>
        {
            Assert.That(openEditor!.Profile!.Name, Is.EqualTo("Unsaved draft"));
            var role = openEditor.Profile.Loadouts[PersonalLoadoutSystem.Role];
            Assert.That(role.SelectedLoadouts.Values.SelectMany(x => x), Is.Empty);
            Assert.That(role.Customizations[Item].Name, Is.EqualTo("My coat"));
            pair.Client.ResolveDependency<IPrototypeManager>().Index<LoadoutGroupPrototype>(Group).Loadouts.Remove(Item);
            pair.Client.ResolveDependency<IUserInterfaceManager>().WindowRoot.Children
                .OfType<CharacterEditorWindow>().Single().CloseConfirmed();
        });
        Assert.That(await db.GetPrivateLoadouts(user, default), Is.Empty);
        Assert.That((await db.GetPrivateLoadoutDetails(Item, 0)).History.Length, Is.EqualTo(4));

        // Disconnect while a grant is active. The old system must release access
        // before the client tears it down and resets its preferences.
        await Change(user, true, 4);
        PersonalLoadoutSystem previous = null;
        await pair.Client.WaitAssertion(() =>
        {
            previous = pair.Client.EntMan.System<PersonalLoadoutSystem>();
            Assert.That(previous.PrivateItems(user), Does.Contain(Item));
        });
        await pair.Disconnect();
        await pair.Client.WaitAssertion(() =>
        {
            Assert.That(previous.PrivateItems(user), Is.Empty);
            Assert.That(pair.Client.ResolveDependency<IClientPreferencesManager>().Preferences, Is.Null);
        });
        await pair.CleanReturnAsync();
    }
}
