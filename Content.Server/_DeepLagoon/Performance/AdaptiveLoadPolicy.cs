namespace Content.Server._DeepLagoon.Performance;

[Flags]
public enum AdaptiveLoadPressure : byte { None = 0, Physics = 1, Pvs = 2, Atmosphere = 4, Npc = 8, All = 15 }

public readonly record struct AdaptiveLoadProfile(int Level, AdaptiveLoadPressure Pressure)
{
    public bool Physics => Level > 0 && (Level >= 4 || (Pressure & AdaptiveLoadPressure.Physics) != 0);
    public bool Pvs => Level > 0 && (Level >= 4 || (Pressure & AdaptiveLoadPressure.Pvs) != 0);
    public bool Atmosphere => Level > 0 && (Level >= 4 || (Pressure & AdaptiveLoadPressure.Atmosphere) != 0);
    public bool Npc => Level > 0 && (Level >= 4 || (Pressure & AdaptiveLoadPressure.Npc) != 0);
    public bool FreezeInactive => Level >= 4;
    public double BackgroundFactor => Level switch { 0 => 1, 1 => .85, 2 => .65, 3 => .45, 4 => .25, _ => .125 };
}

/// <summary>Wall-clock hysteresis, independent of simulation dt and the selected server tickrate.</summary>
public sealed class AdaptiveLoadPolicy
{
    public int Level { get; private set; }
    public string Reason { get; private set; } = "disabled";
    private double? _overloadedSince, _healthySince;
    private double _lastChange = double.NegativeInfinity;
    private double _lastSample = double.NegativeInfinity;

    public void Reset()
    {
        Level = 0; Reason = "disabled";
        _overloadedSince = _healthySince = null;
        _lastChange = _lastSample = double.NegativeInfinity;
    }

    public void PauseObservation()
    {
        _overloadedSince = _healthySince = null;
        _lastSample = double.NegativeInfinity;
    }

    public int Observe(double now, double fps, double tps, double workMs, int maximum, int forced, double degradeSeconds, double recoverSeconds,
        double? recoveryTps = null, double? recoveryWorkMs = null)
    {
        maximum = Math.Clamp(maximum, 0, 5);
        if (forced >= 0)
        {
            Level = Math.Min(maximum, forced); Reason = "manual";
            _overloadedSince = _healthySince = null; _lastChange = _lastSample = now;
            return Level;
        }
        if (!double.IsFinite(now) || !double.IsFinite(fps) || !double.IsFinite(tps) ||
            !double.IsFinite(workMs) || fps < 0 || tps < 0 || workMs < 0)
            return Level;
        if (now < _lastSample)
            _overloadedSince = _healthySince = null;
        _lastSample = now;
        Level = Math.Min(Level, maximum);
        var overloaded = fps < 30 || tps < 28 || workMs > 32;
        // Degradation stays responsive; recovery uses a steadier observation when available.
        var healthy = fps >= 30 && (recoveryTps ?? tps) >= 29.5 && (recoveryWorkMs ?? workMs) < 26;
        _overloadedSince = overloaded ? _overloadedSince ?? now : null;
        _healthySince = healthy ? _healthySince ?? now : null;
        if (_overloadedSince is { } bad && now - bad >= degradeSeconds && now - _lastChange >= degradeSeconds && Level < maximum)
        {
            Level++; _lastChange = now; _overloadedSince = now; _healthySince = null;
            Reason = fps < 30 ? "fps_below_target" : tps < 28 ? "tps_below_target" : "tick_budget";
        }
        else if (_healthySince is { } good && now - good >= recoverSeconds && now - _lastChange >= recoverSeconds && Level > 0)
        {
            Level--; _lastChange = now; _healthySince = now; _overloadedSince = null; Reason = "headroom_recovered";
        }
        else if (Level == 0) Reason = "normal";
        else if (Level == maximum && overloaded) Reason = "maximum_quality_reduction";
        return Level;
    }
}
