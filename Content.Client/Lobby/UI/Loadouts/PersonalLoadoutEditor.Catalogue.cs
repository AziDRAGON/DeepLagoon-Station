using System.Linq;
using Content.Client._DeepLagoon.WebUI;
using Content.Shared._DeepLagoon.DiscordLink;
using Content.Shared._DeepLagoon.Loadouts;
using Content.Shared.CCVar;
using Content.Shared.Inventory;
using Content.Shared.Preferences;
using Content.Shared.Preferences.Loadouts;
using Robust.Shared.Configuration;
using Robust.Shared.Localization;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;

namespace Content.Client.Lobby.UI.Loadouts;

public sealed partial class PersonalLoadoutEditor
{
    [Dependency] private IConfigurationManager _configuration = default!;
    [Dependency] private ILocalizationManager _localization = default!;

    // CanUse reads the character, job, session privileges, replicated CVars and playtime.
    // LobbyUIController forwards playtime updates through RefreshTguiRequirements.
    private readonly record struct AccessSettings(ICommonSession? Session, string? Culture, int Tier,
        bool Rewards, int Points, bool Enabled, bool RestrictedGear, bool Traits, int TraitPoints, int TraitLimit);

    private AccessSettings CurrentAccess()
    {
        var rewards = _entities.System<SharedDiscordBoostSystem>();
        return new AccessSettings(_session, _localization.DefaultCulture?.Name, rewards.GetSupporterTier(_session),
            rewards.HasDiscordRewardAccess(_session), _entities.System<PersonalLoadoutSystem>().GetPoints(_session),
            _configuration.GetCVar(CCVars.PersonalLoadoutsEnabled), _configuration.GetCVar(CCVars.RestrictedGearEnabled),
            _configuration.GetCVar(CCVars.GameTraitsEnabled), _configuration.GetCVar(CCVars.GameTraitsDefaultPoints),
            _configuration.GetCVar(CCVars.GameTraitsMax));
    }

    private AccessSettings? _accessSettings;
    private HumanoidCharacterProfile? _accessProfile;
    private string? _accessJob;
    private LoadoutPrototype[][]? _catalogueGroups;
    private readonly Dictionary<string, LoadoutGroupPrototype> _personalGroups = new();
    private readonly Dictionary<LoadoutPrototype, (bool Allowed, string Reason)> _access = new();
    private readonly Dictionary<LoadoutPrototype, (RowState State, string Json)> _rows = new();
    private readonly EquipmentPages _pages = new();

    private AccessSettings? _previewSettings;

    internal bool AccessSettingsChanged() => _accessSettings != CurrentAccess();
    internal bool PreviewSettingsChanged() => _previewSettings != CurrentAccess();

    internal bool UpdatePreviewSettings()
    {
        var current = CurrentAccess();
        var changed = _previewSettings != null && _previewSettings != current;
        _previewSettings = current;
        return changed;
    }

    internal void InvalidateTguiAvailability()
    {
        _cachedTguiState = null;
        _accessProfile = null;
        _access.Clear();
        _rows.Clear();
        _jobRows.Clear();
        _jobMetadata.Clear();
        _pages.Reset();
        _backpackPreviewProfile = null;
        _backpackState = null;
        _backpackChoices.Clear();
    }

    internal static bool SamePersonalRequirements(HumanoidCharacterProfile a, HumanoidCharacterProfile b)
        => a.Species == b.Species && a.Sex == b.Sex && a.Gender == b.Gender && a.Age == b.Age
           && a.Company == b.Company && a.Appearance.Height == b.Appearance.Height
           && a.Appearance.Width == b.Appearance.Width && a.TraitPreferences.SetEquals(b.TraitPreferences);

    private void PrepareAccess(HumanoidCharacterProfile profile)
    {
        var settings = CurrentAccess();
        if (_accessSettings?.Culture != settings.Culture)
        {
            _categoryData = null;
            _equipmentJobs.Clear();
        }
        if (_accessProfile == null || _accessProfile.Species != profile.Species)
            _catalogueGroups = null;
        if (_accessSettings != settings || _accessJob != _job || _accessProfile == null
            || !SamePersonalRequirements(_accessProfile, profile))
            InvalidateTguiAvailability();
        _accessSettings = settings;
        _accessProfile = profile;
        _accessJob = _job;
    }

