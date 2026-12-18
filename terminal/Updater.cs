using System.Runtime.Versioning;
using Velopack;

namespace RawAccel.Terminal;

/// <summary>
/// Updates from the GitHub releases of the project. update-source.txt in the settings
/// folder can name a local folder of packages instead (for testing builds before they are
/// released). Only an installed copy updates.
/// </summary>
public sealed class Updater
{
    private readonly UpdateManager manager;
    private UpdateInfo? found;

    private Updater(UpdateManager manager) => this.manager = manager;

    public string? Version => found?.TargetFullRelease.Version.ToString();

    public const string Repository = "https://github.com/SCFO-DE/mccel";

    private static Velopack.Sources.IUpdateSource Source()
    {
        var file = Path.Combine(Paths.DataDirectory, "update-source.txt");
        if (File.Exists(file) && File.ReadAllText(file).Trim() is { Length: > 0 } folder && Directory.Exists(folder))
            return new Velopack.Sources.SimpleFileSource(new DirectoryInfo(folder));
        return new Velopack.Sources.GithubSource(Repository, null, false);
    }

    /// <summary>An updater holding a newer version, or null when there is none (or no way to look).</summary>
    public static async Task<Updater?> Check()
    {
        try
        {
            if (Environment.GetEnvironmentVariable("RAWACCEL_NO_DRIVER") == "1") return null;   // test runs
            var updater = new Updater(new UpdateManager(Source()));
            if (!updater.manager.IsInstalled) return null;
            updater.found = await updater.manager.CheckForUpdatesAsync();
            return updater.found == null ? null : updater;
        }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// Gets the package ready; it is installed once this process has ended. Acceleration
    /// keeps running meanwhile.
    /// </summary>
    public void InstallAfterExit(bool restart)
    {
        manager.DownloadUpdates(found!);
        manager.WaitExitThenApplyUpdates(found!.TargetFullRelease, silent: true, restart: restart);
    }
}

/// <summary>
/// Start menu and desktop shortcuts to the installed app: the Start menu one is put back
/// when it is missing, old names are replaced. Other programs' shortcuts are never touched.
/// </summary>
[SupportedOSPlatform("windows")]
public static class Shortcuts
{
    private static readonly string[] OldNames = { "Raw Accel", "Kurve" };

    public static void RepairInstalled()
    {
        var exe = Environment.ProcessPath ?? "";
        if (!exe.EndsWith(@"\current\" + Brand.AppExe, StringComparison.OrdinalIgnoreCase) || SignIn.IsDevBuild(exe)) return;
        if (Environment.GetEnvironmentVariable("RAWACCEL_NO_DRIVER") == "1") return;   // test runs
        Repair(Environment.GetFolderPath(Environment.SpecialFolder.Programs),
               Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), exe);
    }

    public static void Repair(string startMenu, string desktop, string exe)
    {
        try
        {
            Rename(desktop, exe, createWhenMissing: false);
            Rename(startMenu, exe, createWhenMissing: true);
        }
        catch (Exception) { }
    }

    private static void Rename(string folder, string exe, bool createWhenMissing)
    {
        var now = Path.Combine(folder, Brand.Name + ".lnk");
        bool had = File.Exists(now);
        foreach (var old in OldNames.Select(n => Path.Combine(folder, n + ".lnk")))
        {
            if (!File.Exists(old) || !string.Equals(Target(old), exe, StringComparison.OrdinalIgnoreCase)) continue;
            if (!had) { Create(now, exe); had = true; }
            File.Delete(old);
        }
        if (!had && createWhenMissing) Create(now, exe);
    }

    private static dynamic Link(string path)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        return shell.CreateShortcut(path);
    }

    public static string Target(string path) => Link(path).TargetPath;

    private static void Create(string path, string exe)
    {
        var link = Link(path);
        link.TargetPath = exe;
        link.WorkingDirectory = Path.GetDirectoryName(exe);
        link.IconLocation = exe + ",0";
        link.Save();
    }
}
