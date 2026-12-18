using System.Numerics;
using Content.Client.Actions;
using Content.Client.Clickable;
using Content.Client.Construction;
using Content.Client.ContextMenu.UI;
using Content.Client.Interaction;
using Content.Client.SprayPainter.UI;
using Content.Client.Storage.Visualizers;
using Content.Shared.Atmos.Piping;
using Content.Shared.SprayPainter.Components;
using Content.Shared.Storage;
using Content.Client.Decals.Overlays;
using Content.Client._Exodus.Decals; // Exodus
using Content.Shared.Actions;
using Content.Shared.Decals;
using Content.Shared.Input; // Exodus
using Content.Shared.Interaction;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.Input;
using Robust.Shared.Graphics.RSI;
using Robust.Shared.Input;
using Robust.Shared.Input.Binding;
using Robust.Shared.Map; // Exodus
using Robust.Shared.Player; // Exodus
using Robust.Shared.Prototypes;

namespace Content.Client.Decals;

// This is shit and basically a half-rewrite of PlacementManager
// TODO refactor placementmanager so this isnt shit anymore
public sealed partial class DecalPlacementSystem : EntitySystem
{
    [Dependency] private AppearanceSystem _appearance = default!;
    [Dependency] private IClickMapManager _clickMaps = default!;
    [Dependency] private IEyeManager _eye = default!;
    [Dependency] private IInputManager _inputManager = default!;
    [Dependency] private SharedMapSystem _mapManager = default!;
    [Dependency] private IOverlayManager _overlay = default!;
    [Dependency] private IPrototypeManager _protoMan = default!;
    [Dependency] private InputSystem _inputSystem = default!;
    [Dependency] private MetaDataSystem _metaData = default!;
    [Dependency] private TransformSystem _transform = default!;
    [Dependency] private SpriteSystem _sprite = default!;
    [Dependency] private IDecalPlacementManager _tool = default!; // Exodus

    private string? _decalId;
    private Color _decalColor = Color.White;
    private Angle _decalAngle = Angle.Zero;
    private bool _snap;
    private int _zIndex;
    private bool _cleanable;

    private bool _active;
    private bool _placing;
    private bool _erasing;
    private object? _activeOwner;
    private SprayPainterWindow? _painter;
    private bool _cancelConsumed;
    private bool _sampleConsumed;

    // The editor owns its own selection and context. Item use stays in normal gameplay.
    private SprayPainterWindow? ActiveWindow => _active ? null : _painter;
    private SprayPainterWindow? Painter => ActiveWindow is { DrawingDecals: true } painter ? painter : null;

    internal bool IsPainterActive(SprayPainterWindow window) => ActiveWindow == window;

    internal void TogglePainterEyedropper(SprayPainterWindow window)
    {
        if (ActiveWindow == window && !window.Erasing)
            _tool.SetEyedropper(!_tool.EyedropperActive);
    }

    internal void SetPainter(SprayPainterWindow window, bool enabled)
    {
        if (!enabled && _painter != window)
            return;

        _painter = enabled ? window : null;
        if (!_active)
            _tool.SetActive(enabled);
    }

    // Replayed inputs may predate the menu. Only a fresh click can sample, paint or erase.
    private bool UsePainter(ICommonSession? session, EntityCoordinates coords, EntityUid uid)
    {
        if (_inputSystem.Predicted || ActiveWindow is not { Erasing: false } painter)
            return false;

        if (PickColor(coords, uid))
        {
            _sampleConsumed = true;
            return true;
        }

        if (!painter.DrawingDecals)
            return false;

        if (_tool.Stamping)
        {
            PlaceStamp(coords);
            return true;
        }

        if (painter.Selection is not { } decal || !TryGetGridLocal(coords, out var grid, out var point))
            return true;

        if (painter.Snap)
            point = point.Floored() + new Vector2(0.5f);

        point -= new Vector2(0.5f);
        painter.OnPlace?.Invoke(decal.WithCoordinates(point), new EntityCoordinates(grid, point));
        return true;
    }

