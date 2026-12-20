using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Content.Server.Database;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace Content.Tests.Server;

public sealed partial class SectorEconomyTests
{
    [Test]
    public async Task DenominationMigrationKeepsWalletAndBuyOrderEscrowRawUnitsAndRefundsTheirFullValue()
    {
        var buyer = await TradeWallet(_user, "goida", 1000);
        var profile = await ProfileId(_user); var cycle = (await BeginCycle()).Id;
        var order = new TradeCreate(Guid.NewGuid(), _user, profile, true, "SheetSteel", "Steel", "", 3, 123, new(), null, null)
            { Cycle = cycle, Currency = "goida", WalletAddress = buyer.Address, WalletVersion = buyer.Version };
        await CreateCycleOffer(order);
        await using (var db = new SqliteServerDbContext(_options))
        {
            var old = new ExchangeMarket();
            foreach (var asset in ExchangeMarket.Assets) old.Pools[asset.Id] = new() { Cash = 100000, Tokens = 10000000 };
            (await db.LagoonEconomyRecords.SingleAsync(r => r.Id == "exchange:market:v1")).Data =
                System.Text.Json.JsonSerializer.Serialize(old);
            await db.SaveChangesAsync();
        }
        await using (var db = new SqliteServerDbContext(_options))
        {
            var migrated = await ExchangeOperations.Read(db, _user, 0, 0, walletAddress: buyer.Address);
            Assert.That(migrated.Market.Version, Is.EqualTo(2));
            Assert.That(migrated.Market.Pools["goida"].Cash, Is.EqualTo(100000));
            Assert.That(migrated.Wallet["goida"], Is.EqualTo(631));
            Assert.That(migrated.Bank, Is.EqualTo(800000));
            var offer = (await EconomyOperations.Board(db, _user, profile)).Offers.Single();
            Assert.That((offer.Price, offer.Escrow), Is.EqualTo((123L, 369L)));
        }
        await CloseCycle(cycle); await ExpireCycle();
        Assert.That(await TradeWalletBalance(_user, "goida", buyer.Address), Is.EqualTo(1000));
    }

    private async Task<ExchangeWalletAccess> TradeWallet(Guid user, string asset, long balance = 0)
    {
        await using var db = new SqliteServerDbContext(_options);
        var state = await ExchangeOperations.Read(db, user, 0, 0);
        var access = await ExchangeOperations.LoginAccess(db, user, 0, new(state.Address, "market-secret", state.ProfileId));
        if (balance > 0) await ExchangeOperations.Deposit(db, user, 0, asset, balance, Guid.NewGuid(), null, 0,
            walletAddress: access.Address, walletVersion: access.Version);
        return access;
    }

    private async Task<long> TradeWalletBalance(Guid user, string asset, string address)
    {
        await using var db = new SqliteServerDbContext(_options);
        return (await ExchangeOperations.Read(db, user, 0, 0, walletAddress: address)).Wallet.GetValueOrDefault(asset);
    }

    [TestCase("contrib")]
    [TestCase("ideas")]
    [TestCase("goida")]
    public async Task CryptoBasketConservesUnitsAndBanksAndDoesNotRepriceMaterials(string asset)
    {
        var seller = await BasketTrader(); var profile = await ProfileId(_user); var cycle = (await BeginCycle()).Id;
        var buyerWallet = await TradeWallet(_user, asset, 1001); var sellerWallet = await TradeWallet(seller.User, asset);
        var item = new TradeItem("SheetSteel", "Steel", "FULL SNAPSHOT", 100, 0, 3, new() { ["Steel"] = 3 }) { Splittable = true };
        var create = new TradeCreate(Guid.NewGuid(), seller.User, seller.Profile, false, item.Prototype, item.Name, "", 1, 101, new(), item, null)
            { Cycle = cycle, Currency = asset, WalletAddress = sellerWallet.Address, WalletVersion = sellerWallet.Version };
        await CreateCycleOffer(create);
        var plan = await BasketQuote(new(_user, profile, cycle, [], item.Prototype, 2) { Currency = asset });
        Assert.That(plan.Rows.Sum(r => r.Price), Is.EqualTo(68));
        var purchase = new BasketPurchase(Guid.NewGuid(), plan) { WalletAddress = buyerWallet.Address, WalletVersion = buyerWallet.Version };
        Assert.That((await BasketBuy(purchase)).Bank, Is.EqualTo(800000));
        Assert.That((await BasketBuy(purchase, 999999)).Applied, Is.False);
        Assert.That(await TradeWalletBalance(_user, asset, buyerWallet.Address), Is.EqualTo(933));
        Assert.That(await TradeWalletBalance(seller.User, asset, sellerWallet.Address), Is.EqualTo(68));
        await using var db = new SqliteServerDbContext(_options);
        var board = await EconomyOperations.Board(db, seller.User, seller.Profile);
        Assert.That(board.Bank, Is.EqualTo(100000));
        Assert.That(board.Offers.Single().Price, Is.EqualTo(33));
        Assert.That(board.Offers.Single().Currency, Is.EqualTo(asset));
        Assert.That((await ExchangeOperations.Read(db, _user, 0, 0)).Market.Pools[asset].Cash, Is.Zero);
    }

