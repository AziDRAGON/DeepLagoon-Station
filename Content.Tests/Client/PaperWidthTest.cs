using System;
using System.Linq;
using System.Numerics;
using System.Text;
using Content.Client.Paper.UI;
using Content.Shared.Paper;
using NUnit.Framework;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.IoC;
using Robust.Shared.Maths;
using Robust.Shared.Utility;
using Robust.UnitTesting;
using static Robust.Client.UserInterface.StylesheetHelpers;

namespace Content.Tests.Client;

[TestFixture]
public sealed class PaperWidthTest : RobustUnitTest
{
    public override UnitTestProject Project => UnitTestProject.Client;

    protected override void OverrideIoC()
    {
        base.OverrideIoC();
        var proxy = new Robust.Client.UserInterface.XAML.Proxy.XamlProxyManagerStub();
        IoCManager.Instance!.RegisterInstance(proxy.GetType().GetInterfaces()[0], proxy, overwrite: true);
    }

    [OneTimeSetUp]
    public void InitializeUi() => IoCManager.Resolve<IUserInterfaceManager>().InitializeTesting();

    [TestCase("[color=#CE3412]██[/color][color=#412316]▀▀▀[/color] ▄▄█", true)]
    [TestCase("■■■■■■■■", true)]
    [TestCase("■■■■\r\n■■■■", false)]
    [TestCase("[color=red]Обычное письмо[/color] со знаком ■", false)]
    public void DetectVisiblePixels(string source, bool art)
    {
        var message = new FormattedMessage();
        message.AddMarkupPermissive(source);
        Assert.That(PaperWindow.IsBlockArt(message), Is.EqualTo(art));
    }

    [Test]
    public void ColoredRowsSurviveResizeAndReturnToProse()
    {
        using var window = new PaperWindow();
        var scroll = window.FindControl<ScrollContainer>("ScrollingContents");
        var text = window.FindControl<RichTextLabel>("WrittenTextLabel");
        var choice = window.FindControl<CheckBox>("KeepLines");
        window.Stylesheet = new Stylesheet(new StyleRule[]
        {
            Element<RichTextLabel>().Prop("font", new LayoutFont()),
            Element<Label>().Prop("font", new LayoutFont()),
        });
        window.ForceRunStyleUpdate();
        var row = string.Concat(Enumerable.Repeat("[color=#ab3421]█[/color]", 35));
        var sheet = new PaperComponent { Content = row + "\n" + row, Mode = PaperComponent.PaperAction.Read };
        window.Populate(sheet);
        void Layout(int width)
        {
            window.SetSize = new Vector2(width, 420);
            window.Measure(window.SetSize);
            window.Arrange(UIBox2.FromDimensions(Vector2.Zero, window.SetSize));
        }

        Layout(510);
        Assert.That(choice.Pressed && scroll.HScrollEnabled, Is.True);
        Assert.That(text.Width, Is.GreaterThanOrEqualTo(35 * 22));
        var height = text.Height;
        Assert.That(height, Is.EqualTo(22 + 20), "The second row must start exactly one block below the first.");
        scroll.HScroll = 120;
        Layout(510);
        Assert.That(scroll.GetScrollValue().X, Is.GreaterThan(0));
        Layout(960);
        Assert.That(text.Height, Is.EqualTo(height));
        Assert.That(scroll.GetScrollValue().X, Is.Zero);

        sheet.Content = new string('я', 180);
        window.Populate(sheet);
        Layout(960);
        Assert.That(scroll.HScrollEnabled, Is.False);
        Assert.That(text.LineHeightScale, Is.EqualTo(1f));
        Assert.That(text.Width, Is.GreaterThan(600));
        var wideHeight = text.Height;
        Layout(510);
        Assert.That(text.Height, Is.GreaterThan(wideHeight));
    }

