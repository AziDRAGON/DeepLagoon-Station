using System.Numerics;
using Content.Shared.Movement.Systems;
using Robust.Shared.GameStates;
using Robust.Shared.Prototypes;

namespace Content.Shared.Mech.Components;

/// <summary>Enables body-relative flight and defines the envelope for this chassis.</summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState(fieldDeltas: true)]
public sealed partial class MechSpaceFlightComponent : Component
{
    [DataField, AutoNetworkedField] public bool Active;
    [AutoNetworkedField] public ShuttleButtons HeldButtons;

    [DataField] public float MaxSpeed = 78f;
    [DataField] public float ForwardAcceleration = 45f;
    [DataField] public float ReverseAcceleration = 40f;
    [DataField] public float StrafeAcceleration = 45f;
    [DataField] public float BrakeAcceleration = 80f;
    [DataField] public float MaxAngularSpeed = 4f;
    [DataField] public float AngularAcceleration = 20f;
    [DataField] public float AngularBrakeAcceleration = 30f;
    [DataField] public float EnergyPerSecond = 3f;
    [DataField] public bool LockCamera = true;
    [DataField] public Vector2 CameraZoom = new(1.35f, 1.35f);
    [DataField] public float CameraRotationSpeed = 14f;
    [DataField] public EntProtoId CameraAction = "ActionMechToggleFlightCamera";
    [AutoNetworkedField] public bool CameraUnlocked;

    [DataField] public float SafeImpactSpeed = 18f;
    [DataField] public float CriticalImpactSpeed = 78f;
    [DataField] public float CriticalImpactDamage = 8500f;

    [DataField] public EntityUid? CameraActionEntity;
    public float PendingEnergyUse;
}

[RegisterComponent, NetworkedComponent]
public sealed partial class MechRadarComponent : Component
{
    [DataField] public float RadarFireRange = 24f;
    [DataField] public float RadarFireArc = 360f;
    public TimeSpan NextRadarFireAttempt;
}
