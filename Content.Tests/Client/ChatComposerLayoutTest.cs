using System.Numerics;
using Content.Client.UserInterface.Systems.Chat.Controls;
using Content.Shared.Chat;
using NUnit.Framework;

namespace Content.Tests.Client;

[TestFixture]
public sealed class ChatComposerLayoutTest
{
    [TestCase(1920, 1080, 1f)]
    [TestCase(1280, 720, 1.5f)]
    [TestCase(400, 250, 1.5f)]
    public void FitKeepsTheWholeWindowVisibleWithoutChangingThePreference(int width, int height, float scale)
    {
        var screen = new Vector2(width, height) / scale;
        var original = ChatComposerLayout.Capture(new(1340, 800), new(580, 280), new(1920, 1080));
        var (position, size) = ChatComposerLayout.Fit(original, screen, Vector2.Zero, false);
        Assert.That(position, Is.EqualTo(screen - size));
        Assert.That(size, Is.EqualTo(Vector2.Min(screen, original.Size)));
        Assert.That(ChatComposerLayout.Fit(original, screen, Vector2.Zero, true), Is.EqualTo((position, size)));
        Assert.That(ChatComposerLayout.Fit(original, new(1920, 1080), Vector2.Zero, false),
            Is.EqualTo((new Vector2(1340, 800), new Vector2(580, 280))));
    }

    [Test]
    public void DragAndResetPreserveWebSettingsTabsAndPins()
    {
        var settings = new ChatTabsSettings
        {
            Tabs = { new ChatTabSettings { Name = "Радио", Channels = ChatChannel.Radio } },
            WebState = "{\"highlightText\":\"" + new string('я', 9000) + "\"}",
            PinnedEmotes = { "Wave" }
        };
        var original = settings.Serialize();
        var legacy = ChatTabsSettings.Deserialize(original)!;
        Assert.That(legacy.Composer, Is.Null);
        var screen = new Vector2(1366, 768);
        var layout = ChatComposerLayout.Capture(new(123, 350), new(512, 264), screen);
        legacy.Composer = layout;
        var restored = ChatTabsSettings.Deserialize(legacy.Serialize())!;
        Assert.That(restored.Composer, Is.EqualTo(layout));
        var (position, size) = ChatComposerLayout.Fit(restored.Composer, screen, Vector2.Zero, true);
        Assert.That(Vector2.Distance(position, new(123, 350)), Is.LessThan(0.001f));
        Assert.That(size, Is.EqualTo(new Vector2(512, 264)));
        restored.Composer = null;
        Assert.That(restored.Serialize(), Is.EqualTo(original));
    }

    [TestCase("NaN 0 320 180")]
    [TestCase("0 0 320 Infinity")]
    [TestCase("0 0 -1 0")]
    [TestCase("1.2 0 520 230")]
    [TestCase("0 0 1e30 220")]
    [TestCase("bad")]
    public void CorruptLayoutDoesNotDiscardOtherPreferences(string value)
    {
        var settings = ChatTabsSettings.Deserialize($"Tabs: [{{Name: OOC, Channels: 1}}]\nComposer: '{value}'");
        Assert.That(settings, Is.Not.Null);
        Assert.That(settings!.Composer, Is.Null);
        Assert.That(settings.Tabs[0].Name, Is.EqualTo("OOC"));
        var (position, size) = ChatComposerLayout.Fit(settings.Composer, new(1280, 720), new(960, 0), false);
        Assert.That(position.X + size.X, Is.LessThan(960));
        Assert.That(position.Y, Is.GreaterThan(360));
    }
}
