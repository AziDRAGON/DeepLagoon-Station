using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using Content.Shared._DeepLagoon.CryptoFarm;
using Robust.Client.Graphics;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.CustomControls;
using Robust.Shared.Input;
using Robust.Shared.Localization;
using Robust.Shared.Maths;

namespace Content.Client._DeepLagoon.CryptoFarm;

/// <summary>A self-drawn, frameless terminal. Only the server may accept a repair answer.</summary>
public sealed class CryptoFarmVoidBoardControl : BaseWindow
{
    private const int Count = 6;
    private const float CanvasW = 624, CanvasH = 370;
    private const float Left = 16, Split = 440, Right = 608;
    private const float Header = 38, Top = 74, RowH = 38;
    private const float Bottom = Top + Count * RowH, Footer = Bottom + 38;
    private const float CellW = (Split - Left) / 10;
    private const float PortX = 228;

    private static readonly Color Black = Color.FromHex("#030705");
    private static readonly Color Grid = Color.FromHex("#C7CD4B");
    private static readonly Color Green = Color.FromHex("#55D950");
    private static readonly Color Cyan = Color.FromHex("#55E3E5");
    private static readonly Color DimCyan = Color.FromHex("#388D90");
    private static readonly Color Yellow = Color.FromHex("#E6E95F");
    private static readonly Color Magenta = Color.FromHex("#EF45DD");
    private static readonly Color Red = Color.FromHex("#FF505A");
    private static readonly Color Muted = Color.FromHex("#4C7954");
    private static readonly Color ActiveBg = Color.FromHex("#17091B");
    private static readonly Color DoneBg = Color.FromHex("#071611");
    private static readonly Color HoverBg = Color.FromHex("#342038");
    private static readonly Color Scan = Color.FromHex("#08110B");
    private readonly Stopwatch _total = new();
    private readonly Stopwatch _attempt = new();
    private readonly int[] _accepted = { -1, -1, -1, -1, -1, -1 };
    private readonly List<Vector2> _glyphVertices = new(2048);
    private CryptoFarmRepairState? _state;
    private int _pendingDigit = -1;
    private int _pendingRow = -1;
    private Vector2 _mouse = new(-1, -1);
    private readonly string _title = Loc.GetString("dl-crypto-farm-repair-title").ToUpperInvariant();
    private readonly string _exit = Loc.GetString("dl-crypto-farm-repair-terminal-exit").ToUpperInvariant();
    private readonly string _hint = Loc.GetString("dl-crypto-farm-repair-terminal-hint").ToUpperInvariant();
    private readonly string _retry = Loc.GetString("dl-crypto-farm-repair-terminal-retry").ToUpperInvariant();

    public event Action<Guid, int, int>? AnswerSelected;

    public CryptoFarmVoidBoardControl()
    {
        MinSize = new Vector2(CanvasW, CanvasH);
        SetSize = MinSize;
        Resizable = false;
        MouseFilter = MouseFilterMode.Stop;
    }

    protected override void Opened()
    {
        base.Opened();
        _total.Start();
        _attempt.Start();
    }

    public void ApplyState(CryptoFarmRepairState state)
    {
        if (state.Tasks.Length != Count || state.Step < 0 || state.Step > Count)
            return;

        if (_state == null || _state.Challenge != state.Challenge)
        {
            Array.Fill(_accepted, -1);
            _pendingDigit = _pendingRow = -1;
            _attempt.Restart();
        }
        else
        {
            // Draw a completed route only after the server has advanced the step.
            if (state.Step < _state.Step)
                return;
            if (_pendingRow >= 0 && _pendingRow < Count && state.Step > _pendingRow)
            {
                _accepted[_pendingRow] = _pendingDigit;
                _pendingDigit = _pendingRow = -1;
            }
        }
        _state = state;
    }

    private float LogicalScale => MathF.Max(0.01f, MathF.Min(Size.X / CanvasW, Size.Y / CanvasH));
    private float PixelScale => LogicalScale * UIScale;
    private Vector2 ToBoard(Vector2 local) => local / LogicalScale;
    private static bool In(Vector2 p, float x1, float y1, float x2, float y2)
        => p.X >= x1 && p.X < x2 && p.Y >= y1 && p.Y < y2;
    private static Vector2 DigitCenter(int row, int digit)
        => new(Left + (digit + 0.5f) * CellW, Top + (row + 0.5f) * RowH);

    protected override DragMode GetDragModeFor(Vector2 relativeMousePos)
        => In(ToBoard(relativeMousePos), Left, 0, Split, Header) ? DragMode.Move : DragMode.None;

