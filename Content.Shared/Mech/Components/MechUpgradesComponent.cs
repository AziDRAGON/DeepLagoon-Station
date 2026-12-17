using Content.Shared.FixedPoint;
using Robust.Shared.GameStates;
using Robust.Shared.Serialization;

namespace Content.Shared.Mech.Components;

[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class MechUpgradesComponent : Component
{
    public const string CapacitorSlot = "mech-capacitor";
    public const string ShieldSlot = "mech-shield";

    [DataField] public float[] WeaponFactors = [1f, 0.85f, 0.70f, 0.55f];
    [DataField] public float[] ShieldUpkeepFactors = [1f, 0.80f, 0.60f, 0.40f];
    [DataField] public float[] ShieldFactors = [1f, 0.92f, 0.84f, 0.75f];

    [AutoNetworkedField] public int Tier;
    [DataField, AutoNetworkedField] public MechShieldState State;
    [AutoNetworkedField] public bool RegenerationPaused;
    public bool Enabled => State is MechShieldState.Active or MechShieldState.Recovering or MechShieldState.Broken;
    [AutoNetworkedField] public int Shield;
    [AutoNetworkedField] public int Maximum;
    [AutoNetworkedField] public MechShieldEffect Effect;
    [AutoNetworkedField] public TimeSpan EffectAt;

    private int TierIndex => Math.Max(1, Tier) - 1;
    public float WeaponFactor => WeaponFactors[TierIndex];
    public float ShieldUpkeepFactor => ShieldUpkeepFactors[TierIndex];
    public float ShieldFactor => ShieldFactors[TierIndex];

    public FixedPoint2 ShotCost(MechComponent mech, float cost) =>
        (FixedPoint2)(cost * 0.95f * mech.WeaponEnergyUseMultiplier * WeaponFactor);

    public static int GetTier(int rating) => rating switch
    {
        <= 1 => 1,
        <= 3 => 2,
        <= 4 => 3,
        _ => 4,
    };
}

[Serializable, NetSerializable]
public enum MechShieldState : byte
{
    Missing, Off, Active, Broken, Recovering, NoPower,
}

[Serializable, NetSerializable]
public enum MechShieldEffect : byte
{
    None, Activate, Hit, Collapse, Restored,
}

[Serializable, NetSerializable]
public sealed class MechShieldSetMessage(bool enabled) : BoundUserInterfaceMessage
{
    public readonly bool Enabled = enabled;
}
