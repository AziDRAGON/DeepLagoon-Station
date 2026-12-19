using System.Numerics;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using PhysicsTransform = Robust.Shared.Physics.Transform;

namespace Content.Shared.Movement.Systems;

public abstract partial class SharedMoverController
{
    // Physics finds contacts before integrating this tick's velocity. A whole step into a
    // closed door would be corrected backwards on the following ticks, while it opens.
    // Leave a real contact inside the solver's tolerance so bump access still runs normally.
    private Vector2 LimitDoorApproach(in MobMovementStep step, Vector2 velocity)
    {
        var xform = step.Transform;
        var body = step.Physics;
        if (velocity == Vector2.Zero || step.WishDir == Vector2.Zero || step.FrameTime <= 0 ||
            !body.CanCollide || !body.Hard ||
            xform.GridUid is not { } gridUid || xform.ParentUid != gridUid ||
            !MapGridQuery.TryComp(gridUid, out var grid) || !TryComp<FixturesComponent>(step.Uid, out var fixtures))
            return velocity;

        var rotation = !step.Weightless && body.BodyStatus == BodyStatus.OnGround
            ? step.GridRotation
            : _transform.GetWorldRotation(gridUid);
        var delta = (-rotation).RotateVec(velocity) * step.FrameTime;
        var pos = xform.LocalPosition;
        var projected = new PhysicsTransform(pos + delta, xform.LocalRotation);

        // Query only the tiles covered by the mover's solid fixtures, excluding sensor ranges.
        var bounds = new Box2(projected.Position, projected.Position);
        foreach (var fixture in fixtures.Fixtures.Values)
        {
            if (!fixture.Hard)
                continue;

            for (var i = 0; i < fixture.Shape.ChildCount; i++)
                bounds = bounds.Union(fixture.Shape.ComputeAABB(projected, i));
        }

        var min = (bounds.BottomLeft / grid.TileSize).Floored();
        var max = (bounds.TopRight / grid.TileSize).Floored();
        var changed = false;

        for (var x = min.X; x <= max.X; x++)
        for (var y = min.Y; y <= max.Y; y++)
        {
            var anchored = _mapSystem.GetAnchoredEntities(gridUid, grid, new Vector2i(x, y));
            while (anchored.MoveNext(out var candidate))
            {
                var uid = candidate.Value;
                if (!_doorQuery.TryComp(uid, out var door) ||
                    !PhysicsQuery.TryComp(uid, out var other) || !other.CanCollide ||
                    other.BodyType != BodyType.Static || door.CurrentlyCrushing.Contains(step.Uid) ||
                    !PhysicsSystem.IsHardCollidable((step.Uid, fixtures, body), (uid, null, other)))
                    continue;

                var doorXform = XformQuery.Comp(uid);
                var target = new PhysicsTransform(doorXform.LocalPosition, doorXform.LocalRotation);
                if (!PhysicsSystem.TryGetNearest(step.Uid, uid, out var a, out var b, out var gap,
                        new PhysicsTransform(pos, xform.LocalRotation), target, fixtures, bodyA: body, bodyB: other) ||
                    gap <= 0 || a == b)
                    continue;

                var normal = Vector2.Normalize(b - a);
                var excess = Vector2.Dot(delta, normal) - gap - PhysicsConstants.LinearSlop * 0.5f;
                if (excess <= 0)
                    continue;

                // The separating plane at a corner can also intersect a step that misses the door.
                if (!PhysicsSystem.TryGetNearest(step.Uid, uid, out _, out _, out var remaining,
                        new PhysicsTransform(pos + delta, xform.LocalRotation), target, fixtures, bodyA: body, bodyB: other) ||
                    remaining > 0)
                    continue;

                delta -= normal * excess;
                changed = true;
            }
        }

        return changed ? rotation.RotateVec(delta / step.FrameTime) : velocity;
    }
}
