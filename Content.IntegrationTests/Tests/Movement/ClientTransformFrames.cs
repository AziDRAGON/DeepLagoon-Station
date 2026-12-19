using System.Numerics;
using Robust.Client.Timing;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Maths;

namespace Content.IntegrationTests.Tests.Movement;

internal static class ClientTransformFrames
{
    // The engine owns this internal state type. Deliver it through the same component event as the state manager.
    private static readonly Type TransformState = typeof(SharedTransformSystem).Assembly
        .GetType("Robust.Shared.GameObjects.TransformComponentState", throwOnError: true)!;

    public static void QueuePose(IEntityManager entities, IClientGameTiming timing, EntityUid uid,
        Vector2 position, Angle rotation)
        => Apply(entities, timing, uid, null, (position, rotation));

    public static void Apply(IEntityManager entities, IClientGameTiming timing, EntityUid uid,
        (Vector2 Position, Angle Rotation)? current, (Vector2 Position, Angle Rotation) next)
    {
        var transform = entities.GetComponent<TransformComponent>(uid);
        var parent = entities.GetNetEntity(transform.ParentUid);
        IComponentState State((Vector2 Position, Angle Rotation) pose) =>
            (IComponentState) Activator.CreateInstance(TransformState, pose.Position, pose.Rotation,
                parent, transform.NoLocalRotation, transform.Anchored)!;
        var state = new ComponentHandleState(current is { } pose ? State(pose) : null, State(next));
        using var _ = timing.StartStateApplicationArea();
        entities.EventBus.RaiseComponentEvent(uid, transform, ref state);
    }

    public static void AtFraction(IClientGameTiming timing, double fraction, Action update)
    {
        var before = timing.TickRemainder;
        timing.TickRemainder = timing.TickPeriod * fraction;
        try
        {
            update();
        }
        finally
        {
            timing.TickRemainder = before;
        }
    }
}
