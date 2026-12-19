using System.Globalization;
using System.Numerics;

namespace Content.Client.UserInterface.Systems.Chat.Controls;

/// <summary>Size in UI units, position as a fraction of the space left after fitting the window.</summary>
internal readonly record struct ChatComposerLayout(Vector2 Anchor, Vector2 Size)
{
    public static readonly Vector2 Minimum = new(320, 180);

    public static ChatComposerLayout Capture(Vector2 position, Vector2 size, Vector2 screen)
    {
        var travel = screen - size;
        var anchor = new Vector2(travel.X > 0 ? position.X / travel.X : 0,
            travel.Y > 0 ? position.Y / travel.Y : 0);
        return new(Vector2.Clamp(anchor, Vector2.Zero, Vector2.One), size);
    }

    public static (Vector2 Position, Vector2 Size) Fit(ChatComposerLayout? saved, Vector2 screen,
        Vector2 chatOrigin, bool emote)
    {
        var preferred = saved?.Size ?? (emote ? new Vector2(840, 460) : new Vector2(440, 210));
        var size = Vector2.Min(screen, Vector2.Max(Minimum, preferred));
        var travel = screen - size;
        if (saved is { } layout)
            return (travel * layout.Anchor, size);

        // Keep the centre clear and leave room for the hotbar. On the split HUD
        // use the playfield side of the divider when there is space.
        var right = chatOrigin.X >= size.X + 24 ? chatOrigin.X : screen.X;
        var position = new Vector2(right - size.X - 12, travel.Y - 100);
        return (Vector2.Clamp(position, Vector2.Zero, travel), size);
    }

    public string Serialize()
    {
        var culture = CultureInfo.InvariantCulture;
        // Use the array overload. The span overload emits IL rejected by the client sandbox.
        return string.Join(" ", new[]
        {
            Anchor.X.ToString(culture), Anchor.Y.ToString(culture),
            Size.X.ToString(culture), Size.Y.ToString(culture)
        });
    }

    public static ChatComposerLayout? Parse(string value)
    {
        if (value.Length > 96)
            return null;
        var parts = value.Split(' ');
        static bool Read(string text, out float number) =>
            float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number) && float.IsFinite(number);
        if (parts.Length != 4 || !Read(parts[0], out var x) || !Read(parts[1], out var y) ||
            !Read(parts[2], out var width) || !Read(parts[3], out var height) ||
            x is < 0 or > 1 || y is < 0 or > 1 || width is <= 0 or > 32768 || height is <= 0 or > 32768)
            return null;
        return new(new Vector2(x, y), new Vector2(width, height));
    }
}
