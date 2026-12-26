using Robust.Shared.Configuration;

namespace Content.Server._DeepLagoon.Performance;

[CVarDefs]
public sealed class RetirementCVars
{
    public static readonly CVarDef<bool> SplitQueues =
        CVarDef.Create("cleanup.retirement_queues_enabled", true, CVar.SERVERONLY);
}

public enum RetirementClass : byte
{
    SmallGridOrDrone,
    SpaceOriginal,
    Ordinary,
    LargeMap,
    EmptyStage,
    Arrival,
}

/// <summary>
/// Split background time between runnable lanes. The first four enum values index
/// the weights. Arrivals and empty transport maps have separate bounded turns.
/// </summary>
internal sealed class RetirementPolicy
{
    internal const int WeightedCount = (int)RetirementClass.EmptyStage;
    internal const int ClassCount = (int)RetirementClass.Arrival + 1;
    internal static readonly TimeSpan PromotionAge = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan ReservedAge = TimeSpan.FromMinutes(15);
    internal static readonly TimeSpan WarningAge = TimeSpan.FromMinutes(30);
    private static readonly int[] Shares = [45, 30, 15, 10];
    private readonly double[] _credit = new double[WeightedCount];
    private readonly int[] _weights = new int[WeightedCount];
    private int _totalWeight;
    private int _overdueCursor;
    private int _turn;
    private int _active = -1;
    private int _steps;
    private double _spentMs;
    private bool _extra;
    internal bool ReservedTurn => _extra;

    public bool BoostSpace { get; private set; }
    public bool BoostMaps { get; set; }
    // A single large basalt dungeon had ~25k direct grid children. Wait for
    // half a dungeon of remaining work before reopening automatic admission.
    internal static bool DeferDungeon(long children, bool waiting) =>
        waiting ? children > 12000 : children >= 24000;

    internal static bool CanAccelerate(double tps, double recoveryTps, double workMs) =>
        double.IsFinite(tps) && double.IsFinite(recoveryTps) && recoveryTps >= 18 &&
        tps >= Math.Max(18, .85 * recoveryTps) && workMs is > 0 and <= 60;
    public bool ThrottleSpaceCaptures { get; private set; }
    private double _previousFill;

    public void ObservePressure(int roots, int entities)
    {
        var fill = Math.Max(roots / 128d, entities / 16384d);
        BoostSpace = fill >= .75;
        if (fill < .75)
            ThrottleSpaceCaptures = false;
        else if (fill >= .90 && fill > _previousFill)
            ThrottleSpaceCaptures = true;
        _previousFill = fill;
    }

    public void Reset()
    {
        Array.Clear(_credit);
        _active = -1;
        _turn = _overdueCursor = 0;
        BoostMaps = false;
        ObservePressure(0, 0);
    }

    // Keep a short burst on the same tree so the protection index can be reused.
    // Never let a burst overflow the shared tick deadline. An expensive callback
    // counts against its lane even when it overruns a whole tick.
    public int Select(int ready, int promoted, int overdue)
    {
        if (_active >= 0 && (ready & (1 << _active)) != 0 && _steps < 16 && _spentMs < .5)
            return _active;

        _steps = 0;
        _spentMs = 0;
        _active = -1;
        _extra = false;
        _totalWeight = 0;
        if (BoostSpace)
            promoted |= 1 << (int)RetirementClass.SpaceOriginal;
        for (var i = 0; i < WeightedCount; i++)
        {
            if ((ready & (1 << i)) == 0)
            {
                _credit[i] = 0;
                _weights[i] = 0;
                continue;
            }

            var weight = BoostMaps && i == (int)RetirementClass.LargeMap ? 45 : Shares[i];
            if ((promoted & (1 << i)) != 0)
                weight *= 2;
            _weights[i] = weight;
            _totalWeight += weight;
            if (_active < 0 || _credit[i] > _credit[_active])
                _active = i;
        }

        // Every fourth burst is a reserved turn, independent of existing time
        // debt, for a different overdue lane. The other turns remain weighted.
        if (++_turn % 4 == 0 && (ready & overdue) != 0)
        {
            for (var offset = 0; offset < WeightedCount; offset++)
            {
                var i = (_overdueCursor + offset) % WeightedCount;
                if ((ready & overdue & (1 << i)) == 0)
                    continue;
                _overdueCursor = (i + 1) % WeightedCount;
                _extra = true;
                _active = i;
                break;
            }
        }
        return _active;
    }

    public void Charge(double elapsedMs)
    {
        _steps++;
        _spentMs += elapsedMs;
        if (_extra || _active < 0)
            return;

        // Cap a single scheduling debt, not the measured cost. A GC pause
        // must never exclude an entire class for minutes after recovery.
        var charge = Math.Clamp(elapsedMs, .0001, 4);
        for (var i = 0; i < WeightedCount; i++)
            _credit[i] += charge * _weights[i] / _totalWeight;
        _credit[_active] -= charge;
    }
}
