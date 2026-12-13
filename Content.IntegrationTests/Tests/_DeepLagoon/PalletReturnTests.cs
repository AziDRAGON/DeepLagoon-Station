using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.CrashRecovery;
using Content.Server._DeepLagoon.Economy;
using Content.Server._NF.Bank;
using Content.Server.Cargo.Systems;
using Content.Server.Database;
using Content.Server.Power.Components;
using Content.Server.Preferences.Managers;
using Content.Server.Storage.Components;
using Content.Shared._DeepLagoon.Economy;
using Content.Shared._NF.Market;
using Content.Shared.DeviceLinking;
using Content.Shared.Mobs.Components;
using Robust.Shared.Asynchronous;
using Robust.Shared.Containers;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class PalletReturnTests
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;

    [Test]
    public async Task BusyReturnStatusPreservesTheDisplayedGoodsAndAllowsRetry()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        await pair.Client.WaitAssertion(() =>
        {
            var cfg = pair.Client.ResolveDependency<Robust.Shared.Configuration.IConfigurationManager>();
            var style = cfg.GetCVar(Content.Shared._DeepLagoon.WebUI.WebUiCVars.WindowStyles);
            cfg.SetCVar(Content.Shared._DeepLagoon.WebUI.WebUiCVars.WindowStyles,
                Content.Client._DeepLagoon.WebUI.WindowInterfaceStyle.WithChoice(style, "SectorMarket", false));
            try
            {
                using var window = new Content.Client._DeepLagoon.Economy.TradeWindow(_ => { });
                var state = new TradeSnapshot
                {
                    Token = Guid.NewGuid(), Enabled = true, Status = "ready", Bank = 5000,
                    Items = [new(default, "Crate", "CrateGenericSteel", 100, 0, 1)],
                    Deliveries = [new(Guid.NewGuid(), "Returned crate") { Prototype = "CrateGenericSteel" }],
                };
                window.Update(state);
                typeof(Content.Client._DeepLagoon.Economy.TradeWindow).GetField("_pending", Flags)!.SetValue(window, true);
                window.Update(new() { Enabled = true, Status = "telepad_busy" });
                var displayed = (TradeSnapshot)typeof(Content.Client._DeepLagoon.Economy.TradeWindow).GetField("_state", Flags)!.GetValue(window)!;
                Assert.That(displayed, Is.SameAs(state));
                Assert.That(displayed.Items, Has.Length.EqualTo(1));
                Assert.That(displayed.Deliveries, Has.Length.EqualTo(1));
                Assert.That(displayed.Bank, Is.EqualTo(5000));
                Assert.That(typeof(Content.Client._DeepLagoon.Economy.TradeWindow).GetField("_pending", Flags)!.GetValue(window), Is.False);
            }
            finally { cfg.SetCVar(Content.Shared._DeepLagoon.WebUI.WebUiCVars.WindowStyles, style); }
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task BusyReturnKeepsTheWholeCrateAndBankUsableThenDeliversExactlyOnce()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, InLobby = true });
        var server = pair.Server;
        var e = server.EntMan;
        var map = await pair.CreateTestMap();
        var session = await server.AddDummySession("pallet_return");
        var prefs = server.ResolveDependency<IServerPreferencesManager>();
        await PoolManager.WaitUntil(server, () => prefs.TryGetCachedPreferences(session.UserId, out _));
        var db = server.ResolveDependency<IServerDbManager>();
        var tasks = server.ResolveDependency<ITaskManager>();
        var market = e.System<PlayerTradeSystem>();
        var recovery = e.System<CrashRecoverySystem>();
        var bank = e.System<BankSystem>();
        var cargo = e.System<CargoSystem>();
        T Complete<T>(Task<T> task) { tasks.BlockWaitOnTask(task); return task.GetAwaiter().GetResult(); }
        var access = (IDictionary)typeof(PlayerTradeSystem).GetField("_access", Flags)!.GetValue(market)!;
        var work = (IDictionary)typeof(PlayerTradeSystem).GetField("_work", Flags)!.GetValue(market)!;
        var reading = (System.Collections.Generic.HashSet<Robust.Shared.Network.NetUserId>)
            typeof(PlayerTradeSystem).GetField("_reading", Flags)!.GetValue(market)!;
        EntityUid console = default, pad = default, blocker = default, body = default;
        EconomyAccount account = null!;
        Guid delivery = default;
        var held = Guid.NewGuid();
        void Request(TradeAction action)
        {
            // Advance past the request throttle without depending on wall-clock delays.
            ((IDictionary)typeof(PlayerTradeSystem).GetField("_requests", Flags)!.GetValue(market)!).Clear();
            var token = access.Contains(session.UserId)
                ? (Guid)access[session.UserId]!.GetType().GetProperty("Token")!.GetValue(access[session.UserId])!
                : Guid.Empty;
            typeof(PlayerTradeSystem).GetMethod("OnRequest", Flags)!.Invoke(market,
                [new TradeRequest { Console = e.GetNetEntity(console), Token = token, Action = action, Offer = delivery }, new EntitySessionEventArgs(session)]);
        }
        async Task ClaimAndWait(bool unrelatedPayment = false)
        {
            await server.WaitAssertion(() =>
            {
                Request(TradeAction.Claim);
                Assert.That(bank.IsPaymentPending(session.UserId), Is.EqualTo(unrelatedPayment),
                    "A return must neither reserve the bank nor release another payment's reservation.");
            });
            await PoolManager.WaitUntil(server, () => !reading.Contains(session.UserId) && !work.Contains(session.UserId));
        }
        await server.WaitAssertion(() =>
        {
            server.CfgMan.SetCVar(SectorEconomyCVars.Enabled, true);
            server.CfgMan.SetCVar(RecoveryCVars.Enabled, true);
            server.CfgMan.SetCVar(RecoveryCVars.Scope, "return" + Guid.NewGuid().ToString("N"));
        });
        await PoolManager.WaitUntil(server, () => recovery.Ready && market.TradeLifecycleReady, 3600);
        await server.WaitAssertion(() =>
        {
            account = Complete(db.ReadEconomyAccountAsync(session.UserId.UserId, prefs.GetPreferences(session.UserId).SelectedCharacterIndex));
            body = e.SpawnEntity("MobHumanDummy", map.GridCoords);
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
            var power = e.GetComponent<ApcPowerReceiverComponent>(pad);
            power.NeedsPower = false; power.Powered = true;
            typeof(Content.Shared.Cargo.Components.CargoTelepadComponent).GetField("Delay")!
                .SetValue(e.GetComponent<Content.Shared.Cargo.Components.CargoTelepadComponent>(pad), .05f);
            e.System<SharedDeviceLinkSystem>().SaveLinks(null, console, pad, [("OrderSender", "OrderReceiver")]);
            var crate = e.SpawnEntity("CrateGenericSteel", map.GridCoords);
            e.System<MetaDataSystem>().SetEntityName(crate, "Pallet return regression crate");
            var disk = e.SpawnEntity("ResearchDisk", map.GridCoords);
            e.GetComponent<Content.Server.Research.Disk.ResearchDiskComponent>(disk).Points = 47382;
            Assert.That(e.System<SharedContainerSystem>().Insert(disk, e.GetComponent<EntityStorageComponent>(crate).Contents), Is.True);
            var item = (TradeItem)typeof(PlayerTradeSystem).GetMethod("Capture", Flags)!.Invoke(market,
                [crate, typeof(PlayerTradeSystem).GetMethod("Bundle", Flags)!.Invoke(market, [crate])!])!;
            var offer = Guid.NewGuid();
            Complete(db.CreateTradeOfferAsync(new(offer, session.UserId.UserId, account.Profile, false,
                item.Prototype, item.Name, "", 1, 100, new(), item, null) { Cycle = market.TradeCycleIdentity }, SectorEconomySystem.UtcNow));
            Complete(db.CancelTradeOfferAsync(session.UserId.UserId, account.Profile, offer, Guid.NewGuid(), SectorEconomySystem.UtcNow));
            e.DeleteEntity(crate);
            delivery = Complete(db.ReadTradeBoardAsync(session.UserId.UserId, account.Profile)).Deliveries.Single().Id;
            Assert.That(cargo.TryReserveMarketTelepad(console, held, out _), Is.True);
            Request(TradeAction.Refresh);
        });
        await PoolManager.WaitUntil(server, () => access.Contains(session.UserId) && !reading.Contains(session.UserId));
        await ClaimAndWait();
        await server.WaitAssertion(() =>
        {
            var saved = Complete(db.ReadTradeBoardAsync(session.UserId.UserId, account.Profile)).Deliveries.Single();
            Assert.That(saved.Id, Is.EqualTo(delivery));
            Assert.That(saved.Lease, Is.EqualTo(Guid.Empty), "A busy pad must be rejected before leasing or loading the goods.");
            Assert.That(bank.IsPaymentPending(session.UserId), Is.False);
            Assert.That(access.Contains(session.UserId), Is.True, "A retry must work without first reopening the terminal.");
            cargo.ReleaseMarketTelepad(pad, held, false);
            blocker = e.SpawnEntity("CrateGenericSteel", e.GetComponent<TransformComponent>(pad).Coordinates);
        });
        await server.WaitRunTicks(2);
        await ClaimAndWait();
        await server.WaitAssertion(() =>
        {
            Assert.That(Complete(db.ReadTradeBoardAsync(session.UserId.UserId, account.Profile)).Deliveries.Single().Id, Is.EqualTo(delivery));
            Assert.That(bank.IsPaymentPending(session.UserId), Is.False);
            var preferences = prefs.GetPreferences(session.UserId);
            Assert.That(bank.TryBankWithdraw(session, preferences, (Content.Shared.Preferences.HumanoidCharacterProfile)preferences.Characters[account.Slot],
                1, out var balance), Is.True, "A rejected return must leave actual bank withdrawals usable.");
            Assert.That(balance, Is.EqualTo(account.Bank - 1));
            Assert.That(e.EntityExists(blocker), Is.True);
            e.DeleteEntity(blocker);
        });
        await server.WaitRunTicks(2);
        await ClaimAndWait();
        await server.WaitAssertion(() =>
        {
            Assert.That(Complete(db.ReadTradeBoardAsync(session.UserId.UserId, account.Profile)).Deliveries, Is.Empty);
            var crate = e.EntityQuery<MetaDataComponent>().Single(m => m.EntityName == "Pallet return regression crate").Owner;
            Assert.That(e.GetComponent<TransformComponent>(crate).Coordinates, Is.EqualTo(e.GetComponent<TransformComponent>(pad).Coordinates));
            var disk = e.GetComponent<EntityStorageComponent>(crate).Contents.ContainedEntities.Single();
            Assert.That(e.GetComponent<Content.Server.Research.Disk.ResearchDiskComponent>(disk).Points, Is.EqualTo(47382));
            Assert.That(bank.IsPaymentPending(session.UserId), Is.False);
            e.System<SharedTransformSystem>().SetCoordinates(crate, map.GridCoords);
        });
        // A replay at a free pad still cannot acknowledge or spawn the same delivery twice.
        await server.WaitRunTicks(10);
        await ClaimAndWait();
        await server.WaitAssertion(() =>
        {
            Assert.That(e.EntityQuery<MetaDataComponent>().Count(m => m.EntityName == "Pallet return regression crate"), Is.EqualTo(1));
            Assert.That(bank.BeginExchangePayment(session.UserId), Is.True);
        });
        try
        {
            await ClaimAndWait(unrelatedPayment: true);
            await server.WaitAssertion(() => Assert.That(bank.IsPaymentPending(session.UserId), Is.True));
        }
        finally { await server.WaitAssertion(() => bank.EndExchangePayment(session.UserId)); }
        await recovery.StopWorker();
        await pair.CleanReturnAsync();
    }
}
