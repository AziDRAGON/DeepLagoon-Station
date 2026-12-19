using System.Numerics;
using Robust.Client.GameObjects;
using Robust.Shared.Map;

namespace Content.Client._Goobstation.Weapons.LaserPointer;

/// <summary>Converts a cursor position to a ray and anchors its drawing to the displayed holder.</summary>
public static class LaserPointerRenderCoordinates
{
    public static Vector2 ToSimulationDirection(TransformSystem transforms,
        Entity<TransformComponent> source, MapCoordinates renderedTarget, MapCoordinates? followingEye = null)
    {
        // PixelToMap uses the last rendered eye. The holder may have already moved this tick.
        var origin = followingEye is { } eye && eye.MapId == source.Comp.MapID && eye.MapId == renderedTarget.MapId
            ? eye.Position
            : transforms.GetWorldPosition(source.Comp);
        return renderedTarget.Position - origin;
    }

    public static (Vector2 Start, Vector2 End) GetLine(TransformSystem transforms,
        Entity<TransformComponent> source, Vector2 simulationDirection)
    {
        var start = transforms.GetWorldPosition(source.Comp);
        return (start, start + simulationDirection);
    }
}