    private (bool Allowed, string Reason) AccessFor(LoadoutPrototype item)
    {
        if (!_access.TryGetValue(item, out var access))
        {
            var allowed = CanUsePersonal(item, out var reason);
            _access[item] = access = (allowed, reason);
        }
        return access;
    }

    private IEnumerable<LoadoutPrototype> PersonalCatalogue(bool handsOnly = false)
    {
        var system = _entities.System<PersonalLoadoutSystem>();
        _catalogueGroups ??= system.CatalogueGroups(_profile!, _session).Select(group => group.ToArray()).ToArray();
        // Selection breaks ties between eligible variants and must use the original draft, not GetRole().
        var selected = system.GetSelections(_profile!).Select(choice => choice.Prototype.Id).ToHashSet();
        foreach (var group in _catalogueGroups)
        {
            if (handsOnly && !group.Any(item => item.PersonalInhand))
                continue;
            yield return group.Length == 1 ? group[0] :
                PersonalLoadoutSystem.CatalogueVariant(group, selected, item => AccessFor(item).Allowed);
        }
    }

    private void EnsurePersonalGroups()
    {
        if (_personalGroups.Count == 0)
        {
            foreach (var id in _prototypes.Index<RoleLoadoutPrototype>(PersonalLoadoutSystem.Role).Groups)
            {
                var group = _prototypes.Index(id);
                foreach (var item in group.Loadouts)
                    _personalGroups.TryAdd(item.Id, group);
            }
        }
    }

    private PersonalBudget BudgetFor(RoleLoadout role)
    {
        EnsurePersonalGroups();
        return new PersonalBudget(role, _personalGroups, _prototypes, _entities.System<PersonalLoadoutSystem>().GetPoints(_session));
    }

    // Only the first fresh candidate in a full group needs a trial AddLoadout. Other new
    // choices in that group displace exactly the same selections, regardless of their cost.
    internal sealed class PersonalBudget
    {
        private readonly RoleLoadout _role;
        private readonly IReadOnlyDictionary<string, LoadoutGroupPrototype> _groups;
        private readonly IPrototypeManager _prototypes;
        private readonly int _points;
        private readonly Dictionary<string, int> _afterRemoval = new();
        public readonly Dictionary<string, Loadout> Selected;
        public readonly int Spent;

        public PersonalBudget(RoleLoadout role, IReadOnlyDictionary<string, LoadoutGroupPrototype> groups,
            IPrototypeManager prototypes, int points)
        {
            _role = role;
            _groups = groups;
            _prototypes = prototypes;
            _points = points;
            Selected = role.SelectedLoadouts.Values.SelectMany(group => group).ToDictionary(item => item.Prototype.Id);
            Spent = Selected.Values.Sum(item => prototypes.Index(item.Prototype).PersonalCost);
        }

        public bool CanAfford(LoadoutPrototype item)
        {
            if (!_groups.TryGetValue(item.ID, out var group))
                return false;
            if (Selected.ContainsKey(item.ID))
                return Spent <= _points;
            var cost = Spent;
            if (_role.SelectedLoadouts[group.ID].Count >= group.MaxLimit && !_afterRemoval.TryGetValue(group.ID, out cost))
            {
                var candidate = _role.Clone();
                candidate.AddLoadout(group.ID, item.ID, _prototypes);
                cost = candidate.SelectedLoadouts.Values.SelectMany(items => items)
                    .Sum(choice => _prototypes.Index(choice.Prototype).PersonalCost) - item.PersonalCost;
                _afterRemoval.Add(group.ID, cost);
            }
            return checked(cost + item.PersonalCost) <= _points;
        }
    }

    private readonly record struct RowState(bool Chosen, bool Affordable, bool Heirloom,
        string? Color, string? Name, string? Description);

