using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Content.Shared._DeepLagoon.Loadouts;
using Content.Shared.Humanoid.Prototypes;
using Content.Shared.Preferences.Loadouts.Effects;
using Content.Shared.Random;
using Robust.Shared.Collections;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;
using Robust.Shared.Utility;

namespace Content.Shared.Preferences.Loadouts;

/// <summary>
/// Contains all of the selected data for a role's loadout.
/// </summary>
[Serializable, NetSerializable, DataDefinition]
public sealed partial class RoleLoadout : IEquatable<RoleLoadout>
{
    [DataField]
    public ProtoId<RoleLoadoutPrototype> Role;

    [DataField]
    public Dictionary<ProtoId<LoadoutGroupPrototype>, List<Loadout>> SelectedLoadouts = new();

    // Kept independently of selections, including items that were deselected.
    [DataField]
    public Dictionary<string, PersonalLoadoutCustomization> Customizations = new();

    /// <summary>Equipment slots explicitly left empty in the character editor.</summary>
    [DataField]
    public HashSet<string> UnequippedSlots = new();

    [DataField]
    public Dictionary<string, BackpackItemPlacement> BackpackLayout = new();

    /// <summary>Starting items assigned to a named hand. An empty value omits the item.</summary>
    [DataField]
    public Dictionary<string, string> HandAssignments = new();

    /// <summary>
    /// Loadout specific name.
    /// </summary>
    public string? EntityName;

    /*
     * Loadout-specific data used for validation.
     */

    public int? Points;

    public RoleLoadout(ProtoId<RoleLoadoutPrototype> role)
    {
        Role = role;
    }

    public RoleLoadout Clone()
    {
        var weh = new RoleLoadout(Role);

        foreach (var selected in SelectedLoadouts)
        {
            weh.SelectedLoadouts.Add(selected.Key, new List<Loadout>(selected.Value));
        }

        weh.EntityName = EntityName;
        weh.Customizations = new(Customizations);
        weh.UnequippedSlots = new(UnequippedSlots);
        weh.BackpackLayout = new(BackpackLayout);
        weh.HandAssignments = new(HandAssignments);

        return weh;
    }

