using System.Linq;
using Content.Server._DeepLagoon.BodyCustomization;
using Content.Server.Chat.Managers;
using Content.Server.Chat.Systems;
using Content.Shared.Chat;
using Content.Shared.ActionBlocker;
using Content.Shared.Speech.Components;
using Content.Shared.Humanoid;
using Content.Shared.Mobs.Components;
using Content.Shared.Mobs.Systems;
using Content.Shared._DeepLagoon.InteractionPanel;
using Robust.Server.Audio;
using Robust.Shared.Audio;
using Robust.Shared.Configuration;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.Server._DeepLagoon.InteractionPanel;

public sealed partial class InteractionPanelArousalSystem : EntitySystem
{
    [Dependency] private IPrototypeManager _prototypes = default!;
    [Dependency] private AudioSystem _audio = default!;
    [Dependency] private IRobustRandom _random = default!;
    [Dependency] private IChatManager _chat = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private BodyCustomizationSystem _bodyCustomization = default!;
    [Dependency] private INetConfigurationManager _cfg = default!;
    [Dependency] private ChatSystem _chatSystem = default!;
    [Dependency] private ActionBlockerSystem _blocker = default!;
    [Dependency] private InteractionPanelCoverageSystem _coverage = default!;
    private TimeSpan _nextRefresh;
    private TimeSpan _lastRefresh;
    private InteractionPanelArousalPrototype Settings => _prototypes.Index<InteractionPanelArousalPrototype>(new ProtoId<InteractionPanelArousalPrototype>("InteractionPanelArousal"));

    public void InitializeMob(EntityUid uid)
    {
        var arousal = EnsureComp<InteractionPanelArousalComponent>(uid);
        RefreshMaximum(uid, arousal);
        EnsureComp<BlueMoonPhysiologyComponent>(uid);
        UpdateBodyArousal(uid, arousal);
    }

    public float Maximum(EntityUid uid) => BlueMoonArousalRules.Threshold(Preferences(uid).Tolerance);

    public BlueMoonPreferences Preferences(EntityUid uid) =>
        TryComp<InteractionPanelPreferencesComponent>(uid, out var preferences)
            ? preferences.Profile.ArousalPreferences.Sanitize() : new();

    private void RefreshMaximum(EntityUid uid, InteractionPanelArousalComponent arousal)
    {
        var preferences = Preferences(uid);
        var maximum = BlueMoonArousalRules.Threshold(preferences.Tolerance);
        var parts = ProducingParts(uid);
        if (arousal.Maximum == maximum && arousal.Physiology == preferences && arousal.ProducingParts.SequenceEqual(parts)) return;
        arousal.ProducingParts = parts;
        arousal.Maximum = maximum;
        arousal.Physiology = preferences;
        Dirty(uid, arousal);
    }

    public override void Initialize()
    {
        base.Initialize();
        InitializePhysiology();
    }

    public override void Update(float frameTime)
    {
        if (_timing.CurTime < _nextRefresh) return;
        var elapsed = Math.Max(0, (float)(_timing.CurTime - _lastRefresh).TotalSeconds);
        _lastRefresh = _timing.CurTime;
        _nextRefresh = _timing.CurTime + TimeSpan.FromSeconds(1);
        var query = EntityQueryEnumerator<InteractionPanelArousalComponent>();
        while (query.MoveNext(out var uid, out var arousal))
        {
            SyncPreferences(uid, arousal);
            RefreshMaximum(uid, arousal);
            var previous = arousal.Current;
            arousal.Current = Math.Max(0, arousal.Current - Math.Max(0, Settings.DecayPerSecond) * elapsed);
            if (arousal.Current != previous) Dirty(uid, arousal);
            UpdateBodyArousal(uid, arousal);
            UpdatePhysiology(uid);
        }
    }

