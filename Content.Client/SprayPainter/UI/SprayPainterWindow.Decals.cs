using System.Linq;
using System.Numerics;
using Content.Client._DeepLagoon.Search;
using Content.Client._Exodus.Decals;
using Content.Client.Decals;
using Content.Shared.Decals;
using Content.Shared.SprayPainter.Components;
using Content.Shared.SprayPainter;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;

namespace Content.Client.SprayPainter.UI;

public sealed partial class SprayPainterWindow
{
    [Dependency] private IPrototypeManager _prototypes = default!;
    [Dependency] private IDecalPlacementManager _tool = default!;

    public Action<Decal, bool>? OnDecalSettings;
    public Action<Decal, EntityCoordinates>? OnPlace;
    internal Decal? Selection { get; private set; }
    internal bool Snap => EnableSnap.Pressed;

    private DecalPlacementSystem Placement => _sysMan.GetEntitySystem<DecalPlacementSystem>();
    private readonly FloatSpinBox _rotation = new(1f, 1) { HorizontalExpand = true, IsValid = float.IsFinite };
    private readonly SortedDictionary<string, Texture> _textures = new();
    private readonly Dictionary<string, PanelContainer> _tiles = new();
    private readonly StyleBoxFlat _normal = new(Color.FromHex("#374E5F"))
    {
        BorderColor = Color.FromHex("#496678"),
        BorderThickness = new Thickness(1),
    };
    private readonly StyleBoxFlat _selected = new(Color.FromHex("#116776"))
    {
        BorderColor = Color.FromHex("#79FFDA"),
        BorderThickness = new Thickness(2),
    };

    private readonly record struct SettingsState(string Id, Color Color, float Rotation, int Depth, bool Snap);
    private readonly List<SettingsState> _pendingSettings = new();
    private SettingsState? _receivedSettings;
    private bool _lastSnap;
    private bool _expandAfterSample;
    private Vector2 _expandedSize = new(670, 520);
    private Vector2 _expandedPosition;
    private Vector2 _normalMinimum = new(650, 360);
    private Vector2 _requestedSize = new(670, 520);
    private Vector2 _fittedSize;
    private Control? _layoutParent;

    private void FoldWindow()
    {
        var folded = WindowScroll.Visible;
        if (folded)
        {
            _expandedPosition = Position;
            _expandedSize = SetSize == _fittedSize ? _requestedSize : SetSize;
        }

        FavoritesBar.Visible = WindowScroll.Visible = !folded;
        Resizable = !folded;
        _normalMinimum = folded ? new(530, 106) : new(650, 360);
        _requestedSize = folded ? _normalMinimum : _expandedSize;
        SampleStatus.Visible = folded;
        SampleStatus.Text = Eyedropper.Text;
        SampleStatus.Modulate = Color.Gold;
        FitToParent();
        if (Parent != null)
        {
            var position = folded ? Vector2.Zero : _expandedPosition;
            LayoutContainer.SetPosition(this, Vector2.Clamp(position, Vector2.Zero, Parent.Size - SetSize));
        }
    }

    private void FitToParent()
    {
        if (Parent is not { Width: > 0, Height: > 0 } parent)
            return;

        MinSize = Vector2.Min(_normalMinimum, parent.Size);
        MaxSize = parent.Size;
        SetSize = _fittedSize = Vector2.Clamp(_requestedSize, MinSize, MaxSize);
        LayoutContainer.SetPosition(this, Vector2.Clamp(Position, Vector2.Zero, parent.Size - SetSize));
    }

    private void OnParentResized()
    {
        if (SetSize != _fittedSize)
            _requestedSize = SetSize;
        FitToParent();
    }

    protected override void EnteredTree()
    {
        base.EnteredTree();
        if (Parent == null)
            return;

        _tool.FavoritesChanged += RefreshSwatches;
        _tool.EyedropperChanged += UpdateEyedropper;
        RefreshSwatches();
        _layoutParent = Parent;
        _layoutParent.OnResized += OnParentResized;
        FitToParent();
    }

