using Content.Shared._EinsteinEngines.Language;
using Robust.Shared.Prototypes;

namespace Content.Server._EinsteinEngines.Language;

/// <summary>Provides psionic language comprehension and Psychomantic speech.</summary>
[RegisterComponent]
public sealed partial class XenoglossyComponent : Component
{
    [DataField(required: true)]
    public HashSet<ProtoId<LanguagePrototype>> RestrictedLanguages = new();
}
