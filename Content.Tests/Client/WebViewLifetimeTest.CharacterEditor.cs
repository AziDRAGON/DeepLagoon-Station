using System.Reflection;
using Content.Client._DeepLagoon.WebUI;
using Content.Client.Lobby.UI;
using NUnit.Framework;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.IoC;
using Robust.Shared.Maths;

namespace Content.Tests.Client;

public sealed partial class WebViewLifetimeTest
{
    [Test]
    public void RetryAfterCreationFailureAttachesOneBrowser()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var ui = IoCManager.Resolve<IUserInterfaceManager>();
        var panel = ReadyPanel();
        var web = panel.Web;
        web.Visible = true;
        // State left by a failed CreateView before the first document existed.
        typeof(GameWebView).GetField("_ready", flags)!.SetValue(web, false);
        typeof(GameWebView).GetField("_healthFailed", flags)!.SetValue(web, true);
        var before = _browsers.Count;
        ui.WindowRoot.AddChild(panel);
        try
        {
            web.AttachVisibleDocument();
            Assert.That(_browsers.Count, Is.EqualTo(before), "Wait for an explicit retry");
            _configureBrowser = proxy => proxy.StartNative = () => throw new System.InvalidOperationException();
            try
            {
                web.Reload();
            }
            finally
            {
                _configureBrowser = null;
            }
            Assert.That(web.BrowserActive, Is.False);
            Assert.That(_browsers[before].Closes, Is.EqualTo(1));
            web.Reload();
            DrainDeferred(ui);
            Assert.That(web.BrowserActive, Is.True);
            web.Reload();
            Assert.That(_browsers.Count, Is.EqualTo(before + 2));
            Assert.That(_browsers[^1].Starts, Is.EqualTo(1));
        }
        finally
        {
            panel.Orphan();
            DrainDeferred(ui);
        }
    }

    [Test]
    public void HealthyEditorReusesOnlyItsDocumentUntilLeaseEnds()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var ui = IoCManager.Resolve<IUserInterfaceManager>();
        var registry = IoCManager.Resolve<WebViewLifetimeRegistry>();
        var panel = ReadyPanel();
        var web = panel.Web;
        web.ReuseEditorDocument = true;
        web.Visible = true;
        var before = _browsers.Count;
        var actions = 0;
        var resumes = 0;
        web.Message += (type, _) => { if (type == "act/stale") actions++; };
        web.Resumed += () => resumes++;
        void Frame()
        {
            typeof(GameWebView).GetMethod("FrameUpdate", flags)!.Invoke(web,
                new object[] { new Robust.Shared.Timing.FrameEventArgs(0.016f) });
            DrainDeferred(ui);
        }
        void Send(string message) => typeof(GameWebView).GetMethod("TryEnqueue", flags)!.Invoke(web, new object[] { message });
        try
        {
            for (var index = 0; index < 3; index++)
            {
                web.AttachVisibleDocument();
                Assert.That(_browsers.Count, Is.EqualTo(before + (index == 0 ? 0 : 1)), "Hidden windows cannot create a browser");
                ui.WindowRoot.AddChild(panel);
                web.AttachVisibleDocument();
                Assert.That(_browsers.Count, Is.EqualTo(before + 1), "Begin loading before the first profile update");
                Frame();
                Assert.That(_browsers.Count, Is.EqualTo(before + 1));
                Assert.That(_browsers[^1].Starts, Is.EqualTo(1));
                Assert.That(resumes, Is.EqualTo(index));
                Assert.That(actions, Is.Zero);
                Assert.That(web.AwaitingPresentation, Is.True);
                Send("health/presented&{\"presentation\":" + web.Presentation + "}");
                Frame();
                Assert.That(web.AwaitingPresentation, Is.False);
                Send("act/stale&{}");
                panel.Visible = false;
                panel.Orphan();
                Send("act/stale&{}");
                Assert.That(_browsers[^1].Open, Is.True);
                Assert.That(registry.Warm.ExpiresAt, Is.Not.Null);
                panel.Visible = true;
            }

            // A second close may arrive before FrameUpdate consumes the resume.
            ui.WindowRoot.AddChild(panel);
            panel.Orphan();
            Assert.That(registry.Warm.ExpiresAt, Is.Not.Null);
            registry.Warm.Expire(registry.Warm.ExpiresAt.Value);
            Assert.That(_browsers[^1].Closes, Is.EqualTo(1));
            Assert.That(web.IsReady, Is.False);
        }
        finally
        {
            panel.Orphan();
            registry.Warm.Clear();
            DrainDeferred(ui);
        }
    }

    [Test]
    public void ReopenedEditorWaitsForItsOwnPaintBeforeRevealingTheSprite()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var ui = IoCManager.Resolve<IUserInterfaceManager>();
        var panel = ReadyPanel();
        panel.Web.Visible = true;
        var sprite = new SpriteView();
        var host = new TguiEditorHost(new TabContainer(), panel, sprite, null!);
        var window = new CharacterEditorWindow(host);
        var cover = window.GetChild(window.ChildCount - 1);
        Assert.That(cover, Is.InstanceOf<PanelContainer>());
        void Paint(int id)
        {
            typeof(GameWebView).GetMethod("TryEnqueue", flags)!.Invoke(panel.Web,
                new object[] { "health/presented&{\"presentation\":" + id + "}" });
            typeof(GameWebView).GetMethod("DispatchIncoming", flags)!.Invoke(panel.Web, null);
        }

        for (var i = 0; i < 2; i++)
        {
            ui.WindowRoot.AddChild(window);
            try
            {
                typeof(GameWebView).GetField("_ready", flags)!.SetValue(panel.Web, true);
                Assert.That(host.Modulate, Is.EqualTo(Color.Transparent));
                Assert.That(sprite.Visible, Is.False, "Discard bounds from the previous document");
                var size = new System.Numerics.Vector2(800, 600);
                host.SetPreviewBounds(new System.Numerics.Vector2(100, 100),
                    new System.Numerics.Vector2(200, 300), false, default, null);
                window.Measure(size);
                window.Arrange(UIBox2.FromDimensions(default, size));
                Assert.That(cover.Visible, Is.True);
                Assert.That(cover.Size, Is.EqualTo(host.Size));
                Assert.That(sprite.Visible, Is.True, "Prepare the doll while the editor is still covered");
                Assert.That(host.Modulate, Is.EqualTo(Color.Transparent));
                Paint(panel.Web.Presentation - 1);
                Assert.That(host.Modulate, Is.EqualTo(Color.Transparent), "Previous document must not reveal a new session");
                Paint(panel.Web.Presentation);
                Assert.That(host.Modulate, Is.EqualTo(Color.White));
                Assert.That(cover.Visible, Is.False);
                Assert.That(sprite.Visible, Is.True, "First visible frame must already include the preview");
            }
            finally
            {
                window.Orphan();
            }
        }

        ui.WindowRoot.AddChild(window);
        window.Orphan();
        Assert.That(host.Modulate, Is.EqualTo(Color.White), "Closing before paint must also release the cover");
    }
}
