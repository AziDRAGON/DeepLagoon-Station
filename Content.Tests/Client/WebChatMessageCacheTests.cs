using System;
using Content.Client._DeepLagoon.WebUI;
using Content.Shared.Chat;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Maths;

namespace Content.Tests.Client;

[TestFixture]
public sealed class WebChatMessageCacheTests
{
    [Test]
    public void HistoryComparesOrderedPayloadsAndForcesReplayAfterLiveMessagesOrReload()
    {
        var cache = new WebChatMessageCache();
        var a = new ChatMessage(ChatChannel.Local, "a", "a", NetEntity.Invalid, null);
        var b = new ChatMessage(ChatChannel.Local, "b", "b", NetEntity.Invalid, null);
        var history = new[] { a, b };
        var first = cache.HistoryUpdate(history, false);
        Assert.That(first, Is.EqualTo($"[{cache.GetPayload(a)},{cache.GetPayload(b)}]"));
        Assert.That(cache.HistoryUpdate(history, false), Is.Null);
        Assert.That(cache.HistoryUpdate(history, true), Is.EqualTo(first));
        cache.InvalidateHistory();
        Assert.That(cache.HistoryUpdate(history, false), Is.EqualTo(first));
        a.WrappedMessage = "changed";
        Assert.That(cache.HistoryUpdate(history, false), Does.Contain("changed"));
        Assert.That(cache.HistoryUpdate(new[] { b, a }, false), Is.EqualTo($"[{cache.GetPayload(b)},{cache.GetPayload(a)}]"));
        Assert.That(cache.HistoryUpdate(Array.Empty<ChatMessage>(), false), Is.EqualTo("[]"));
        Assert.That(cache.HistoryUpdate(Array.Empty<ChatMessage>(), false), Is.Null);
    }

    [Test]
    public void HistoryReusesFormattedPayloadAndInvalidatesChangedMessageFields()
    {
        var cache = new WebChatMessageCache();
        var message = new ChatMessage(ChatChannel.Local, "one", "[bold]one[/bold]", NetEntity.Invalid, null);
        var original = cache.GetPayload(message);
        Assert.That(cache.GetPayload(message), Is.SameAs(original));
        message.Read = true;
        Assert.That(cache.GetPayload(message), Is.SameAs(original));
        message.WrappedMessage = "two";
        Assert.That(cache.GetPayload(message), Is.EqualTo(WebChatMessageFormatter.BuildPayload(message)).And.Not.EqualTo(original));
        message.Channel = ChatChannel.OOC;
        message.MessageColorOverride = Color.Red;
        Assert.That(cache.GetPayload(message), Is.EqualTo(WebChatMessageFormatter.BuildPayload(message)));
        var retained = cache.GetPayload(message);
        cache.Retain(new[] { message });
        Assert.That(cache.GetPayload(message), Is.SameAs(retained));
        cache.Retain(Array.Empty<ChatMessage>());
        Assert.That(cache.GetPayload(message), Is.EqualTo(retained).And.Not.SameAs(retained));
    }
}
