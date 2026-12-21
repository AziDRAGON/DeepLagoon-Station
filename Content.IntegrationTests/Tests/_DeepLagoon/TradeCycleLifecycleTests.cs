using System;
using System.Linq;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.CrashRecovery;
using Content.Server._DeepLagoon.Economy;
using Content.Server._DeepLagoon.Persistence;
using Content.Server.Database;
using Content.Server.Preferences.Managers;
using Content.Shared.GameTicking;
using Robust.Shared.Asynchronous;
using Robust.Shared.GameObjects;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class TradeCycleLifecycleTests
{
    private static T Complete<T>(ITaskManager tasks, Task<T> task)
    { tasks.BlockWaitOnTask(task); return task.GetAwaiter().GetResult(); }

    [Test]
    public async Task EnablingFactionServerRestrictionClosesOldMarketLots()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var server = pair.Server;
        var market = server.EntMan.System<PlayerTradeSystem>();
        var db = server.ResolveDependency<IServerDbManager>();
        var tasks = server.ResolveDependency<ITaskManager>();
        var user = server.PlayerMan.Sessions.Single().UserId;
        EconomyAccount account = null!;
        Guid expired = default, merc = default, current = default;
        await server.WaitAssertion(() => server.CfgMan.SetCVar(SectorEconomyCVars.Enabled, true));
        await PoolManager.WaitUntil(server, () => market.TradeLifecycleReady, 3600);
        await server.WaitAssertion(() =>
        {
            var slot = server.ResolveDependency<IServerPreferencesManager>().GetPreferences(user).SelectedCharacterIndex;
            account = Complete(tasks, db.ReadEconomyAccountAsync(user.UserId, slot));
            var run = server.EntMan.System<CrashRecoverySystem>().RunIdentity;

            Guid ListCrate(string contents, Guid savedRun)
            {
                var snapshot = $"""
                               entities:
                               - proto: CrateGenericSteel
                                 entities:
                                 - uid: 1
                               - proto: {contents}
                                 entities:
                                 - uid: 2
                               """;
                var item = new TradeItem("CrateGenericSteel", "Crate", snapshot, 100, 0, 1, new()) { SavedRun = savedRun };
                var create = new TradeCreate(Guid.NewGuid(), user.UserId, account.Profile, false,
                    item.Prototype, item.Name, "", 1, 10, new(), item, null) { Cycle = market.TradeCycleIdentity };
                return Complete(tasks, db.CreateTradeOfferAsync(create, SectorEconomySystem.UtcNow)).Offer;
            }

            expired = ListCrate("RDServerTSFFlatpack", Guid.Empty);
            merc = ListCrate("ResearchAndDevelopmentServerMercFlatpack", Guid.Empty);
            current = ListCrate("RDServerTSFFlatpack", run);
            var board = Complete(tasks, db.ReadTradeBoardAsync(user.UserId, account.Profile));
            Assert.That(board.Offers.Select(offer => offer.Id), Is.EquivalentTo(new[] { expired, merc, current }));
            server.CfgMan.SetCVar(FactionServerTransferCVars.BlockCrossRoundTransfer, true);
            Assert.That(market.TradeLifecycleReady, Is.False);
        });
        await PoolManager.WaitUntil(server, () => market.TradeLifecycleReady, 3600);
        await server.WaitAssertion(() =>
        {
            var board = Complete(tasks, db.ReadTradeBoardAsync(user.UserId, account.Profile));
            Assert.That(board.Offers.Select(offer => offer.Id), Is.EquivalentTo(new[] { merc, current }));
            Assert.That(board.Offers.Any(offer => offer.Id == expired), Is.False);
            Assert.That(board.Bank, Is.EqualTo(account.Bank));
            var returned = board.Deliveries.Single();
            var delivery = Complete(tasks, db.ClaimTradeDeliveryAsync(user.UserId, account.Profile, returned.Id,
                Guid.NewGuid(), SectorEconomySystem.UtcNow));
            Assert.That(delivery.SavedRun, Is.EqualTo(Guid.Empty));
            var check = server.EntMan.System<FactionServerTransferSystem>().CaptureSnapshotCheck();
            Assert.That(check(delivery.Snapshot), Is.True);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task StartupCleanupKeepsListingsAndDeliveriesButTheRealEndEventClosesBoth()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var server = pair.Server;
        var market = server.EntMan.System<PlayerTradeSystem>();
        await server.WaitAssertion(() => server.CfgMan.SetCVar(SectorEconomyCVars.Enabled, true));
        await PoolManager.WaitUntil(server, () => market.TradeLifecycleReady, 3600);
        await server.WaitAssertion(() =>
        {
            var e = server.EntMan;
            var db = server.ResolveDependency<IServerDbManager>();
            var tasks = server.ResolveDependency<ITaskManager>();
            var session = server.PlayerMan.Sessions.Single();
            var slot = server.ResolveDependency<IServerPreferencesManager>().GetPreferences(session.UserId).SelectedCharacterIndex;
            var account = Complete(tasks, db.ReadEconomyAccountAsync(session.UserId.UserId, slot));
            var cycle = market.TradeCycleIdentity;
            var item = new TradeItem("SheetSteel", "Steel", "PERSISTENT SNAPSHOT", 100, 0, 1, new());
            var create = new TradeCreate(Guid.NewGuid(), session.UserId.UserId, account.Profile, false,
                item.Prototype, item.Name, "Survives startup cleanup", 1, 10, new(), item, null) { Cycle = cycle };
            Complete(tasks, db.CreateTradeOfferAsync(create, SectorEconomySystem.UtcNow));
            var recall = create with { Operation = Guid.NewGuid() };
            Complete(tasks, db.CreateTradeOfferAsync(recall, SectorEconomySystem.UtcNow));
            var delivery = Complete(tasks, db.CancelTradeOfferAsync(session.UserId.UserId, account.Profile, recall.Operation,
                Guid.NewGuid(), SectorEconomySystem.UtcNow)).Delivery;
            e.EventBus.RaiseEvent(EventSource.Local, new RoundRestartCleanupEvent());
            var board = Complete(tasks, db.ReadTradeBoardAsync(session.UserId.UserId, account.Profile));
            Assert.That(board.Offers, Has.Length.EqualTo(1));
            Assert.That(board.Deliveries.Single().Id, Is.EqualTo(delivery));
            Assert.That(market.TradeCycleIdentity, Is.EqualTo(cycle));
            e.EventBus.RaiseEvent(EventSource.Local, new RoundEndedEvent(213, TimeSpan.FromDays(7)));
            Assert.That(market.TradeLifecycleReady, Is.False);
            board = Complete(tasks, db.ReadTradeBoardAsync(session.UserId.UserId, account.Profile));
            Assert.That(board.Offers, Is.Empty);
            Assert.That(board.Deliveries, Is.Empty);
            var state = Complete(tasks, db.BeginTradeCycleAsync(false));
            Assert.That(state.Id, Is.EqualTo(cycle));
            Assert.That(state.Closed, Is.True, "The marker must be durable before the round-end event returns.");
            e.EventBus.RaiseEvent(EventSource.Local, new RoundEndedEvent(213, TimeSpan.FromDays(7)));
            Assert.That(Complete(tasks, db.BeginTradeCycleAsync(false)).Id, Is.EqualTo(cycle));
        });
        await pair.CleanReturnAsync();
    }
}
