using Content.Server._DeepLagoon.Performance;
using NUnit.Framework;

namespace Content.Tests._DeepLagoon;

[TestFixture]
public sealed class RoundStartGcTests
{
    [TestCase(0, 20, 21, 512, 0, false)]
    [TestCase(-1, 20, 21, 512, 0, false)]
    [TestCase(128, 20, 20, 512, 0, false)]
    [TestCase(128, 20, 19, 512, 0, false)]
    [TestCase(128, 20, 21, 127, 0, false)]
    [TestCase(128, 20, 21, 160, 33, false)]
    [TestCase(128, 20, 21, 160, 32, true)]
    [TestCase(128, 44, 65, 437, 22, true)]
    [TestCase(int.MaxValue, 44, 65, 437, 22, false)]
    public void RequiresFreshLargeLiveGeneration(int threshold, long initial, long current, long size,
        long fragmented, bool expected)
    {
        const long mib = 1024 * 1024;
        Assert.That(RoundStartGc.ShouldCollect(threshold, initial, current, size * mib, fragmented * mib),
            Is.EqualTo(expected));
    }
}
