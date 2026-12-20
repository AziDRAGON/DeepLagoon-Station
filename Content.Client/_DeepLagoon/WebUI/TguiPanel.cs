using Content.Shared._DeepLagoon.WebUI;
using Robust.Client.UserInterface;
using System.Numerics;
using Robust.Client.Input;
using Robust.Client.UserInterface.Controls;
using Robust.Client.UserInterface.CustomControls;
using Robust.Shared.Map;
using Robust.Shared.Timing;
using Robust.Shared.Configuration;

namespace Content.Client._DeepLagoon.WebUI;

/// <summary>Reusable embedded TGUI: state replay, transport and lifecycle for every content window.</summary>
public sealed partial class TguiPanel : Control
{
    public static bool Enabled => WebUiCVars.UseTgui(IoCManager.Resolve<IConfigurationManager>().GetCVar(WebUiCVars.InterfaceStyle));
    private Action? _nativeFallback;
    private bool _fallbackOnForcedWebFailure;
    private Action? _tguiRestore;
    private bool _webSwitchBlocked;
    private Button? _styleButton;
    private bool _styleBound;
    private bool _styleInitialized;
    private readonly bool _forceTgui;
    private bool UseTguiStyle(string key) => _forceTgui || WindowInterfaceStyle.UseTgui(key);
    /// <summary>Separate window types may share a frontend component but keep independent choices.</summary>
    public string? InterfaceStyleKey { get; set; }
    private string StyleKey => InterfaceStyleKey ?? (_interface == "ChatComposer" ? "Chat" : _interface);
    public void SetTguiRestore(Action restore) => _tguiRestore = restore;
    public void BindStyle(Control owner, string key, Func<bool> current, Action<bool> change, Func<bool, bool>? canChange = null)
    {
        _styleBound = true;
        _styleButton = WindowInterfaceStyle.Attach(owner, key, current, next =>
        {
            if ((!next && _webSwitchBlocked) || canChange?.Invoke(next) == false) return;
            WindowInterfaceStyle.Save(key, next);
            change(next);
        });
    }

    public bool SwitchToTgui()
    {
        if (Disposed || !_usingNative) return !Disposed;
        if (!CanCloseNative()) return false;
        _usingNative = false;
        if (_styleButton != null) _styleButton.Text = "SS14";
        if (_native != null) _native.Visible = false;
        _nativeUpdates.Clear();
        Web.Visible = true;
        _tguiRestore?.Invoke();
        NativeModeChanged?.Invoke();
        Publish();
        return true;
    }

    private void SelectStyle(bool tgui)
    {
        if (!tgui && _webSwitchBlocked) return;
        if (tgui && !SwitchToTgui()) return;
        WindowInterfaceStyle.Save(StyleKey, tgui);
        if (!tgui) SwitchToNative();
    }
    private NativeInterfacePanel? _native;
    private bool _usingNative;
    private bool _modeChangePending;
    private readonly Queue<string> _nativeUpdates = new();
    public bool UsingNative => _usingNative;
    public event Action? NativeModeChanged;
    public bool CanCloseNative() => _native?.CanClose() ?? true;

    /// <summary>Existing windows keep their typed native controls and state owners.</summary>
    public void SetNativeFallback(Action? fallback, bool onForcedWebFailure = false)
    {
        _nativeFallback = fallback;
        _fallbackOnForcedWebFailure = onForcedWebFailure;
    }

    internal static bool AllowsNativeSwitch(bool forceTgui, bool webFailed, bool fallbackOnForcedFailure)
        => !forceTgui || (webFailed && fallbackOnForcedFailure);

    public void SwitchToNative() => SwitchToNative(webFailed: false);

