using Content.Server.NPC.Pathfinding;
using Content.Shared.NPC;
using NUnit.Framework;
using Robust.Shared.Maths;

namespace Content.Tests._DeepLagoon;

[TestFixture]
public sealed class NavigationSnapshotTests
{
    [Test]
    public void ReusedBufferPreservesCoordinatesCollisionAndDamage()
    {
        const int extent = GridPathfindingChunk.Extent;
        var chunk = new GridPathfindingChunk();
        var points = new PathfindingBreadcrumb[extent, extent];
        foreach (var period in new[] { 1, 3, extent - 1, extent, extent * extent })
        {
            for (var x = 0; x < extent; x++)
            for (var y = 0; y < extent; y++)
            {
                var run = (x * extent + y) / period;
                points[x, y] = new PathfindingBreadcrumb(new Vector2i(x, y), run / 4, run / 8,
                    run % 2 * 0.25f, (run & 2) == 0 ? PathfindingBreadcrumbFlag.Space : PathfindingBreadcrumbFlag.Door);
            }

            chunk.SavePoints(points);
            var expected = (PathfindingBreadcrumb[,]) points.Clone();
            System.Array.Clear(points);
            Assert.That(chunk.Points, Is.EqualTo(expected));
        }
    }
}
