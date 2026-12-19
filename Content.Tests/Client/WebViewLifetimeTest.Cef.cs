using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using Content.Client._DeepLagoon.WebUI;
using Microsoft.Win32.SafeHandles;
using NUnit.Framework;
using Robust.Client.UserInterface;
using Robust.Client.WebView;
using Robust.Shared.IoC;
using Xilium.CefGlue;

namespace Content.Tests.Client;

public sealed partial class WebViewLifetimeTest
{
    [Test]
    public void NativeCefProcessesRemainBoundedAfterAncestorExit()
    {
        var module = Environment.GetEnvironmentVariable("DEEPLAGOON_CEF_MODULE");
        var output = Environment.GetEnvironmentVariable("DEEPLAGOON_CEF_REPORT");
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(module) || string.IsNullOrEmpty(output))
            Assert.Ignore("Opt-in Windows native CEF regression: set DEEPLAGOON_CEF_MODULE and DEEPLAGOON_CEF_REPORT.");
        Directory.CreateDirectory(output);
        Assert.That(File.Exists(Path.Combine(module, "Robust.Client.WebView.exe")), Is.True);
        using var process = Process.GetCurrentProcess();
        Environment.SetEnvironmentVariable("ROBUST_CEF_BROWSER_PROCESS_ID", process.Id.ToString());
        Environment.SetEnvironmentVariable("ROBUST_CEF_BROWSER_PROCESS_MODULE", process.MainModule!.FileName);
        var library = NativeLibrary.Load(Path.Combine(module, "libcef.dll"));
        NativeLibrary.SetDllImportResolver(typeof(CefRuntime).Assembly, (name, _, _) =>
            name is "libcef" or "libcef.dll" ? library : IntPtr.Zero);
        CefRuntime.Load(module);
        var settings = new CefSettings
        {
            WindowlessRenderingEnabled = true, ExternalMessagePump = true, NoSandbox = true,
            BrowserSubprocessPath = Path.Combine(module, "Robust.Client.WebView.exe"),
            LocalesDirPath = Path.Combine(module, "cef_resources", "locales"),
            ResourcesDirPath = Path.Combine(module, "cef_resources"),
            CachePath = Path.Combine(output, "cef-cache-" + process.Id),
            LogFile = Path.Combine(output, "cef-" + process.Id + ".log"),
        };
        var app = (CefApp) Activator.CreateInstance(typeof(WebViewControl).Assembly.GetType("Robust.Client.WebView.Cef.RobustCefApp", true)!, new object[] { null });
        CefRuntime.Initialize(new CefMainArgs(new[] { "lifetime-smoke", "--disable-in-process-stack-traces" }), settings, app);
        var live = new HashSet<int>();
        var clients = new List<SmokeClient>();
        var native = new List<CefBrowser>();
        var report = new List<object>();
        var ui = IoCManager.Resolve<IUserInterfaceManager>();
        var registry = IoCManager.Resolve<WebViewLifetimeRegistry>();
        void Pump(int milliseconds)
        {
            var watch = Stopwatch.StartNew();
            do { CefRuntime.DoMessageLoopWork(); Thread.Sleep(5); } while (watch.ElapsedMilliseconds < milliseconds);
        }
        void CloseAll()
        {
            foreach (var browser in native) if (live.Contains(browser.Identifier)) browser.GetHost().CloseBrowser(true);
            var watch = Stopwatch.StartNew();
            while (live.Count > 0 && watch.ElapsedMilliseconds < 10000) Pump(25);
            Assert.That(live, Is.Empty);
            foreach (var browser in native) browser.Dispose();
            native.Clear(); clients.Clear();
            Pump(1000);
        }
        try
        {
            // Optional production-bundle check, in the same process as the native lifetime test.
            // CEF can be initialized only once. Exercise res://, not an HTTP substitute.
            if (Environment.GetEnvironmentVariable("DEEPLAGOON_CEF_WEB_ROOT") is { Length: > 0 } webRoot)
            {
                var resources = new PackagedTguiResources(webRoot);
                CefRuntime.RegisterSchemeHandlerFactory("res", "deeplagoon", resources);
                var editor = Environment.GetEnvironmentVariable("DEEPLAGOON_CEF_EDITOR") == "1";
                var reopened = new List<long>();
                var elapsed = new List<long>();
                for (var i = 0; i < 8; i++)
                {
                    resources.Requests.Clear();
                    var client = new SmokeClient(live, editor);
                    var info = CefWindowInfo.Create();
                    info.SetAsWindowless(IntPtr.Zero, false);
                    var watch = Stopwatch.StartNew();
                    var browser = CefBrowserHost.CreateBrowserSync(info, client,
                        new CefBrowserSettings { WindowlessFrameRate = 60 }, "res://deeplagoon/Web/DeepLagoon/interface.html");
                    clients.Add(client);
                    native.Add(browser);
                    void WaitFor(string message)
                    {
                        while (!resources.Requests.Contains(message) && watch.ElapsedMilliseconds < 10000) Pump(5);
                        Assert.That(resources.Requests, Does.Contain(message), string.Join(", ", resources.Requests));
                    }
                    WaitFor("ready");
                    if (editor)
                    {
                        void ShowEditor(int id)
                        {
                            browser.GetMainFrame().ExecuteJavaScript(
                                $$$"""
                                window.update(JSON.stringify({type:"update",payload:{
                                  replaceData:true,replaceStaticData:true,resetPartialData:true,static_data:{},
                                  config:{interface:"CharacterEditor",presentation:{{{id}}},status:2,window:{key:"test",fancy:false}},
                                  data:{mode:"appearance",available:true,name:"Пилот {{{id}}}",age:27,speciesName:"Человек",
                                    height:1,width:1,sex:0,gender:0,draftId:{{{id}}},tabs:[{mode:"appearance",name:"Основное",id:0}],
                                    setup:{characters:[]}}
                                }}));
                                """, "", 1);
                            WaitFor("health/presented");
                            if (i > 0) (id == 1 ? elapsed : reopened).Add(watch.ElapsedMilliseconds);
                            var messages = resources.Requests.ToArray();
                            Assert.That(Array.IndexOf(messages, "act/preview-bounds"),
                                Is.InRange(0, Array.IndexOf(messages, "health/presented") - 1),
                                "The native doll must be placed before the editor is revealed");
                            browser.GetMainFrame().ExecuteJavaScript(
                                $$"""
                                if(document.querySelector('.GraphiteProfile b')?.textContent === 'Пилот {{id}}')
                                    Byond.topic({type:"act/rendered"});
                                """, "", 1);
                            WaitFor("act/rendered");
                            Assert.That(resources.Requests, Does.Not.Contain("health/error"));
                        }

                        ShowEditor(1);
                        browser.GetMainFrame().ExecuteJavaScript(
                            """
                            window.update(JSON.stringify({type:"suspend"}));
                            requestAnimationFrame(() => requestAnimationFrame(() => {
                                if (!document.querySelector('.Graphite')) Byond.topic({type:"act/suspended"});
                            }));
                            """, "", 1);
                        WaitFor("act/suspended");
                        resources.Requests.Clear();
                        watch.Restart();
                        ShowEditor(2);
                        Assert.That(resources.Requests, Does.Not.Contain("/Web/DeepLagoon/interface.html"));
                        Assert.That(resources.Requests, Does.Not.Contain("/Web/DeepLagoon/tgui-CharacterEditor.bundle.js"));
                    }
                    else
                    {
                        browser.GetMainFrame().ExecuteJavaScript(
                            """window.update(JSON.stringify({type:"update",payload:{replaceData:true,config:{interface:"DeepLagoonDemo",presentation:1,status:2,window:{key:"test",fancy:false}},data:{count:42}}}));""", "", 1);
                        WaitFor("health/presented");
                        if (i > 0) elapsed.Add(watch.ElapsedMilliseconds);
                        browser.GetMainFrame().ExecuteJavaScript(
                            """if(document.body.textContent.includes("Value received from the server: 42")) Byond.topic({type:"act/rendered"});""", "", 1);
                        WaitFor("act/rendered");
                    }
                    Assert.That(resources.Requests, Does.Not.Contain("health/error"));
                    browser.GetHost().CloseBrowser(true);
                    while (live.Count > 0 && watch.ElapsedMilliseconds < 12000) Pump(5);
                    Assert.That(live, Is.Empty);
                    browser.Dispose();
                    native.Clear();
                    clients.Clear();
                }
                if (editor)
                {
                    TestContext.Out.WriteLine("CEF resume-to-presented ms: " + string.Join(", ", reopened));
                    File.WriteAllText(Path.Combine(output, "tgui-reopened.json"), JsonSerializer.Serialize(reopened));
                }
                TestContext.Out.WriteLine("CEF create-to-presented ms: " + string.Join(", ", elapsed));
                File.WriteAllText(Path.Combine(output, "tgui-times.json"), JsonSerializer.Serialize(elapsed));
            }

            _configureBrowser = proxy =>
            {
                CefBrowser browser = null;
                proxy.StartNative = () =>
                {
                    var client = new SmokeClient(live);
                    var info = CefWindowInfo.Create(); info.SetAsWindowless(IntPtr.Zero, false);
                    var browserSettings = new CefBrowserSettings { WindowlessFrameRate = 1 };
                    browser = CefBrowserHost.CreateBrowserSync(info, client, browserSettings, "data:text/html,<title>lifetime-" + native.Count + "</title>");
                    clients.Add(client); native.Add(browser);
                };
                proxy.CloseNative = () => browser.GetHost().CloseBrowser(true);
            };
            foreach (var baseline in new[] { true, false })
            {
                const int count = 12;
                for (var index = 0; index < count; index++)
                {
                    var host = new ExitHost();
                    if (baseline) host.Close = view =>
                    {
                        registry.Active.Remove(view);
                        view.ReleaseKeyboardFocus(); view.AlwaysActive = false; view.Orphan();
                    };
                    ui.WindowRoot.AddChild(host);
                    var view = new WebViewControl(); host.View = view; host.AddChild(view);
                    WebViewLifetime.Register(view, () => { });
                    Pump(100);
                    host.Orphan();
                    if (!baseline)
                    {
#pragma warning disable CS0618 // Cover disposal before the pending UI detach, with real native browsers.
                        if (index % 3 == 0) host.Dispose();
                        if (index % 3 == 1) view.Dispose();
#pragma warning restore CS0618
                    }
                    DrainDeferred(ui); Pump(200);
                    if (!baseline) Assert.That(_browsers[^1].Open, Is.False);
                }
                Pump(1500);
                var children = CefChildren(process.Id);
                report.Add(new { Baseline = baseline, Windows = count, NativeBrowsers = live.Count, Processes = children.Length, ProcessIds = children });
                Assert.That(live.Count, Is.EqualTo(baseline ? count : 0));
                if (!baseline) Assert.That(children.Length, Is.LessThanOrEqualTo(5), "Only shared GPU/services and a possible spare renderer may remain");
                CloseAll();
            }
            File.WriteAllText(Path.Combine(output, "native-processes.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            TestContext.Out.WriteLine(JsonSerializer.Serialize(report));
        }
        finally
        {
            _configureBrowser = null;
            CloseAll();
            CefRuntime.Shutdown();
        }
    }

    private sealed class PackagedTguiResources(string root) : CefSchemeHandlerFactory
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Requests = new();
        private readonly Dictionary<string, string> _files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(file => "/Web/DeepLagoon/" + Path.GetRelativePath(root, file).Replace('\\', '/'));
        private static readonly Type StreamResult = typeof(WebViewControl).Assembly.GetType(
            "Robust.Client.WebView.Cef.RequestResultStream", true)!;

        protected override CefResourceHandler Create(CefBrowser browser, CefFrame frame, string schemeName, CefRequest request)
        {
            var url = new Uri(request.Url);
            if (url.AbsolutePath == "/Web/DeepLagoon/bridge")
            {
                Requests.Enqueue(Uri.UnescapeDataString(url.Query[1..].Split('&')[0]));
                return Serve(new MemoryStream(Convert.FromBase64String(
                    "R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7")), "image/gif");
            }
            Requests.Enqueue(url.AbsolutePath);
            if (!_files.TryGetValue(url.AbsolutePath, out var file)) return null;
            var mime = Path.GetExtension(file) switch
            {
                ".html" => "text/html", ".js" => "text/javascript", ".css" => "text/css",
                ".ttf" => "font/ttf", ".woff2" => "font/woff2", _ => "application/octet-stream",
            };
            return Serve(File.OpenRead(file), mime);
        }

        private static CefResourceHandler Serve(Stream stream, string mime)
        {
            var result = Activator.CreateInstance(StreamResult, stream, mime, System.Net.HttpStatusCode.OK);
            return (CefResourceHandler) StreamResult.GetMethod("MakeHandler")!.Invoke(result, null)!;
        }
    }