    protected override void MouseMove(GUIMouseMoveEventArgs args)
    {
        base.MouseMove(args);
        _mouse = ToBoard(args.RelativePosition);
    }

    protected override void MouseExited()
    {
        base.MouseExited();
        _mouse = new Vector2(-1, -1);
    }

    protected override void KeyBindDown(GUIBoundKeyEventArgs args)
    {
        base.KeyBindDown(args);
        if (args.Function != EngineKeyFunctions.UIClick)
            return;
        var p = ToBoard(args.RelativePosition);
        if (In(p, Split, Bottom, Right, Footer))
        {
            args.Handle();
            Close();
            return;
        }
        if (_state is not { } state || state.Step >= Count || _pendingRow >= 0 ||
            !In(p, Left, Top + state.Step * RowH, Split, Top + (state.Step + 1) * RowH))
            return;
        var digit = (int) ((p.X - Left) / CellW);
        if (digit is < 0 or > 9)
            return;
        _pendingRow = state.Step;
        _pendingDigit = digit;
        args.Handle();
        AnswerSelected?.Invoke(state.Challenge, state.Step, digit);
    }

    protected override void Draw(DrawingHandleScreen handle)
    {
        base.Draw(handle);
        var step = _state?.Step ?? 0;
        var failed = _state?.Failed == true;
        Rect(handle, 0, 0, CanvasW, CanvasH, Black);
        // Subtle scanline texture, behind the text, not a shader or a post-processing effect.
        for (var y = 4; y < CanvasH; y += 5)
            Rect(handle, 1, y, CanvasW - 1, y + 0.65f, Scan);

        Text(handle, _title, Left + 2, 15, 2, Green);
        Frame(handle, Split, 6, Right, Header, Green);
        CenterText(handle, Clock(_total.Elapsed), Split, Right, 22, 2, Yellow);
        Frame(handle, Left, Header, Split, Top, Green);
        Frame(handle, Split, Header, Right, Top, Green);
        Frame(handle, PortX - 21, Header, PortX + 21, Top, Green);
        CenterText(handle, "IN", PortX - 21, PortX + 21, 56, 2, Magenta);
        Text(handle, $"SYNC {step:00}/{Count:00}", Left + 8, 49, 2, Yellow);
        CenterText(handle, Clock(_attempt.Elapsed), Split, Right, 56, 2, Magenta);

        // Row backgrounds and borders. There are no engine Button controls on this board.
        for (var row = 0; row < Count; row++)
        {
            var y = Top + row * RowH;
            if (row == step && _state != null)
                Rect(handle, Left, y, Right, y + RowH, ActiveBg);
            else if (row < step)
                Rect(handle, Left, y, Right, y + RowH, DoneBg);
            Frame(handle, Left, y, Right, y + RowH, Grid);
            Rect(handle, Split, y, Split + 1, y + RowH, Grid);
        }

        // The route is drawn under the digits, from the input port through accepted cells.
        var previous = new Vector2(PortX, Top);
        for (var row = 0; row < Math.Min(step, Count); row++)
        {
            var digit = _accepted[row];
            if (digit < 0 || digit > 9)
                break;
            var center = DigitCenter(row, digit);
            RouteLine(handle, previous, center);
            previous = center;
        }

        for (var row = 0; row < Count; row++)
        {
            var y = Top + row * RowH;
            var active = _state != null && row == step;
            for (var digit = 0; digit < 10; digit++)
            {
                var center = DigitCenter(row, digit);
                var selected = row < step && _accepted[row] == digit;
                var pending = row == _pendingRow && digit == _pendingDigit;
                var hover = active && _pendingRow < 0 && In(_mouse,
                    Left + digit * CellW, y, Left + (digit + 1) * CellW, y + RowH);
                if (selected || pending || hover)
                {
                    Rect(handle, center.X - 15, y + 4, center.X + 15, y + RowH - 4, HoverBg);
                    Frame(handle, center.X - 15, y + 4, center.X + 15, y + RowH - 4, Magenta);
                }
                CenterText(handle, digit.ToString(), center.X - 15, center.X + 15, center.Y, 3,
                    selected || pending || hover ? Yellow : row < step ? DimCyan : Cyan);
            }
            var formula = _state == null ? "MOD(|?-?|)" : _state.Tasks[row].Replace(" ", string.Empty);
            CenterText(handle, formula, Split, Right, y + RowH / 2, 2, active ? Yellow : Green);
        }
        if (_state != null && step < Count)
            Frame(handle, Left, Top + step * RowH, Right, Top + (step + 1) * RowH, Magenta, 2);

        Frame(handle, Left, Bottom, Split, Footer, Green);
        Frame(handle, PortX - 21, Bottom, PortX + 21, Footer, Green);
        CenterText(handle, "OUT", PortX - 21, PortX + 21, Bottom + 19, 2, Magenta);
        Text(handle, failed ? "FAULT" : _state == null ? "WAIT" : "READY", Left + 8, Bottom + 12, 2,
            failed ? Red : Green);
        if (In(_mouse, Split, Bottom, Right, Footer))
            Rect(handle, Split, Bottom, Right, Footer, Color.FromHex("#350A0E"));
        Frame(handle, Split, Bottom, Right, Footer, Red, 2);
        CenterText(handle, _exit, Split, Right, Bottom + 19, 2, Red);
        Text(handle, failed ? _retry : _hint, Left, Footer + 9, 2, failed ? Red : Muted);
    }

