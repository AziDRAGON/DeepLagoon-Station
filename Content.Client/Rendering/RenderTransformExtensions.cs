using System.Numerics;
using Robust.Client.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Client.Rendering;

/// <summary>Read one interpolated pose for drawing and its inverse for visual culling.</summary>
public static class RenderTransformExtensions
{
    /// <summary>Cancel a pending lerp for a snapped visual and its attached parts only.
    /// The client removes the stale entry from its own interpolation list on the next frame.</summary>
    public static void CancelVisualInterpolation(this IEntityManager entities, EntityUid uid)
    {
        if (!entities.TryGetComponent(uid, out TransformComponent? xform))
            return;

        xform.LerpParent = EntityUid.Invalid;
        var children = xform.ChildEnumerator;
        while (children.MoveNext(out var child))
            entities.CancelVisualInterpolation(child);
    }

    public static SharedMapSystem.TilesEnumerator GetRenderTilesIntersecting(this SharedMapSystem maps,
        TransformSystem transforms, Entity<MapGridComponent> grid, Box2 bounds)
        => maps.GetLocalTilesIntersecting(grid.Owner, grid.Comp,
            transforms.GetInvWorldMatrix(grid.Owner).TransformBox(bounds));

    public static SharedMapSystem.TilesEnumerator GetRenderTilesIntersecting(this SharedMapSystem maps,
        TransformSystem transforms, Entity<MapGridComponent> grid, Box2Rotated bounds)
        => maps.GetLocalTilesIntersecting(grid.Owner, grid.Comp,
            transforms.GetInvWorldMatrix(grid.Owner).TransformBox(bounds));

    /// <summary>For visual endpoints only; simulation and network coordinates remain unchanged.</summary>
    public static MapCoordinates ToRenderMapCoordinates(this TransformSystem transforms, EntityCoordinates coordinates)
    {
        var parent = transforms.GetMapCoordinates(coordinates.EntityId);
        return new MapCoordinates(Vector2.Transform(coordinates.Position,
            transforms.GetWorldMatrix(coordinates.EntityId)), parent.MapId);
    }
}