    /// <summary>
    /// Ensures all prototypes exist and effects can be applied.
    /// </summary>
    public void EnsureValid(HumanoidCharacterProfile profile, ICommonSession? session, IDependencyCollection collection) // Frontier: nullable session
    {
        var groupRemove = new ValueList<string>();
        var protoManager = collection.Resolve<IPrototypeManager>();
        if (UnequippedSlots.Count > 0)
            UnequippedSlots.IntersectWith(collection.Resolve<IEntityManager>().System<PersonalLoadoutSystem>()
                .EditableSlots(profile).Select(slot => slot.Name));
        BackpackLayout = BackpackLayout.Where(entry => entry.Key is { Length: > 0 and <= 512 } &&
                entry.Value.X is >= -256 and <= 256 && entry.Value.Y is >= -256 and <= 256 &&
                entry.Value.Container is null or { Length: > 0 and <= 512 } &&
                entry.Value.Rotation is 0 or 90 or 180 or 270)
            .Take(256).ToDictionary(entry => entry.Key, entry => entry.Value);
        if (HandAssignments.Count > 0)
        {
            var hands = collection.Resolve<IEntityManager>().System<PersonalLoadoutSystem>()
                .StartingHands(profile).Select(hand => hand.Name).ToHashSet();
            HandAssignments = HandAssignments.Where(entry => entry.Key is { Length: > 0 and <= 512 } &&
                    (entry.Value == "" || hands.Contains(entry.Value)))
                .Take(64).ToDictionary(entry => entry.Key, entry => entry.Value);
        }
        foreach (var selected in SelectedLoadouts.Values.SelectMany(items => items))
            if (selected.Customization != null) Customizations.TryAdd(selected.Prototype.Id, selected.Customization);
        Customizations = Customizations.Where(entry => protoManager.TryIndex<LoadoutPrototype>(entry.Key, out _))
            .Take(2000).ToDictionary(entry => entry.Key, entry => collection.Resolve<IEntityManager>()
                .System<Content.Shared._DeepLagoon.Loadouts.PersonalLoadoutSystem>().Sanitize(protoManager.Index<LoadoutPrototype>(entry.Key), entry.Value)!);

        if (!protoManager.TryIndex(Role, out var roleProto))
        {
            EntityName = null;
            SelectedLoadouts.Clear();
            UnequippedSlots.Clear();
            BackpackLayout.Clear();
            HandAssignments.Clear();
            return;
        }

        // Remove name not allowed.
        if (!roleProto.CanCustomizeName)
        {
            EntityName = null;
        }

        // Validate name length
        // TODO: Probably allow regex to be supplied?
        if (EntityName != null)
        {
            var name = EntityName.Trim();

            if (name.Length > HumanoidCharacterProfile.MaxNameLength)
            {
                EntityName = name[..HumanoidCharacterProfile.MaxNameLength];
            }

            if (name.Length == 0)
            {
                EntityName = null;
            }
        }

        // In some instances we might not have picked up a new group for existing data.
        foreach (var groupProto in roleProto.Groups)
        {
            if (SelectedLoadouts.ContainsKey(groupProto))
                continue;

            // Data will get set below.
            SelectedLoadouts[groupProto] = new List<Loadout>();
        }

        // Reset points to recalculate.
        Points = roleProto.Points;
        var personalLoadouts = collection.Resolve<IEntityManager>().System<PersonalLoadoutSystem>();

        foreach (var (group, groupLoadouts) in SelectedLoadouts)
        {
            // Check the group is even valid for this role.
            if (!roleProto.Groups.Contains(group))
            {
                groupRemove.Add(group);
                continue;
            }

            // Dump if Group doesn't exist
            if (!protoManager.TryIndex(group, out var groupProto))
            {
                groupRemove.Add(group);
                continue;
            }

            // Remove revoked choices before applying the group limit so they cannot crowd out valid items.
            groupLoadouts.RemoveAll(choice => protoManager.TryIndex(choice.Prototype, out var item) &&
                item.PersonalPrivate && (Role.Id != PersonalLoadoutSystem.Role || !personalLoadouts.HasAccess(item, session)));
            var loadouts = groupLoadouts[..Math.Min(groupLoadouts.Count, groupProto.MaxLimit)];

            // Validate first
            for (var i = loadouts.Count - 1; i >= 0; i--)
            {
                var loadout = loadouts[i];

                // Old prototype or otherwise invalid.
                if (!protoManager.TryIndex(loadout.Prototype, out var loadoutProto))
                {
                    loadouts.RemoveAt(i);
                    continue;
                }

                // Malicious client maybe, check the group even has it.
                if (!groupProto.Loadouts.Contains(loadout.Prototype))
                {
                    // Frontier: check subgroups
                    bool subGroupEntryFound = false;
                    foreach (var subgroup in groupProto.Subgroups)
                    {
                        if (protoManager.TryIndex(subgroup, out var subgroupProto) &&
                            subgroupProto.Loadouts.Contains(loadout.Prototype))
                        {
                            subGroupEntryFound = true;
                            break;
                        }
                    }
                    if (!subGroupEntryFound)
                    {
                        loadouts.RemoveAt(i);
                        continue;
                    }
                    // End Frontier: check subgroups
                    // loadouts.RemoveAt(i); // Frontier: commented out old implementation
                    // continue; // Frontier: commented out old implementation
                }

                // Validate the loadout can be applied (e.g. points).
                var unequipped = UnequippedSlots.Count > 0 &&
                    personalLoadouts.FullyUnequipped(loadoutProto, UnequippedSlots);
                if (!ValidateSelection(profile, session, loadoutProto, collection, unequipped, out _))
                {
                    loadouts.RemoveAt(i);
                    continue;
                }

                if (loadout.Customization != null)
                    loadouts[i] = new Loadout
                    {
                        Prototype = loadout.Prototype,
                        Customization = personalLoadouts.Sanitize(loadoutProto, loadout.Customization),
                    };
                Apply(loadoutProto, unequipped);
            }

            // Apply defaults if required
            // Technically it's possible for someone to game themselves into loadouts they shouldn't have
            // If you put invalid ones first but that's your fault for not using sensible defaults
            if (loadouts.Count < groupProto.MinLimit)
            {
                // Frontier: apply fallbacks first as default items for a role
                if (groupProto.Fallbacks.Count > 0)
                {
                    foreach (var protoId in groupProto.Fallbacks)
                    {
                        // Apply default loadouts from fallbacks up to the minimum limit (bare minimum)
                        if (loadouts.Count >= groupProto.MinLimit)
                            break;

                        if (!protoManager.TryIndex(protoId, out var loadoutProto) || !loadoutProto.IsFree)
                            continue;

                        var defaultLoadout = new Loadout()
                        {
                            Prototype = loadoutProto.ID,
                        };

                        // Not valid so don't default to it anyway.
                        if (!IsValid(profile, session, defaultLoadout.Prototype, collection, out _))
                            continue;

                        loadouts.Add(defaultLoadout);
                        Apply(loadoutProto);
                    }
                }
                // End Frontier

                foreach (var protoId in groupProto.Loadouts)
                {
                    if (loadouts.Count >= groupProto.MinLimit)
                        break;

                    if (!protoManager.TryIndex(protoId, out var loadoutProto) || !loadoutProto.IsFree)
                        continue;

                    var defaultLoadout = new Loadout()
                    {
                        Prototype = loadoutProto.ID,
                    };

                    // Not valid so don't default to it anyway.
                    if (!IsValid(profile, session, defaultLoadout.Prototype, collection, out _))
                        continue;

                    loadouts.Add(defaultLoadout);
                    Apply(loadoutProto);
                }
            }

            SelectedLoadouts[group] = loadouts;
        }

        foreach (var value in groupRemove)
        {
            SelectedLoadouts.Remove(value);
        }
    }

