using System.Linq;
using Robust.Client.Input;
using Robust.Shared.Configuration;
using Robust.Shared.Input;
using Robust.Shared.Input.Binding;
using Key = Robust.Client.Input.Keyboard.Key;

namespace Content.Client.UserInterface.Systems.Emotes;

[CVarDefs]
public sealed class EmoteBindCVars
{
    public static readonly CVarDef<string> Bindings =
        CVarDef.Create("chat.emote_bindings", "", CVar.CLIENTONLY | CVar.ARCHIVE);
}

internal readonly record struct EmoteKey(Key Base, bool Ctrl, bool Shift, bool Alt)
{
    public static EmoteKey From(KeyEventArgs e) => new(e.Key, e.Control, e.Shift, e.Alt);

    public bool Valid => Base is >= Key.A and <= Key.Cut
        and not (Key.Control or Key.Shift or Key.Alt or Key.LSystem or Key.RSystem or Key.Escape);

    public string Label(IInputManager input) =>
        (Ctrl ? input.GetKeyName(Key.Control) + " + " : "") +
        (Shift ? input.GetKeyName(Key.Shift) + " + " : "") +
        (Alt ? input.GetKeyName(Key.Alt) + " + " : "") + input.GetKeyName(Base);

    public string Save() => $"{Base},{(Ctrl ? 1 : 0) + (Shift ? 2 : 0) + (Alt ? 4 : 0)}";

    public static bool TryParse(string value, out EmoteKey key)
    {
        key = default;
        var parts = value.Split(',');
        if (parts.Length != 2 || !Enum.TryParse<Key>(parts[0], out var code) || code.ToString() != parts[0] ||
            !byte.TryParse(parts[1], out var mask) || mask > 7)
            return false;

        key = new EmoteKey(code, (mask & 1) != 0, (mask & 2) != 0, (mask & 4) != 0);
        return key.Valid;
    }
}

/// <summary>Local input only. Never store commands or add functions to the network map.</summary>
internal sealed class EmoteBindings : IDisposable
{
    private static readonly BoundKeyFunction Function = "DeepLagoonEmoteShortcut";
    private readonly Dictionary<EmoteKey, string> _ids = new();
    private readonly Dictionary<string, EmoteKey> _keys = new();
    private readonly Dictionary<Key, IKeyBinding> _registered = new();
    private readonly IInputManager _input;
    private readonly Action<string> _play;
    private readonly IInputCmdContext _context;
    private EmoteKey? _press;

    public EmoteBindings(IInputManager input, string saved, Action<string> play)
    {
        _input = input;
        _play = play;
        _context = input.Contexts.GetContext("human");
        _context.AddFunction(Function);
        input.SetInputCommand(Function, InputCmdHandler.FromDelegate(_ => Dispatch()));
        foreach (var entry in saved.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = entry.Split('=');
            if (pair.Length != 2 || pair[0].Length == 0 || !EmoteKey.TryParse(pair[1], out var key) ||
                _keys.ContainsKey(pair[0]) || _ids.ContainsKey(key))
                continue;

            _ids.Add(key, pair[0]);
            _keys.Add(pair[0], key);
        }

        if (_ids.Count > 0)
        {
            var occupied = new HashSet<Key>();
            foreach (var bind in input.AllBindings)
            {
                occupied.Add(bind.BaseKey);
                occupied.Add(bind.Mod1);
                occupied.Add(bind.Mod2);
                occupied.Add(bind.Mod3);
            }

            foreach (var key in _ids.Keys)
            {
                if (!occupied.Contains(key.Base))
                    Register(key.Base);
            }
        }

        input.OnKeyBindingAdded += BindingChanged;
        input.OnKeyBindingRemoved += BindingChanged;
    }

    public void Dispose()
    {
        _input.FirstChanceOnKeyEvent -= ObservePress;
        _input.OnKeyBindingAdded -= BindingChanged;
        _input.OnKeyBindingRemoved -= BindingChanged;
        foreach (var binding in _registered.Values)
            _input.RemoveBinding(binding, markModified: false);

        _registered.Clear();
        _context.RemoveFunction(Function);
        _input.SetInputCommand(Function, null);
    }

    public string Save() => string.Join(";", _keys.Select(p => $"{p.Key}={p.Value.Save()}"));

    public bool TryGet(string id, out EmoteKey key) => _keys.TryGetValue(id, out key);

    public bool IsActive(EmoteKey key) => _registered.ContainsKey(key.Base);

    public bool TryAssign(string id, EmoteKey key)
    {
        if (id.Length == 0 || !key.Valid || Occupied(key.Base))
            return false;

        // Only transfer an exact chord owned by the wheel. Keep the physical
        // registration alive for other modifiers and for the new owner.
        if (_ids.TryGetValue(key, out var previous))
        {
            if (previous == id)
                return true;

            _keys.Remove(previous);
        }

        Clear(id);
        _keys.Add(id, key);
        _ids[key] = id;
        Register(key.Base);
        return true;
    }

    public void Clear(string id)
    {
        if (!_keys.Remove(id, out var key))
            return;

        _ids.Remove(key);
        if (!_ids.Keys.Any(k => k.Base == key.Base))
            Unregister(key.Base);
    }

    // Reserve the entire physical key for existing game and console binds. A modified
    // chord can otherwise release movement or trigger another command on modifier-up.
    private bool Occupied(Key code)
    {
        _registered.TryGetValue(code, out var own);
        return _input.AllBindings.Any(b => !ReferenceEquals(b, own) &&
            (b.BaseKey == code || b.Mod1 == code || b.Mod2 == code || b.Mod3 == code));
    }

    private void BindingChanged(IKeyBinding bind)
    {
        if (_ids.Count == 0 || (bind.Function == Function && bind.BindingType == KeyBindingType.State))
            return;

        Refresh(bind.BaseKey);
        Refresh(bind.Mod1);
        Refresh(bind.Mod2);
        Refresh(bind.Mod3);
    }

    private void Refresh(Key code)
    {
        if (code == Key.Unknown || !_ids.Keys.Any(k => k.Base == code))
            return;

        if (Occupied(code))
            Unregister(code);
        else
            Register(code);
    }

    private void Register(Key code)
    {
        if (_registered.ContainsKey(code))
            return;

        var registration = new KeyBindingRegistration { Function = Function, BaseKey = code, CanRepeat = false };
        _registered.Add(code, _input.RegisterBinding(registration, markModified: false));
        if (_registered.Count == 1)
            _input.FirstChanceOnKeyEvent += ObservePress;
    }

    private void Unregister(Key code)
    {
        if (!_registered.Remove(code, out var old))
            return;

        _input.RemoveBinding(old, markModified: false);
        if (_registered.Count == 0)
        {
            _input.FirstChanceOnKeyEvent -= ObservePress;
            _press = null;
        }
    }

    // Remember only the physical edge and its exact modifiers. InputManager dispatches
    // the State bind after raw controls, focus checks and other key capture handlers.
    private void ObservePress(KeyEventArgs e, KeyEventType type)
    {
        _press = type == KeyEventType.Down && !e.Handled && !e.System && !e.AltGr &&
            _registered.ContainsKey(e.Key) && !_input.IsKeyDown(e.Key) ? EmoteKey.From(e) : null;
    }

    private void Dispatch()
    {
        if (_press is not { } key || !_ids.TryGetValue(key, out var id))
            return;

        _press = null;
        _play(id);
    }
}
