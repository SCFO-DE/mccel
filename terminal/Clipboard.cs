using System.Runtime.InteropServices;

namespace RawAccel.Terminal;

/// <summary>Plain-text clipboard through user32 (no WinForms / WPF needed).</summary>
public static class Clipboard
{
    private const uint CF_UNICODETEXT = 13, GMEM_MOVEABLE = 0x0002;

    public static bool SetText(string text)
    {
        if (!Open()) return false;
        try
        {
            EmptyClipboard();
            int bytes = (text.Length + 1) * 2;
            IntPtr mem = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes);
            if (mem == IntPtr.Zero) return false;
            IntPtr ptr = GlobalLock(mem);
            Marshal.Copy(text.ToCharArray(), 0, ptr, text.Length);
            Marshal.WriteInt16(ptr, text.Length * 2, 0);
            GlobalUnlock(mem);
            if (SetClipboardData(CF_UNICODETEXT, mem) == IntPtr.Zero) { GlobalFree(mem); return false; }
            return true;   // the clipboard owns the memory now
        }
        finally { CloseClipboard(); }
    }

    public static string? GetText()
    {
        if (!IsClipboardFormatAvailable(CF_UNICODETEXT) || !Open()) return null;
        try
        {
            IntPtr mem = GetClipboardData(CF_UNICODETEXT);
            if (mem == IntPtr.Zero) return null;
            IntPtr ptr = GlobalLock(mem);
            try { return Marshal.PtrToStringUni(ptr); }
            finally { GlobalUnlock(mem); }
        }
        finally { CloseClipboard(); }
    }

    /// <summary>Another app may hold the clipboard for a moment; retry briefly.</summary>
    private static bool Open()
    {
        for (int i = 0; i < 10; i++)
        {
            if (OpenClipboard(IntPtr.Zero)) return true;
            Thread.Sleep(10);
        }
        return false;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint format, IntPtr mem);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr mem);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr mem);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr mem);
}
