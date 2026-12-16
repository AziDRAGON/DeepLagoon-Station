using System.Numerics;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;

namespace Content.Client.Botany.UI;

/// <summary>Extends the heading rule only into space left by the localized text.</summary>
public sealed class AnalyzerHeading : Label
{
    private static readonly Color Rule = Color.FromHex("#2C454F");

    protected override void Draw(DrawingHandleScreen handle)
    {
        base.Draw(handle);
        var start = DesiredPixelSize.X + 9 * UIScale;
        var y = PixelHeight / 2;
        if (start < PixelWidth)
            handle.DrawLine(new Vector2(start, y), new Vector2(PixelWidth, y), Rule);
    }
}

/// <summary>Draws the reticle behind the normal, live SpriteView.</summary>
public sealed class AnalyzerPreview : Control
{
    private static readonly Color Grid = Color.FromHex("#1D343B");
    private static readonly Color Bracket = Color.FromHex("#648C8B");

    protected override void Draw(DrawingHandleScreen handle)
    {
        base.Draw(handle);
        var step = Math.Max(1, (int) MathF.Round(14 * UIScale));
        for (var x = PixelWidth / 2 % step; x < PixelWidth; x += step)
            handle.DrawLine(new Vector2(x, 0), new Vector2(x, PixelHeight), Grid);
        for (var y = PixelHeight / 2 % step; y < PixelHeight; y += step)
            handle.DrawLine(new Vector2(0, y), new Vector2(PixelWidth, y), Grid);

        var offset = MathF.Min(39 * UIScale, PixelWidth / 2f);
        var left = PixelWidth / 2f - offset;
        var right = PixelWidth / 2f + offset;
        var bottom = PixelHeight - 1;
        var length = 8 * UIScale;
        DrawCorner(left, 0, length, length);
        DrawCorner(right, 0, -length, length);
        DrawCorner(left, bottom, length, -length);
        DrawCorner(right, bottom, -length, -length);

        void DrawCorner(float x, float y, float dx, float dy)
        {
            var corner = new Vector2(x, y);
            handle.DrawLine(corner, new Vector2(x + dx, y), Bracket);
            handle.DrawLine(corner, new Vector2(x, y + dy), Bracket);
        }
    }
}