    private void SyncPreferences(EntityUid uid, InteractionPanelArousalComponent arousal)
    {
        if (!TryComp<ActorComponent>(uid, out var actor)) return;
        arousal.AutomaticMoans = _cfg.GetClientCVar(actor.PlayerSession.Channel, InteractionPanelCVars.AutomaticMoans);
        arousal.MoanChance = InteractionPanelArousalRules.ClampMoanChance(_cfg.GetClientCVar(actor.PlayerSession.Channel, InteractionPanelCVars.MoanChance));
        arousal.ArousalMultiplier = InteractionPanelArousalRules.ClampMultiplier(_cfg.GetClientCVar(actor.PlayerSession.Channel, InteractionPanelCVars.ArousalMultiplier));
    }

    private bool EroticEffectsAllowed(EntityUid uid) => Preferences(uid).Enabled;

    private void TryInteractionMoan(EntityUid uid, EntityUid partner, InteractionPanelArousalComponent arousal, float amount)
    {
        if (amount <= 0 || !arousal.AutomaticMoans || !EroticEffectsAllowed(uid)) return;
        var custom = TryComp<ActorComponent>(uid, out var actor)
            && _cfg.GetClientCVar(actor.PlayerSession.Channel, InteractionPanelCVars.CustomMoanChance);
        if (custom && !InteractionPanelArousalRules.CanMoan(arousal.Current, arousal.Maximum, arousal.AutomaticMoans, arousal.MoanChance)) return;
        var chance = custom ? arousal.MoanChance : BlueMoonArousalRules.MoanChance(arousal.Current, arousal.Maximum);
        if (!_random.Prob(chance / 100)) return;
        if (PanelVoice(CompOrNull<HumanoidAppearanceComponent>(uid)) is { } voice)
            PlayTrill(uid, partner, arousal, voice);
        else
            _chatSystem.TryEmoteWithChat(uid, "ExtendedMoan");
    }

    private const string ArachnidVoice = "ArachnidPanelTrills";

    private static string? PanelVoice(HumanoidAppearanceComponent? appearance) => appearance?.Species.Id switch
    {
        "Ariral" => "AriralPanelTrills",
        "Arachnid" => ArachnidVoice,
        _ => null,
    };

    private void PlayTrill(EntityUid uid, EntityUid partner, InteractionPanelArousalComponent arousal, string voice)
    {
        // Keep this reaction out of public emote chat and positional sound broadcasts.
        if (!arousal.AutomaticMoans || _timing.CurTime < arousal.NextMoanAttempt ||
            !TryComp<ActorComponent>(uid, out var actor) || !HasComp<VocalComponent>(uid) ||
            !_blocker.CanEmote(uid) || !AllowsVoice(uid) || !AllowsVoice(partner))
            return;

        var files = _prototypes.Index<SoundCollectionPrototype>(voice).PickFiles;
        if (files.Count == 0) return;

        var state = EnsureComp<BlueMoonPhysiologyComponent>(uid);
        var skipLast = files.Count > 1 && state.LastTrill >= 0 && state.LastTrill < files.Count;
        var index = _random.Next(files.Count - (skipLast ? 1 : 0));
        if (skipLast && index >= state.LastTrill)
            index++;

        var listeners = Filter.SinglePlayer(actor.PlayerSession);
        if (partner != uid && TryComp<ActorComponent>(partner, out var other))
            listeners.AddPlayer(other.PlayerSession);

        var parameters = AudioParams.Default.WithVolume(-5).WithPitchScale(_random.NextFloat(0.95f, 1.05f));
        _audio.PlayGlobal(new SoundPathSpecifier(files[index]), listeners, false, parameters);
        state.LastTrill = index;
        arousal.NextMoanAttempt = _timing.CurTime + TimeSpan.FromSeconds(2.5);
    }

    private bool AllowsVoice(EntityUid uid) =>
        TryComp<InteractionPanelPreferencesComponent>(uid, out var prefs) &&
        prefs.Profile.ERPConsent != InteractionPanelConsent.No && prefs.Profile.ArousalPreferences.Enabled;

