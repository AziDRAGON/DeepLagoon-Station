using System.Numerics;
using Content.Client.UserInterface.Controls;
using Content.Shared._DeepLagoon.LostFound;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Client._DeepLagoon.LostFound;

public sealed class LostFoundTerminalBoundUserInterface(EntityUid owner, Enum uiKey) : BoundUserInterface(owner, uiKey)
{
    private LostFoundWindow? _window;
    private LostFoundPage? _pendingPage;
    private LostFoundQuery? _pendingQuery;
    private bool _serverOpened;

    protected override void Open()
    {
        base.Open();
        _window = this.CreateWindow<LostFoundWindow>();
        _window.Query += (tab, search, page) =>
        {
            var query = new LostFoundQuery(search, page, tab);
            if (_serverOpened)
                SendMessage(query);
            else
                _pendingQuery = query;
        };
        _window.Claim += id => SendMessage(new LostFoundClaim(id));
        if (_pendingPage is { } page)
        {
            _pendingPage = null;
            _window.Display(page);
        }
    }

    protected override void ReceiveMessage(BoundUserInterfaceMessage message)
    {
        base.ReceiveMessage(message);
        if (message is not LostFoundPage page)
            return;

        // A tab click can precede the server's acknowledgement of a predicted open.
        _serverOpened = true;
        if (_pendingQuery is { } query)
        {
            _pendingQuery = null;
            SendMessage(query);
        }

        // The server's page can arrive after the BUI is created but before Open runs.
        if (_window == null)
            _pendingPage = page;
        else
            _window.Display(page);
    }
}

public sealed class LostFoundWindow : FancyWindow
{
    private readonly TabContainer _tabs = new() { HorizontalExpand = true, VerticalExpand = true };
    public event Action<LostFoundTab, string, int>? Query;
    public event Action<Guid>? Claim;

    public LostFoundWindow()
    {
        Title = Loc.GetString("dl-lost-found-title");
        MinSize = new Vector2(510, 325);
        SetSize = new Vector2(670, 535);
        ContentsContainer.AddChild(_tabs);
        AddTab(LostFoundTab.Outpost, "dl-lost-found-outpost-tab");
        AddTab(LostFoundTab.Shuttle, "dl-lost-found-shuttle-tab");
        _tabs.OnTabChanged += index => ((LostFoundList)_tabs.GetChild(index)).OpenTab();
    }

    private void AddTab(LostFoundTab tab, string title)
    {
        var list = new LostFoundList(tab);
        list.Query += (search, page) => Query?.Invoke(tab, search, page);
        list.Claim += id => Claim?.Invoke(id);
        _tabs.AddChild(list);
        TabContainer.SetTabTitle(list, Loc.GetString(title));
    }

    public void Display(LostFoundPage page)
    {
        if ((int)page.Tab == _tabs.CurrentTab)
            ((LostFoundList)_tabs.GetChild(_tabs.CurrentTab)).Display(page);
    }
}

internal sealed class LostFoundList : BoxContainer
{
    private static readonly Color Mint = Color.FromHex("#82E3C9");
    private static readonly Color Subtle = Color.FromHex("#B4C3CE");
    private static readonly Color Urgent = Color.FromHex("#FFB881");
    private readonly SpriteSystem _sprites = IoCManager.Resolve<IEntityManager>().System<SpriteSystem>();
    private readonly IPrototypeManager _prototypes = IoCManager.Resolve<IPrototypeManager>();
    private readonly IGameTiming _clock = IoCManager.Resolve<IGameTiming>();
    private readonly LineEdit _search = new() { HorizontalExpand = true, PlaceHolder = Loc.GetString("dl-lost-found-search") };
    private readonly BoxContainer _entries = Column(2);
    private readonly ScrollContainer _scroll = new() { HScrollEnabled = false, HorizontalExpand = true, VerticalExpand = true };
    private readonly RichTextLabel _status = new() { HorizontalExpand = true };
    private readonly Label _number = new();
    private readonly Button _previous = new() { Text = Loc.GetString("dl-lost-found-previous") };
    private readonly Button _next = new() { Text = Loc.GetString("dl-lost-found-next") };
    private readonly BoxContainer _paging = Row();
    private readonly List<(Label Reserved, Label? Expiry, Button Take)> _timers = new();
    private readonly LostFoundTab _tab;
    private LostFoundPage? _page;
    private TimeSpan? _queryDue;
    private TimeSpan _received, _nextTick, _noticeUntil;
    private bool _waiting;
    public event Action<string, int>? Query;
    public event Action<Guid>? Claim;

