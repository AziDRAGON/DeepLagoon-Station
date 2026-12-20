using System.Linq;
using Content.Shared.GameTicking;
using Content.Shared.Preferences;
using Content.Shared.Preferences.Loadouts;
using Robust.Shared.Network;
using Robust.Shared.Player;

namespace Content.Shared._DeepLagoon.Loadouts;

public sealed partial class PersonalLoadoutSystem
{
    private readonly Dictionary<NetUserId, HashSet<string>> _access = new();
    private readonly HashSet<(NetUserId User, string Loadout)> _issued = new();

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<RoundRestartCleanupEvent>(_ => _issued.Clear());
    }

    // Server-only round claims survive disconnection, losing the item, and switching characters.
    public void MarkIssuedThisRound(NetUserId user, string loadout) => _issued.Add((user, loadout));

    public bool HasAccess(LoadoutPrototype item, ICommonSession? session) =>
        !item.PersonalPrivate || session != null && _access.TryGetValue(session.UserId, out var ids) && ids.Contains(item.ID);

    public string[] PrivateItems(NetUserId user) => _access.TryGetValue(user, out var ids) ? ids.ToArray() : [];

    public void SetAccess(NetUserId user, IEnumerable<string> ids)
    {
        _access[user] = ids.ToHashSet(StringComparer.Ordinal);
    }

    public void ForgetAccess(NetUserId user) => _access.Remove(user);

    // Keep Customizations independent of the selection. Only strip revoked items, never items
    // temporarily unavailable because of the preview job, point budget or subscription.
    public void RemoveInaccessible(HumanoidCharacterProfile profile, ICommonSession? session)
    {
        if (!profile.Loadouts.TryGetValue(Role, out var role))
            return;

        foreach (var group in role.SelectedLoadouts.Values)
        {
            for (var index = group.Count - 1; index >= 0; index--)
            {
                var choice = group[index];
                if (!_prototypes.TryIndex(choice.Prototype, out var item) || HasAccess(item, session))
                    continue;

                if (choice.Customization != null)
                    role.Customizations.TryAdd(item.ID, choice.Customization);
                group.RemoveAt(index);
            }
        }
    }
}
