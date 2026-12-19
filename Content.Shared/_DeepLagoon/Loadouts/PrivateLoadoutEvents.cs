using Content.Shared.Actions;
using Robust.Shared.Network;

namespace Content.Shared._DeepLagoon.Loadouts;

[ByRefEvent]
public readonly record struct PrivateLoadoutIssuedEvent(EntityUid Character, NetUserId User, string Loadout);

[ByRefEvent]
public sealed partial class RecallCrimsonSunEvent : InstantActionEvent;
