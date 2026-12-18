using System.Text;
using Microsoft.Win32;

namespace RawAccel.Terminal;

/// <summary>
/// "Start with Windows": a Run entry that starts mccel-tray.exe at sign-in. It sends
/// the saved settings to the driver (which forgets them at shutdown) and stays in the tray.
/// </summary>
public static class SignIn
{
    private const string RunValue = Brand.Name;

    /// <summary>The entry's name before the rename; removed whenever the setting is written.</summary>
    private const string OldRunValue = "Raw Accel NOIZ";

    /// <summary>The Run key (RAWACCEL_RUN_KEY overrides it, so tests never touch the real one).</summary>
    private static string RunKey =>
        Environment.GetEnvironmentVariable("RAWACCEL_RUN_KEY") is { Length: > 0 } k ? k : @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>The command Windows runs at sign-in, or null when off.</summary>
    public static string? Command
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunValue) as string;
        }
    }

    public static bool Enabled
    {
        get => Command != null;
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (value) key.SetValue(RunValue, $"\"{TrayExe}\"");
            else key.DeleteValue(RunValue, throwOnMissingValue: false);
            key.DeleteValue(OldRunValue, throwOnMissingValue: false);
        }
    }

    /// <summary>The tray program next to this exe.</summary>
    public static string TrayExe => Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? "", Brand.TrayExe);

    /// <summary>The exe in the sign-in command (first quoted part), or null.</summary>
    public static string? Exe => ExeOf(Command);

    public static string? ExeOf(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        command = command.Trim();
        if (command.StartsWith('"'))
        {
            int end = command.IndexOf('"', 1);
            return end > 1 ? command[1..end] : null;
        }
        int space = command.IndexOf(' ');
        return space > 0 ? command[..space] : command;
    }

    /// <summary>True when this exe is a test build (my dev folders), not an installed copy.</summary>
    public static bool IsDevBuild(string? exe = null)
    {
        exe ??= Environment.ProcessPath ?? "";
        return exe.Contains(@"\publish-terminal", StringComparison.OrdinalIgnoreCase)
            || exe.Contains(@"\bin\x64\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What is wrong with the sign-in entry, or null when it is fine (or off).</summary>
    public static string? Problem()
    {
        var exe = Exe;
        if (exe == null) return null;
        if (IsDevBuild(exe)) return "it points to a test build folder";
        if (!File.Exists(exe)) return "the app it starts is missing";
        if (!string.Equals(Path.GetFullPath(exe), Path.GetFullPath(TrayExe), StringComparison.OrdinalIgnoreCase))
            return "it points to another copy of the app";
        return null;
    }

    /// <summary>
    /// Other things that start Raw Accel when Windows starts (the official app or
    /// writer.exe): Run keys, Startup folders and scheduled tasks. Read only.
    /// </summary>
    public static IReadOnlyList<string> OtherRawAccelAtStartup()
    {
        var found = new List<string>();
        static bool IsRawAccel(string text) =>
            text.Contains("rawaccel", StringComparison.OrdinalIgnoreCase) || text.Contains("writer.exe", StringComparison.OrdinalIgnoreCase);

        foreach (var (hive, name) in new[] { (Registry.CurrentUser, "HKCU"), (Registry.LocalMachine, "HKLM") })
        {
            try
            {
                using var key = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
                foreach (var v in key?.GetValueNames() ?? Array.Empty<string>())
                    if (v != RunValue && key!.GetValue(v) is string cmd && IsRawAccel(cmd + " " + v))
                        found.Add($"{name} Run: {v}");
            }
            catch (Exception) { }
        }

        foreach (var folder in new[] { Environment.SpecialFolder.Startup, Environment.SpecialFolder.CommonStartup })
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(Environment.GetFolderPath(folder)))
                {
                    // A shortcut stores its target path as text (UTF-16 and/or ANSI) inside the .lnk.
                    var bytes = File.ReadAllBytes(file);
                    string text = Path.GetFileName(file) + Encoding.Unicode.GetString(bytes) + Encoding.Latin1.GetString(bytes);
                    if (IsRawAccel(text)) found.Add($"Startup folder: {Path.GetFileName(file)}");
                }
            }
            catch (Exception) { }
        }

        try
        {
            var tasks = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "Tasks");
            foreach (var file in Directory.EnumerateFiles(tasks, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
            {
                try
                {
                    if (new FileInfo(file).Length > 200_000) continue;
                    var xml = File.ReadAllText(file);
                    if (IsRawAccel(xml) && !xml.Contains(Brand.TrayExe, StringComparison.OrdinalIgnoreCase))
                        found.Add($"Scheduled task: {Path.GetRelativePath(tasks, file)}");
                }
                catch (Exception) { }
            }
        }
        catch (Exception) { }

        return found;
    }
}