    private IEnumerable<string> PersonalRows(RoleLoadout role, PersonalBudget budget, SlotDefinition? slot)
    {
        var system = _entities.System<PersonalLoadoutSystem>();
        foreach (var item in PersonalCatalogue())
        {
            if (slot != null && !FitsSlot(item, slot))
                continue;
            var (allowed, reason) = AccessFor(item);
            budget.Selected.TryGetValue(item.ID, out var choice);
            var custom = choice?.Customization ?? role.Customizations.GetValueOrDefault(item.ID);
            var chosen = choice != null && (slot == null ||
                system.PersonalSlot(_profile!, item, choice.Customization?.Slot) == slot.Name);
            var state = new RowState(chosen, !allowed || chosen || budget.CanAfford(item),
                choice?.Customization?.Heirloom ?? false, custom?.Color, custom?.Name, custom?.Description);
            if (!_rows.TryGetValue(item, out var row) || row.State != state)
            {
                if (!state.Affordable)
                {
                    allowed = false;
                    reason = Loc.GetString("dl-loadout-insufficient-points");
                }
                var donor = DonorCategoryOf(item);
                var donorText = donor == DonorCategory.Boosty ? Loc.GetString("dl-loadout-donor-boosty", ("tier", item.PersonalDonorTier))
                    : donor == DonorCategory.DiscordBoost ? Loc.GetString("dl-loadout-donor-discord") : "";
                var data = new TguiData().String("id", item.ID).String("name", _prototypes.Index(item.PersonalItems[0]).Name)
                    .String("category", PersonalCategory(item)).Bool("selected", chosen).Bool("allowed", allowed)
                    .Bool("canSelect", chosen || allowed)
                    .Bool("special", item.PersonalRequirements.Any(r => r.Kind == "CharacterTraitRequirement" && !r.Inverted))
                    .Array("traitLinks", !allowed && !chosen ? TguiTraitLinks(item, _profile!) : Enumerable.Empty<TguiData>())
                    .String("reason", reason).String("donor", donorText).Number("cost", item.PersonalCost)
                    .Bool("canPaint", true).Bool("canRename", true).Bool("canDescribe", true)
                    .Bool("canHeirloom", item.PersonalHeirloom).Bool("heirloom", state.Heirloom)
                    .String("color", state.Color).String("customName", state.Name).String("description", state.Description)
                    .String("iconId", "item/" + item.PersonalItems[0].Id);
                _rows[item] = row = (state, data.ToString());
            }
            yield return row.Json;
        }
    }

    // Both versions matter: raw selections break ties between equivalent variants,
    // while validated choices control the budget, customization and selected state.
    internal readonly record struct PersonalPageSelection(RoleLoadout Validated, RoleLoadout? Draft,
        string? Slot, Content.Shared.Inventory.SlotFlags Flags);

    // TguiData patches compare top-level fields. Retain the encoded strings for unchanged
    // pages so a click normally replaces only the 64 rows around the changed selection.
    internal sealed class EquipmentPages
    {
        internal const int PageSize = 64;
        private readonly List<string> _rows = new();
        private TguiData? _payload;
        private PersonalPageSelection? _selection;

        public void Reset()
        {
            _payload = null;
            _selection = null;
            _rows.Clear();
        }

        public TguiData Build(TguiData categories, IEnumerable<string> rows, bool split, PersonalPageSelection? selection = null)
        {
            if (!split)
                return categories.Snapshot().Array("items", b => b.Append(string.Join(',', rows)));

            // Role-only changes leave the entire personal catalogue intact. Access,
            // species, job and prototype changes invalidate these pages before Build.
            if (selection != null && _payload != null && _selection == selection)
                return _payload.Snapshot();

            var oldCount = _rows.Count;
            var count = 0;
            var changes = new HashSet<int>();
            foreach (var row in rows)
            {
                if (count >= oldCount)
                    _rows.Add(row);
                else if (!ReferenceEquals(_rows[count], row))
                {
                    changes.Add(count / PageSize);
                    _rows[count] = row;
                }
                count++;
            }
            if (count < oldCount)
                _rows.RemoveRange(count, oldCount - count);

            // Start from categories alone when filtering. Old page keys must be absent
            // so that PatchFrom emits removedData, including when switching to a hand.
            var rebuild = oldCount != count || _payload == null;
            var result = rebuild ? categories.Snapshot().Number("equipmentItemCount", count) : _payload!.Snapshot();
            for (var start = 0; start < count; start += PageSize)
            {
                var page = start / PageSize;
                if (!rebuild && !changes.Contains(page))
                    continue;
                result.Array("equipmentItems" + page, builder =>
                {
                    var end = Math.Min(start + PageSize, count);
                    for (var i = start; i < end; i++)
                    {
                        if (i != start)
                            builder.Append(',');
                        builder.Append(_rows[i]);
                    }
                });
            }
            _selection = selection;
            _payload = result.Snapshot();
            return result;
        }
    }
}
