using Content.Server.Atmos.Piping.Components;
using Content.Server.Atmos.Piping.EntitySystems;
using Content.Shared.DoAfter;
using Content.Shared.Interaction;
using Content.Shared.SprayPainter;
using Content.Shared.SprayPainter.Components;
using System.Numerics;
using Content.Server.Decals;
using Content.Shared.Decals;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Server.SprayPainter;

/// <summary>
/// Handles spraying pipes using a spray painter.
/// Airlocks are handled in shared.
/// </summary>
public sealed partial class SprayPainterSystem : SharedSprayPainterSystem
{
    [Dependency] private AtmosPipeColorSystem _pipeColor = default!;
    [Dependency] private DecalSystem _decals = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedMapSystem _maps = default!;

    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<StoragePaintComponent, ComponentStartup>(RestoreStoragePaint);
        SubscribeLocalEvent<SprayPainterComponent, SprayPainterPipeDoAfterEvent>(OnPipeDoAfter);

        SubscribeLocalEvent<AtmosPipeColorComponent, InteractUsingEvent>(OnPipeInteract);
        SubscribeLocalEvent<SprayPainterComponent, AfterInteractEvent>(OnDecalInteract);
        Subs.BuiEvents<SprayPainterComponent>(SprayPainterUiKey.Key, subs =>
        {
            subs.Event<SprayPainterPlaceDecalMessage>(OnPlaceDecal);
        });
    }

    protected override void ApplyStoragePaint(EntityUid target, Color color, SprayPainterMode mode, byte style)
    {
        var paint = EnsureComp<StoragePaintComponent>(target);
        paint.Color = color;
        paint.Crate = mode == SprayPainterMode.Crates ? (CratePaintStyle) style : null;
        paint.Locker = mode == SprayPainterMode.Lockers ? (LockerPaintStyle) style : null;
        base.ApplyStoragePaint(target, color, mode, style);
    }

    private void RestoreStoragePaint(Entity<StoragePaintComponent> ent, ref ComponentStartup args)
    {
        // Freshly added components have neither style. Loaded snapshots can have Original (zero).
        if (ent.Comp.Crate is { } crate)
            base.ApplyStoragePaint(ent, ent.Comp.Color, SprayPainterMode.Crates, (byte) crate);
        else if (ent.Comp.Locker is { } locker)
            base.ApplyStoragePaint(ent, ent.Comp.Color, SprayPainterMode.Lockers, (byte) locker);
    }

    private void OnPipeDoAfter(Entity<SprayPainterComponent> ent, ref SprayPainterPipeDoAfterEvent args)
    {
        if (args.Handled || args.Cancelled || ent.Comp.Erasing)
            return;

        if (args.Args.Target is not {} target)
            return;

        if (!TryComp<AtmosPipeColorComponent>(target, out var color))
            return;

        Audio.PlayPvs(ent.Comp.SpraySound, ent);

        _pipeColor.SetColor(target, color, args.Color);

        args.Handled = true;
    }

    private void OnPipeInteract(Entity<AtmosPipeColorComponent> ent, ref InteractUsingEvent args)
    {
        if (args.Handled)
            return;

        if (!TryComp<SprayPainterComponent>(args.Used, out var painter) || painter.Mode != SprayPainterMode.Pipes)
            return;

        var color = painter.PipeColor;

        var doAfterEventArgs = new DoAfterArgs(EntityManager, args.User, painter.PipeSprayTime, new SprayPainterPipeDoAfterEvent(color), args.Used, target: ent, used: args.Used)
        {
            BreakOnMove = true,
            BreakOnDamage = true,
            // multiple pipes can be sprayed at once just not the same one
            DuplicateCondition = DuplicateConditions.SameTarget,
            NeedHand = true,
        };

        args.Handled = DoAfter.TryStartDoAfter(doAfterEventArgs);
    }

    private bool CanPaint(EntityUid item, EntityUid actor, EntityCoordinates location)
        => location.IsValid(EntityManager) && float.IsFinite(location.X) && float.IsFinite(location.Y)
            && Hands.GetActiveItem(actor) == item && Blocker.CanInteract(actor, item) && Blocker.CanUseHeldEntity(actor, item)
            && Interaction.InRangeUnobstructed(actor, location);

    private void OnDecalInteract(EntityUid uid, SprayPainterComponent painter, AfterInteractEvent args)
    {
        if (args.Handled || !args.CanReach || painter.Erasing || painter.Mode != SprayPainterMode.Decals)
            return;
        var location = args.ClickLocation;
        if (!CanPaint(uid, args.User, location))
            return;

        var gridUid = _transform.GetGrid(location);
        // Ground clicks may be map-relative. GetGrid only checks the coordinate's
        // parent, so resolve the grid under the point before applying local snap/offset.
        if (!TryComp<MapGridComponent>(gridUid, out var grid))
        {
            if (!_maps.TryFindGridAt(_transform.ToMapCoordinates(location), out var foundGrid, out grid))
                return;
            gridUid = foundGrid;
        }
        location = _transform.WithEntityId(location, gridUid.Value);
        if (painter.DecalSnap)
            location = location.WithPosition(location.Position.Floored() + grid.TileSizeHalfVector);
        location = location.Offset(new Vector2(-0.5f, -0.5f));
        var decal = new Decal(location.Position, painter.DecalId, painter.DecalColor,
            Angle.FromDegrees(painter.DecalRotation), painter.DecalZIndex, true);
        if (ValidDecal(decal) && _decals.TryAddDecal(decal, location, out _))
        {
            Audio.PlayPvs(painter.SpraySound, uid);
            args.Handled = true;
        }
    }

    private void OnPlaceDecal(Entity<SprayPainterComponent> ent, ref SprayPainterPlaceDecalMessage args)
    {
        var location = GetCoordinates(args.Coordinates);
        // Placement coordinates use the decal's bottom-left, whereas interaction range is checked at its center.
        if (ent.Comp.Mode != SprayPainterMode.Decals || ent.Comp.Erasing || !ValidDecal(args.Decal)
            || !CanPaint(ent, args.Actor, location.Offset(new Vector2(0.5f, 0.5f))))
            return;
        if (_transform.GetGrid(location) is not { } grid || location.EntityId != grid)
            return;
        var decal = new Decal(location.Position, args.Decal.Id, args.Decal.Color, args.Decal.Angle, args.Decal.ZIndex, true);
        if (_decals.TryAddDecal(decal, location, out _))
            Audio.PlayPvs(ent.Comp.SpraySound, ent);
    }

    protected override void EraseAt(Entity<SprayPainterComponent> painter, EntityUid user, EntityCoordinates location)
    {
        if (!CanPaint(painter, user, location) || !_maps.TryFindGridAt(_transform.ToMapCoordinates(location), out var grid, out _))
            return;

        // Match the existing 0.75 range, including sprites crossing a chunk boundary.
        var origin = _transform.WithEntityId(location, grid).Position - new Vector2(0.5f);
        const float radius = 0.75f;
        var bounds = Box2.CenteredAround(origin, new Vector2(radius * 2));
        var removed = false;
        foreach (var (id, decal) in _decals.GetDecalsIntersecting(grid, bounds))
        {
            if (decal.Cleanable && Vector2.DistanceSquared(origin, decal.Coordinates) <= radius * radius)
                removed |= _decals.RemoveDecal(grid, id);
        }

        if (removed)
            Audio.PlayPvs(painter.Comp.SpraySound, painter);
    }
}
