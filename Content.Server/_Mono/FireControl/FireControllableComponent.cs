// Copyright Rane (elijahrane@gmail.com) 2025
// All rights reserved. Relicensed under AGPL with permission

using Robust.Shared.Map;
using Robust.Shared.Serialization.TypeSerializers.Implementations.Custom;

namespace Content.Server._Mono.FireControl;

internal readonly record struct ConsoleFireSource(EntityUid Console, EntityUid Operator);

[RegisterComponent]
public sealed partial class FireControllableComponent : Component
{
    /// <summary>
    /// Reference to the controlling server, if any.
    /// </summary>
    [ViewVariables]
    public EntityUid? ControllingServer = null;

    // Exodus-begin fire-control cursor optimization
    /// <summary>
    /// Console and operator responsible for the current short auto-fire request.
    /// </summary>
    [ViewVariables]
    internal ConsoleFireSource? ActiveFireSource;
    internal uint ConsoleRequestId;

    /// <summary>
    /// Aim supplied with the current request. Other firing paths can replace the gun's aim.
    /// </summary>
    [ViewVariables]
    public EntityCoordinates? ConsoleFireCoordinates;

    /// <summary>
    /// Console and operator that fired the first round of the current burst.
    /// </summary>
    internal ConsoleFireSource? BurstFireSource;
    internal bool GuidedBurst;
    // Exodus-end

    /// <summary>
    /// When the weapon can next be fired
    /// </summary>
    [DataField(customTypeSerializer: typeof(TimeOffsetSerializer))]
    public TimeSpan NextFire = TimeSpan.Zero;

    /// <summary>
    /// Cooldown between firing, in seconds
    /// </summary>
    [DataField]
    public float FireCooldown = 0.2f;

    /// <summary>
    /// Skip LOS check for this weapon.
    /// </summary>
    [DataField]
    public bool IgnoreLos = false;
}
