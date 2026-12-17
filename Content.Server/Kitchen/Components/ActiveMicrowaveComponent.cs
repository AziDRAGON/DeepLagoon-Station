using Content.Shared.Kitchen;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.TypeSerializers.Implementations.Custom;

namespace Content.Server.Kitchen.Components;

/// <summary>
/// Attached to a microwave that is currently in the process of cooking
/// </summary>
[RegisterComponent, AutoGenerateComponentPause]
public sealed partial class ActiveMicrowaveComponent : Component
{
    [DataField]
    public float CookTimeRemaining;

    [DataField]
    public float TotalTime;

    [ViewVariables(VVAccess.ReadWrite)]
    [DataField(customTypeSerializer: typeof(TimeOffsetSerializer))]
    [AutoPausedField]
    public TimeSpan MalfunctionTime = TimeSpan.Zero;

    // A saved kitchen can be reloaded while a recipe is still cooking.
    [DataField]
    public ProtoId<FoodRecipePrototype>? Recipe;

    [DataField]
    public int Portions;
}
