using System;
using System.Linq;
using Content.Server._DeepLagoon.CryptoFarm;
using Content.Server._DeepLagoon.Exchange;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Server._Goobstation.ItemMiner;
using Content.Server._Mono.Cargo;
using Content.Server.Cargo.Systems;
using Content.Server.Stack;
using Content.Shared._Goobstation.ItemMiner;
using Content.Shared.Stacks;
using Content.Shared.Storage;
using Content.Shared.Storage.EntitySystems;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class CryptoFarmTests
{
    [Test]
    public async Task DeferredAttemptsWaitForRefuelAndRepairThenMintOnce()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true });
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        await pair.Server.WaitAssertion(() =>
        {
            var config = pair.Server.ResolveDependency<IConfigurationManager>();
            config.SetCVar(ExchangeCVars.Enabled, true);
            config.SetCVar(CryptoFarmCVars.LubricantChance, 100f);
            var system = em.System<ItemMinerSystem>();
            var now = pair.Server.ResolveDependency<IGameTiming>().CurTime;
            const float step = 0.125f;
            // Nine simultaneous deadlines exceed the shared limit of eight attempts per tick.
            var farms = Enumerable.Range(0, 9).Select(i =>
            {
                var uid = em.SpawnEntity("DatafarmCrypto", map.GridCoords);
                var farm = em.GetComponent<CryptoFarmComponent>(uid);
                farm.WalletUser = Guid.NewGuid();
                farm.WalletProfileId = i + 1;
                farm.LubricantUnits = step / CryptoFarmSettings.Default.LubricantSecondsPerUnit;
                var miner = em.GetComponent<ItemMinerComponent>(uid);
                miner.NeedApcPower = miner.NeedsAnchored = false;
                miner.SpawnChance = 1;
                miner.NextAt = now;
                return (farm, miner);
            }).ToArray();
            system.Update(step);
            var waiting = farms.Where(x => x.miner.PendingPayouts == 1).ToArray();
            Assert.That(waiting, Is.Not.Empty);
            system.Update(step);
            foreach (var (farm, miner) in waiting)
            {
                Assert.That(miner.PendingPayouts, Is.EqualTo(1));
                Assert.That(farm.HasPendingMining, Is.False);
                farm.LubricantUnits = 1;
                farm.LubricantWorkSeconds = CryptoFarmSettings.Default.LubricantIntervalSeconds - step;
            }

            system.Update(step); // Forced breakdown on the first powered frame after refueling.
            system.Update(step);
            foreach (var (farm, miner) in waiting)
            {
                Assert.That(farm.Broken, Is.True);
                Assert.That(miner.PendingPayouts, Is.EqualTo(1));
                Assert.That(farm.HasPendingMining, Is.False);
                CryptoFarmSystem.ResetBreakdown(farm);
            }

            for (var i = 0; i < farms.Length; i++)
                system.Update(step);
            foreach (var (farm, miner) in farms)
            {
                Assert.That(miner.PendingPayouts, Is.Zero);
                Assert.That(farm.HasPendingMining, Is.True);
                Assert.That(farm.MiningUser, Is.EqualTo(farm.WalletUser));
                Assert.That(farm.MiningProfileId, Is.EqualTo(farm.WalletProfileId));
            }
            var operations = farms.Select(x => x.farm.MiningOperation).ToArray();
            system.Update(step);
            Assert.That(farms.Select(x => x.farm.MiningOperation), Is.EqualTo(operations));
            config.SetCVar(ExchangeCVars.Enabled, false);
            em.DeleteEntity(map.MapUid);
        });
        await pair.CleanReturnAsync();
    }

    [TestCase(100, 0, 1800)]
    [TestCase(0, 100, 3600)]
    [TestCase(50, 50, 2700)]
    [TestCase(50, 0, 900)]
    public void CoolantLastsForTheConfiguredActiveTime(double lubricant, double coolant, int seconds)
    {
        var farm = new CryptoFarmComponent { LubricantUnits = lubricant, CoolantUnits = coolant };
        Assert.That(farm.GetRemainingCoolantSeconds(), Is.EqualTo(seconds));
        // Sub-second work must not be rounded to zero or overcharged each tick.
        const double step = 0.125;
        for (var i = 0; i < seconds / step - 1; i++)
            Assert.That(CryptoFarmSystem.ConsumeCoolant(farm, step), Is.True);
        Assert.That(farm.GetRemainingCoolantSeconds(), Is.EqualTo(step).Within(0.000001));
        Assert.That(CryptoFarmSystem.ConsumeCoolant(farm, step), Is.True);
        Assert.That(farm.CoolantVolume, Is.Zero);
        Assert.That(CryptoFarmSystem.ConsumeCoolant(farm, step), Is.False);
    }

    [Test]
    public void CoolantDoesNotAllowAnUnfundedFrame()
    {
        var farm = new CryptoFarmComponent { LubricantUnits = 1 };
        Assert.That(CryptoFarmSystem.ConsumeCoolant(farm, 19), Is.False);
        Assert.That(farm.CoolantVolume, Is.Zero);
        farm.CoolantUnits = 1;
        Assert.That(CryptoFarmSystem.ConsumeCoolant(farm, 0), Is.True);
        Assert.That(farm.CoolantVolume, Is.EqualTo(1));
    }

    [Test]
    public async Task WalletOnlyFarmHasNoStorageAndAnUnboundFarmCannotProduceCoins()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings());
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var farm = entities.SpawnEntity("DatafarmCrypto", map.GridCoords);
            Assert.That(entities.HasComponent<StorageComponent>(farm), Is.False);
            Assert.That(entities.HasComponent<UserInterfaceComponent>(farm), Is.False);
            var miner = entities.GetComponent<ItemMinerComponent>(farm);
            miner.PendingPayouts = 1000;
            miner.NeedApcPower = false;
            miner.NeedsAnchored = false;
            miner.NextAt = pair.Server.ResolveDependency<IGameTiming>().CurTime;
            entities.System<ItemMinerSystem>().Update(1);
            Assert.That(miner.PendingPayouts, Is.Zero);
            Assert.That(entities.EntityQuery<DriftingPriceComponent>().Any(), Is.False);
            var check = new ItemMinerCheckEvent(miner.Proto);
            entities.EventBus.RaiseLocalEvent(farm, ref check);
            Assert.That(check.Cancelled, Is.True);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task MergingDifferentCoinPricesAndSplittingPreservesTotalCurrencyValue()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings());
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var stacks = entities.System<StackSystem>();
            var pricing = entities.System<PricingSystem>();
            var donor = entities.SpawnEntity("BitcoinContribcoin", map.GridCoords);
            var recipient = entities.SpawnEntity("BitcoinContribcoin", map.GridCoords);
            stacks.SetCount(donor, 3);
            stacks.SetCount(recipient, 2);
            entities.GetComponent<DriftingPriceComponent>(donor).CurrentPrice = 100;
            entities.GetComponent<DriftingPriceComponent>(recipient).CurrentPrice = 200;
            var before = pricing.GetPrice(donor) + pricing.GetPrice(recipient);
            Assert.That(before, Is.EqualTo(700));
            Assert.That(stacks.TryAdd(donor, recipient, 2), Is.True);
            Assert.That(pricing.GetPrice(donor) + pricing.GetPrice(recipient), Is.EqualTo(before).Within(.0001));
            Assert.That(entities.GetComponent<DriftingPriceComponent>(recipient).CurrentPrice, Is.EqualTo(150));
            var split = stacks.Split(recipient, 1, map.GridCoords)!.Value;
            Assert.That(entities.GetComponent<DriftingPriceComponent>(split).CurrentPrice, Is.EqualTo(150));
            Assert.That(pricing.GetPrice(donor) + pricing.GetPrice(recipient) + pricing.GetPrice(split), Is.EqualTo(before).Within(.0001));
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task UnboundFarmProducesNothingAndLegacyCoinsSurviveLongTermParking()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings());
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var farm = entities.SpawnEntity("DatafarmCrypto", map.GridCoords);
            var parking = entities.System<ParkingSystem>();
            parking.RegisterPurchasedShip(map.Grid, Guid.NewGuid(), 1000, "", "Captain");
            var farms = entities.System<CryptoFarmSystem>();
            var miner = entities.GetComponent<ItemMinerComponent>(farm);
            miner.NeedApcPower = false;
            miner.NeedsAnchored = false;
            miner.SpawnChance = 1;
            miner.MinedSound = null;
            var mining = entities.System<ItemMinerSystem>();
            miner.NextAt = pair.Server.ResolveDependency<IGameTiming>().CurTime;
            mining.Update(0);
            Assert.That(farms.StoredCoins(farm), Is.Zero, "Mining no longer spawns physical output, including when the exchange is closed.");
            var legacy = entities.SpawnEntity("BitcoinContribcoin", map.GridCoords);
            entities.System<StackSystem>().SetCount(legacy, 15);
            // Simulate an old parked machine, including its obsolete serialized storage.
            var containers = entities.System<Robust.Shared.Containers.SharedContainerSystem>();
            var buffer = containers.EnsureContainer<Robust.Shared.Containers.Container>(farm, StorageComponent.ContainerId);
            entities.AddComponent<StorageComponent>(farm).Grid.Add(new Robust.Shared.Maths.Box2i(0, 0, 4, 2));
            entities.AddComponent<UserInterfaceComponent>(farm);
            Assert.That(containers.Insert(legacy, buffer), Is.True);
            var restored = parking.LoadSnapshot(parking.FilteredSnapshot(map.Grid));
            var loaded = entities.EntityQuery<CryptoFarmComponent, TransformComponent>(true)
                .Single(entry => entry.Item2.GridUid == restored).Item1.Owner;
            Assert.That(farms.StoredCoins(loaded), Is.EqualTo(15));
            farms.RetireLegacyStorage(loaded);
            farms.RetireLegacyStorage(loaded);
            Assert.That(entities.HasComponent<StorageComponent>(loaded), Is.False);
            Assert.That(entities.HasComponent<UserInterfaceComponent>(loaded), Is.False);
            Assert.That(containers.TryGetContainer(loaded, StorageComponent.ContainerId, out _), Is.False);
            int CoinsOn(EntityUid grid) => entities.EntityQuery<DriftingPriceComponent, TransformComponent>(true)
                .Where(entry => entry.Item2.GridUid == grid && !entities.IsQueuedForDeletion(entry.Item1.Owner))
                .Sum(entry => entities.GetComponent<StackComponent>(entry.Item1.Owner).Count);
            Assert.That(CoinsOn(restored), Is.EqualTo(15));
            var second = parking.LoadSnapshot(parking.FilteredSnapshot(restored));
            var loadedAgain = entities.EntityQuery<CryptoFarmComponent, TransformComponent>(true)
                .Single(entry => entry.Item2.GridUid == second).Item1.Owner;
            Assert.That(entities.HasComponent<StorageComponent>(loadedAgain), Is.False);
            Assert.That(CoinsOn(second), Is.EqualTo(15));
            entities.DeleteEntity(restored);
            entities.DeleteEntity(second);
        });
        await pair.CleanReturnAsync();
    }
}
