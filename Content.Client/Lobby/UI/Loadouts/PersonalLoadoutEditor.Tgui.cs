using Content.Shared.Clothing;
using System.Linq;
using Content.Client._DeepLagoon.WebUI;
using Content.Shared._DeepLagoon.Loadouts;
using Content.Shared.Preferences;
using Content.Shared.Preferences.Loadouts;
using Content.Shared.Roles;
using Content.Shared.Traits;
using Content.Shared.Inventory;
using Content.Shared._NF.Bank;

namespace Content.Client.Lobby.UI.Loadouts;

public sealed partial class PersonalLoadoutEditor
{
    public bool TguiMode;
    private static TguiSpriteImages _images => TguiSpriteImages.Shared;
    private TguiData? _categoryData;
    private TraitPrototype? _accessTrait;

    private bool _splitEquipment;

    internal (string? Slot, string? Hand) PreviewFilters => (_slotFilter?.Name, _handFilter);

    public void ResetTguiCache()
    {
        InvalidateTguiAvailability();
        _accessSettings = _previewSettings = null;
        _cachedTguiProfile = null;
        _categoryData = null;
        _equipmentJobs.Clear();
        _catalogueGroups = null;
        _personalGroups.Clear();
        _personalSlots = null;
        _accessTrait = null;
    }

    private TguiData EquipmentCategories(bool split)
    {
        if (_categoryData == null || _splitEquipment != split)
        {
            _splitEquipment = split;
            _categoryData = new TguiData().Array(split ? "equipmentCategories" : "categories",
                _prototypes.EnumeratePrototypes<PersonalLoadoutCategoryPrototype>().Select(category =>
                    new TguiData().String("id", category.ID).Bool("root", category.Root)
                        .String("name", _localization.TryGetString("loadout-category-" + category.ID, out var label) ? label : category.ID)
                        .Array("children", category.SubCategories.Select(sub => new TguiData().String("id", sub.Id)))));
            _accessTrait = _prototypes.EnumeratePrototypes<TraitPrototype>().FirstOrDefault(t =>
                !t.Disabled && t.Requirements.Any(r => r.Kind == TraitRequirementKind.RestrictedGear && !r.Inverted));
        }

        return _categoryData;
    }

    public IEnumerable<TguiData> CreateTguiSlots(EntityUid preview)
    {
        var inventory = _entities.System<InventorySystem>();
        if (!_entities.EntityExists(preview) || !inventory.TryGetSlots(preview, out var slots)) yield break;
        foreach (var slot in FilterPreviewSlots(slots)
                     .OrderBy(s => s.StrippingWindowPos.Y).ThenBy(s => s.StrippingWindowPos.X))
        {
            var layers = Array.Empty<TguiData>();
            var itemName = "";
            if (inventory.TryGetSlotEntity(preview, slot.Name, out var item))
            {
                layers = _images.EntityImages(item.Value).ToArray();
                if (_entities.TryGetComponent<MetaDataComponent>(item.Value, out var metadata))
                    itemName = metadata.EntityName;
            }
            // Layerless items, like empty slots, still need the fallback texture.
            var background = layers.Length == 0
                ? _images.Frame(new Robust.Shared.Utility.SpriteSpecifier.Texture(
                    new Robust.Shared.Utility.ResPath("Interface/Default/Slots/" + slot.TextureName + ".png"))) : "";
            yield return new TguiData().String("id", slot.Name).String("name", SlotLabel(slot))
                .Bool("selected", _slotFilter?.Name == slot.Name).String("item", itemName)
                .String("background", background).Array("images", layers);
        }
    }

    internal void ResetSlotFilters()
    {
        _slotFilter = null;
        _handFilter = null;
        _pendingSlotCategory = null;
        _cachedTguiState = null;
        UpdateSlotHighlights();
    }

    public bool SelectTguiSlot(EntityUid preview, string name)
    {
        var inventory = _entities.System<InventorySystem>();
        if (!inventory.TryGetSlots(preview, out var slots)) return false;
        var slot = FilterPreviewSlots(slots).FirstOrDefault(s => s.Name == name);
        if (slot == null) return false;
        _slotFilter = slot;
        _handFilter = null;
        // DeepLagoon: clicking a slot also pre-selects the catalogue category that fits it.
        _pendingSlotCategory = SlotCategory(slot.Name);
        // DeepLagoon: bumped on every slot click so the WebUI re-focuses the matching category.
        _slotFocus++;
        _cachedTguiState = null;
        UpdateSlotHighlights();
        SlotOpened?.Invoke();
        return true;
    }

