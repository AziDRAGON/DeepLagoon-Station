using System.Numerics;
using Content.Client.Chat.UI;
using Content.Client.Stylesheets;
using Robust.Client.Graphics;
using Robust.Client.Input;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface;
using Key = Robust.Client.Input.Keyboard.Key;

namespace Content.Client.UserInterface.Systems.Emotes;

/// <summary>Paint over the back icon while inspecting a sector. Leave the wheel's layers and hit areas intact.</summary>
internal sealed class EmoteBindHint : Control
{
    private static readonly Color Accent = new(165, 219, 255);
    private static readonly Color Help = new(184, 197, 208);
    private static readonly Color Selected = new(50, 119, 153, 170);
    private readonly Font _font = IoCManager.Resolve<IResourceCache>().NotoStack(size: 10);
    private readonly IInputManager _input = IoCManager.Resolve<IInputManager>();
    private readonly EmotesUIController _controller;
    private readonly EmotesMenu _menu;
    private readonly List<(string Text, Color Color)> _lines = new(4);
    private EmoteMenuButton? _hovered;
    private EmoteMenuButton? _selected;
    private (Color Normal, Color Hover) _previous;
    private EmoteKeyCapture _capture;

    public bool IsBinding => _selected != null;

    public EmoteBindHint(EmotesMenu menu)
    {
        _menu = menu;
        _controller = UserInterfaceManager.GetUIController<EmotesUIController>();
        MouseFilter = MouseFilterMode.Ignore;
    }

    public void Watch(EmoteMenuButton button)
    {
        button.OnMouseEntered += _ =>
        {
            _hovered = button;
            if (!IsBinding)
                RefreshHint();
        };
        button.OnMouseExited += _ =>
        {
            if (_hovered != button)
                return;

            _hovered = null;
            if (!IsBinding)
                _lines.Clear();
        };
        button.BindRequested += () => SelectSector(button);
    }

    private void SelectSector(EmoteMenuButton button)
    {
        var same = button == _selected;
        Cancel();
        if (same)
            return;

        _selected = button;
        _previous = (button.BackgroundColor, button.HoverBackgroundColor);
        button.BackgroundColor = button.HoverBackgroundColor = Selected;
        button.UseSourceTexture("slice", new Vector2(72), selected: true);
        _input.FirstChanceOnKeyEvent += Capture;
        RefreshHint();
    }

    public void Cancel()
    {
        if (_selected is not { } button)
            return;

        _input.FirstChanceOnKeyEvent -= Capture;
        _capture = default;
        _selected = null;
        (button.BackgroundColor, button.HoverBackgroundColor) = _previous;
        button.UseSourceTexture("slice", new Vector2(72));
        RefreshHint();
    }

    public void Reset()
    {
        _hovered = null;
        Cancel();
        _lines.Clear();
    }

    protected override void ExitedTree()
    {
        Reset();
        base.ExitedTree();
    }

    private void Capture(KeyEventArgs e, KeyEventType type)
    {
        if (_selected == null || e.Handled || e.Key.IsMouseKey())
            return;

        if (!_menu.IsOpen || !_menu.IsAtFront() || UserInterfaceManager.KeyboardFocused != null)
        {
            Cancel();
            return;
        }

        e.Handle();
        if (type == KeyEventType.Down && e.Key == Key.Escape)
        {
            Cancel();
            return;
        }

        if (_capture.Read(e, type) is not { } key)
            return;

        var id = _selected.ProtoId.Id;
        if (key == new EmoteKey(Key.Delete, false, false, false))
        {
            if (_controller.BindingLabel(id) != null)
            {
                _controller.TryApplyBinding(_menu, id, null);
                Cancel();
            }
            return;
        }

        if (_controller.TryApplyBinding(_menu, id, key))
            Cancel();
        else
            RefreshHint(busy: true);
    }

    private void RefreshHint(bool busy = false)
    {
        _lines.Clear();
        if ((_selected ?? _hovered) is not { } target)
            return;

        var label = _controller.BindingLabel(target.ProtoId);
        _lines.Add((target.EmoteName, Color.White));
        if (IsBinding)
        {
            _lines.Add(busy
                ? (Loc.GetString("dl-emote-bind-busy"), Color.LightSalmon)
                : (Loc.GetString("dl-emote-bind-prompt"), Accent));
            if (label != null)
                _lines.Add((Loc.GetString("dl-emote-bind-clear"), Help));
            _lines.Add((Loc.GetString("dl-emote-bind-cancel"), Help));
        }
        else if (label != null)
        {
            _lines.Add((label, Accent));
            _lines.Add((Loc.GetString("dl-emote-bind-edit"), Help));
        }
        else
            _lines.Add((Loc.GetString("dl-emote-bind-hint"), Accent));
    }

    protected override void Draw(DrawingHandleScreen handle)
    {
        base.Draw(handle);
        if (_lines.Count == 0)
            return;

        var center = (Vector2) PixelSize / 2f;
        var radius = MathF.Min(76, _menu.ContextualButton.InnerRadius - 3) * UIScale;
        if (radius <= 0)
            return;

        handle.DrawCircle(center, radius, new Color(25, 30, 38));
        handle.DrawCircle(center, radius, IsBinding ? Accent : new Color(89, 103, 117), false);
        var y = -(_lines.Count - 1) * 9.5f * UIScale;
        foreach (var (text, color) in _lines)
        {
            var scale = color == Help ? UIScale * 0.9f : UIScale;
            var size = handle.GetDimensions(_font, text, scale);
            var extent = MathF.Abs(y) + size.Y / 2;
            var width = 2 * MathF.Sqrt(MathF.Max(1, radius * radius - extent * extent)) - 8 * UIScale;
            if (size.X > width && width > 0)
            {
                scale *= width / size.X;
                size = handle.GetDimensions(_font, text, scale);
            }

            handle.DrawString(_font, center + new Vector2(0, y) - size / 2f, text, scale, color);
            y += 19 * UIScale;
        }
    }
}

// Save the chord on the physical down edge. Rebind only on its own release,
// outside InputManager's binding iteration and after any modifier releases.
internal struct EmoteKeyCapture
{
    private EmoteKey? _pending;

    public EmoteKey? Read(KeyEventArgs e, KeyEventType type)
    {
        if (type == KeyEventType.Down && _pending == null && !e.System && !e.AltGr)
        {
            var key = EmoteKey.From(e);
            if (key.Valid)
                _pending = key;
        }

        if (type != KeyEventType.Up || _pending is not { } pending || pending.Base != e.Key)
            return null;

        _pending = null;
        return pending;
    }
}
