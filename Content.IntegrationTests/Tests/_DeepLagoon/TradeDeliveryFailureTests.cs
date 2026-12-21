using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.CrashRecovery;
using Content.Server._DeepLagoon.Economy;
using Content.Server._DeepLagoon.Persistence;
using Content.Server._NF.Bank;
using Content.Server.Database;
using Content.Server.Power.Components;
using Content.Server.Preferences.Managers;
using Content.Server.Storage.Components;
using Content.Shared._DeepLagoon.Economy;
using Content.Shared._NF.Market;
using Content.Shared.DeviceLinking;
using Content.Shared.Mobs.Components;
using Moq;
using Robust.Shared.Asynchronous;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class TradeDeliveryFailureTests
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;

    [TestCase(false, false, false)]
    [TestCase(true, false, false)]
    [TestCase(true, true, true)]
    [TestCase(true, true, false)]
    public async Task FailedLoadingIsReleasedButALostIssuanceResponseKeepsItsStagedItem(
        bool loseConfirmation, bool oldFactionCargo, bool blockFactionTransfer)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var server = pair.Server;
        var e = server.EntMan;
        var map = await pair.CreateTestMap();
        var session = await server.AddDummySession("failed_market_delivery");
        var preferences = server.ResolveDependency<IServerPreferencesManager>();
        await PoolManager.WaitUntil(server, () => preferences.TryGetCachedPreferences(session.UserId, out _));
        var db = server.ResolveDependency<IServerDbManager>();
        var tasks = server.ResolveDependency<ITaskManager>();
        var market = e.System<PlayerTradeSystem>();
        var recovery = e.System<CrashRecoverySystem>();
        var bank = e.System<BankSystem>();
        T Complete<T>(Task<T> task) { tasks.BlockWaitOnTask(task); return task.GetAwaiter().GetResult(); }
        void CompleteTask(Task task) { tasks.BlockWaitOnTask(task); task.GetAwaiter().GetResult(); }
        var access = (IDictionary)typeof(PlayerTradeSystem).GetField("_access", Flags)!.GetValue(market)!;
        var works = (IDictionary)typeof(PlayerTradeSystem).GetField("_work", Flags)!.GetValue(market)!;
        var reading = (System.Collections.Generic.HashSet<Robust.Shared.Network.NetUserId>)typeof(PlayerTradeSystem).GetField("_reading", Flags)!.GetValue(market)!;
        EntityUid console = default, pad = default;
        EconomyAccount account = null!;
        Guid deliveryId = default;
        Guid otherOffer = default;
        void Request(TradeAction action)
        {
            ((IDictionary)typeof(PlayerTradeSystem).GetField("_requests", Flags)!.GetValue(market)!).Clear();
            var token = access.Contains(session.UserId) ? (Guid)access[session.UserId]!.GetType().GetProperty("Token")!.GetValue(access[session.UserId])! : Guid.Empty;
            typeof(PlayerTradeSystem).GetMethod("OnRequest", Flags)!.Invoke(market,
                [new TradeRequest { Console = e.GetNetEntity(console), Token = token, Action = action, Offer = deliveryId }, new EntitySessionEventArgs(session)]);
        }
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(SectorEconomyCVars.Enabled, true);
            server.CfgMan.SetCVar(RecoveryCVars.Enabled, true);
            server.CfgMan.SetCVar(RecoveryCVars.Scope, "failed-delivery-" + Guid.NewGuid().ToString("N"));
            server.CfgMan.SetCVar(FactionServerTransferCVars.BlockCrossRoundTransfer, blockFactionTransfer);
        });
        await PoolManager.WaitUntil(server, () => market.TradeLifecycleReady && recovery.Ready, 3600);
        await server.WaitAssertion(() =>
        {
            account = Complete(db.ReadEconomyAccountAsync(session.UserId.UserId, preferences.GetPreferences(session.UserId).SelectedCharacterIndex));
            var body = e.SpawnEntity("MobHumanDummy", map.GridCoords);
            e.EnsureComponent<MobStateComponent>(body);
            server.PlayerMan.SetAttachedEntity(session, body);
            recovery.RegisterBody(body, session.UserId.UserId, account.Profile, account.Slot);
            bank.SetConfirmedBankBalance(body, account.Bank);
            console = e.SpawnEntity("ComputerMarketConsoleNFNormal", map.GridCoords);
            e.System<SharedTransformSystem>().AnchorEntity(console);
            e.System<SharedUserInterfaceSystem>().OpenUi(console, MarketConsoleUiKey.Default, body);
            e.System<SharedMapSystem>().SetTile(map.Grid, new Vector2i(3, 0), map.Tile.Tile);
            pad = e.SpawnEntity("CargoTelepad", new EntityCoordinates(map.Grid, 3.5f, .5f));
            e.System<SharedTransformSystem>().AnchorEntity(pad);
            var power = e.GetComponent<ApcPowerReceiverComponent>(pad); power.NeedsPower = false; power.Powered = true;
            e.System<SharedDeviceLinkSystem>().SaveLinks(null, console, pad, [("OrderSender", "OrderReceiver")]);
            var cargo = e.SpawnEntity(oldFactionCargo ? "CrateGenericSteel" : "GeneratorRTG", map.GridCoords);
            e.System<MetaDataSystem>().SetEntityName(cargo, "Failure regression cargo");
            if (oldFactionCargo)
            {
                var container = e.GetComponent<EntityStorageComponent>(cargo).Contents;
                foreach (var id in new[] { "RDServerTSFFlatpack", "ResearchAndDevelopmentServerMercFlatpack" })
                    Assert.That(e.System<SharedContainerSystem>().Insert(e.SpawnEntity(id, map.GridCoords), container), Is.True);
            }
            var item = (TradeItem)typeof(PlayerTradeSystem).GetMethod("Capture", Flags)!.Invoke(market,
                [cargo, typeof(PlayerTradeSystem).GetMethod("Bundle", Flags)!.Invoke(market, [cargo])!])!;
            if (oldFactionCargo)
                item = item with { SavedRun = Guid.Empty };
            var offer = Guid.NewGuid(); otherOffer = Guid.NewGuid();
            foreach (var id in new[] { offer, otherOffer })
                Complete(db.CreateTradeOfferAsync(new(id, session.UserId.UserId, account.Profile, false,
                    item.Prototype, item.Name, "", 1, 100, new(), item, null) { Cycle = market.TradeCycleIdentity }, SectorEconomySystem.UtcNow));
            Complete(db.CancelTradeOfferAsync(session.UserId.UserId, account.Profile, offer, Guid.NewGuid(), SectorEconomySystem.UtcNow));
            e.DeleteEntity(cargo);
            deliveryId = Complete(db.ReadTradeBoardAsync(session.UserId.UserId, account.Profile)).Deliveries.Single().Id;
            var heldLease = Guid.NewGuid();
            Complete(db.ClaimTradeDeliveryAsync(session.UserId.UserId, account.Profile, deliveryId, heldLease, SectorEconomySystem.UtcNow));
            CompleteTask(db.ReleaseTradeDeliveryLeaseAsync(session.UserId.UserId, account.Profile, deliveryId, Guid.NewGuid()));
            Assert.That(Complete(db.ReadTradeBoardAsync(session.UserId.UserId, account.Profile)).Deliveries.Single().Lease, Is.EqualTo(heldLease),
                "A failed older attempt must not release a successor's lease.");
            Assert.Throws<InvalidOperationException>(() => CompleteTask(db.ReleaseTradeDeliveryLeaseAsync(Guid.NewGuid(), account.Profile, deliveryId, heldLease)));
            Assert.Throws<InvalidOperationException>(() => CompleteTask(db.ReleaseTradeDeliveryLeaseAsync(session.UserId.UserId, account.Profile + 1, deliveryId, heldLease)));
            Assert.That(Complete(db.ReadTradeBoardAsync(session.UserId.UserId, account.Profile)).Deliveries.Single().Lease, Is.EqualTo(heldLease));
            CompleteTask(db.ReleaseTradeDeliveryLeaseAsync(session.UserId.UserId, account.Profile, deliveryId, heldLease));
            Request(TradeAction.Refresh);
        });
        await PoolManager.WaitUntil(server, () => access.Contains(session.UserId) && !reading.Contains(session.UserId));
        var fault = new Mock<IServerDbManager>(MockBehavior.Strict);
        fault.Setup(d => d.ClaimTradeDeliveryAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid user, int profile, Guid id, Guid lease, long now, CancellationToken cancel) =>
            {
                var delivery = await db.ClaimTradeDeliveryAsync(user, profile, id, lease, now, cancel);
                if (!loseConfirmation) delivery.Snapshot = "meta: [";
                return delivery;
            });
        fault.Setup(d => d.ReleaseTradeDeliveryLeaseAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns((Guid user, int profile, Guid id, Guid lease, CancellationToken cancel) => db.ReleaseTradeDeliveryLeaseAsync(user, profile, id, lease, cancel));
        fault.Setup(d => d.CompleteTradeDeliveryAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<RecoveryExternal>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid user, int profile, Guid id, Guid lease, RecoveryExternal imported, CancellationToken cancel) =>
            {
                await db.CompleteTradeDeliveryAsync(user, profile, id, lease, imported, cancel);
                throw new IOException("Simulated lost issuance response after the database committed.");
            });
        try
        {
            await server.WaitAssertion(() =>
            {
                typeof(PlayerTradeSystem).GetField("_db", Flags)!.SetValue(market, fault.Object);
                Request(TradeAction.Claim);
            });
            await PoolManager.WaitUntil(server, () => !reading.Contains(session.UserId));
            await server.WaitAssertion(() =>
            {
                Assert.That(bank.IsPaymentPending(session.UserId), Is.False);
                var board = Complete(db.ReadTradeBoardAsync(session.UserId.UserId, account.Profile));
                Assert.That(board.Offers.Select(o => o.Id), Is.EqualTo(new[] { otherOffer }));
                Assert.That(board.Bank, Is.EqualTo(account.Bank));
                if (loseConfirmation)
                {
                    Assert.That(board.Deliveries, Is.Empty, "The database already acknowledged this item.");
                    Assert.That(works.Contains(session.UserId), Is.True, "An uncertain acknowledgement must retain its original staged work.");
                    var work = works[session.UserId]!;
                    Assert.That(work.GetType().GetField("DeliveryConfirmationStarted")!.GetValue(work), Is.True);
                    var root = (EntityUid)work.GetType().GetField("Root")!.GetValue(work)!;
                    Assert.That(e.EntityExists(root), Is.True);
                    Assert.That(e.GetComponent<TransformComponent>(root).Coordinates,
                        Is.Not.EqualTo(e.GetComponent<TransformComponent>(pad).Coordinates));
                    fault.Verify(d => d.ReleaseTradeDeliveryLeaseAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
                }
                else
                {
                    Assert.That(works.Contains(session.UserId), Is.False);
                    Assert.That(board.Deliveries.Single().Id, Is.EqualTo(deliveryId));
                    Assert.That(board.Deliveries.Single().Lease, Is.EqualTo(Guid.Empty));
                    Assert.That(e.EntityQuery<MetaDataComponent>().Any(m => m.EntityName == "Failure regression cargo"), Is.False);
                    var prefs = preferences.GetPreferences(session.UserId);
                    Assert.That(bank.TryBankWithdraw(session, prefs, (Content.Shared.Preferences.HumanoidCharacterProfile)prefs.Characters[account.Slot], 1, out _), Is.True);
                }
            });
        }
        finally { await server.WaitAssertion(() => typeof(PlayerTradeSystem).GetField("_db", Flags)!.SetValue(market, db)); }
        await server.WaitAssertion(() =>
        {
            if (loseConfirmation)
                CompleteTask((Task)typeof(PlayerTradeSystem).GetMethod("Process", Flags)!.Invoke(market, [works[session.UserId]!])!);
            else Request(TradeAction.Claim);
        });
        await PoolManager.WaitUntil(server, () => !works.Contains(session.UserId) && !reading.Contains(session.UserId));
        await server.WaitAssertion(() =>
        {
            Assert.That(Complete(db.ReadTradeBoardAsync(session.UserId.UserId, account.Profile)).Deliveries, Is.Empty);
            var root = e.EntityQuery<MetaDataComponent>().Single(m => m.EntityName == "Failure regression cargo").Owner;
            Assert.That(e.GetComponent<TransformComponent>(root).Coordinates, Is.EqualTo(e.GetComponent<TransformComponent>(pad).Coordinates));
            if (oldFactionCargo)
            {
                var contents = e.GetComponent<EntityStorageComponent>(root).Contents.ContainedEntities;
                var expected = blockFactionTransfer
                    ? new[] { "ResearchAndDevelopmentServerMercFlatpack" }
                    : new[] { "RDServerTSFFlatpack", "ResearchAndDevelopmentServerMercFlatpack" };
                Assert.That(contents.Select(uid => e.GetComponent<MetaDataComponent>(uid).EntityPrototype?.ID),
                    Is.EquivalentTo(expected));
            }
            Assert.That(bank.IsPaymentPending(session.UserId), Is.False);
        });
        await recovery.StopWorker();
        await pair.CleanReturnAsync();
    }
}
