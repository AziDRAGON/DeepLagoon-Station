using System.Collections.Generic;
using Content.Server._DeepLagoon.CryptoFarm;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class CryptoFarmConfigTests
{
    [Test]
    public void RuntimeAndCapacityDetermineConsumption()
    {
        var balance = CryptoFarmSettings.Default with { Capacity = 200, LubricantRuntimeMinutes = 10, CoolantRuntimeMinutes = 40 };
        var farm = new CryptoFarmComponent { LubricantUnits = 100, CoolantUnits = 100 };
        Assert.That(farm.GetRemainingCoolantSeconds(balance), Is.EqualTo(1500));
        Assert.That(CryptoFarmSystem.ConsumeCoolant(farm, 300, balance), Is.True);
        Assert.That(farm.LubricantUnits, Is.Zero.Within(0.000001));
        Assert.That(farm.CoolantUnits, Is.EqualTo(100).Within(0.000001));
        Assert.That(farm.GetRemainingCoolantSeconds(balance), Is.EqualTo(1200).Within(0.000001));
    }

    [Test]
    public void CustomBreakdownChanceAndInterval()
    {
        var balance = CryptoFarmSettings.Default with { LubricantIntervalSeconds = 60, LubricantChance = 0.75f,
            CoolantIntervalSeconds = 120, CoolantChance = 0.05f };
        var farm = new CryptoFarmComponent();
        var rolls = new List<float>();
        bool Roll(float chance) { rolls.Add(chance); return false; }
        CryptoFarmSystem.AdvanceBreakdown(farm, 59, 0, Roll, balance);
        Assert.That(rolls, Is.Empty);
        CryptoFarmSystem.AdvanceBreakdown(farm, 1, 0, Roll, balance);
        CryptoFarmSystem.AdvanceBreakdown(farm, 0, 120, Roll, balance);
        Assert.That(rolls, Is.EqualTo(new[] { 0.75f, 0.05f }));
        Assert.That(farm.Broken, Is.False);
    }

    [Test]
    public void DisabledBreakdownsPauseProgressAndZeroChanceCannotBreak()
    {
        var farm = new CryptoFarmComponent { LubricantWorkSeconds = 100 };
        var balance = CryptoFarmSettings.Default with { BreakdownsEnabled = false };
        Assert.That(CryptoFarmSystem.AdvanceBreakdown(farm, 1000, 1000, _ => true, balance), Is.False);
        Assert.That(farm.LubricantWorkSeconds, Is.EqualTo(100));
        Assert.That(farm.CoolantWorkSeconds, Is.Zero);
        balance = balance with { BreakdownsEnabled = true, LubricantChance = 0 };
        Assert.That(CryptoFarmSystem.AdvanceBreakdown(farm, 500, 0, _ => true, balance), Is.False);
        Assert.That(farm.LubricantWorkSeconds, Is.Zero);
        farm.Broken = true;
        Assert.That(CryptoFarmSystem.AdvanceBreakdown(farm, 0, 0, _ => false, balance with { BreakdownsEnabled = false }), Is.True);
    }

    [Test]
    public void LoweringIntervalDoesNotRollHistoricalBacklogOrInactiveFluid()
    {
        var farm = new CryptoFarmComponent { LubricantWorkSeconds = 500 };
        var balance = CryptoFarmSettings.Default with { LubricantIntervalSeconds = 60 };
        var count = 0;
        bool Roll(float _) { count++; return false; }
        CryptoFarmSystem.AdvanceBreakdown(farm, 0, 1, Roll, balance);
        Assert.That(count, Is.Zero);
        CryptoFarmSystem.AdvanceBreakdown(farm, 1, 0, Roll, balance);
        Assert.That(count, Is.EqualTo(1));
        Assert.That(farm.LubricantWorkSeconds, Is.EqualTo(21).Within(0.000001));
    }
}
