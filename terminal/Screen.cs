using System.Runtime.InteropServices;
using System.Text;

namespace RawAccel.Terminal;

public enum Style : byte { Normal, Dim, Bright, Inverse, Red, Faint, Green, Yellow }

/// <summary>
/// A character grid drawn into memory and flushed as the minimum set of ANSI
/// writes (only cells that changed since the last frame), so redraws never flicker.
/// </summary>
public sealed class Screen
{
    private struct Cell { public char Ch; public Style St; }

    public int Width { get; private set; }
    public int Height { get; private set; }
    private Cell[] cells = Array.Empty<Cell>();
    private Cell[] shown = Array.Empty<Cell>();
    private readonly bool plain;

    /// <param name="plain">Text only, no ANSI (for --render snapshots).</param>
    public Screen(int width, int height, bool plain = false)
    {
        this.plain = plain;
        Resize(width, height);
    }

    public void Resize(int width, int height)
    {
        Width = Math.Max(width, 1);
        Height = Math.Max(height, 1);
        cells = new Cell[Width * Height];
        shown = new Cell[Width * Height];
        for (int i = 0; i < shown.Length; i++) shown[i].Ch = '\0';   // force a full first draw
        Clear();
    }

    public void Clear()
    {
        for (int i = 0; i < cells.Length; i++) { cells[i].Ch = ' '; cells[i].St = Style.Normal; }
    }

    public void Put(int x, int y, char ch, Style st = Style.Normal)
    {
        if (x < 0 || y < 0 || x >= Width || y >= Height) return;
        cells[y * Width + x] = new Cell { Ch = ch, St = st };
    }

    public char Get(int x, int y) => x < 0 || y < 0 || x >= Width || y >= Height ? ' ' : cells[y * Width + x].Ch;

    public void Text(int x, int y, string s, Style st = Style.Normal, int max = int.MaxValue)
    {
        int n = Math.Min(s.Length, max);
        for (int i = 0; i < n; i++) Put(x + i, y, s[i], st);
    }

    public void Fill(int x, int y, int w, char ch = ' ', Style st = Style.Normal)
    {
        for (int i = 0; i < w; i++) Put(x + i, y, ch, st);
    }

    /// <summary>Thin box with an optional title in the top edge.</summary>
    public void Box(int x, int y, int w, int h, string? title = null, Style st = Style.Dim)
    {
        if (w < 2 || h < 2) return;
        Put(x, y, '┌', st); Put(x + w - 1, y, '┐', st);
        Put(x, y + h - 1, '└', st); Put(x + w - 1, y + h - 1, '┘', st);
        for (int i = 1; i < w - 1; i++) { Put(x + i, y, '─', st); Put(x + i, y + h - 1, '─', st); }
        for (int j = 1; j < h - 1; j++) { Put(x, y + j, '│', st); Put(x + w - 1, y + j, '│', st); }
        if (!string.IsNullOrEmpty(title)) Text(x + 2, y, $" {title} ", Style.Bright, w - 4);
    }

    /// <summary>Plain text of the grid (snapshots / tests).</summary>
    public string Snapshot()
    {
        var sb = new StringBuilder();
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++) sb.Append(cells[y * Width + x].Ch);
            sb.Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>One digit per cell (the Style number), row by row, for coloured snapshots.</summary>
    public string StyleMap()
    {
        var sb = new StringBuilder();
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++) sb.Append((char)('0' + (int)cells[y * Width + x].St));
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private static string Sgr(Style st) => st switch
    {
        Style.Dim => "\x1b[0;38;5;245m",
        Style.Faint => "\x1b[0;38;5;239m",
        Style.Bright => "\x1b[0;1;97m",
        Style.Inverse => "\x1b[0;30;107m",
        Style.Red => "\x1b[0;91m",
        Style.Yellow => "\x1b[0;1;38;2;250;204;21m",
        Style.Green => "\x1b[0;1;38;2;74;222;128m",
        _ => "\x1b[0;37m",
    };

    /// <summary>Writes only the cells that changed since the last flush.</summary>
    public void Flush(TextWriter output)
    {
        if (plain) return;
        var sb = new StringBuilder(4096);
        Style? current = null;
        int lastX = -2, lastY = -2;
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                int i = y * Width + x;
                var c = cells[i];
                if (shown[i].Ch == c.Ch && shown[i].St == c.St) continue;
                if (!(y == lastY && x == lastX + 1)) sb.Append("\x1b[").Append(y + 1).Append(';').Append(x + 1).Append('H');
                if (current != c.St) { sb.Append(Sgr(c.St)); current = c.St; }
                sb.Append(c.Ch);
                shown[i] = c;
                lastX = x; lastY = y;
            }
        }
        if (sb.Length > 0) { output.Write(sb.ToString()); output.Flush(); }
    }

    // ---------------------------------------------------------------- console setup

    private const int STD_OUTPUT_HANDLE = -11, STD_INPUT_HANDLE = -10;
    private const uint ENABLE_VIRTUAL_TERMINAL_PROCESSING = 0x0004, DISABLE_NEWLINE_AUTO_RETURN = 0x0008;
    private const uint ENABLE_QUICK_EDIT_MODE = 0x0040, ENABLE_EXTENDED_FLAGS = 0x0080;
    private const uint ENABLE_WINDOW_INPUT = 0x0008, ENABLE_MOUSE_INPUT = 0x0010;

    [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int n);
    [DllImport("kernel32.dll")] private static extern bool GetConsoleMode(IntPtr h, out uint mode);
    [DllImport("kernel32.dll")] private static extern bool SetConsoleMode(IntPtr h, uint mode);

    private static uint savedOut, savedIn;

    /// <summary>Alternate screen, hidden cursor, VT output, no quick-edit selection.</summary>
    public static void Enter()
    {
        var hOut = GetStdHandle(STD_OUTPUT_HANDLE);
        var hIn = GetStdHandle(STD_INPUT_HANDLE);
        GetConsoleMode(hOut, out savedOut);
        GetConsoleMode(hIn, out savedIn);
        SetConsoleMode(hOut, savedOut | ENABLE_VIRTUAL_TERMINAL_PROCESSING | DISABLE_NEWLINE_AUTO_RETURN);
        // Mouse input on, quick-edit off (otherwise a click starts a text selection).
        SetConsoleMode(hIn, (savedIn | ENABLE_EXTENDED_FLAGS | ENABLE_MOUSE_INPUT | ENABLE_WINDOW_INPUT) & ~ENABLE_QUICK_EDIT_MODE);
        Console.OutputEncoding = Encoding.UTF8;
        Console.Write("\x1b[?1049h\x1b[?25l\x1b[0m\x1b[2J");
    }

    public static void Leave()
    {
        Console.Write("\x1b[0m\x1b[2J\x1b[?25h\x1b[?1049l");
        SetConsoleMode(GetStdHandle(STD_OUTPUT_HANDLE), savedOut);
        SetConsoleMode(GetStdHandle(STD_INPUT_HANDLE), savedIn);
    }
}
