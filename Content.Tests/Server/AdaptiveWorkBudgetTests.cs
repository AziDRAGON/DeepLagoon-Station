using System;
using System.Diagnostics;
using Content.Server._DeepLagoon.Performance;
using NUnit.Framework;

namespace Content.Tests.Server;

[TestFixture]
public sealed class AdaptiveWorkBudgetTests
{
    [Test]
    public void LateMapRetirementBacksOffAfterAnExpensiveCallbackAndKeepsNormalTurns()
    {
        long clock = 0;
        var budget = new AdaptiveWorkBudget(() => clock);
        bool Tick(bool boost, int costMs)
        {
            budget.Begin(true, .25, 48);
            clock += Stopwatch.Frequency / 20;
            using var slice = budget.AcquireRetirement(.001, boost);
            if (slice.Granted) clock += Stopwatch.Frequency * costMs / 1000;
            return slice.Granted;
        }
        for (var tick = 1; tick <= 8; tick++)
            Assert.That(Tick(tick > 4, 1), Is.EqualTo(tick is 2 or 6 or 8));
        Assert.That(budget.ExtraRetirementSlices, Is.EqualTo(1));
        for (var tick = 9; tick <= 20; tick++)
            Assert.That(Tick(true, tick == 12 ? 6 : 1), Is.EqualTo(tick % 4 == 2 || tick == 12));
        Assert.That(budget.ExtraRetirementSlices, Is.EqualTo(2));
        clock += 5 * Stopwatch.Frequency;
        for (var tick = 21; tick <= 24; tick++)
            Assert.That(Tick(true, 1), Is.EqualTo(tick % 2 == 0));
        Assert.That(budget.ExtraRetirementSlices, Is.EqualTo(3));
    }

    [Test]
    public void NoExtraRetirementDuringAStallOrAfterSlowNormalWork()
    {
        long clock = 0;
        var budget = new AdaptiveWorkBudget(() => clock);
        for (var tick = 1; tick <= 10; tick++)
        {
            budget.Begin(true, .25, 48);
            clock += tick == 4 ? Stopwatch.Frequency : Stopwatch.Frequency / 20;
            using var slice = budget.AcquireRetirement(.001, true);
            Assert.That(slice.Granted, Is.EqualTo(tick % 4 == 2));
            if (tick == 6) clock += Stopwatch.Frequency / 200;
        }
        Assert.That(budget.ExtraRetirementSlices, Is.Zero);
    }

    [Test]
    public void ExtraRetirementCountsRealWorkAgainstOneSecondLimit()
    {
        long clock = 0;
        var budget = new AdaptiveWorkBudget(() => clock);
        for (var tick = 1; tick <= 20; tick++)
        {
            budget.Begin(true, .25, 48);
            clock += Stopwatch.Frequency / 25;
            using var slice = budget.AcquireRetirement(.001, true);
            if (slice.Granted) clock += Stopwatch.Frequency / 500;
            Assert.That(slice.Granted, Is.EqualTo(tick % 4 == 2 || tick % 4 == 0 && tick <= 16));
        }
        Assert.That(budget.ExtraRetirementSlices, Is.EqualTo(4));
    }

    [Test]
    public void EarlierLaneCannotConsumeReservationsAndNextTickRestoresThem()
    {
        long clock = 0;
        var budget = new AdaptiveWorkBudget(() => clock);
        budget.Begin(true, 1, 20);
        using (var generation = budget.Acquire(AdaptiveWorkKind.Generation, .01))
        {
            Assert.That(generation.Seconds, Is.EqualTo(.001).Within(1.0 / Stopwatch.Frequency));
            clock = generation.Deadline;
        }
        using (var exhausted = budget.Acquire(AdaptiveWorkKind.Generation, .01))
            Assert.That(exhausted.Granted, Is.False);
        using (var cleanup = budget.Acquire(AdaptiveWorkKind.MapDeletion, .01))
        {
            Assert.That(cleanup.Granted, Is.True);
            clock = cleanup.Deadline;
        }
        budget.Begin(true, 1, 20);
        using var next = budget.Acquire(AdaptiveWorkKind.Generation, .01);
        Assert.That(next.Granted, Is.True);
    }

    [Test]
    public void AtomicOverrunIsChargedAndAllLanesProgressAfterExpiredDeadlines()
    {
        long clock = 0;
        var budget = new AdaptiveWorkBudget(() => clock);
        budget.Begin(true, .125, 70);
        using (var atomic = budget.Acquire(AdaptiveWorkKind.Generation, .002))
        {
            Assert.That(atomic.Granted, Is.True);
            clock += Stopwatch.Frequency / 100; // Uninterruptible ten-millisecond callback.
        }
        Assert.That(budget.UsedMilliseconds, Is.GreaterThan(budget.BudgetMilliseconds));
        var turns = new int[Enum.GetValues<AdaptiveWorkKind>().Length];
        for (var tick = 0; tick < 8; tick++)
        {
            budget.Begin(true, .125, 70);
            clock += Stopwatch.Frequency; // Core workload exhausted the tick deadline.
            for (var i = 0; i < turns.Length; i++)
            {
                using var slice = budget.Acquire((AdaptiveWorkKind)i, .001);
                if (!slice.Granted) continue;
                turns[i]++;
                clock = slice.Deadline;
            }
        }
        Assert.That(turns, Is.All.Positive);
        Assert.That(turns[(int)AdaptiveWorkKind.MapDeletion], Is.EqualTo(2));
        Assert.That(turns[(int)AdaptiveWorkKind.Generation], Is.EqualTo(2));
    }

    [TestCase(1.0, 20)]
    [TestCase(.125, 70)]
    public void MaintenanceFitsInOriginalTotalAndLeavesRoomForGridDeletion(double factor, double tick)
    {
        long clock = 0;
        var budget = new AdaptiveWorkBudget(() => clock);
        budget.Begin(true, factor, tick);
        foreach (var kind in Enum.GetValues<AdaptiveWorkKind>())
        {
            using var slice = budget.Acquire(kind, .01);
            Assert.That(slice.Granted, Is.True);
            if (kind == AdaptiveWorkKind.MapDeletion)
                Assert.That(slice.Seconds, Is.EqualTo(.001 * factor).Within(1.0 / Stopwatch.Frequency));
            clock = slice.Deadline;
        }
        Assert.That(budget.UsedMilliseconds, Is.LessThanOrEqualTo(budget.BudgetMilliseconds));
        Assert.That(budget.BudgetMilliseconds, Is.EqualTo(4 * factor).Within(1e-3));
    }

    [Test]
    public void DisabledBudgetKeepsNormalAllowanceAndRejectsRecursiveLane()
    {
        var budget = new AdaptiveWorkBudget(() => 0);
        budget.Begin(false, 1, 1000);
        using var slice = budget.Acquire(AdaptiveWorkKind.NpcPlanning, .004);
        Assert.That(slice.Seconds, Is.EqualTo(.004).Within(1.0 / Stopwatch.Frequency));
        Assert.Throws<InvalidOperationException>(() => budget.Acquire(AdaptiveWorkKind.NpcPlanning, .004));
    }
}
