using System.Collections.Concurrent;
using System.IO;
using System.Text;
using Content.Shared._DeepLagoon.WebUI;
using Robust.Shared.Configuration;
using Robust.Client.UserInterface;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;
using Robust.Client.WebView;
using Robust.Shared.Timing;

namespace Content.Client._DeepLagoon.WebUI;

/// <summary>
/// Local packaged web UI. CEF callbacks run on another thread: only enqueue here;
/// dispatch messages after the UI frame traversal. Remote documents and downloads are rejected.
/// </summary>
public sealed class GameWebView : Control
{
    private const float FirstPresentationTimeout = 45;
    private const float HeartbeatTimeout = 15;
    private TimeSpan _logWindow;
    private int _logCount;
    private static readonly byte[] BridgeAck = Convert.FromBase64String(
        "R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7");
    private WebViewControl? _view;
    private readonly TguiRequestPolicy _requests;
    private readonly string? _devOrigin;
    private readonly ConcurrentQueue<string> _incoming = new();
    private readonly Queue<string> _outgoing = new();
    private readonly TguiChunkAssembler _chunks = new();
    private bool _ready;
    private bool _disposed;
    private bool _shuttingDown;
    private bool _messageDispatchPending;
    private bool _explicitTextInput;
    private float _healthWait;
    private float _pingWait;
    private bool _healthCheckPending;
    private bool _healthFailed;
    private bool _recovering;
    private bool _warmSuspended;
    private bool _viewportPending;
    private float _viewportScale;
    // A reusable storefront only needs the public AlwaysActive lifecycle.
    // Other windows retain the stock module's default close-on-hide behavior.
    internal bool ReuseDocument { get; set; }
    internal bool ResumePending => ReuseDocument && _warmSuspended;
    internal bool ReuseEditorDocument { get; set; }
    private bool CanKeepWarm => _suspendWhenHidden && (ReuseEditorDocument
        ? _devOrigin == null && _ready && !_healthFailed && !_recovering && !AwaitingPresentation
        : WebViewCapabilities.NativeLifecycle || ReuseDocument);
    private readonly bool _suspendWhenHidden;
    private readonly bool _captureKeyboard;
    private readonly NativeChatBackground _background;
    private readonly PanelContainer? _presentationCover;
    public int Presentation { get; private set; } = 1;

    public void InvalidatePresentation()
    {
        Presentation++;
        if (_presentationCover != null) _presentationCover.Visible = true;
    }
    public bool BrowserActive => _view?.IsInsideTree == true;
    public bool IsReady => _ready;
    public bool IsPresented => _ready && VisibleInTree && !_warmSuspended && !AwaitingPresentation;
    internal bool AwaitingPresentation => _presentationCover?.Visible == true;
    internal event Action? Presented;
    private float HealthTimeout => !_ready || AwaitingPresentation ? FirstPresentationTimeout : HeartbeatTimeout;
    public event Action<string, string>? Message;
    public event Action? Ready;
    public event Action? Failed;
    public event Action? Resumed;
    internal event Action<string, string>? Sending;

    public void FocusInput() => _view?.GrabKeyboardFocus();
    public void SyncInputFocus()
    {
        if (_ready && !_disposed) _view?.ExecuteJavaScript("window.DeepLagoonHealth?.syncFocus();");
    }

    public bool HasInputFocus => _view?.HasKeyboardFocus() == true;

    public void SendGridEditorKey(string code, bool down, bool control, bool shift, bool alt)
    {
        if (!_ready || _disposed) return;
        var detail = new TguiData().String("code", code).Bool("down", down).Bool("ctrlKey", control)
            .Bool("shiftKey", shift).Bool("altKey", alt).ToString();
        _view?.ExecuteJavaScript("window.dispatchEvent(new CustomEvent('grid-editor-key',{detail:" + detail + "}));");
    }

    public void SetWindowDragging(bool dragging)
    {
        if (!_ready || _disposed) return;
        _view?.ExecuteJavaScript("window.dispatchEvent(new CustomEvent('deeplagoon/window-drag', {detail:" +
            (dragging ? "true" : "false") + "}));");
    }