    [Test]
    public void WideEditorKeepsUnsentTextAndRestoresWrappingOnRead()
    {
        using var window = new PaperWindow();
        window.Stylesheet = new Stylesheet(new StyleRule[]
        {
            Element<RichTextLabel>().Prop("font", new LayoutFont()),
            Element<Label>().Prop("font", new LayoutFont()),
            Element<TextEdit>().Prop("font", new LayoutFont()),
        });
        window.ForceRunStyleUpdate();
        var sheet = new PaperComponent { Content = "Бланк НТ", Mode = PaperComponent.PaperAction.Write };
        window.Populate(sheet);
        var draft = "Иванов\n" + new string('█', 35);
        window.Input.InsertAtCursor(draft);
        var text = Rope.Collapse(window.Input.TextRope);
        Assert.That(text, Does.Contain(draft));
        foreach (var width in new[] { 510, 960, 510 })
        {
            window.SetSize = new Vector2(width, 660);
            window.Measure(window.SetSize);
            window.Arrange(UIBox2.FromDimensions(Vector2.Zero, window.SetSize));
            if (width == 960)
                Assert.That(window.Input.Width, Is.GreaterThan(600));

            window.Populate(sheet);
            Assert.That(Rope.Collapse(window.Input.TextRope), Is.EqualTo(text));
        }

        sheet.Mode = PaperComponent.PaperAction.Read;
        window.Populate(sheet);
        Assert.That(window.FindControl<ScrollContainer>("ScrollingContents").HScrollEnabled, Is.False);
    }

    [TestCase(1100)]
    [TestCase(640)]
    public void FirstReadFitsTheArtWithoutGrowingPastTheScreen(int width)
    {
        using var root = new LayoutContainer();
        root.Arrange(UIBox2.FromDimensions(Vector2.Zero, new Vector2(width, 800)));
        var window = new PaperWindow();
        root.AddChild(window);
        window.Stylesheet = new Stylesheet(new StyleRule[]
        {
            Element<RichTextLabel>().Prop("font", new LayoutFont()),
            Element<Label>().Prop("font", new LayoutFont()),
        });
        window.ForceRunStyleUpdate();
        var sheet = new PaperComponent { Content = new string('█', 35) };
        window.Populate(sheet);
        Assert.That(window.SetWidth, Is.InRange(MathF.Min(width, 770), (float) width));
        window.SetWidth = 520;
        window.Populate(sheet);
        Assert.That(window.SetWidth, Is.EqualTo(520));
        sheet.Mode = PaperComponent.PaperAction.Write;
        window.Populate(sheet);
        Assert.That(window.FindControl<ScrollContainer>("ScrollingContents").HScrollEnabled, Is.False);
        Assert.That(window.FindControl<CheckBox>("KeepLines").Visible, Is.False);
        Assert.That(Rope.Collapse(window.Input.TextRope), Is.EqualTo(sheet.Content));
    }

    [Test]
    public void FixedWidthMediaKeepTheirOwnLimits()
    {
        using var window = new PaperWindow();
        window.InitVisuals(default, new PaperVisualsComponent { MaxWritableArea = new Vector2(240, 160) });
        window.Populate(new PaperComponent { Content = new string('█', 35) });
        var scroll = window.FindControl<ScrollContainer>("ScrollingContents");
        Assert.That(scroll.HScrollEnabled, Is.False);
        Assert.That(scroll.MaxWidth, Is.EqualTo(240));
        Assert.That(window.FindControl<CheckBox>("KeepLines").Visible, Is.False);
    }



    private sealed class LayoutFont : Font
    {
        public override int GetAscent(float scale) => (int) (18 * scale);
        public override int GetHeight(float scale) => (int) (22 * scale);
        public override int GetDescent(float scale) => (int) (4 * scale);
        public override int GetLineHeight(float scale) => (int) (22 * scale);
        public override CharMetrics? GetCharMetrics(Rune rune, float scale, bool fallback = true) =>
            new(0, (int) (18 * scale), (int) (22 * scale), (int) (22 * scale), (int) ((rune.Value == '█' ? 20 : 22) * scale));
        public override float DrawChar(DrawingHandleBase handle, Rune rune, Vector2 baseline, float scale, Color color, bool fallback = true) => 22 * scale;
        public override float DrawCharOutline(DrawingHandleBase handle, Rune rune, Vector2 baseline, float scale, TextOutline outline, bool fallback = true) => 22 * scale;
    }
}
