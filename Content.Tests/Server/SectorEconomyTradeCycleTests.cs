using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Content.Server.Database;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace Content.Tests.Server;

public sealed partial class SectorEconomyTests
{
    private async Task<TradeCycle> BeginCycle(bool allowNew = true)
    { await using var db = new SqliteServerDbContext(_options); return await EconomyOperations.BeginTradeCycle(db, allowNew); }
    private async Task<TradeCycle> CloseCycle(Guid expected)
    { await using var db = new SqliteServerDbContext(_options); return await EconomyOperations.CloseTradeCycle(db, expected); }
    private async Task ExpireCycle()
    { await using var db = new SqliteServerDbContext(_options); await EconomyOperations.ExpireOffers(db, 1); }
    private async Task CreateCycleOffer(TradeCreate request)
    { await using var db = new SqliteServerDbContext(_options); await EconomyOperations.CreateOffer(db, request, 0); }

    [Test]
    public async Task CrashReopenAndUpgradeRetainListingsReservesAndUnclaimedDeliveries()
    {
        var profile = await ProfileId(_user);
        var legacy = new TradeCreate(Guid.NewGuid(), _user, profile, true, "Steel", "Steel", "", 2, 5000, new(), null, null);
        await CreateCycleOffer(legacy);
        var item = new TradeItem("Flatpack", "Customized cannon", "FULL SNAPSHOT WITH CONTENTS AND SETTINGS", 81, 0, 1, new());
        var oldSale = new TradeCreate(Guid.NewGuid(), _user, profile, false, item.Prototype, item.Name, "", 1, 20000, new(), item, null);
        await CreateCycleOffer(oldSale);
        Guid deliveryId;
        await using (var setup = new SqliteServerDbContext(_options))
            deliveryId = (await EconomyOperations.CancelOffer(setup, _user, profile, oldSale.Operation, Guid.NewGuid(), 0)).Delivery!.Value;

        var cycle = await BeginCycle();
        var sale = new TradeCreate(Guid.NewGuid(), _user, profile, false, item.Prototype, item.Name, "Long lived listing", 1, 20000, new(), item, null) { Cycle = cycle.Id };
        await CreateCycleOffer(sale);
        // Fresh file-backed contexts stand in for a new process. No normal-end marker was committed.
        Assert.That((await BeginCycle()).Id, Is.EqualTo(cycle.Id));
        await using var db = new SqliteServerDbContext(_options);
        await EconomyOperations.ExpireOffers(db, 1209600000L);
        var board = await EconomyOperations.Board(db, _user, profile);
        Assert.That(board.Offers, Has.Length.EqualTo(2));
        Assert.That(board.Offers.All(o => o.Expires == long.MaxValue), Is.True);
        Assert.That(board.Bank, Is.EqualTo(790000));
        Assert.That(board.Deliveries.Single().Id, Is.EqualTo(deliveryId));
        Assert.That((await EconomyOperations.ClaimDelivery(db, _user, profile, deliveryId, Guid.NewGuid(), 1209600000L)).Snapshot,
            Is.EqualTo(item.Snapshot));
        var stored = await db.LagoonEconomyRecords.SingleAsync(r => r.Id == "economy:item:" + sale.Operation.ToString("N"));
        Assert.That(JsonSerializer.Deserialize<TradeItem>(stored.Data)!.Snapshot, Is.EqualTo(item.Snapshot));
        Assert.That((await EconomyOperations.CreateOffer(db, legacy, 1209600000L)).Applied, Is.False,
            "Adding a cycle key must not change old transaction fingerprints.");
    }

