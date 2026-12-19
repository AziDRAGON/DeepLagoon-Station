using System.Linq;
using System.Numerics;
using Content.Shared._Exodus.CCVar;
using Content.Shared.Decals;
using Robust.Shared.Configuration;

namespace Content.Client._Exodus.Decals;

public interface IDecalPlacementManager
{
    bool EyedropperActive { get; }

    bool Stamping { get; }

    IReadOnlyList<(Vector2 Offset, Decal Decal)> Stamp { get; }

    event Action? EyedropperChanged;

    event Action<Color>? EyedropperColorPicked;

    event Action<Decal>? DecalCopied;

    void SetActive(bool active);

    void SetEyedropper(bool active);

    void BeginStamp(IReadOnlyList<(Vector2 Offset, Decal Decal)> stamp);

    void ClearStamp();

    void NotifyEyedropperColorPicked(Color color);

    void NotifyDecalCopied(Decal decal);

    event Action? FavoritesChanged;

    IReadOnlyList<Color> Colors { get; }

    bool Contains(Color color);

    bool Toggle(Color color);

    string? GetName(Color color);
    void Rename(Color color, string name);
}

public sealed partial class DecalPlacementManager : IDecalPlacementManager
{
    [Dependency] private IConfigurationManager _cfg = default!;

    private readonly List<(Vector2 Offset, Decal Decal)> _stamp = new();
    private bool _active;
    private bool _eyedropper;
    private bool _stamping;

    private readonly List<Color> _colors = new();
    private readonly Dictionary<string, string> _names = new();
    private bool _loaded;

    public bool EyedropperActive => _eyedropper;
    public bool Stamping => _stamping && _stamp.Count > 0;
    public IReadOnlyList<(Vector2 Offset, Decal Decal)> Stamp => _stamp;

    public event Action? EyedropperChanged;
    public event Action<Color>? EyedropperColorPicked;
    public event Action<Decal>? DecalCopied;
    public event Action? FavoritesChanged;

    public void SetActive(bool active)
    {
        _active = active;
        SetEyedropper(false);
        ClearStamp();
    }

    public void SetEyedropper(bool active)
    {
        if (_eyedropper == (active && _active))
            return;

        _eyedropper = active && _active;
        EyedropperChanged?.Invoke();

        if (_eyedropper)
            ClearStamp();
    }

    public void BeginStamp(IReadOnlyList<(Vector2 Offset, Decal Decal)> stamp)
    {
        SetEyedropper(false);
        _stamp.Clear();
        _stamp.AddRange(stamp);
        _stamping = _stamp.Count > 0;
    }

    public void ClearStamp()
    {
        _stamping = false;
        _stamp.Clear();
    }

    public void NotifyEyedropperColorPicked(Color color) => EyedropperColorPicked?.Invoke(color);

    public void NotifyDecalCopied(Decal decal) => DecalCopied?.Invoke(decal);

    public IReadOnlyList<Color> Colors
    {
        get
        {
            EnsureLoaded();
            return _colors;
        }
    }

    public bool Contains(Color color)
    {
        EnsureLoaded();
        return _colors.Any(c => SameColor(c, color));
    }

    public bool Toggle(Color color)
    {
        EnsureLoaded();
        if (Remove(color))
            return false;

        _colors.Add(color);
        Save();
        return true;
    }

    public string? GetName(Color color)
    {
        EnsureLoaded();
        return _names.GetValueOrDefault(color.ToHex());
    }

    public void Rename(Color color, string name)
    {
        if (!Contains(color))
            return;

        name = name.Replace(';', ',').Trim();
        if (name.Length == 0)
            _names.Remove(color.ToHex());
        else
            _names[color.ToHex()] = name.Length <= 40 ? name : name[..40];
        Save();
    }

    private bool Remove(Color color)
    {
        var index = _colors.FindIndex(c => SameColor(c, color));
        if (index < 0)
            return false;

        _names.Remove(color.ToHex());
        _colors.RemoveAt(index);
        Save();
        return true;
    }

    private static bool SameColor(Color a, Color b)
        => a.ToArgb() == b.ToArgb();

    private void EnsureLoaded()
    {
        if (_loaded)
            return;

        _loaded = true;
        _colors.Clear();
        // Old profiles keep their original, ordered list of RGBA values.
        foreach (var entry in _cfg.GetCVar(EXCVars.DecalFavoriteNames).Split(';'))
        {
            if (entry.Split('=', 2) is [var hex, var name])
                _names[hex] = name;
        }

        var raw = _cfg.GetCVar(EXCVars.DecalFavoriteColors);
        foreach (var token in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Color.TryFromHex(token, out var color))
                _colors.Add(color);
        }
    }

    private void Save()
    {
        _cfg.SetCVar(EXCVars.DecalFavoriteColors, string.Join(';', _colors.Select(c => c.ToHex())));
        _cfg.SetCVar(EXCVars.DecalFavoriteNames, string.Join(';', _names.Select(p => $"{p.Key}={p.Value}")));
        _cfg.SaveToFile();
        FavoritesChanged?.Invoke();
    }
}

