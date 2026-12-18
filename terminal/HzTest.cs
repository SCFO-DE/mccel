using System.Runtime.InteropServices;
using System.Text;

namespace RawAccel.Terminal;

/// <summary>
/// The polling-rate test ("rawaccel --hz"). Windows 11 gives full-rate raw mouse
/// input only to the focused app and caps background listeners at about 125 Hz,
/// and the terminal window belongs to Windows Terminal, not to us. So the test
/// opens its own small window, counts reports only while that window is focused,
/// prints "VID_xxxx&amp;PID_xxxx HZ" per mouse and exits.
/// </summary>
public static class HzTest
{
    private const int MovingMsNeeded = 2500, TimeoutMs = 30000;

    private static readonly Dictionary<IntPtr, Rate> meters = new();

    /// <summary>
    /// Reports per second while moving: reports / time between them, leaving out
    /// pauses over 50 ms. Windows hands reports over in bursts, so short-window
    /// peaks overshoot; the average over the whole test does not.
    /// </summary>
    private sealed class Rate
    {
        private double last = double.NegativeInfinity, movingMs;
        private long reports;

        public void Report(double now)
        {
            double gap = now - last;
            if (gap < 50) { movingMs += gap; reports++; }
            last = now;
        }

        public int Hz => movingMs >= 200 ? (int)Math.Round(reports * 1000.0 / movingMs) : 0;
    }
    private static readonly Dictionary<IntPtr, string> ids = new();
    private static readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
    private static double movingMs, lastReportMs = double.NegativeInfinity;
    private static IntPtr hwnd, font, background;
    private static WndProc? proc;
    private static byte[] buffer = new byte[64];

    /// <summary>Opens the test window, runs until enough movement was measured (or it is closed). Exit code 0.</summary>
    public static int Run()
    {
        proc = WindowProc;
        var instance = GetModuleHandle(null);
        background = CreateSolidBrush(0x000C0B0B);   // #0B0B0C (COLORREF is BGR)
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(proc),
            hInstance = instance,
            hCursor = LoadCursor(IntPtr.Zero, 32512 /* IDC_ARROW */),
            hbrBackground = background,
            lpszClassName = "RawAccelHzTest",
        };
        if (RegisterClassEx(ref wc) == 0) return Fail("RegisterClassEx");

        const int w = 560, h = 300;
        int sx = GetSystemMetrics(0), sy = GetSystemMetrics(1);
        hwnd = CreateWindowEx(0x00000008 /* WS_EX_TOPMOST */, wc.lpszClassName, Brand.Name + " · polling rate test",
            0x00C80000 /* WS_CAPTION | WS_SYSMENU */ | 0x10000000 /* WS_VISIBLE */,
            (sx - w) / 2, (sy - h) / 2, w, h, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        if (hwnd == IntPtr.Zero) return Fail("CreateWindowEx");
        font = CreateFont(-22, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5 /* CLEARTYPE */, 0, "Consolas");
        SetForegroundWindow(hwnd);

        // No INPUTSINK: input only while focused, which is exactly when Windows sends the full rate.
        var dev = new RAWINPUTDEVICE { UsagePage = 0x01, Usage = 0x02, Flags = 0, Target = hwnd };
        if (!RegisterRawInputDevices(new[] { dev }, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>())) return Fail("RegisterRawInputDevices");
        SetTimer(hwnd, 1, 100, IntPtr.Zero);

        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }

        foreach (var (device, meter) in meters)
            if (meter.Hz > 0 && ids.TryGetValue(device, out var id) && id.Length > 0)
                Console.WriteLine($"{id} {meter.Hz}");
        return 0;
    }

    private static int Fail(string call)
    {
        Console.Error.WriteLine($"hz test: {call} failed (Win32 error {Marshal.GetLastWin32Error()})");
        return 1;
    }

    private static bool Focused => GetForegroundWindow() == hwnd;

    private static IntPtr WindowProc(IntPtr h, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case 0x00FF: // WM_INPUT
                if (Focused) Read(lParam);
                break;
            case 0x0113: // WM_TIMER
                InvalidateRect(h, IntPtr.Zero, true);
                bool measured = meters.Values.Any(m => m.Hz > 0);
                if ((measured && movingMs >= MovingMsNeeded) || clock.ElapsedMilliseconds > TimeoutMs) DestroyWindow(h);
                break;
            case 0x000F: // WM_PAINT
                Paint(h);
                return IntPtr.Zero;
            case 0x0002: // WM_DESTROY
                PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return DefWindowProc(h, msg, wParam, lParam);
    }

    private static void Read(IntPtr handle)
    {
        uint header = (uint)Marshal.SizeOf<RAWINPUTHEADER>(), size = 0;
        GetRawInputData(handle, 0x10000003, null, ref size, header);
        if (size == 0) return;
        if (buffer.Length < size) buffer = new byte[size];
        if (GetRawInputData(handle, 0x10000003, buffer, ref size, header) != size) return;
        if (BitConverter.ToUInt32(buffer, 0) != 0) return;                       // RIM_TYPEMOUSE
        if ((BitConverter.ToUInt16(buffer, (int)header) & 1) != 0) return;       // relative movement only
        int dx = BitConverter.ToInt32(buffer, (int)header + 12), dy = BitConverter.ToInt32(buffer, (int)header + 16);
        if (dx == 0 && dy == 0) return;

        double now = clock.Elapsed.TotalMilliseconds;
        if (now - lastReportMs < 50) movingMs += now - lastReportMs;
        lastReportMs = now;

        var device = (IntPtr)BitConverter.ToInt64(buffer, 8);
        if (!ids.ContainsKey(device)) ids[device] = RawMouse.VidPid(RawMouse.DevicePath(device)) ?? "";
        if (!meters.TryGetValue(device, out var meter)) meters[device] = meter = new Rate();
        meter.Report(now);
    }

    private static void Paint(IntPtr h)
    {
        var dc = BeginPaint(h, out var ps);
        GetClientRect(h, out var rc);
        FillRect(dc, ref rc, background);
        SelectObject(dc, font);
        SetBkMode(dc, 1 /* TRANSPARENT */);

        var lines = new List<(string Text, uint Color)>
        {
            ("POLLING RATE TEST", 0x00F0F2F2),
            ("", 0),
        };
        if (!Focused) lines.Add(("1  CLICK THIS WINDOW", 0x002B2BFF));   // #ff2b2b
        else lines.Add(("1  CLICK THIS WINDOW         OK", 0x00ADA9A9));
        lines.Add(("2  MOVE THE MOUSE IN FAST CIRCLES", 0x00F0F2F2));
        lines.Add(("", 0));
        int pct = (int)Math.Min(100, movingMs * 100 / MovingMsNeeded);
        lines.Add(($"   {new string('#', pct / 5).PadRight(20, '.')}  {pct}%", 0x00F0F2F2));
        lines.Add(("", 0));
        foreach (var (device, meter) in meters)
            if (meter.Hz > 0)
                lines.Add(($"   {(ids.TryGetValue(device, out var id) && id.Length > 0 ? id : "MOUSE")}   {PollMeter.Label(meter.Hz)}", 0x00ADA9A9));

        int y = 18;
        foreach (var (text, color) in lines)
        {
            if (text.Length > 0)
            {
                SetTextColor(dc, color);
                TextOut(dc, 24, y, text, text.Length);
            }
            y += 28;
        }
        EndPaint(h, ref ps);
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
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct PAINTSTRUCT
    {
        public IntPtr hdc; public bool fErase; public RECT rcPaint; public bool fRestore, fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] rgbReserved;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(uint ex, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG m, IntPtr h, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG m);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG m);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr SetTimer(IntPtr h, IntPtr id, uint ms, IntPtr proc);
    [DllImport("user32.dll")] private static extern bool InvalidateRect(IntPtr h, IntPtr rect, bool erase);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr inst, int id);
    [DllImport("user32.dll")] private static extern IntPtr BeginPaint(IntPtr h, out PAINTSTRUCT ps);
    [DllImport("user32.dll")] private static extern bool EndPaint(IntPtr h, ref PAINTSTRUCT ps);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern int FillRect(IntPtr dc, ref RECT r, IntPtr brush);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] d, uint n, uint size);
    [DllImport("user32.dll")] private static extern uint GetRawInputData(IntPtr h, uint cmd, byte[]? data, ref uint size, uint header);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateSolidBrush(uint color);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateFont(int h, int w, int esc, int orient, int weight, uint italic, uint underline, uint strike, uint charset, uint outPrec, uint clipPrec, uint quality, uint pitch, string face);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern int SetBkMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(IntPtr dc, uint color);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern bool TextOut(IntPtr dc, int x, int y, string text, int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);

    /// <summary>Parses the test's output lines into VID/PID → Hz.</summary>
    public static Dictionary<string, int> ParseOutput(string output)
    {
        var result = new Dictionary<string, int>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ');
            if (parts.Length == 2 && RawMouse.VidPid(parts[0]) is { } id && int.TryParse(parts[1], out var hz) && hz > 0)
                result[id] = Math.Max(hz, result.GetValueOrDefault(id));
        }
        return result;
    }
}
