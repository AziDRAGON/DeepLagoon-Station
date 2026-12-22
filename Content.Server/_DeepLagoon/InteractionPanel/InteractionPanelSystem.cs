using Content.Server.IdentityManagement;
using Content.Shared.IdentityManagement;
using Content.Shared.IdentityManagement.Components;
using Content.Shared.Database;
using Content.Shared.GameTicking;
using Content.Server.Chat.Managers;
using Content.Shared.Chat;
using Robust.Shared.Utility;
using System.Linq;
using System.Numerics;
using Content.Server.Popups;
using Content.Server._DeepLagoon.Species.Ariral;
using Content.Shared._DeepLagoon.InteractionPanel;
using Content.Shared.ActionBlocker;
using Content.Shared.Clothing;
using Content.Shared.Inventory;
using Content.Shared.Inventory.Events;
using Content.Shared.Examine;
using Content.Shared.Humanoid;
using Content.Shared.Interaction;
using Content.Shared.Mobs.Components;
using Content.Shared.Mobs;
using Content.Shared.Verbs;
using Robust.Server.Audio;
using Robust.Shared.Audio;
using Robust.Shared.Map;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;
using Robust.Shared.Random;

namespace Content.Server._DeepLagoon.InteractionPanel;

public sealed partial class InteractionPanelSystem : EntitySystem
{
    [Dependency] private IdentitySystem _identity = default!;
    [Dependency] private SharedInteractionSystem _interaction = default!;
    [Dependency] private ActionBlockerSystem _blocker = default!;
    [Dependency] private PopupSystem _popup = default!;
    [Dependency] private AudioSystem _audio = default!;
    [Dependency] private IChatManager _chat = default!;
    [Dependency] private InteractionPanelArousalSystem _arousal = default!;
    [Dependency] private AriralContactSystem _ariralContact = default!;
    [Dependency] private InteractionPanelCoverageSystem _coverage = default!;
    [Dependency] private Content.Server._DeepLagoon.LustWish.LustWishPortalSystem _portals = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private IRobustRandom _random = default!;

    private readonly Dictionary<EntityUid, Panel> _panels = new();
    private readonly Dictionary<(EntityUid User, InteractionPanelCategory Category), TimeSpan> _cooldowns = new();
    private static readonly InteractionPanelCategory[] RepeatCategories = Enum.GetValues<InteractionPanelCategory>();
    private readonly Dictionary<(EntityUid User, InteractionPanelCategory Category), Repeat> _repeats = new();
    private TimeSpan _nextUpdate;
    private sealed record Panel(EntityUid Target, ICommonSession Session, TimeSpan Expires);
    private sealed class Repeat(string action, float interval, TimeSpan next)
    {
        public string Action = action;
        public float Interval = interval;
        public TimeSpan Next = next;
    }