    public void FocusTextInput()
    {
        FocusInput();
        _explicitTextInput = true;
        _view?.Root?.Window?.TextInputStart();
        if (_ready)
            _view?.ExecuteJavaScript("window.focus(); window.dispatchEvent(new Event('deeplagoon/focus-input'));");
    }

    // Compatibility path for the old official module's incorrect Return char event.
    public void SendInputKey(bool tab, bool shift)
    {
        if (!_ready || _disposed || !HasInputFocus) return;
        _view?.ExecuteJavaScript("document.activeElement?.dispatchEvent(new KeyboardEvent('keydown', {" +
            (tab ? "key:'Tab',code:'Tab',keyCode:9,which:9," : "key:'Enter',code:'Enter',keyCode:13,which:13,") +
            "bubbles:true,cancelable:true,shiftKey:" +
            (shift ? "true" : "false") + "}));");
    }

    public void ReleaseTextInput()
    {
        if (_explicitTextInput && HasInputFocus) _view?.Root?.Window?.TextInputStop();
        _explicitTextInput = false;
    }

    public void PrepareForShutdown()
    {
        if (_disposed || _shuttingDown) return;
        lock (_incoming) _shuttingDown = true;
        _chunks.Reset();
        if (_view != null) WebViewLifetime.Resume(_view);
        // EntryPoint calls this while CEF is still alive. Later entity/UI
        // teardown (including window dragging) must not execute JavaScript.
        ReleaseTextInput();
        _ready = false;
        _outgoing.Clear();
        while (_incoming.TryDequeue(out _)) { }
    }

    /// <summary>Release CEF for a native view, while allowing this host to start again later.</summary>
    public void PauseBrowser()
    {
        if (_disposed || _shuttingDown) return;
        SuspendBrowser();
        _ready = false;
        _healthFailed = _recovering = _warmSuspended = false;
        _background.Reset();
        _outgoing.Clear();
        while (_incoming.TryDequeue(out _)) { }
    }

    public void StopBrowser()
    {
        PrepareForShutdown();
        SuspendBrowser();
    }

    public GameWebView(bool chat = false, bool suspendWhenHidden = false, bool captureKeyboard = false, bool gatePresentation = false)
    {
        _captureKeyboard = captureKeyboard;
        _suspendWhenHidden = suspendWhenHidden;
        HorizontalExpand = VerticalExpand = true;
        // Interfaces such as the character editor use the same native layer.
        // It draws nothing until the document publishes an enabled preset.
        _background = new NativeChatBackground();
        AddChild(_background);
        if (gatePresentation)
        {
            // The signed WebView can draw uninitialized GPU memory before CEF's first paint.
            // Keep drawing underneath the cover so the first real frame uploads normally.
            _presentationCover = new PanelContainer
            {
                PanelOverride = new StyleBoxFlat(Color.FromHex("#171c24")),
                MouseFilter = MouseFilterMode.Stop,
            };
            AddChild(_presentationCover);
        }
#if DEBUG
        _devOrigin = TguiDevelopmentPolicy.GetOrigin(IoCManager.Resolve<IConfigurationManager>().GetCVar(WebUiCVars.DevServer));
#endif
        _requests = new TguiRequestPolicy(chat, _devOrigin);
        // Defer module/browser creation until a visible frame. Classic mode needs no CEF at all.
    }

    private WebViewControl CreateView()
    {
        var view = new WebViewControl
        {
            HorizontalExpand = true,
            VerticalExpand = true,
            // Stock WebView delivers mouse clicks through keyboard-focused raw
            // input. The chat bridge releases focus after non-editable clicks.
            KeyboardFocusOnClick = true,
            Url = _requests.DocumentUrl
        };
        view.AddBeforeBrowseHandler(BeforeBrowse);
        view.AddResourceRequestHandler(ResourceRequest);
        WebViewLifetime.Register(view, PrepareForShutdown);
        return view;
    }

