using System.Numerics;
using Robust.Shared.Serialization;

namespace Content.Shared.Mech;

/// <summary>One short batch for the current pilot. Directions are in map space.</summary>
[Serializable, NetSerializable]
public sealed class MechCombatPulse(NetEntity mech, NetEntity pilot) : EntityEventArgs
{
    public readonly NetEntity Mech = mech;
    public readonly NetEntity Pilot = pilot;
    public float HullDamage;
    public float ShieldDamage;
    public bool Collapsed;
    public Vector2 HullSource;
    public Vector2 ShieldSource;
    public float Recoil;
    public Vector2 Aim;
    public bool Locked;
    public Vector2 LockSource;
}