    public override void Initialize()
    {
        SubscribeLocalEvent<MobStateComponent, MapInitEvent>(OnMobMapInit);
        SubscribeLocalEvent<HumanoidAppearanceComponent, InteractionPanelProfileLoadedEvent>(OnProfile);
        SubscribeLocalEvent<InteractionPanelPreferencesComponent, GetVerbsEvent<InteractionVerb>>(OnVerbs);
        SubscribeLocalEvent<InteractionPanelPreferencesComponent, ExaminedEvent>(OnExamine);
        SubscribeNetworkEvent<InteractionPanelLibraryRequestEvent>(OnLibraryRequest);
        SubscribeNetworkEvent<InteractionPanelCustomSaveEvent>(OnCustomSave);
        SubscribeNetworkEvent<InteractionPanelCustomDeleteEvent>(OnCustomDelete);
        SubscribeLocalEvent<RoundRestartCleanupEvent>(_ =>
        {
            _repeats.Clear(); _panels.Clear(); _cooldowns.Clear(); _nextManualClimax.Clear();
        });
        SubscribeNetworkEvent<InteractionPanelOpenEvent>(OnOpen);
        SubscribeNetworkEvent<InteractionPanelActionEvent>(OnAction);
        SubscribeNetworkEvent<InteractionPanelRepeatEvent>(OnRepeat);
        SubscribeNetworkEvent<InteractionPanelCloseEvent>(OnClose);
        SubscribeNetworkEvent<InteractionPanelBodyVisibilityEvent>(OnBodyVisibility);
        SubscribeNetworkEvent<InteractionPanelSettingEvent>(OnSetting);
        SubscribeNetworkEvent<InteractionPanelClimaxRequestEvent>(OnClimaxRequest);
        SubscribeLocalEvent<InteractionPanelArousalComponent, BlueMoonClimaxDoAfterEvent>(OnClimaxDoAfter);
        SubscribeLocalEvent<InteractionPanelArousalComponent, ComponentShutdown>((uid, _, _) => { _nextManualClimax.Remove(uid); });
        SubscribeLocalEvent<HumanoidAppearanceComponent, Content.Shared._DeepLagoon.BodyCustomization.BodyCustomizationChangedEvent>(OnBodyChanged);
        SubscribeLocalEvent<PrototypesReloadedEventArgs>(OnActionsReloaded);
        SubscribeLocalEvent<InteractionPanelPreferencesComponent, DidEquipEvent>((uid, _, ev) => OnPanelEquipmentChanged(uid, ev.SlotFlags, ev.Equipment));
        SubscribeLocalEvent<InteractionPanelPreferencesComponent, DidUnequipEvent>((uid, _, ev) => OnPanelEquipmentChanged(uid, ev.SlotFlags, ev.Equipment));
        SubscribeLocalEvent<InteractionPanelPreferencesComponent, IdentityChangedEvent>(OnIdentityChanged);
        SubscribeLocalEvent<InteractionPanelPreferencesComponent, WearerMaskToggledEvent>(OnMaskToggled);
        SubscribeLocalEvent<HumanoidAppearanceComponent, SexChangedEvent>((uid, _, _) => RefreshAvailability(uid));
    }

    private void OnMobMapInit(EntityUid uid, MobStateComponent component, MapInitEvent args)
    {
        EnsureComp<InteractionPanelPreferencesComponent>(uid);
        _arousal.InitializeMob(uid);
    }

    private void OnProfile(EntityUid uid, HumanoidAppearanceComponent component, ref InteractionPanelProfileLoadedEvent args)
    {
        EnsureComp<InteractionPanelPreferencesComponent>(uid).Profile = args.Profile.Clone();
        EntityManager.System<Content.Server._DeepLagoon.BodyCustomization.BodyCustomizationSystem>().ApplySizeSettings(uid);
        RefreshAvailability(uid);
        if (_panels.TryGetValue(uid, out var panel)) SendLibrary(panel.Session);
    }

    private InteractionPanelConsent Consent(EntityUid uid, InteractionPanelCategory category) => category == InteractionPanelCategory.Neutral
        ? InteractionPanelConsent.Yes
        : TryComp<InteractionPanelPreferencesComponent>(uid, out var preferences)
            ? preferences.Profile.GetInteractionPanelConsent(category) : InteractionPanelConsent.Ask;

    public bool CanAccessEquipment(EntityUid user, EntityUid target) =>
        _panels.TryGetValue(user, out var panel) && panel.Target == target && panel.Expires > _timing.CurTime &&
        panel.Session.AttachedEntity == user && Exists(user) && Exists(target);

    private bool CanReach(EntityUid user, EntityUid target) =>
        Exists(user) && Exists(target) &&
        TryComp<MobStateComponent>(user, out var userMob) && userMob.CurrentState == MobState.Alive &&
        TryComp<MobStateComponent>(target, out var targetMob) && targetMob.CurrentState == MobState.Alive &&
        _blocker.CanInteract(user, target) && (_interaction.InRangeAndAccessible(user, target) || _portals.CanRelay(user, target));

    private bool HasPlayer(EntityUid target) =>
        TryComp<ActorComponent>(target, out var actor) && actor.PlayerSession.AttachedEntity == target &&
        actor.PlayerSession.Status == Robust.Shared.Enums.SessionStatus.InGame;

