using Content.Shared.Chat.Prototypes;
using Robust.Shared.Prototypes;
using Robust.Shared.ViewVariables;

namespace Content.Server.Speech.Components;

/// <summary>
///     Emote sounds granted by traits (for example, mannerism quirks).
///     Used as a fallback when the entity's own emote sounds collection does not define a sound for the emote.
///     If several traits grant the same emote, the first registered binding is kept.
/// </summary>
[RegisterComponent]
public sealed partial class TraitEmoteSoundsComponent : Component
{
    /// <summary>
    ///     Maps an emote prototype to the trait-granted emote sounds collection providing its fallback sound.
    /// </summary>
    [ViewVariables]
    public Dictionary<ProtoId<EmotePrototype>, ProtoId<EmoteSoundsPrototype>> Sounds = new();
}
