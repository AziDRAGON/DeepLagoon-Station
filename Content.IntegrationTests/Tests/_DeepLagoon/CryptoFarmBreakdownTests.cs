using System;
using System.Collections.Generic;
using System.Numerics;
using Content.Server._DeepLagoon.CryptoFarm;
using Content.Server.EUI;
using Content.Shared._DeepLagoon.CryptoFarm;
using Moq;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Random;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class CryptoFarmBreakdownTests
{
    [Test, NonParallelizable]
    public async Task RepairSessionTimesOutOnlyAfterSixtySecondsWithoutACurrentAnswer()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = true, Destructive = true });
        var map = await pair.CreateTestMap();
        var server = pair.Server;
        var em = server.EntMan;
        await server.WaitAssertion(() =>
        {
            var uid = em.SpawnEntity("DatafarmCrypto", map.GridCoords);
            var farm = em.GetComponent<CryptoFarmComponent>(uid);
            farm.Broken = true;
            var body = em.SpawnEntity("MobHuman", map.GridCoords.Offset(Vector2.UnitX));
            var player = pair.Player!;
            server.PlayerMan.SetAttachedEntity(player, body);
            var now = TimeSpan.Zero;
            var clock = new Mock<IGameTiming>();
            clock.SetupGet(t => t.RealTime).Returns(() => now);
            var random = new Mock<IRobustRandom>();
            random.Setup(r => r.Next(10)).Returns(0); // Both operands are zero.
            var ui = new CryptoFarmRepairEui(em.System<CryptoFarmSystem>(), uid, farm, body, random.Object, clock.Object);
            server.ResolveDependency<EuiManager>().OpenEui(ui, player);
            CryptoFarmRepairState State() => (CryptoFarmRepairState) ui.GetNewState();
            var first = State().Challenge;
            now = TimeSpan.FromSeconds(59);
            ui.HandleMessage(new CryptoFarmRepairAnswer(first, 0, 1));
            var current = State().Challenge;
            Assert.That(current, Is.Not.EqualTo(first));
            now += TimeSpan.FromSeconds(59);
            Assert.That(ui.Valid(), Is.True);
            ui.HandleMessage(new CryptoFarmRepairAnswer(current, 0, 0));
            Assert.That(State().Step, Is.EqualTo(1));
            now += TimeSpan.FromSeconds(59);
            Assert.That(ui.Valid(), Is.True);
            ui.HandleMessage(new CryptoFarmRepairAnswer(first, 1, 0));
            ui.HandleMessage(new CryptoFarmRepairAnswer(current, 0, 0));
            ui.HandleMessage(new CryptoFarmRepairAnswer(current, 1, 10));
            now += TimeSpan.FromSeconds(1);
            Assert.That(ui.Valid(), Is.False);
            ui.HandleMessage(new CryptoFarmRepairAnswer(current, 1, 0));
            Assert.That(ui.IsShutDown, Is.True);
            Assert.That(State().Step, Is.EqualTo(1));
            Assert.That(farm.Broken, Is.True);
        });
        await pair.CleanReturnAsync();
    }

    [TestCase(false, 600, 0.60f)]
    [TestCase(true, 1200, 0.20f)]
    public void BreakdownRollOccursAtActiveWorkThreshold(bool coolant, double seconds, float chance)
    {
        var farm = new CryptoFarmComponent();
        var rolls = new List<float>();
        bool Roll(float p) { rolls.Add(p); return true; }
        Assert.That(CryptoFarmSystem.AdvanceBreakdown(farm, coolant ? 0 : seconds - 1,
            coolant ? seconds - 1 : 0, Roll), Is.False);
        Assert.That(rolls, Is.Empty);
        Assert.That(CryptoFarmSystem.AdvanceBreakdown(farm, coolant ? 0 : 1, coolant ? 1 : 0, Roll), Is.True);
        Assert.That(rolls, Is.EqualTo(new[] { chance }));
        Assert.That(farm.Broken, Is.True);
        CryptoFarmSystem.AdvanceBreakdown(farm, 600, 1200, Roll);
        Assert.That(rolls.Count, Is.EqualTo(1));
        CryptoFarmSystem.ResetBreakdown(farm);
        Assert.That(farm.Broken, Is.False);
        Assert.That(farm.LubricantWorkSeconds, Is.Zero);
        Assert.That(farm.CoolantWorkSeconds, Is.Zero);
    }

    [Test]
    public void ChangingFluidDoesNotEraseWorkAndFailedRollRepeats()
    {
        var farm = new CryptoFarmComponent();
        var rolls = new List<float>();
        bool Roll(float chance) { rolls.Add(chance); return false; }
        CryptoFarmSystem.AdvanceBreakdown(farm, 300, 0, Roll);
        CryptoFarmSystem.AdvanceBreakdown(farm, 0, 1200, Roll);
        CryptoFarmSystem.AdvanceBreakdown(farm, 300, 0, Roll);
        CryptoFarmSystem.AdvanceBreakdown(farm, 600, 0, Roll);
        Assert.That(rolls, Is.EqualTo(new[] { 0.20f, 0.60f, 0.60f }));
        Assert.That(farm.Broken, Is.False);
    }

    [TestCase(6, 7, false, 1)]
    [TestCase(1, 8, false, 7)]
    [TestCase(8, 4, true, 2)]
    [TestCase(4, 4, false, 0)]
    public void RepairMath(int a, int b, bool add, int expected)
        => Assert.That(CryptoFarmRepairEui.CalculateAnswer(a, b, add), Is.EqualTo(expected));
}
