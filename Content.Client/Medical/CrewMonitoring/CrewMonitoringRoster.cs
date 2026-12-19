using System.Linq;
using Content.Client._DeepLagoon.Search;
using Content.Shared.Medical.SuitSensor;

namespace Content.Client.Medical.CrewMonitoring;

/// <summary>Presentation only. The monitor has no information about who controls a body.</summary>
internal sealed class CrewMonitoringRoster
{
    private readonly HashSet<SuitSensorStatus> _group = new();
    private List<SuitSensorStatus> _ordered = new();
    public int GroupCount => _group.Count;

    public void Update(List<SuitSensorStatus> sensors, string unknownName, string unknownJob)
    {
        _ordered = sensors.OrderBy(s => s.Job).ThenBy(s => s.Name).ToList();
        _group.Clear();
        foreach (var sensor in sensors)
        {
            // Binary sensors cannot rule out critical condition. Require explicit undamaged vitals.
            if (sensor.IsAlive && sensor.TotalDamage == 0 && sensor.TotalDamageThreshold is > 0 &&
                sensor.JobIcon == "JobIconNoId" && sensor.JobDepartments.Count == 0 &&
                sensor.Name == unknownName && sensor.Job == unknownJob)
                _group.Add(sensor);
        }
    }

    public IReadOnlyList<SuitSensorStatus> VisibleRows(bool collapsed, string search)
    {
        if (!string.IsNullOrWhiteSpace(search))
            return _ordered.Where(s => Matches(s, search)).ToList();

        return collapsed && GroupCount > 0
            ? _ordered.Where(s => !_group.Contains(s)).ToList()
            : _ordered;
    }

    public static Dictionary<string, List<SuitSensorStatus>> GroupByDepartment(
        IReadOnlyList<SuitSensorStatus> rows, string pmc, out List<SuitSensorStatus> unassigned)
    {
        var groups = new Dictionary<string, List<SuitSensorStatus>>();
        unassigned = new List<SuitSensorStatus>();
        foreach (var row in rows)
        {
            var departments = row.JobDepartments;
            if (departments.Count == 0)
                unassigned.Add(row);
            else if (row.JobIcon == "JobIconMercenary" && departments.Contains(pmc))
                Add(pmc, row);
            else
            {
                foreach (var department in departments)
                    Add(department, row);
            }
        }

        return groups;

        void Add(string department, SuitSensorStatus row)
        {
            if (!groups.TryGetValue(department, out var group))
                groups.Add(department, group = new List<SuitSensorStatus>());

            // Multiple department IDs can have the same localized label.
            if (group.Count == 0 || group[^1] != row)
                group.Add(row);
        }
    }

    public bool IsGrouped(NetEntity uid) => _group.Any(s => s.SuitSensorUid == uid);

    public bool MatchesSearch(NetEntity uid, string search) =>
        string.IsNullOrWhiteSpace(search) || _ordered.Any(s => s.SuitSensorUid == uid && Matches(s, search));

    private static bool Matches(SuitSensorStatus sensor, string search) =>
        FuzzySearch.Contains(sensor.Name, search) || FuzzySearch.Contains(sensor.Job, search);
}
