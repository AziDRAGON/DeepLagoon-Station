using Robust.Shared.Serialization.TypeSerializers.Implementations.Custom;

namespace Content.Server.Mech.Components;

[RegisterComponent]
public sealed partial class MechShieldGeneratorComponent : Component
{
    [DataField] public float Capacity = 2400;
    [DataField] public float? Remaining;
    [DataField] public bool Collapsed;
    [DataField] public float BreachThreshold = 1800;
    [DataField] public float BreachLeak = 0.2f;
    [DataField] public float IdlePerSecond = 22;
    [DataField] public float EnergyPerDamage = 0.08f;
    [DataField] public float RegenPerSecond = 100;
    [DataField] public float EnergyPerRegen = 0.1f;
    [DataField] public TimeSpan RecoveryDelay = TimeSpan.FromSeconds(20);
    [DataField] public TimeSpan HitDelay = TimeSpan.FromSeconds(5);
    [DataField] public TimeSpan EffectInterval = TimeSpan.FromSeconds(0.25);

    [DataField(customTypeSerializer: typeof(TimeOffsetSerializer))]
    public TimeSpan RechargeAt;

    public TimeSpan NextDrain;
    public TimeSpan NextEffect;
}
