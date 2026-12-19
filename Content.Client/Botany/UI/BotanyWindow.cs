using System.Numerics;
using Content.Client.UserInterface.Controls;
using Robust.Client.UserInterface.Controls;

namespace Content.Client.Botany.UI;

/// <summary>Shared frame and screen fitting for the tray and plant analyzer.</summary>
public abstract class BotanyWindow : FancyWindow
{
    private static readonly Vector2 DefaultMinSize = new(200, 150);
    private Vector2 _requestedSize;
    private Vector2 _lastFittedSize;
    private ScrollContainer _scroll = default!;
    private BoxContainer _columns = default!;

    internal static string Capitalize(string text) =>
        string.IsNullOrEmpty(text) ? text : string.Concat(char.ToUpper(text[0]).ToString(), text.Substring(1));

    protected void InitializeLayout(ScrollContainer scroll, BoxContainer columns, Vector2 size)
    {
        _scroll = scroll;
        _columns = columns;
        _requestedSize = size;
        HeadingBackground.SetOnlyStyleClass("AnalyzerHeader");
        HeadingBackground.AddChild(new AnalyzerEmblem { MouseFilter = MouseFilterMode.Ignore });
        WindowTitle.SetOnlyStyleClass("AnalyzerTitle");
        WindowTitle.Margin = new Thickness(28, 0, 0, 2);
        WindowTitle.ClipText = true;
        CloseButton.AddStyleClass("AnalyzerClose");
        ContentsContainer.Margin = new Thickness(0);

        SetSize = _lastFittedSize = _requestedSize;
        FitToScreen();
    }

    protected override void EnteredTree()
    {
        base.EnteredTree();
        UserInterfaceManager.WindowRoot.OnResized += FitToScreen;
    }

    protected override void ExitedTree()
    {
        UserInterfaceManager.WindowRoot.OnResized -= FitToScreen;
        base.ExitedTree();
    }

    protected override Vector2 MeasureOverride(Vector2 availableSize)
    {
        // Allow both columns to keep their minimum width in a narrow viewport.
        var width = MathF.Min(availableSize.X, SetWidth);
        var horizontalScroll = width < _columns.MinWidth + _scroll.Margin.SumHorizontal + 16;
        if (_scroll.HScrollEnabled != horizontalScroll)
            _scroll.HScrollEnabled = horizontalScroll;

        return base.MeasureOverride(availableSize);
    }

    private void FitToScreen()
    {
        var viewport = UserInterfaceManager.WindowRoot.Size;
        if (viewport.X <= 0 || viewport.Y <= 0)
            return;

        if (SetSize != _lastFittedSize)
            _requestedSize = SetSize;

        MinSize = Vector2.Min(DefaultMinSize, viewport);
        MaxSize = viewport;
        SetSize = _lastFittedSize = Vector2.Clamp(_requestedSize, MinSize, MaxSize);

        if (Parent != null)
        {
            var position = Vector2.Clamp(Position, Vector2.Zero, viewport - SetSize);
            LayoutContainer.SetPosition(this, position);
        }
    }
}
