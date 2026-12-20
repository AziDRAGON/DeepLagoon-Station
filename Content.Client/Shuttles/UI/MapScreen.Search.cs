using System.Linq;
using Content.Shared.Pinpointer;
using Content.Shared.Shuttles.Components;
using Content.Shared.Shuttles.UI.MapObjects;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Map;

namespace Content.Client.Shuttles.UI;

public sealed partial class MapScreen
{
    private readonly Dictionary<Control, IMapObject> _destinationRows = new();
    private readonly Dictionary<MapId, Collapsible> _destinationGroups = new();
    private readonly Dictionary<EntityUid, string> _destinationPlaces = new();
    private LineEdit _destinationSearch = default!;
    private string _destinationFilter = "";

    private void InitializeDestinationLayout()
    {
        var previous = GetChild(1);
        var column = new BoxContainer { Orientation = LayoutOrientation.Vertical, MinWidth = 280, MaxWidth = 280, VerticalExpand = true };
        void Move(Control child, Control parent)
        {
            child.Orphan(); child.VerticalExpand = false; parent.AddChild(child);
        }
        Move(MapDisplayLabel, column);
        Move(MapFTLState, column);
        Move(FTLBar, column);
        var buttons = new GridContainer { Columns = 2, HorizontalExpand = true };
        foreach (var button in new[] { MapBeaconsButton, MapFTLButton, MapAutopilotButton, MapRebuildButton }) Move(button, buttons);
        column.AddChild(buttons);
        Move(FinishExpeditionButton, column);
        _destinationSearch = new LineEdit { PlaceHolder = Loc.GetString("shuttle-map-search"), HorizontalExpand = true };
        _destinationSearch.OnTextChanged += ev => SetDestinationFilter(ev.Text);
        column.AddChild(_destinationSearch);
        var scroll = new ScrollContainer { HScrollEnabled = false, HorizontalExpand = true, VerticalExpand = true };
        Move(HyperspaceDestinations, scroll);
        HyperspaceDestinations.HorizontalExpand = true;
        column.AddChild(scroll);
        previous.Orphan(); previous.Dispose();
        AddChild(column);
    }

    private void RefreshDestinationPlaces()
    {
        _destinationPlaces.Clear();
        var beacons = _entManager.EntityQueryEnumerator<NavMapBeaconComponent, TransformComponent>();
        while (beacons.MoveNext(out _, out var beacon, out var xform))
        {
            if (!beacon.Enabled || xform.GridUid is not { } grid || string.IsNullOrWhiteSpace(beacon.Text)) continue;
            _destinationPlaces[grid] = _destinationPlaces.GetValueOrDefault(grid, "") + "\n" + beacon.Text;
        }
    }

    private string DestinationPlaces(IMapObject obj)
    {
        if (obj is not GridMapObject grid || !_destinationPlaces.TryGetValue(grid.Entity, out var places)) return "";
        if (grid.Entity != _shuttleEntity && _entManager.TryGetComponent<IFFComponent>(grid.Entity, out var iff) &&
            (iff.Flags & (IFFFlags.Hide | IFFFlags.HideLabel | IFFFlags.HideLabelAlways)) != 0) return "";
        if (!_entManager.TryGetComponent<MetaDataComponent>(grid.Entity, out var metadata) || metadata.EntityName != obj.Name) return "";
        // Only department names of an already visible grid participate in this search.
        if (places.Contains("мед", StringComparison.OrdinalIgnoreCase) || places.Contains("госпитал", StringComparison.OrdinalIgnoreCase) ||
            places.Contains("medical", StringComparison.OrdinalIgnoreCase) || places.Contains("medbay", StringComparison.OrdinalIgnoreCase) ||
            places.Contains("hospital", StringComparison.OrdinalIgnoreCase)) places += "\nМЦ / медцентр / больница / госпиталь / hospital";
        return places.Trim();
    }

    private string DestinationDescription(IMapObject obj) => string.Join(" · ", DestinationPlaces(obj).Split('\n')
        .Where(p => p.Contains(_destinationFilter, StringComparison.CurrentCultureIgnoreCase)).Take(3));

    private bool MatchesDestination(IMapObject obj) => _destinationFilter.Length == 0 ||
        obj.Name.Contains(_destinationFilter, StringComparison.CurrentCultureIgnoreCase) ||
        DestinationPlaces(obj).Contains(_destinationFilter, StringComparison.CurrentCultureIgnoreCase);

    private void SetDestinationFilter(string text)
    {
        _destinationFilter = text.Trim()[..Math.Min(text.Trim().Length, 128)];
        if (_destinationSearch.Text != text) _destinationSearch.Text = text;
        ApplyDestinationFilter();
    }

    private void ApplyDestinationFilter()
    {
        foreach (var (row, obj) in _destinationRows)
        {
            row.Visible = MatchesDestination(obj);
            row.ToolTip = _destinationFilter.Length == 0 ? null : DestinationDescription(obj);
        }
        foreach (var (id, group) in _destinationGroups)
        {
            group.Visible = _destinationFilter.Length == 0 || _mapHeadings[id].Children.Any(c => c.Visible);
            if (_destinationFilter.Length > 0 && group.Visible) group.BodyVisible = true;
        }
    }
}