    private bool CanUse(EntityUid user, EntityUid target) =>
        CanReach(user, target) && (InteractionPanelActions.DebugConsentOverride || HasPlayer(target));

    private Sex? BodySex(EntityUid uid) => TryComp<HumanoidAppearanceComponent>(uid, out var appearance) ? appearance.Sex : null;

    private readonly record struct PanelAccess(InteractionPanelCoverageSystem.Coverage Coverage, bool Mouth);

    private PanelAccess GetAccess(EntityUid uid)
    {
        var coverage = _coverage.GetCoverage(uid);
        return new PanelAccess(coverage, _arousal.CanExposePart(uid, "mouth", coverage));
    }

    private string[] AvailableActions(EntityUid user, EntityUid target)
    {
        var first = GetAccess(user);
        var second = user == target ? first : GetAccess(target);
        var actions = StandardActions();
        var available = new List<string>(actions.Length);
        foreach (var action in actions)
            if (CheckAction(user, target, action, first, second))
                available.Add(action.Id);
        return available.ToArray();
    }

    private bool Allowed(EntityUid user, EntityUid target, InteractionPanelActionDefinition action) =>
        CheckAction(user, target, action, null, null);

    private bool CheckAction(EntityUid user, EntityUid target, InteractionPanelActionDefinition action,
        PanelAccess? first, PanelAccess? second) =>
        (!action.RequiresRecovered || !TryComp<InteractionPanelArousalComponent>(user, out var arousal) || arousal.RecoveryUntil <= _timing.CurTime) &&
        (action.Category == InteractionPanelCategory.Neutral ||
            Consent(user, InteractionPanelCategory.Erotic) != InteractionPanelConsent.No && Consent(user, action.Category) != InteractionPanelConsent.No) &&
        !Covered(user, target, action, first, second) &&
        action.Supports(user == target, HasComp<HumanoidAppearanceComponent>(target)) &&
        action.SupportsBodies(CompOrNull<HumanoidAppearanceComponent>(user), CompOrNull<HumanoidAppearanceComponent>(target));

    private void OnPanelEquipmentChanged(EntityUid uid, SlotFlags slots, EntityUid item)
    {
        if (_panels.Count == 0) return;
        const SlotFlags relevant = SlotFlags.MASK | SlotFlags.HEAD | SlotFlags.EYES |
            SlotFlags.INNERCLOTHING | SlotFlags.UNDERWEARBOTTOM;
        if ((slots & relevant) != 0 || HasComp<InteractionPanelCoverageComponent>(item))
            RefreshAvailability(uid);
    }

    // IdentitySystem queues equipment changes until the next tick. Resolve fresh names for
    // opens and messages so a mask equipped in the same tick already hides the wearer.
    private string VisibleName(EntityUid uid) => HasComp<IdentityComponent>(uid)
        ? _identity.GetEntityIdentity(uid)
        : Identity.Name(uid, EntityManager);

    private void OnIdentityChanged(EntityUid uid, InteractionPanelPreferencesComponent component, ref IdentityChangedEvent args)
    {
        foreach (var (user, panel) in _panels)
        {
            if (panel.Target != uid || panel.Expires <= _timing.CurTime || panel.Session.AttachedEntity != user)
                continue;

            RaiseNetworkEvent(new InteractionPanelIdentityEvent(GetNetEntity(uid), Identity.Name(uid, EntityManager)), panel.Session);
        }
    }

    private void OnMaskToggled(EntityUid uid, InteractionPanelPreferencesComponent component, ref WearerMaskToggledEvent args)
        => RefreshAvailability(uid);

    private bool Covered(EntityUid user, EntityUid target, InteractionPanelActionDefinition action,
        PanelAccess? first, PanelAccess? second)
    {
        // A destination describes where that participant's fluid goes on the other body.
        if ((action.UserNeedsMouth || action.TargetFluidDestination == "mouth" || action.UserBodyPart == "mouth") &&
            !(first?.Mouth ?? _arousal.CanExposePart(user, "mouth")))
            return true;
        if ((action.TargetNeedsMouth || action.UserFluidDestination == "mouth" || action.TargetBodyPart is "mouth" or "cheek") &&
            !(second?.Mouth ?? _arousal.CanExposePart(target, "mouth")))
            return true;

        return Blocks(user, first, action.UserBodyPart, action.TargetFluidDestination) ||
            Blocks(target, second, action.TargetBodyPart, action.UserFluidDestination);
    }

