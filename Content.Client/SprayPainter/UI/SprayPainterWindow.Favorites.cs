using System.Numerics;
using Content.Shared.SprayPainter;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Input;

namespace Content.Client.SprayPainter.UI;

public sealed partial class SprayPainterWindow
{
    private const int PageSize = 8;
    private readonly List<Color> _matches = new();
    private int _page;
    private Color? _renaming;
    private Color CurrentColor => _mode == SprayPainterMode.Decals ? DecalColor.Color : CustomColor.Color;

    private void InitializeFavorites()
    {
        ColorSample.PanelOverride = new StyleBoxFlat(Color.White);
        Favorite.OnPressed += _ =>
        {
            FinishRename(false);
            _tool.Toggle(CurrentColor);
        };
        FavoriteSearch.OnTextChanged += _ =>
        {
            _page = 0;
            RefreshSwatches();
        };
        ClearColors.OnPressed += _ => FavoriteSearch.SetText("", true);
        EarlierColors.OnPressed += _ => ShowPage(_page - 1);
        LaterColors.OnPressed += _ => ShowPage(_page + 1);
        FavoriteName.OnTextEntered += _ => FinishRename(true);
        SaveName.OnPressed += _ => FinishRename(true);
        foreach (var hex in new[]
                 {
                     "#FFFFFF", "#A3B5C9", "#151A26", "#FF545E", "#FF973C", "#FFE563",
                     "#8CDE55", "#33E1BE", "#40C8FF", "#507CFF", "#AA74FF", "#FF69BA",
                 })
        {
            var color = Color.FromHex(hex);
            var preset = new Swatch { Value = color, HorizontalExpand = true, ToolTip = hex };
            preset.OnPressed += _ =>
            {
                FinishRename(false);
                ApplyColor(color);
            };
            QuickColors.AddChild(preset);
        }

        for (var i = 0; i < PageSize; i++)
        {
            var button = new Swatch { SetSize = new Vector2(32), EnableAllKeybinds = true };
            button.OnPressed += args =>
            {
                if (button.Value is not { } color)
                {
                    if (args.Event.Function == EngineKeyFunctions.UIClick && !_tool.Contains(CurrentColor))
                    {
                        FinishRename(false);
                        _tool.Toggle(CurrentColor);
                    }
                    return;
                }

                if (args.Event.Function == EngineKeyFunctions.UIClick)
                {
                    FinishRename(false);
                    ApplyColor(color);
                }
                else if (args.Event.Function == EngineKeyFunctions.UIRightClick)
                {
                    _renaming = color;
                    FavoriteHeader.Visible = false;
                    RenameRow.Visible = true;
                    FavoriteName.Text = _tool.GetName(color) ?? "";
                    FavoriteName.GrabKeyboardFocus();
                    FavoriteName.CursorPosition = FavoriteName.Text.Length;
                    FavoriteName.SelectionStart = 0;
                }
            };
            Swatches.AddChild(button);
        }
    }

    private void FinishRename(bool save)
    {
        if (save && _renaming is { } color)
            _tool.Rename(color, FavoriteName.Text);
        _renaming = null;
        RenameRow.Visible = false;
        FavoriteHeader.Visible = true;
    }

    private void RefreshSwatches()
    {
        var query = FavoriteSearch.Text.Trim();
        ClearColors.Visible = FavoriteSearch.Text.Length > 0;
        var colors = _tool.Colors;
        _matches.Clear();
        for (var i = colors.Count - 1; i >= 0; i--)
        {
            var color = colors[i];
            if (query.Length == 0 || _tool.GetName(color)?.Contains(query, StringComparison.OrdinalIgnoreCase) == true
                || color.ToHex().Contains(query, StringComparison.OrdinalIgnoreCase))
                _matches.Add(color);
        }

        ShowPage(_page);
    }

    private void ShowPage(int page)
    {
        FinishRename(false);
        var last = Math.Max(0, (_matches.Count - 1) / PageSize);
        _page = Math.Clamp(page, 0, last);
        EarlierColors.Visible = LaterColors.Visible = last > 0;
        EarlierColors.Disabled = _page == 0;
        LaterColors.Disabled = _page == last;
        var filtering = !string.IsNullOrWhiteSpace(FavoriteSearch.Text);
        NoMatches.Visible = filtering && _matches.Count == 0;
        var index = _page * PageSize;
        var hint = Loc.GetString("spray-painter-rename-hint");
        foreach (Swatch button in Swatches.Children)
        {
            button.Visible = !filtering || index < _matches.Count;
            if (index >= _matches.Count)
            {
                button.Value = null;
                button.ToolTip = Loc.GetString("spray-painter-empty-slot");
                continue;
            }

            var color = _matches[index++];
            button.Value = color;
            var name = _tool.GetName(color);
            var value = $"{color.ToHex()}  ·  A {color.A:P0}";
            button.ToolTip = name == null ? $"{value}\n{hint}" : $"{name}\n{value}\n{hint}";
        }
        UpdateFavorite();
    }

    private void UpdateFavorite()
    {
        var color = CurrentColor;
        ColorSample.ModulateSelfOverride = color;
        var saved = _tool.Contains(color);
        Favorite.Text = Loc.GetString(saved ? "decal-placer-window-favorite-on" : "decal-placer-window-favorite-off");
        Favorite.Modulate = saved ? Color.Gold : Color.White;
        foreach (Swatch button in Swatches.Children)
            button.Pressed = button.Value?.ToArgb() == color.ToArgb();
    }

    private sealed class Swatch : BaseButton
    {
        private static readonly Color Border = Color.FromHex("#456578");
        private static readonly Color Background = Color.FromHex("#172D3B");
        public Color? Value;

        protected override void Draw(DrawingHandleScreen handle)
        {
            handle.DrawRect(PixelSizeBox, Pressed ? Color.Cyan : IsHovered ? Color.White : Border);
            var inset = new Vector2(2 * UIScale);
            var box = new UIBox2(inset, (Vector2) PixelSize - inset);
            handle.DrawRect(box, Background);
            if (Value is not { } color)
            {
                var center = (Vector2) PixelSize / 2;
                var stroke = IsHovered ? Color.White : Border;
                handle.DrawRect(UIBox2.FromDimensions(center - new Vector2(5, 1) * UIScale, new Vector2(10, 2) * UIScale), stroke);
                handle.DrawRect(UIBox2.FromDimensions(center - new Vector2(1, 5) * UIScale, new Vector2(2, 10) * UIScale), stroke);
                return;
            }

            handle.DrawRect(box, color);
        }
    }
}
