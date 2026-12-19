using Robust.Shared.Configuration;

namespace Content.Server._DeepLagoon.CryptoFarm;

[CVarDefs]
public sealed class CryptoFarmCVars
{
    public static readonly CVarDef<float> ReservoirCapacity = CVarDef.Create("crypto_farm.reservoir_capacity", 100f, CVar.SERVERONLY);
    public static readonly CVarDef<float> LubricantRuntime = CVarDef.Create("crypto_farm.lubricant_runtime_minutes", 30f, CVar.SERVERONLY);
    public static readonly CVarDef<float> CoolantRuntime = CVarDef.Create("crypto_farm.coolant_runtime_minutes", 60f, CVar.SERVERONLY);
    public static readonly CVarDef<bool> BreakdownsEnabled = CVarDef.Create("crypto_farm.breakdowns_enabled", true, CVar.SERVERONLY);
    public static readonly CVarDef<float> LubricantInterval = CVarDef.Create("crypto_farm.lubricant_breakdown_interval_minutes", 10f, CVar.SERVERONLY);
    public static readonly CVarDef<float> CoolantInterval = CVarDef.Create("crypto_farm.coolant_breakdown_interval_minutes", 20f, CVar.SERVERONLY);
    public static readonly CVarDef<float> LubricantChance = CVarDef.Create("crypto_farm.lubricant_breakdown_chance", 60f, CVar.SERVERONLY);
    public static readonly CVarDef<float> CoolantChance = CVarDef.Create("crypto_farm.coolant_breakdown_chance", 20f, CVar.SERVERONLY);
}

/// <summary>Validated server-side balance snapshot. Runtime is measured for a full reservoir.</summary>
public readonly record struct CryptoFarmSettings(
    double Capacity, double LubricantRuntimeMinutes, double CoolantRuntimeMinutes,
    bool BreakdownsEnabled, double LubricantIntervalSeconds, double CoolantIntervalSeconds,
    float LubricantChance, float CoolantChance)
{
    public static CryptoFarmSettings Default => new(100, 30, 60, true, 600, 1200, 0.60f, 0.20f);
    public double LubricantSecondsPerUnit => LubricantRuntimeMinutes * 60 / Capacity;
    public double CoolantSecondsPerUnit => CoolantRuntimeMinutes * 60 / Capacity;
}

public sealed partial class CryptoFarmSystem
{
    [Dependency] private IConfigurationManager _cryptoFarmConfig = default!;

    private static float ValidBalanceValue(float value, float fallback, float min, float max)
        => float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    // Read once per active miner update, not once per setting per farm per tick.
    public CryptoFarmSettings GetSettings()
    {
        var c = _cryptoFarmConfig;
        return new CryptoFarmSettings(
            ValidBalanceValue(c.GetCVar(CryptoFarmCVars.ReservoirCapacity), 100, 1, 10000),
            ValidBalanceValue(c.GetCVar(CryptoFarmCVars.LubricantRuntime), 30, 1f / 60, 10080),
            ValidBalanceValue(c.GetCVar(CryptoFarmCVars.CoolantRuntime), 60, 1f / 60, 10080),
            c.GetCVar(CryptoFarmCVars.BreakdownsEnabled),
            ValidBalanceValue(c.GetCVar(CryptoFarmCVars.LubricantInterval), 10, 1f / 60, 10080) * 60d,
            ValidBalanceValue(c.GetCVar(CryptoFarmCVars.CoolantInterval), 20, 1f / 60, 10080) * 60d,
            ValidBalanceValue(c.GetCVar(CryptoFarmCVars.LubricantChance), 60, 0, 100) / 100f,
            ValidBalanceValue(c.GetCVar(CryptoFarmCVars.CoolantChance), 20, 0, 100) / 100f);
    }
}
