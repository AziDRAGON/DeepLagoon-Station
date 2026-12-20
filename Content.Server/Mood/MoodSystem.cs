using Content.Server.Chat.Managers;
using Content.Server.Popups;
using Content.Shared.Alert;
using Content.Shared.Chat;
using Content.Shared.Damage;
using Content.Shared.FixedPoint;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Components;
using Content.Shared.Mobs.Systems;
using Content.Shared.Movement.Systems;
using Content.Shared.Mood;
using Content.Shared.Overlays;
using Content.Shared.Popups;
using Robust.Shared.Prototypes;
using Timer = Robust.Shared.Timing.Timer;
using Robust.Server.Player;
using Robust.Shared.Configuration;
using Content.Shared.CCVar;
using Robust.Shared.Utility;
using Robust.Shared.Timing;

namespace Content.Server.Mood;

public sealed partial class MoodSystem : EntitySystem
{
    [Dependency] private IChatManager _сhatManager = default!;
    [Dependency] private IConfigurationManager _config = default!;
    [Dependency] private IPlayerManager _playerManager = default!;
    [Dependency] private IPrototypeManager _prototypeManager = default!;

    [Dependency] private AlertsSystem _alerts = default!;
    [Dependency] private MobThresholdSystem _mobThreshold = default!;
    [Dependency] private MovementSpeedModifierSystem _movementSpeedModifier = default!;
    [Dependency] private PopupSystem _popup = default!;
    [Dependency] private IGameTiming _timing = default!;

