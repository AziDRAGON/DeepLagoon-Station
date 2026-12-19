using Content.Shared.Chat.Prototypes;
using Content.Shared.Humanoid;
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
    ///     Resolve the current sex at playback time, including after a DNA change.
    /// </summary>
    [ViewVariables]
    public readonly Dictionary<Sex, Dictionary<ProtoId<EmotePrototype>, ProtoId<EmoteSoundsPrototype>>> Sounds = new();
}
