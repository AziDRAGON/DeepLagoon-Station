using System.Linq;
using Content.Server.Abilities.Mime;
using Content.Server.CartridgeLoader;
using Content.Server.Database;
using Content.Server.Explosion.Components;
using Content.Server.GameTicking;
using Content.Server.Preferences.Managers;
using Content.Server.Station.Systems;
using Content.Server._DeepLagoon.CrashRecovery;
using Content.Shared._NF.Bank.Components;
using Content.Shared.CCVar;
using Content.Shared.GameTicking;
using Content.Shared.Implants.Components;
using Content.Shared.Inventory;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Systems;
using Content.Shared.Paper;
using Content.Shared.PDA;
using Content.Shared.Preferences;
using Content.Shared.Preferences.Loadouts;
using Content.Shared.Speech.Muting;
using Moq;
using Robust.Server.Console;
using Robust.Shared.Console;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Network;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class StartingInstallationFlowTests
{
    [TestPrototypes]
    private const string StationMap = """
        - type: gameMap
          id: TestInstallationMap
          mapName: TestInstallationMap
          mapPath: /Maps/Test/empty.yml
          minPlayers: 0
          stations:
            Empty:
              stationProto: StandardNanotrasenStation
              components:
              - type: StationNameSetup
                mapNameTemplate: "Empty"
              - type: StationJobs
                availableJobs:
                  Contractor: [-1, -1]
        """;

    [TestCase(false)]
    [TestCase(true)]
    public async Task SavedSelectionsSurviveJoiningAndReconnecting(bool lateJoin)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var server = pair.Server;
        var entities = server.EntMan;
        var ticker = server.System<GameTicker>();
        var player = pair.Player!;
        var user = player.UserId;
        var name = player.Name;
        var prefs = server.ResolveDependency<IServerPreferencesManager>();
        var database = server.ResolveDependency<IServerDbManager>();
        var recovery = server.System<CrashRecoverySystem>();
        var scope = "test" + Guid.NewGuid().ToString("N");
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(RecoveryCVars.Scope, scope);
            server.CfgMan.SetCVar(RecoveryCVars.Enabled, true);
        });
        await PoolManager.WaitUntil(server, () => recovery.Ready, 3600);

        EntityUid body = default;
        EntityUid station = default;
        EntityUid pda = default;
        EntityUid[] programs = [];
        EntityUid[] implants = [];
        EntityUid[] devices = [];
        long initial = 0;
        const long price = 4 * 1000 + 5000 + 5000;
        string Id(EntityUid uid) => entities.GetComponent<MetaDataComponent>(uid).EntityPrototype!.ID;
        HumanoidCharacterProfile Saved() => (HumanoidCharacterProfile) database
            .GetPlayerPreferencesAsync(user, default).GetAwaiter().GetResult()!.SelectedCharacter;
        await server.WaitAssertion(() =>
        {
            var profile = HumanoidCharacterProfile.DefaultWithSpecies("Human").WithJobPriority("Contractor", JobPriority.High);
            var role = new RoleLoadout("JobContractor");
            role.SelectedLoadouts["ContractorPDA"] = [new() { Prototype = "ContractorClearNFPDA" }];
            role.SelectedLoadouts["ContractorCartridge"] =
            [
                new() { Prototype = "ContractorAppraisalCartridge" },
                new() { Prototype = "ContractorNetProbeCartridge" },
                new() { Prototype = "ContractorMedTekCartridge" },
                new() { Prototype = "ContractorLogProbeCartridge" },
            ];
            role.SelectedLoadouts["ContractorImplanter"] =
            [
                new() { Prototype = "ContractorMedicalTrackingImplanter" },
                new() { Prototype = "ContractorMimePowersImplanter" },
            ];
            role.SelectedLoadouts["ContractorUtility"] = [new() { Prototype = "ContractorBible" }];
            role.BackpackLayout["loadout/ContractorAppraisalCartridge/0/AppraisalCartridge"] = new(false, 0, 0, 0);
            prefs.SetProfile(user, prefs.GetPreferences(user).SelectedCharacterIndex,
                profile.WithLoadout(role), authoritative: false, persist: true).GetAwaiter().GetResult();
            var stored = Saved();
            initial = stored.BankBalance;
            Assert.That(stored.Loadouts["JobContractor"].SelectedLoadouts["ContractorImplanter"], Has.Count.EqualTo(2));
            Assert.That(stored.Loadouts["JobContractor"].SelectedLoadouts["ContractorCartridge"], Has.Count.EqualTo(4));
            Assert.That(SharedGameTicker.PreferredEquipmentJob(ticker.GetPlayerProfile(player)), Is.EqualTo("Contractor"));
            prefs.SendPreferences(player);
            server.CfgMan.SetCVar(CCVars.GameMap, "TestInstallationMap");
            ticker.SetGamePreset("sandbox");
            if (!lateJoin)
            {
                ticker.ToggleReady(player, true);
                Assert.That(ticker.PlayerGameStatuses[user], Is.EqualTo(PlayerGameStatus.ReadyToPlay));
            }
            ticker.StartRound(force: true);
            Assert.That(ticker.RunLevel, Is.EqualTo(GameRunLevel.InRound));
            station = server.System<StationSystem>().GetStations().Single();
            if (lateJoin)
                Assert.That(player.AttachedEntity, Is.Null);
        });
        await pair.RunTicksSync(8);
        await server.WaitAssertion(() =>
        {
            if (lateJoin)
                server.ResolveDependency<IServerConsoleHost>().ExecuteCommand(player, $"joingame Contractor {entities.GetNetEntity(station)}");
            Assert.That(ticker.PlayerGameStatuses[user], Is.EqualTo(PlayerGameStatus.JoinedGame));
            body = player.AttachedEntity!.Value;
            Assert.That(entities.System<InventorySystem>().TryGetSlotEntity(body, "id", out var id), Is.True);
            pda = id!.Value;
            Assert.That(Id(pda), Is.EqualTo("ClearNFPDA"));
            Assert.That(entities.GetComponent<PdaComponent>(pda).ContainedId, Is.Not.Null);
            programs = server.System<CartridgeLoaderSystem>().GetInstalled(pda).ToArray();
            implants = entities.GetComponent<ImplantedComponent>(body).ImplantContainer.ContainedEntities.ToArray();
            devices = Devices();
            foreach (var program in new[] { "AppraisalCartridge", "NetProbeCartridge", "MedTekCartridge", "LogProbeCartridge" })
            {
                Assert.That(programs.Count(uid => Id(uid) == program), Is.EqualTo(1), program);
                Assert.That(Bag().Select(Id), Does.Not.Contain(program));
            }
            var tracker = implants.Single(uid => Id(uid) == "MedicalTrackingImplant");
            Assert.That(entities.GetComponent<RattleComponent>(tracker).RadioChannel.Id, Is.EqualTo("Medical"));
            var mime = implants.Single(uid => Id(uid) == "MimePowersImplant");
            Assert.That(entities.GetComponent<SubdermalImplantComponent>(mime).Permanent, Is.True);
            Assert.That(server.System<SharedContainerSystem>().CanRemove(mime,
                entities.GetComponent<ImplantedComponent>(body).ImplantContainer), Is.False);
            Assert.That(entities.GetComponent<MimePowersComponent>(body).PreventWriting, Is.True);
            Assert.That(entities.HasComponent<MutedComponent>(body), Is.True);
            Assert.That(entities.GetComponent<MimePowersComponent>(body).InvisibleWallActionEntity, Is.Not.Null);
            Assert.That(entities.HasComponent<BlockWritingComponent>(body), Is.True);
            Assert.That(implants.Select(Id), Does.Not.Contain("BibleUserImplant"));
            Assert.That(devices.Select(Id), Is.EquivalentTo(new[] { "MedicalTrackingImplanter", "MimePowersImplanter", "BibleUserImplanter" }));
            foreach (var device in devices)
                Assert.That(entities.GetComponent<ImplanterComponent>(device).ImplanterSlot.HasItem, Is.EqualTo(Id(device) == "BibleUserImplanter"));
            Check();
            server.System<StationSpawningSystem>().FinishDeferredStartingGear(body);
            // Capture the expected rejection without making the test console treat it as an unhandled error.
            var shell = new Mock<IConsoleShell>();
            shell.SetupGet(s => s.Player).Returns(player);
            server.ResolveDependency<IServerConsoleHost>().AvailableCommands["joingame"]
                .Execute(shell.Object, "", ["Contractor", entities.GetNetEntity(station).ToString()]);
            shell.Verify(s => s.WriteError(It.Is<string>(msg => msg.Contains("not in the lobby"))), Times.Once);
            Check();
        });

        EntityUid[] Bag() => server.System<StationSpawningSystem>().GetBackpackStorage(body)!.Value.Comp.Container.ContainedEntities.ToArray();
        EntityUid[] Devices() => Bag().Where(uid => entities.HasComponent<ImplanterComponent>(uid)).ToArray();
        void Check()
        {
            Assert.That(server.PlayerMan.Sessions.Single().AttachedEntity, Is.EqualTo(body));
            Assert.That(ticker.PlayersJoinedRoundNormally, Is.EqualTo(1));
            Assert.That(server.System<CartridgeLoaderSystem>().GetInstalled(pda), Is.EquivalentTo(programs));
            Assert.That(entities.GetComponent<ImplantedComponent>(body).ImplantContainer.ContainedEntities, Is.EquivalentTo(implants));
            Assert.That(Devices(), Is.EquivalentTo(devices));
            Assert.That(entities.GetComponent<BankAccountComponent>(body).Balance, Is.EqualTo(initial - price));
            var stored = Saved();
            Assert.That(stored.BankBalance, Is.EqualTo(initial - price));
            var role = stored.Loadouts["JobContractor"];
            Assert.That(role.SelectedLoadouts["ContractorImplanter"], Has.Count.EqualTo(2));
            Assert.That(role.SelectedLoadouts["ContractorCartridge"], Has.Count.EqualTo(4));
            Assert.That(role.BackpackLayout.Keys, Does.Contain("loadout/ContractorAppraisalCartridge/0/AppraisalCartridge"));
        }

        await pair.RunTicksSync(12);
        await pair.Client.WaitPost(() => pair.Client.ResolveDependency<IClientNetManager>().ClientDisconnect("test"));
        await pair.RunTicksSync(10);
        await server.WaitAssertion(() => Assert.That(server.PlayerMan.Sessions, Is.Empty));
        pair.Client.SetConnectTarget(server);
        await pair.Client.WaitPost(() => pair.Client.ResolveDependency<IClientNetManager>().ClientConnect(null!, 0, name));
        await pair.RunTicksSync(35);
        await server.WaitAssertion(Check);
        await pair.Client.WaitAssertion(() => Assert.That(pair.Client.AttachedEntity, Is.Not.Null));

        RecoveryIncident snapshot = default!;
        await PoolManager.WaitUntil(server, async () =>
        {
            snapshot = await database.ReadCrashRecovery(scope, recovery.RunIdentity);
            return snapshot.Assets.Count(asset => asset.Location == RecoveryLocation.Carried &&
                asset.BodyPath is [ImplanterComponent.ImplantSlotId] &&
                asset.Prototype is "MimePowersImplant" or "MedicalTrackingImplant" && asset.Data.Length > 0) == 2;
        }, 1200);
        await server.WaitAssertion(() =>
        {
            Assert.That(snapshot.Purchases.Count(p => p.Amount == price), Is.EqualTo(1));
            var saved = snapshot.Assets.Where(asset => asset.Location == RecoveryLocation.Carried &&
                asset.BodyPath is [ImplanterComponent.ImplantSlotId] &&
                asset.Prototype is "MimePowersImplant" or "MedicalTrackingImplant").ToArray();
            Assert.That(recovery.TryLoadRecoveryEntities(saved, out var loaded), Is.True);
            Assert.That(loaded!.Entities.Where(uid => entities.HasComponent<SubdermalImplantComponent>(uid)).Select(Id),
                Is.EquivalentTo(new[] { "MimePowersImplant", "MedicalTrackingImplant" }));
            var restored = entities.SpawnAtPosition("MobHuman", server.Transform(body).Coordinates);
            foreach (var implant in loaded.Entities.Where(uid => entities.HasComponent<SubdermalImplantComponent>(uid)))
                server.System<Content.Shared.Implants.SharedSubdermalImplantSystem>()
                    .ForceImplant(restored, implant, entities.GetComponent<SubdermalImplantComponent>(implant));
            Assert.That(entities.GetComponent<ImplantedComponent>(restored).ImplantContainer.ContainedEntities.Select(Id),
                Is.SupersetOf(new[] { "MimePowersImplant", "MedicalTrackingImplant" }));
            Assert.That(entities.HasComponent<MutedComponent>(restored), Is.True);
            Assert.That(entities.HasComponent<BlockWritingComponent>(restored), Is.True);
            server.System<MimePowersSystem>().BreakVow(body);
            Assert.That(entities.HasComponent<MutedComponent>(body), Is.False);
            Assert.That(entities.HasComponent<BlockWritingComponent>(body), Is.False);
            Assert.That(entities.GetComponent<MimePowersComponent>(body).Enabled, Is.False);
            Assert.That(entities.GetComponent<ImplantedComponent>(body).ImplantContainer.ContainedEntities, Is.EquivalentTo(implants));
            var tracker = entities.GetComponent<RattleComponent>(implants.Single(uid => Id(uid) == "MedicalTrackingImplant"));
            server.System<MobStateSystem>().ChangeMobState(body, MobState.Critical);
            var alerts = entities.GetComponent<RattleAlertCooldownComponent>(body).LastSent;
            Assert.That(alerts.ContainsKey(("Medical", tracker.CritMessage)), Is.True);
            server.System<MobStateSystem>().ChangeMobState(body, MobState.Dead);
            Assert.That(alerts.ContainsKey(("Medical", tracker.DeathMessage)), Is.True);
            TestContext.Out.WriteLine($"lateJoin={lateJoin}, debit={price}, programs=4, implants=2, preserved devices=3, reconnect and recovery OK");
        });
        // Pool cleanup restores recovery settings, which is only allowed outside a running round.
        await server.WaitAssertion(() =>
        {
            ticker.EndRound(forced: true);
            Assert.That(ticker.RunLevel, Is.EqualTo(GameRunLevel.PostRound));
        });
        await recovery.StopWorker();
        await pair.CleanReturnAsync();
    }
}