    private void BeforeBrowse(IBeforeBrowseContext context)
    {
        if (!_requests.AllowsDocument(context.Url, context.Method, context.IsRedirect))
            context.DoCancel();
    }

    private void ResourceRequest(IRequestHandlerContext context)
    {
        if (!_requests.AllowsRequest(context.Url, context.Method, context.IsNavigation, context.IsDownload,
                context.RequestInitiator, out var message))
        {
            context.DoCancel();
            return;
        }
        if (message == null) return;
        if (!TryEnqueue(message))
        {
            context.DoCancel();
            return;
        }
        context.DoRespondStream(new MemoryStream(BridgeAck, writable: false), "image/gif");
    }

    private bool TryEnqueue(string message)
    {
        // Serialize the producer check with shutdown. Never call back into CEF under this lock.
        lock (_incoming)
        {
            if (_disposed || _shuttingDown || _incoming.Count >= 64) return false;
            if (ReuseEditorDocument && _warmSuspended) return true;
            _incoming.Enqueue(message);
            return true;
        }
    }

    public void Send(string type, string payloadJson)
    {
        if (!_disposed) Sending?.Invoke(type, payloadJson);
        if (_disposed || _shuttingDown) return;
        // The panel retains its latest state. Do not replay old patches on a fresh draft.
        if (ReuseEditorDocument && _warmSuspended) return;
        if (CanKeepWarm && !VisibleInTree && type == "chat/message") return;
        var json = "{\"type\":" + Quote(type) + ",\"payload\":" + payloadJson + "}";
        if (!_ready || CanKeepWarm && !VisibleInTree)
        {
            if (_outgoing.Count < 256)
                _outgoing.Enqueue(json);
            return;
        }
        Dispatch(json);
    }

    public void Reload()
    {
        if (_disposed || _shuttingDown || WebViewLifetime.IsShuttingDown) return;
        if (!BrowserActive)
        {
            // Creation can fail before a document exists. Only an explicit retry
            // should allow another attempt, and only while this panel is visible.
            if (!_healthFailed) return;
            _healthFailed = false;
            AttachVisibleDocument();
            return;
        }
        _ready = false;
        _healthWait = _pingWait = 0;
        _healthFailed = false;
        _recovering = false;
        _background?.Reset();
        InvalidatePresentation();
        _outgoing.Clear();
        while (_incoming.TryDequeue(out _)) { }
        _chunks.Reset();
        _view?.Reload();
    }

    private void Dispatch(string json) => _view?.ExecuteJavaScript("try { window.update(" +
        Quote(json) + "); } catch (error) { console.error(error); }");

    /// <summary>JSON string encoding without adding non-sandboxed client dependencies.</summary>
    public static string Quote(string value)
    {
        var builder = new StringBuilder(value.Length + 2);
        AppendQuoted(builder, value);
        return builder.ToString();
    }

    public static void AppendQuoted(StringBuilder builder, string value)
    {
        builder.Append('"');
        foreach (var c in value)
        {
            if (c == '\\' || c == '"') builder.Append('\\').Append(c);
            else if (c < ' ' || c == '\u2028' || c == '\u2029')
                builder.Append("\\u").Append(((int)c).ToString("x4"));
            else builder.Append(c);
        }
        builder.Append('"');
    }

    internal void AttachVisibleDocument()
    {
        if (_disposed || _shuttingDown || _healthFailed || _view?.Parent != null ||
            !VisibleInTree || WebViewLifetime.IsShuttingDown) return;
        try
        {
            _view ??= CreateView();
            AddChild(_view);
            _viewportPending = true;
            _presentationCover?.SetPositionLast();
            if (!ReuseEditorDocument && CanKeepWarm) _view.AlwaysActive = true;
        }
        catch (Exception e)
        {
            // AddChild assigns Parent before starting CEF. Release a partially attached view before retry.
            SuspendBrowser();
            _healthFailed = true;
            Robust.Shared.Log.Logger.GetSawmill("tgui").Error($"TGUI browser could not start: {e.GetType().Name}");
            UserInterfaceManager.DeferAction(() => { if (!_disposed && !_shuttingDown && _healthFailed) Failed?.Invoke(); });
        }
    }

