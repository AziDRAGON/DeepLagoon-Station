using Robust.Shared.Serialization;

namespace Content.Shared.Mech;

[Serializable, NetSerializable]
public enum MechChargerVisuals : byte
{
    State,
    Repairing,
}

[Serializable, NetSerializable]
public enum MechChargerState : byte
{
    Off,
    Unpowered,
    Idle,
    Charging,
}