    private void SwitchToNative(bool webFailed)
    {
        if (Disposed || _usingNative) return;
        if (!AllowsNativeSwitch(_forceTgui, webFailed, _fallbackOnForcedWebFailure))
        { _failure.Visible = true; return; }
        EndWindowDrag();
        ClearConsoleKeys();
        _usingNative = true;
        _webSwitchBlocked = false;
        if (_styleButton != null) { _styleButton.Text = "TGUI"; _styleButton.Disabled = false; }
        _failure.Visible = false;
        Web.Visible = false;
        Web.PauseBrowser();
        NativeModeChanged?.Invoke();
        if (_nativeFallback != null) { _nativeFallback(); return; }
        if (_native != null) { _native.Visible = true; _native.UpdateState(_interface, SnapshotJson); return; }
        _native = new NativeInterfacePanel((action, payload) => OnAction?.Invoke(action, payload), () => OnClose?.Invoke());
        AddChild(_native);
        _native.UpdateState(_interface, SnapshotJson);
        foreach (var update in _nativeUpdates) _native.Receive("update", update);
        _nativeUpdates.Clear();
    }
    public GameWebView Web { get; }
    public event Action<string, string>? OnAction;
    public event Action? OnClose;
    private string _interface = "";
    private string? _data = "{}";
    private string SnapshotJson => _data ??= _incrementalData!.ToString();
    private bool _staticDataChanged;
    private bool _documentHasStaticData;
    private string _title = "DeepLagoon";
    private string? _staticData;
    private TguiData? _incrementalData;
    private IInputManager? _input;
    private BaseWindow? _dragWindow;
    private ScreenCoordinates _dragPointer;
    private Vector2 _dragOrigin;
    private Vector2? _resizeOrigin;
    internal float ResizeGripSize { get; init; }
    internal event Action? WindowDragFinished;
    private bool _dragging;
    private string _chatAppearance = "{}";
    private string? _chatSettings;
    private float _appearanceRefresh;
    private readonly bool _inheritChatAppearance;
    private readonly bool _showWindowControls;
    private TguiWindowControls? _windowControls;
    public Vector2 WindowControlsInset { get; init; } = new(8, 8);
    private readonly BoxContainer _failure = new() { Orientation = BoxContainer.LayoutOrientation.Vertical, Visible = false };

    public TguiPanel(bool suspendWhenHidden = false, bool inheritChatAppearance = true, bool captureKeyboard = false, bool showWindowControls = true, bool forceTgui = false)
    {
        _forceTgui = forceTgui;
        _inheritChatAppearance = inheritChatAppearance;
        _showWindowControls = showWindowControls;
        // All panels suspend while hidden, including native-only sessions. No hidden CEF windows.
        Web = new GameWebView(suspendWhenHidden: true, captureKeyboard: captureKeyboard, gatePresentation: true) { Visible = false };
        Web.Sending += (type, payload) =>
        {
            if (_usingNative && _native != null) { _native.Receive(type, payload); return; }
            if (type != "update" || (Web.ReuseDocument || Web.ReuseEditorDocument) && _nativeFallback != null) return;
            if (_nativeUpdates.Count >= 8) _nativeUpdates.Dequeue();
            _nativeUpdates.Enqueue(payload);
        };
        HorizontalExpand = VerticalExpand = true;
        AddChild(Web);
        _failure.AddChild(new Label { Text = "Не удалось запустить TGUI. Повторите загрузку интерфейса." });
        var retry = new Button { Text = "Повторить" };
        retry.OnPressed += _ => { _failure.Visible = false; Web.Reload(); };
        _failure.AddChild(retry);
        AddChild(_failure);
        Web.Failed += () => SwitchToNative(webFailed: true);
        Web.Ready += () => _failure.Visible = false;
        Web.Ready += Publish;
        // A hidden document may outlive the bounded outgoing queue. Replay the
        // latest snapshot on resume so dropped deltas cannot leave stale fields.
        Web.Resumed += () => PublishSnapshot(Web.ReuseDocument && _documentHasStaticData);
        Web.Message += (type, payload) =>
        {
            if (type == "act/__style-blocked")
            {
                if (TguiActionData.TryParse(payload, out var args) && args != null)
                {
                    _webSwitchBlocked = args.String("blocked") == "true";
                    if (_styleButton != null)
                    {
                        _styleButton.Disabled = _webSwitchBlocked;
                        _styleButton.ToolTip = Loc.GetString(_webSwitchBlocked ? "dl-ui-window-unsaved" : "dl-ui-window-switch");
                    }
                }
                return;
            }
            if (type == "close") { OnClose?.Invoke(); return; }
            if (type.StartsWith("act/", StringComparison.Ordinal) && type.Length is > 4 and <= 68 &&
                payload.Length <= WebUiActionMessage.MaxPayloadLength)
                OnAction?.Invoke(type[4..], payload);
        };
    }