    private void Apply(LoadoutPrototype loadoutProto, bool unequipped = false)
    {
        foreach (var effect in loadoutProto.Effects)
        {
            if (!unequipped || effect is not PointsCostLoadoutEffect)
                effect.Apply(this);
        }
    }

    /// <summary>
    /// Resets the selected loadouts to default if no data is present.
    /// </summary>
    public void SetDefault(HumanoidCharacterProfile? profile, ICommonSession? session, IPrototypeManager protoManager, bool force = false)
    {
        if (profile == null)
            return;

        if (force)
        {
            SelectedLoadouts.Clear();
            UnequippedSlots.Clear();
            BackpackLayout.Clear();
            HandAssignments.Clear();
        }

        var collection = IoCManager.Instance!;
        var roleProto = protoManager.Index(Role);
        Points = roleProto.Points;

        for (var i = roleProto.Groups.Count - 1; i >= 0; i--)
        {
            var group = roleProto.Groups[i];

            if (!protoManager.TryIndex(group, out var groupProto))
                continue;

            if (SelectedLoadouts.ContainsKey(group))
                continue;

            var loadouts = new List<Loadout>();
            SelectedLoadouts[group] = loadouts;

            // Frontier: apply fallbacks as default items for a role
            if (groupProto.Fallbacks.Count > 0)
            {
                foreach (var protoId in groupProto.Fallbacks)
                {
                    // Apply default loadouts from fallbacks up to the *maximum* limit
                    // Must respect maximum limit to be legal
                    if (loadouts.Count >= groupProto.MaxLimit)
                        break;

                    if (!protoManager.TryIndex(protoId, out var loadoutProto) || !loadoutProto.IsFree)
                        continue;

                    var defaultLoadout = new Loadout()
                    {
                        Prototype = loadoutProto.ID,
                    };

                    // Not valid so don't default to it anyway.
                    if (!IsValid(profile, session, defaultLoadout.Prototype, collection, out _))
                        continue;

                    loadouts.Add(defaultLoadout);
                    Apply(loadoutProto);
                }
            }
            // End Frontier

            if (groupProto.MinLimit > 0)
            {
                // Apply any loadouts we can.
                foreach (var protoId in groupProto.Loadouts)
                {
                    // Reached the limit, time to stop
                    if (loadouts.Count >= groupProto.MinLimit)
                        break;

                    if (!protoManager.TryIndex(protoId, out var loadoutProto) || !loadoutProto.IsFree)
                        continue;

                    var defaultLoadout = new Loadout()
                    {
                        Prototype = loadoutProto.ID,
                    };

                    // Not valid so don't default to it anyway.
                    if (!IsValid(profile, session, defaultLoadout.Prototype, collection, out _))
                        continue;

                    loadouts.Add(defaultLoadout);
                    Apply(loadoutProto);
                }
            }
        }
    }