    private static string Clock(TimeSpan time) => time.ToString(@"hh\:mm\:ss");

    private void Rect(DrawingHandleScreen h, float x1, float y1, float x2, float y2, Color c)
    {
        var s = PixelScale;
        h.DrawRect(new UIBox2(x1 * s, y1 * s, x2 * s, y2 * s), c);
    }

    private void Frame(DrawingHandleScreen h, float x1, float y1, float x2, float y2, Color c, float t = 1)
    {
        Rect(h, x1, y1, x2, y1 + t, c);
        Rect(h, x1, y2 - t, x2, y2, c);
        Rect(h, x1, y1, x1 + t, y2, c);
        Rect(h, x2 - t, y1, x2, y2, c);
    }

    private void RouteLine(DrawingHandleScreen h, Vector2 from, Vector2 to)
    {
        var s = PixelScale;
        var a = from * s;
        var b = to * s;
        var offset = new Vector2(s, 0);
        h.DrawLine(a - offset, b - offset, Color.FromHex("#74316E"));
        h.DrawLine(a + offset, b + offset, Color.FromHex("#74316E"));
        h.DrawLine(a, b, Magenta);
    }

    private void CenterText(DrawingHandleScreen h, string text, float left, float right, float centerY, int pixel, Color color)
    {
        var width = Math.Max(0, text.Length * 6 - 1) * pixel;
        Text(h, text, (left + right - width) / 2, centerY - 3.5f * pixel, pixel, color);
    }

    // Original 5x7 terminal lettering: contiguous lit pixels become triangles, batched per string.
    // No external font or texture dependency; also works with the Russian locale.
    private void Text(DrawingHandleScreen h, string text, float x, float y, int pixel, Color color)
    {
        _glyphVertices.Clear();
        var s = PixelScale;
        foreach (var raw in text)
        {
            var ch = Normalize(raw);
            if (ch != ' ')
            {
                if (!Glyphs.TryGetValue(ch, out var glyph))
                    glyph = Glyphs['?'];
                for (var row = 0; row < 7; row++)
                {
                    var col = 0;
                    while (col < 5)
                    {
                        if ((glyph[row] & (1 << (4 - col))) == 0) { col++; continue; }
                        var start = col++;
                        while (col < 5 && (glyph[row] & (1 << (4 - col))) != 0) col++;
                        var a = new Vector2((x + start * pixel) * s, (y + row * pixel) * s);
                        var b = new Vector2((x + col * pixel) * s, a.Y);
                        var c = new Vector2(b.X, a.Y + pixel * s);
                        var d = new Vector2(a.X, c.Y);
                        _glyphVertices.Add(a); _glyphVertices.Add(b); _glyphVertices.Add(c);
                        _glyphVertices.Add(a); _glyphVertices.Add(c); _glyphVertices.Add(d);
                    }
                }
            }
            x += 6 * pixel;
        }
        if (_glyphVertices.Count > 0)
            h.DrawPrimitives(DrawPrimitiveTopology.TriangleList, _glyphVertices, color);
    }

    private static char Normalize(char ch) => char.ToUpperInvariant(ch) switch
    {
        'А' => 'A', 'В' => 'B', 'С' => 'C', 'Е' or 'Ё' => 'E', 'Н' => 'H',
        'К' => 'K', 'М' => 'M', 'О' => 'O', 'Р' => 'P', 'Т' => 'T', 'Х' => 'X',
        '−' or '–' or '—' => '-',
        var c => c
    };