    public void SetState(string interfaceName, string dataJson, string title = "DeepLagoon")
    {
        if (!_staticDataChanged && _interface == interfaceName && _data == dataJson && _title == title && _incrementalData == null) return;
        _incrementalData = null;
        _staticDataChanged = false;
        if (_interface != interfaceName) Web.InvalidatePresentation();
        _interface = interfaceName;
        _data = dataJson;
        _title = title;
        if (!_styleInitialized) Web.Visible = UseTguiStyle(StyleKey);
        if (_usingNative) _native?.UpdateState(_interface, _data);
        Publish();
    }

    public void SetStaticData(string dataJson)
    {
        if (_staticData == dataJson) return;
        _staticData = dataJson;
        _staticDataChanged = true;
        _documentHasStaticData = false;
    }

    /// <summary>Retain the latest fields for native fallback or replay. Join them only on a full publication.</summary>
    public void SetIncrementalState(string interfaceName, TguiData data, string title = "DeepLagoon")
    {
        if (!_styleInitialized) Web.Visible = UseTguiStyle(InterfaceStyleKey ?? (interfaceName == "ChatComposer" ? "Chat" : interfaceName));
        var previous = _incrementalData;
        _incrementalData = data.Snapshot();
        _data = null;
        if (_usingNative) _native?.UpdateState(interfaceName, SnapshotJson);
        if (previous == null || _staticDataChanged || _interface != interfaceName || _title != title)
        {
            _staticDataChanged = false;
            if (_interface != interfaceName) Web.InvalidatePresentation();
            _interface = interfaceName;
            _title = title;
            // A resumed document will receive the complete latest snapshot once from Web.Resumed.
            if (!Web.ResumePending) Publish();
            return;
        }
        if (!Web.IsReady || Web.ResumePending) return;
        if (data.PatchFrom(previous) is { } patch)
            Web.Send("update", patch);
    }

    protected override void EnteredTree()
    {
        base.EnteredTree();
        _input = IoCManager.Resolve<IInputManager>();
        _input.FirstChanceOnKeyEvent += OnWindowPointer;
        UserInterfaceManager.DeferAction(() =>
        {
            if (!_showWindowControls || Disposed || !IsInsideTree || FloatingWindow() is not { } window) return;
            _windowControls = TguiWindowControls.Attach(window, WindowControlsInset);
            _windowControls.SetTitle(_title);
        });
    }

    protected override void ExitedTree()
    {
        ClearConsoleKeys();
        EndWindowDrag();
        if (_input != null) _input.FirstChanceOnKeyEvent -= OnWindowPointer;
        _input = null;
        base.ExitedTree();
    }

    private BaseWindow? FloatingWindow()
    {
        for (Control? ancestor = Parent; ancestor != null; ancestor = ancestor.Parent)
            if (ancestor is BaseWindow window && window.Parent == UserInterfaceManager.WindowRoot)
                return window;
        return null;
    }