    private bool ReleasePainter(ICommonSession? session, EntityCoordinates coords, EntityUid uid)
    {
        if (_inputSystem.Predicted)
            return false;

        var consumed = _sampleConsumed || Painter is { Erasing: false };
        _sampleConsumed = false;
        return consumed;
    }

    private bool CancelPainter(ICommonSession? session, EntityCoordinates coords, EntityUid uid)
    {
        if (_inputSystem.Predicted || ActiveWindow == null)
            return false;

        if (_tool.EyedropperActive)
            _tool.SetEyedropper(false);
        else if (_tool.Stamping)
            _tool.ClearStamp();
        else
            return false;

        _cancelConsumed = true;
        return true;
    }

    private bool ReleaseCancel(ICommonSession? session, EntityCoordinates coords, EntityUid uid)
    {
        if (_inputSystem.Predicted || !_cancelConsumed)
            return false;
        _cancelConsumed = false;
        return true;
    }

    private bool PickColor(EntityCoordinates coords, EntityUid target = default)
    {
        if (!_tool.EyedropperActive)
            return false;

        _tool.SetEyedropper(false);
        if (TryPickColor(coords, target, out var picked))
        {
            if (ActiveWindow is { } painter)
                painter.ApplyColor(picked);
            else
                _tool.NotifyEyedropperColorPicked(picked);
        }
        else
            ActiveWindow?.ShowNoSample();

        return true;
    }

    private void RequestPlacement(Decal decal, EntityCoordinates coordinates)
    {
        RaiseNetworkEvent(new RequestDecalPlacementEvent(decal, GetNetCoordinates(coordinates)));
    }

    public (DecalPrototype? Decal, bool Snap, Angle Angle, Color Color) GetActiveDecal()
    {
        if (Painter is { Erasing: false, Selection: { } selection } painter && _protoMan.TryIndex<DecalPrototype>(selection.Id, out var proto))
            return (proto, painter.Snap, selection.Angle, selection.Color ?? Color.White);

        return _active && _decalId != null ?
            (_protoMan.Index<DecalPrototype>(_decalId), _snap, _decalAngle, _decalColor) :
            (null, false, Angle.Zero, Color.Wheat);
    }