    private const string CombatAdrenaline = "DLCombatAdrenaline";
    private const string CombatExhaustion = "DLCombatExhaustion";
    private static readonly TimeSpan CombatWindow = TimeSpan.FromSeconds(10);

    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<MoodComponent, ComponentStartup>(OnInit);
        SubscribeLocalEvent<MoodComponent, ComponentShutdown>(OnShutdown);
        SubscribeLocalEvent<MoodComponent, MobStateChangedEvent>(OnMobStateChanged);
        SubscribeLocalEvent<MoodComponent, MoodEffectEvent>(OnMoodEffect);
        SubscribeLocalEvent<MoodComponent, DamageChangedEvent>(OnDamageChange);
        SubscribeLocalEvent<MoodComponent, MoodRemoveEffectEvent>(OnRemoveEffect);
        SubscribeLocalEvent<MoodComponent, ShowMoodAlertEvent>(OnShowMoodAlert);
        Subs.CVar(_config, CCVars.MoodEnabled, OnEnabledChanged);
        Subs.CVar(_config, CCVars.MoodIncreasesSpeed, _ => RefreshMoodSpeedModifiers());
        Subs.CVar(_config, CCVars.MoodDecreasesSpeed, _ => RefreshMoodSpeedModifiers());
    }

    private void OnEnabledChanged(bool enabled)
    {
        var query = EntityQueryEnumerator<MoodComponent>();
        while (query.MoveNext(out var uid, out var mood))
        {
            if (enabled)
            {
                EnsureComp<NetMoodComponent>(uid);
                RefreshMood(uid, mood);
                DoMoodThresholdsEffects(uid, mood, force: true);
            }
            else
            {
                ClearCombatDamage(mood);
                _alerts.ClearAlertCategory(uid, mood.MoodCategory);
                RemComp<SaturationScaleOverlayComponent>(uid);
                RemComp<NetMoodComponent>(uid);
                if (mood.CritThresholdBeforeModify > FixedPoint2.Zero
                    && TryComp<MobThresholdsComponent>(uid, out var thresholds))
                    _mobThreshold.SetMobStateThreshold(uid, mood.CritThresholdBeforeModify, MobState.Critical, thresholds);
            }
            _movementSpeedModifier.RefreshMovementSpeedModifiers(uid);
        }
    }

    private void OnShowMoodAlert(EntityUid uid, MoodComponent component, ShowMoodAlertEvent args)
    {
        if (!_playerManager.TryGetSessionByEntity(uid, out var session))
            return;

        var msg = $"{Loc.GetString("mood-show-effects-start")}\n";

        foreach (var (_, protoId) in component.CategorisedEffects)
        {
            if (!_prototypeManager.TryIndex<MoodEffectPrototype>(protoId, out var proto)
                || proto.Hidden)
                continue;

            var color = proto.MoodChange > 0 ? "#008000" : "#BA0000";
            msg += $"[font size=10][color={color}]{proto.Description}[/color][/font]\n";
        }

        foreach (var (protoId, _) in component.UncategorisedEffects)
        {
            if (!_prototypeManager.TryIndex<MoodEffectPrototype>(protoId, out var proto)
                || proto.Hidden)
                continue;

            var color = proto.MoodChange > 0 ? "#008000" : "#BA0000";
            msg += $"[font size=10][color={color}]{proto.Description}[/color][/font]\n";
        }

        _сhatManager.ChatMessageToOne(
            ChatChannel.Emotes,
            msg,
            msg,
            EntityUid.Invalid,
            false,
            session.Channel);
    }

    private void OnShutdown(EntityUid uid, MoodComponent component, ComponentShutdown args)
    {
        _alerts.ClearAlertCategory(uid, component.MoodCategory);
        RemComp<SaturationScaleOverlayComponent>(uid);
        RemComp<NetMoodComponent>(uid);
    }

    private void OnRemoveEffect(EntityUid uid, MoodComponent component, MoodRemoveEffectEvent args)
    {
        if (!_config.GetCVar(CCVars.MoodEnabled))
            return;

        if (component.UncategorisedEffects.TryGetValue(args.EffectId, out _))
            RemoveTimedOutEffect(uid, args.EffectId);
        else
        {
            foreach (var (category, id) in component.CategorisedEffects)
                if (id == args.EffectId)
                {
                    RemoveTimedOutEffect(uid, args.EffectId, category);
                    return;
                }
        }
    }

    private float GetSprintSpeedModifier(MoodComponent component, MoodThreshold threshold)
    {
        if (threshold is > MoodThreshold.Meh and < MoodThreshold.Good or MoodThreshold.Dead)
            return 1f;

        // This ridiculous math serves a purpose making high mood less impactful on movement speed than low mood
        return Math.Clamp(
                (component.CurrentMoodLevel >= component.MoodThresholds[MoodThreshold.Neutral])
                    ? _config.GetCVar(CCVars.MoodIncreasesSpeed)
                        ? MathF.Pow(component.SpeedBonusGrowth, component.CurrentMoodLevel - component.MoodThresholds[MoodThreshold.Neutral])
                        : 1
                    : _config.GetCVar(CCVars.MoodDecreasesSpeed)
                        ? 2 - component.MoodThresholds[MoodThreshold.Neutral] / component.CurrentMoodLevel
                        : 1,
                component.MinimumSpeedModifier,
                component.MaximumSpeedModifier);
    }

    private void RefreshMoodSpeedModifiers()
    {
        var query = EntityQueryEnumerator<MoodComponent, NetMoodComponent>();
        while (query.MoveNext(out var uid, out var mood, out var netMood))
        {
            var modifier = GetSprintSpeedModifier(mood, mood.CurrentMoodThreshold);
            if (netMood.SprintSpeedModifier == modifier)
                continue;

            netMood.SprintSpeedModifier = modifier;
            Dirty(uid, netMood);
            _movementSpeedModifier.RefreshMovementSpeedModifiers(uid);
        }
    }

    private void OnMoodEffect(EntityUid uid, MoodComponent component, MoodEffectEvent args)
    {
        if (!_config.GetCVar(CCVars.MoodEnabled)
            || !_prototypeManager.TryIndex<MoodEffectPrototype>(args.EffectId, out var prototype) )
            return;

        var ev = new OnMoodEffect(uid, args.EffectId, args.EffectModifier, args.EffectOffset);
        RaiseLocalEvent(uid, ref ev);

        ApplyEffect(uid, component, prototype, ev.EffectModifier, ev.EffectOffset);
    }

    private void ApplyEffect(EntityUid uid, MoodComponent component, MoodEffectPrototype prototype, float eventModifier = 1, float eventOffset = 0)
    {
        // Apply categorised effect
        if (prototype.Category != null)
        {
            if (component.CategorisedEffects.TryGetValue(prototype.Category, out var oldPrototypeId))
            {
                if (!_prototypeManager.TryIndex<MoodEffectPrototype>(oldPrototypeId, out var oldPrototype))
                    return;

                // Don't send the moodlet popup if we already have the moodlet.
                if (!component.CategorisedEffects.ContainsValue(prototype.ID))
                    SendEffectText(uid, prototype);

                if (prototype.ID != oldPrototype.ID)
                    component.CategorisedEffects[prototype.Category] = prototype.ID;
            }
            else
                component.CategorisedEffects.Add(prototype.Category, prototype.ID);

            component.CategorisedChanges[prototype.Category] = prototype.MoodChange * eventModifier + eventOffset;
        }
        // Apply uncategorised effect
        else
        {
            var moodChange = prototype.MoodChange * eventModifier + eventOffset;
            if (moodChange == 0)
                return;

            // Don't send the moodlet popup if we already have the moodlet.
            if (!component.UncategorisedEffects.ContainsKey(prototype.ID))
                SendEffectText(uid, prototype);

            component.UncategorisedEffects[prototype.ID] = moodChange;


        }

        var version = ++component.NextEffectVersion;
        component.EffectVersions[prototype.ID] = version;
        if (prototype.Timeout > 0)
            Timer.Spawn(TimeSpan.FromSeconds(prototype.Timeout), () =>
            {
                if (TryComp<MoodComponent>(uid, out var current)
                    && current == component
                    && current.EffectVersions.GetValueOrDefault(prototype.ID) == version)
                    RemoveTimedOutEffect(uid, prototype.ID, prototype.Category);
            });

        RefreshMood(uid, component);
    }

    private void SendEffectText(EntityUid uid, MoodEffectPrototype prototype)
    {
        if (prototype.Hidden)
            return;

        _popup.PopupEntity(prototype.Description, uid, uid, (prototype.MoodChange > 0) ? PopupType.Medium : PopupType.MediumCaution);
    }

    private void RemoveTimedOutEffect(EntityUid uid, string prototypeId, string? category = null)
    {
        if (!TryComp<MoodComponent>(uid, out var comp))
            return;

        if (category == null)
        {
            if (!comp.UncategorisedEffects.Remove(prototypeId))
                return;
        }
        else
        {
            if (!comp.CategorisedEffects.TryGetValue(category, out var currentProtoId)
                || currentProtoId != prototypeId
                || !_prototypeManager.HasIndex<MoodEffectPrototype>(currentProtoId))
                return;
            comp.CategorisedEffects.Remove(category);
            comp.CategorisedChanges.Remove(category);
        }

        comp.EffectVersions.Remove(prototypeId);
        ReplaceMood(uid, prototypeId);
        RefreshMood(uid, comp);
    }

    /// <summary>
    ///     Some moods specifically create a moodlet upon expiration. This is normally used for "Addiction" type moodlets,
    ///     such as a positive moodlet from an addictive substance that becomes a negative moodlet when a timer ends.
    /// </summary>
    /// <remarks>
    ///     Moodlets that use this should probably also share a category with each other, but this isn't necessarily required.
    ///     Only if you intend that "Re-using the drug" should also remove the negative moodlet.
    /// </remarks>
    private void ReplaceMood(EntityUid uid, string prototypeId)
    {
        if (!_prototypeManager.TryIndex<MoodEffectPrototype>(prototypeId, out var proto)
            || proto.MoodletOnEnd is null)
            return;

        var ev = new MoodEffectEvent(proto.MoodletOnEnd);
        EntityManager.EventBus.RaiseLocalEvent(uid, ev);
    }

    private void OnMobStateChanged(EntityUid uid, MoodComponent component, MobStateChangedEvent args)
    {
        if (!_config.GetCVar(CCVars.MoodEnabled))
            return;

        if (args.NewMobState == MobState.Dead && args.OldMobState != MobState.Dead)
        {
            ClearCombatDamage(component);
            // Death ends the positive moodlet early and starts its normal cooldown.
            RemoveTimedOutEffect(uid, CombatAdrenaline);
            var ev = new MoodEffectEvent("Dead");
            RaiseLocalEvent(uid, ev);
        }
        else if (args.OldMobState == MobState.Dead && args.NewMobState != MobState.Dead)
        {
            var ev = new MoodRemoveEffectEvent("Dead");
            RaiseLocalEvent(uid, ev);
        }
        RefreshMood(uid, component);
    }

    // <summary>
    //      Recalculate the mood level of an entity by summing up all moodlets.
    // </summary>
    private void RefreshMood(EntityUid uid, MoodComponent component)
    {
        var amount = 0f;
        var adrenaline = component.UncategorisedEffects.ContainsKey(CombatAdrenaline)
            && TryComp<MobStateComponent>(uid, out var state)
            && state.CurrentState != MobState.Dead;

        foreach (var (category, protoId) in component.CategorisedEffects)
        {
            if (!_prototypeManager.TryIndex<MoodEffectPrototype>(protoId, out var prototype))
                continue;

            var value = component.CategorisedChanges.GetValueOrDefault(category, prototype.MoodChange);
            if (!adrenaline || value >= 0f)
                amount += value;
        }

        foreach (var (_, value) in component.UncategorisedEffects)
        {
            if (!adrenaline || value >= 0f)
                amount += value;
        }

        SetMood(uid, amount, component, refresh: true);
    }

    private void OnInit(EntityUid uid, MoodComponent component, ComponentStartup args)
    {
        if (!_config.GetCVar(CCVars.MoodEnabled))
            return;

        if (_config.GetCVar(CCVars.MoodModifiesThresholds)
            && TryComp<MobThresholdsComponent>(uid, out var mobThresholdsComponent)
            && _mobThreshold.TryGetThresholdForState(uid, MobState.Critical, out var critThreshold, mobThresholdsComponent))
            component.CritThresholdBeforeModify = critThreshold.Value;

        EnsureComp<NetMoodComponent>(uid);
        RefreshMood(uid, component);
    }

    private void SetMood(EntityUid uid, float amount, MoodComponent? component = null, bool force = false, bool refresh = false)
    {
        if (!_config.GetCVar(CCVars.MoodEnabled)
            || !Resolve(uid, ref component)
            || component.CurrentMoodThreshold == MoodThreshold.Dead && !refresh)
            return;

        var neutral = component.MoodThresholds[MoodThreshold.Neutral];
        var ev = new OnSetMoodEvent(uid, amount, false);
        RaiseLocalEvent(uid, ref ev);

        if (ev.Cancelled)
            return;

        uid = ev.Receiver;
        amount = ev.MoodChangedAmount;

        var newMoodLevel = amount + neutral + ev.MoodOffset;
        if (!force)
        {
            newMoodLevel = Math.Clamp(
                newMoodLevel,
                component.MoodThresholds[MoodThreshold.Dead],
                component.MoodThresholds[MoodThreshold.Perfect]);
        }

        component.CurrentMoodLevel = newMoodLevel;
        var threshold = GetMoodThreshold(component);

        if (TryComp<NetMoodComponent>(uid, out var mood))
        {
            mood.CurrentMoodLevel = component.CurrentMoodLevel;
            mood.NeutralMoodThreshold = component.MoodThresholds.GetValueOrDefault(MoodThreshold.Neutral);
            var modifier = GetSprintSpeedModifier(component, threshold);
            var speedChanged = mood.SprintSpeedModifier != modifier;
            mood.SprintSpeedModifier = modifier;
            Dirty(uid, mood);
            if (speedChanged)
                _movementSpeedModifier.RefreshMovementSpeedModifiers(uid);
        }

        RefreshShaders(uid, component.CurrentMoodLevel);
        if (threshold == component.CurrentMoodThreshold)
            return;

        component.CurrentMoodThreshold = threshold;
        DoMoodThresholdsEffects(uid, component);
    }

    private void DoMoodThresholdsEffects(EntityUid uid, MoodComponent? component = null, bool force = false)
    {
        if (!Resolve(uid, ref component)
            || component.CurrentMoodThreshold == component.LastThreshold && !force)
            return;

        var modifier = GetMovementThreshold(component.CurrentMoodThreshold);

        // Modify mob stats
        if (modifier != GetMovementThreshold(component.LastThreshold))
            SetCritThreshold(uid, component, modifier);

        // Modify interface
        if (component.MoodThresholdsAlerts.TryGetValue(component.CurrentMoodThreshold, out var alertId))
            _alerts.ShowAlert(uid, alertId);
        else
            _alerts.ClearAlertCategory(uid, component.MoodCategory);

        component.LastThreshold = component.CurrentMoodThreshold;
    }

    private void RefreshShaders(EntityUid uid, float mood)
    {
        EnsureComp<SaturationScaleOverlayComponent>(uid, out var comp);
        comp.SaturationScale = mood / 50;
        Dirty(uid, comp);
    }

    private void SetCritThreshold(EntityUid uid, MoodComponent component, int modifier)
    {
        if (!_config.GetCVar(CCVars.MoodModifiesThresholds)
            || !TryComp<MobThresholdsComponent>(uid, out var mobThresholds)
            || !_mobThreshold.TryGetThresholdForState(uid, MobState.Critical, out var key))
            return;

        if (component.CritThresholdBeforeModify <= FixedPoint2.Zero)
            component.CritThresholdBeforeModify = key.Value;

        var newKey = modifier switch
        {
            1 => FixedPoint2.New(component.CritThresholdBeforeModify.Float() * component.IncreaseCritThreshold),
            -1 => FixedPoint2.New(component.CritThresholdBeforeModify.Float() * component.DecreaseCritThreshold),
            _ => component.CritThresholdBeforeModify,
        };

        _mobThreshold.SetMobStateThreshold(uid, newKey, MobState.Critical, mobThresholds);
    }

    private MoodThreshold GetMoodThreshold(MoodComponent component, float? moodLevel = null)
    {
        moodLevel ??= component.CurrentMoodLevel;
        var result = MoodThreshold.Dead;
        var value = component.MoodThresholds[MoodThreshold.Perfect];

        foreach (var threshold in component.MoodThresholds)
            if (threshold.Value <= value && threshold.Value >= moodLevel)
            {
                result = threshold.Key;
                value = threshold.Value;
            }

        return result;
    }

    private int GetMovementThreshold(MoodThreshold threshold) =>
        threshold switch
        {
            >= MoodThreshold.Good => 1,
            <= MoodThreshold.Meh => -1,
            _ => 0,
        };

    private void OnDamageChange(EntityUid uid, MoodComponent component, DamageChangedEvent args)
    {
        if (!_mobThreshold.TryGetPercentageForState(uid, MobState.Critical, args.Damageable.TotalDamage, out var damage))
            return;

        var protoId = "HealthNoDamage";
        var value = component.HealthMoodEffectsThresholds["HealthNoDamage"];

        foreach (var threshold in component.HealthMoodEffectsThresholds)
            if (threshold.Value <= damage && threshold.Value >= value)
            {
                protoId = threshold.Key;
                value = threshold.Value;
            }

        var ev = new MoodEffectEvent(protoId);
        RaiseLocalEvent(uid, ev);
        TrackCombatAdrenaline(uid, component, args);
    }

    private static void ClearCombatDamage(MoodComponent component)
    {
        component.CombatHits.Clear();
        component.CombatAdrenalineDamage = FixedPoint2.Zero;
    }

    private void TrackCombatAdrenaline(EntityUid uid, MoodComponent component, DamageChangedEvent args)
    {
        if (!_config.GetCVar(CCVars.MoodEnabled)
            || !args.DamageIncreased || args.DamageDelta == null
            || !TryComp<MobStateComponent>(uid, out var state) || state.CurrentState != MobState.Alive
            || component.UncategorisedEffects.ContainsKey(CombatAdrenaline)
            || component.UncategorisedEffects.ContainsKey(CombatExhaustion)
            || args.OriginFlag is DamageableSystem.DamageOriginFlag.Chemical
                or DamageableSystem.DamageOriginFlag.Barotrauma
                or DamageableSystem.DamageOriginFlag.BodyInsurance
                or DamageableSystem.DamageOriginFlag.BloodFeeding)
            return;

        var damage = FixedPoint2.Zero;
        foreach (var (type, delta) in args.DamageDelta.DamageDict)
        {
            if (type is "Blunt" or "Slash" or "Piercing" or "Heat" or "Cold" or "Shock" or "Caustic")
                damage += FixedPoint2.Max(FixedPoint2.Zero, delta);
        }

        if (damage <= FixedPoint2.Zero)
            return;

        var now = _timing.CurTime;
        // Expire only old hits. A later burst can straddle the first hit's deadline.
        while (component.CombatHits.TryPeek(out var hit) && now - hit.Time > CombatWindow)
        {
            component.CombatHits.Dequeue();
            component.CombatAdrenalineDamage -= hit.Damage;
        }

        component.CombatHits.Enqueue((now, damage));
        component.CombatAdrenalineDamage += damage;
        if (component.CombatAdrenalineDamage < 25)
            return;

        ClearCombatDamage(component);
        var ev = new MoodEffectEvent(CombatAdrenaline);
        RaiseLocalEvent(uid, ev);
    }
}