    public bool RemoveTguiSlot(EntityUid preview, string name)
    {
        if (_profile == null || !_entities.EntityExists(preview)) return false;
        var inventory = _entities.System<InventorySystem>();
        if (!inventory.TryGetSlots(preview, out var slots)
            || !slots.Any(s => s.Name == name && (s.SlotFlags & (SlotFlags.PREVENTEQUIP | SlotFlags.POCKET | SlotFlags.SUITSTORAGE)) == 0)
            || !inventory.TryGetSlotEntity(preview, name, out var entity)
            || _entities.GetComponent<MetaDataComponent>(entity.Value).EntityPrototype is not { } item) return false;

        // Remember the empty slot even when the item came from mandatory/hidden
        // job defaults or base starting gear. Removing a selection alone would
        // allow validation or preview rebuilding to restore that gear.
        var personal = GetRole();
        foreach (var choices in personal.SelectedLoadouts.Values)
            choices.RemoveAll(c => _prototypes.TryIndex(c.Prototype, out var proto)
                && proto.PersonalItems.Any(id => id.Id == item.ID));
        var role = PreviewJobRole()?.Clone() ?? personal;
        role.UnequippedSlots.Add(name);
        _cachedTguiState = null;
        ProfileChanged?.Invoke(_profile.WithLoadout(personal).WithLoadout(role));
        return true;
    }

    private HumanoidCharacterProfile? _cachedTguiProfile;
    private string? _cachedTguiJob;
    private SlotDefinition? _cachedTguiSlot;
    private TguiData? _cachedTguiState;
    // DeepLagoon: bumped on every slot click so the WebUI re-focuses the matching category.
    private int _slotFocus;

    public bool HasTguiRoleCatalog(string job)
    {
        return _prototypes.TryIndex<JobPrototype>(job, out var prototype) && prototype.SetPreference
            && _prototypes.HasIndex<RoleLoadoutPrototype>(LoadoutSystem.GetJobPrototype(job));
    }

    private IEnumerable<TguiData> TguiTraitLinks(LoadoutPrototype item, HumanoidCharacterProfile profile)
    {
        foreach (var id in item.PersonalRequirements
                     .Where(requirement => requirement.Kind == "CharacterTraitRequirement" && !requirement.Inverted
                         && !requirement.Traits.Any(id => profile.TraitPreferences.Any(trait => trait.Id == id)))
                     .SelectMany(requirement => requirement.Traits).Distinct())
        {
            if (_prototypes.TryIndex<TraitPrototype>(id, out var trait) && !trait.Disabled)
                yield return new TguiData().String("id", id).String("name", Loc.GetString(trait.Name));
        }
    }

    private readonly record struct JobRowState(bool Chosen, bool Allowed, string? Reason,
        string? Color, string? Name, string? Description);

    private readonly Dictionary<JobEntry, (JobRowState State, string Json)> _jobRows = new();

    private bool JobItemEquipped(PersonalLoadoutSystem system, LoadoutPrototype item, SlotDefinition? target) =>
        target == null ? !system.HasUnequippedSlots(_profile!, _job, item)
            : !system.UnequippedSlots(_profile!, _job).Contains(target.Name);

    private IEnumerable<string> JobRows(RoleLoadout role, PersonalLoadoutSystem system, long currentCost,
        SlotDefinition? slot, bool quick = false)
    {
        var selected = new Dictionary<string, PersonalLoadoutCustomization?>();
        foreach (var group in role.SelectedLoadouts.Values)
            foreach (var choice in group)
                selected.TryAdd(choice.Prototype.Id, choice.Customization);

        foreach (var entry in _jobEntries)
        {
            var item = entry.Item;
            if (slot != null && !FitsJobSlot(item, slot)) continue;
            // Always evaluate availability on the current draft. Reuse only the JSON.
            var valid = CanSelectJob(role, entry, out var reason, currentCost, quick ? slot?.Name : null);
            var chosen = role.SelectedLoadouts.TryGetValue(entry.Group.ID, out var choices)
                && choices.Any(choice => choice.Prototype.Id == item.ID)
                && JobItemEquipped(system, item, quick ? slot : null);
            var custom = role.Customizations.GetValueOrDefault(item.ID) ?? selected.GetValueOrDefault(item.ID);
            var state = new JobRowState(chosen, valid, reason?.ToString(), custom?.Color, custom?.Name, custom?.Description);
            if (!_jobRows.TryGetValue(entry, out var row) || row.State != state)
            {
                var entity = item.PreviewEntity ?? item.DummyEntity ?? _entities.System<LoadoutSystem>().GetFirstOrNull(item);
                var points = item.PointsCost;
                var data = new TguiData().String("id", item.ID).String("group", entry.Group.ID).String("groupName", Loc.GetString(entry.Group.Name))
                    .String("name", JobItemName(item)).String("category", entry.Category).Bool("selected", chosen).Bool("allowed", valid).Bool("canSelect", valid || chosen)
                    .String("reason", state.Reason).Number("cost", points > 0 ? points : item.Price)
                    .Bool("costInPoints", points > 0).Number("min", entry.Group.MinLimit).Number("max", entry.Group.MaxLimit)
                    .Bool("canPaint", true).Bool("canRename", true).Bool("canDescribe", true)
                    .String("color", state.Color).String("customName", state.Name).String("description", state.Description)
                    .String("iconId", entity is {} id ? "item/" + id.Id : "");
                _jobRows[entry] = row = (state, data.ToString());
            }
            yield return row.Json;
        }
    }

