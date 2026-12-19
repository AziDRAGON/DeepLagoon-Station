using Content.Client._DeepLagoon.Search; // DeepLagoon: fuzzy search
using System.Linq;
using System.Numerics;
using Content.Client.UserInterface.Controls;
using Content.Shared._DeepLagoon.Loadouts;
using Content.Shared._NF.Bank;
using Content.Shared._NF.Containers;
using Content.Shared.Clothing;
using Content.Shared.Preferences.Loadouts;
using Content.Shared.Roles;
using Content.Shared.Storage;
using Content.Shared.Tag;
using Content.Shared.Tools.Components;
using Content.Shared.Weapons.Melee;
using Content.Shared.Weapons.Ranged.Components;
using Robust.Client.GameObjects;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Client.UserInterface.CustomControls;
using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Client.Lobby.UI.Loadouts;

public sealed partial class PersonalLoadoutEditor
{
    private readonly OptionButton _jobSelector = new() { HorizontalExpand = true };
    private readonly List<string> _equipmentJobs = new();
    private readonly Label _jobBalance = new();
    private readonly Label _jobCost = new();
    private readonly Label _jobPoints = new();
    private readonly Label _jobCount = new();
    private readonly LineEdit _roleName = new() { HorizontalExpand = true };
    private readonly List<JobEntry> _jobEntries = new();
    private readonly Dictionary<(LoadoutGroupPrototype Group, LoadoutPrototype Item), JobEntry> _jobMetadata = new();
    private RoleLoadout? _jobRole;
    private sealed record JobEntry(LoadoutGroupPrototype Group, LoadoutPrototype Item, string Category);
    public event Action<string?>? JobChanged;
    public event Action<RoleLoadout>? RoleNameChanged;

    private void InitializeJobBrowser()
    {
        var header = new BoxContainer { HorizontalExpand = true };
        header.AddChild(new Label { Text = Loc.GetString("dl-loadout-job-equipment") });
        header.AddChild(_jobSelector);
        AddChild(header);
        AddChild(_jobBalance);
        AddChild(_jobCost);
        AddChild(_jobPoints);
        AddChild(_jobCount);
        _roleName.PlaceHolder = Loc.GetString("loadout-name-edit-label");
        _roleName.IsValid = text => text.Length <= Content.Shared.Preferences.HumanoidCharacterProfile.MaxLoadoutNameLength;
        AddChild(_roleName);
        _roleName.OnTextChanged += args =>
        {
            if (_refreshing || _jobRole == null)
                return;
            _jobRole.EntityName = args.Text;
            RoleNameChanged?.Invoke(_jobRole);
        };
        _jobSelector.OnItemSelected += args =>
        {
            _jobSelector.SelectId(args.Id);
            JobChanged?.Invoke(_equipmentJobs[args.Id]);
        };
    }

    private RoleLoadout? PreviewJobRole()
    {
        if (_profile == null)
            return null;
        if (_cachedTguiState != null && ReferenceEquals(_cachedTguiProfile, _profile)
            && _cachedTguiJob == _job && !AccessSettingsChanged())
            return _jobRole;
        return _prototypes.TryIndex<RoleLoadoutPrototype>(LoadoutSystem.GetJobPrototype(_job), out var role)
            ? ValidatedJobRole(role) : null;
    }

    private RoleLoadout ValidatedJobRole(RoleLoadoutPrototype prototype)
    {
        var role = LobbyUIController.PreviewLoadout(_profile!, prototype.ID, _session, _entities, _prototypes);
        role.EnsureValid(_profile!, _session, IoCManager.Instance!);
        return role;
    }