    /// <summary>
    /// Returns whether a loadout is valid or not.
    /// </summary>
    public bool IsValid(HumanoidCharacterProfile profile, ICommonSession? session, ProtoId<LoadoutPrototype> loadout, IDependencyCollection collection, [NotNullWhen(false)] out FormattedMessage? reason)
    {
        reason = null;

        var protoManager = collection.Resolve<IPrototypeManager>();

        if (!protoManager.TryIndex(loadout, out var loadoutProto))
        {
            // Uhh
            reason = FormattedMessage.FromMarkupOrThrow("");
            return false;
        }

        return ValidateSelection(profile, session, loadoutProto, collection, false, out reason);
    }

    public bool CanSelect(HumanoidCharacterProfile profile, ICommonSession? session, ProtoId<LoadoutGroupPrototype> group,
        LoadoutPrototype item, IDependencyCollection collection, [NotNullWhen(false)] out FormattedMessage? reason)
    {
        if (item.PointsCost <= 0)
            return IsValid(profile, session, item.ID, collection, out reason);

        var prototypes = collection.Resolve<IPrototypeManager>();
        var candidate = Clone();
        var choices = candidate.SelectedLoadouts[group];
        if (choices.All(choice => choice.Prototype.Id != item.ID))
            candidate.AddLoadout(group, item.ID, prototypes);

        var personalLoadouts = collection.Resolve<IEntityManager>().System<PersonalLoadoutSystem>();
        candidate.UnequippedSlots.ExceptWith(personalLoadouts.EditableSlots(profile)
            .Where(slot => personalLoadouts.UsesSlot(item, slot)).Select(slot => slot.Name));
        // Validate against the budget after replacing the previous choice in this group.
        choices.RemoveAll(choice => choice.Prototype.Id == item.ID);
        candidate.EnsureValid(profile, session, collection);
        return candidate.IsValid(profile, session, item.ID, collection, out reason);
    }

    private bool ValidateSelection(HumanoidCharacterProfile profile, ICommonSession? session, LoadoutPrototype loadoutProto,
        IDependencyCollection collection, bool unequipped, [NotNullWhen(false)] out FormattedMessage? reason)
    {
        reason = null;
        var protoManager = collection.Resolve<IPrototypeManager>();
        if (!protoManager.HasIndex(Role))
        {
            reason = FormattedMessage.FromUnformatted("loadouts-prototype-missing");
            return false;
        }

        var personal = collection.Resolve<IEntityManager>().System<PersonalLoadoutSystem>();
        if (loadoutProto.PersonalPrivate && (Role.Id != PersonalLoadoutSystem.Role || !personal.HasAccess(loadoutProto, session)))
        {
            reason = FormattedMessage.FromUnformatted(Loc.GetString("dl-loadout-private"));
            return false;
        }
        if (!personal.HasCompatibleSlots(profile, loadoutProto))
        {
            reason = FormattedMessage.FromUnformatted(Loc.GetString("dl-loadout-incompatible-species-slots"));
            return false;
        }

        var valid = true;

        if (collection.Resolve<IEntityManager>().System<Content.Shared._DeepLagoon.Loadouts.PersonalLoadoutSystem>()
            .IsOverridden(profile, Role, loadoutProto, session))
        {
            reason = FormattedMessage.FromUnformatted(Loc.GetString("dl-loadout-replaced"));
            return false;
        }

        foreach (var effect in loadoutProto.Effects)
        {
            if (unequipped && effect is PointsCostLoadoutEffect)
                continue;
            valid = valid && effect.Validate(profile, this, session, collection, out reason);
        }

        // Frontier: add hide effects
        foreach (var effect in loadoutProto.HideEffects)
        {
            valid = valid && effect.Validate(profile, this, session, collection, out reason);
        }
        // End Frontier

        return valid;
    }

