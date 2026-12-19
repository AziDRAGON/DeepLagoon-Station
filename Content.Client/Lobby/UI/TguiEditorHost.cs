using System.Numerics;
using Content.Client._DeepLagoon.WebUI;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Maths;

namespace Content.Client.Lobby.UI;

/// <summary>Keep the browser in one parent; tabs only select the content under it.</summary>
public sealed class TguiEditorHost : Container
{
    private readonly TabContainer _tabs;
    private readonly TguiPanel _panel;
    private readonly SpriteView _sprite;
    private readonly SpriteSystem _sprites;
    private Vector2? _previewPosition;
    private Vector2 _previewSize;
    private bool _previewOccluded;
    private bool _zoom;
    private SpriteView? _original;
    private Vector2 _originalPosition;

    public void SetPreviewOccluded(bool occluded)
    {
        if (_previewOccluded == occluded) return;
        _previewOccluded = occluded;
        InvalidateArrange();
    }

    public void SetPreviewBounds(Vector2 position, Vector2 size, bool zoom, Vector2 originalPosition, SpriteView? original)
    {
        if (_original != original)
        {
            _original?.Orphan();
            _original = original;
            if (original != null) AddChild(original);
        }
        _originalPosition = originalPosition;
        _zoom = zoom;
        _previewPosition = position;
        _previewSize = size;
        InvalidateArrange();
    }

    public TguiEditorHost(TabContainer tabs, TguiPanel panel, SpriteView sprite, SpriteSystem sprites)
    {
        HorizontalExpand = VerticalExpand = true;
        _tabs = tabs;
        _panel = panel;
        _sprite = sprite;
        _sprites = sprites;
        AddChild(tabs);
        AddChild(panel);
        AddChild(sprite);
    }

    private CharacterEditorWindow? _opening;

    protected override void EnteredTree()
    {
        base.EnteredTree();
        // Keep the native frame visible and hide stale controls until the first paint.
        if (_panel.UsingNative || !_panel.Web.AwaitingPresentation) return;
        for (var parent = Parent; parent != null; parent = parent.Parent)
        {
            if (parent is not CharacterEditorWindow window) continue;
            _opening = window;
            // Prepare the new doll behind the same cover as the document. Bounds
            // from the previous opening must not leak into this layout.
            _previewPosition = null;
            _previewOccluded = false;
            _sprite.Visible = false;
            window.SetOpening(true);
            _panel.Web.Presented += Reveal;
            _panel.Web.Failed += Reveal;
            break;
        }
    }

    private void Reveal()
    {
        if (_opening == null) return;
        _panel.Web.Presented -= Reveal;
        _panel.Web.Failed -= Reveal;
        _opening.SetOpening(false);
        _opening = null;
        InvalidateArrange();
    }

    protected override void ExitedTree()
    {
        Reveal();
        base.ExitedTree();
    }

    protected override Vector2 MeasureOverride(Vector2 availableSize)
    {
        _tabs.Measure(availableSize);
        _panel.Measure(availableSize);
        _sprite.Measure(availableSize);
        _original?.Measure(availableSize);
        // Specialized native tabs may have large minimum sizes. The editor is
        // a viewport: those sizes must not resize the lobby/chat when switching.
        return Vector2.Zero;
    }

    protected override Vector2 ArrangeOverride(Vector2 finalSize)
    {
        _tabs.Arrange(UIBox2.FromDimensions(Vector2.Zero, finalSize));
        _panel.Arrange(UIBox2.FromDimensions(Vector2.Zero, finalSize));
        // A single reserved rectangle works for all tabs, including compact windows.
        // Hide stale rectangles until the WebView reports its new position.
        var scale = _original == null
            ? Math.Clamp(Math.Min(_previewSize.X / 32, _previewSize.Y / 38), 1, 13)
            : ComparisonScale(_previewSize, SpriteSize(_sprite), SpriteSize(_original));
        Place(_sprite, _previewPosition, finalSize, _zoom ? scale * 1.65f : scale, !_zoom && _original == null);
        if (_original != null)
            Place(_original, _originalPosition, finalSize, scale, false);
        return finalSize;
    }

    private Vector2 SpriteSize(SpriteView view)
    {
        if (view.Entity is not { } entity)
            return Vector2.Zero;
        return _sprites.CalculateBounds((entity.Owner, entity.Comp1), Vector2.Zero, Angle.Zero, Angle.Zero)
            .CalcBoundingBox().Size * EyeManager.PixelsPerMeter;
    }

    // Fitting each view independently would cancel out changes in body size.
    internal static float ComparisonScale(Vector2 area, Vector2 current, Vector2 original)
    {
        var extent = Vector2.Max(new Vector2(32, 38), Vector2.Max(current, original));
        return Math.Min(13, Math.Min(area.X / extent.X, area.Y / extent.Y));
    }

    private void Place(SpriteView control, Vector2? position, Vector2 available, float scale, bool fit)
    {
        control.Visible = !_previewOccluded && position is { } p && p.X >= 0 && p.Y >= 0
            && p.X + _previewSize.X <= available.X + 1 && p.Y + _previewSize.Y <= available.Y + 1;
        if (!control.Visible || position is not { } origin) return;

        control.SetSize = _previewSize;
        control.Margin = new Thickness(0);
        var target = new Vector2(scale);
        if (control.Scale != target)
            control.Scale = target;
        control.Stretch = fit ? SpriteView.StretchMode.Fit : SpriteView.StretchMode.None;
        control.Arrange(UIBox2.FromDimensions(origin, _previewSize));
    }
}
