using System.Threading;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.Persistence;
using Content.Server.Database;
using Content.Server.GameTicking;
using Content.Shared.GameTicking;
using Robust.Shared.Asynchronous;
using Robust.Shared.Configuration;

namespace Content.Server._DeepLagoon.Economy;

public sealed partial class PlayerTradeSystem
{
    [Dependency] private ITaskManager _tradeTasks = default!;
    [Dependency] private IConfigurationManager _tradeConfig = default!;
    private Guid _tradeCycle;
    private int _tradeGeneration;
    private bool _tradeReady, _tradeLifecycleBusy, _tradeClosePending, _tradeSettling;
    private bool _allowNewTradeCycle = true;
    private bool _restoredSalesChecked;
    private CancellationTokenSource? _restoredSalesCheck;
    private TimeSpan _tradeLifecycleRetry;
    internal Guid TradeCycleIdentity => _tradeCycle;
    internal bool TradeLifecycleReady => _tradeReady;

    private void InitializeTradeLifecycle()
    {
        _tradeConfig.OnValueChanged(FactionServerTransferCVars.BlockCrossRoundTransfer, OnFactionServerRestrictionChanged);
        // Do not use startup/restart cleanup or Shutdown: both also occur after a crash.
        SubscribeLocalEvent<RoundEndedEvent>(_ => EndTradeCycle());
        SubscribeLocalEvent<GameRunLevelChangedEvent>(args =>
        {
            if (args.New == GameRunLevel.PostRound || args.Old == GameRunLevel.InRound && args.New == GameRunLevel.PreRoundLobby)
                EndTradeCycle();
            else if (args.New == GameRunLevel.InRound)
            {
                _allowNewTradeCycle = true;
                _tradeGeneration++;
                _tradeLifecycleRetry = TimeSpan.Zero;
            }
        });
    }

    public override void Shutdown()
    {
        _tradeConfig.UnsubValueChanged(FactionServerTransferCVars.BlockCrossRoundTransfer, OnFactionServerRestrictionChanged);
        _restoredSalesCheck?.Cancel();
        base.Shutdown();
    }

    private void OnFactionServerRestrictionChanged(bool enabled)
    {
        _restoredSalesChecked = false;
        if (!enabled)
        {
            _restoredSalesCheck?.Cancel();
            return;
        }

        _tradeReady = false;
        _tradeGeneration++;
        _access.Clear();
        _basketQuotes.Clear();
        _tradeLifecycleRetry = TimeSpan.Zero;
    }

    private void EndTradeCycle()
    {
        if (!_allowNewTradeCycle && !_tradeClosePending) return;
        _allowNewTradeCycle = false;
        _tradeReady = false;
        _tradeGeneration++;
        _access.Clear();
        _basketQuotes.Clear();
        _tradeClosePending = true;
        _tradeSettling = true;
        _tradeLifecycleRetry = TimeSpan.Zero;
        // Persist only the small close marker/listing metadata before the end event returns.
        // Unclaimed snapshots and refunds are settled in bounded asynchronous batches.
        try
        {
            var task = _db.CloseTradeCycleAsync(_tradeCycle);
            _tradeTasks.BlockWaitOnTask(task);
            _tradeCycle = task.GetAwaiter().GetResult().Id;
            _tradeClosePending = false;
        }
        catch (Exception e) { Log.Error($"Market round closure awaits retry ({Content.Server._DeepLagoon.Diagnostics.ExceptionDiagnostics.Describe(e)})."); }
    }

    private void UpdateTradeLifecycle()
    {
        if (!_tradeLifecycleBusy && (!_tradeReady && _allowNewTradeCycle && _economy.Enabled || _tradeClosePending || _tradeSettling)
            && _timing.RealTime >= _tradeLifecycleRetry)
            _ = MaintainTradeCycle();
    }

    private async Task MaintainTradeCycle()
    {
        _tradeLifecycleBusy = true;
        var generation = _tradeGeneration;
        _tradeLifecycleRetry = _timing.RealTime + TimeSpan.FromSeconds(2);
        try
        {
            if (_tradeClosePending)
            {
                var closed = await _db.CloseTradeCycleAsync(_tradeCycle);
                _tradeCycle = closed.Id;
                _tradeClosePending = false;
            }
            var cycle = await _db.BeginTradeCycleAsync(_allowNewTradeCycle);
            if (!cycle.Closed && !_restoredSalesChecked &&
                _tradeConfig.GetCVar(FactionServerTransferCVars.BlockCrossRoundTransfer))
            {
                var run = _recovery.RunIdentity;
                var containsFactionEquipment = EntityManager.System<FactionServerTransferSystem>().CaptureSnapshotCheck();
                using var check = new CancellationTokenSource();
                _restoredSalesCheck = check;
                try
                {
                    await _db.ExpireRestoredTradeSalesAsync(item => item.SavedRun != run &&
                        containsFactionEquipment(item.Snapshot), SectorEconomySystem.UtcNow, check.Token);
                    _restoredSalesChecked = !check.IsCancellationRequested;
                }
                catch (OperationCanceledException) when (check.IsCancellationRequested)
                {
                    // A setting change stops pending closures. Committed cancellation returns remain claimable.
                }
                finally
                {
                    _restoredSalesCheck = null;
                }
            }
            if (generation != _tradeGeneration) return;
            _tradeCycle = cycle.Id;
            _tradeReady = !cycle.Closed && _allowNewTradeCycle;
            _tradeSettling = cycle.Closed && cycle.PendingSettlement;
            if (_tradeSettling)
            {
                await _db.ExpireTradeOffersAsync(SectorEconomySystem.UtcNow);
                _tradeLifecycleRetry = _timing.RealTime + TimeSpan.FromMilliseconds(100);
            }
        }
        catch (Exception e)
        {
            _tradeReady = false;
            Log.Warning($"Market lifecycle awaits retry ({Content.Server._DeepLagoon.Diagnostics.ExceptionDiagnostics.Describe(e)}).");
        }
        finally { _tradeLifecycleBusy = false; }
    }
}