    private sealed class SmokeClient : CefClient
    {
        private readonly SmokeRender _render;
        private readonly SmokeLifespan _lifetime;
        public SmokeClient(HashSet<int> live, bool editor = false)
        {
            _render = new SmokeRender(editor);
            _lifetime = new SmokeLifespan(live);
        }
        protected override CefRenderHandler GetRenderHandler() => _render;
        protected override CefLifeSpanHandler GetLifeSpanHandler() => _lifetime;
    }
    private sealed class SmokeRender(bool editor) : CefRenderHandler
    {
        protected override void GetViewRect(CefBrowser browser, out CefRectangle rect) => rect = editor
            ? new CefRectangle(0, 0, 1280, 720) : new CefRectangle(0, 0, 32, 32);
        protected override CefAccessibilityHandler GetAccessibilityHandler() => null;
        protected override bool GetScreenInfo(CefBrowser browser, CefScreenInfo screenInfo) => false;
        protected override void OnPopupSize(CefBrowser browser, CefRectangle rect) { }
        protected override void OnPaint(CefBrowser browser, CefPaintElementType type, CefRectangle[] dirtyRects, IntPtr buffer, int width, int height) { }
        protected override void OnAcceleratedPaint(CefBrowser browser, CefPaintElementType type, CefRectangle[] dirtyRects, in CefAcceleratedPaintInfo info) { }
        protected override void OnScrollOffsetChanged(CefBrowser browser, double x, double y) { }
        protected override void OnImeCompositionRangeChanged(CefBrowser browser, CefRange selectedRange, CefRectangle[] characterBounds) { }
    }
    private sealed class SmokeLifespan(HashSet<int> live) : CefLifeSpanHandler
    {
        protected override void OnAfterCreated(CefBrowser browser) => live.Add(browser.Identifier);
        protected override void OnBeforeClose(CefBrowser browser) => live.Remove(browser.Identifier);
    }

    private static int[] CefChildren(int parent)
    {
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        var entry = new ProcessEntry { Size = (uint) Marshal.SizeOf<ProcessEntry>() };
        var result = new List<int>();
        if (!Process32FirstW(snapshot, ref entry)) return result.ToArray();
        do
        {
            if (entry.Parent == parent && entry.Executable.Equals("Robust.Client.WebView.exe", StringComparison.OrdinalIgnoreCase)) result.Add((int) entry.Id);
        } while (Process32NextW(snapshot, ref entry));
        return result.ToArray();
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, Id;
        public UIntPtr Heap;
        public uint Module, Threads, Parent;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Executable;
    }
    [DllImport("kernel32.dll")] private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint process);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);
}
