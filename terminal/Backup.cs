using System.Text.Json;
using userspace_backend;
using userspace_backend.IO;

namespace RawAccel.Terminal;

/// <summary>
/// One file with everything: profiles, devices, mappings and the cm/360 inputs.
/// Saved to Documents\mccel backups. Restoring loads it as unapplied changes,
/// so nothing reaches the driver until Apply.
/// </summary>
public sealed class Backup
{
    public const string FormatName = "mccel-backup";

    /// <summary>Backups written before the rename still restore.</summary>
    private const string OldFormatName = "rawaccel-noiz-backup";

    public string Format { get; set; } = FormatName;
    public int Version { get; set; } = 1;
    public DateTime Created { get; set; }
    public string App { get; set; } = "";
    public Dictionary<string, string> Profiles { get; set; } = new();
    public string? Devices { get; set; }
    public string? Mappings { get; set; }
    public string? Calc { get; set; }

    /// <summary>Documents\mccel backups (RAWACCEL_BACKUP_DIR overrides, for tests).</summary>
    public static string Folder
    {
        get
        {
            var o = Environment.GetEnvironmentVariable("RAWACCEL_BACKUP_DIR");
            return !string.IsNullOrWhiteSpace(o) ? o
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Brand.Name + " backups");
        }
    }

    public static IReadOnlyList<FileInfo> List()
    {
        var dir = new DirectoryInfo(Folder);
        return dir.Exists
            ? dir.GetFiles("RawAccel-backup-*.json").OrderByDescending(f => f.LastWriteTimeUtc).ToList()
            : Array.Empty<FileInfo>();
    }

    internal static Backup Create(IBackEnd backEnd, ProfileReaderWriter profiles, DevicesReaderWriter devices, MappingsReaderWriter mappings, string? calcJson) => new()
    {
        Version = SettingsRepair.Version,
        Created = DateTime.Now,
        App = typeof(Backup).Assembly.GetName().Version?.ToString(3) ?? "",
        Profiles = backEnd.Profiles.Profiles.ToDictionary(p => p.Name.ModelValue, p => profiles.Serialize(p.MapToData())),
        Devices = devices.Serialize(backEnd.Devices.MapToData()),
        Mappings = mappings.Serialize(backEnd.Mappings.MapToData()),
        Calc = calcJson,
    };

    public string Write()
    {
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, $"RawAccel-backup-{Created:yyyyMMdd-HHmmss}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        return path;
    }

    public static Backup Read(string path)
    {
        var b = JsonSerializer.Deserialize<Backup>(File.ReadAllText(path)) ?? throw new InvalidDataException("empty file");
        if (b.Format != FormatName && b.Format != OldFormatName) throw new InvalidDataException("not an " + Brand.Name + " backup");
        if (b.Profiles.Count == 0) throw new InvalidDataException("the backup has no profiles");
        return b;
    }
}