    public TguiData CreateTguiState() => CreateTguiState(false);

    internal TguiData CreateTguiState(bool split)
    {
        if (_profile == null) return new TguiData();
        PrepareAccess(_profile);
        var system = _entities.System<PersonalLoadoutSystem>();
        var points = system.GetPoints(_session);
        if (_cachedTguiState != null && _splitEquipment == split && ReferenceEquals(_profile, _cachedTguiProfile)
            && _job == _cachedTguiJob && ReferenceEquals(_slotFilter, _cachedTguiSlot))
            return _cachedTguiState.Snapshot();
        _cachedTguiProfile = _profile;
        _cachedTguiJob = _job;
        _cachedTguiSlot = _slotFilter;
        PrepareJobCatalog();
        var role = GetRole();
        var budget = BudgetFor(role);
        if (_jobRole == null) _handFilter = null;
        var hand = _handFilter == null ? default :
            system.StartingHands(_profile).FirstOrDefault(candidate => candidate.Name == _handFilter);
        if (hand.Name == null)
            _handFilter = null;
        _profile.Loadouts.TryGetValue(PersonalLoadoutSystem.Role, out var draft);
        var rows = _handFilter == null ? PersonalRows(role, budget, _slotFilter) : Enumerable.Empty<string>();
        var payload = _pages.Build(EquipmentCategories(split), rows, split,
            _handFilter == null ? new PersonalPageSelection(role, draft, _slotFilter?.Name,
                _slotFilter?.SlotFlags ?? SlotFlags.NONE) : null);
        var data = split ? new TguiData() : payload;
        if (_accessTrait is { } access)
            data.String("specialTraitId", access.ID).String("specialTraitName", Loc.GetString(access.Name))
                .Bool("specialTraitSelected", _profile.TraitPreferences.Contains(access.ID));
        if (_handFilter != null && _jobRole != null)
            data.String("hand", HandLabel(hand.Location)).Array("handItems", CreateTguiHandChoices(_jobRole, role, _handFilter));
        var jobCost = _jobRole == null ? 0 : JobCost(_jobRole);
        data.Number("maxRoleNameLength", HumanoidCharacterProfile.MaxLoadoutNameLength);
        data.String("job", _job).String("roleName", _jobRole?.EntityName).Bool("customRoleName", _roleName.Visible)
            .String("balance", BankSystemExtensions.ToSpesoString(_profile.BankBalance))
            .String("cost", BankSystemExtensions.ToSpesoString(jobCost))
            .Number("points", Math.Max(0, points - budget.Spent)).Number("maxPoints", points)
            .String("slot", _slotFilter == null ? "" : SlotLabel(_slotFilter))
            .String("slotCategory", _pendingSlotCategory ?? "").Number("slotFocus", _slotFocus)
            .Array("jobs", _equipmentJobs.Select(id => new TguiData().String("id", id).String("name", _prototypes.Index<JobPrototype>(id).LocalizedName)));
        if (_jobRole != null && _handFilter == null)
            AddRows(payload, split ? "equipmentJobItems" : "jobItems", JobRows(_jobRole, system, jobCost, _slotFilter));
        else
            payload.Array(split ? "equipmentJobItems" : "jobItems", Array.Empty<TguiData>());
        if (_jobRole?.Points is { } jobPoints)
            data.Number("jobPoints", jobPoints).Number("maxJobPoints", _prototypes.Index(_jobRole.Role).Points!.Value);
        if (split)
            payload.Object("equipment", data);
        _cachedTguiState = payload.Snapshot();
        return payload;
    }

