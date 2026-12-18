using System.Runtime.InteropServices;
using System.Text;

namespace RawAccel.Terminal;

/// <summary>The name on screen, the program names and where settings live.</summary>
public static class Brand
{
    public const string Name = "mccel";
    public const string AppExe = "mccel.exe";
    public const string TrayExe = "mccel-tray.exe";

    /// <summary>The folder used before the rename; read once to carry settings over.</summary>
    private const string OldDataFolder = "Raw Accel NOIZ";

    /// <summary>
    /// %AppData%\mccel (RAWACCEL_DATA_DIR overrides, for tests). On the first start after
    /// the rename the old folder is copied (never moved), so nothing is lost either way.
    /// </summary>
    public static string DataDirectory
    {
        get
        {
            var o = Environment.GetEnvironmentVariable("RAWACCEL_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(o)) { Directory.CreateDirectory(o); return o; }
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var dir = Path.Combine(appData, Name);
            var old = Path.Combine(appData, OldDataFolder);
            if (!Directory.Exists(dir) && Directory.Exists(old))
            {
                try { CopyFolder(old, dir); } catch (Exception) { }
            }
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    internal static void CopyFolder(string from, string to)
    {
        var temp = to + ".copying";
        if (Directory.Exists(temp)) Directory.Delete(temp, true);
        foreach (var d in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(temp, Path.GetRelativePath(from, d)));
        Directory.CreateDirectory(temp);
        foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(from, f);
            if (rel.Equals("update-source.txt", StringComparison.OrdinalIgnoreCase)) continue;   // pointed at old builds
            File.Copy(f, Path.Combine(temp, rel));
        }
        Directory.Move(temp, to);
    }
}

/// <summary>
/// How the window (mccel.exe) and the tray (mccel-tray.exe) know about each
/// other. Shared source: both projects compile this file.
/// </summary>
public static class Instance
{
    /// <summary>RAWACCEL_INSTANCE separates test runs from the real app.</summary>
    public static string Suffix => Environment.GetEnvironmentVariable("RAWACCEL_INSTANCE") ?? "";

    /// <summary>Exists while the window is open.</summary>
    public static string WindowMutex => @"Local\mccelWindow" + Suffix;

    /// <summary>Exists while the tray runs.</summary>
    public static string TrayMutex => @"Local\mccelTray" + Suffix;

    /// <summary>Set by the tray: the window closes itself.</summary>
    public static string StopEvent => @"Local\mccelStop" + Suffix;

    /// <summary>Set by the tray when it ends on purpose; without it the guard cleans up.</summary>
    public static string CleanExitEvent => @"Local\mccelCleanExit" + Suffix;

    /// <summary>Set to make the tray exit without stopping acceleration (updates).</summary>
    public static string TrayExitEvent => @"Local\mccelTrayExit" + Suffix;

    public static bool Exists(string mutex)
    {
        if (!Mutex.TryOpenExisting(mutex, out var m)) return false;
        m.Dispose();
        return true;
    }

    /// <summary>The tray wrote command.txt for the window.</summary>
    public static string CommandEvent => @"Local\mccelCommand" + Suffix;

    /// <summary>Sets an event if somebody is listening.</summary>
    public static void Signal(string name)
    {
        if (!EventWaitHandle.TryOpenExisting(name, out var e)) return;
        e.Set();
        e.Dispose();
    }

    /// <summary>Brings our terminal window to the front (Windows Terminal or the classic console).</summary>
    public static bool FocusWindow()
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            var cls = new StringBuilder(64);
            GetClassName(h, cls, cls.Capacity);
            if (cls.ToString() is not ("CASCADIA_HOSTING_WINDOW_CLASS" or "ConsoleWindowClass")) return true;
            var title = new StringBuilder(128);
            GetWindowText(h, title, title.Capacity);
            if (title.ToString() != Brand.Name) return true;
            found = h;
            return false;
        }, IntPtr.Zero);
        if (found == IntPtr.Zero) return false;
        if (IsIconic(found)) ShowWindow(found, 9 /* SW_RESTORE */);
        return SetForegroundWindow(found);
    }

    /// <summary>
    /// The window that shows this console: Windows Terminal's own window when it hosts us
    /// (the console window is an invisible child it owns), else the classic console.
    /// </summary>
    public static IntPtr OwnWindow()
    {
        var console = GetConsoleWindow();
        return console == IntPtr.Zero ? IntPtr.Zero : GetAncestor(console, 3 /* GA_ROOTOWNER */);
    }

    public static bool OwnWindowMinimized()
    {
        var h = OwnWindow();
        return h != IntPtr.Zero && IsIconic(h);
    }

    /// <summary>Brings the window up without taking the focus from what the user is doing.</summary>
    public static void RestoreOwnWindow() => ShowWindow(OwnWindow(), 4 /* SW_SHOWNOACTIVATE */);

    /// <summary>For the log: which program is in front, and when the user last did something.</summary>
    public static string Surroundings()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out uint pid);
        string name = "?";
        try { using var p = System.Diagnostics.Process.GetProcessById((int)pid); name = p.ProcessName; } catch (Exception) { }
        var info = new LASTINPUTINFO { cbSize = 8 };
        GetLastInputInfo(ref info);
        // The program and window kind only, never a title: this goes into a log file.
        GetCursorPos(out var at);
        var cls = new StringBuilder(64);
        GetClassName(GetAncestor(WindowFromPoint(at), 2 /* GA_ROOT */), cls, cls.Capacity);
        static bool Down(int key) => (GetAsyncKeyState(key) & 0x8001) != 0;   // now, or since the last look
        return $"in front: {name}, last input {unchecked((uint)Environment.TickCount - info.dwTime)} ms ago, pointer {at.X},{at.Y} over {cls}"
            + (Down(0x01) ? ", left button" : "") + (Down(0x5B) || Down(0x5C) ? ", Windows key" : "") + (Down(0x12) ? ", Alt" : "");
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [StructLayout(LayoutKind.Sequential)] private struct LASTINPUTINFO { public uint cbSize, dwTime; }
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO i);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

    private delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc p, IntPtr l);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("kernel32.dll")] private static extern IntPtr GetConsoleWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
}
