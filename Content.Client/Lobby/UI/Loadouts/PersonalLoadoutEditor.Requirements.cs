using System.Linq;
using Content.Shared._DeepLagoon.Loadouts;
using Content.Shared._Mono.Company;
using Content.Shared.Humanoid.Prototypes;
using Content.Shared.Preferences.Loadouts;
using Content.Shared.Roles;
using Content.Shared.Traits;

namespace Content.Client.Lobby.UI.Loadouts;

public sealed partial class PersonalLoadoutEditor
{
    private bool CanUsePersonal(LoadoutPrototype item, out string reason)
    {
        var allowed = _entities.System<PersonalLoadoutSystem>()
            .CanUse(item, _profile!, _job, _session, out reason, out var failed);
        // The shared check rejects even a matching trait when the selection is invalid.
        if (failed is { Kind: "CharacterTraitRequirement" } &&
            failed.Traits.Any(id => _profile!.TraitPreferences.Contains(id)) != failed.Inverted)
            reason = TraitSelection.Evaluate(_profile!, _prototypes, _configuration, _job).Reasons.FirstOrDefault()
                ?? Loc.GetString("trait-selection-rejected");
        else if (failed != null)
            reason = DescribeRequirement(failed);
        return allowed;
    }

    private string DescribeRequirement(PersonalLoadoutRequirement rule, int depth = 0)
    {
        if (depth > 16)
            return Loc.GetString("dl-loadout-condition-unavailable");

        string? Job(string id) => _prototypes.TryIndex<JobPrototype>(id, out var job) ? job.LocalizedName : null;
        string? Department(string id) => _prototypes.TryIndex<DepartmentPrototype>(id, out var department)
            ? Loc.GetString(department.Name) : null;

        string Named(string label, IEnumerable<string?> values)
        {
            var names = string.Join(", ", values.Where(name => !string.IsNullOrEmpty(name)).Distinct());
            if (names.Length == 0)
                return Loc.GetString("dl-loadout-condition-unavailable");
            return Loc.GetString(label, ("values", names),
                ("restriction", Loc.GetString(rule.Inverted ? "trait-requirement-excludes" : "trait-requirement-needs")));
        }

        string Range(float divisor)
        {
            var min = rule.Min / divisor;
            return rule.Max == float.MaxValue
                ? Loc.GetString("dl-loadout-condition-min", ("min", min))
                : Loc.GetString("dl-loadout-condition-range", ("min", min), ("max", rule.Max / divisor));
        }

        string Group(string label) => Loc.GetString(label,
            ("conditions", string.Join(" ", rule.Requirements.Select(child => DescribeRequirement(child, depth + 1)))));

        switch (rule.Kind)
        {
            case "CharacterTraitRequirement":
                if (!rule.Inverted && rule.Traits.Count == 1 && _prototypes.TryIndex<TraitPrototype>(rule.Traits.First(), out var required))
                    return Loc.GetString("dl-loadout-condition-trait", ("trait", Loc.GetString(required.Name)));
                return Named("trait-requirement-trait", rule.Traits.Select(id =>
                    _prototypes.TryIndex<TraitPrototype>(id, out var trait) ? Loc.GetString(trait.Name) : null));
            case "CharacterSpeciesRequirement":
                return Named("trait-requirement-species", rule.Species.Select(id =>
                    _prototypes.TryIndex<SpeciesPrototype>(id, out var species) ? Loc.GetString(species.Name) : null));
            case "CharacterJobRequirement":
                return Named("trait-requirement-job", rule.Jobs.Select(Job));
            case "CharacterDepartmentRequirement":
                return Named("trait-requirement-department", rule.Departments.Select(Department));
            case "CharacterEmployerRequirement":
                return Named("dl-loadout-condition-company", rule.Employers.Select(id =>
                    _prototypes.TryIndex<CompanyPrototype>(id, out var company) ? company.Name : null));
            case "CharacterSexRequirement":
                return Named("dl-loadout-condition-sex", new[] {
                    _localization.TryGetString($"humanoid-profile-editor-sex-{rule.Sex.ToLowerInvariant()}-text", out var sex) ? sex : null });
            case "CharacterGenderRequirement":
                return Named("dl-loadout-condition-pronouns", new[] {
                    _localization.TryGetString($"humanoid-profile-editor-pronouns-{rule.Gender.ToLowerInvariant()}-text", out var gender) ? gender : null });
        }

        var scope = rule.Kind switch
        {
            "CharacterDepartmentTimeRequirement" => Department(rule.Department),
            "CharacterPlaytimeRequirement" when rule.Tracker.StartsWith("Job", StringComparison.Ordinal) => Job(rule.Tracker[3..]),
            _ => null,
        };
        var text = rule.Kind switch
        {
            "CharacterAgeRequirement" => Loc.GetString("dl-loadout-condition-age", ("range", Range(1))),
            "OverallTimeRequirement" => Loc.GetString("dl-loadout-condition-total", ("range", Range(3600))),
            "CharacterPlaytimeRequirement" or "CharacterDepartmentTimeRequirement" when scope != null =>
                Loc.GetString("dl-loadout-condition-time", ("scope", scope), ("range", Range(3600))),
            "DiscordBoostRequirement" => Loc.GetString("dl-loadout-boost-required"),
            "CharacterLogicAndRequirement" => Group("dl-loadout-condition-all"),
            "CharacterLogicOrRequirement" => Group("dl-loadout-condition-any"),
            "CharacterLogicXorRequirement" => Group("dl-loadout-condition-one"),
            // Imported nationality, lifepath, physical height and weight have no
            // matching checks on this station. Do not promise that edits will unlock them.
            _ => Loc.GetString("dl-loadout-condition-unavailable"),
        };
        return rule.Inverted ? Loc.GetString("dl-loadout-condition-excluded", ("condition", text)) : text;
    }
}
