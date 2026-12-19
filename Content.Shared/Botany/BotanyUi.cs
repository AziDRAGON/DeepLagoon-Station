using System.Linq;
using Content.Shared.Atmos;
using Content.Shared.Botany.Components;
using Content.Shared.FixedPoint;
using Content.Shared.DoAfter;
using Robust.Shared.Serialization;

namespace Content.Shared.Botany;

/// <summary>
/// Identifies the user interface opened by a plant analyzer.
/// </summary>
[Serializable, NetSerializable]
public enum PlantAnalyzerUiKey : byte
{
    Key,
}

/// <summary>
/// Identifies the user interface opened by a plant tray.
/// </summary>
[Serializable, NetSerializable]
public enum PlantTrayUiKey : byte
{
    Key,
}

/// <summary>
/// State sent to the plant analyzer user interface.
/// </summary>
[Serializable, NetSerializable]
public sealed class BotanyAnalyzerState : BoundUserInterfaceState
{
    public NetEntity Target;
    public string? Name;
    public AnalyzerTraits? Traits;
    public AnalyzerTraits? Baseline;
    public HarvestType? Harvest;
    public AnalyzerGrowth? Growth;
    public AnalyzerConditions Conditions;
    public Dictionary<Gas, float> Consumed = [];
    public Dictionary<Gas, float> Exuded = [];
    public Dictionary<string, FixedPoint2> Chemicals = [];
    public bool IsProduce;
    public bool HasComposition;
    public List<string> Candidates = [];
    public List<string> Mutations = [];
    public List<AnalyzerWarning> Warnings = [];
    public List<AnalyzerMutationLevel> MutationLevels = [];

    public bool Matches(BotanyAnalyzerState other)
    {
        return Target == other.Target && Name == other.Name && Traits == other.Traits &&
               Baseline == other.Baseline && Harvest == other.Harvest && Growth == other.Growth &&
               Conditions == other.Conditions && IsProduce == other.IsProduce && HasComposition == other.HasComposition &&
               Consumed.SequenceEqual(other.Consumed) && Exuded.SequenceEqual(other.Exuded) &&
               Chemicals.SequenceEqual(other.Chemicals) && Candidates.SequenceEqual(other.Candidates) &&
               Mutations.SequenceEqual(other.Mutations) && Warnings.SequenceEqual(other.Warnings) &&
               MutationLevels.SequenceEqual(other.MutationLevels);
    }
}

[Serializable, NetSerializable]
public readonly record struct AnalyzerTraits(float Endurance, int Yield, float Lifespan, float Maturation,
    float Production, float Potency);

[Serializable, NetSerializable]
public readonly record struct AnalyzerGrowth(float Health, int Age, int Stage, int Stages, int HarvestAge,
    bool Ready, bool Dead, float MaxLevel, float Modifier, float MaxModifier);

[Serializable, NetSerializable]
public readonly record struct AnalyzerMutationLevel(string Table, float Level);

[Serializable, NetSerializable]
public readonly record struct AnalyzerViolation(float Reading, float Limit);

[Serializable, NetSerializable]
public readonly record struct AnalyzerWarning(string Key, string? HealthState = null, float? WeedLimit = null,
    AnalyzerViolation? Violation = null)
{
    public string Localize()
    {
        if (Violation is { } sample)
        {
            var culture = IoCManager.Resolve<ILocalizationManager>().DefaultCulture;
            var reading = sample.Reading.ToString("0.##", culture);
            var limit = sample.Limit.ToString("0.##", culture);
            // Do not turn a small but real violation into "121 > 121".
            if (reading == limit)
            {
                reading = sample.Reading.ToString("R", culture);
                limit = sample.Limit.ToString("R", culture);
            }

            return Loc.GetString($"{Key}-cycle", ("reading", reading),
                ("sign", sample.Reading < sample.Limit ? "<" : ">"), ("limit", limit));
        }

        return (HealthState, WeedLimit) switch
        {
            ({ } health, _) => Loc.GetString(Key, ("healthState", Loc.GetString(health))),
            (_, { } limit) => Loc.GetString(Key, ("limit", $"{limit:0.##}")),
            _ => Loc.GetString(Key),
        };
    }
}

[Serializable, NetSerializable]
public readonly record struct AnalyzerConditions(float? MinHeat, float? MaxHeat, float? MinPressure,
    float? MaxPressure, float? Toxins, float? Water, float? Nutrients);

/// <summary>
/// Completes the delayed scan performed by a plant analyzer.
/// </summary>
[Serializable, NetSerializable]
public sealed partial class PlantAnalyzerDoAfterEvent : SimpleDoAfterEvent;
