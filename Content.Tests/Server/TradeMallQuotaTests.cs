using System;
using System.IO;
using Content.Server._DeepLagoon.Economy;
using NUnit.Framework;

namespace Content.Tests.Server;

[TestFixture]
public sealed class TradeMallQuotaTests
{
    [Test]
    public void IndependentAccountQuotasSurviveReopeningAndResetAtMoscowMidnight()
    {
        var path = Path.Combine(Path.GetTempPath(), $"trade-mall-{Guid.NewGuid():N}.sqlite3");
        var player = Guid.NewGuid();
        var other = Guid.NewGuid();
        var beforeMidnight = new DateTimeOffset(2026, 12, 17, 20, 59, 59, TimeSpan.Zero);
        var day = TradeMallQuotaStore.MoscowDay(beforeMidnight);
        var nextDay = TradeMallQuotaStore.MoscowDay(beforeMidnight.AddSeconds(1));

        try
        {
            Assert.That(nextDay, Is.EqualTo(day + 1));
            using (var store = new TradeMallQuotaStore(path))
            {
                for (var i = 1; i <= 50; i++)
                {
                    Assert.That(store.TryReservePurchase(player, day), Is.True);
                    Assert.That(store.RecordSale(player, day, crafted: false), Is.EqualTo(i));
                }
            }

            using (var store = new TradeMallQuotaStore(path))
            {
                Assert.That(store.TryReservePurchase(player, day), Is.False);
                Assert.That(store.RecordSale(player, day, crafted: false), Is.Null);
                Assert.That(store.RecordSale(player, day, crafted: true), Is.EqualTo(51));
                Assert.That(store.RecordSale(player, day, crafted: true), Is.EqualTo(52));

                Assert.That(store.TryReservePurchase(other, day), Is.True);
                Assert.That(store.RecordSale(other, day, crafted: false), Is.EqualTo(1));

                for (var i = 1; i <= 50; i++)
                {
                    Assert.That(store.RecordSale(player, nextDay, crafted: false), Is.EqualTo(i));
                    Assert.That(store.TryReservePurchase(player, nextDay), Is.True);
                }

                store.CancelPurchase(player, day);
                Assert.That(store.TryReservePurchase(player, nextDay), Is.False);
                store.CancelPurchase(player, nextDay);
                Assert.That(store.TryReservePurchase(player, nextDay), Is.True);
            }
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + "-wal");
            File.Delete(path + "-shm");
        }
    }
}
