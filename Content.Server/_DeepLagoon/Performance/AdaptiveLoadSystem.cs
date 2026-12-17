using Stopwatch = System.Diagnostics.Stopwatch;
using Content.Server._DeepLagoon.Diagnostics;
using Content.Server.Atmos.EntitySystems;
using Content.Server.NPC.Systems;
using Content.Shared.GameTicking;
using Robust.Shared.Configuration;
using Robust.Shared.Timing;

namespace Content.Server._DeepLagoon.Performance;

/// <summary>Quality adaptation, never a substitute for actually measuring the simulation tick rate.</summary>
public sealed partial class AdaptiveLoadSystem : EntitySystem
{
    [Dependency] private IConfigurationManager _config = default!;
    [Dependency] private IGameTiming _clock = default!;
    private readonly AdaptiveLoadPolicy _policy = new();
    private readonly AdaptiveLoadWindow _recoveryWindow = new();
    public AdaptiveWorkBudget BackgroundWork { get; } = new();
    private AdaptiveLoadProfile _profile;
    private bool _enabled, _applying, _settingsDirty;
    private long _batchStart;
    private int _batchTicks, _workTicks;
    private double _workMs, _sampleAt, _lastReportAt;
    private uint _sampleTick;
    public bool Enabled => _enabled;
    public int Level => _enabled ? _profile.Level : 0;
    public bool FreezeInactive => _enabled && _profile.FreezeInactive;
    public double Tps { get; private set; }
    public double Fps { get; private set; }
    public double TickWorkMs { get; private set; }
    public double RecoveryTps => _recoveryWindow.Tps;
    public double RecoveryWorkMs => _recoveryWindow.WorkMs;
    public double BackgroundFactor => _enabled ? _profile.BackgroundFactor : 1;
    public double GenerationBudgetSeconds => .002 * BackgroundFactor;
    public string Reason => _policy.Reason;
    private string ReasonText => Reason switch
    {
        "manual" => "ручной уровень", "normal" => "обычный режим", "fps_below_target" => "FPS ниже цели",
        "tps_below_target" => "TPS ниже порога",
        "tick_budget" => "исчерпан бюджет тика", "headroom_recovered" => "появился запас времени",
        "maximum_quality_reduction" => "достигнут предел упрощения", _ => "ожидание замеров",
    };
    public int QueuedGenerations { get; set; }
    public string Status => !_enabled ? "Адаптивная нагрузка: выключена" :
        $"Адаптивная нагрузка: уровень {Level}/5 · {Fps:F1} FPS · {Tps:F1} TPS · {TickWorkMs:F1} мс · {ReasonText} · очередь генерации {QueuedGenerations}";

    public override void Initialize()
    {
        UpdatesBefore.Add(typeof(AtmosphereSystem));
        UpdatesBefore.Add(typeof(NPCSystem));
        InitializeTuning();
        _players.PlayerStatusChanged += OnAdaptivePlayerStatus;
        Subs.CVar(_config, AdaptiveLoadCVars.Enabled, SetEnabled, true);
        Subs.CVar(_config, AdaptiveLoadCVars.ForcedLevel, _ => _settingsDirty = true);
        Subs.CVar(_config, AdaptiveLoadCVars.MaximumLevel, _ => _settingsDirty = true);
        Subs.CVar(_config, AdaptiveLoadCVars.MinimumPvsRange, _ => _settingsDirty = true);
        SubscribeLocalEvent<RoundRestartCleanupEvent>(_ => ResetRound());
    }

    public override void Shutdown()
    {
        SetEnabled(false);
        _players.PlayerStatusChanged -= OnAdaptivePlayerStatus;
        foreach (var setting in _settings) setting.Dispose();
    }

    private void SetEnabled(bool value)
    {
        if (_enabled == value) return;
        if (value) foreach (var setting in _settings) setting.Capture();
        _enabled = value; _policy.Reset(); _profile = default;
        _recoveryWindow.Clear();
        _batchStart = 0; _batchTicks = _workTicks = 0; _workMs = 0;
        _atmosWork = _npcWork = 0;
        _sampleAt = _clock.RealTime.TotalSeconds; _sampleTick = _clock.CurTick.Value;
        _settingsDirty = value;
        if (!value) RestoreTuning();
        Publish("enabled=" + value);
    }

    private void ResetRound()
    {
        RestoreTuning(); _policy.Reset(); _profile = default; _settingsDirty = _enabled;
        _recoveryWindow.Clear();
        _sampleAt = _clock.RealTime.TotalSeconds; _sampleTick = _clock.CurTick.Value;
        _workTicks = _batchTicks = 0; _workMs = 0; _batchStart = 0;
        _atmosWork = _npcWork = 0;
        ClearActivity();
    }

    // Called at the real content PreEngine / FramePreEngine boundaries. The batch includes PVS,
    // excludes intentional main-loop sleep, and can contain several catch-up ticks.
    public void BeginTick()
    {
        BackgroundWork.Begin(_enabled && Level > 0, BackgroundFactor, TickWorkMs);
        PublishPhysicsCounters();
        if (!_enabled) return;
        if (_batchTicks++ == 0) _batchStart = Stopwatch.GetTimestamp();
    }

