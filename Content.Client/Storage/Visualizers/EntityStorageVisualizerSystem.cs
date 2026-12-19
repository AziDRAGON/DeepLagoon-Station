using Content.Client.SprayPainter;
using Content.Shared.SprayPainter;
using Content.Shared.Storage;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;

namespace Content.Client.Storage.Visualizers;

public sealed partial class EntityStorageVisualizerSystem : VisualizerSystem<EntityStorageVisualsComponent>
{
    [Dependency] private SprayPainterSystem _painter = default!;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<EntityStorageVisualsComponent, ComponentInit>(OnComponentInit);
    }

    /// <summary>
    /// Sets the base sprite to this layer. Exists to make the inheritance tree less boilerplate-y.
    /// </summary>
    private void OnComponentInit(EntityUid uid, EntityStorageVisualsComponent comp, ComponentInit args)
    {
        if (comp.StateBaseClosed == null)
            return;

        comp.StateBaseOpen ??= comp.StateBaseClosed;
        if (!TryComp<SpriteComponent>(uid, out var sprite))
            return;

        sprite.LayerSetState(StorageVisualLayers.Base, comp.StateBaseClosed);
    }

    protected override void OnAppearanceChange(EntityUid uid, EntityStorageVisualsComponent comp, ref AppearanceChangeEvent args)
    {
        if (args.Sprite == null
        || !AppearanceSystem.TryGetData<bool>(uid, StorageVisuals.Open, out var open, args.Component))
            return;

        var sprite = args.Sprite;
        var body = open ? comp.StateBaseOpen : comp.StateBaseClosed;
        var door = open ? comp.StateDoorOpen : comp.StateDoorClosed;
        if (AppearanceSystem.TryGetData<Color>(uid, StorageVisuals.CratePaint, out var paint, args.Component))
        {
            // Wall and floor lockers can use different sheets and different door states.
            // Keep the original component states for reset and leave auxiliary layers alone.
            var crate = AppearanceSystem.TryGetData<CratePaintStyle>(uid, StorageVisuals.CrateStyle, out var style, args.Component);
            var rsi = crate ? _painter.CrateSprite(style) : null;
            if (!crate && AppearanceSystem.TryGetData<LockerPaintStyle>(uid, StorageVisuals.LockerStyle, out var locker, args.Component)
                && _painter.GetLockerSkin(locker) is { } skin)
            {
                rsi = skin.Sheet;
                body = skin.Body;
                door = open ? skin.Open : skin.Closed;
            }

            PaintLayer(StorageVisualLayers.Base, ref comp.OriginalBaseRsi);
            PaintLayer(StorageVisualLayers.Door, ref comp.OriginalDoorRsi);
            comp.PaintLayersCaptured = true;

            void PaintLayer(StorageVisualLayers key, ref RSI? original)
            {
                if (!SpriteSystem.LayerMapTryGet((uid, sprite), key, out var index, false))
                    return;
                var current = sprite[index].Rsi;
                if (!comp.PaintLayersCaptured)
                    original = current;

                var sheet = rsi ?? original;
                if (current != sheet)
                {
                    // Switch sheet and state together to avoid looking up the old state on the new sheet.
                    var state = key == StorageVisualLayers.Base ? body : door;
                    SpriteSystem.LayerSetRsi((uid, sprite), index, sheet, state ?? sprite[index].RsiState.Name);
                }
                SpriteSystem.LayerSetColor((uid, sprite), index, paint);
            }
        }

        if (!SpriteSystem.LayerMapTryGet((uid, sprite), StorageVisualLayers.Door, out var lid, false))
            return;

        if ((open ? comp.OpenDrawDepth : comp.ClosedDrawDepth) is { } depth)
            SpriteSystem.SetDrawDepth((uid, sprite), depth);
        if (door != null)
            SpriteSystem.LayerSetRsiState((uid, sprite), lid, door);
        SpriteSystem.LayerSetVisible((uid, sprite), lid, door != null);
        if (body != null)
            SpriteSystem.LayerSetRsiState((uid, sprite), StorageVisualLayers.Base, body);
    }
}

public enum StorageVisualLayers : byte
{
    Base,
    Door
}
