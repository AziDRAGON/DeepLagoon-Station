using System.Linq;
using Content.Shared._DeepLagoon.LostFound;
using Content.Shared.ActionBlocker;
using Content.Shared.GameTicking;
using Content.Shared.Interaction;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Server._DeepLagoon.LostFound;

[RegisterComponent]
public sealed partial class LostFoundTerminalComponent : Component;

/// <summary>One public machine with a separate, server-filtered view for each visitor.</summary>
public sealed partial class LostFoundTerminalSystem : EntitySystem
{
    [Dependency] private SharedUserInterfaceSystem _ui = default!;
    [Dependency] private SharedInteractionSystem _interaction = default!;
    [Dependency] private ActionBlockerSystem _actions = default!;
    [Dependency] private IGameTiming _clock = default!;

    private const LostFoundUiKey Key = LostFoundUiKey.Key;
    internal const int PageSize = 24;
    private readonly Dictionary<(EntityUid Terminal, EntityUid Actor), View> _views = new();
    private sealed class View
    {
        public LostFoundTab Tab;
        public string Search = "";
        public int Page;
        public LostFoundRow[] Shown = [];
        public TimeSpan Refresh, NextQuery, NextClaim;
    }

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<LostFoundTerminalComponent, BoundUIOpenedEvent>(OnOpened);
        SubscribeLocalEvent<LostFoundTerminalComponent, BoundUIClosedEvent>(OnClosed);
        SubscribeLocalEvent<LostFoundTerminalComponent, LostFoundQuery>(OnQuery);
        SubscribeLocalEvent<LostFoundTerminalComponent, LostFoundClaim>(OnClaim);
        SubscribeLocalEvent<RoundRestartCleanupEvent>(_ => _views.Clear());
    }

    public bool IsAvailable() => TryGetOperationalTerminal(out _);

    internal bool TryGetOperationalTerminal(out EntityUid terminal)
    {
        var query = EntityQueryEnumerator<LostFoundTerminalComponent>();
        while (query.MoveNext(out terminal, out _))
            if (IsOperational(terminal)) return true;
        terminal = EntityUid.Invalid;
        return false;
    }

    // The kiosk is self-powered. Its physical location, including the service
    // zone and the assigned tile, is authoritative even after replacement.
    public bool IsOperational(EntityUid terminal) =>
        !TerminatingOrDeleted(terminal) && !EntityManager.IsQueuedForDeletion(terminal) &&
        HasComp<LostFoundTerminalComponent>(terminal) &&
        MetaData(terminal) is { EntityPaused: false, EntityLifeStage: EntityLifeStage.MapInitialized } &&
        Transform(terminal) is { Anchored: true, GridUid: { } grid } x && x.ParentUid == grid &&
        !TerminatingOrDeleted(grid) && !EntityManager.IsQueuedForDeletion(grid) && !MetaData(grid).EntityPaused &&
        EntityManager.System<LostFoundBotSystem>().IsServiceTerminal(terminal);

    private bool CanUse(EntityUid terminal, EntityUid actor) =>
        !TerminatingOrDeleted(terminal) && !TerminatingOrDeleted(actor) &&
        HasComp<ActorComponent>(actor) && _ui.IsUiOpen(terminal, Key, actor) &&
        _actions.CanInteract(actor, terminal) && _actions.CanComplexInteract(actor) &&
        _interaction.InRangeAndAccessible(actor, terminal);

    private void OnOpened(EntityUid uid, LostFoundTerminalComponent component, BoundUIOpenedEvent args)
    {
        // The server can send the first page even if the client predicted opening early.
        if (Equals(args.UiKey, Key))
            _views.TryAdd((uid, args.Actor), new View());
    }

    private void OnClosed(EntityUid uid, LostFoundTerminalComponent component, BoundUIClosedEvent args)
    {
        if (Equals(args.UiKey, Key))
            _views.Remove((uid, args.Actor));
    }

    private void OnQuery(EntityUid uid, LostFoundTerminalComponent component, LostFoundQuery args)
    {
        if (args.Tab is not (LostFoundTab.Outpost or LostFoundTab.Shuttle) ||
            args.Search is not { Length: <= LostFoundPage.SearchLimit } || args.Page < 0 ||
            !_views.TryGetValue((uid, args.Actor), out var view) ||
            !CanUse(uid, args.Actor)) return;
        if (view.Tab != args.Tab)
            view.Shown = [];
        view.Tab = args.Tab;
        view.Search = args.Search.Trim();
        view.Page = args.Page;
        // Coalesce typing; a flood of filter changes must never walk the
        // entire office more than once per refresh interval.
        view.Refresh = view.NextQuery;
    }

    public override void Update(float frameTime)
    {
        if (_views.Count == 0) return;
        var now = _clock.RealTime;
        foreach (var (key, view) in _views)
        {
            if (now < view.Refresh) continue;
            if (!CanUse(key.Terminal, key.Actor))
            {
                _views.Remove(key);
                if (!TerminatingOrDeleted(key.Terminal)) _ui.CloseUi(key.Terminal, Key, key.Actor);
                continue;
            }
            Publish(key.Terminal, key.Actor, view);
        }
    }

    private void OnClaim(EntityUid uid, LostFoundTerminalComponent component, LostFoundClaim args)
    {
        var actor = args.Actor;
        if (!_views.TryGetValue((uid, actor), out var view) || _clock.RealTime < view.NextClaim ||
            !CanUse(uid, actor)) return;
        view.NextClaim = _clock.RealTime + TimeSpan.FromMilliseconds(250);
        var message = Loc.GetString("dl-lost-found-unavailable-item");
        // The row id is only a selection, never an authorization. The storage
        // rechecks the reservation, expiry and free hand immediately before transfer.
        if (IsOperational(uid) && view.Shown.Any(row => row.Id == args.Id) &&
            EntityManager.System<LostFoundStorageSystem>().TryClaim(uid, actor, args.Id, out message, view.Tab))
        {
            foreach (var other in _views.Values) other.Refresh = other.NextQuery;
        }
        Publish(uid, actor, view, message);
    }

    private void Publish(EntityUid terminal, EntityUid actor, View view, string message = "")
    {
        var result = IsOperational(terminal)
            ? BuildPage(EntityManager.System<LostFoundStorageSystem>().Available(terminal, actor, view.Tab), view.Search, view.Page)
            : new LostFoundPage { Search = view.Search };
        result.Tab = view.Tab;
        result.Message = message;
        view.Shown = result.Rows;
        view.Page = result.Page;
        view.NextQuery = _clock.RealTime + TimeSpan.FromMilliseconds(250);
        view.Refresh = _clock.RealTime + TimeSpan.FromSeconds(2);
        _ui.ServerSendUiMessage(terminal, Key, result, actor);
    }

    internal static LostFoundPage BuildPage(IReadOnlyList<LostFoundEntry> available, string search, int page)
    {
        var matches = available.Where(row => (row.Remaining == null || row.Remaining > TimeSpan.Zero) &&
                (search.Length == 0 || row.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                 row.Area.Contains(search, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(row => row.Reserved > TimeSpan.Zero)
            .ThenBy(row => row.Remaining ?? TimeSpan.MaxValue).ThenBy(row => row.Id).ToArray();
        var pages = Math.Max(1, (matches.Length + PageSize - 1) / PageSize);
        page = Math.Clamp(page, 0, pages - 1);
        return new LostFoundPage
        {
            Search = search, Page = page, Pages = pages, Online = true,
            Rows = matches.Skip(page * PageSize).Take(PageSize).Select(row =>
                new LostFoundRow(row.Id, row.Name, row.Prototype, row.Count, row.Area,
                    Math.Max(0, (int)Math.Ceiling(row.Reserved.TotalSeconds)),
                    (int)Math.Ceiling(row.Remaining?.TotalSeconds ?? 0))).ToArray(),
        };
    }
}