    public LostFoundList(LostFoundTab tab)
    {
        _tab = tab;
        HorizontalExpand = VerticalExpand = true;
        Orientation = LayoutOrientation.Vertical;
        SeparationOverride = 8;
        Margin = new Thickness(8);
        var tools = Row();
        tools.AddChild(_search);
        tools.AddChild(new Label { Text = Loc.GetString("dl-lost-found-station"), FontColorOverride = Subtle });
        _search.OnTextChanged += _ => _queryDue = _clock.RealTime + TimeSpan.FromMilliseconds(280);
        _search.OnTextEntered += _ => Request(0);
        AddChild(tools);
        _scroll.AddChild(_entries);
        AddChild(_scroll);
        _previous.OnPressed += _ => Request((_page?.Page ?? 0) - 1);
        _next.OnPressed += _ => Request((_page?.Page ?? 0) + 1);
        _paging.AddChild(_previous);
        _paging.AddChild(_number);
        _paging.AddChild(_next);
        _paging.Visible = false;
        var footer = Row();
        _status.SetMessage(Loc.GetString("dl-lost-found-loading"), Subtle);
        footer.AddChild(_status);
        footer.AddChild(_paging);
        AddChild(footer);
    }

    private static BoxContainer Row() => new()
        { Orientation = BoxContainer.LayoutOrientation.Horizontal, SeparationOverride = 8 };
    private static BoxContainer Column(int gap) => new()
        { HorizontalExpand = true, Orientation = BoxContainer.LayoutOrientation.Vertical, SeparationOverride = gap };

    public void OpenTab()
    {
        _entries.RemoveAllChildren();
        _timers.Clear();
        _paging.Visible = false;
        _status.SetMessage(Loc.GetString("dl-lost-found-loading"), Subtle);
        _noticeUntil = TimeSpan.Zero;
        Request(_page?.Page ?? 0);
        _page = null;
    }

    private void Request(int page)
    {
        _queryDue = null;
        var term = _search.Text.Trim();
        if (term.Length > LostFoundPage.SearchLimit)
        {
            _status.SetMessage(Loc.GetString("dl-lost-found-limit", ("limit", LostFoundPage.SearchLimit)), Urgent);
            return;
        }
        Query?.Invoke(term, term == _page?.Search ? Math.Max(0, page) : 0);
    }

    public void Display(LostFoundPage page)
    {
        if (_search.Text.Trim() != page.Search) return;
        _waiting = false;
        _received = _clock.RealTime;
        var previous = _page;
        _page = page;
        _paging.Visible = page.Pages > 1;
        _number.Text = $"{page.Page + 1} / {page.Pages}";
        _previous.Disabled = page.Page <= 0;
        _next.Disabled = page.Page + 1 >= page.Pages;
        if (page.Search != previous?.Search || page.Page != previous.Page)
            _scroll.VScrollTarget = _scroll.VScroll = 0;
        if (!page.Online)
            _status.SetMessage(Loc.GetString("dl-lost-found-offline"), Urgent);
        else if (page.Message.Length > 0)
        {
            _status.SetMessage(page.Message);
            _noticeUntil = _received + TimeSpan.FromSeconds(6);
        }
        else if (_received >= _noticeUntil || previous?.Online != true)
            _status.SetMessage(Loc.GetString(_tab == LostFoundTab.Outpost ? "dl-lost-found-hand" : "dl-lost-found-shuttle-hand"), Subtle);
        if (!SameRows(previous, page)) BuildRows(page);
        UpdateTimers();
    }

    // Preserve button identity, keyboard focus and scroll position across
    // automatic updates. Time passing alone must never re-create item icons.
    private static bool SameRows(LostFoundPage? previous, LostFoundPage page)
    {
        if (previous == null || page.Rows.Length != previous.Rows.Length || previous.Online != page.Online ||
            previous.Search != page.Search || previous.Page != page.Page) return false;
        for (var i = 0; i < page.Rows.Length; i++)
        {
            var a = previous.Rows[i];
            var b = page.Rows[i];
            if (a.Id != b.Id || a.Count != b.Count || a.Area != b.Area || a.Name != b.Name || a.Prototype != b.Prototype ||
                (a.ReservedSeconds > 0) != (b.ReservedSeconds > 0)) return false;
        }
        return true;
    }