    private bool Blocks(EntityUid uid, PanelAccess? access, string? part, string? destination)
    {
        if (part == null && destination is null or "mouth" or "surface") return false;
        var coverage = access?.Coverage ?? _coverage.GetCoverage(uid);
        return coverage.Covers(part) || coverage.Covers(destination);
    }

    private void OnVerbs(EntityUid uid, InteractionPanelPreferencesComponent component, GetVerbsEvent<InteractionVerb> args)
    {
        if (!args.CanInteract || !args.CanAccess || !CanReach(args.User, uid)) return;
        args.Verbs.Add(new InteractionVerb { Text = Loc.GetString("dl-interaction-panel-open"), Act = () => OpenPanel(args.User, uid) });
    }

    private void OnOpen(InteractionPanelOpenEvent args, EntitySessionEventArgs session)
    {
        if (session.SenderSession.AttachedEntity is not { } user ||
            !TryGetEntity(args.Target, out var target) || target is not { } entity) return;
        OpenPanel(user, entity);
    }

    public void OpenPanel(EntityUid user, EntityUid target)
    {
        target = _portals.ResolveTarget(user, target);
        if ((!CanReach(user, target) && !(user == target && TryComp<MobStateComponent>(user, out var mob) && mob.CurrentState == MobState.Alive &&
            _blocker.CanConsciouslyPerformAction(user))) || !TryComp<ActorComponent>(user, out var actor)) return;
        if (!InteractionPanelActions.DebugConsentOverride && !HasPlayer(target))
        {
            _popup.PopupEntity(Loc.GetString("dl-interaction-panel-no-player"), target, user);
            return;
        }
        Stop(user);
        _panels[user] = new Panel(target, actor.PlayerSession, _timing.CurTime + TimeSpan.FromMinutes(10));
        var actions = AvailableActions(user, target);
        RaiseNetworkEvent(new InteractionPanelPanelEvent(GetNetEntity(target), VisibleName(target), actions, user == target, InteractionPanelActions.DebugConsentOverride, HasComp<HumanoidAppearanceComponent>(target), BodySex(user), BodySex(target), BodySexTraits(user), BodySexTraits(target)), actor.PlayerSession);
        SendBodyState(user);
    }

    private void OnExamine(EntityUid uid, InteractionPanelPreferencesComponent component, ExaminedEvent args)
    {
        if (!args.IsInDetailsRange) return;
        foreach (var category in Enum.GetValues<InteractionPanelCategory>().Where(c => c != InteractionPanelCategory.Neutral))
            args.PushText(Loc.GetString("dl-interaction-panel-examine",
                ("category", Loc.GetString($"dl-interaction-panel-category-{category.ToString().ToLowerInvariant()}")),
                ("status", Consent(uid, category).ToString())));
    }

    private bool ValidPanel(EntityUid user, ICommonSession session, NetEntity target) =>
        _panels.TryGetValue(user, out var panel) && panel.Session == session && session.AttachedEntity == user &&
        panel.Expires > _timing.CurTime && CanUse(user, panel.Target) && GetNetEntity(panel.Target) == target;

    private void OnAction(InteractionPanelActionEvent args, EntitySessionEventArgs session)
    {
        if (session.SenderSession.AttachedEntity is not { } user) return;
        if (!ValidPanel(user, session.SenderSession, args.Target)) { Stop(user); Status(user, "dl-interaction-panel-unavailable"); return; }
        var action = FindAction(user, args.Action);
        if (action == null || !Allowed(user, _panels[user].Target, action)) { Status(user, "dl-interaction-panel-unavailable"); return; }
        Stop(user, action.Category);
        Request(user, args.Action);
    }

