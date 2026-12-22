using Robust.Shared.Prototypes;
using Robust.Shared.Utility;

namespace Content.Shared.Silicons.Borgs;

/// <summary>
///  Information relating to a borg's subtype. Should be purely cosmetic.
/// </summary>
[Prototype]
public sealed partial class BorgSubtypePrototype : IPrototype
{
    [IdDataField]
    public required string ID { get; set; }

    [DataField]
    public string? RestBodyState;

    /// <summary>
    /// Prototype to display in the selection menu for the subtype.
    /// </summary>
    [DataField]
    public required EntProtoId DummyPrototype;

    /// <summary>
    /// The sprite path belonging to this particular subtype.
    /// </summary>
    [DataField]
    public required ResPath SpritePath;

    /// <summary>
    /// The parent borg type that the subtype will be shown under in the selection menu.
    /// </summary>
    [DataField]
    public required ProtoId<BorgTypePrototype> ParentBorgType = "generic";

    /// <summary>
    /// Hidden subtypes are not shown in the standard borg type selection menu.
    /// They can still be spawned/assigned directly (e.g. admin panel).
    /// </summary>
    [DataField]
    public bool Hidden;

    // DeepLagoon: optional cosmetic overrides for imported borg sprites.
    [DataField] public string? BodyState;
    [DataField] public string? HasMindState;
    [DataField] public string? NoMindState;
    [DataField] public string? ToggleLightState;
    [DataField] public bool DisableMovementVisuals;

    // DeepLagoon: per-subtype movement states. Overrides the borg type's shared movement state.
    [DataField] public string? BodyMovementState;
    [DataField] public string? HasMindMovementState;
    [DataField] public string? NoMindMovementState;
    [DataField] public string? ToggleLightMovementState;
}