    [Test]
    public async Task NormalEndDiscardsUnsoldRecalledAndPurchasedItemsAndRefundsUnusedReserveOnce()
    {
        var profile = await ProfileId(_user);
        var cycle = await BeginCycle();
        var buy = new TradeCreate(Guid.NewGuid(), _user, profile, true, "Steel", "Steel", "", 3, 5000, new(), null, null) { Cycle = cycle.Id };
        var item = new TradeItem("Flatpack", "Packed gun", "ORIGINAL FULL ITEM STATE", 100, 0, 1, new());
        var sale = buy with { Operation = Guid.NewGuid(), BuyOrder = false, Prototype = item.Prototype, Quantity = 1, Item = item };
        await CreateCycleOffer(buy); await CreateCycleOffer(sale);
        var recalledLot = sale with { Operation = Guid.NewGuid() };
        await CreateCycleOffer(recalledLot);

        var seller = await BasketTrader();
        var paidLot = await BasketLot(seller, cycle.Id, 1, 600, false);
        Guid recalled, paid;
        var lease = Guid.NewGuid();
        await using (var db = new SqliteServerDbContext(_options))
        {
            recalled = (await EconomyOperations.CancelOffer(db, _user, profile, recalledLot.Operation, Guid.NewGuid(), 1)).Delivery!.Value;
            paid = (await EconomyOperations.Deal(db, new(Guid.NewGuid(), _user, profile, paidLot, null, null), 1)).Delivery!.Value;
            Assert.That((await EconomyOperations.Board(db, _user, profile)).Deliveries.Select(d => d.Id), Is.EquivalentTo(new[] { recalled, paid }));
            Assert.That((await EconomyOperations.ClaimDelivery(db, _user, profile, recalled, lease, 1)).Snapshot, Is.EqualTo(item.Snapshot));
        }

        Assert.That((await CloseCycle(cycle.Id)).Closed, Is.True);
        await using (var db = new SqliteServerDbContext(_options))
        {
            var board = await EconomyOperations.Board(db, _user, profile);
            Assert.That(board.Offers, Is.Empty);
            Assert.That(board.Deliveries, Is.Empty);
            Assert.That(Assert.ThrowsAsync<InvalidOperationException>(() => EconomyOperations.ClaimDelivery(db, _user, profile, paid,
                Guid.NewGuid(), 2))!.Message, Is.EqualTo("round_closed"));
            Assert.That(Assert.ThrowsAsync<InvalidOperationException>(() => EconomyOperations.CompleteDelivery(db, _user, profile, recalled,
                lease, null))!.Message, Is.EqualTo("round_closed"));
            var late = buy with { Operation = Guid.NewGuid() };
            Assert.That(Assert.ThrowsAsync<InvalidOperationException>(() => EconomyOperations.CreateOffer(db, late, 2))!.Message, Is.EqualTo("round_closed"));
        }
        await using (var db = new SqliteServerDbContext(_options))
            Assert.That(Assert.ThrowsAsync<InvalidOperationException>(() => EconomyOperations.Deal(db,
                new(Guid.NewGuid(), _user, profile, sale.Operation, null, null), 2))!.Message, Is.EqualTo("round_closed"));
        await ExpireCycle(); await CloseCycle(cycle.Id); await ExpireCycle();
        var next = await BeginCycle();
        Assert.That(next.Id, Is.Not.EqualTo(cycle.Id));
        await CreateCycleOffer(buy with { Operation = Guid.NewGuid(), Cycle = next.Id });
        Assert.That((await CloseCycle(cycle.Id)).Closed, Is.False, "A repeated old end event must not close the new cycle.");
        await using (var db = new SqliteServerDbContext(_options))
        {
            var board = await EconomyOperations.Board(db, _user, profile);
            Assert.That(board.Offers, Has.Length.EqualTo(1));
            Assert.That(board.Deliveries, Is.Empty);
            Assert.That(board.Bank, Is.EqualTo(784400));
            Assert.That((await EconomyOperations.Read(db, seller.User, 0)).Bank, Is.EqualTo(100600));
            Assert.That(await db.LagoonEconomyRecords.AnyAsync(r => r.Id.StartsWith("economy:item:")), Is.False);
            Assert.That(Assert.ThrowsAsync<InvalidOperationException>(() => EconomyOperations.ClaimDelivery(db, _user, profile, recalled,
                Guid.NewGuid(), 3))!.Message, Is.EqualTo("delivery_missing"));
        }
        await using (var db = new SqliteServerDbContext(_options))
            Assert.That(Assert.ThrowsAsync<InvalidOperationException>(() => EconomyOperations.CreateOffer(db,
                buy with { Operation = Guid.NewGuid() }, 3))!.Message, Is.EqualTo("round_closed"));
    }

    [Test]
    public async Task CrashDuringRoundEndSettlementResumesWithoutOpeningASecondMarketOrDuplicatingRefunds()
    {
        var profile = await ProfileId(_user);
        var cycle = await BeginCycle();
        await CreateCycleOffer(new(Guid.NewGuid(), _user, profile, true, "Steel", "Steel", "", 1, 1, new(), null, null) { Cycle = cycle.Id });
        for (var i = 0; i < 25; i++)
        {
            var lot = await BasketLot((_user, profile), cycle.Id, 1, 1);
            await using var db = new SqliteServerDbContext(_options);
            await EconomyOperations.CancelOffer(db, _user, profile, lot, Guid.NewGuid(), 1);
        }
        await CloseCycle(cycle.Id);
        await ExpireCycle(); // One bounded batch removes twenty deliveries.
        var recovered = await BeginCycle();
        Assert.That(recovered.Id, Is.EqualTo(cycle.Id));
        Assert.That(recovered.Closed && recovered.PendingSettlement, Is.True);
        await using (var db = new SqliteServerDbContext(_options))
        {
            Assert.That((await EconomyOperations.Board(db, _user, profile)).Bank, Is.EqualTo(800000));
            Assert.That(await db.LagoonEconomyRecords.CountAsync(r => r.Id.StartsWith("economy:item:delivery-")), Is.EqualTo(5));
        }
        await ExpireCycle(); await ExpireCycle();
        var next = await BeginCycle();
        Assert.That(next.Closed, Is.False); Assert.That(next.Id, Is.Not.EqualTo(cycle.Id));
        await using (var db = new SqliteServerDbContext(_options))
        {
            Assert.That((await EconomyOperations.Board(db, _user, profile)).Bank, Is.EqualTo(800000));
            Assert.That(await db.BankFinancialOperations.CountAsync(), Is.EqualTo(2));
            Assert.That(await db.LagoonEconomyRecords.AnyAsync(r => r.Id.StartsWith("economy:item:delivery-")), Is.False);
        }
    }
}