    private void OnRepeat(InteractionPanelRepeatEvent args, EntitySessionEventArgs session)
    {
        if (session.SenderSession.AttachedEntity is not { } user) return;
        if (!ValidPanel(user, session.SenderSession, args.Target)) { Stop(user); Status(user, "dl-interaction-panel-unavailable"); return; }
        if (!args.Enabled && args.Action == "") { Stop(user); Status(user, "dl-interaction-panel-stopped"); return; }
        var action = FindAction(user, args.Action);
        if (action == null || !Allowed(user, _panels[user].Target, action)) { Status(user, "dl-interaction-panel-unavailable"); return; }
        var key = (user, action.Category);
        if (!args.Enabled)
        {
            if (_repeats.TryGetValue(key, out var active) && active.Action == action.Id) Stop(user, action.Category);
            Status(user, "dl-interaction-panel-stopped");
            return;
        }
        var interval = InteractionPanelActions.ClampInterval(args.Interval);
        if (_repeats.TryGetValue(key, out var current) && current.Action == args.Action)
        {
            current.Interval = interval;
            current.Next = _timing.CurTime + TimeSpan.FromSeconds(interval);
            Status(user, "dl-interaction-panel-repeating");
            return;
        }
        Stop(user, action.Category);
        _repeats[key] = new Repeat(args.Action, interval, _timing.CurTime + TimeSpan.FromSeconds(interval));
        Status(user, "dl-interaction-panel-repeating");
        Request(user, args.Action);
    }

    private void OnClose(InteractionPanelCloseEvent args, EntitySessionEventArgs session)
    {
        if (session.SenderSession.AttachedEntity is not { } user || !_panels.TryGetValue(user, out var panel) ||
            panel.Session != session.SenderSession || !Exists(panel.Target) || GetNetEntity(panel.Target) != args.Target) return;
        Stop(user);
        _panels.Remove(user);
    }

    private void Request(EntityUid user, string actionId)
    {
        if (!_panels.TryGetValue(user, out var panel)) return;
        var action = FindAction(user, actionId);
        if (!CanUse(user, panel.Target))
        {
            Stop(user); Status(user, "dl-interaction-panel-unavailable"); return;
        }
        if (action == null) return;
        if (!Allowed(user, panel.Target, action))
        {
            Stop(user, action.Category); Status(user, "dl-interaction-panel-unavailable"); return;
        }
        if (_cooldowns.TryGetValue((user, action.Category), out var until) && until > _timing.CurTime)
        {
            Status(user, "dl-interaction-panel-cooldown"); return;
        }
        _cooldowns[(user, action.Category)] = _timing.CurTime + TimeSpan.FromSeconds(InteractionPanelActions.MinInterval);
        _panels[user] = panel with { Expires = _timing.CurTime + TimeSpan.FromMinutes(10) };
        Execute(user, panel.Target, action);
    }