    [Test]
    public async Task CryptoBuyOrderEscrowPersistsAcrossRestartAndRefundsOriginalWalletAfterPasswordChange()
    {
        var seller = await BasketTrader(); var profile = await ProfileId(_user); var cycle = (await BeginCycle()).Id;
        var buyer = await TradeWallet(_user, "goida", 1000); var supplier = await TradeWallet(seller.User, "goida");
        var order = new TradeCreate(Guid.NewGuid(), _user, profile, true, "SheetSteel", "Steel", "", 3, 123, new(), null, null)
            { Cycle = cycle, Currency = "goida", WalletAddress = buyer.Address, WalletVersion = buyer.Version };
        await CreateCycleOffer(order);
        Assert.That(await TradeWalletBalance(_user, "goida", buyer.Address), Is.EqualTo(631));
        Assert.That((await BeginCycle()).Id, Is.EqualTo(cycle));
        var item = new TradeItem("SheetSteel", "Steel", "SUPPLIED SNAPSHOT", 100, 0, 1, new());
        var deal = new TradeDeal(Guid.NewGuid(), seller.User, seller.Profile, order.Operation, item, null)
            { Currency = "goida", WalletAddress = supplier.Address, WalletVersion = supplier.Version };
        await using (var db = new SqliteServerDbContext(_options))
        {
            await EconomyOperations.Deal(db, deal, 1);
            Assert.That((await EconomyOperations.Deal(db, deal, 2)).Applied, Is.False);
            Assert.That((await EconomyOperations.Board(db, _user, profile)).Deliveries, Has.Length.EqualTo(1));
            await ExchangeOperations.ChangePassword(db, _user, 0, new(buyer.Address, profile, "market-secret", "new-secret"));
        }
        await CloseCycle(cycle); await ExpireCycle(); await ExpireCycle();
        Assert.That(await TradeWalletBalance(_user, "goida", buyer.Address), Is.EqualTo(877));
        Assert.That(await TradeWalletBalance(seller.User, "goida", supplier.Address), Is.EqualTo(123));
        Assert.That((await BeginCycle()).Id, Is.Not.EqualTo(cycle));
        await using var check = new SqliteServerDbContext(_options);
        Assert.That((await EconomyOperations.Read(check, _user, 0)).Bank, Is.EqualTo(800000));
        Assert.That((await EconomyOperations.Board(check, _user, profile)).Deliveries, Is.Empty);
    }