    private void InitializeDecals()
    {
        RotationRow.AddChild(_rotation);
        TurnPlus.SetPositionLast();
        TurnMinus.OnPressed += _ => TurnBy(-90);
        TurnPlus.OnPressed += _ => TurnBy(90);
        Depth.InitDefaultButtons();
        Depth.IsValid = value => value is >= -100 and <= 100;
        Depth.ValueChanged += _ => UpdateSelection();
        _rotation.OnValueChanged += _ => UpdateSelection();
        EnableColor.OnToggled += _ => UpdateSelection();
        EnableSnap.OnToggled += _ => UpdateSelection();
        EnableAuto.OnToggled += _ => SelectDecal(Selection?.Id);
        DecalColor.OnColorChanged += _ =>
        {
            EnableColor.Pressed = true;
            UpdateSelection();
        };
        Stencils.OnToggled += _ => RefreshCatalog();
        Search.OnTextChanged += _ => RefreshCatalog();
        ShowPalette.OnToggled += args => SetPaletteVisible(args.Pressed);
        Colors.PaletteList.OnItemSelected += args =>
        {
            if (args.ItemList[args.ItemIndex].Metadata is Color color)
            {
                ApplyColor(color);
                args.ItemList.ClearSelected();
            }
        };
        Eyedropper.OnPressed += _ => Placement.TogglePainterEyedropper(this);
    }

    private void OpenDecals()
    {
        // Reconcile the displayed edit with the replayed component when returning to this tab.
        if (_pendingSettings.Count > 0)
        {
            _receivedSettings = _pendingSettings[^1];
            _pendingSettings.Clear();
        }

        if (_textures.Count == 0)
        {
            // ShowMenu filters the map editor. The painter has always offered every registered decal.
            foreach (var prototype in _prototypes.EnumeratePrototypes<DecalPrototype>())
            {
                _textures.Add(prototype.ID, _spriteSystem.Frame0(prototype.Sprite));
            }
            RefreshCatalog();
        }
    }

    private void SyncDecals(SprayPainterComponent painter)
    {
        var incoming = new SettingsState(painter.DecalId, painter.DecalColor, painter.DecalRotation,
            painter.DecalZIndex, painter.DecalSnap);
        if (_receivedSettings == incoming)
            return;

        var opening = _receivedSettings == null;
        _receivedSettings = incoming;

        // A repeated value only acknowledges its earliest outstanding occurrence.
        var acknowledged = _pendingSettings.IndexOf(incoming);
        if (acknowledged >= 0)
        {
            _pendingSettings.RemoveRange(0, acknowledged + 1);
            return;
        }

        _pendingSettings.Clear();
        var id = _textures.ContainsKey(incoming.Id) ? incoming.Id : _textures.Keys.FirstOrDefault();
        if (id == null)
            return;

        // Leave unsubmitted text (including partial HEX and angle input) intact.
        var edit = !opening ? UserInterfaceManager.KeyboardFocused as LineEdit : null;
        var draft = edit?.Text;
        var cursor = edit?.CursorPosition;
        var start = edit?.SelectionStart;
        if (!_dragChanged && (opening || Selection?.Color != incoming.Color))
        {
            EnableColor.Pressed = true;
            DecalColor.Color = incoming.Color;
        }
        if (_rotation.Value != incoming.Rotation)
            _rotation.Value = incoming.Rotation;
        if (Depth.Value != incoming.Depth)
            Depth.OverrideValue(Math.Clamp(incoming.Depth, -100, 100));
        EnableSnap.Pressed = incoming.Snap;
        UpdateSelection(id);
        if (edit != null && draft != null && draft != edit.Text)
        {
            edit.Text = draft;
            edit.CursorPosition = cursor!.Value;
            edit.SelectionStart = start!.Value;
        }
    }

    protected override void ExitedTree()
    {
        if (_layoutParent != null)
        {
            _layoutParent.OnResized -= OnParentResized;
            _layoutParent = null;
        }
        _tool.FavoritesChanged -= RefreshSwatches;
        _tool.EyedropperChanged -= UpdateEyedropper;
        Placement.SetPainter(this, false);
        base.ExitedTree();
    }

