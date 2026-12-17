using Content.Shared.Mech;

namespace Content.Server.Mech.Components;

[RegisterComponent]
public sealed partial class MechChargerComponent : Component
{
    [DataField]
    public float Range = 2.5f;

    [DataField]
    public float BaseChargeRate = 50f;

    [DataField]
    public float ChargeRatePerTier = 10f;

    [DataField]
    public float IdlePower = 200f;

    [DataField]
    public float BaseActivePower = 10000f;

    [DataField] public float[] RepairRates = [5, 8, 12, 16];
    [DataField] public float WattsPerRepair = 200;

    public float RepairLoad;
    public long LastChargeRequest;
    public bool WaitingForRepairPower;
    public bool Repairing;
    public bool HullInRange;

    public float CapacitorTier = 1f;
    public int ChargingCount;
    public MechChargerState? State;
}
