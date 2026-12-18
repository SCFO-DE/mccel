using userspace_backend;

namespace RawAccel.Terminal;

/// <summary>
/// Up to 1.7.12 the "whole" mode was never saved (always written as by-component) and
/// every mouse got a fixed 1000 Hz, so the result differed from the official app.
/// Old settings, drafts, backups and share codes are put right when they are loaded.
/// </summary>
public static class SettingsRepair
{
    /// <summary>Format of profile data written by this version (drafts, backups).</summary>
    public const int Version = 2;

    private const int OldDefaultRate = 1000;

    /// <summary>Repairs the settings files once; the marker keeps later choices untouched.</summary>
    /// <returns>A message when something old was repaired.</returns>
    public static string? Once(IBackEnd backEnd)
    {
        var marker = Path.Combine(Paths.DataDirectory, ".settings-v2");
        if (File.Exists(marker)) return null;

        var profiles = Path.Combine(Paths.DataDirectory, "profiles");
        bool old = Directory.Exists(profiles) && Directory.EnumerateFiles(profiles, "*.json").Any();
        if (old)
        {
            foreach (var p in backEnd.Profiles.Profiles)
                p.Acceleration.Anisotropy.CombineXYComponents.TryUpdateModelDirectly(true);
            foreach (var d in backEnd.Devices.Elements)
                if (d.PollRate.ModelValue == OldDefaultRate) d.PollRate.TryUpdateModelDirectly(0);
            backEnd.SaveToDisk();
        }
        File.WriteAllText(marker, DateTime.Now.ToString("O"));
        return old ? "SETTINGS REPAIRED: COMBINED MODE, AUTOMATIC POLLING RATE. SAME AS THE OFFICIAL APP" : null;
    }

    public static void Upgrade(userspace_backend.Data.Profile data)
    {
        if (data.Acceleration?.Anisotropy != null) data.Acceleration.Anisotropy.CombineXYComponents = true;
    }

    public static IEnumerable<userspace_backend.Data.Device> Upgrade(IEnumerable<userspace_backend.Data.Device> devices)
    {
        var list = devices.ToList();
        foreach (var d in list) if (d.PollingRate == OldDefaultRate) d.PollingRate = 0;
        return list;
    }
}