    public bool HandleTguiAction(string action, TguiActionData args)
    {
        if (_profile == null) return false;
        if (action == "all-slots") { ResetSlotFilters(); return true; }
        // More than one input can arrive before the next deferred web publication.
        // Never apply a second change to the previous role's selection.
        if (action != "job" && (_cachedTguiState == null || !ReferenceEquals(_profile, _cachedTguiProfile)
            || _job != _cachedTguiJob || AccessSettingsChanged()))
            PrepareJobCatalog();
        _cachedTguiState = null;
        if (action == "hand-select")
            return args.String("key") is { } handItem && EquipTguiHand(handItem, _handFilter);
        if (action == "remove-unavailable") { RemoveUnavailable(); return true; }
        if (action == "job")
        {
            if (args.String("value") is not {} job || !HasTguiRoleCatalog(job)) return false;
            JobChanged?.Invoke(job); return true;
        }
        if (action == "role-name")
        {
            if (_jobRole == null || !_roleName.Visible || args.String("value") is not {} name || name.Length > HumanoidCharacterProfile.MaxLoadoutNameLength) return false;
            _jobRole.EntityName = name; RoleNameChanged?.Invoke(_jobRole); return true;
        }
        if (args.String("id") is not {} id) return false;
        if (action is "paint" or "rename" or "heirloom")
        {
            var jobItem = args.String("jobItem") == "true";
            var entry = _jobEntries.FirstOrDefault(entry => entry.Item.ID == id && entry.Group.ID == args.String("group"));
            if (!_prototypes.TryIndex<LoadoutPrototype>(id, out var item) || (jobItem ? entry == null || _jobRole == null : item.PersonalItems.Count == 0)) return false;
            if (!_entities.System<PersonalLoadoutSystem>().HasAccess(item, _session)) return false;
            var target = jobItem ? _jobRole!.Clone() : GetRole();
            var custom = target.Customizations.GetValueOrDefault(id) ?? target.SelectedLoadouts.Values.SelectMany(items => items).FirstOrDefault(choice => choice.Prototype.Id == id)?.Customization ?? new PersonalLoadoutCustomization();
            var color = action == "paint" ? args.String("value") : custom.Color;
            if (!string.IsNullOrEmpty(color) && !Color.TryFromHex(color, out _)) return false;
            var updatedCustom = _entities.System<PersonalLoadoutSystem>().Sanitize(item, new PersonalLoadoutCustomization
            {
                Color = color, Name = action == "rename" ? args.String("name") : custom.Name,
                Description = action == "rename" ? args.String("description") : custom.Description,
                Heirloom = action == "heirloom" ? !custom.Heirloom : custom.Heirloom,
                Slot = custom.Slot,
            })!;
            target.Customizations[id] = updatedCustom;
            foreach (var group in target.SelectedLoadouts.Values)
                for (var i = 0; i < group.Count; i++)
                    if (group[i].Prototype.Id == id) group[i] = new Loadout { Prototype = id, Customization = updatedCustom };
            ProfileChanged?.Invoke(_profile.WithLoadout(target)); return true;
        }
        if (action == "job-select")
            return ToggleJob(id, args.String("group"), null);
        return action == "select" && _prototypes.TryIndex<LoadoutPrototype>(id, out var prototype)
            && prototype.PersonalItems.Count > 0 && TogglePersonal(prototype, _slotFilter);
    }

    private bool ToggleJob(string id, string? group, SlotDefinition? slot)
    {
        var entry = _jobEntries.FirstOrDefault(e => e.Item.ID == id && e.Group.ID == group);
        if (_profile == null || entry == null || _jobRole == null || slot != null && !FitsJobSlot(entry.Item, slot))
            return false;
        var role = _jobRole.Clone();
        var profile = _profile;
        var stored = role.SelectedLoadouts.TryGetValue(entry.Group.ID, out var choices) && choices.Any(choice => choice.Prototype.Id == id);
        var slotSystem = _entities.System<PersonalLoadoutSystem>();
        var chosen = stored && JobItemEquipped(slotSystem, entry.Item, slot);
        if (chosen)
        {
            // Removing one worn piece must not reset its whole mandatory kit.
            // Use the same empty-slot marker as the inventory's remove button.
            if (slot != null)
                role.UnequippedSlots.Add(slot.Name);
            else
                role.RemoveLoadout(entry.Group.ID, id, _prototypes);
        }
        else
        {
            if (!CanSelectJob(role, entry, out _, targetSlot: slot?.Name)) return false;
            profile = slotSystem.RemovePersonalConflicts(profile, entry.Item);
            if (!stored) role.AddLoadout(entry.Group.ID, id, _prototypes);
        }
        profile = profile.WithLoadout(role);
        if (!chosen) profile = slotSystem.RestoreEquipmentSlots(profile, _job, entry.Item, slot?.Name);
        ProfileChanged?.Invoke(profile);
        return true;
    }

    private bool TogglePersonal(LoadoutPrototype prototype, SlotDefinition? slot)
    {
        if (_profile == null) return false;
        var updated = GetRole();
        var selected = updated.SelectedLoadouts.Values.SelectMany(group => group)
            .FirstOrDefault(item => item.Prototype.Id == prototype.ID);
        var system = _entities.System<PersonalLoadoutSystem>();
        var chosen = selected != null && (slot == null ||
            system.PersonalSlot(_profile, prototype, selected.Customization?.Slot) == slot.Name);
        if (!chosen && (!system.CanUse(prototype, _profile, _job, _session, out _) ||
            !CanAffordPersonal(prototype, updated))) return false;
        Select(prototype, !chosen, updated, slot?.Name);
        return true;
    }
}