    private void OnWindowPointer(KeyEventArgs args, KeyEventType type)
    {
        OnConsoleKey(args, type);
        if (args.Key != Keyboard.Key.MouseLeft || _input == null) return;
        if (type == KeyEventType.Up)
        {
            UpdateWindowDrag(_input.MouseScreenPosition);
            EndWindowDrag();
            return;
        }
        if (args.Handled || args.IsRepeat || type != KeyEventType.Down || !VisibleInTree || !Web.IsReady ||
            FloatingWindow() is not { } window || TguiWindowControls.IsMaximized(window)) return;
        var pointer = _input.MouseScreenPosition;
        // Color wheels, sliders, selections and scrollbars own drags in the body.
        var local = pointer.Position / UIScale - GlobalPosition;
        var resize = ResizeGripSize > 0 && window.Resizable &&
            local.X >= Width - ResizeGripSize && local.Y >= Height - ResizeGripSize;
        if (!resize && local.Y > 52) return;
        for (var hit = UserInterfaceManager.MouseGetControl(pointer); hit != null; hit = hit.Parent)
        {
            if (hit != this) continue;
            BeginWindowDrag(window, pointer, resize);
            break;
        }
    }

    private void BeginWindowDrag(BaseWindow window, ScreenCoordinates pointer, bool resize)
    {
        _dragWindow = window;
        _dragPointer = pointer;
        _dragOrigin = window.Position;
        _resizeOrigin = resize ? window.SetSize : null;
        _dragging = false;
    }

    private void UpdateWindowDrag(ScreenCoordinates pointer)
    {
        if (_dragWindow is not { Parent: not null } window || pointer.Window != _dragPointer.Window) return;
        var delta = (pointer.Position - _dragPointer.Position) / UIScale;
        if (!_dragging)
        {
            // A click stays a click. Only actual movement turns it into a drag.
            if (delta.LengthSquared() < 16) return;
            _dragging = true;
            Web.SetWindowDragging(true);
            UserInterfaceManager.DeferAction(() =>
            {
                if (!window.Disposed && window.Parent != null) window.MoveToFront();
            });
        }
        if (_resizeOrigin is { } size)
        {
            var available = Vector2.Max(window.MinSize, window.Parent.Size - window.Position);
            window.SetSize = Vector2.Clamp(size + delta, window.MinSize, available);
            return;
        }
        LayoutContainer.SetPosition(window, Vector2.Clamp(_dragOrigin + delta,
            Vector2.Zero, Vector2.Max(Vector2.Zero, window.Parent!.Size - window.Size)));
    }

    private void EndWindowDrag()
    {
        var window = _dragWindow;
        if (_dragging)
        {
            Web.SetWindowDragging(false);
            if (window is { Parent: not null } &&
                (_resizeOrigin is { } size ? window.SetSize != size : window.Position != _dragOrigin))
                WindowDragFinished?.Invoke();
            // Mouse-up bindings and CEF can change focus after the first-chance
            // handler. Restore both native keyboard/text input and DOM focus
            // after that processing, without stealing it from another window.
            UserInterfaceManager.DeferAction(() =>
            {
                if (!Disposed && VisibleInTree && window is { Disposed: false, Parent: not null } &&
                    FloatingWindow() == window && window.IsAtFront())
                {
                    for (var captured = UserInterfaceManager.ControlFocused; captured != null; captured = captured.Parent)
                    {
                        if (captured != this) continue;
                        UserInterfaceManager.ControlFocused = null;
                        break;
                    }
                    Web.SyncInputFocus();
                }
            });
        }
        _dragging = false;
        _dragWindow = null;
    }

