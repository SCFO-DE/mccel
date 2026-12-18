using System.Runtime.InteropServices;

namespace RawAccel.Terminal;

public enum MouseKind { Move, Down, Wheel }

public readonly record struct MouseInput(MouseKind Kind, int X, int Y, bool Left, bool Right, int Wheel, bool DoubleClick);

/// <summary>
/// Reads keyboard and mouse from the console input buffer (ReadConsoleInput), so
/// clicks and the wheel arrive as events next to key presses. Works in Windows
/// Terminal and the classic console once mouse input is enabled (Screen.Enter).
/// </summary>
public static class Input
{
    private const ushort KEY_EVENT = 0x0001, MOUSE_EVENT = 0x0002;
    private const uint MOUSE_MOVED = 0x1, DOUBLE_CLICK = 0x2, MOUSE_WHEELED = 0x4;
    private const uint FROM_LEFT_1ST_BUTTON_PRESSED = 0x1, RIGHTMOST_BUTTON_PRESSED = 0x2;

    private static readonly IntPtr Handle = GetStdHandle(-10);
    private static uint lastButtons;

    /// <summary>Everything waiting in the input buffer, without blocking.</summary>
    public static List<object> Poll()
    {
        var events = new List<object>();
        if (!GetNumberOfConsoleInputEvents(Handle, out uint n) || n == 0) return events;

        var records = new INPUT_RECORD[Math.Min(n, 128)];
        if (!ReadConsoleInput(Handle, records, (uint)records.Length, out uint read)) return events;
        for (int i = 0; i < read; i++) Decode(records[i], events);
        return events;
    }

    /// <summary>Raw 20-byte INPUT_RECORDs, as Windows delivers them (tests).</summary>
    internal static List<object> Decode(ReadOnlySpan<byte> raw)
    {
        var events = new List<object>();
        foreach (var r in MemoryMarshal.Cast<byte, INPUT_RECORD>(raw)) Decode(r, events);
        return events;
    }

    private static void Decode(INPUT_RECORD r, List<object> events)
    {
        if (r.EventType == KEY_EVENT && r.KeyDown != 0)
        {
            bool shift = (r.KeyControl & 0x10) != 0, ctrl = (r.KeyControl & 0x0C) != 0, alt = (r.KeyControl & 0x03) != 0;
            for (int rep = 0; rep < Math.Max((int)r.RepeatCount, 1); rep++)
                events.Add(new ConsoleKeyInfo((char)r.Char, (ConsoleKey)r.VirtualKey, shift, alt, ctrl));
        }
        else if (r.EventType == MOUSE_EVENT)
        {
            bool left = (r.Buttons & FROM_LEFT_1ST_BUTTON_PRESSED) != 0;
            bool right = (r.Buttons & RIGHTMOST_BUTTON_PRESSED) != 0;
            if ((r.MouseFlags & MOUSE_WHEELED) != 0)
            {
                int delta = (short)(r.Buttons >> 16);
                events.Add(new MouseInput(MouseKind.Wheel, r.X, r.Y, false, false, delta > 0 ? 1 : -1, false));
            }
            else if ((r.MouseFlags & MOUSE_MOVED) != 0)
            {
                events.Add(new MouseInput(MouseKind.Move, r.X, r.Y, left, right, 0, false));
            }
            else
            {
                // A press is a button that was up last time; releases are ignored.
                uint pressed = r.Buttons & ~lastButtons;
                bool twice = (r.MouseFlags & DOUBLE_CLICK) != 0;
                if (pressed != 0 || twice)
                    events.Add(new MouseInput(MouseKind.Down, r.X, r.Y,
                        (pressed & FROM_LEFT_1ST_BUTTON_PRESSED) != 0 || (twice && left),
                        (pressed & RIGHTMOST_BUTTON_PRESSED) != 0, 0, twice));
            }
            lastButtons = r.Buttons;
        }
    }

    /// <summary>
    /// INPUT_RECORD with the native offsets. Only plain integers: a bool field here is one
    /// byte in managed memory and shifted every key field by two bytes (1.7.5 to 1.7.16).
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 20)]
    private struct INPUT_RECORD
    {
        [FieldOffset(0)] public ushort EventType;
        // KEY_EVENT_RECORD
        [FieldOffset(4)] public int KeyDown;
        [FieldOffset(8)] public ushort RepeatCount;
        [FieldOffset(10)] public ushort VirtualKey;
        [FieldOffset(12)] public ushort ScanCode;
        [FieldOffset(14)] public ushort Char;
        [FieldOffset(16)] public uint KeyControl;
        // MOUSE_EVENT_RECORD
        [FieldOffset(4)] public short X;
        [FieldOffset(6)] public short Y;
        [FieldOffset(8)] public uint Buttons;
        [FieldOffset(12)] public uint MouseControl;
        [FieldOffset(16)] public uint MouseFlags;
    }

    [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int n);
    [DllImport("kernel32.dll")] private static extern bool GetNumberOfConsoleInputEvents(IntPtr h, out uint n);
    [DllImport("kernel32.dll", EntryPoint = "ReadConsoleInputW")]
    private static extern bool ReadConsoleInput(IntPtr h, [Out] INPUT_RECORD[] buffer, uint length, out uint read);
}
