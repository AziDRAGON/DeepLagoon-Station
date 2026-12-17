using Content.Server._DeepLagoon.Performance;
using NUnit.Framework;

namespace Content.Tests.Server;

[TestFixture]
public sealed class AdaptiveLoadPolicyTests
{
    [Test]
    public void OneSlowWindowDoesNotLowerQualityButSustainedOverloadDoes()
    {
        var policy = new AdaptiveLoadPolicy();
        policy.Observe(0, 30, 20, 50, 5, -1, 2, 20);
        policy.Observe(1, 30, 30, 20, 5, -1, 2, 20);
        Assert.That(policy.Level, Is.Zero);
        for (var second = 2; second <= 4; second++) policy.Observe(second, 30, 24, 40, 5, -1, 2, 20);
        Assert.That(policy.Level, Is.EqualTo(1));
    }

    [Test]
    public void RecoveryWaitsForContinuousHeadroomAndDoesNotJumpToFullQuality()
    {
        var policy = new AdaptiveLoadPolicy();
        policy.Observe(0, 30, 30, 20, 5, 3, 2, 20);
        for (var second = 1; second <= 20; second++) policy.Observe(second, 30, 30, 20, 5, -1, 2, 20);
        Assert.That(policy.Level, Is.EqualTo(3));
        policy.Observe(21, 30, 30, 20, 5, -1, 2, 20);
        Assert.That(policy.Level, Is.EqualTo(2));
        policy.Observe(22, 30, 27, 38, 5, -1, 2, 20);
        for (var second = 23; second <= 42; second++) policy.Observe(second, 30, 30, 20, 5, -1, 2, 20);
        Assert.That(policy.Level, Is.EqualTo(2));
        policy.Observe(43, 30, 30, 20, 5, -1, 2, 20);
        Assert.That(policy.Level, Is.EqualTo(1));
    }

    [Test]
    public void VerySlowTicksStillAllowDegradationButPausedTimeIsNotOverload()
    {
        var policy = new AdaptiveLoadPolicy();
        policy.Observe(0, 30, .1, 10000, 5, -1, 2, 20);
        policy.Observe(10, 30, .1, 10000, 5, -1, 2, 20);
        Assert.That(policy.Level, Is.EqualTo(1));
        policy.PauseObservation();
        policy.Observe(3600, 30, 30, 20, 5, -1, 2, 20);
        Assert.That(policy.Level, Is.EqualTo(1));
    }

    [Test]
    public void AdministratorLimitAndForcedNormalQualityTakePrecedence()
    {
        var policy = new AdaptiveLoadPolicy();
        policy.Observe(0, 30, 10, 100, 2, 5, 2, 20);
        Assert.That(policy.Level, Is.EqualTo(2));
        policy.Observe(1, 30, 10, 100, 2, 0, 2, 20);
        Assert.That(policy.Level, Is.Zero);
        Assert.That(policy.Reason, Is.EqualTo("manual"));
    }

    [Test]
    public void BriefPeriodicSpikesDoNotTrapHealthyServerInReducedQuality()
    {
        var policy = new AdaptiveLoadPolicy();
        var window = new AdaptiveLoadWindow();
        policy.Observe(0, 30, 30, 20, 5, 5, 2, 20);
        for (var second = 1; second <= 110; second++)
        {
            var work = second % 13 == 0 ? 39d : 21d;
            window.Add(1, 30, work * 30, 30);
            policy.Observe(second, 30, 30, work, 5, -1, 2, 20, window.Tps, window.WorkMs);
        }
        Assert.That(policy.Level, Is.Zero, "A short spike every 13 seconds must not reset every 20-second recovery interval.");
    }

    [Test]
    public void RecoveryWindowWeightsTicksAndElapsedTimeAndClearsPausedHistory()
    {
        var window = new AdaptiveLoadWindow();
        window.Add(1, 30, 600, 30);
        window.Add(4, 60, 3000, 60);
        Assert.That(window.Tps, Is.EqualTo(18));
        Assert.That(window.WorkMs, Is.EqualTo(40));
        window.Clear();
        window.Add(1, 30, 600, 30);
        Assert.That(window.Tps, Is.EqualTo(30));
        Assert.That(window.WorkMs, Is.EqualTo(20));
    }
}