    private void PrepareJobCatalog()
    {
        _jobEntries.Clear();
        _jobRole = null;
        if (!TguiMode || _equipmentJobs.Count == 0)
        {
            _equipmentJobs.Clear();
            if (!TguiMode)
                _jobSelector.Clear();
            foreach (var job in _prototypes.EnumeratePrototypes<JobPrototype>().Where(j => j.SetPreference && _prototypes.HasIndex<RoleLoadoutPrototype>(LoadoutSystem.GetJobPrototype(j.ID))).OrderBy(j => j.LocalizedName))
            {
                var index = _equipmentJobs.Count;
                _equipmentJobs.Add(job.ID);
                if (TguiMode) continue;
                _jobSelector.AddItem(job.LocalizedName, index);
                if (job.ID == _job)
                    _jobSelector.SelectId(index);
            }
        }
        if (!TguiMode)
            _jobBalance.Text = Loc.GetString("frontier-loadout-balance", ("balance", BankSystemExtensions.ToSpesoString(_profile!.BankBalance)));
        _roleName.Visible = false;
        if (_prototypes.TryIndex<RoleLoadoutPrototype>(LoadoutSystem.GetJobPrototype(_job), out var proto))
        {
            _jobRole = ValidatedJobRole(proto);
            _roleName.Visible = proto.CanCustomizeName;
            if (!TguiMode)
                _roleName.Text = _jobRole.EntityName ?? string.Empty;
            foreach (var groupId in proto.Groups)
            {
                var group = _prototypes.Index(groupId);
                if (group.Hidden)
                    continue;
                var ids = group.Loadouts.Concat(group.Subgroups.SelectMany(id => _prototypes.Index(id).Loadouts)).Distinct();
                foreach (var id in ids)
                {
                    if (!_prototypes.TryIndex(id, out var item) || _jobRole.IsHidden(_profile!, _session, id, IoCManager.Instance!))
                        continue;
                    // The category can inspect several nested equipment prototypes.
                    // Visibility above still depends on the current draft.
                    if (!TguiMode || !_jobMetadata.TryGetValue((group, item), out var entry))
                    {
                        entry = new JobEntry(group, item, JobCategory(group, item));
                        if (TguiMode) _jobMetadata[(group, item)] = entry;
                    }
                    _jobEntries.Add(entry);
                }
            }
        }
        if (TguiMode)
            return;
        var cost = _jobRole == null ? 0 : JobCost(_jobRole);
        _jobCost.Text = Loc.GetString("frontier-loadout-cost", ("cost", BankSystemExtensions.ToSpesoString(cost)));
        _jobPoints.Visible = _jobRole?.Points != null;
        if (_jobRole?.Points is { } points)
            _jobPoints.Text = Loc.GetString("dl-loadout-job-points", ("points", points), ("max", _prototypes.Index(_jobRole.Role).Points!.Value));
        _jobCount.Text = Loc.GetString("dl-loadout-job-count", ("count", _jobEntries.Count));
    }

    private IEnumerable<JobEntry> FilteredJobEntries(string? category = null)
    {
        if (_profile == null || _jobRole == null)
            return Enumerable.Empty<JobEntry>();
        // DeepLagoon: fuzzy search; the category is applied after the text match, so the typo rule sees the whole list
        var entries = _jobEntries
            .Where(x => _slotFilter == null || FitsJobSlot(x.Item, _slotFilter))
            .Where(x => _showUnavailable.Pressed || _jobRole.SelectedLoadouts.TryGetValue(x.Group.ID, out var selected) && selected.Any(i => i.Prototype.Id == x.Item.ID) || CanSelectJob(_jobRole, x, out _));
        return FuzzySearch.Filter(entries.ToList(), _search.Text, x => JobItemName(x.Item), x => x.Item.ID)
            .Where(x => category == null || x.Category == category);
    }

    private int AddJobCards(GridContainer grid, string? category)
    {
        if (_jobRole == null || _profile == null)
            return 0;
        var selectedCount = 0;
        foreach (var entry in FilteredJobEntries(category).OrderBy(x => JobItemName(x.Item)))
        {
                var role = _jobRole;
                var item = entry.Item;
                var stored = role.SelectedLoadouts.TryGetValue(entry.Group.ID, out var choices) && choices.Any(x => x.Prototype.Id == item.ID);
                var selected = stored && !_entities.System<Content.Shared._DeepLagoon.Loadouts.PersonalLoadoutSystem>().HasUnequippedSlots(_profile, _job, item);
                var replacementProfile = _entities.System<Content.Shared._DeepLagoon.Loadouts.PersonalLoadoutSystem>().RemovePersonalConflicts(_profile, item);
                var valid = CanSelectJob(role, entry, out var reason);
                if (!_showUnavailable.Pressed && !valid && !selected)
                    continue;
                var title = JobItemName(item);
                var groupTitle = Loc.GetString(entry.Group.Name);
                var button = new Button { ToggleMode = true, Pressed = selected, Disabled = !valid && !selected, SetWidth = 156, MinHeight = 124, ToolTip = title + "\n" + groupTitle + "\n" + Loc.GetString("loadouts-min-limit", ("count", entry.Group.MinLimit)) + " / " + Loc.GetString("loadouts-max-limit", ("count", entry.Group.MaxLimit)) };
                if (!valid && reason != null)
                {
                    var tooltip = new Tooltip();
                    tooltip.SetMessage(reason);
                    button.TooltipSupplier = _ => tooltip;
                }
                var body = new BoxContainer { Orientation = LayoutOrientation.Vertical, Margin = new Thickness(4), MouseFilter = MouseFilterMode.Ignore };
                var entity = item.PreviewEntity ?? item.DummyEntity ?? _entities.System<LoadoutSystem>().GetFirstOrNull(item);
                if (entity is { } preview)
                    body.AddChild(new TextureRect { Texture = _entities.System<SpriteSystem>().GetPrototypeIcon(preview).Default, SetSize = new Vector2(48, 48), HorizontalAlignment = HAlignment.Center, Stretch = TextureRect.StretchMode.KeepAspectCentered, MouseFilter = MouseFilterMode.Ignore });
                body.AddChild(new RichTextLabel { Text = title, MaxWidth = 140, MinHeight = 36, MouseFilter = MouseFilterMode.Ignore });
                body.AddChild(new Label { Text = item.PointsCost > 0
                    ? Loc.GetString("dl-loadout-item-cost", ("cost", item.PointsCost))
                    : BankSystemExtensions.ToSpesoString(item.Price), MouseFilter = MouseFilterMode.Ignore });
                button.AddChild(body);
                button.OnPressed += _ =>
                {
                    if (button.Pressed)
                    {
                        if (!stored) role.AddLoadout(entry.Group.ID, item.ID, _prototypes);
                    }
                    else
                        role.RemoveLoadout(entry.Group.ID, item.ID, _prototypes);
                    var updated = (button.Pressed ? replacementProfile : _profile).WithLoadout(role);
                    if (button.Pressed)
                        updated = _entities.System<Content.Shared._DeepLagoon.Loadouts.PersonalLoadoutSystem>().RestoreEquipmentSlots(updated, _job, item);
                    ProfileChanged?.Invoke(updated);
                };
                grid.AddChild(button);
                if (selected)
                    button.SetPositionInParent(selectedCount++);
        }
        return selectedCount;
    }