    private static readonly Dictionary<char, byte[]> Glyphs = new()
    {
        ['0'] = new byte[] {14,17,19,21,25,17,14}, ['1'] = new byte[] {4,12,4,4,4,4,14},
        ['2'] = new byte[] {14,17,1,2,4,8,31}, ['3'] = new byte[] {30,1,1,14,1,1,30},
        ['4'] = new byte[] {2,6,10,18,31,2,2}, ['5'] = new byte[] {31,16,16,30,1,1,30},
        ['6'] = new byte[] {14,16,16,30,17,17,14}, ['7'] = new byte[] {31,1,2,4,8,8,8},
        ['8'] = new byte[] {14,17,17,14,17,17,14}, ['9'] = new byte[] {14,17,17,15,1,1,14},
        ['A'] = new byte[] {14,17,17,31,17,17,17}, ['B'] = new byte[] {30,17,17,30,17,17,30},
        ['C'] = new byte[] {14,17,16,16,16,17,14}, ['D'] = new byte[] {30,17,17,17,17,17,30},
        ['E'] = new byte[] {31,16,16,30,16,16,31}, ['F'] = new byte[] {31,16,16,30,16,16,16},
        ['G'] = new byte[] {14,17,16,23,17,17,14}, ['H'] = new byte[] {17,17,17,31,17,17,17},
        ['I'] = new byte[] {14,4,4,4,4,4,14}, ['J'] = new byte[] {7,2,2,2,2,18,12},
        ['K'] = new byte[] {17,18,20,24,20,18,17}, ['L'] = new byte[] {16,16,16,16,16,16,31},
        ['M'] = new byte[] {17,27,21,21,17,17,17}, ['N'] = new byte[] {17,25,21,19,17,17,17},
        ['O'] = new byte[] {14,17,17,17,17,17,14}, ['P'] = new byte[] {30,17,17,30,16,16,16},
        ['Q'] = new byte[] {14,17,17,17,21,18,13}, ['R'] = new byte[] {30,17,17,30,20,18,17},
        ['S'] = new byte[] {15,16,16,14,1,1,30}, ['T'] = new byte[] {31,4,4,4,4,4,4},
        ['U'] = new byte[] {17,17,17,17,17,17,14}, ['V'] = new byte[] {17,17,17,17,17,10,4},
        ['W'] = new byte[] {17,17,17,21,21,21,10}, ['X'] = new byte[] {17,17,10,4,10,17,17},
        ['Y'] = new byte[] {17,17,10,4,4,4,4}, ['Z'] = new byte[] {31,1,2,4,8,16,31},
        ['Б'] = new byte[] {31,16,16,30,17,17,30}, ['Г'] = new byte[] {31,16,16,16,16,16,16},
        ['Д'] = new byte[] {14,10,10,10,18,31,17}, ['Ж'] = new byte[] {21,21,14,4,14,21,21},
        ['З'] = new byte[] {30,1,1,14,1,1,30}, ['И'] = new byte[] {17,17,19,21,25,17,17},
        ['Й'] = new byte[] {10,4,17,19,21,25,17}, ['Л'] = new byte[] {7,9,9,9,9,17,17},
        ['П'] = new byte[] {31,17,17,17,17,17,17}, ['У'] = new byte[] {17,17,17,15,1,1,14},
        ['Ф'] = new byte[] {4,14,21,21,21,14,4}, ['Ц'] = new byte[] {18,18,18,18,18,31,1},
        ['Ч'] = new byte[] {17,17,17,15,1,1,1}, ['Ш'] = new byte[] {21,21,21,21,21,21,31},
        ['Щ'] = new byte[] {21,21,21,21,21,31,1}, ['Ъ'] = new byte[] {24,8,8,14,9,9,14},
        ['Ы'] = new byte[] {17,17,17,29,21,21,29}, ['Ь'] = new byte[] {16,16,16,30,17,17,30},
        ['Э'] = new byte[] {14,17,1,7,1,17,14}, ['Ю'] = new byte[] {18,21,21,29,21,21,18},
        ['Я'] = new byte[] {15,17,17,15,5,9,17},
        ['+'] = new byte[] {0,4,4,31,4,4,0}, ['-'] = new byte[] {0,0,0,31,0,0,0},
        ['|'] = new byte[] {4,4,4,4,4,4,4}, ['('] = new byte[] {2,4,8,8,8,4,2},
        [')'] = new byte[] {8,4,2,2,2,4,8}, ['/'] = new byte[] {1,2,2,4,8,8,16},
        [':'] = new byte[] {0,4,4,0,4,4,0}, ['.'] = new byte[] {0,0,0,0,0,4,4},
        ['?'] = new byte[] {14,17,1,2,4,0,4}, ['!'] = new byte[] {4,4,4,4,4,0,4},
    };
}
