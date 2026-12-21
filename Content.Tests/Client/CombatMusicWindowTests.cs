using System;
using Content.Client.Audio;
using NUnit.Framework;

namespace Content.Tests.Client;

[TestFixture]
public sealed class CombatMusicWindowTests
{
    [Test]
    public void HitsExtendOnlyTheEnd()
    {
        var window = new CombatMusicWindow();
        Assert.That(window.Advance(100, 1, 9, false), Is.Null);
        window.Hit();
        Assert.That(window.Advance(.75f, 1, 9, false), Is.Null);
        window.Hit();
        Assert.That(window.Advance(.25f, 1, 9, false), Is.True);
        Assert.That(window.Advance(4.5f, 1, 9, true), Is.Null);
        window.Hit();
        Assert.That(window.Advance(4.75f, 1, 9, true), Is.Null);
        Assert.That(window.Advance(.25f, 1, 9, true), Is.False);
        Assert.That(window.Advance(10, 1, 9, false), Is.Null);
    }

    [TestCase(30)]
    [TestCase(60)]
    [TestCase(144)]
    public void ReturnUsesTheFullFadeAndEndsAtNine(int frequency)
    {
        var dt = 1f / frequency;
        var window = new CombatMusicWindow();
        window.Hit();
        var playing = false;
        var mix = 0f;
        for (var tick = 1; tick <= frequency * 10; tick++)
        {
            var next = window.Advance(dt, 1, 9, playing, !playing && mix > 0);
            if (next != null)
                playing = next.Value;
            mix = ContentAudioSystem.StepPlainsMix(mix, dt, playing, window.FadeScale);
            if (tick == frequency * 5 - 1)
                Assert.That(mix, Is.EqualTo(1f));
            if (tick == frequency * 7)
                Assert.That(mix, Is.EqualTo(.5f).Within(dt));
            if (tick == frequency * 9 + 1)
                Assert.That(mix, Is.Zero);
        }
    }

    [TestCase(30)]
    [TestCase(60)]
    [TestCase(144)]
    public void ShortTimeoutsIncludeBothFades(int frequency)
    {
        var dt = 1f / frequency;
        for (var delay = 1; delay <= 10; delay++)
        for (var silence = 1; silence <= delay + 8; silence++)
        {
            var window = new CombatMusicWindow();
            window.Hit();
            var playing = false;
            var mix = 0f;
            var peak = 0f;
            var end = 0;
            for (var tick = 1; tick <= (silence + 1) * frequency; tick++)
            {
                var next = window.Advance(dt, delay, silence, playing, !playing && mix > 0);
                playing = next ?? playing;
                mix = ContentAudioSystem.StepPlainsMix(mix, dt, playing, window.FadeScale);
                peak = MathF.Max(peak, mix);
                if (mix > 0)
                    end = tick + 1;
            }

            // A single hit which expired during the entry delay must stay silent.
            if (silence <= delay)
            {
                Assert.That(peak, Is.Zero);
                continue;
            }

            Assert.That(peak, Is.GreaterThan(.9f), $"Peak at {delay}/{silence}");
            Assert.That(end, Is.EqualTo(silence * frequency).Within(2), $"End at {delay}/{silence}");
        }
    }

    [Test]
    public void SustainedDamageCanOutlastALongEntryDelay()
    {
        var window = new CombatMusicWindow();
        for (var i = 0; i < 5; i++)
        {
            window.Hit();
            Assert.That(window.Advance(.5f, 3, 1, false), Is.Null);
        }
        window.Hit();
        Assert.That(window.Advance(.5f, 3, 1, false), Is.True);
        Assert.That(window.FadeScale, Is.EqualTo(1f / 7f).Within(.0001f));
    }

    [Test]
    public void NewHitReversesReturnFromCurrentLevel()
    {
        var window = new CombatMusicWindow();
        window.Hit();
        Assert.That(window.Advance(1, 1, 9, false), Is.True);
        Assert.That(window.Advance(4, 1, 9, true), Is.False);
        var mix = ContentAudioSystem.StepPlainsMix(1, 2, false);
        Assert.That(mix, Is.EqualTo(.5f));
        window.Hit();
        Assert.That(window.Advance(.03f, 1, 9, false, returning: true), Is.True);
        Assert.That(ContentAudioSystem.StepPlainsMix(mix, .03f, true), Is.EqualTo(.51f).Within(.0001f));
        Assert.That(window.Advance(4.95f, 1, 9, true), Is.Null);
        Assert.That(window.Advance(.03f, 1, 9, true), Is.False);
    }

    [Test]
    public void BothTracksChangeGraduallyAcrossTheWholeFade()
    {
        var previous = ContentAudioSystem.PlainsWeights(0f);
        Assert.That(previous, Is.EqualTo((1f, 0f)));
        for (var i = 1; i <= 120; i++)
        {
            var next = ContentAudioSystem.PlainsWeights(i / 120f);
            Assert.That(previous.Explore - next.Explore, Is.InRange(0f, .021f));
            Assert.That(next.Battle - previous.Battle, Is.InRange(0f, .021f));
            if (i < 120)
            {
                Assert.That(next.Explore, Is.Positive);
                Assert.That(next.Battle, Is.Positive);
            }
            previous = next;
        }
        Assert.That(previous, Is.EqualTo((0f, 1f)));
    }

    [Test]
    public void OtherTracksKeepTheirOwnFadeDuration()
    {
        var window = new CombatMusicWindow();
        window.Hit();
        Assert.That(window.Advance(1, 1, 9, false, fadeDuration: 2), Is.True);
        Assert.That(window.Advance(5.9f, 1, 9, true, fadeDuration: 2), Is.Null);
        Assert.That(window.Advance(.11f, 1, 9, true, fadeDuration: 2), Is.False);
    }

    [Test]
    public void ResetAndExpiredHitsCannotStartMusic()
    {
        var window = new CombatMusicWindow();
        window.Hit();
        Assert.That(window.Advance(2, 3, 1, false), Is.Null);
        Assert.That(window.Advance(2, 3, 1, false), Is.Null);
        window.Hit();
        window = default;
        Assert.That(window.Advance(1, 1, 9, false), Is.Null);
    }
}
