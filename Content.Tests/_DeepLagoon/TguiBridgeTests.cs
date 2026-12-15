using System;
using System.Text.Json;
using Content.Client._DeepLagoon.WebUI;
using NUnit.Framework;

namespace Content.Tests._DeepLagoon;

[TestFixture]
public sealed class TguiBridgeTests
{
    private const string Origin = "res://deeplagoon";
    private const string Root = Origin + "/Web/DeepLagoon/";
    private const string Dev = "http://127.0.0.1:5173";
    private const string Bridge = Root + "bridge?";
    private const string Ready = "ready&%7B%7D";
    private static readonly TguiRequestPolicy Panel = new(false, null);

    [TestCase(false, null, Root + "interface.html")]
    [TestCase(true, null, Root + "chat.html")]
    [TestCase(false, Dev, Dev + "/interface.html")]
    [TestCase(true, Dev, Dev + "/chat.html")]
    public void NavigationIsBoundToOneDocument(bool chat, string dev, string expected)
    {
        var policy = new TguiRequestPolicy(chat, dev);
        Assert.That(policy.DocumentUrl, Is.EqualTo(expected));
        Assert.That(policy.AllowsDocument(expected, "GET", false), Is.True);
        Assert.That(policy.AllowsDocument(expected, "POST", false), Is.False);
        Assert.That(policy.AllowsDocument(expected, "GET", true), Is.False);
        Assert.That(policy.AllowsRequest(expected, "GET", true, false, null, out var query), Is.True);
        Assert.That(query, Is.Null);
        foreach (var other in new[] { Root + "chat.html", Root + "interface.html", Root + "tablet.html",
                     Dev + "/chat.html", Dev + "/interface.html", Root + "tgui.bundle.js", Bridge + Ready,
                     "data:text/plain,hello", "https://example.org/", expected + "?other" })
        {
            if (other == expected) continue;
            Assert.That(policy.AllowsDocument(other, "GET", false), Is.False, other);
            Assert.That(policy.AllowsRequest(other, "GET", true, false, dev ?? Origin, out query), Is.False, other);
            Assert.That(query, Is.Null);
        }
    }

    [TestCase(Root + "bridge.js", true)]
    [TestCase(Root + "font-awesome/webfonts/fa-solid-900.ttf", true)]
    [TestCase(Root + "ship-console-shell.png", true)]
    [TestCase("data:image/png;base64,AA==", true)]
    [TestCase(Dev + "/bridge.js", false)]
    [TestCase("res://deeplagoon/other/icon.png", false)]
    [TestCase("https://example.org/icon.png", false)]
    [TestCase(Root + "bridge", false)]
    public void AssetsNeverEnqueueMessages(string url, bool accepted)
    {
        Assert.That(Panel.AllowsRequest(url, "GET", false, false, Origin, out var query), Is.EqualTo(accepted));
        Assert.That(query, Is.Null);
        Assert.That(Panel.AllowsRequest(url, "GET", false, true, Origin, out _), Is.False);
    }

    [TestCase(null)]
    [TestCase(Dev)]
    public void BridgeAcceptsOnlyTheActiveOriginAndBoundedGetRequests(string dev)
    {
        var policy = new TguiRequestPolicy(false, dev);
        var origin = dev ?? Origin;
        Assert.That(policy.AllowsRequest(Bridge + Ready, "GET", false, false, origin, out var message), Is.True);
        Assert.That(message, Is.EqualTo(Ready));
        foreach (var other in new[] { null, "", dev == null ? Dev : Origin, "https://example.org" })
            Assert.That(policy.AllowsRequest(Bridge + Ready, "GET", false, false, other, out _), Is.False);
        Assert.That(policy.AllowsRequest(Bridge + Ready, "POST", false, false, origin, out _), Is.False);
        Assert.That(policy.AllowsRequest(Bridge + Ready, "GET", false, true, origin, out _), Is.False);
        foreach (var invalid in new[] { "", "&abc", "ready", "ready&", Ready + "#other", "x&" + new string('a', 65534) })
            Assert.That(policy.AllowsRequest(Bridge + invalid, "GET", false, false, origin, out _), Is.False);
        Assert.That(policy.AllowsRequest(Bridge + "x&" + new string('a', 65533), "GET", false, false, origin, out _), Is.True);
        if (dev == null) return;
        Assert.That(policy.AllowsRequest(Dev + "/@vite/client", "GET", false, false, dev, out _), Is.True);
        Assert.That(policy.AllowsRequest("ws://127.0.0.1:5173/", "GET", false, false, dev, out _), Is.True);
    }

    private static string Part(string transfer, int index, string text, string messageType = "act/save", int count = 2)
        => JsonSerializer.Serialize(new { transfer, messageType, index, count, text });

    [Test]
    public void FragmentsCannotCrossTransfersOrSurviveReset()
    {
        var parts = new TguiChunkAssembler();
        var first = Part("one", 0, "{\"text\":");
        var last = Part("one", 1, "\"🙂\"}");
        foreach (var invalid in new[] { Part("two", 1, "x"), Part("one", 1, "x", "act/other"),
                     Part("one", 1, "x", count: 3), Part("one", -1, "x"), Part(null, 1, "x"), "{}" })
        {
            Assert.That(parts.TryAppend(first, out _, out _), Is.False);
            Assert.That(parts.TryAppend(invalid, out _, out _), Is.False);
            Assert.That(parts.TryAppend(last, out _, out _), Is.False);
        }
        Assert.That(parts.TryAppend(first, out _, out _), Is.False);
        parts.Reset();
        Assert.That(parts.TryAppend(last, out _, out _), Is.False);
        Assert.That(parts.TryAppend(first, out _, out _), Is.False);
        Assert.That(parts.TryAppend(first, out _, out _), Is.False);
        Assert.That(parts.TryAppend(last, out var type, out var payload), Is.True);
        Assert.That(type, Is.EqualTo("act/save"));
        Assert.That(payload, Is.EqualTo("{\"text\":\"🙂\"}"));
        Assert.That(parts.TryAppend(last, out _, out _), Is.False);
    }

    [TestCase("act/save", 8192, true)]
    [TestCase("act/save", 8193, false)]
    [TestCase("panel/state_set", 32768, true)]
    [TestCase("panel/state_set", 32769, false)]
    [TestCase("ready", 6400, false)]
    public void ReassemblyEnforcesPerMessageLimits(string type, int length, bool allowed)
    {
        var parts = new TguiChunkAssembler();
        var json = "{\"s\":\"" + new string('a', length - 8) + "\"}";
        var count = (length + 1999) / 2000;
        for (var index = 0; index < count; index++)
        {
            var text = json.Substring(index * 2000, Math.Min(2000, length - index * 2000));
            var complete = parts.TryAppend(Part("test", index, text, type, count), out var actual, out var result);
            Assert.That(complete, Is.EqualTo(allowed && index == count - 1));
            if (!complete) continue;
            Assert.That(actual, Is.EqualTo(type));
            Assert.That(result, Is.EqualTo(json));
        }
    }

    [Test]
    public void LongChatSettingsStillApplyToOtherWindows()
    {
        var json = JsonSerializer.Serialize(new { settings = new { theme = "light", highlightText = new string('x', 16000) } });
        using var appearance = JsonDocument.Parse(TguiPanel.ChatAppearance(json));
        Assert.That(appearance.RootElement.GetProperty("theme").GetString(), Is.EqualTo("light"));
        Assert.That(appearance.RootElement.TryGetProperty("highlightText", out _), Is.False);
    }
}