    private long JobCost(RoleLoadout role)
    {
        var system = _entities.System<PersonalLoadoutSystem>();
        return role.SelectedLoadouts.Values.SelectMany(items => items).Sum(choice =>
            _prototypes.TryIndex(choice.Prototype, out var item) && !system.FullyUnequipped(item, role.UnequippedSlots)
                ? (long)Math.Max(0, item.Price)
                : 0);
    }

    private bool CanSelectJob(RoleLoadout role, JobEntry entry, out FormattedMessage? reason,
        long? currentCost = null, string? targetSlot = null)
    {
        var system = _entities.System<PersonalLoadoutSystem>();
        var profile = system.RemovePersonalConflicts(_profile!, entry.Item);
        // Shared validation rejects a whole kit overridden by personal clothing.
        // A quick choice must not discard that clothing in another unequipped slot.
        if (targetSlot != null && !ReferenceEquals(profile, _profile) && role.UnequippedSlots.Count > 0 &&
            system.GetSelections(_profile!).Any(choice => _prototypes.TryIndex(choice.Prototype, out var item) &&
                system.Conflicts(_profile!, item, entry.Item, choice.Customization?.Slot) &&
                system.PersonalSlot(_profile!, item, choice.Customization?.Slot) is { } slot &&
                slot != targetSlot && role.UnequippedSlots.Contains(slot)))
        {
            reason = FormattedMessage.FromUnformatted(Loc.GetString("dl-loadout-replaced"));
            return false;
        }

        if (targetSlot != null && role.UnequippedSlots.Count > 0 && entry.Item.PointsCost > 0)
        {
            // CanSelect restores the whole kit. Recalculate available points after
            // displacement and only restore the slot that ToggleJob will change.
            var trial = JobTrial(role, entry.Group, entry.Item, targetSlot);
            trial.SelectedLoadouts[entry.Group.ID].RemoveAll(choice => choice.Prototype.Id == entry.Item.ID);
            trial.EnsureValid(profile, _session, IoCManager.Instance!);
            if (!trial.IsValid(profile, _session, entry.Item.ID, IoCManager.Instance!, out reason))
                return false;
        }
        else if (!role.CanSelect(profile, _session, entry.Group.ID, entry.Item, IoCManager.Instance!, out reason))
            return false;

        if (!CanAffordJob(role, entry.Group, entry.Item, currentCost, targetSlot))
        {
            reason = FormattedMessage.FromUnformatted(Loc.GetString("dl-loadout-insufficient-balance"));
            return false;
        }

        reason = null;
        return true;
    }

    private bool CanAffordJob(RoleLoadout role, LoadoutGroupPrototype group, LoadoutPrototype item,
        long? currentCost = null, string? targetSlot = null)
    {
        if (group.MaxLimit < 1 || !role.SelectedLoadouts.TryGetValue(group.ID, out var choices))
            return false;
        if (item.Price <= 0)
            return true;

        // A restored slot may affect the cost of other groups. Keep the full
        // trial for that case and for actual clicks, including backpack actions.
        if (currentCost != null && role.UnequippedSlots.Count == 0)
            return ProjectedJobCost(currentCost.Value, group, choices, item, _prototypes) <= _profile!.BankBalance;

        return JobCost(JobTrial(role, group, item, targetSlot)) <= _profile!.BankBalance;
    }

