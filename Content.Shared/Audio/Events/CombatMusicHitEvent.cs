using Robust.Shared.Serialization;

namespace Content.Shared.Audio.Events;

// Only identify the recipient's own body, so late packets cannot follow a character switch.
[Serializable, NetSerializable]
public sealed class CombatMusicHitEvent(NetEntity body) : EntityEventArgs
{
    public readonly NetEntity Body = body;
}
