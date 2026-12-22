using System.Globalization;
using System.Linq;
using Content.Client.Actions;
using Content.Shared.ActionBlocker;
using Content.Shared.Actions;
using Content.Shared.Chat;
using Content.Shared.Chat.Prototypes;
using Content.Shared.Speech;
using Content.Shared.Speech.Components;
using Content.Shared.Whitelist;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;

namespace Content.Client._DeepLagoon.WebUI;

/// <summary>One availability check for shortcuts; the server remains authoritative.</summary>
public sealed partial class EmoteShortcutSystem : EntitySystem
{
    [Dependency] private ISharedPlayerManager _player = default!;
    [Dependency] private IPrototypeManager _prototypes = default!;
    [Dependency] private ILocalizationManager _localization = default!;
    [Dependency] private EntityWhitelistSystem _whitelist = default!;

    private List<EmotePrototype> _available = new();
    private List<EmotePrototype> _candidates = new();
    private EntityUid? _displayPlayer;
    private CultureInfo? _displayCulture;
    private CultureInfo? _sortCulture;
    private IReadOnlyList<(string Id, string Name)>? _displayOptions;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<PrototypesReloadedEventArgs>(OnPrototypesReloaded);
    }

    private void OnPrototypesReloaded(PrototypesReloadedEventArgs args)
    {
        if (args.WasModified<EmotePrototype>())
            _displayOptions = null;
    }

    public IReadOnlyList<(string Id, string Name)> DisplayOptions()
    {
        var player = _player.LocalEntity;
        _candidates.Clear();
        if (player is { } uid)
        {
            TryComp<SpeechComponent>(uid, out var speech);
            // Membership can change through component replication or whitelist updates.
            foreach (var emote in _prototypes.EnumeratePrototypes<EmotePrototype>())
            {
                if (CanPlay(uid, speech, emote))
                    _candidates.Add(emote);
            }
        }

        var culture = _localization.DefaultCulture;
        var sortCulture = CultureInfo.CurrentCulture;
        if (_displayOptions != null && _displayPlayer == player && Equals(_displayCulture, culture) &&
            Equals(_sortCulture, sortCulture) && _available.SequenceEqual(_candidates))
            return _displayOptions;

        (_available, _candidates) = (_candidates, _available);
        _displayPlayer = player;
        _displayCulture = culture;
        _sortCulture = sortCulture;
        return _displayOptions = _available.Select(emote => (Id: emote.ID, Name: Loc.GetString(emote.Name)))
            .OrderBy(emote => emote.Name)
            .ToArray();
    }

    internal bool CanPlay(EntityUid player, SpeechComponent? speech, EmotePrototype emote)
    {
        if (emote.Category == EmoteCategory.Invalid || emote.ChatTriggers.Count == 0 ||
            !emote.Available && speech?.AllowedEmotes.Contains(emote.ID) != true ||
            _whitelist.IsBlacklistPass(emote.Blacklist, player))
            return false;

        // Respirator is server-only. MobArachnid declares it, and the server still checks
        // the live component before playing the emote.
        return _whitelist.IsWhitelistPassOrNull(emote.Whitelist, player) ||
               emote.ID == "Gasp" && emote.Whitelist?.Components is ["Respirator"] &&
               MetaData(player).EntityPrototype?.ID == "MobArachnid";
    }

    public bool CanPlay(string id)
    {
        if (_player.LocalEntity is not { } player || !_prototypes.TryIndex<EmotePrototype>(id, out var emote))
            return false;

        TryComp<SpeechComponent>(player, out var speech);
        return CanPlay(player, speech, emote);
    }

    public bool TryPlay(string id, bool fromKey = false)
    {
        if (!CanPlay(id))
            return false;

        if (fromKey)
        {
            if (_player.LocalEntity is not { } uid || !EntityManager.System<ActionBlockerSystem>().CanEmote(uid))
                return false;

            // Preserve the actor's own scream action, including mute and cooldown checks.
            if (TryComp<VocalComponent>(uid, out var vocal) && vocal.ScreamId.Id == id && vocal.ScreamAction != null)
            {
                if (vocal.ScreamActionEntity is not { } action || !TryComp<InstantActionComponent>(action, out var instant))
                    return false;

                EntityManager.System<ActionsSystem>().TriggerAction(action, instant);
                return true;
            }
        }

        RaisePredictiveEvent(new PlayEmoteMessage(new ProtoId<EmotePrototype>(id)));
        return true;
    }
}
