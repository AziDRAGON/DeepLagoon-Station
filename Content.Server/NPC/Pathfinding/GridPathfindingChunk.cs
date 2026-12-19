using Content.Shared.NPC;

namespace Content.Server.NPC.Pathfinding;

public sealed class GridPathfindingChunk
{
    internal const int Extent = SharedPathfindingSystem.ChunkSize * SharedPathfindingSystem.SubStep;

    // Only the navigation overlay and VV need the samples once the mesh has been built.
    // Keep an exact run-length snapshot, independent of later changes to live polygons.
    private readonly List<(int End, PathfindingData Data)> _runs = new();

    [ViewVariables]
    public PathfindingBreadcrumb[,] Points
    {
        get
        {
            var points = new PathfindingBreadcrumb[Extent, Extent];
            var i = 0;
            foreach (var (end, data) in _runs)
            {
                for (; i < end; i++)
                {
                    var x = i / Extent;
                    var y = i % Extent;
                    points[x, y] = new PathfindingBreadcrumb { Coordinates = new Vector2i(x, y), Data = data };
                }
            }

            return points;
        }
    }

    internal void SavePoints(PathfindingBreadcrumb[,] points)
    {
        _runs.Clear();
        var previous = points[0, 0].Data;
        for (var x = 0; x < Extent; x++)
        {
            for (var y = 0; y < Extent; y++)
            {
                var data = points[x, y].Data;
                if (previous.Equals(data))
                    continue;

                _runs.Add((x * Extent + y, previous));
                previous = data;
            }
        }

        _runs.Add((Extent * Extent, previous));
    }

    [ViewVariables]
    public Vector2i Origin;

    [ViewVariables]
    public readonly List<PathPoly>[] Polygons = new List<PathPoly>[SharedPathfindingSystem.ChunkSize * SharedPathfindingSystem.ChunkSize];

    /// <summary>
    /// The relevant polygon for this chunk's portals
    /// </summary>
    [ViewVariables]
    public readonly Dictionary<PathPortal, PathPoly> PortalPolys = new();

    /// <summary>
    /// This chunk's portals.
    /// </summary>
    [ViewVariables]
    public readonly List<PathPortal> Portals = new();

    public GridPathfindingChunk()
    {
        for (var x = 0; x < Polygons.Length; x++)
        {
            Polygons[x] = new List<PathPoly>(1);
        }
    }
}
