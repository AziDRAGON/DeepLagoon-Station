using System.Text;
using Content.Shared._DeepLagoon.WebUI;

namespace Content.Client._DeepLagoon.WebUI;

/// <summary>One ordered transfer per document. The bridge serializes sends, including retries.</summary>
internal sealed class TguiChunkAssembler
{
    internal const int MaxSettingsLength = 32768;
    private readonly StringBuilder _buffer = new();
    private string? _transfer;
    private string? _type;
    private string? _lastPart;
    private int _next;
    private int _count;

    public void Reset()
    {
        _buffer.Clear();
        _transfer = _type = _lastPart = null;
        _next = _count = 0;
    }

    public bool TryAppend(string json, out string type, out string payload)
    {
        type = payload = "";
        // A lost image acknowledgement can retransmit a part that was already queued.
        if (json == _lastPart) return false;
        if (!TguiActionData.TryParse(json, out var chunk) ||
            !chunk!.TryInt("index", out var index) || !chunk.TryInt("count", out var count) ||
            chunk.String("transfer") is not { Length: > 0 and <= 64 } transfer ||
            chunk.String("messageType") is not { Length: <= 68 } original ||
            !(original == "panel/state_set" || original.Length > 4 && original.StartsWith("act/", StringComparison.Ordinal)) ||
            chunk.String("text") is not { Length: > 0 and <= 2000 } part ||
            count is < 1 or > 17 || index < 0 || index >= count)
        {
            Reset();
            return false;
        }

        if (index == 0)
        {
            Reset();
            _transfer = transfer;
            _type = original;
            _count = count;
        }

        var limit = original == "panel/state_set" ? MaxSettingsLength : WebUiActionMessage.MaxPayloadLength;
        if (transfer != _transfer || original != _type || count != _count || index != _next ||
            _buffer.Length + part.Length > limit)
        {
            Reset();
            return false;
        }

        _lastPart = json;
        _buffer.Append(part);
        if (++_next != count) return false;
        type = original;
        payload = _buffer.ToString();
        Reset();
        return true;
    }
}