    private void UpdateEyedropper()
    {
        var active = Placement.IsPainterActive(this) && _tool.EyedropperActive;
        Eyedropper.Text = Loc.GetString(active ? "spray-painter-sampling" : "decal-placer-window-eyedropper");
        PickerIcon.Visible = !active;
        Eyedropper.Modulate = active ? Color.Gold : Color.White;

        // Free the space around the player on small screens while sampling.
        if (active && WindowScroll.Visible && Parent != null && Parent.Width < 2 * Width + 128)
        {
            _expandAfterSample = true;
            FoldWindow();
        }
        else if (!active && _expandAfterSample)
        {
            _expandAfterSample = false;
            FoldWindow();
        }
    }

    private void SetErasing(bool erasing)
    {
        Erasing = erasing;
        if (erasing && Placement.IsPainterActive(this))
        {
            _tool.SetEyedropper(false);
            _tool.ClearStamp();
        }
        Eyedropper.Disabled = erasing;
        Eraser.Pressed = erasing;
        Eraser.Text = Loc.GetString(erasing ? "spray-painter-erase-on" : "spray-painter-erase-off");
        Eraser.Modulate = erasing ? Color.FromHex("#FFCA63") : Color.White;
    }

    internal void ShowNoSample()
    {
        PickerIcon.Visible = false;
        Eyedropper.Text = Loc.GetString("spray-painter-no-sample");
    }

    private void SetPaletteVisible(bool visible)
    {
        ShowPalette.Pressed = Colors.Visible = visible;
        Settings.Visible = !visible;
    }

    internal void ApplyColor(Color color)
    {
        SetPaletteVisible(false);
        if (_mode != SprayPainterMode.Decals)
        {
            CustomColor.Color = color;
            ColorList.ClearSelected();
            PickCustomColor(color);
            return;
        }

        EnableColor.Pressed = true;
        DecalColor.Color = color;
        UpdateSelection();
    }

    internal void CopyDecal(Decal decal)
    {
        if (!_textures.ContainsKey(decal.Id))
            return;

        SetPaletteVisible(false);
        EnableColor.Pressed = decal.Color != null;
        DecalColor.Color = decal.Color ?? Color.White;
        _rotation.Value = (float) decal.Angle.Degrees;
        Depth.OverrideValue(Math.Clamp(decal.ZIndex, -100, 100));
        UpdateSelection(decal.Id);
    }

    private void SelectDecal(string? id)
    {
        if (id == null || !_prototypes.TryIndex<DecalPrototype>(id, out var prototype))
            return;

        if (Placement.IsPainterActive(this))
            _tool.ClearStamp();

        if (EnableAuto.Pressed)
        {
            EnableColor.Pressed = prototype.DefaultCustomColor;
            EnableSnap.Pressed = prototype.DefaultSnap;
        }

        UpdateSelection(id);
    }

    private void TurnBy(int degrees)
    {
        _rotation.Value += degrees;
        UpdateSelection();
    }

    private void UpdateSelection(string? id = null)
    {
        id ??= Selection?.Id;
        if (id == null)
            return;

        if (Selection != null && _tiles.TryGetValue(Selection.Id, out var old))
            old.PanelOverride = _normal;
        if (_tiles.TryGetValue(id, out var tile))
            tile.PanelOverride = _selected;

        var color = EnableColor.Pressed ? DecalColor.Color : Color.White;
        var previous = Selection;
        Selection = new Decal(default, id, color, Angle.FromDegrees(_rotation.Value), Depth.Value, true);
        DecalName.Text = DisplayName(id);
        DecalName.ToolTip = id;
        Preview.Texture = _textures[id];
        Preview.Modulate = color;
        UpdateFavorite();
        var changed = previous == null || previous.Id != id || previous.Color != color ||
                      previous.Angle != Selection.Angle || previous.ZIndex != Depth.Value || _lastSnap != Snap;
        _lastSnap = Snap;
        if (!_updating && changed && !DeferColorSend())
            SendDecalSettings();
    }