    public void AdjustArousal(EntityUid source, EntityUid target, float amount, bool interaction = true,
        string? bodyPart = null, string? fluidDestination = null, float? rawLimit = null)
    {
        if (!float.IsFinite(amount) || !TryComp<MobStateComponent>(target, out var mob)
            || mob.CurrentState != Content.Shared.Mobs.MobState.Alive || !EroticEffectsAllowed(target)) return;
        var arousal = EnsureComp<InteractionPanelArousalComponent>(target);
        SyncPreferences(target, arousal);
        RefreshMaximum(target, arousal);
        if (arousal.NeverAroused || amount > 0 && (IsChastened(target, bodyPart) || _coverage.IsCovered(target, bodyPart))) return;
        if (rawLimit is { } limit)
        {
            if (arousal.Current < limit) arousal.Current = Math.Max(0, arousal.Current + amount);
            Dirty(target, arousal);
            UpdateBodyArousal(target, arousal);
            return;
        }
        var preferences = Preferences(target);
        var sensitivity = preferences.Sensitivity(bodyPart);
        var adjusted = amount * BlueMoonArousalRules.StimulationMultiplier(sensitivity);
        if (sensitivity == BlueMoonSensitivity.EdgingOnly && arousal.Current + adjusted >= arousal.Maximum * .8f)
            arousal.Current = arousal.Maximum * .8f - 1;
        var neutral = interaction && TryComp<ActorComponent>(target, out var actor)
            && _cfg.GetClientCVar(actor.PlayerSession.Channel, InteractionPanelCVars.NeutralArousal);
        adjusted = InteractionPanelArousalRules.Gain(adjusted, arousal.ArousalMultiplier, neutral);
        arousal.Current = Math.Max(0, arousal.Current + adjusted);
        Dirty(target, arousal);
        TryInteractionMoan(target, source, arousal, amount * BlueMoonArousalRules.StimulationMultiplier(sensitivity));
        if (interaction && arousal.Current > arousal.Maximum)
            TryClimax(target, source == target ? null : source, bodyPart, fluidDestination);
        UpdateBodyArousal(target, arousal);
    }

    public bool TryClimax(EntityUid uid, EntityUid? partner = null, string? bodyPart = null,
        string? destination = null, EntityUid? container = null, bool allParts = true, bool automaticCycle = true)
    {
        if (!TryComp<MobStateComponent>(uid, out var mob) || mob.CurrentState != Content.Shared.Mobs.MobState.Alive
            || !EroticEffectsAllowed(uid)) return false;
        var arousal = EnsureComp<InteractionPanelArousalComponent>(uid);
        if (arousal.NeverAroused) return false;
        var preferences = Preferences(uid);
        if (automaticCycle)
        {
            arousal.Orgasms++;
            arousal.RecoveryUntil = _timing.CurTime + TimeSpan.FromSeconds(BlueMoonArousalRules.RecoverySeconds(
                preferences.Potency, arousal.Orgasms, _random.NextFloat(30, 90), extendedBranch: true));
        }
        if (!automaticCycle || preferences.Potency == -1 || arousal.Orgasms < preferences.Potency)
            EmitClimaxFluids(uid, partner, allParts ? null : bodyPart, destination, container);
        arousal.Current = 0;
        Dirty(uid, arousal);
        Discharge(partner ?? uid, uid, arousal);
        UpdateBodyArousal(uid, arousal);
        return true;
    }

    private void UpdateBodyArousal(EntityUid uid, InteractionPanelArousalComponent arousal)
    {
        if (!EroticEffectsAllowed(uid) || arousal.NeverAroused || IsChastened(uid, "penis") || _coverage.IsCovered(uid, "penis")) _bodyCustomization.SetGenitalArousal(uid, false);
        else if (arousal.PermanentArousal) _bodyCustomization.SetGenitalArousal(uid, true);
        else _bodyCustomization.UpdateGenitalArousal(uid, arousal.Current, arousal.Maximum);
    }

