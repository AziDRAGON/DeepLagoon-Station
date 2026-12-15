using System.Linq;
using Content.Shared.Chat;

namespace Content.Client._DeepLagoon.WebUI;

public sealed class WebChatMessageCache
{
    private readonly Dictionary<ChatMessage, (ChatChannel Channel, string Markup, Color? Color, string Payload)> _payloads = new();

    private string[]? _lastHistory;

    // Retain references to the individual cached strings, not another full copy of the chat.
    public void InvalidateHistory() => _lastHistory = null;

    public string? HistoryUpdate(IReadOnlyList<ChatMessage> messages, bool force)
    {
        Retain(messages);
        var previous = _lastHistory;
        var changed = force || previous == null || previous.Length != messages.Count;
        var current = changed ? new string[messages.Count] : previous!;
        for (var i = 0; i < messages.Count; i++)
        {
            var payload = GetPayload(messages[i]);
            if (current[i] != payload) changed = true;
            current[i] = payload;
        }
        _lastHistory = current;
        return changed ? "[" + string.Join(',', current) + "]" : null;
    }

    public string GetPayload(ChatMessage message)
    {
        if (_payloads.TryGetValue(message, out var cached) && cached.Channel == message.Channel &&
            cached.Markup == message.WrappedMessage && cached.Color == message.MessageColorOverride)
            return cached.Payload;
        if (_payloads.Count >= 5000) _payloads.Clear();
        var payload = WebChatMessageFormatter.BuildPayload(message);
        _payloads[message] = (message.Channel, message.WrappedMessage, message.MessageColorOverride, payload);
        return payload;
    }

    public void Retain(IReadOnlyCollection<ChatMessage> messages)
    {
        var retained = new HashSet<ChatMessage>(messages);
        foreach (var message in _payloads.Keys.Where(message => !retained.Contains(message)).ToArray())
            _payloads.Remove(message);
    }
}