    public override void Initialize()
    {
        base.Initialize();
        _overlay.AddOverlay(new DecalPlacementOverlay(this, _transform, _sprite));

        CommandBinds.Builder
            .BindBefore(EngineKeyFunctions.Use,
                new PointerStateInputCmdHandler(UsePainter, ReleasePainter, outsidePrediction: true),
                typeof(ConstructionSystem), typeof(DragDropSystem), typeof(SharedInteractionSystem))
            .BindBefore(EngineKeyFunctions.UseSecondary,
                new PointerStateInputCmdHandler(CancelPainter, ReleaseCancel, outsidePrediction: true),
                typeof(EntityMenuUIController))
            .Bind(EngineKeyFunctions.EditorPlaceObject, new PointerStateInputCmdHandler(
            (session, coords, uid) =>
            {
                if (!_active)
                    return false;

                if (PickColor(coords))
                    return true;

                if (_tool.Stamping)
                {
                    PlaceStamp(coords);
                    return true;
                }

                if (_placing || _decalId == null)
                    return false;

                _placing = true;

                if (_snap)
                {
                    var newPos = new Vector2(
                        (float) (MathF.Round(coords.X - 0.5f, MidpointRounding.AwayFromZero) + 0.5),
                        (float) (MathF.Round(coords.Y - 0.5f, MidpointRounding.AwayFromZero) + 0.5)
                    );
                    coords = coords.WithPosition(newPos);
                }

                coords = coords.Offset(new Vector2(-0.5f, -0.5f));

                if (!coords.IsValid(EntityManager))
                    return false;

                var decal = new Decal(coords.Position, _decalId, _decalColor, _decalAngle, _zIndex, _cleanable);
                RequestPlacement(decal, coords);

                return true;
            },
            (session, coords, uid) =>
            {
                if (!_active)
                    return false;

                _placing = false;
                return true;
            }, true))
            .Bind(EngineKeyFunctions.EditorCancelPlace, new PointerStateInputCmdHandler(
            (session, coords, uid) =>
            {
                if (!_active)
                    return false;

                if (_tool.EyedropperActive)
                {
                    _tool.SetEyedropper(false);
                    return true;
                }

                if (_tool.Stamping)
                {
                    _tool.ClearStamp();
                    return true;
                }

                if (_erasing)
                    return false;

                _erasing = true;

                RaiseNetworkEvent(new RequestDecalRemovalEvent(GetNetCoordinates(coords)));

                return true;
            }, (session, coords, uid) =>
            {
                if (!_active)
                    return false;
                _erasing = false;

                return true;
            }, true))
            // Exodus-Start copy the decal (O - not 0) or the whole stack (Ctrl+O) under the cursor.
            .Bind(ContentKeyFunctions.EditorCopyDecal, new PointerInputCmdHandler(OnCopyDecal, outsidePrediction: true))
            .Bind(ContentKeyFunctions.EditorCopyDecalStack, new PointerInputCmdHandler(OnCopyDecalStack, outsidePrediction: true))
            // Exodus-End
            .Register<DecalPlacementSystem>();

        SubscribeLocalEvent<FillActionSlotEvent>(OnFillSlot);
        SubscribeLocalEvent<PlaceDecalActionEvent>(OnPlaceDecalAction);
    }

    private void OnPlaceDecalAction(PlaceDecalActionEvent args)
    {
        if (args.Handled)
            return;

        if (args.Target.GetGridUid(EntityManager) == null)
            return;

        args.Handled = true;

        if (args.Snap)
        {
            var newPos = new Vector2(
                (float) (MathF.Round(args.Target.X - 0.5f, MidpointRounding.AwayFromZero) + 0.5),
                (float) (MathF.Round(args.Target.Y - 0.5f, MidpointRounding.AwayFromZero) + 0.5)
            );
            args.Target = args.Target.WithPosition(newPos);
        }

        args.Target = args.Target.Offset(new Vector2(-0.5f, -0.5f));

        var decal = new Decal(args.Target.Position, args.DecalId, args.Color, Angle.FromDegrees(args.Rotation), args.ZIndex, args.Cleanable);
        RequestPlacement(decal, args.Target);
    }

    private void OnFillSlot(FillActionSlotEvent ev)
    {
        if (!_active || _placing)
            return;

        if (ev.Action != null)
            return;

        if (_decalId == null || !_protoMan.TryIndex<DecalPrototype>(_decalId, out var decalProto))
            return;

        var actionEvent = new PlaceDecalActionEvent()
        {
            DecalId = _decalId,
            Color = _decalColor,
            Rotation = _decalAngle.Degrees,
            Snap = _snap,
            ZIndex = _zIndex,
            Cleanable = _cleanable,
        };

        var actionId = Spawn(null);
        AddComp(actionId, new WorldTargetActionComponent
        {
            // non-unique actions may be considered duplicates when saving/loading.
            Icon = decalProto.Sprite,
            Repeat = true,
            ClientExclusive = true,
            CheckCanAccess = false,
            CheckCanInteract = false,
            Range = -1,
            Event = actionEvent,
            IconColor = _decalColor,
        });

        _metaData.SetEntityName(actionId, $"{_decalId} ({_decalColor.ToHex()}, {(int) _decalAngle.Degrees})");

        ev.Action = actionId;
    }

    public override void Shutdown()
    {
        base.Shutdown();

        _overlay.RemoveOverlay<DecalPlacementOverlay>();
        CommandBinds.Unregister<DecalPlacementSystem>();
    }

