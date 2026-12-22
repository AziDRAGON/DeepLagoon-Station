using System.Linq;
using Content.Shared._DeepLagoon.Loadouts;
using Content.Shared.Humanoid.Markings;
using Content.Shared.Preferences.Loadouts;
using Content.Shared.Preferences;

namespace Content.Client.Lobby.UI;

/// <summary>Editor-local history. Never restores another character's draft or writes preferences.</summary>
internal sealed class CharacterDraftHistory
{
    internal sealed record Snapshot(HumanoidCharacterProfile Profile, HashSet<string> Combined);
    private const int Capacity = 32;
    private readonly List<Snapshot> _undo = new();
    private readonly List<Snapshot> _redo = new();
    private Snapshot? _current;
    private HumanoidCharacterProfile? _source;
    private string? _group;
    public HumanoidCharacterProfile? Original { get; private set; }

    private static PersonalLoadoutCustomization CopyItem(PersonalLoadoutCustomization item) => new()
    {
        Name = item.Name, Description = item.Description, Color = item.Color,
        Heirloom = item.Heirloom, Slot = item.Slot,
    };

    internal static HumanoidCharacterProfile CopyProfile(HumanoidCharacterProfile profile)
    {
        var copy = profile.Clone();
        // Profile.Clone shares roles and mutable marking layers. RoleLoadout.Clone
        // omits the running points total and shares item customizations.
        copy.Appearance.Markings = profile.Appearance.Markings.Select(marking => new Marking(marking)).ToList();
        foreach (var role in profile.Loadouts.Values)
        {
            var next = role.Clone();
            next.Points = role.Points;
            foreach (var (key, value) in role.Customizations)
                next.Customizations[key] = CopyItem(value);
            foreach (var group in next.SelectedLoadouts.Values)
            {
                for (var i = 0; i < group.Count; i++)
                {
                    var item = group[i];
                    group[i] = new Loadout
                    {
                        Prototype = item.Prototype,
                        Customization = item.Customization == null ? null : CopyItem(item.Customization),
                    };
                }
            }
            copy.SetLoadout(next);
        }
        return copy;
    }

    private static Snapshot Capture(HumanoidCharacterProfile profile, HashSet<string> combined) =>
        new(CopyProfile(profile), new(combined));

    internal static bool SameProfile(HumanoidCharacterProfile left, HumanoidCharacterProfile right)
    {
        // MemberwiseEquals compares role references. Align equal roles on a local
        // copy only, so undoing a loadout edit can return to a clean profile.
        if (left.Loadouts.Count != right.Loadouts.Count) return false;
        HumanoidCharacterProfile? aligned = null;
        foreach (var (id, role) in left.Loadouts)
        {
            if (!right.Loadouts.TryGetValue(id, out var other) || !role.Equals(other)) return false;
            if (ReferenceEquals(role, other)) continue;
            aligned ??= left.Clone();
            aligned.SetLoadout(other);
        }
        return (aligned ?? left).MemberwiseEquals(right);
    }

    internal static HumanoidCharacterProfile? Selected(PlayerPreferences? preferences) =>
        preferences != null && preferences.Characters.TryGetValue(preferences.SelectedCharacterIndex, out var selected)
            ? selected as HumanoidCharacterProfile
            : null;

    // Balance and portrait are committed independently of the editor. Apply them
    // lazily to history entries so an incoming packet never copies the entire stack.
    internal static HumanoidCharacterProfile WithServerFields(HumanoidCharacterProfile profile, HumanoidCharacterProfile server)
    {
        if (profile.BankBalance == server.BankBalance && profile.HeadshotId == server.HeadshotId)
            return profile;

        var copy = profile.WithBankBalance(server.BankBalance);
        copy.HeadshotId = server.HeadshotId;
        return copy;
    }

    internal static bool SameEditableFields(HumanoidCharacterProfile before, HumanoidCharacterProfile after) =>
        ReferenceEquals(before, after) || SameProfile(WithServerFields(before, after), after);

    public bool TryRefreshServerFields(int? slot, PlayerPreferences? preferences, HumanoidCharacterProfile edited,
        out HumanoidCharacterProfile updated)
    {
        updated = edited;
        if (slot == null || slot != preferences?.SelectedCharacterIndex ||
            Selected(preferences) is not { } incoming || _current == null || Original == null || _source == null)
            return false;

        // A slot can be reused. Compare the saved character before editor sanitation,
        // never the potentially modified draft, with the fresh preferences.
        if (!SameEditableFields(_source, incoming))
            return false;

        _source = incoming;
        Original = WithServerFields(Original, incoming);
        _current = _current with { Profile = WithServerFields(_current.Profile, incoming) };
        updated = WithServerFields(edited, incoming);
        return true;
    }

    // A revoked selection must not return through undo, redo or the original preview.
    public void RemoveInaccessible(PersonalLoadoutSystem system, Robust.Shared.Player.ICommonSession? session)
    {
        if (Original != null)
            system.RemoveInaccessible(Original, session);
        if (_current != null)
            system.RemoveInaccessible(_current.Profile, session);
        foreach (var snapshot in _undo)
            system.RemoveInaccessible(snapshot.Profile, session);
        foreach (var snapshot in _redo)
            system.RemoveInaccessible(snapshot.Profile, session);
    }

    public void Start(HumanoidCharacterProfile? profile, HashSet<string> combined, HumanoidCharacterProfile? source = null)
    {
        _undo.Clear();
        _redo.Clear();
        _current = profile == null ? null : Capture(profile, combined);
        Original = _current?.Profile;
        _source = source ?? Original;
        EndGroup();
    }

    public void EndGroup() => _group = null;

    // Enabling layer combination alone changes the tool, not the character.
    public void SyncCombined(HashSet<string> combined)
    {
        if (_current == null) return;
        _current.Combined.Clear();
        _current.Combined.UnionWith(combined);
    }

    public bool Record(HumanoidCharacterProfile profile, HashSet<string> combined, string? group = null)
    {
        if (_current == null || SameProfile(_current.Profile, profile))
            return false;

        if (group == null || group != _group)
        {
            if (_undo.Count == Capacity)
                _undo.RemoveAt(0);
            _undo.Add(_current);
        }
        _group = group;
        _redo.Clear();
        _current = Capture(profile, combined);
        if (group != null && _undo.Count > 0 && SameEditableFields(_undo[^1].Profile, profile))
        {
            _undo.RemoveAt(_undo.Count - 1);
            EndGroup();
        }
        return true;
    }

    public bool CanMove(bool forward, bool allowTattoos)
    {
        var from = forward ? _redo : _undo;
        if (_current == null || from.Count == 0) return false;
        if (allowTattoos) return true;
        var before = _current.Profile.Appearance.Tattoos;
        var after = from[^1].Profile.Appearance.Tattoos;
        return before.Count == after.Count && before.Zip(after).All(pair => pair.First.ContentEquals(pair.Second));
    }

    public Snapshot? Move(bool forward, bool allowTattoos)
    {
        if (_current == null || !CanMove(forward, allowTattoos)) return null;
        var from = forward ? _redo : _undo;
        var to = forward ? _undo : _redo;
        to.Add(_current);
        var target = from[^1];
        _current = target with { Profile = WithServerFields(target.Profile, Original!) };
        from.RemoveAt(from.Count - 1);
        EndGroup();
        return Capture(_current.Profile, _current.Combined);
    }
}
