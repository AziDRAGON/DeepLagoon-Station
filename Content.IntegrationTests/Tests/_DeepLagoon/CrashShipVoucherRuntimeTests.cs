#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.CrashRecovery;
using Content.Server._DeepLagoon.PersonalStorage;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Server._NF.Bank;
using Content.Server._NF.Shipyard.Systems;
using Content.Server.Database;
using Content.Server.GameTicking;
using Content.Server.Mind;
using Content.Server.Power.Components;
using Content.Server.Preferences.Managers;
using Content.Server.Station.Systems;
using Content.Shared._DeepLagoon.ShuttleParking;
using Content.Shared._Mono.Ships.Components;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared._NF.Shipyard.Prototypes;
using Content.Shared.Access.Components;
using Content.Shared.Interaction;
using Content.Shared.Roles;
using Content.Shared.Station.Components;
using Microsoft.EntityFrameworkCore;
using Robust.Shared.Asynchronous;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Network;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class CrashShipVoucherRuntimeTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Complete<T>(ITaskManager tasks, Task<T> task) { tasks.BlockWaitOnTask(task); return task.GetAwaiter().GetResult(); }

    [TestCase(true)]
    [TestCase(false)]
    public async Task CrashCreatesNoAutomaticShipsAndManualRequestUsesFreeNativeConsole(bool insurance)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false, InLobby = true });
        var server = pair.Server; var e = server.EntMan; var world = await pair.CreateTestMap();
        var session = await server.AddDummySession("manual_ship_owner");
        var prefs = server.ResolveDependency<IServerPreferencesManager>();
        await PoolManager.WaitUntil(server, () => prefs.TryGetCachedPreferences(session.UserId, out _));
        var db = server.ResolveDependency<IServerDbManager>(); var tasks = server.ResolveDependency<ITaskManager>();
        var scope = "manualship" + Guid.NewGuid().ToString("N"); var source = Guid.NewGuid();
        var identity = Guid.NewGuid(); var model = Guid.NewGuid();
        var recovery = e.System<CrashRecoverySystem>(); var compensation = e.System<CrashShipRecoverySystem>(); var parking = e.System<ParkingSystem>();
        var ticker = e.System<GameTicker>();
        var runLevel = typeof(GameTicker).GetField("_runLevel", Private)!;
        var store = (ParkingStore)typeof(ParkingSystem).GetField("_store", Private)!.GetValue(parking)!;
        EntityUid actor = default, console = default, card = default, dock = default;
        EconomyAccount account = default!;
        await server.WaitAssertion(() =>
        {
            account = Complete(tasks, db.ReadEconomyAccountAsync(session.UserId.UserId, prefs.GetPreferences(session.UserId).SelectedCharacterIndex));
            var backend = typeof(ServerDbManager).GetField("_db", Private)!.GetValue(db)!;
            var options = (Func<DbContextOptions<SqliteServerDbContext>>)typeof(ServerDbSqlite).GetField("_options", Private)!.GetValue(backend)!;
            using (var context = new SqliteServerDbContext(options()))
            {
                var now = DateTime.UtcNow.AddHours(-1);
                Complete(tasks, CrashRecoveryOperations.Boot(context, scope, source, now));
                tasks.BlockWaitOnTask(CrashRecoveryOperations.Write(context, scope, source, [], [], now, round: 203));
                Complete(tasks, PersonalStorageOperations.RegisterShip(context, scope, source,
                    new(model, session.UserId.UserId, account.Profile, "Wyvern_mini", "Lost model", "Syndicate", true,
                        identity, source, Revision: 1, OriginalPrice: insurance ? 535787 : 0)));
            }
            server.CfgMan.SetCVar(RecoveryCVars.Scope, scope); server.CfgMan.SetCVar(RecoveryCVars.Enabled, insurance);
            var maps = e.System<SharedMapSystem>();
            var tile = new Tile(server.ResolveDependency<ITileDefinitionManager>()["Plating"].TileId);
            for (var x = 0; x < 3; x++) maps.SetTile(world.Grid, new Vector2i(x, 0), tile);
            var station = e.SpawnEntity("StandardFrontierOutpost", MapCoordinates.Nullspace);
            e.EnsureComponent<StationDataComponent>(station); e.System<StationSystem>().AddGridToStation(station, world.Grid);
            actor = e.SpawnEntity("MobHumanDummy", world.GridCoords.Offset(new Vector2(.5f)));
            var mind = e.System<MindSystem>().GetOrCreateMind(session.UserId);
            e.System<MindSystem>().TransferTo(mind.Owner, actor);
            e.System<SharedRoleSystem>().MindAddJobRole(mind.Owner, silent: true, jobPrototype: "Contractor");
            server.PlayerMan.SetAttachedEntity(session, actor);
            var bank = e.EnsureComponent<BankCharacterComponent>(actor); bank.User = session.UserId.UserId; bank.Profile = account.Profile; bank.Slot = account.Slot;
            recovery.RegisterBody(actor, session.UserId.UserId, account.Profile, account.Slot);
            console = e.SpawnEntity("ComputerShuttleParking", world.GridCoords.Offset(new Vector2(1.5f, .5f)));
            e.RemoveComponent<ApcPowerReceiverComponent>(console);
            e.System<Robust.Shared.Physics.Systems.SharedPhysicsSystem>().SetCanCollide(console, false);
            card = e.SpawnEntity("PassengerIDCard", world.GridCoords);
            e.GetComponent<IdCardComponent>(card).FullName = e.GetComponent<MetaDataComponent>(actor).EntityName;
            Assert.That(e.System<SharedContainerSystem>().Insert(card, e.GetComponent<ParkingConsoleComponent>(console).Card.ContainerSlot!), Is.True);
            dock = e.SpawnEntity("AirlockShuttle", world.GridCoords.Offset(new Vector2(2.5f, .5f)));
        });
        await PoolManager.WaitUntil(server, () => recovery.Ready &&
            ((Task)typeof(ParkingSystem).GetField("_compensationIndex", Private)!.GetValue(parking)!).IsCompleted, 3600);
        string backup = "";
        await server.WaitAssertion(() =>
        {
            Assert.That(store.LatestCompensationCrashRound(), Is.EqualTo(203));
            backup = store.ShuttleBackups(session.UserId.UserId, []).Single().Backup.Id;
            ((Dictionary<Guid, EntityUid>)typeof(CrashShipRecoverySystem).GetField("_candidates", Private)!.GetValue(compensation)!)[session.UserId.UserId] = actor;
            Assert.That(store.Slots(session.UserId.UserId), Is.Empty);
        });
        await pair.RunTicksSync(30);
        await server.WaitAssertion(() =>
        {
            Assert.That(e.EntityQuery<RecoveryShipVoucherComponent>(true), Is.Empty);
            Assert.That(e.EntityQuery<RecoveryShipIdentityComponent>(true), Is.Empty);
            Assert.That(store.Slots(session.UserId.UserId), Is.Empty);
            var legacy = e.SpawnEntity("DLRecoveryShipVoucher", world.GridCoords);
            var yard = e.SpawnEntity("ComputerShipyardExpedition", world.GridCoords);
            var ev = new AfterInteractEvent(actor, legacy, yard, world.GridCoords, true); e.EventBus.RaiseLocalEvent(legacy, ev);
            Assert.That(ev.Handled, Is.True); Assert.That(e.System<ShipyardSystem>().PendingShuttlePreparations, Is.Zero);
            e.DeleteEntity(legacy); e.DeleteEntity(yard);
            Assert.That(ticker.RunLevel, Is.EqualTo(GameRunLevel.PreRoundLobby));
            runLevel.SetValue(ticker, GameRunLevel.InRound);
        });
        Task<object> reserve = null!;
        await server.WaitAssertion(() => reserve = parking.ReserveShuttleCompensation(session.UserId.UserId, backup));
        await PoolManager.WaitUntil(server, () => reserve.IsCompleted, 3600);
        Task redeem = null!;
        await server.WaitAssertion(() =>
        {
            using var result = JsonDocument.Parse(JsonSerializer.Serialize(reserve.GetAwaiter().GetResult()));
            Assert.That(result.RootElement.GetProperty("state").GetString(), Is.EqualTo("reserved"));
            Assert.That(result.RootElement.GetProperty("kind").GetString(), Is.EqualTo("model"));
            Assert.That(e.EntityQuery<ParkingShuttleComponent>(true).Any(ship => ship.Identity == identity), Is.False, "The command prepares data only.");
            var slot = store.Slots(session.UserId.UserId).Single();
            var context = typeof(ParkingSystem).GetMethod("GetContext", Private)!.Invoke(parking, [console, actor]); Assert.That(context, Is.Not.Null);
            var shift = (Guid)typeof(ParkingSystem).GetField("_shift", Private)!.GetValue(parking)!;
            redeem = (Task)typeof(ParkingSystem).GetMethod("RedeemStored", Private)!.Invoke(parking, [context, slot.Id, (NetEntity?)e.GetNetEntity(dock), false, shift])!;
        });
        await PoolManager.WaitUntil(server, () => redeem.IsCompleted, 7200);
        await server.WaitAssertion(() =>
        {
            redeem.GetAwaiter().GetResult();
            var restored = e.EntityQuery<ParkingShuttleComponent>(true).Single(ship => ship.Identity == identity);
            Assert.That(restored.OwnerAccount, Is.EqualTo(session.UserId.UserId)); Assert.That(restored.ParkingProfile, Is.EqualTo(account.Profile));
            Assert.That(restored.PurchasedWithVoucher, Is.True); Assert.That(e.GetComponent<ShuttleDeedComponent>(card).PurchasedWithVoucher, Is.True);
            var price = server.ResolveDependency<IPrototypeManager>().Index<VesselPrototype>("Wyvern_mini").Price;
            Assert.That(restored.OriginalPrice, Is.EqualTo(insurance ? 535787 : Math.Max(1, price)));
            Assert.That(e.GetComponent<VesselComponent>(restored.Owner).VesselId.Id, Is.EqualTo("Wyvern_mini"));
            Assert.That(e.GetComponent<TransformComponent>(restored.Owner).MapUid, Is.EqualTo(e.GetComponent<TransformComponent>(world.Grid).MapUid));
            Assert.That(store.Slots(session.UserId.UserId), Is.Empty);
            Assert.That(store.ShuttleBackups(session.UserId.UserId, []).Single().State, Is.EqualTo("delivered"));
        });
        Assert.That((await db.ReadEconomyAccountAsync(session.UserId.UserId, account.Slot)).Bank, Is.EqualTo(account.Bank));
        // The pool restores lobby-only recovery CVars on return.
        await server.WaitPost(() => runLevel.SetValue(ticker, GameRunLevel.PreRoundLobby));
        await recovery.CloseNormally(); await recovery.StopWorker(); await pair.CleanReturnAsync();
    }
}