    public void UpdateDecalInfo(string id, Color color, float rotation, bool snap, int zIndex, bool cleanable)
    {
        _decalId = id;
        _decalColor = color;
        _decalAngle = Angle.FromDegrees(rotation);
        _snap = snap;
        _zIndex = zIndex;
        _cleanable = cleanable;
    }

    // Exodus-Start: clear the active decal. This wast here for years, really?!
    public void ClearDecal()
    {
        _decalId = null;
    }
    // Exodus-End

    public void SetActive(bool active, object? owner = null)
    {
        if (!active && _activeOwner != owner)
            return;
        _activeOwner = active ? owner : null;
        _active = active;
        _placing = _erasing = false;
        _tool.SetActive(active || _painter != null);
        if (_active)
            _inputManager.Contexts.SetActiveContext("editor");
        else
            _inputSystem.SetEntityContextActive();
    }

    // Exodus-Start
    private bool OnCopyDecal(ICommonSession? session, EntityCoordinates coords, EntityUid uid)
    {
        if (_inputSystem.Predicted || !_active && Painter == null)
            return false;

        if (Painter is { Erasing: true })
            return true;

        _tool.SetEyedropper(false);
        _tool.ClearStamp();

        if (TryGetDecalsUnder(coords, out _, out var decals) && Topmost(decals) is { } top)
        {
            if (Painter is { } painter)
                painter.CopyDecal(top.Decal);
            else
                _tool.NotifyDecalCopied(top.Decal);
        }

        return true;
    }

    private bool OnCopyDecalStack(ICommonSession? session, EntityCoordinates coords, EntityUid uid)
    {
        if (_inputSystem.Predicted || !_active && Painter == null)
            return false;

        if (Painter is { Erasing: true })
            return true;

        _tool.SetEyedropper(false);
        _tool.ClearStamp();

        if (!TryGetDecalsUnder(coords, out var localPos, out var decals))
            return true;

        // So stamp stays tile-aligned when placed.
        var origin = localPos.Floored();
        var stamp = new List<(Vector2 Offset, Decal Decal)>();
        foreach (var (_, decal) in decals)
            stamp.Add((decal.Coordinates - origin, decal));

        _tool.BeginStamp(stamp);
        return true;
    }

    private void PlaceStamp(EntityCoordinates coords)
    {
        if (!TryGetGridLocal(coords, out var gridUid, out var localPos))
            return;

        var origin = localPos.Floored();
        foreach (var (offset, decal) in _tool.Stamp)
        {
            var newPos = origin + offset;
            var target = new EntityCoordinates(gridUid, newPos);
            if (!target.IsValid(EntityManager))
                continue;

            var copy = new Decal(newPos, decal.Id, decal.Color, decal.Angle, decal.ZIndex, decal.Cleanable);
            if (Painter is { } painter)
                painter.OnPlace?.Invoke(copy.WithCleanable(true), target);
            else
                RequestPlacement(copy, target);
        }
    }

    private bool TryPickColor(EntityCoordinates coords, EntityUid target, out Color color)
    {
        // Read the applied tint, never the style, lighting or a decal hidden under a crate.
        if (ActiveWindow != null && target.IsValid())
        {
            if (TryComp<PaintableAirlockComponent>(target, out var door))
            {
                color = door.PaintColor;
                return true;
            }

            if (HasComp<EntityStorageVisualsComponent>(target))
                return _appearance.TryGetData(target, StorageVisuals.CratePaint, out color);

            if (_appearance.TryGetData(target, PipeColorVisuals.Color, out color))
                return true;
        }

        color = Color.White;
        if (!TryGetDecalsUnder(coords, out _, out var decals, visibleOnly: ActiveWindow != null) || Topmost(decals) is not { } top)
            return false;

        color = top.Decal.Color ?? Color.White;
        return true;
    }