    private void SendDecalSettings()
    {
        if (Selection is not { } decal || OnDecalSettings == null)
            return;

        // Bound the history even if updates are coalesced or rejected.
        if (_pendingSettings.Count >= 32)
            _pendingSettings.RemoveAt(0);
        _pendingSettings.Add(new SettingsState(decal.Id, decal.Color ?? Color.White, _rotation.Value, decal.ZIndex, Snap));
        OnDecalSettings(decal, Snap);
    }

    private const string Cyrillic = "АБВГДЕЁЖЗИЙКЛМНОПРСТУФХЦЧШЩЪЫЬЭЮЯ";

    private static string? Glyph(string id)
    {
        if (id.StartsWith("StencilCyrillic", StringComparison.Ordinal)
            && int.TryParse(id.AsSpan("StencilCyrillic".Length), out var index) && index >= 1 && index <= Cyrillic.Length)
            return Cyrillic[index - 1].ToString();
        if (id.StartsWith("StencilLetter", StringComparison.Ordinal) || id.StartsWith("StencilNumber", StringComparison.Ordinal))
            return id[^1].ToString();
        return id switch
        {
            "StencilSymbolAmpersand" => "&",
            "StencilSymbolAsterix" => "*",
            "StencilSymbolDash" => "-",
            "StencilSymbolEquals" => "=",
            "StencilSymbolExclaim" => "!",
            "StencilSymbolHash" => "#",
            "StencilSymbolSpeso" => "₷",
            "StencilSymbolMultiocular" => "ꙮ",
            "StencilSymbolPlus" => "+",
            "StencilSymbolQuestion" => "?",
            _ => null,
        };
    }

    private static string DisplayName(string id)
    {
        if (Glyph(id) is { } glyph)
            return Loc.GetString("spray-painter-glyph", ("glyph", glyph));

        const string prefix = "BitrunMapDecal";
        if (!id.StartsWith(prefix, StringComparison.Ordinal))
            return id;
        var name = id[prefix.Length..].Replace("EffectDecalCleanable", "").Replace("StructureFlora", "");
        return name.Length <= 23 ? name : "…" + name[^22..];
    }

    private void RefreshCatalog()
    {
        Grid.RemoveAllChildren();
        Catalog.VScroll = 0;
        var items = Stencils.Pressed ? _textures.Where(pair => Glyph(pair.Key) != null) : _textures;
        var query = Search.Text.Trim();
        var matches = FuzzySearch.Rank(items, query, pair => Glyph(pair.Key) ?? pair.Key,
            pair => pair.Key, pair => DisplayName(pair.Key));
        // Punctuation can normalize to an empty fuzzy query. Keep exact glyphs first.
        if (query.Length == 1)
        {
            foreach (var pair in items.Where(p => string.Equals(Glyph(p.Key), query, StringComparison.OrdinalIgnoreCase)))
            {
                matches.Remove(pair);
                matches.Insert(0, pair);
            }
        }

        foreach (var (id, texture) in matches)
        {
            if (!_tiles.TryGetValue(id, out var tile))
            {
                var name = DisplayName(id);
                var button = new TextureButton
                {
                    Name = id,
                    ToolTip = name == id ? id : $"{name}\n{id}",
                    TextureNormal = texture,
                    SetSize = new Vector2(32),
                    HorizontalAlignment = HAlignment.Center,
                    VerticalAlignment = VAlignment.Center,
                };
                button.OnPressed += _ => SelectDecal(id);
                tile = new PanelContainer { SetSize = new Vector2(40), Children = { button } };
                _tiles.Add(id, tile);
            }

            tile.PanelOverride = id == Selection?.Id ? _selected : _normal;
            Grid.AddChild(tile);
        }

        CatalogCount.Text = $"{Grid.ChildCount} / {_textures.Count}";
        Empty.Visible = Grid.ChildCount == 0;
    }
}
