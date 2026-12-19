using Content.Shared.Chat.Prototypes;
using Robust.Shared.Prototypes;
using Robust.Shared.ViewVariables;

namespace Content.Server.Speech.Components;

/// <summary>
///     Emote sounds granted by traits (for example, mannerism quirks).
///     Overrides the entity's regular native emote sounds collection for the same emote,
///     unless a specialized voice set provides its own fallback sound (zombies, cluwnes, animals).
///     If several traits grant the same emote, the first registered binding is kept.
/// </summary>
[RegisterComponent]
public sealed partial class TraitEmoteSoundsComponent : Component
{
    /// <summary>
    ///     Maps an emote prototype to the trait-granted emote sounds collection providing its sound.
    /// </summary>
    [ViewVariables]
    public Dictionary<ProtoId<EmotePrototype>, ProtoId<EmoteSoundsPrototype>> Sounds = new();
}
