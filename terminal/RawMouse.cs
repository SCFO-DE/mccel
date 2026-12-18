using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RawAccel.Terminal;

/// <summary>
/// Reads mouse movement from Windows raw input on a background thread with a
/// hidden message-only window (a console has no window of its own to receive it).
/// Read only: input is never blocked or changed.
/// </summary>
public sealed class RawMouse
{
    public readonly record struct Move(DateTime At, int Dx, int Dy, double Speed);

    private readonly object gate = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private double distance, lastReadMs, lastMoveMs = double.NegativeInfinity;
    private int sumDx, sumDy;

    private long reportCount;
    private readonly Dictionary<IntPtr, string?> moved = new();

    /// <summary>"VID_xxxx&amp;PID_xxxx" of every device that has moved the pointer so far.</summary>
    public IReadOnlyCollection<string> MovedMice()
    {
        lock (gate) return moved.Values.OfType<string>().Distinct().ToList();
    }

    /// <summary>Movement reports received so far.</summary>
    public long ReportCount { get { lock (gate) return reportCount; } }

    /// <summary>"VID_046D&amp;PID_C539" from a hardware id or device path, upper case; null when absent.</summary>
    public static string? VidPid(string text)
    {
        var m = System.Text.RegularExpressions.Regex.Match(text ?? "", @"VID_([0-9A-F]{4})&PID_([0-9A-F]{4})", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success ? $"VID_{m.Groups[1].Value.ToUpperInvariant()}&PID_{m.Groups[2].Value.ToUpperInvariant()}" : null;
    }

    /// <summary>Device path of a raw input device handle (e.g. \\?\HID#VID_046D&amp;PID_C539...).</summary>
    public static string DevicePath(IntPtr device)
    {
        uint chars = 0;
        GetRawInputDeviceInfo(device, 0x20000007 /* RIDI_DEVICENAME */, null, ref chars);
        if (chars == 0) return "";
        var sb = new System.Text.StringBuilder((int)chars + 1);
        GetRawInputDeviceInfo(device, 0x20000007, sb, ref chars);
        return sb.ToString();
    }

    private WndProc? proc;   // kept alive for the native side

    public bool Available { get; private set; }

    public void Start()
    {
        var thread = new Thread(Loop) { IsBackground = true, Name = "raw-input" };
        thread.Start();
    }

    /// <summary>Speed (counts/ms) and summed movement since the last call; null when still.</summary>
    public Move? Read()
    {
        lock (gate)
        {
            double now = clock.Elapsed.TotalMilliseconds;
            double elapsed = Math.Max(now - lastReadMs, 1);
            bool moving = now - lastMoveMs < 120;
            var result = moving && (sumDx != 0 || sumDy != 0)
                ? new Move(DateTime.Now, sumDx, sumDy, distance / elapsed)
                : (Move?)null;
            distance = 0; sumDx = 0; sumDy = 0; lastReadMs = now;
            return result;
        }
    }

    private void Loop()
    {
        proc = WindowProc;
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(proc),
            hInstance = GetModuleHandle(null),
            lpszClassName = "RawAccelTerminalInput",
        };
        if (RegisterClassEx(ref wc) == 0) return;
        var hwnd = CreateWindowEx(0, wc.lpszClassName, "", 0, 0, 0, 0, 0, new IntPtr(-3) /* HWND_MESSAGE */, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        if (hwnd == IntPtr.Zero) return;

        var dev = new RAWINPUTDEVICE { UsagePage = 0x01, Usage = 0x02, Flags = 0x00000100 /* INPUTSINK */, Target = hwnd };
        Available = RegisterRawInputDevices(new[] { dev }, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());

        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
    }

    private byte[] buffer = new byte[64];

    private IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == 0x00FF) // WM_INPUT
        {
            uint header = (uint)Marshal.SizeOf<RAWINPUTHEADER>(), size = 0;
            GetRawInputData(lParam, 0x10000003, null, ref size, header);
            if (size > 0)
            {
                if (buffer.Length < size) buffer = new byte[size];
                if (GetRawInputData(lParam, 0x10000003, buffer, ref size, header) == size
                    && BitConverter.ToUInt32(buffer, 0) == 0
                    && (BitConverter.ToUInt16(buffer, (int)header) & 1) == 0)
                {
                    int dx = BitConverter.ToInt32(buffer, (int)header + 12), dy = BitConverter.ToInt32(buffer, (int)header + 16);
                    if (dx != 0 || dy != 0)
                        lock (gate)
                        {
                            distance += Math.Sqrt((double)dx * dx + (double)dy * dy);
                            sumDx += dx; sumDy += dy;
                            double now = clock.Elapsed.TotalMilliseconds;
                            lastMoveMs = now;
                            reportCount++;
                            var device = (IntPtr)BitConverter.ToInt64(buffer, 8);   // RAWINPUTHEADER.hDevice
                            if (!moved.ContainsKey(device)) moved[device] = VidPid(DevicePath(device));
                        }
                }
            }
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize, style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string? lpszMenuName; public string lpszClassName; public IntPtr hIconSm;
    }
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }
    [StructLayout(LayoutKind.Sequential)] private struct RAWINPUTDEVICE { public ushort UsagePage, Usage; public uint Flags; public IntPtr Target; }
    [StructLayout(LayoutKind.Sequential)] private struct RAWINPUTHEADER { public uint Type, Size; public IntPtr Device, WParam; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(uint ex, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG m, IntPtr h, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG m);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG m);
    [DllImport("user32.dll")] private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] d, uint n, uint size);
    [DllImport("user32.dll")] private static extern uint GetRawInputData(IntPtr h, uint cmd, byte[]? data, ref uint size, uint header);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetRawInputDeviceInfoW")]
    private static extern uint GetRawInputDeviceInfo(IntPtr device, uint command, System.Text.StringBuilder? data, ref uint size);
}