    /// <summary>Resolve the grid and grid-local position under the given coordinates.</summary>
    private bool TryGetGridLocal(EntityCoordinates coords, out EntityUid gridUid, out Vector2 localPos)
    {
        localPos = default;
        gridUid = default;
        if (!coords.IsValid(EntityManager))
            return false;

        var mapPos = _transform.ToMapCoordinates(coords);
        if (!_mapManager.TryFindGridAt(mapPos, out gridUid, out _))
            return false;

        localPos = Vector2.Transform(mapPos.Position, _transform.GetInvWorldMatrix(gridUid));
        return true;
    }

    // Match DecalOverlay's first frame and rotation about the image center. The
    // click maps are already built by the client when it loads the textures.
    private bool HitsPaint(Decal decal, Vector2 offset, Angle cardinal)
    {
        if (decal.Color is { A: <= 0 } || !_protoMan.TryIndex<DecalPrototype>(decal.Id, out var prototype))
            return false;

        var frame = _sprite.RsiStateLike(prototype.Sprite);
        var size = frame.Default.Size;
        var center = size / 2f;
        var angle = prototype.SnapCardinals ? decal.Angle - cardinal : decal.Angle;
        var local = (-angle).RotateVec(offset * EyeManager.PixelsPerMeter - center);
        var pixel = (center + new Vector2(local.X, -local.Y)).Floored();
        var hit = frame is RSI.State state
            ? _clickMaps.GetClickHit(state.RSI, state.StateId, RsiDirection.South, 0, pixel)
            : _clickMaps.GetClickHit(frame.Default, pixel);
        return hit == ClickHit.Direct;
    }

    private bool TryGetDecalsUnder(EntityCoordinates coords, out Vector2 localPos,
        out List<(uint Index, Decal Decal)> decals, bool visibleOnly = false)
    {
        decals = new();
        if (!TryGetGridLocal(coords, out var gridUid, out localPos)
            || !TryComp<DecalGridComponent>(gridUid, out var decalGrid))
            return false;

        // Include rotated corners across chunk boundaries for the painter only.
        var padding = visibleOnly ? new Vector2(0.25f) : Vector2.Zero;
        var min = SharedDecalSystem.GetChunkIndices(localPos - Vector2.One - padding);
        var max = SharedDecalSystem.GetChunkIndices(localPos + padding);
        var cardinal = visibleOnly
            ? (_eye.CurrentEye.Rotation + _transform.GetRenderWorldPositionRotation(gridUid).WorldRotation).GetCardinalDir().ToAngle()
            : Angle.Zero;
        for (var x = min.X; x <= max.X; x++)
        for (var y = min.Y; y <= max.Y; y++)
        {
            if (!decalGrid.ChunkCollection.ChunkCollection.TryGetValue(new Vector2i(x, y), out var chunk))
                continue;

            foreach (var (id, decal) in chunk.Decals)
            {
                var offset = localPos - decal.Coordinates;
                if (visibleOnly)
                {
                    if (offset.X is < -0.25f or >= 1.25f || offset.Y is < -0.25f or >= 1.25f
                        || !HitsPaint(decal, offset, cardinal))
                        continue;
                }
                else if (offset.X is < 0 or >= 1 || offset.Y is < 0 or >= 1
                         || Painter != null && !_protoMan.HasIndex<DecalPrototype>(decal.Id))
                    continue;

                decals.Add((id, decal));
            }
        }

        return decals.Count > 0;
    }

    /// <summary>Pick the decal drawn on top: highest ZIndex, then highest id (matches the overlay).</summary>
    private static (uint Index, Decal Decal)? Topmost(List<(uint Index, Decal Decal)> decals)
    {
        (uint Index, Decal Decal)? best = null;
        foreach (var entry in decals)
        {
            if (best is not { } b
                || entry.Decal.ZIndex > b.Decal.ZIndex
                || (entry.Decal.ZIndex == b.Decal.ZIndex && entry.Index > b.Index))
                best = entry;
        }

        return best;
    }
    // Exodus-End
}
