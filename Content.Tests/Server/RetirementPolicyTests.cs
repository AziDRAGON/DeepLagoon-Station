using System;
using System.Diagnostics;
using System.Linq;
using Content.Server._DeepLagoon.Performance;
using NUnit.Framework;

namespace Content.Tests.Server;

[TestFixture]
public sealed class RetirementPolicyTests
{
    private const int All = (1 << RetirementPolicy.WeightedCount) - 1;
    private const int Maps = 1 << (int)RetirementClass.LargeMap;

    [Test]
    public void DungeonAdmissionHasSeparateStopAndResumeThresholds()
    {
        Assert.That(RetirementPolicy.DeferDungeon(23999, false), Is.False);
        Assert.That(RetirementPolicy.DeferDungeon(24000, false), Is.True);
        Assert.That(RetirementPolicy.DeferDungeon(12001, true), Is.True);
        Assert.That(RetirementPolicy.DeferDungeon(12000, true), Is.False);
    }

    [Test]
    public void MapPressureRedistributesTimeWithoutStarvingOtherLanes()
    {
        var policy = new RetirementPolicy { BoostMaps = true };
        var shares = Run(policy, All);
        Assert.That(shares[3], Is.EqualTo(45d / 135).Within(.005));
        Assert.That(shares, Is.All.GreaterThan(.1));
        policy.Reset();
        Assert.That(policy.BoostMaps, Is.False);
    }

    [TestCase(20.7, 20.7, 47, true)]
    [TestCase(16.9, 20.7, 58, false)]
    [TestCase(19, 25, 50, false)]
    [TestCase(21, 17, 47, false)]
    [TestCase(21, 21, 61, false)]
    [TestCase(double.NaN, 21, 45, false)]
    public void ExtraProgressRequiresStableTicks(double tps, double reference, double work, bool expected)
        => Assert.That(RetirementPolicy.CanAccelerate(tps, reference, work), Is.EqualTo(expected));

    [TestCase(true)]
    [TestCase(false)]
    public void BatchHeadroomUsesTheLiveTickEvenWithALowTrailingAverage(bool adaptive)
    {
        long clock = 0;
        var budget = new AdaptiveWorkBudget(() => clock);
        budget.Begin(adaptive, 1, 5);
        Assert.That(budget.HasBatchHeadroom, Is.True);
        clock += Stopwatch.Frequency / 30 - Stopwatch.Frequency / 1000;
        Assert.That(budget.HasBatchHeadroom, Is.False);
        clock += Stopwatch.Frequency;
        Assert.That(budget.HasBatchHeadroom, Is.False);
        budget.Begin(adaptive, 1, 5);
        Assert.That(budget.HasBatchHeadroom, Is.True);
    }

    private static double[] Run(RetirementPolicy policy, int ready, int promoted = 0, int overdue = 0)
    {
        double[] costs = [.02, .12, .07, .35];
        var served = new double[costs.Length];
        for (var i = 0; i < 50_000; i++)
        {
            var lane = policy.Select(ready, promoted, overdue);
            Assert.That((ready & (1 << lane)) != 0, Is.True);
            served[lane] += costs[lane];
            policy.Charge(costs[lane]);
        }
        var total = served.Sum();
        return served.Select(ms => ms / total).ToArray();
    }

    [Test]
    public void HeterogeneousBranchesShareTimeAndIdleReservationsAreRedistributed()
    {
        var policy = new RetirementPolicy();
        Assert.That(Run(policy, All), Is.EqualTo(new[] { .45, .30, .15, .10 }).Within(.005));
        Assert.That(Run(policy, 0b0011), Is.EqualTo(new[] { .60, .40, 0, 0 }).Within(.005));
        Assert.That(Run(policy, Maps), Is.EqualTo(new[] { 0d, 0, 0, 1 }));
    }

    [Test]
    public void AgePromotionAndReservedTurnsLeaveProgressForEveryLane()
    {
        var policy = new RetirementPolicy();
        Assert.That(RetirementPolicy.PromotionAge, Is.EqualTo(TimeSpan.FromMinutes(5)));
        Assert.That(RetirementPolicy.ReservedAge, Is.EqualTo(TimeSpan.FromMinutes(15)));
        Assert.That(RetirementPolicy.WarningAge, Is.EqualTo(TimeSpan.FromMinutes(30)));
        var boosted = Run(policy, All, Maps);
        Assert.That(boosted[3], Is.EqualTo(20d / 110).Within(.005));
        var reserved = Run(policy, All, Maps, Maps);
        Assert.That(reserved[3], Is.GreaterThan(boosted[3]));
        Assert.That(reserved, Is.All.GreaterThan(0));
        // Even a lane whose last callback blocked for seconds gets another
        // reserved turn within four bursts, regardless of its accounting debt.
        policy.Reset();
        for (var turn = 1; turn <= 16; turn++)
        {
            var lane = policy.Select(All, Maps, Maps);
            if (turn % 4 == 0) Assert.That(lane, Is.EqualTo(3));
            policy.Charge(lane == 3 ? 10000 : .5);
        }
    }

    [TestCase(96, 116, 95, 0, 0, 0)]
    [TestCase(0, 0, 0, 12288, 14746, 12287)]
    public void SpacePressureHasHysteresisAndNeverStopsRetirement(int r1, int r2, int r3, int e1, int e2, int e3)
    {
        var policy = new RetirementPolicy();
        policy.ObservePressure(r1, e1);
        Assert.That(policy.BoostSpace, Is.True);
        Assert.That(policy.ThrottleSpaceCaptures, Is.False);
        Assert.That(Run(policy, All)[1], Is.EqualTo(60d / 130).Within(.005));
        policy.ObservePressure(r2, e2);
        Assert.That(policy.ThrottleSpaceCaptures, Is.True);
        policy.ObservePressure(r1, e1);
        Assert.That(policy.ThrottleSpaceCaptures, Is.True);
        Assert.That(Run(policy, All), Is.All.GreaterThan(0));
        policy.ObservePressure(r3, e3);
        Assert.That(policy.ThrottleSpaceCaptures || policy.BoostSpace, Is.False);
    }
}