    // Frontier: hidden loadouts
    /// <summary>
    /// Returns whether a loadout should be hidden or not
    /// </summary>
    public bool IsHidden(HumanoidCharacterProfile profile, ICommonSession? session, ProtoId<LoadoutPrototype> loadout, IDependencyCollection collection)
    {
        var protoManager = collection.Resolve<IPrototypeManager>();

        if (!protoManager.TryIndex(loadout, out var loadoutProto))
        {
            return true;
        }

        if (!protoManager.HasIndex(Role) || loadoutProto.PersonalPrivate && (Role.Id != PersonalLoadoutSystem.Role ||
            !collection.Resolve<IEntityManager>().System<PersonalLoadoutSystem>().HasAccess(loadoutProto, session)))
        {
            return true;
        }

        // Frontier: add hide effects
        foreach (var effect in loadoutProto.HideEffects)
        {
            if (!effect.Validate(profile, this, session, collection, out var _))
            {
                return true;
            }
        }

        return false;
    }
    // End Frontier: hidden loadouts

    /// <summary>
    /// Applies the specified loadout to this group.
    /// </summary>
    public bool AddLoadout(ProtoId<LoadoutGroupPrototype> selectedGroup, ProtoId<LoadoutPrototype> selectedLoadout, IPrototypeManager protoManager)
    {
        var groupLoadouts = SelectedLoadouts[selectedGroup];

        // Need to unselect existing ones if we're at or above limit
        var limit = Math.Max(0, groupLoadouts.Count + 1 - protoManager.Index(selectedGroup).MaxLimit);

        for (var i = 0; i < groupLoadouts.Count; i++)
        {
            var loadout = groupLoadouts[i];

            if (loadout.Prototype != selectedLoadout)
            {
                // Remove any other loadouts that might push it above the limit.
                if (limit > 0)
                {
                    limit--;
                    groupLoadouts.RemoveAt(i);
                    i--;
                }

                continue;
            }

            DebugTools.Assert(false);
            return false;
        }

        groupLoadouts.Add(new Loadout()
        {
            Prototype = selectedLoadout,
            Customization = Customizations.GetValueOrDefault(selectedLoadout.Id),
        });

        return true;
    }

    /// <summary>
    /// Removed the specified loadout from this group.
    /// </summary>
    public bool RemoveLoadout(ProtoId<LoadoutGroupPrototype> selectedGroup, ProtoId<LoadoutPrototype> selectedLoadout, IPrototypeManager protoManager)
    {
        // Although this may bring us below minimum we'll let EnsureValid handle it.

        var groupLoadouts = SelectedLoadouts[selectedGroup];

        for (var i = 0; i < groupLoadouts.Count; i++)
        {
            var loadout = groupLoadouts[i];

            if (loadout.Prototype != selectedLoadout)
                continue;

            groupLoadouts.RemoveAt(i);
            return true;
        }

        return false;
    }

    public bool Equals(RoleLoadout? other)
    {
        if (ReferenceEquals(null, other)) return false;
        if (ReferenceEquals(this, other)) return true;

        if (!Role.Equals(other.Role) ||
            !UnequippedSlots.SetEquals(other.UnequippedSlots) ||
            BackpackLayout.Count != other.BackpackLayout.Count ||
            BackpackLayout.Any(entry => !other.BackpackLayout.TryGetValue(entry.Key, out var placement) || placement != entry.Value) ||
            HandAssignments.Count != other.HandAssignments.Count ||
            HandAssignments.Any(entry => !other.HandAssignments.TryGetValue(entry.Key, out var hand) || hand != entry.Value) ||
            SelectedLoadouts.Count != other.SelectedLoadouts.Count ||
            Points != other.Points ||
            EntityName != other.EntityName || Customizations.Count != other.Customizations.Count ||
            Customizations.Any(entry => !other.Customizations.TryGetValue(entry.Key, out var value) || !entry.Value.Equals(value)))
        {
            return false;
        }

        // Tried using SequenceEqual but it stinky so.
        foreach (var (key, value) in SelectedLoadouts)
        {
            if (!other.SelectedLoadouts.TryGetValue(key, out var otherValue) ||
                !otherValue.SequenceEqual(value))
            {
                return false;
            }
        }

        return true;
    }

    public override bool Equals(object? obj)
    {
        return ReferenceEquals(this, obj) || obj is RoleLoadout other && Equals(other);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(Role, SelectedLoadouts, Points);
    }
}