    protected override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);
        if (!ConsoleKeyboardFeedback || !VisibleInTree || !Web.IsReady || UsingNative || FloatingWindow() is not { } console || !console.IsAtFront())
            ClearConsoleKeys();
        if (!_styleInitialized && _interface.Length > 0 && !_modeChangePending)
        {
            _styleInitialized = true;
            // Bind outside traversal: typed fallbacks can replace and dispose their host.
            _modeChangePending = true;
            Web.Visible = UseTguiStyle(StyleKey);
            UserInterfaceManager.DeferAction(() =>
            {
                _modeChangePending = false;
                if (Disposed) return;
                if (!_styleBound && !_forceTgui)
                {
                    _styleBound = true;
                    _styleButton = WindowInterfaceStyle.Attach(FloatingWindow() ?? (Control) this, StyleKey, () => !_usingNative, SelectStyle);
                    if (_showWindowControls && FloatingWindow() is { } host &&
                        host is not Content.Client.UserInterface.Controls.FancyWindow && host is not DefaultWindow)
                        _styleButton.Margin = new Thickness(0, WindowControlsInset.Y, WindowControlsInset.X + 88, 0);
                }
                if (!UseTguiStyle(StyleKey)) SwitchToNative();
            });
        }
        _windowControls?.SetTitle(_title);
        _windowControls?.Update();
        _appearanceRefresh -= args.DeltaSeconds;
        if (_inheritChatAppearance && VisibleInTree && _appearanceRefresh <= 0)
        {
            _appearanceRefresh = 0.2f;
            var preferences = IoCManager.Resolve<Content.Client.Lobby.IClientPreferencesManager>();
            var settings = preferences.Preferences?.ChatPanelSettings ?? "";
            // Saved chat settings can be large. Parse only when the source changes,
            // including caching malformed settings instead of retrying every frame.
            if (!string.Equals(settings, _chatSettings, StringComparison.Ordinal))
            {
                _chatSettings = settings;
                var state = Content.Client.UserInterface.Systems.Chat.Controls.ChatTabsSettings.Deserialize(settings)?.WebState ?? "";
                var appearance = ChatAppearance(state);
                if (appearance != _chatAppearance) { _chatAppearance = appearance; Publish(); }
            }
        }
        if (_dragWindow == null || _input == null) return;
        if (!VisibleInTree || FloatingWindow() != _dragWindow || !_input.IsKeyDown(Keyboard.Key.MouseLeft))
        {
            EndWindowDrag();
            return;
        }
        UpdateWindowDrag(_input.MouseScreenPosition);
    }

    protected override void VisibilityChanged(bool newVisible)
    {
        base.VisibilityChanged(newVisible);
        if (!VisibleInTree) { EndWindowDrag(); ClearConsoleKeys(); }
    }

    private void Publish() => PublishSnapshot(false);

    private void PublishSnapshot(bool retainStatic)
    {
        if (_interface.Length == 0 || !Web.IsReady) return;
        var data = SnapshotJson.Trim();
        if (data.Length < 2 || data[0] != '{' || data[^1] != '}') data = "{}";
        // A retained document already owns the same catalogue. Always replace dynamic fields.
        var catalogue = _staticData == null ? "" : retainStatic ? "\"resetPartialData\":true," :
            "\"replaceStaticData\":true,\"resetPartialData\":true,\"static_data\":" + _staticData + ",";
        Web.Send("update", "{\"replaceData\":true," + catalogue +
            "\"config\":{\"interface\":" + GameWebView.Quote(_interface) +
            ",\"presentation\":" + Web.Presentation +
            ",\"title\":" + GameWebView.Quote(_title) +
            ",\"status\":2,\"window\":{\"key\":\"deeplagoon\",\"fancy\":false}},\"data\":" + data[..^1] +
            (data.AsSpan(1, data.Length - 2).IsWhiteSpace() ? "" : ",") + "\"chatAppearance\":" + _chatAppearance + "}}");
        _documentHasStaticData = Web.ReuseDocument && Web.VisibleInTree && _staticData != null;
    }

    internal static string ChatAppearance(string chatState)
    {
        var appearance = new TguiData();
        if (!TguiActionData.TryParse(chatState, out var state, TguiChunkAssembler.MaxSettingsLength) ||
            state!.Object("settings") is not { } settings)
            return appearance.ToString();
        foreach (var key in new[] { "theme", "chatBgColor", "chatTextColor", "chatStyle" })
            if (settings.String(key) is { } value) appearance.String(key, value);
        if (settings.Object("styleOverrides") is { } styles)
        {
            var overrides = new TguiData();
            foreach (var key in new[] { "emote", "whisper", "deadsay", "telepathy" })
                if (styles.Object(key) is { } style)
                    overrides.Object(key, new TguiData().String("color", style.String("color"))
                        .Bool("disabled", style.String("disabled") == "true"));
            appearance.Object("styleOverrides", overrides);
        }
        return appearance.ToString();
    }
}
