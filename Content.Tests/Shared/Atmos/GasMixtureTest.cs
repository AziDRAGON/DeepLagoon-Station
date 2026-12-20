using Content.Shared.Atmos;
using NUnit.Framework;

namespace Content.Tests.Shared.Atmos;

[TestFixture, TestOf(typeof(GasMixture))]
[Parallelizable(ParallelScope.All)]
public sealed class GasMixtureTest
{
    [TestCase(false)]
    [TestCase(true)]
    public void ReusedTransferMatchesRemove(bool immutable)
    {
        var scratch = new GasMixture();
        foreach (var amount in new[] { 5f, 0f, 0.0000001f, 30f, -1f, 120f })
        {
            var source = new GasMixture(125) { Temperature = 327 };
            source.SetMoles(Gas.Oxygen, 20);
            source.SetMoles(Gas.Nitrogen, 10);
            var baseline = new GasMixture(source);
            if (immutable)
            {
                source.MarkImmutable();
                baseline.MarkImmutable();
            }
            var expected = baseline.Remove(amount);
            source.RemoveInto(amount, scratch);
            Assert.That(scratch.Volume, Is.EqualTo(expected.Volume));
            Assert.That(scratch.Temperature, Is.EqualTo(expected.Temperature));
            Assert.That(scratch, Is.EquivalentTo(expected));
            Assert.That(source, Is.EquivalentTo(baseline));
        }
    }

    [Test]
    public void TestEnumerate()
    {
        var mixture = new GasMixture();
        mixture.SetMoles(Gas.Oxygen, 20);
        mixture.SetMoles(Gas.Nitrogen, 10);
        mixture.SetMoles(Gas.Plasma, 80);

        var expectedList = new (Gas, float)[Atmospherics.TotalNumberOfGases];
        for (var i = 0; i < Atmospherics.TotalNumberOfGases; i++)
        {
            expectedList[i].Item1 = (Gas)i;
        }

        expectedList[(int)Gas.Oxygen].Item2 = 20f;
        expectedList[(int)Gas.Nitrogen].Item2 = 10f;
        expectedList[(int)Gas.Plasma].Item2 = 80f;

        Assert.That(mixture, Is.EquivalentTo(expectedList));
    }
}