    protected override void FrameUpdate(FrameEventArgs args)
    {
        base.FrameUpdate(args);
        if (_disposed || _shuttingDown || WebViewLifetime.IsShuttingDown) return;
        if (VisibleInTree && _view?.Parent == null && !_healthFailed)
        {
            AttachVisibleDocument();
            if (_healthFailed) return;
        }
        if (VisibleInTree && _view?.IsInsideTree == true &&
            (_viewportPending || _viewportScale != _view.UIScale) && WebViewLifetime.InitializeViewport(_view))
        {
            _viewportPending = false;
            _viewportScale = _view.UIScale;
        }
        if (_warmSuspended && VisibleInTree)
        {
            if (_view != null) WebViewLifetime.Resume(_view);
            lock (_incoming) _warmSuspended = false;
            _healthWait = _pingWait = 0;
            if (_ready)
            {
                while (_outgoing.TryDequeue(out var queued)) Dispatch(queued);
                var resumedPresentation = Presentation;
                UserInterfaceManager.DeferAction(() =>
                {
                    if (!_disposed && VisibleInTree && _ready && (!ReuseDocument || Presentation == resumedPresentation))
                        Resumed?.Invoke();
                });
            }
        }
        // Process a pending ready, heartbeat or presentation before acting on the timeout.
        if (!_messageDispatchPending && !_incoming.IsEmpty)
        {
            _messageDispatchPending = true;
            // Bridge handlers can add or remove windows after the UI traversal.
            UserInterfaceManager.DeferAction(() =>
            {
                _messageDispatchPending = false;
                DispatchIncoming();
            });
        }
        if (!_disposed && BrowserActive && VisibleInTree && !_healthFailed)
        {
            _healthWait += args.DeltaSeconds;
            _pingWait += args.DeltaSeconds;
            if (_ready && _pingWait >= 2)
            {
                _pingWait = 0;
                _view?.ExecuteJavaScript("window.DeepLagoonHealth?.ping();");
            }
            if (!_healthCheckPending && _healthWait >= HealthTimeout)
            {
                _healthCheckPending = true;
                UserInterfaceManager.DeferAction(() =>
                {
                    _healthCheckPending = false;
                    if (_disposed || _shuttingDown || !BrowserActive || !VisibleInTree || _healthWait < HealthTimeout)
                        return;
                    if (!_recovering)
                    {
                        var pending = !_ready ? "document ready" : AwaitingPresentation ? "first presentation" : "heartbeat";
                        Robust.Shared.Log.Logger.GetSawmill("tgui").Warning($"TGUI timed out waiting for {pending}; reloading the page.");
                        Reload();
                        _recovering = true;
                        return;
                    }
                    _healthFailed = true;
                    _ready = false;
                    ReleaseTextInput();
                    _view?.ReleaseKeyboardFocus();
                    Robust.Shared.Log.Logger.GetSawmill("tgui").Error("TGUI recovery failed; using the native fallback or retry control.");
                    Failed?.Invoke();
                });
            }
        }
    }

