using System.Linq;
using Content.Shared._DeepLagoon.Voyages;
using NUnit.Framework;

namespace Content.Tests.Client;

public sealed class VoyageVisibilityTests
{
    [Test]
    public void DeepSectorWindowStaysBoundedAndRoutesRemainNavigable()
    {
        var graph = new VoyageRouteModel();
        graph.SetGalaxy(92173, System.Guid.NewGuid());
        var originalSystems = graph.Systems.Count;
        var originalLanes = graph.Lanes.Count;
        var known = graph.Systems.Select(n => n.Id).ToArray();
        foreach (var depth in new long[] { 2, 3, 100, 10000000000 })
        {
            graph.Apply(new VoyageSnapshot
            {
                Seed = graph.Seed, Cycle = graph.Cycle, Known = known,
                Frontier = Enumerable.Range(0, VoyageGalaxy.PerRing).ToDictionary(i => i, _ => depth),
            });
            Assert.That(graph.Systems.Count, Is.EqualTo(originalSystems + 24));
            Assert.That(graph.Lanes.Count, Is.EqualTo(originalLanes + 24));
            foreach (var node in graph.Systems.Skip(originalSystems))
            {
                Assert.That(graph.SurveyPath(node.Id).Length, Is.InRange(2, originalSystems + 1));
                Assert.That(graph.Systems.Where(other => other.Id != node.Id)
                    .All(other => System.Numerics.Vector2.Distance(node.Position, other.Position) >= 259.99f), Is.True);
            }
        }
    }

    [Test]
    public void FogRevealsOnlyOneFrontierHopAndExpandsAfterExploration()
    {
        var graph = new VoyageRouteModel();
        graph.Systems.Clear(); graph.Lanes.Clear();
        graph.Systems.AddRange(new[] {
            new VoyageDestination("home", "Home", default, "", "", true, []),
            new VoyageDestination("near", "Near", default, "", "", false, []),
            new VoyageDestination("far", "Far", default, "", "", false, []),
            new VoyageDestination("edge", "Edge", default, "", "", false, []) });
        graph.Lanes.AddRange(new[] { new VoyageLane("home", "near", 1), new VoyageLane("near", "far", 1), new VoyageLane("far", "edge", 1) });
        Assert.That(VoyageVisibility.VisibleSystems(graph), Is.EquivalentTo(new[] { "home", "near" }));
        graph.Systems[1] = graph.Systems[1] with { Known = true };
        Assert.That(VoyageVisibility.VisibleSystems(graph), Is.EquivalentTo(new[] { "home", "near", "far" }));
        Assert.That(VoyageVisibility.VisibleSystems(graph, "far"), Does.Contain("edge"));
    }
}
