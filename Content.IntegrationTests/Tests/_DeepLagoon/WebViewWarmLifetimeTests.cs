using System.Collections.Concurrent;
using System.Reflection;
using Content.Client._DeepLagoon.WebUI;
using Content.Client.VendingMachines;
using Moq;
using Robust.Client.UserInterface;
using Robust.Client.WebView;
using Robust.Shared.GameObjects;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture]
public sealed class WebViewWarmLifetimeTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Test]
    public async Task DisposingDetachedGameHostDoesNotDisposeClosingStockView()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { InLobby = true });
        await pair.Client.WaitAssertion(() =>
        {
            var ui = pair.Client.ResolveDependency<IUserInterfaceManager>();
            var registry = pair.Client.ResolveDependency<WebViewLifetimeRegistry>();
            var web = new GameWebView();
            ui.WindowRoot.AddChild(web);
            typeof(GameWebView).GetMethod("FrameUpdate", Private)!.Invoke(web, new object[] { new FrameEventArgs(0) });
            var view = (WebViewControl) typeof(GameWebView).GetField("_view", Private)!.GetValue(web)!;
            web.Orphan();
#pragma warning disable CS0618
            web.Dispose();
#pragma warning restore CS0618
            Assert.That(view.Parent, Is.Null);
            Assert.That(view.IsInsideTree, Is.False);
            Assert.That(view.Disposed, Is.False, "Stock CEF may still query the detached view until OnBeforeClose");
            Assert.That(registry.Active.ContainsKey(view), Is.False);
            Assert.That(registry.Closing.Contains(view), Is.False);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task VendorMinimizePreservesPendingReadyButCloseDiscardsUnreadyDocument()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { InLobby = true });
        await pair.Client.WaitAssertion(() =>
        {
            var vendors = pair.Client.EntMan.System<VendingMachineSystem>();
            var frame = typeof(GameWebView).GetMethod("FrameUpdate", Private)!;
            var dispatch = typeof(GameWebView).GetMethod("DispatchIncoming", Private)!;
            var registry = pair.Client.ResolveDependency<WebViewLifetimeRegistry>();
            var owner = new EntityUid(42);
            var stock = new TguiData().Number("stock", 1);
            var initial = registry.Active.Count;
            foreach (var minimize in new[] { false, true })
            {
                var window = vendors.TakeStorefront(owner, "{}", stock);
                var web = window.Panel.Web;
                var incoming = (ConcurrentQueue<string>)typeof(GameWebView).GetField("_incoming", Private)!.GetValue(web)!;
                var ready = 0;
                var actions = 0;
                web.Ready += () => ready++;
                window.Panel.OnAction += (_, _) => actions++;
                window.Open();
                web.Visible = true;
                frame.Invoke(web, new object[] { new FrameEventArgs(0) });
                incoming.Enqueue("ready&%7B%7D");
                incoming.Enqueue("act%2Fvend&%7B%7D");
                if (minimize)
                {
                    window.Visible = false;
                    dispatch.Invoke(web, null);
                    Assert.That(ready, Is.Zero);
                    window.Visible = true;
                    frame.Invoke(web, new object[] { new FrameEventArgs(0) });
                    dispatch.Invoke(web, null);
                    Assert.That(ready, Is.EqualTo(1));
                    Assert.That(web.IsReady, Is.True);
                    Assert.That(web.IsPresented, Is.False);
                    Assert.That(actions, Is.Zero);
                }

                vendors.ReturnStorefront(window);
                Assert.That(window.Disposed, Is.EqualTo(!minimize));
                if (minimize)
                    registry.Warm.Expire(TimeSpan.MaxValue);
                Assert.That(registry.Active.Count, Is.EqualTo(initial));
            }
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task SameVendorReusesOneReadyDocumentUntilExpiry()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { InLobby = true });
        await pair.Client.WaitAssertion(() =>
        {
            var registry = pair.Client.ResolveDependency<WebViewLifetimeRegistry>();
            var vendors = pair.Client.EntMan.System<VendingMachineSystem>();
            var frame = typeof(GameWebView).GetMethod("FrameUpdate", Private)!;
            var field = typeof(GameWebView).GetField("_view", Private)!;
            var initial = registry.Active.Count;
            var owner = new EntityUid(42);
            var stock = new TguiData().Number("stock", 1);
            var window = vendors.TakeStorefront(owner, "{}", stock);
            var web = window.Panel.Web;
            window.Open();
            web.Visible = true;
            frame.Invoke(web, new object[] { new FrameEventArgs(0) });
            var browser = (WebViewControl)field.GetValue(web)!;
            // Headless cannot execute JS. Drive the document acknowledgements explicitly.
            typeof(GameWebView).GetField("_ready", Private)!.SetValue(web, true);
            var incoming = (ConcurrentQueue<string>)typeof(GameWebView).GetField("_incoming", Private)!.GetValue(web)!;
            var dispatch = typeof(GameWebView).GetMethod("DispatchIncoming", Private)!;
            for (var i = 0; i < 6; i++)
            {
                var oldPresentation = web.Presentation;
                vendors.ReturnStorefront(window);
                Assert.That(window.IsOpen, Is.False);
                Assert.That(web.Presentation, Is.GreaterThan(oldPresentation));
                Assert.That(registry.Warm.ExpiresAt, Is.Not.Null);
                var next = vendors.TakeStorefront(owner, "{}", new TguiData().Number("stock", 1));
                Assert.That(next, Is.SameAs(window));
                next.Open();
                frame.Invoke(web, new object[] { new FrameEventArgs(0) });
                incoming.Enqueue("health/presented&{\"presentation\":" + oldPresentation + "}");
                dispatch.Invoke(web, null);
                Assert.That(web.IsPresented, Is.False, "A retained document must wait for the new presentation");
                incoming.Enqueue("health/presented&{\"presentation\":" + web.Presentation + "}");
                dispatch.Invoke(web, null);
                Assert.That(web.IsPresented, Is.True);
                Assert.That(registry.Warm.ExpiresAt, Is.Null);
                Assert.That(field.GetValue(web), Is.SameAs(browser));
                Assert.That(registry.Active.Count, Is.EqualTo(initial + 1));
            }

            var parallel = vendors.TakeStorefront(owner, "{}", stock);
            Assert.That(parallel, Is.Not.SameAs(window));
            vendors.ReturnStorefront(parallel);
            vendors.ReturnStorefront(window);
            registry.Warm.Expire(registry.Warm.ExpiresAt!.Value);
            Assert.That(web.IsReady, Is.False);
            Assert.That(browser.AlwaysActive, Is.False);
            Assert.That(registry.Active.Count, Is.EqualTo(initial));
            var fresh = vendors.TakeStorefront(owner, "{}", stock);
            Assert.That(fresh, Is.Not.SameAs(window));
            vendors.ReturnStorefront(fresh);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task VendorOwnerCatalogueOrStockChangeDiscardsTheOldTexture()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { InLobby = true });
        await pair.Client.WaitAssertion(() =>
        {
            var vendors = pair.Client.EntMan.System<VendingMachineSystem>();
            var frame = typeof(GameWebView).GetMethod("FrameUpdate", Private)!;
            var ready = typeof(GameWebView).GetField("_ready", Private)!;
            var owner = new EntityUid(42);
            var stock = new TguiData().Number("stock", 1);
            foreach (var (nextOwner, nextCatalogue, nextStock) in new[]
                     {
                         (new EntityUid(43), "{}", stock),
                         (owner, "{\"price\":50}", stock),
                         (owner, "{}", new TguiData().Number("stock", 0)),
                     })
            {
                var first = vendors.TakeStorefront(owner, "{}", stock);
                first.Open();
                var web = first.Panel.Web;
                web.Visible = true;
                frame.Invoke(web, new object[] { new FrameEventArgs(0) });
                ready.SetValue(web, true);
                vendors.ReturnStorefront(first);
                var next = vendors.TakeStorefront(nextOwner, nextCatalogue, nextStock);
                Assert.That(next, Is.Not.SameAs(first));
                Assert.That(next.Panel.Web.IsReady, Is.False);
                Assert.That(web.IsReady, Is.False);
                vendors.ReturnStorefront(next);
            }
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task ShortHidePreservesControlAndReadyStateButExpiryReleasesIt()
    {
        if (!WebViewCapabilities.NativeLifecycle)
            Assert.Ignore("The official module uses the separately tested close/recreate fallback.");
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { InLobby = true });
        await pair.Client.WaitAssertion(() =>
        {
            var ui = pair.Client.ResolveDependency<IUserInterfaceManager>();
            using var web = new GameWebView(suspendWhenHidden: true);
            ui.WindowRoot.AddChild(web);
            var frame = typeof(GameWebView).GetMethod("FrameUpdate", Private)!;
            frame.Invoke(web, new object[] { new FrameEventArgs(0) });
            var view = (WebViewControl)typeof(GameWebView).GetField("_view", Private)!.GetValue(web)!;
            Assert.That(view.AlwaysActive, Is.True);
            // Headless never executes the document: simulate only its Ready handshake.
            typeof(GameWebView).GetField("_ready", Private)!.SetValue(web, true);
            web.Visible = false;
            web.Send("update", "{\"data\":{\"name\":\"latest\"}}");
            Assert.That(view.Parent, Is.SameAs(web));
            Assert.That(web.IsReady, Is.True);
            web.Visible = true;
            frame.Invoke(web, new object[] { new FrameEventArgs(0) });
            Assert.That(typeof(GameWebView).GetField("_warmSuspended", Private)!.GetValue(web), Is.False);
            Assert.That(typeof(GameWebView).GetField("_view", Private)!.GetValue(web), Is.SameAs(view));
            web.Orphan();
            Assert.That(web.IsReady, Is.True, "Removing a retained editor from the UI tree must preserve its document");
            ui.WindowRoot.AddChild(web);
            frame.Invoke(web, new object[] { new FrameEventArgs(0) });
            Assert.That(typeof(GameWebView).GetField("_warmSuspended", Private)!.GetValue(web), Is.False);
            web.Visible = false;
            pair.Client.ResolveDependency<WebViewLifetimeRegistry>().Warm.Expire(TimeSpan.MaxValue);
            Assert.That(web.IsReady, Is.False);
            Assert.That(view.Parent, Is.Null);
            Assert.That(view.AlwaysActive, Is.False);
            web.Visible = true;
            frame.Invoke(web, new object[] { new FrameEventArgs(0) });
            var replacement = (WebViewControl)typeof(GameWebView).GetField("_view", Private)!.GetValue(web)!;
            Assert.That(replacement, Is.Not.SameAs(view));
            Assert.That(pair.Client.ResolveDependency<WebViewLifetimeRegistry>().Active.ContainsKey(replacement), Is.True);
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task StockModuleHidingClosesAndRecreatesBrowserWithoutForkApi()
    {
        Assert.That(WebViewCapabilities.NativeLifecycle, Is.False, "Production tests must use the stock client module");
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { InLobby = true, Destructive = true });
        await pair.Client.WaitAssertion(() =>
        {
            var ui = pair.Client.ResolveDependency<IUserInterfaceManager>();
            using var web = new GameWebView(suspendWhenHidden: true);
            ui.WindowRoot.AddChild(web);
            var frame = typeof(GameWebView).GetMethod("FrameUpdate", Private)!;
            frame.Invoke(web, new object[] { new FrameEventArgs(0) });
            var field = typeof(GameWebView).GetField("_view", Private)!;
            var first = (WebViewControl)field.GetValue(web)!;
            Assert.That(first.AlwaysActive, Is.False);
            typeof(GameWebView).GetField("_ready", Private)!.SetValue(web, true);
            web.Visible = false;
            Assert.That(first.Parent, Is.Null);
            Assert.That(web.IsReady, Is.False);
            Assert.That(field.GetValue(web), Is.Not.SameAs(first));
            web.Visible = true;
            frame.Invoke(web, new object[] { new FrameEventArgs(0) });
            Assert.That(web.BrowserActive, Is.True);
            // Mirrors the official engine's mod-loader -> CEF -> entities order.
            using var hidden = new GameWebView(suspendWhenHidden: true);
            ui.WindowRoot.AddChild(hidden);
            frame.Invoke(hidden, new object[] { new FrameEventArgs(0) });
            hidden.Visible = false;
            WebViewLifetime.Shutdown();
            Assert.That(web.BrowserActive, Is.False);
            Assert.That(web.IsReady, Is.False);
            frame.Invoke(web, new object[] { new FrameEventArgs(0) });
            Assert.That(web.BrowserActive, Is.False, "Shutdown cannot recreate a browser");
            hidden.Visible = true;
            frame.Invoke(hidden, new object[] { new FrameEventArgs(0) });
            Assert.That(hidden.BrowserActive, Is.False, "An unregistered idle host cannot restart after shutdown");
            Assert.DoesNotThrow(() => web.Orphan());
        });
        await pair.CleanReturnAsync();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task StockModuleRepeatedHideAndDetachDoNotRegisterUnusedReplacement(bool suspendWhenHidden)
    {
        if (WebViewCapabilities.NativeLifecycle) Assert.Ignore("Stock close/recreate regression");
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { InLobby = true });
        await pair.Client.WaitAssertion(() =>
        {
            var ui = pair.Client.ResolveDependency<IUserInterfaceManager>();
            var registry = pair.Client.ResolveDependency<WebViewLifetimeRegistry>();
            var baseline = registry.Active.Count;
            var field = typeof(GameWebView).GetField("_view", Private)!;
            var frame = typeof(GameWebView).GetMethod("FrameUpdate", Private)!;
            using var web = new GameWebView(suspendWhenHidden: suspendWhenHidden);
            ui.WindowRoot.AddChild(web);
            for (var i = 0; i < 20; i++)
            {
                web.Visible = true;
                frame.Invoke(web, new object[] { new FrameEventArgs(0) });
                Assert.That(registry.Active.Count, Is.EqualTo(baseline + 1));
                var view = (WebViewControl)field.GetValue(web)!;
                web.Visible = false;
                Assert.That(field.GetValue(web), Is.Null, "Hidden windows must not allocate a replacement");
                Assert.That(view.Parent, Is.Null);
                Assert.That(registry.Active.Count, Is.EqualTo(baseline));
                web.Visible = true;
                frame.Invoke(web, new object[] { new FrameEventArgs(0) });
                web.Orphan();
                Assert.That(field.GetValue(web), Is.Null);
                Assert.That(registry.Active.Count, Is.EqualTo(baseline));
                ui.WindowRoot.AddChild(web);
            }
            web.Orphan();
        });
        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task SharedIdleTimerClosesDetachedBrowserWithoutOwnerFrames()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { InLobby = true });
        // A pooled client can still have a 30-second wakeup from an earlier lease.
        // Isolate the schedule, keeping the real engine timer, UI queue and browser registration.
        var scheduler = new WebViewLifetimeRegistry();
        var now = WebViewWarmCache.IdleLifetime - TimeSpan.FromMilliseconds(1);
        var clock = new Mock<IGameTiming>();
        clock.SetupGet(timing => timing.RealTime).Returns(() => now);
        WebViewControl retained = null;
        var closes = 0;
        await pair.Client.WaitAssertion(() =>
        {
            var ui = pair.Client.ResolveDependency<IUserInterfaceManager>();
            retained = new WebViewControl { AlwaysActive = true };
            WebViewLifetime.Register(retained, () => { });
            scheduler.Warm.Retain(retained, TimeSpan.Zero, () =>
            {
                WebViewLifetime.Close(retained);
                closes++;
            });
            scheduler.ScheduleWarmClose(clock.Object, ui);
            Assert.That(retained.Parent, Is.Null);
        });
        // The first wakeup is early on the controlled clock. It must rearm without closing.
        await pair.Client.WaitRunTicks(2);
        await pair.Client.WaitAssertion(() =>
        {
            Assert.That(closes, Is.Zero);
            Assert.That(retained.AlwaysActive, Is.True);
            Assert.That(scheduler.Warm.ExpiresAt, Is.EqualTo(WebViewWarmCache.IdleLifetime));
            now = WebViewWarmCache.IdleLifetime;
        });
        await pair.Client.WaitRunTicks(3);
        await pair.Client.WaitAssertion(() =>
        {
            Assert.That(closes, Is.EqualTo(1), "Expiry must not depend on a retained control receiving FrameUpdate");
            Assert.That(retained.AlwaysActive, Is.False);
            var registry = pair.Client.ResolveDependency<WebViewLifetimeRegistry>();
            Assert.That(registry.Active.ContainsKey(retained), Is.False);
            Assert.That(scheduler.Warm.ExpiresAt, Is.Null);
        });
        await pair.CleanReturnAsync();
    }
}
