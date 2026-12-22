using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Content.Client._NF.CryoSleep;
using Content.Client._NF.LateJoin.Windows;
using Content.Client.Lobby;
using Content.Client.Lobby.UI;
using Content.Server._NF.Bank;
using Content.Server._NF.CryoSleep;
using Content.Server.Administration.Managers;
using Content.Server.GameTicking;
using Content.Server.Preferences.Managers;
using Content.Server.Station.Systems;
using Content.Shared._NF.CCVar;
using Content.Shared.GameTicking;
using Content.Shared.Ghost;
using Content.Shared.Preferences;
using Robust.Client.State;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Server.Console;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Localization;
using Robust.Shared.Network;
using Robust.Shared.Asynchronous;
using static Content.Shared._NF.CryoSleep.SharedCryoSleepSystem;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class CryoCharacterSwitchTests
{
    [TestPrototypes]
    private const string Station = """
        - type: entity
          id: TestCryoCharacterStation
          components:
          - type: StationData
          - type: StationSpawning
          - type: StationJobs
            availableJobs: {}
        """;

    [TestCase(true)]
    [TestCase(false)]
    public async Task SwitchThroughLobbyAndWakeOriginal(bool createAfterSleep)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { InLobby = true, Destructive = true });
        var map = await pair.CreateTestMap();
        var server = pair.Server;
        var client = pair.Client;
        var em = server.EntMan;
        var player = pair.Player!;
        var user = player.UserId;
        var preferences = server.ResolveDependency<IServerPreferencesManager>();
        var console = server.ResolveDependency<IServerConsoleHost>();
        var ticker = server.System<GameTicker>();
        var cryo = server.System<CryoSleepSystem>();

        EntityUid station = default, pod = default, a = default, b = default, bag = default, item = default;
        int first = -1, second = -1;
        string join = null;
        Guid wake = default;
        CryoCharacterListResponse list = null;
        long balance = 0;

        await server.WaitAssertion(() =>
        {
            server.ResolveDependency<IAdminManager>().DeAdmin(player);
            server.CfgMan.SetCVar(NFCCVars.CryoExpirationTime, 0.1f);
            server.CfgMan.SetCVar(NFCCVars.RespawnCryoFirstTime, 0.5f);
            server.CfgMan.SetCVar(NFCCVars.RespawnTime, 0.5f);
            var prefs = preferences.GetPreferences(user);
            first = prefs.SelectedCharacterIndex;
            second = first == 0 ? 1 : 0;
            void Save(int slot, HumanoidCharacterProfile character)
            {
                var save = preferences.SetProfile(user, slot, character);
                server.ResolveDependency<ITaskManager>().BlockWaitOnTask(save);
                save.GetAwaiter().GetResult();
            }

            var profile = HumanoidCharacterProfile.DefaultWithSpecies("Human").WithName("Alex Smith");
            Save(first, profile);
            if (!createAfterSleep)
                Save(second, profile.WithName("Robin Smith"));
            preferences.SendPreferences(player);
            ticker.SetGamePreset("sandbox");
            ticker.StartRound(force: true);
            station = em.Spawn("TestCryoCharacterStation", MapCoordinates.Nullspace);
            server.System<StationSystem>().AddGridToStation(station, map.Grid);
            server.System<StationJobsSystem>().TryAdjustJobSlot(station, "Contractor", 3, createSlot: true);
            em.SpawnAttachedTo("SpawnPointLatejoin", map.GridCoords);
            pod = em.SpawnAttachedTo("MachineCryoSleepPod", map.GridCoords);
            join = $"joingame Contractor {em.GetNetEntity(station)}";
            console.ExecuteCommand(player, join);
            Assert.That(player.AttachedEntity, Is.Not.Null, "Ordinary late join");
            a = player.AttachedEntity.Value;
            var storage = server.System<StationSpawningSystem>().GetBackpackStorage(a)!.Value;
            bag = storage.Owner;
            item = storage.Comp.StoredItems.Keys.First();
            Assert.That(server.System<BankSystem>().TryGetCharacter(player, out _, out var account, out var slot), Is.True);
            Assert.That(slot, Is.EqualTo(first));
            Assert.That(server.System<BankSystem>().TryBankWithdraw(a, 123), Is.True);
            balance = account.BankBalance - 123;
        });
        await pair.RunTicksSync(10);

        async Task Sleep(EntityUid body)
        {
            await server.WaitAssertion(() =>
            {
                Assert.That(cryo.InsertBody(body, em.GetComponent<CryoSleepComponent>(pod), false), Is.True);
                cryo.AcceptCryoSleep(body, pod);
                cryo.AcceptCryoSleep(body, pod);
                Assert.That(em.HasComponent<GhostComponent>(player.AttachedEntity), Is.True);
                console.ExecuteCommand(player, "ghostrespawn");
                Assert.That(player.AttachedEntity, Is.Not.Null, "Cooldown must still apply");
            });
            await pair.RunTicksSync(80);
            await server.WaitAssertion(() =>
            {
                console.ExecuteCommand(player, "ghostrespawn");
                Assert.That(ticker.CanWakeFromCryoLobby(player), Is.True);
            });
            await pair.RunTicksSync(10);
        }

        async Task OpenList()
        {
            await client.WaitAssertion(() =>
            {
                list = null;
                client.System<CryoLobbySystem>().CharacterListReceived += Receive;
                var state = (LobbyState)client.ResolveDependency<IStateManager>().CurrentState;
                Press(state.Lobby!.ReadyButton);
            });
            await pair.RunTicksSync(10);
            await client.WaitAssertion(() =>
            {
                client.System<CryoLobbySystem>().CharacterListReceived -= Receive;
                Assert.That(list, Is.Not.Null);
            });

            void Receive(CryoCharacterListResponse reply) => list = reply;
        }

        await Sleep(a);
        await client.WaitPost(() =>
        {
            var prefs = client.ResolveDependency<IClientPreferencesManager>();
            prefs.UpdateCharacter(((HumanoidCharacterProfile)prefs.Preferences!.SelectedCharacter).WithName("Taylor Smith"), first);
        });
        await pair.RunTicksSync(10);
        await server.WaitAssertion(() =>
        {
            Assert.That(preferences.GetPreferences(user).SelectedCharacter.Name, Is.EqualTo("Taylor Smith"));
            Assert.That(cryo.GetCharacterSpawnBlock(user, first), Is.EqualTo("cryo-character-already-stored"));
            console.ExecuteCommand(player, join);
            Assert.That(player.AttachedEntity, Is.Null);
            Assert.That(cryo.GetCharacterSpawnBlock(user, second), Is.Null);
        });

        if (createAfterSleep)
        {
            var prefs = client.ResolveDependency<IClientPreferencesManager>();
            Control Root() => client.ResolveDependency<IUserInterfaceManager>().WindowRoot;
            Button CreateButton() => Descendants(Root()).OfType<Button>()
                .Single(button => button.Text == Loc.GetString("cryo-picker-create"));

            var limit = 0;
            await client.WaitPost(() =>
            {
                limit = prefs.Settings!.MaxCharacterSlots;
                prefs.Settings.MaxCharacterSlots = prefs.Preferences!.Characters.Count;
            });
            await OpenList();
            await client.WaitAssertion(() =>
            {
                var full = CreateButton();
                Assert.That(full.Disabled, Is.True);
                Press(full);
                Assert.That(prefs.Preferences!.Characters, Has.Count.EqualTo(1));
                Assert.That(prefs.Preferences.SelectedCharacterIndex, Is.EqualTo(first));
                prefs.Settings!.MaxCharacterSlots = limit;
            });

            await OpenList();
            await client.WaitAssertion(() =>
            {
                Assert.That(list.SpawnableSlots, Is.Empty);
                var original = prefs.Preferences!.Characters[first];
                var create = CreateButton();
                Assert.That(create.Disabled, Is.False);
                Press(create);
                Press(create);
                Assert.That(prefs.Preferences.Characters, Has.Count.EqualTo(2));
                Assert.That(prefs.Preferences.Characters[first], Is.SameAs(original));
                Assert.That(prefs.Preferences.SelectedCharacterIndex, Is.EqualTo(second));
                var editor = Descendants(Root()).OfType<HumanoidProfileEditor>().Single();
                Assert.That(editor.CharacterSlot, Is.EqualTo(second));
                Assert.That(editor.Profile!.Name, Is.EqualTo(prefs.Preferences.SelectedCharacter.Name));
            });
            await pair.RunTicksSync(10);
            await server.WaitAssertion(() =>
            {
                var saved = preferences.GetPreferences(user);
                Assert.That(saved.SelectedCharacterIndex, Is.EqualTo(second));
                Assert.That(saved.Characters[first].Name, Is.EqualTo("Taylor Smith"));
                Assert.That(saved.Characters, Has.Count.EqualTo(2));
                Assert.That(em.GetComponent<MetaDataComponent>(a).EntityPaused, Is.True);
                Assert.That(player.AttachedEntity, Is.Null);
            });

            await client.WaitAssertion(() =>
            {
                var editor = Descendants(Root()).OfType<HumanoidProfileEditor>().Single();
                // Use a fixed species and save through the editor with A's name.
                editor.SetProfile(HumanoidCharacterProfile.DefaultWithSpecies("Human").WithName("Robin Smith"), editor.CharacterSlot);
                Assert.That(editor.HandleTguiProfileAction("name", "{\"value\":\"Alex Smith\"}"), Is.True);
                Assert.That(editor.HandleTguiProfileAction("save", "{}"), Is.True);
                Assert.That(editor.HandleTguiProfileAction("setup/close", "{}"), Is.True);
            });
            await pair.RunTicksSync(10);
            await server.WaitAssertion(() =>
            {
                var saved = preferences.GetPreferences(user);
                Assert.That(saved.Characters[first].Name, Is.EqualTo("Taylor Smith"));
                Assert.That(saved.Characters[second].Name, Is.EqualTo("Alex Smith"));
                Assert.That(saved.SelectedCharacterIndex, Is.EqualTo(second));
            });
        }

        await OpenList();
        await client.WaitAssertion(() =>
        {
            var stored = list.Characters.Single();
            Assert.That(stored.Slot, Is.EqualTo(first));
            wake = stored.Id;
            Assert.That(list.SpawnableSlots, Is.EquivalentTo(new[] { second }));
            var ui = client.ResolveDependency<IUserInterfaceManager>();
            var prefs = client.ResolveDependency<IClientPreferencesManager>();
            var label = Loc.GetString("cryo-picker-join", ("slot", second + 1), ("name", prefs.Preferences!.Characters[second].Name));
            var button = Descendants(ui.WindowRoot).OfType<Button>().Single(button => button.Text == label);
            Press(button);
            Press(button);
            Assert.That(ui.WindowRoot.Children.OfType<PickerWindow>().Count(), Is.EqualTo(1));
            Assert.That(prefs.Preferences.SelectedCharacterIndex, Is.EqualTo(second));
        });
        await pair.RunTicksSync(10);
        await server.WaitAssertion(() =>
        {
            Assert.That(preferences.GetPreferences(user).SelectedCharacterIndex, Is.EqualTo(second));
            console.ExecuteCommand(player, join);
            Assert.That(player.AttachedEntity, Is.Not.Null.And.Not.EqualTo(a));
            b = player.AttachedEntity.Value;
            Assert.That(server.System<BankSystem>().TryGetCharacter(player, out _, out var other, out var slot), Is.True);
            Assert.That(slot, Is.EqualTo(second));
            Assert.That(other.BankBalance, Is.Not.EqualTo(balance));
            Assert.That(em.GetComponent<MetaDataComponent>(a).EntityPaused, Is.True);
            Assert.That(em.GetComponent<TransformComponent>(item).ParentUid, Is.EqualTo(bag));
            Assert.That(cryo.GetCharacterSpawnBlock(user, second), Is.Not.Null);
        });
        await pair.RunTicksSync(10);
        await client.WaitPost(() => client.System<CryoLobbySystem>().Wakeup(wake));
        await pair.RunTicksSync(10);
        await server.WaitAssertion(() => Assert.That(player.AttachedEntity, Is.EqualTo(b)));
        if (createAfterSleep)
        {
            var name = player.Name;
            var network = client.ResolveDependency<IClientNetManager>();
            await client.WaitPost(() => network.ClientDisconnect("Cryosleep reconnect"));
            await pair.RunTicksSync(20);
            client.SetConnectTarget(server);
            await client.WaitPost(() => network.ClientConnect(null!, 0, name));
            await pair.RunTicksSync(30);
            await server.WaitAssertion(() =>
            {
                player = server.PlayerMan.Sessions.Single();
                server.ResolveDependency<IAdminManager>().DeAdmin(player);
                Assert.That(player.UserId, Is.EqualTo(user));
                Assert.That(player.AttachedEntity, Is.EqualTo(b));
            });
        }
        await Sleep(b);
        if (!createAfterSleep)
        {
            // Even knowing the exact wake-up token must not let a second account take A.
            var stranger = await server.AddDummySession();
            await pair.RunTicksSync(20);
            await server.WaitAssertion(() =>
            {
                Assert.That(ticker.CanWakeFromCryoLobby(stranger), Is.True);
                typeof(CryoSleepSystem).GetMethod("OnCharacterWakeupRequest", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(cryo, [new CryoCharacterWakeupRequest { Id = wake }, new EntitySessionEventArgs(stranger)]);
                Assert.That(stranger.AttachedEntity, Is.Null);
                Assert.That(em.GetComponent<MetaDataComponent>(a).EntityPaused, Is.True);
            });
        }

        await OpenList();
        await client.WaitAssertion(() =>
        {
            Assert.That(list.Characters, Has.Count.EqualTo(2));
            Assert.That(list.SpawnableSlots, Is.Empty);
            var original = list.Characters.Single(entry => entry.Slot == first);
            Assert.That(original.Id, Is.EqualTo(wake));
            if (createAfterSleep)
                Assert.That(list.Characters.Single(entry => entry.Slot == second).Name, Is.EqualTo(original.Name));
            var name = Loc.GetString("cryo-picker-profile", ("slot", first + 1), ("name", original.Name));
            var label = Loc.GetString("cryo-picker-wake", ("name", name));
            var root = client.ResolveDependency<IUserInterfaceManager>().WindowRoot;
            var button = Descendants(root).OfType<Button>().Single(button => button.Text == label);
            Press(button);
            Press(button);
        });
        await pair.RunTicksSync(10);
        await server.WaitAssertion(() =>
        {
            Assert.That(player.AttachedEntity, Is.EqualTo(a));
            Assert.That(em.GetComponent<MetaDataComponent>(b).EntityPaused, Is.True);
            Assert.That(em.GetComponent<TransformComponent>(bag).ParentUid, Is.EqualTo(a));
            Assert.That(em.GetComponent<TransformComponent>(item).ParentUid, Is.EqualTo(bag));
            Assert.That(em.GetComponent<MetaDataComponent>(item).EntityPaused, Is.False);
            Assert.That(server.System<BankSystem>().TryGetCharacter(player, out _, out var account, out var slot), Is.True);
            Assert.That(slot, Is.EqualTo(first));
            Assert.That(account.BankBalance, Is.EqualTo(balance));
            Assert.That(ticker.PlayersJoinedRoundNormally, Is.EqualTo(2));
            Assert.That(em.EntityQuery<CryoTrackedCharacterComponent>(includePaused: true).Count(), Is.EqualTo(2));
            Assert.That(cryo.HasCryosleepingBody(user), Is.True);
        });
        await pair.CleanReturnAsync();
    }

    private static IEnumerable<Control> Descendants(Control root) =>
        root.Children.SelectMany(child => new[] { child }.Concat(Descendants(child)));

    private static void Press(BaseButton button)
    {
        var pressed = (Action<BaseButton.ButtonEventArgs>)typeof(BaseButton)
            .GetField(nameof(BaseButton.OnPressed), BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(button)!;
        pressed(new BaseButton.ButtonEventArgs(button, null!));
    }
}