    [Test]
    public async Task CurrencyMixingStalePasswordAndInsufficientWalletNeverPartiallyBuy()
    {
        var seller = await BasketTrader(); var profile = await ProfileId(_user); var cycle = (await BeginCycle()).Id;
        var buyer = await TradeWallet(_user, "contrib", 50); var receiver = await TradeWallet(seller.User, "contrib");
        var spessos = await BasketLot(seller, cycle, 1, 10);
        var item = new TradeItem("SheetSteel", "Steel", "SNAPSHOT", 100, 0, 1, new());
        var crypto = new TradeCreate(Guid.NewGuid(), seller.User, seller.Profile, false, item.Prototype, item.Name, "", 1, 100, new(), item, null)
            { Cycle = cycle, Currency = "contrib", WalletAddress = receiver.Address, WalletVersion = receiver.Version };
        await CreateCycleOffer(crypto);
        Assert.That(Assert.ThrowsAsync<InvalidOperationException>(() => BasketQuote(new(_user, profile, cycle,
            [new(spessos, 1), new(crypto.Operation, 1)], "", 0)))!.Message, Is.EqualTo("mixed_currency"));
        var plan = await BasketQuote(new(_user, profile, cycle, [new(crypto.Operation, 1)], "", 0) { Currency = "contrib" });
        var purchase = new BasketPurchase(Guid.NewGuid(), plan) { WalletAddress = buyer.Address, WalletVersion = buyer.Version };
        Assert.That(Assert.ThrowsAsync<InvalidOperationException>(() => BasketBuy(purchase))!.Message, Is.EqualTo("insufficient_crypto"));
        await using (var db = new SqliteServerDbContext(_options))
            await ExchangeOperations.ChangePassword(db, _user, 0, new(buyer.Address, profile, "market-secret", "new-secret"));
        Assert.That(Assert.ThrowsAsync<InvalidOperationException>(() => BasketBuy(purchase))!.Message, Is.EqualTo("wallet_locked"));
        await using var check = new SqliteServerDbContext(_options);
        var board = await EconomyOperations.Board(check, _user, profile);
        Assert.That(board.Bank, Is.EqualTo(800000)); Assert.That(board.Deliveries, Is.Empty); Assert.That(board.Offers, Has.Length.EqualTo(2));
        Assert.That(await TradeWalletBalance(_user, "contrib", buyer.Address), Is.EqualTo(50));
        Assert.That(await TradeWalletBalance(seller.User, "contrib", receiver.Address), Is.Zero);
    }

    [Test]
    public async Task DirectCryptoPurchaseUsesAuthorizedForeignWalletAndRejectsChangedVisiblePrice()
    {
        var seller = await BasketTrader(); var profile = await ProfileId(_user); var cycle = (await BeginCycle()).Id;
        var receiver = await TradeWallet(seller.User, "ideas");
        string foreignAddress; Guid foreignVersion;
        await using (var db = new SqliteServerDbContext(_options))
        {
            var foreign = await ExchangeOperations.Read(db, _user, 1, 0);
            var access = await ExchangeOperations.LoginAccess(db, _user, 1, new(foreign.Address, "foreign-secret", foreign.ProfileId));
            foreignAddress = access.Address; foreignVersion = access.Version;
            await ExchangeOperations.Deposit(db, _user, 1, "ideas", 1000, Guid.NewGuid(), null, 0,
                walletAddress: access.Address, walletVersion: access.Version);
            await ExchangeOperations.LoginAccess(db, _user, 0, new(foreignAddress, "foreign-secret", profile));
        }
        var item = new TradeItem("Flatpack", "Packed machine", "FULL STATE", 100, 0, 1, new());
        var sale = new TradeCreate(Guid.NewGuid(), seller.User, seller.Profile, false, item.Prototype, item.Name, "", 1, 234, new(), item, null)
            { Cycle = cycle, Currency = "ideas", WalletAddress = receiver.Address, WalletVersion = receiver.Version };
        await CreateCycleOffer(sale);
        var purchase = new TradeDeal(Guid.NewGuid(), _user, profile, sale.Operation, null, null)
            { Currency = "ideas", WalletAddress = foreignAddress, WalletVersion = foreignVersion, ExpectedPrice = 233, ExpectedUnits = 1 };
        await using (var db = new SqliteServerDbContext(_options))
            Assert.That(Assert.ThrowsAsync<InvalidOperationException>(async () => await EconomyOperations.Deal(db, purchase, 1))!.Message, Is.EqualTo("basket_changed"));
        purchase = purchase with { ExpectedPrice = 234 };
        await using (var db = new SqliteServerDbContext(_options)) await EconomyOperations.Deal(db, purchase, 1);
        Assert.That(await TradeWalletBalance(_user, "ideas", foreignAddress), Is.EqualTo(766));
        Assert.That(await TradeWalletBalance(seller.User, "ideas", receiver.Address), Is.EqualTo(234));
        await using var check = new SqliteServerDbContext(_options);
        var buyer = await ExchangeOperations.Read(check, _user, 0, 0);
        Assert.That(buyer.Wallet, Is.Empty); Assert.That(buyer.Bank, Is.EqualTo(800000));
    }
}