    private void Execute(EntityUid user, EntityUid target, InteractionPanelActionDefinition action, string? messageKey = null)
    {
        // Все эффекты запускаются здесь, после серверных проверок; клиент не выбирает пути звуков/прототипы.
        var key = messageKey ?? action.MessageKey(user == target, _random);
        var userName = VisibleName(user);
        var targetName = user == target ? userName : VisibleName(target);
        var message = action.Template == null ? Loc.GetString(key, ("user", userName), ("target", targetName))
            : InteractionPanelCustomRules.Render(action.Template, userName, targetName);
        _adminLog.Add(LogType.Chat, LogImpact.Low,
            $"InteractionPanel interaction {action.Id} [{action.Category}] from {ToPrettyString(user):Player} to {ToPrettyString(target):Player}: {message}; sound={action.Sound}");

        // Только чат участников, без PopupEntity (он дублирует сообщение в чат).
        // Invalid исключает облачко emote над мобом. Имена экранируются от markup.
        var wrapped = FormattedMessage.EscapeText(message);
        var color = Color.FromHex(action.ChatColor);
        void SendEmote(EntityUid participant)
        {
            if (TryComp<ActorComponent>(participant, out var actor))
                _chat.ChatMessageToOne(ChatChannel.Emotes, message, wrapped, EntityUid.Invalid, false, actor.PlayerSession.Channel, color);
        }

        SendEmote(user);
        if (target != user)
            SendEmote(target);
        // Remote interactions and a partner opting out of ERP cannot inflict contact damage.
        if (action.Contact != InteractionPanelContact.None &&
            (action.Category == InteractionPanelCategory.Neutral || Consent(target, InteractionPanelCategory.Erotic) != InteractionPanelConsent.No) &&
            _ariralContact.TryContact(user, target, action))
            Stop(user, action.Category);
        _arousal.PlayActionSound(user, target, action);
        _arousal.AdjustArousal(user, target, user == target ? action.UserArousalGain ?? action.TargetArousalGain ?? action.ArousalGain : action.TargetArousalGain ?? action.ArousalGain, interaction: action.RawArousalLimit == null,
            rawLimit: action.RawArousalLimit,
            bodyPart: user == target ? action.UserBodyPart ?? action.TargetBodyPart : action.TargetBodyPart,
            fluidDestination: user == target ? action.UserFluidDestination ?? action.TargetFluidDestination : action.TargetFluidDestination);
        if (user != target)
            _arousal.AdjustArousal(target, user, action.UserArousalGain ?? action.ArousalGain, interaction: action.RawArousalLimit == null, rawLimit: action.RawArousalLimit,
                bodyPart: action.UserBodyPart, fluidDestination: action.UserFluidDestination);
        if (action.Effect != null) Spawn(action.Effect, new EntityCoordinates(target, Vector2.Zero));
        if (action.Animation != null && _interaction.InRangeAndAccessible(user, target)) RaiseNetworkEvent(new InteractionPanelAnimationEvent(GetNetEntity(user), GetNetEntity(target), action.Animation.Clamped()), Filter.Pvs(user));
        if (_repeats.TryGetValue((user, action.Category), out var repeat)) repeat.Next = _timing.CurTime + TimeSpan.FromSeconds(repeat.Interval);
        Status(user);
    }

    // Без категории останавливаем всё (закрытие панели, потеря цели, общая кнопка Стоп).
    // С категорией затрагиваем только её повтор.
    private void Stop(EntityUid user, InteractionPanelCategory? category = null)
    {
        if (category is { } single)
        {
            _repeats.Remove((user, single));
            return;
        }

        foreach (var current in RepeatCategories)
            _repeats.Remove((user, current));
    }

    private void Status(EntityUid user, string? key = null)
    {
        if (!TryComp<ActorComponent>(user, out var actor))
            return;

        // Only this user's four categories matter. Enum order is also the UI order.
        List<string>? actions = null;
        if (_repeats.Count != 0)
        {
            foreach (var category in RepeatCategories)
                if (_repeats.TryGetValue((user, category), out var repeat))
                    (actions ??= new(RepeatCategories.Length)).Add(repeat.Action);
        }

        key ??= actions == null ? "dl-interaction-panel-done" : "dl-interaction-panel-repeating";
        RaiseNetworkEvent(new InteractionPanelStatusEvent(key, actions?.ToArray()), actor.PlayerSession);
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        var now = _timing.CurTime;
        if (_nextUpdate > now) return;
        _nextUpdate = now + TimeSpan.FromSeconds(0.2);

        // Dictionary.Remove is safe during enumeration. New panels and repeats are
        // registered by incoming requests, never by these maintenance passes.
        foreach (var (user, panel) in _panels)
        {
            if (panel.Expires > now && panel.Session.AttachedEntity == user && CanUse(user, panel.Target)) continue;
            Stop(user); _panels.Remove(user); Status(user, "dl-interaction-panel-unavailable");
        }
        foreach (var (key, repeat) in _repeats)
        {
            if (repeat.Next > now) continue;
            repeat.Next = now + TimeSpan.FromSeconds(repeat.Interval);
            Request(key.User, repeat.Action);
        }
        foreach (var (key, until) in _cooldowns)
            if (until < now || !Exists(key.User)) _cooldowns.Remove(key);
    }
}
