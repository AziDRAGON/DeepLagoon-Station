using System.Collections.Generic;
using Content.Server._DeepLagoon.CryptoFarm;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class CryptoFarmBreakdownTests
{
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
