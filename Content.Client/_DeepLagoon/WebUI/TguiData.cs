using System.Globalization;
using System.Text;

namespace Content.Client._DeepLagoon.WebUI;

/// <summary>Small typed JSON builder for content-owned TGUI panels in the client sandbox.</summary>
public sealed class TguiData
{
    private Dictionary<string, string> _fields;
    private bool _shared;

    public TguiData() => _fields = new();

    private TguiData(Dictionary<string, string> fields)
    {
        _fields = fields;
        _shared = true;
    }

    // Fields are already encoded, immutable strings. Keep them for replay without joining them.
    internal TguiData Snapshot()
    {
        _shared = true;
        return new TguiData(_fields);
    }

    public TguiData String(string key, string? value) => Raw(key, GameWebView.Quote(value ?? ""));
    public TguiData Number(string key, long value) => Raw(key, value.ToString(CultureInfo.InvariantCulture));
    public TguiData Number(string key, int value) => Raw(key, value.ToString(CultureInfo.InvariantCulture));
    public TguiData Number(string key, float value) => Raw(key, (float.IsFinite(value) ? value : 0).ToString(CultureInfo.InvariantCulture));
    public TguiData Bool(string key, bool value) => Raw(key, value ? "true" : "false");
    public TguiData Object(string key, TguiData value) => Raw(key, value.ToString());
    public TguiData Array(string key, IEnumerable<TguiData> values) => Raw(key, "[" + string.Join(',', values) + "]");
    public TguiData Array(string key, Action<StringBuilder> append)
    {
        var builder = new StringBuilder("[");
        append(builder);
        return Raw(key, builder.Append(']').ToString());
    }
    // Reuse already quoted fields without joining a snapshot or serializing its arrays again.
    internal void Include(TguiData fields)
    {
        EnsureWritable();
        foreach (var (key, field) in fields._fields)
            _fields[key] = field;
    }

    private void EnsureWritable()
    {
        if (_shared)
        {
            _fields = new Dictionary<string, string>(_fields);
            _shared = false;
        }
    }

    private TguiData Raw(string key, string value)
    {
        EnsureWritable();
        _fields[key] = GameWebView.Quote(key) + ":" + value;
        return this;
    }
    public override string ToString() => "{" + string.Join(',', _fields.Values) + "}";

    public TguiData SelectFields(IReadOnlySet<string> keys)
    {
        var result = new TguiData();
        foreach (var (key, value) in _fields)
            if (keys.Contains(key)) result._fields[key] = value;
        return result;
    }

    internal string? PatchFrom(TguiData previous)
    {
        StringBuilder? patch = null;
        foreach (var (key, field) in _fields)
        {
            if (previous._fields.TryGetValue(key, out var old) && old == field) continue;
            if (patch == null) patch = new StringBuilder("{\"data\":{");
            else patch.Append(',');
            patch.Append(field);
        }

        var removed = false;
        foreach (var key in previous._fields.Keys)
        {
            if (_fields.ContainsKey(key)) continue;
            patch ??= new StringBuilder("{\"data\":{");
            if (!removed)
            {
                patch.Append("},\"removedData\":[");
                removed = true;
            }
            else patch.Append(',');
            GameWebView.AppendQuoted(patch, key);
        }
        return patch?.Append(removed ? "]}" : "},\"removedData\":[]}").ToString();
    }
}
