using Content.Server._DeepLagoon.Diagnostics;
using Content.Shared._DeepLagoon.Performance;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Server._DeepLagoon.Performance;

public sealed partial class ServerFpsSystem : EntitySystem
{
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private PerformanceMonitorSystem _monitor = default!;

    private TimeSpan _nextUpdate;

    public override void Update(float frameTime)
    {
        base.Update(frameTime);

        if (_timing.RealTime < _nextUpdate)
            return;

        _nextUpdate = _timing.RealTime + TimeSpan.FromSeconds(1);
        // Share the monitor's latest sample, including its real-time measurement window.
        if (_monitor.LatestTps is { } tps)
            RaiseNetworkEvent(new ServerFpsEvent(tps), Filter.Empty().AddAllPlayers(), recordReplay: false);
    }
}