    private void DispatchIncoming()
    {
        // A deferred dispatch may run after the window was minimized.
        if (ResumePending) return;
        for (var i = 0; i < 32 && _incoming.TryDequeue(out var json); i++)
        {
            if (_disposed || _shuttingDown)
                return;
            var fields = json.Split('&', 2);
            if (fields.Length != 2) continue;
            var type = Uri.UnescapeDataString(fields[0]);
            var payload = Uri.UnescapeDataString(fields[1]);
            if (type == "bridge/chunk" && !_chunks.TryAppend(payload, out type, out payload)) continue;
            if (type.Length > 68 || payload.Length > (type == "panel/state_set"
                    ? TguiChunkAssembler.MaxSettingsLength : WebUiActionMessage.MaxPayloadLength)) continue;
            switch (type)
            {
                case "health/presented":
                    if (_ready && VisibleInTree && TguiActionData.TryParse(payload, out var presented) &&
                        presented!.TryInt("presentation", out var presentation) && presentation == Presentation &&
                        _presentationCover != null)
                    {
                        var firstPaint = _presentationCover.Visible;
                        _presentationCover.Visible = false;
                        _healthWait = 0;
                        _recovering = false;
                        // AlwaysActive is the stock control's public lifetime switch.
                        // Never start a hidden browser or keep a failed/cold one alive.
                        if (firstPaint && ReuseEditorDocument && CanKeepWarm && _view is { IsInsideTree: true })
                            _view.AlwaysActive = true;
                        if (firstPaint) Presented?.Invoke();
                    }
                    break;
                case "ready":
                    _chunks.Reset();
                    if (_healthFailed) break;
                    if (_ready && ReuseDocument) InvalidatePresentation();
                    // Vite may reload the document after an HTML/non-component edit.
                    // Keep the native window open and let its owner resend current state.
                    if (!WebViewCapabilities.NativeLifecycle)
                    {
                        _view?.Arrange(UIBox2.FromDimensions(System.Numerics.Vector2.Zero, Size + System.Numerics.Vector2.One));
                        InvalidateArrange();
                    }
                    _ready = true;
                    _healthWait = 0;
                    if (WebViewCapabilities.NativeLifecycle && _devOrigin == null)
                        _view?.ExecuteJavaScript("window.__deeplagoonFetchBridge = true;");
                    if (_captureKeyboard) _view?.ExecuteJavaScript("window.__deeplagoonCaptureKeys = true;");
                    if (_background != null)
                        _view?.ExecuteJavaScript("window.__deeplagoonNativeBackground = true; window.dispatchEvent(new Event('deeplagoon/native-background'));");
                    while (_outgoing.TryDequeue(out var queued))
                        Dispatch(queued);
                    Ready?.Invoke();
                    break;
                case "health/pong":
                    if (!_ready || AwaitingPresentation) break;
                    _healthWait = 0;
                    _recovering = false;
                    break;
                case "health/error":
                    Robust.Shared.Log.Logger.GetSawmill("tgui").Error("Unhandled script error in packaged TGUI; scheduling recovery.");
                    _healthWait = HealthTimeout;
                    break;
                case "log":
                    LogPage(payload);
                    break;
                case "native-background":
                    _background?.Configure(payload);
                    break;
                case "chat-input-focus":
                    if (!VisibleInTree || _view?.IsInsideTree != true ||
                        !TguiActionData.TryParse(payload, out var focus)) break;
                    if (focus!.String("active") == "true")
                    {
                        FocusInput();
                        if (focus.String("text") == "false") ReleaseTextInput();
                        else
                        {
                            _explicitTextInput = true;
                            _view?.Root?.Window?.TextInputStart();
                        }
                    }
                    else if (focus.String("active") == "false")
                    {
                        ReleaseTextInput();
                        // Do not release another window's focus (e.g. the composer).
                        _view?.ReleaseKeyboardFocus();
                    }
                    break;
                default:
                    Message?.Invoke(type, payload);
                    break;
            }
        }
    }

    private void LogPage(string payload)
    {
        var now = IoCManager.Resolve<IGameTiming>().RealTime;
        if (now - _logWindow >= TimeSpan.FromSeconds(1)) { _logWindow = now; _logCount = 0; }
        if (++_logCount > 5 || !TguiActionData.TryParse(payload, out var entry)) return;
        var level = entry!.String("level");
        if (level is not ("warn" or "error")) return;
        var ns = entry.String("ns") ?? "";
        var message = entry.String("message") ?? "";
        if (ns.Length > 64) ns = ns[..64];
        if (message.Length > 2048) message = message[..2048];
        var log = Robust.Shared.Log.Logger.GetSawmill("tgui.page");
        if (level == "error") log.Error("{Document} [{Namespace}] {Message}", _requests.DocumentUrl, ns, message);
        else log.Warning("{Document} [{Namespace}] {Message}", _requests.DocumentUrl, ns, message);
    }