    public void EndTickBatch()
    {
        if (_enabled && _clock.Paused)
        {
            _sampleAt = _clock.RealTime.TotalSeconds; _sampleTick = _clock.CurTick.Value;
            _workMs = 0; _workTicks = _batchTicks = 0; _batchStart = 0;
            _atmosWork = _npcWork = 0; _policy.PauseObservation();
            _recoveryWindow.Clear();
            return;
        }
        if (!_enabled || _batchTicks == 0) return;
        _workMs += Stopwatch.GetElapsedTime(_batchStart).TotalMilliseconds;
        _workTicks += _batchTicks; _batchTicks = 0; _batchStart = 0;
    }

    public override void Update(float frameTime)
    {
        if (!_enabled) return;
        var now = _clock.RealTime.TotalSeconds;
        var window = now - _sampleAt;
        if (window >= 1)
        {
            var tick = _clock.CurTick.Value;
            if (tick >= _sampleTick && _workTicks > 0)
            {
                Tps = (tick - _sampleTick) / window; TickWorkMs = _workMs / _workTicks;
                _recoveryWindow.Add(window, tick - _sampleTick, _workMs, _workTicks);
                var previous = _profile;
                var forced = _config.GetCVar(AdaptiveLoadCVars.ForcedLevel);
                Fps = _clock.FramesPerSecondAvg;
                var level = _policy.Observe(now, Fps, Tps, TickWorkMs, _config.GetCVar(AdaptiveLoadCVars.MaximumLevel),
                    forced,
                    SafeSeconds(_config.GetCVar(AdaptiveLoadCVars.DegradeSeconds), 2, 1, 30),
                    SafeSeconds(_config.GetCVar(AdaptiveLoadCVars.RecoverSeconds), 20, 5, 300),
                    RecoveryTps, RecoveryWorkMs);
                var pressure = forced >= 0 ? AdaptiveLoadPressure.All : level == 0 ? AdaptiveLoadPressure.None : SelectPressure();
                // Add newly expensive subsystems immediately; remove mitigations only on a recovery step.
                if (forced < 0 && level > 0 && previous.Level > 0 && level >= previous.Level) pressure |= previous.Pressure;
                _profile = new(level, pressure);
                if (_profile != previous) _settingsDirty = true;
            }
            _sampleAt = now; _sampleTick = tick; _workMs = 0; _workTicks = 0;
            _atmosWork = _npcWork = 0;
        }
        if (_settingsDirty)
        {
            var forced = _config.GetCVar(AdaptiveLoadCVars.ForcedLevel);
            var maximum = Math.Clamp(_config.GetCVar(AdaptiveLoadCVars.MaximumLevel), 0, 5);
            if (forced >= 0)
            {
                _policy.Observe(now, Fps, Tps, TickWorkMs, maximum, forced, 2, 20);
                _profile = new(_policy.Level, AdaptiveLoadPressure.All);
            }
            else _profile = _profile with { Level = Math.Min(_profile.Level, maximum) };
            ApplyTuning(); _settingsDirty = false;
            Publish("settings_applied");
        }
        else if (now - _lastReportAt >= 30)
        {
            // Keep historical graphs and queue diagnostics useful even without quality transitions.
            _lastReportAt = now;
            EntityManager.System<PerformanceMonitorSystem>().RecordAdaptiveLoad(Report("sample"));
        }
    }

    private AdaptiveLoadPressure SelectPressure()
    {
        var costs = EntityManager.System<PerformanceMonitorSystem>().AdaptivePhaseCosts();
        if (costs is not { } sample || TickWorkMs <= 0) return AdaptiveLoadPressure.All;
        var pressure = AdaptiveLoadPressure.None;
        if (sample.Physics >= TickWorkMs * .15) pressure |= AdaptiveLoadPressure.Physics;
        if (sample.Pvs >= TickWorkMs * .15) pressure |= AdaptiveLoadPressure.Pvs;
        if (WorkMilliseconds(_atmosWork) >= TickWorkMs * .1) pressure |= AdaptiveLoadPressure.Atmosphere;
        if (WorkMilliseconds(_npcWork) >= TickWorkMs * .1) pressure |= AdaptiveLoadPressure.Npc;
        return pressure == AdaptiveLoadPressure.None ? AdaptiveLoadPressure.All : pressure;
    }

    private void Publish(string change)
    {
        _lastReportAt = _clock.RealTime.TotalSeconds;
        var text = Report(change);
        Log.Info(text);
        EntityManager.System<PerformanceMonitorSystem>().RecordAdaptiveLoad(text);
    }

    private string Report(string change) => FormattableString.Invariant(
        $"Adaptive load: enabled={Enabled} level={Level} fps={Fps:F2} tps={Tps:F2} work_ms={TickWorkMs:F2} recovery_tps={RecoveryTps:F2} recovery_work_ms={RecoveryWorkMs:F2} queued={QueuedGenerations} background_budget_ms={BackgroundWork.BudgetMilliseconds:F3} background_used_ms={BackgroundWork.UsedMilliseconds:F3} deferred_slices={BackgroundWork.Deferred} dormant_body_checks={DormantBodyChecks} pressure={_profile.Pressure} reason={Reason} change={change} settings={Actions}");

    private static double SafeSeconds(float value, double fallback, double min, double max)
        => float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
}