    private RoleLoadout JobTrial(RoleLoadout role, LoadoutGroupPrototype group, LoadoutPrototype item, string? targetSlot)
    {
        var candidate = role.Clone();
        if (candidate.SelectedLoadouts[group.ID].All(choice => choice.Prototype.Id != item.ID))
            candidate.AddLoadout(group.ID, item.ID, _prototypes);

        var system = _entities.System<PersonalLoadoutSystem>();
        if (targetSlot != null)
            candidate.UnequippedSlots.Remove(targetSlot);
        else if (candidate.UnequippedSlots.Count > 0)
            candidate.UnequippedSlots.ExceptWith(system.EditableSlots(_profile!).Where(slot => system.UsesSlot(item, slot)).Select(slot => slot.Name));
        return candidate;
    }

    internal static long ProjectedJobCost(long current, LoadoutGroupPrototype group, List<Loadout> choices,
        LoadoutPrototype item, IPrototypeManager prototypes)
    {
        foreach (var choice in choices)
            if (choice.Prototype.Id == item.ID)
                return current;

        // AddLoadout evicts the oldest entries when a group is full. Only
        // this group's contribution changes if no equipment slots are empty.
        var displaced = Math.Max(0, choices.Count + 1 - group.MaxLimit);
        for (var i = 0; i < displaced; i++)
            if (prototypes.TryIndex(choices[i].Prototype, out var old))
                current -= Math.Max(0, old.Price);
        return current + Math.Max(0, item.Price);
    }

    private string JobCategory(LoadoutGroupPrototype group, LoadoutPrototype item)
    {
        _prototypes.TryIndex(item.StartingGear, out var gear);
        if (GearHasWeapon(item) || gear != null && GearHasWeapon(gear))
            return "Weapons";
        if (group.Name.Id is "loadout-group-trinkets" or "loadout-group-contractor-trinkets")
            return "Trinkets";

        return (item.Equipment.Keys.FirstOrDefault() ?? gear?.Equipment.Keys.FirstOrDefault()) switch
        {
            "jumpsuit" => "Uniform",
            "outerclothing" => "Outer",
            "shoes" => "Shoes",
            "gloves" => "Hands",
            "head" or "ears" or "helmetcover" or "helmetattachment" => "Head",
            "eyes" => "Eyes",
            "mask" or "balaclava" => "Mask",
            "neck" or "armbandright" or "armbandleft" => "Neck",
            "back" => "Backpacks",
            "belt" => "Belt",
            _ => "Items",
        };
    }

    private bool GearHasWeapon(IEquipmentLoadout gear)
    {
        return gear.Inhand.Any(IsWeapon) || gear.Storage.Values.Any(items => items?.Any(IsWeapon) == true) ||
               gear.Equipment.Values.Any(IsWeapon);
    }

    private string PersonalCategory(LoadoutPrototype item)
    {
        return item.PersonalCategory == "JobsSecurityWeapons" || item.PersonalItems.Any(IsWeapon)
            ? "Weapons"
            : item.PersonalCategory;
    }

    private bool IsWeapon(EntProtoId id)
    {
        if (!_prototypes.TryIndex(id, out var entity))
            return false;

        if (entity.TryGetComponent<TagComponent>(out var tags) && _entities.System<TagSystem>().HasTag(tags, "ToySidearm"))
            return false;

        if (entity.TryGetComponent<GunComponent>(out _) || entity.TryGetComponent<WeaponCaseInsertableComponent>(out _) ||
            entity.TryGetComponent<MeleeWeaponComponent>(out var melee) && !melee.Hidden && !entity.TryGetComponent<ToolComponent>(out _))
            return true;

        if (!entity.TryGetComponent<StorageComponent>(out _))
            return false;

        var parents = _prototypes.EnumerateAllParents<EntityPrototype>(entity.ID, includeSelf: true).Select(parent => parent.id).ToHashSet();
        return parents.Contains("WeaponCaseLong") && !parents.Contains("WeaponCaseShortDocuments");
    }

    private string JobItemName(LoadoutPrototype item) => string.IsNullOrWhiteSpace(item.Name) ? _entities.System<LoadoutSystem>().GetName(item) : item.Name;

    private bool FitsJobSlot(LoadoutPrototype item, Content.Shared.Inventory.SlotDefinition slot)
    {
        if (item.Equipment.ContainsKey(slot.Name))
            return true;
        return _prototypes.TryIndex(item.StartingGear, out var gear) && gear.Equipment.ContainsKey(slot.Name);
    }
}