    protected override void ExitedTree()
    {
        base.ExitedTree();
        if ((_warmSuspended || CanKeepWarm) && !_disposed && !_shuttingDown && _view?.AlwaysActive == true)
        {
            KeepWarm();
            return;
        }
        if (!_disposed) SuspendBrowser();
        _ready = false;
        _background?.Reset();
        _outgoing.Clear();
        while (_incoming.TryDequeue(out _)) { }
    }

    protected override void VisibilityChanged(bool newVisible)
    {
        base.VisibilityChanged(newVisible);
        if (_disposed || _shuttingDown) return;
        if (VisibleInTree)
        {
            if (_view != null) WebViewLifetime.Resume(_view);
            return;
        }
        if (_view?.Parent == null) return;
        if ((_warmSuspended || CanKeepWarm) && _view.AlwaysActive)
        {
            KeepWarm();
            return;
        }
        SuspendBrowser();
        _ready = false;
        _background?.Reset();
        _outgoing.Clear();
        while (_incoming.TryDequeue(out _)) { }
    }

    private void KeepWarm()
    {
        if (_warmSuspended)
        {
            // The window can reopen and close again before its next frame.
            WebViewLifetime.KeepWarm(_view!, CloseWarmBrowser);
            return;
        }
        InvalidatePresentation();
        ReleaseTextInput();
        _view?.ReleaseKeyboardFocus();
        if (ReuseDocument)
        {
            _chunks.Reset();
            _outgoing.Clear();
            // The page sends ready only once. Keep it across a minimize before first dispatch,
            // but never carry actions or an acknowledgement into a new presentation.
            lock (_incoming)
            {
                string? ready = null;
                while (_incoming.TryDequeue(out var message))
                {
                    if (message.StartsWith("ready&", StringComparison.Ordinal))
                        ready = message;
                }
                if (ready != null)
                {
                    _ready = false;
                    _incoming.Enqueue(ready);
                }
            }
        }
        if (ReuseEditorDocument)
        {
            // Discard the draft view and all queued work before retaining the document.
            // New content arrives only as a full snapshot on resume.
            lock (_incoming)
            {
                _warmSuspended = true;
                while (_incoming.TryDequeue(out _)) { }
            }
            _chunks.Reset();
            _outgoing.Clear();
            _background.Reset();
            Dispatch("{\"type\":\"suspend\"}");
        }
        else
            _warmSuspended = true;
        WebViewLifetime.KeepWarm(_view!, CloseWarmBrowser);
    }

    protected override void EnteredTree()
    {
        base.EnteredTree();
        if (VisibleInTree && _view != null) WebViewLifetime.Resume(_view);
    }

    private void CloseWarmBrowser()
    {
        if (_disposed || _shuttingDown || VisibleInTree || !_warmSuspended) return;
        SuspendBrowser();
        _ready = false;
        _background.Reset();
        _outgoing.Clear();
        while (_incoming.TryDequeue(out _)) { }
    }

    private void SuspendBrowser()
    {
        _chunks.Reset();
        InvalidatePresentation();
        ReleaseTextInput();
        if (_view == null) return;
        var view = _view;
        _view = null;
        view.RemoveBeforeBrowseHandler(BeforeBrowse);
        view.RemoveResourceRequestHandler(ResourceRequest);
        WebViewLifetime.Close(view);
        _warmSuspended = false;
        _healthWait = _pingWait = 0;
        _healthFailed = _recovering = false;
        // Recreate lazily on a visible frame, with fresh layout and lifetime registration.
    }

    [Obsolete("Controls should only be removed from UI tree instead of being disposed")]
    protected override void Dispose(bool disposing)
    {
        ReleaseTextInput();
        lock (_incoming) _disposed = true;
        _chunks.Reset();
        if (_view != null)
        {
            _view.RemoveBeforeBrowseHandler(BeforeBrowse);
            _view.RemoveResourceRequestHandler(ResourceRequest);
            WebViewLifetime.Close(_view);
            _view = null;
        }
        WebViewLifetime.DetachClosingChildren(this);
        base.Dispose(disposing);
    }
}
