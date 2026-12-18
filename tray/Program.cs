using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using RawAccel.Terminal;

namespace RawAccel.Tray;

/// <summary>
/// mccel in the notification area. Started by the window or at Windows sign-in.
///   mccel-tray                 starts acceleration (mccel apply), then waits
///   mccel-tray --attached      the window is open and starts it itself
/// "Stop and quit" closes the window, makes the mouse raw and ends. Profiles switch without opening the window.
/// </summary>
internal static class Program
{
    private const uint WM_TRAY = 0x8001, WM_FINISH = 0x8002;
    private const int CmdOpen = 1, CmdQuit = 2, CmdProfile = 100;

    private static IntPtr hwnd;
    private static uint taskbarCreated;
    private static WndProc? proc;
    private static volatile int stopping;
    private static EventWaitHandle stopEvent = null!;
    private static bool running = true, shownOn = true;
    private static string? problem;
    private static IntPtr iconOn, iconOff;
    private static List<string> menuProfiles = new();
    private static volatile int busy;

    [STAThread]
    private static int Main(string[] args)
    {
        // Proof that the icon's question works: 0 off, 1 on, 2 no answer.
        if (args.Contains("--check")) return ReadDriver() switch { false => 0, true => 1, _ => 2 };
        if (args.Length == 2 && args[0] == "--guard" && int.TryParse(args[1], out int trayId)) return Guard(trayId);
        var mutex = new Mutex(true, Instance.TrayMutex, out bool first);
        if (!first) return 0;
        stopEvent = new EventWaitHandle(false, EventResetMode.ManualReset, Instance.StopEvent);
        stopEvent.Reset();
        using var clean = new EventWaitHandle(false, EventResetMode.ManualReset, Instance.CleanExitEvent);
        clean.Reset();
        using var exitEvent = new EventWaitHandle(false, EventResetMode.ManualReset, Instance.TrayExitEvent);
        exitEvent.Reset();

        proc = WindowProc;
        string cls = "mccelTray" + Instance.Suffix;
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(proc),
            hInstance = GetModuleHandle(null),
            lpszClassName = cls,
        };
        if (RegisterClassEx(ref wc) == 0) return 1;
        // A hidden top-level window (not message-only): it must hear "TaskbarCreated".
        hwnd = CreateWindowEx(0, cls, Brand.Name + " tray", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        if (hwnd == IntPtr.Zero) return 1;
        taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        iconOn = LoadIconFile("tray-on.ico");
        iconOff = LoadIconFile("tray-off.ico");
        Log("started" + (args.Contains("--attached") ? " by the window" : ""));
        ShowIcon();

        new Thread(() => { exitEvent.WaitOne(); if (stopping == 1) return; Log("exit without stopping"); PostMessage(hwnd, WM_FINISH, IntPtr.Zero, IntPtr.Zero); }) { IsBackground = true }.Start();
        SetTimer(hwnd, new IntPtr(1), 500, IntPtr.Zero);
        try { Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--guard {Environment.ProcessId}") { UseShellExecute = false, CreateNoWindow = true })?.Dispose(); }
        catch (Exception ex) { Log("guard: " + ex.Message); }
        if (!args.Contains("--attached")) Work(() => Ran(Helper("apply"), "is not running"));

        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
        clean.Set();
        mutex.Dispose();   // a new start may come in while the goodbye is still shown
        if (stopping == 1) Thread.Sleep(3500);
        Icon(2 /* NIM_DELETE */);
        Log("ended");
        return 0;
    }

    private static IntPtr WindowProc(IntPtr h, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == taskbarCreated) { ShowIcon(); return IntPtr.Zero; }
        switch (msg)
        {
            case WM_TRAY:
                uint ev = (uint)lParam & 0xFFFF;
                if (ev is 0x0202 /* left up */) Open();
                else if (ev is 0x0205 /* right up */) Menu();
                return IntPtr.Zero;
            case 0x0111: // WM_COMMAND
                if (((int)wParam & 0xFFFF) == CmdOpen) Open();
                else if (((int)wParam & 0xFFFF) == CmdQuit) StopAndQuit();
                else if (((int)wParam & 0xFFFF) is >= CmdProfile and var id && id - CmdProfile < menuProfiles.Count) Use(menuProfiles[id - CmdProfile]);
                return IntPtr.Zero;
            case 0x0011: // WM_QUERYENDSESSION
                return new IntPtr(1);
            case 0x0016: // WM_ENDSESSION: sign-out or shutdown; no new process can start here
                if (wParam != IntPtr.Zero) Log("sign-out or shutdown: " + (StopDirect() ? "stopped" : "could not stop"));
                return IntPtr.Zero;
            case 0x0113: // WM_TIMER
                AskDriver();
                if (On != shownOn) Icon(1 /* NIM_MODIFY */);
                return IntPtr.Zero;
            case WM_FINISH:
                DestroyWindow(h);
                return IntPtr.Zero;
            case 0x0002: // WM_DESTROY
                PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return DefWindowProc(h, msg, wParam, lParam);
    }

    private static void Open()
    {
        if (Instance.Exists(Instance.WindowMutex)) { Instance.FocusWindow(); return; }
        try { Process.Start(new ProcessStartInfo(AppExe) { UseShellExecute = true, WorkingDirectory = AppContext.BaseDirectory })?.Dispose(); }
        catch (Exception ex) { Notify("could not be opened", ex.Message); }
    }

    /// <summary>
    /// The window first and any switch under way (so nothing is sent after the stop), then
    /// the driver, then the icon. Only says "off" when the driver itself says so.
    /// </summary>
    private static void StopAndQuit()
    {
        if (Interlocked.Exchange(ref stopping, 1) == 1) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            stopEvent.Set();
            var wait = Stopwatch.StartNew();
            while (Instance.Exists(Instance.WindowMutex) && wait.ElapsedMilliseconds < 8000) Thread.Sleep(50);
            if (Instance.Exists(Instance.WindowMutex)) Log("the window did not close in time");
            while (busy == 1 && wait.ElapsedMilliseconds < 15000) Thread.Sleep(50);
            if (busy == 1) Log("a switch did not finish in time");
            var error = Helper("stop");
            driverOn = ReadDriver();
            if (error != null || driverOn == true)
            {
                Log("still on after stop, clearing it directly");
                bool sent = StopDirect();
                driverOn = ReadDriver();
                error = driverOn == false || (driverOn == null && sent) ? null : error ?? "The driver still holds the curve.";
            }
            if (error != null)
            {
                stopEvent.Reset();
                Interlocked.Exchange(ref stopping, 0);
                Notify("could not be stopped", error);
                return;
            }
            running = false;
            Icon(1);
            Notify("is off", "Your mouse is raw now.", info: true);
            PostMessage(hwnd, WM_FINISH, IntPtr.Zero, IntPtr.Zero);
        });
    }

    /// <summary>
    /// A second, tiny process that outlives a crashed or killed tray: the curve must never
    /// stay on without its icon. With the window still open it brings the tray back.
    /// </summary>
    private static int Guard(int trayId)
    {
        using var clean = new EventWaitHandle(false, EventResetMode.ManualReset, Instance.CleanExitEvent);
        Process tray;
        try { tray = Process.GetProcessById(trayId); } catch (ArgumentException) { return 0; }
        using (tray) tray.WaitForExit();
        if (clean.WaitOne(0)) return 0;
        if (Instance.Exists(Instance.TrayMutex)) return 0;   // a new tray is already there
        if (Instance.Exists(Instance.WindowMutex))
        {
            Log("the tray ended unexpectedly, window open: started again");
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--attached") { UseShellExecute = true })?.Dispose();
            return 0;
        }
        Log("the tray ended unexpectedly: " + (StopDirect() ? "stopped, the mouse is raw" : "COULD NOT STOP"));
        return 0;
    }

    /// <summary>Clears the driver without starting another program (about a second).</summary>
    private static bool StopDirect()
    {
        if (Environment.GetEnvironmentVariable("RAWACCEL_NO_DRIVER") == "1")
        {
            if (Environment.GetEnvironmentVariable("RAWACCEL_FAKE_DRIVER") is { Length: > 0 } f) File.WriteAllText(f, "");
            return true;
        }
        const uint Write = 0x88882224;   // common/rawaccel-io-def.h: an empty header clears everything
        using var h = CreateFile(DevicePath, 0, 0, IntPtr.Zero, 3, 0, IntPtr.Zero);
        return !h.IsInvalid && DeviceIoControlWrite(h, Write, new byte[40], 40, IntPtr.Zero, 0, out _, IntPtr.Zero);
    }

    /// <summary>The driver's own answer; only without one, what we did last.</summary>
    private static bool On => driverOn ?? running;
    private static bool? driverOn;
    private static long askedAt;

    private const string DevicePath = @"\\.\rawaccel";

    private static bool warned;

    private static bool? Unknown(string what)
    {
        if (!warned) Log($"the driver can't be asked ({what}, Win32 error {Marshal.GetLastWin32Error()})");
        warned = true;
        return null;
    }

    private static void AskDriver()
    {
        if (Environment.TickCount64 - askedAt < 2000) return;
        askedAt = Environment.TickCount64;
        driverOn = ReadDriver();
    }

    /// <summary>Is anything loaded? Read only (the READ request with room for its header), null when it can't be asked.</summary>
    private static bool? ReadDriver()
    {
        if (Environment.GetEnvironmentVariable("RAWACCEL_NO_DRIVER") == "1")
            return Environment.GetEnvironmentVariable("RAWACCEL_FAKE_DRIVER") is { Length: > 0 } f ? File.Exists(f) && new FileInfo(f).Length > 0 : null;

        const uint Read = 0x88882220;                    // common/rawaccel-io-def.h
        const int BaseSize = 40, ModifierCount = 32;     // rawaccel::io_base
        using var h = CreateFile(DevicePath, 0, 0, IntPtr.Zero, 3 /* OPEN_EXISTING */, 0, IntPtr.Zero);
        if (h.IsInvalid) return Unknown("open");
        var buffer = new byte[BaseSize];
        if (!DeviceIoControl(h, Read, IntPtr.Zero, 0, buffer, BaseSize, out uint got, IntPtr.Zero) || got < BaseSize) return Unknown("read");
        return BitConverter.ToUInt32(buffer, ModifierCount) > 0;
    }

    /// <summary>One driver action at a time, off the message loop.</summary>
    private static void Work(Action work)
    {
        if (Interlocked.Exchange(ref busy, 1) == 1) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { if (stopping == 0) work(); } finally { Interlocked.Exchange(ref busy, 0); }
        });
    }

    private static void Ran(string? error, string failed)
    {
        problem = error;
        running = error == null;
        driverOn = ReadDriver();
        Icon(1);
        if (error != null) Notify(failed, error);
    }

    /// <summary>The open window switches itself (it holds the settings); otherwise the helper does.</summary>
    private static void Use(string profile) => Work(() =>
    {
        if (Instance.Exists(Instance.WindowMutex))
        {
            File.WriteAllText(Path.Combine(DataDirectory, "command.txt"), "use " + profile);
            Instance.Signal(Instance.CommandEvent);
            return;
        }
        var error = Helper("use", profile);
        if (error != null) Notify("could not switch", error);   // the old profile keeps running
        driverOn = ReadDriver();
        Icon(1);
    });

    /// <summary>Saved profiles and the one in use; empty when device groups have their own.</summary>
    private static (List<string> Names, string? Current) Profiles()
    {
        try
        {
            using var map = JsonDocument.Parse(File.ReadAllText(Path.Combine(DataDirectory, "mappings.json")));
            int active = map.RootElement.TryGetProperty("ActiveMappingIndex", out var i) ? i.GetInt32() : 0;
            var groups = map.RootElement.GetProperty("Mappings")[active].GetProperty("GroupsToProfiles").EnumerateObject().ToList();
            if (groups.Count != 1) return (new(), null);
            var names = new List<string>();
            foreach (var file in Directory.EnumerateFiles(Path.Combine(DataDirectory, "profiles"), "*.json"))
            {
                using var p = JsonDocument.Parse(File.ReadAllText(file));
                if (p.RootElement.GetProperty("Name").GetString() is { } n) names.Add(n);
            }
            names.Sort(StringComparer.CurrentCultureIgnoreCase);
            return (names, groups[0].Value.GetString());
        }
        catch (Exception) { return (new(), null); }
    }

    private static string AppExe => Path.Combine(AppContext.BaseDirectory, Brand.AppExe);

    /// <summary>Runs "mccel COMMAND" without a window; null when it worked, else the reason.</summary>
    private static string? Helper(params string[] command)
    {
        try
        {
            var start = new ProcessStartInfo(AppExe)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
            };
            foreach (var part in command) start.ArgumentList.Add(part);
            using var p = Process.Start(start)!;
            var output = p.StandardOutput.ReadToEndAsync();
            string error = p.StandardError.ReadToEnd().Trim();
            p.WaitForExit();
            Log($"{string.Join(' ', command)}: exit {p.ExitCode} {output.Result.Trim().ReplaceLineEndings(" ")} {error}".TrimEnd());
            return p.ExitCode == 0 ? null : error.Length > 0 ? error : $"exit code {p.ExitCode}";
        }
        catch (Exception ex)
        {
            Log($"{string.Join(' ', command)}: {ex.Message}");
            return ex.Message;
        }
    }

    private static string DataDirectory => Brand.DataDirectory;

    private static void Log(string line)
    {
        try
        {
            var dir = Path.Combine(DataDirectory, "logs");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "tray.log");
            if (File.Exists(file) && new FileInfo(file).Length > 200_000) File.Delete(file);
            File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {line}{Environment.NewLine}");
        }
        catch (Exception) { }
    }

    // ------------------------------------------------------------------ icon and menu

    private static void Menu()
    {
        var menu = CreatePopupMenu();
        AppendMenu(menu, 0, CmdOpen, "Open " + Brand.Name);
        var (names, current) = Profiles();
        menuProfiles = names;
        if (names.Count > 1)
        {
            AppendMenu(menu, 0x800, 0, null);
            for (int i = 0; i < names.Count; i++)
                AppendMenu(menu, names[i] == current ? 0x8u /* checked */ : 0u, (nuint)(CmdProfile + i), names[i].Replace("&", "&&"));
        }
        AppendMenu(menu, 0x800 /* separator */, 0, null);
        AppendMenu(menu, 0, CmdQuit, "Stop and quit");
        SetMenuDefaultItem(menu, CmdOpen, 0);
        GetCursorPos(out var at);
        SetForegroundWindow(hwnd);   // so the menu closes on a click elsewhere
        TrackPopupMenu(menu, 0x0002 /* right button */, at.X, at.Y, 0, hwnd, IntPtr.Zero);
        PostMessage(hwnd, 0, IntPtr.Zero, IntPtr.Zero);
        DestroyMenu(menu);
    }

    private static void ShowIcon() => Icon(0 /* NIM_ADD */);

    /// <param name="title">Follows the name, e.g. "is off".</param>
    private static void Notify(string title, string text, bool info = false)
    {
        title = $"{Brand.Name} {title}";
        Log($"notify: {title}: {text}");
        var d = Data();
        d.uFlags = 0x10 | 0x4;   // NIF_INFO | NIF_TIP
        d.szInfoTitle = title.Length > 60 ? title[..60] : title;
        d.szInfo = text.Length > 250 ? text[..250] : text;
        d.dwInfoFlags = info ? 1u : 3u;
        Shell_NotifyIcon(1, ref d);
    }

    private static void Icon(uint action)
    {
        if (shownOn != On) Log(On ? "on" : "off");
        shownOn = On;
        var d = Data();
        Shell_NotifyIcon(action, ref d);
    }

    private static NOTIFYICONDATA Data() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = hwnd,
        uID = 1,
        uFlags = 0x1 | 0x2 | 0x4,   // message, icon, tip
        uCallbackMessage = WM_TRAY,
        hIcon = On ? iconOn : iconOff,
        szTip = Brand.Name + (On ? ": running" : problem != null ? ": NOT running" : ": off, mouse is raw"),
        szInfo = "",
        szInfoTitle = "",
    };

    private static IntPtr LoadIconFile(string name)
    {
        var icon = LoadImage(IntPtr.Zero, Path.Combine(AppContext.BaseDirectory, name), 1 /* IMAGE_ICON */,
            GetSystemMetrics(49), GetSystemMetrics(50), 0x10 /* LR_LOADFROMFILE */);
        return icon != IntPtr.Zero ? icon : LoadIcon(GetModuleHandle(null), new IntPtr(32512));
    }

    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize; public IntPtr hWnd; public uint uID, uFlags, uCallbackMessage; public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags; public Guid guidItem; public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize, style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground; public string? lpszMenuName; public string lpszClassName; public IntPtr hIconSm;
    }
    [StructLayout(LayoutKind.Sequential)] private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIcon(uint action, ref NOTIFYICONDATA data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(uint ex, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG m, IntPtr h, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG m);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr DispatchMessage(ref MSG m);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr m);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(IntPtr m, uint flags, nuint id, string? text);
    [DllImport("user32.dll")] private static extern bool SetMenuDefaultItem(IntPtr m, uint item, uint byPos);
    [DllImport("user32.dll")] private static extern bool TrackPopupMenu(IntPtr m, uint flags, int x, int y, int r, IntPtr h, IntPtr rect);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern IntPtr LoadIcon(IntPtr inst, IntPtr id);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadImage(IntPtr inst, string name, uint type, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "DeviceIoControl")] private static extern bool DeviceIoControlWrite(Microsoft.Win32.SafeHandles.SafeFileHandle h, uint code, byte[] input, uint inputSize, IntPtr output, uint outputSize, out uint returned, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle h, uint code, IntPtr input, uint inputSize, byte[] output, uint outputSize, out uint returned, IntPtr overlapped);
    [DllImport("user32.dll")] private static extern IntPtr SetTimer(IntPtr h, IntPtr id, uint ms, IntPtr proc);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
}