    public void PlayActionSound(EntityUid user, EntityUid target, InteractionPanelActionDefinition action)
    {
        if (action.Sounds is { } sounds)
        {
            if (sounds.Length > 0) PlayLibrarySound(target, _random.Pick(sounds), user);
        }
        else if (action.Sound != null) PlayLibrarySound(target, action.Sound, user);
    }

    private void PlayLibrarySound(EntityUid target, string id, EntityUid? user = null)
    {
        if (!_prototypes.TryIndex<InteractionPanelSoundPrototype>(id, out var sound)) return;
        // The initiator voices custom actions. Contact sounds still originate at the target.
        if (user is { } speaker && sound.VoiceEmote is { } emote &&
            CompOrNull<HumanoidAppearanceComponent>(speaker)?.Species.Id == "Arachnid")
        {
            if (emote.Id == "ExtendedMoan")
            {
                if (!TryComp<InteractionPanelArousalComponent>(speaker, out var arousal)) return;
                SyncPreferences(speaker, arousal);
                PlayTrill(speaker, target, arousal, ArachnidVoice);
            }
            else if (_blocker.CanEmote(speaker) && TryComp<VocalComponent>(speaker, out var vocal))
                _chatSystem.TryPlayEmoteSound(speaker, vocal.EmoteSounds, emote.Id);
            return;
        }
        var state = sound.ParticipantsOnly ? CompOrNull<BlueMoonPhysiologyComponent>(target) : null;
        var path = sound.Path;
        if (sound.Paths is { } paths)
        {
            if (paths.Length == 0) return;
            var skip = paths.Length > 1 && state?.LastPrivateSound is { } last ? Array.IndexOf(paths, last) : -1;
            var index = _random.Next(paths.Length - (skip >= 0 ? 1 : 0));
            path = paths[skip >= 0 && index >= skip ? index + 1 : index];
        }
        if (string.IsNullOrWhiteSpace(path)) return;
        var volume = float.IsFinite(sound.Volume) ? Math.Clamp(sound.Volume, -40, 6) : -5;
        if (sound.ParticipantsOnly)
        {
            var listeners = Filter.Empty();
            if (TryComp<ActorComponent>(target, out var recipient))
                listeners.AddPlayer(recipient.PlayerSession);
            if (user != target && TryComp<ActorComponent>(user, out var actor))
                listeners.AddPlayer(actor.PlayerSession);
            _audio.PlayGlobal(new SoundPathSpecifier(path), listeners, false, AudioParams.Default.WithVolume(volume));
            if (state != null) state.LastPrivateSound = path;
            return;
        }
        _audio.PlayPvs(new SoundPathSpecifier(path), target, AudioParams.Default.WithVolume(volume));
    }

    private void Discharge(EntityUid source, EntityUid target, InteractionPanelArousalComponent arousal)
    {
        var settings = Settings;
        var appearance = CompOrNull<HumanoidAppearanceComponent>(target);
        if (PanelVoice(appearance) is { } voice)
        {
            SyncPreferences(target, arousal);
            PlayTrill(target, source, arousal, voice);
        }
        else
        {
            var sounds = appearance?.Sex switch
            {
                Sex.Male => settings.MaleSounds,
                Sex.Female => settings.FemaleSounds,
                Sex.Unsexed => settings.UnsexedSounds,
                _ => settings.UnknownSounds,
            };
            if (sounds.Length > 0) PlayLibrarySound(target, _random.Pick(sounds));
        }
        var message = Loc.GetString(settings.ResetMessage, ("mob", Content.Shared.IdentityManagement.Identity.Name(target, EntityManager)));
        foreach (var uid in new[] { source, target }.Distinct())
            if (TryComp<ActorComponent>(uid, out var actor))
                _chat.ChatMessageToOne(ChatChannel.Emotes, message, FormattedMessage.EscapeText(message),
                    EntityUid.Invalid, false, actor.PlayerSession.Channel, settings.ChatColor);
    }
}
