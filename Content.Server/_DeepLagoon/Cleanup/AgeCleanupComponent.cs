using Robust.Shared.Serialization.TypeSerializers.Implementations.Custom;

namespace Content.Server._DeepLagoon.Cleanup;

public enum AgeCleanupKind : byte { OpenedMail, SpaceDebris, DefeatedDrone, LooseOrgan, StrandedDrone }

[RegisterComponent, AutoGenerateComponentPause]
public sealed partial class AgeCleanupComponent : Component
{
    [DataField] public AgeCleanupKind Kind;
    [DataField(customTypeSerializer: typeof(TimeOffsetSerializer)), AutoPausedField] public TimeSpan Since;
    [DataField(customTypeSerializer: typeof(TimeOffsetSerializer)), AutoPausedField] public TimeSpan Due;
    // A hit/interaction can be recent even when it did not extend the initial lifetime.
    [DataField(customTypeSerializer: typeof(TimeOffsetSerializer)), AutoPausedField] public TimeSpan ActivityUntil;

    // Transient scheduling hint only. Loading a snapshot must trigger a fresh review.
    public TimeSpan CargoRetryAt;
    public int BlockedChildCount;
}

/// <summary>Only NPC drone spawners opt in. A player ship is never inferred from its colour or name.</summary>
[RegisterComponent]
public sealed partial class NpcDroneCleanupComponent : Component
{
    [DataField] public bool Defeated;
    [DataField] public Guid StockIdentity;
    // Older snapshots only tagged portable gear. Never infer the ownership of
    // a structure that might have been built after the original spawn.
    [DataField] public bool StructuresRegistered;
    // A surviving core is not proof this grid was ever capable of movement.
    // Preserve the history even after the last engine is destroyed or split off.
    [DataField] public bool HadLinearThrusters;
    public readonly HashSet<EntityUid> LinearEngines = new();
    public readonly HashSet<EntityUid> Cores = new();
    public bool CoresInitialized;
}

/// <summary>Original NPC equipment and its proven destruction products. Empty means claimed or mixed.</summary>
[RegisterComponent]
public sealed partial class NpcDroneStockComponent : Component
{
    [DataField] public Guid Identity;
}

/// <summary>Own lifecycle hook; HTN's exclusive ComponentStartup handler belongs to HTNSystem.</summary>
[RegisterComponent]
public sealed partial class NpcDroneCoreCleanupComponent : Component;
