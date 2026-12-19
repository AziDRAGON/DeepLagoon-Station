using System.Linq;
using System.Threading.Tasks;
using Content.Server.Database;
using Content.Shared.Database;

namespace Content.Server._DeepLagoon.Voyages;

public sealed partial class SectorExpeditionSystem
{
    private readonly HashSet<string> _retiringSectors = new();
    private bool _frontierBusy;
    private TimeSpan _nextFrontier;
    private int _nextBranch;

    private void UpdateFrontier()
    {
        if (_frontierBusy || _timing.RealTime < _nextFrontier) return;
        _nextFrontier = _timing.RealTime + TimeSpan.FromSeconds(5);
        var world = _voyages.WorldSnapshot;
        for (var i = 0; i < SectorTravelRules.Branches; i++)
        {
            var branch = (_nextBranch + i) % SectorTravelRules.Branches;
            var depth = world.Frontier.GetValueOrDefault(branch);
            var current = SectorTravelRules.Node(branch, depth);
            if (!world.Research.TryGetValue(current, out var research) ||
                research.Completed.Count < SectorTravelRules.PlanetCount(current, world.Seed)) continue;
            var old = depth < 2 ? null : SectorTravelRules.Node(branch, depth - 1);
            if (old != null && !CanRetireSector(old)) continue;
            _nextBranch = (branch + 1) % SectorTravelRules.Branches;
            _ = AdvanceFrontier(world, branch, depth, old);
            return;
        }
    }

    private bool CanRetireSector(string sector)
    {
        if (_trips.Values.Any(t => t.Sector == sector) || _departures.ContainsValue(sector) ||
            _researchClaims.Values.Any(c => c.Sector == sector) || _orbits.Values.Any(o => o.Sector == sector) ||
            _planetLaunching.Any(k => k.Sector == sector) || _planetCapture?.Key.Sector == sector ||
            _planetRestore?.Key.Sector == sector || _pendingAutoOrders.Values.Any(o => o.Sector == sector) ||
            _completions.Values.Any(c => c.Visits.Any(v => v.Sector == sector))) return false;

        // Only retire maps after the normal hibernation pipeline has checked for
        // players, arriving ships, external references and pending settlements.
        return !_planetMaps.Keys.Any(k => k.Sector == sector) &&
            !_sleepingPlanets.Any(p => p.Key.Sector == sector && Exists(p.Value.RetiringMap));
    }

    private async Task AdvanceFrontier(VoyageWorld world, int branch, long depth, string? old)
    {
        _frontierBusy = true;
        if (old != null) _retiringSectors.Add(old);
        try
        {
            if (!await _db.AdvanceSectorFrontierAsync(world.Cycle, branch, depth, Now) ||
                _voyages.WorldSnapshot.Cycle != world.Cycle) return;
            if (old != null)
            {
                foreach (var key in _sleepingPlanets.Keys.Where(k => k.Sector == old).ToArray())
                    if (_sleepingPlanets.Remove(key, out var snapshot)) DeletePlanetSnapshotLater(snapshot);
                _createdPlanets.RemoveWhere(k => k.Sector == old);
            }
            await _voyages.RefreshGalaxy();
            RequestResearchRefresh();
        }
        catch (Exception e) { Log.Warning($"Sector frontier {branch}/{depth} deferred: {e.Message}"); }
        finally
        {
            if (old != null) _retiringSectors.Remove(old);
            _frontierBusy = false;
        }
    }
}