    private void BuildRows(LostFoundPage page)
    {
        _entries.RemoveAllChildren();
        _timers.Clear();
        if (!page.Online) return;
        if (page.Rows.Length == 0)
        {
            var empty = page.Search.Length > 0 ? "dl-lost-found-no-match" :
                _tab == LostFoundTab.Shuttle ? "dl-lost-found-shuttle-empty" : "dl-lost-found-empty";
            _entries.AddChild(new Label { Text = Loc.GetString(empty), FontColorOverride = Subtle });
            return;
        }
        bool? privateGroup = null;
        foreach (var item in page.Rows)
        {
            var reserved = item.ReservedSeconds > 0;
            if (_tab == LostFoundTab.Outpost && privateGroup != reserved)
            {
                privateGroup = reserved;
                _entries.AddChild(new Label
                {
                    Text = Loc.GetString(reserved ? "dl-lost-found-private" : "dl-lost-found-public"),
                    Margin = new Thickness(3, 5), FontColorOverride = reserved ? Mint : Color.White,
                });
            }
            var row = Row();
            row.Margin = new Thickness(8, 6);
            var icon = _prototypes.HasIndex<EntityPrototype>(item.Prototype) ? item.Prototype : "BoxCardboard";
            row.AddChild(new TextureRect
            {
                SetSize = new Vector2(36), CanShrink = true, Stretch = TextureRect.StretchMode.KeepAspectCentered,
                Texture = _sprites.GetPrototypeIcon(icon).Default, VerticalAlignment = VAlignment.Center,
            });
            var text = Column(1);
            var name = item.Count > 1 ? $"{item.Name} × {item.Count}" : item.Name;
            text.AddChild(new Label { Text = name, ToolTip = name, ClipText = true });
            text.AddChild(new Label { Text = item.Area, ToolTip = item.Area, ClipText = true, FontColorOverride = Subtle });
            var release = new Label { FontColorOverride = Mint, Visible = reserved, ClipText = true };
            text.AddChild(release);
            row.AddChild(text);
            Label? remaining = null;
            if (_tab == LostFoundTab.Outpost)
            {
                var expiry = Column(1);
                expiry.HorizontalExpand = false;
                expiry.VerticalAlignment = VAlignment.Center;
                expiry.AddChild(new Label { Text = Loc.GetString("dl-lost-found-expires"), FontColorOverride = Subtle });
                remaining = new Label();
                expiry.AddChild(remaining);
                row.AddChild(expiry);
            }
            var take = new Button { Text = Loc.GetString("dl-lost-found-take"), VerticalAlignment = VAlignment.Center };
            take.OnPressed += _ =>
            {
                if (_waiting || take.Disabled || _queryDue != null || _page?.Search != _search.Text.Trim()) return;
                _waiting = true;
                foreach (var time in _timers) time.Take.Disabled = true;
                _status.SetMessage(Loc.GetString("dl-lost-found-busy"), Subtle);
                Claim?.Invoke(item.Id);
            };
            row.AddChild(take);
            _timers.Add((release, remaining, take));
            _entries.AddChild(new PanelContainer
            {
                HorizontalExpand = true, PanelOverride = new StyleBoxFlat { BackgroundColor = Color.FromHex("#303E4D") },
                Children = { row },
            });
        }
    }

    private static string Time(int seconds) => $"{seconds / 60:00}:{seconds % 60:00}";

    protected override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);
        if (!VisibleInTree) return;
        if (_queryDue <= _clock.RealTime) Request(0);
        if (_clock.RealTime >= _nextTick) UpdateTimers();
    }

    private void UpdateTimers()
    {
        _nextTick = _clock.RealTime + TimeSpan.FromSeconds(1);
        if (_page == null) return;
        var elapsed = Math.Max(0, (int)(_clock.RealTime - _received).TotalSeconds);
        for (var i = 0; i < _timers.Count; i++)
        {
            var item = _page.Rows[i];
            var (release, expiry, button) = _timers[i];
            var seconds = Math.Max(0, item.RemainingSeconds - elapsed);
            if (expiry != null)
            {
                expiry.Text = Time(seconds);
                expiry.FontColorOverride = seconds < 300 ? Urgent : Color.White;
            }
            if (release.Visible)
                release.Text = Loc.GetString("dl-lost-found-reserved", ("time", Time(Math.Max(0, item.ReservedSeconds - elapsed))));
            button.Disabled = _waiting || expiry != null && seconds == 0 || !_page.Online;
        }
    }
}
