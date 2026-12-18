using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using userspace_backend;
using userspace_backend.IO;
using userspace_backend.Model;
using userspace_backend.Model.AccelDefinitions;
using userspace_backend.Model.EditableSettings;
using static userspace_backend.Data.Profiles.Acceleration;
using static userspace_backend.Data.Profiles.Accel.FormulaAccel;

namespace RawAccel.Terminal;

/// <summary>A value the user can change: what it reads, how to step it, how to set it.</summary>
public sealed class Item
{
    public required string Label { get; init; }
    public required Func<string> Get { get; init; }
    /// <summary>Applied value (start-up / last Apply) when known.</summary>
    public Func<string?> Applied { get; init; } = () => null;
    /// <summary>Exact value from typed text; false when not accepted.</summary>
    public Func<string, bool>? Set { get; init; }
    /// <summary>Arrow left / right.</summary>
    public Func<int, bool>? Step { get; init; }
    /// <summary>Enter on an action row.</summary>
    public Action? Activate { get; init; }
    public string Unit { get; init; } = "";
    public bool Header { get; init; }
    public bool Danger { get; init; }

    public bool IsChanged
    {
        get
        {
            var a = Applied();
            if (string.IsNullOrEmpty(a)) return false;
            var v = Get();
            if (double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
                return Math.Abs(x - y) > 1e-9;
            return !string.Equals(a, v, StringComparison.OrdinalIgnoreCase);
        }
    }

    public static Item Section(string label) => new() { Label = label, Get = () => "", Header = true };
}

/// <summary>
/// Everything the terminal UI can read or change, on top of the backend. Edits
/// go through the backend's editable settings (as if typed). Only Apply writes
/// to the driver.
/// </summary>
public sealed class Engine
{
    public static readonly string[] CurveTypes = { "Off", "Linear", "Classic", "Power", "Natural", "Jump", "Synchronous" };

    private readonly IBackEnd backEnd;
    private readonly ApplyChangeTracker tracker;
    private readonly ProfileReaderWriter profileRW;
    private readonly DevicesReaderWriter devicesRW;
    private readonly MappingsReaderWriter mappingsRW;
    private string? profileName;
    private DateTime deleteArmedUntil;
    private readonly ILogger log;

    /// <summary>A line in logs	erminal.log (when logging is on).</summary>
    public void Log(string message) => log.LogInformation("{Message}", message);

    /// <summary>Polling rates from the last Hz test, by "VID_xxxx&amp;PID_xxxx".</summary>
    public Dictionary<string, int> TestedHz { get; } = new();

    /// <summary>Tested rate for a device hardware id, 0 when it was not tested.</summary>
    public int TestedHzFor(string hardwareId) =>
        RawMouse.VidPid(hardwareId) is { } id && TestedHz.TryGetValue(id, out var hz) ? hz : 0;

    /// <summary>Starts the polling-rate test window (set by the UI).</summary>
    public Action StartHzTest { get; set; } = () => { };

    /// <summary>Which areas have unapplied changes: "Profiles", "Devices", "Mappings".</summary>
    public IReadOnlySet<string> ChangedAreas()
    {
        var set = new HashSet<string>();
        foreach (var line in Changes())
        {
            if (line.StartsWith("Profile ", StringComparison.Ordinal)) set.Add("Profiles");
            else if (line.StartsWith("Devices", StringComparison.Ordinal)) set.Add("Devices");
            else if (line.StartsWith("Mappings", StringComparison.Ordinal)) set.Add("Mappings");
        }
        return set;
    }

    // ------------------------------------------------------------------ backup

    public string ExportBackup()
    {
        string? calcJson = null;
        try { calcJson = JsonSerializer.Serialize(calc); } catch (Exception) { }
        var path = Backup.Create(backEnd, profileRW, devicesRW, mappingsRW, calcJson).Write();
        return $"BACKUP SAVED: {path}";
    }

    /// <summary>Loads a backup (null = the newest) as unapplied changes.</summary>
    public string RestoreBackup(string? file)
    {
        try
        {
            string? path = file;
            if (string.IsNullOrWhiteSpace(path)) path = Backup.List().FirstOrDefault()?.FullName;
            else if (!File.Exists(path)) path = Path.Combine(Backup.Folder, path);
            if (path == null || !File.Exists(path)) return $"NO BACKUP FOUND IN {Backup.Folder}";

            var b = Backup.Read(path);
            Restore(b.Profiles, b.Version);
            bool ok = true;
            if (b.Devices != null) ok &= backEnd.Devices.TryMapFromData(b.Version < SettingsRepair.Version
                ? SettingsRepair.Upgrade(devicesRW.Deserialize(b.Devices)) : devicesRW.Deserialize(b.Devices));
            if (b.Mappings != null) ok &= RestoreMappings(mappingsRW.Deserialize(b.Mappings));
            if (b.Calc != null)
            {
                calc = JsonSerializer.Deserialize<CalcState>(b.Calc) ?? calc;
                SaveCalc();
            }
            SaveDraft();
            return (ok ? "" : "PARTLY ") + $"RESTORED THE BACKUP FROM {b.Created:yyyy-MM-dd HH:mm}";
        }
        catch (Exception ex)
        {
            return "COULD NOT RESTORE: " + ex.Message;
        }
    }

    /// <summary>Mappings from a backup: existing ones get the saved group-to-profile choices, missing ones are added.</summary>
    private bool RestoreMappings(userspace_backend.Data.MappingSet set)
    {
        bool ok = true;
        var mappings = backEnd.Mappings;
        foreach (var saved in set.Mappings ?? Array.Empty<userspace_backend.Data.Mapping>())
        {
            if (!mappings.TryGetMapping(saved.Name, out var mapping) || mapping == null)
            {
                ok &= mappings.TryAddMapping(saved);
                continue;
            }
            foreach (var (group, profile) in saved.GroupsToProfiles)
            {
                if (!backEnd.Profiles.TryGetProfile(profile, out var p) || p == null) { ok = false; continue; }
                var existing = mapping.IndividualMappings.FirstOrDefault(g => g.DeviceGroup == group);
                if (existing != null) existing.Profile = p;
                else ok &= mapping.TryAddMapping(group, profile);
            }
        }
        if (set.ActiveMappingIndex >= 0 && set.ActiveMappingIndex < mappings.Mappings.Count)
            mappings.SetActiveMapping(mappings.Mappings[set.ActiveMappingIndex]);
        return ok;
    }

    /// <summary>Opens the backup folder in Explorer.</summary>
    public string OpenBackupFolder() => OpenFolder(Backup.Folder);

    private static string OpenFolder(string folder)
    {
        Directory.CreateDirectory(folder);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        return "OPENED " + folder;
    }

    /// <summary>Newer version found, and how to install it (set by the UI).</summary>
    public Func<string?> UpdateVersion { get; set; } = () => null;
    public Action InstallUpdate { get; set; } = () => { };

    /// <summary>Opens the DPI check screen (set by the UI).</summary>
    public Action StartDpiCheck { get; set; } = () => { };

    /// <summary>Footer message from inside an item (set by the UI).</summary>
    public Action<string> Say { get; set; } = _ => { };

    public Engine(IServiceProvider services)
    {
        backEnd = services.GetRequiredService<IBackEnd>();
        tracker = services.GetRequiredService<ApplyChangeTracker>();
        profileRW = services.GetRequiredService<ProfileReaderWriter>();
        devicesRW = services.GetRequiredService<DevicesReaderWriter>();
        mappingsRW = services.GetRequiredService<MappingsReaderWriter>();
        log = services.GetService<ILoggerFactory>()?.CreateLogger("Terminal") ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        profileName = (backEnd.Mappings.GetActiveMapping()?.IndividualMappings.FirstOrDefault()?.Profile ?? DefaultOrFirst()).Name.ModelValue;
        LoadCalc();
        CaptureApplied();
    }

    // ------------------------------------------------------------------ applied curve (chart overlay)

    private Dictionary<string, (double X, double Y)[]> appliedPoints = new();

    private Dictionary<string, (double X, double Y)[]> AllPoints() =>
        backEnd.Profiles.Profiles.ToDictionary(x => x.Name.ModelValue, x => Points(x));

    private void CaptureApplied() => appliedPoints = AllPoints();

    /// <summary>The applied curve of the current profile, or null when it matches the edited one.</summary>
    public (double X, double Y)[]? AppliedPointsIfDifferent()
    {
        if (!appliedPoints.TryGetValue(Profile.Name.ModelValue, out var applied)) return null;
        var now = Points();
        if (now.Length == applied.Length && now.Zip(applied).All(t => Math.Abs(t.First.X - t.Second.X) < 1e-9 && Math.Abs(t.First.Y - t.Second.Y) < 1e-9))
            return null;
        return applied;
    }

    /// <summary>
    /// Output multiplier the driver applies right now at a slow hand (applied
    /// sensitivity × device-DPI normalization × curve at speed 0).
    /// </summary>
    public double AppliedSlowMultiplier()
    {
        int driverDpi = DriverDpi();
        double norm = driverDpi > 0 ? 1000.0 / driverDpi : 1;
        // The curve points already include the sensitivity (output DPI / 1000).
        double curve = appliedPoints.TryGetValue(Profile.Name.ModelValue, out var pts) && pts.Length > 0
            ? pts.OrderBy(p => p.X).First().Y : Profile.OutputDPI.ModelValue / 1000.0;
        return norm * curve;
    }

    public int CalcDpi
    {
        get => calc.Dpi;
        set { calc.Dpi = value; SaveCalc(); }
    }

    // ------------------------------------------------------------------ sens converter

    public static Game? FindGame(string name)
    {
        string n = name.Trim().ToLowerInvariant();
        if (n.Length == 0) return null;
        return Games.FirstOrDefault(g => g.Name.ToLowerInvariant() == n)
            ?? Games.FirstOrDefault(g => g.Name.ToLowerInvariant().StartsWith(n))
            ?? Games.FirstOrDefault(g => g.Name.ToLowerInvariant().Split(' ', '/').Any(w => w.Length > 0 && w.StartsWith(n)));
    }

    /// <summary>Same cm/360 in another game: sens × yaw(from) / yaw(to). DPI cancels out.</summary>
    public static double ConvertSens(double sens, Game from, Game to) => sens * from.Yaw / to.Yaw;

    /// <summary>":match GAME SENS [GAME]": converts into the cm/360 game (or the second game).</summary>
    public string Match(string args)
    {
        var parts = args.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        int numAt = parts.FindIndex(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out _));
        if (numAt < 1) return "MATCH GAME SENS [GAME] · E.G. MATCH CS2 1.1";
        var src = FindGame(string.Join(' ', parts.Take(numAt)));
        if (src == null) return $"NO GAME {string.Join(' ', parts.Take(numAt))}";
        double sens = double.Parse(parts[numAt], NumberStyles.Float, CultureInfo.InvariantCulture);
        var rest = string.Join(' ', parts.Skip(numAt + 1));
        var dst = rest.Length > 0 ? FindGame(rest) : Games.FirstOrDefault(g => g.Name == calc.Game);
        if (dst == null) return $"NO GAME {rest}";
        if (src.Name == "Custom") src = src with { Yaw = calc.CustomYaw };
        if (dst.Name == "Custom") dst = dst with { Yaw = calc.CustomYaw };
        double result = ConvertSens(sens, src, dst);
        return $"{src.Name} {Num(sens)} = {dst.Name} {result.ToString("0.###", CultureInfo.InvariantCulture)}";
    }

    public IReadOnlyList<string> ProfileNames => backEnd.Profiles.Profiles.Select(x => x.Name.ModelValue).ToList();

    public IBackEnd BackEnd => backEnd;

    // ------------------------------------------------------------------ profile

    private IProfileModel DefaultOrFirst() => backEnd.Profiles.DefaultProfile ?? backEnd.Profiles.Profiles.First();

    public IProfileModel Profile
    {
        get
        {
            if (profileName != null && backEnd.Profiles.TryGetProfile(profileName, out var p) && p != null) return p;
            var first = DefaultOrFirst();
            profileName = first.Name.ModelValue;
            return first;
        }
    }

    private string? AppliedOf(string path) => tracker.AppliedValue($"Profile {Profile.Name.ModelValue}/{path}");

    public string CurveType
    {
        get
        {
            var accel = Profile.Acceleration as AccelerationModel;
            return accel?.DefinitionType.ModelValue switch
            {
                AccelerationDefinitionType.Formula => accel.FormulaAccel!.FormulaType.ModelValue.ToString(),
                AccelerationDefinitionType.LookupTable => "Lookup table",
                _ => "Off",
            };
        }
    }

    public string? AppliedCurveType => AppliedOf("Acceleration/Type") switch
    {
        "Formula" => AppliedOf("Acceleration/FormulaType"),
        "None" => "Off",
        "LookupTable" => "Lookup table",
        _ => null,
    };

    /// <summary>(input speed, sensitivity) points of a profile's horizontal curve.</summary>
    public (double X, double Y)[] Points(IProfileModel? p = null) =>
        (p ?? Profile).XCurvePreview.Points.Select(pt => (pt.MouseSpeed, pt.Output)).ToArray();

    public bool Pending => tracker.Changes().Count > 0;

    public IReadOnlyList<string> Changes() => tracker.Changes();

    /// <summary>Settings on their way to the driver.</summary>
    public sealed record ApplyJob(DriverConfig Config, string Json, ApplyChangeTracker.State State, Dictionary<string, (double X, double Y)[]> Points);

    /// <summary>
    /// Checks and saves the settings and builds what the driver gets. Throws with the
    /// reason when they can't be sent; nothing is saved then.
    /// </summary>
    public ApplyJob Prepare()
    {
        var config = backEnd.PrepareApply() ?? throw new InvalidOperationException(backEnd.LastApplyError ?? "unknown reason");
        backEnd.SaveToDisk();
        return new ApplyJob(config, config.ToJSON(), tracker.Take(), AllPoints());
    }

    /// <summary>The driver write (about a second). The only part that may run on another thread.</summary>
    public void Write(ApplyJob job)
    {
        try { backEnd.WriteToDriver(job.Config); }
        catch (Exception ex) { throw new InvalidOperationException("the driver refused the settings: " + ex.Message, ex); }
    }

    /// <summary>After a good write: these settings are what runs now.</summary>
    public void Commit(ApplyJob job)
    {
        tracker.Commit(job.State);
        sentJson = job.Json;
        appliedPoints = job.Points;
        SaveDraft();   // nothing pending any more: removes the draft
    }

    private string? sentJson;

    public enum DriverState { Unknown, Ours, Stopped, Other }

    /// <summary>Asks the driver what it holds (any thread). Read only.</summary>
    public string? ReadDriver()
    {
        try { return backEnd.ReadDriver(); } catch (Exception) { return null; }
    }

    public DriverState Compare(string? driver) =>
        driver == null || sentJson == null ? DriverState.Unknown
        : driver == "" ? DriverState.Stopped
        : driver == sentJson ? DriverState.Ours : DriverState.Other;

    public void StopDriver() => backEnd.StopDriver();

    public void Apply()
    {
        var job = Prepare();
        Write(job);
        Commit(job);
    }

    // ------------------------------------------------------------------ drafts

    // The settings files hold what was applied (Apply writes them). Changes not
    // applied yet are kept in draft.json, so closing the window loses nothing.
    private static string DraftFile => Path.Combine(Paths.DataDirectory, "draft.json");

    /// <summary>Writes the unapplied profile changes, or removes the draft when there are none.</summary>
    public void SaveDraft()
    {
        try
        {
            if (!Pending) { if (File.Exists(DraftFile)) File.Delete(DraftFile); return; }
            var tmp = DraftFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new Draft { Version = SettingsRepair.Version, Profiles = Capture(), Selected = profileName }));
            File.Move(tmp, DraftFile, overwrite: true);
        }
        catch (Exception) { }
    }

    /// <summary>Loads draft.json on start. True when unapplied changes came back.</summary>
    public bool RestoreDraft()
    {
        try
        {
            if (!File.Exists(DraftFile)) return false;
            var draft = JsonSerializer.Deserialize<Draft>(File.ReadAllText(DraftFile));
            if (draft?.Profiles == null || draft.Profiles.Count == 0) return false;
            Restore(draft.Profiles, draft.Version);
            if (draft.Selected != null) SelectProfile(draft.Selected);
            return Pending;
        }
        catch (Exception) { return false; }
    }

    private sealed class Draft
    {
        /// <summary>0 in drafts written before 1.7.13.</summary>
        public int Version { get; set; }
        public Dictionary<string, string>? Profiles { get; set; }
        public string? Selected { get; set; }
    }

    public void Discard()
    {
        // Back to the applied profiles: edits reverted, new ones removed, deleted ones back.
        var applied = tracker.AppliedProfiles();
        if (applied.Count > 0) Restore(applied);
        else foreach (var p in backEnd.Profiles.Profiles.ToList()) Revert(p);
        SaveDraft();
    }

    private void Revert(IProfileModel p)
    {
        var json = tracker.AppliedProfileJson(p.Name.ModelValue);
        if (json != null) p.TryMapFromData(profileRW.Deserialize(json));
    }

    // ------------------------------------------------------------------ helpers

    private static bool Set(IEditableSetting s, string text)
    {
        s.InterfaceValue = text;
        return s.TryUpdateFromInterface();
    }

    private static string Num(double v) => v.ToString("0.####", CultureInfo.InvariantCulture);

    /// <summary>Step for a value: 1 / 0.1 / 0.01 / 0.001 depending on its size.</summary>
    private static double StepFor(double v)
    {
        double a = Math.Abs(v);
        if (a >= 100) return 50;
        if (a >= 10) return 1;
        if (a >= 1) return 0.05;
        if (a >= 0.1) return 0.01;
        if (a > 0) return 0.001;
        return 0.1;
    }

    private static Item NumberItem(string label, IEditableSetting s, Func<string?> applied, string unit = "", double? step = null) => new()
    {
        Label = label,
        Get = () => s.InterfaceValue ?? "",
        Applied = applied,
        Unit = unit,
        Set = text => Set(s, text),
        Step = dir =>
        {
            if (!double.TryParse(s.InterfaceValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return false;
            double next = v + dir * (step ?? StepFor(v));
            return Set(s, s is IEditableSettingSpecific<int> ? Math.Round(next).ToString(CultureInfo.InvariantCulture) : Num(Math.Round(next, 6)));
        },
    };

    private static readonly int[] Rates = { 0, 125, 250, 500, 1000, 2000, 4000, 8000 };

    /// <summary>Polling rate: "auto" (0, the official default) or a fixed rate.</summary>
    private static Item RateItem(IEditableSettingSpecific<int> s) => new()
    {
        Label = "Polling rate",
        Get = () => s.ModelValue == 0 ? "auto" : $"{s.ModelValue}",
        Set = t =>
        {
            t = t.Trim().ToLowerInvariant().Replace("hz", "").Trim();
            if (t == "auto") t = "0";
            return int.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var hz)
                && (hz == 0 || hz is >= 125 and <= 8000) && Set(s, hz.ToString(CultureInfo.InvariantCulture));
        },
        Step = dir =>
        {
            int i = Array.FindIndex(Rates, r => r >= s.ModelValue);
            i = Math.Clamp((i < 0 ? Rates.Length - 1 : i) + dir, 0, Rates.Length - 1);
            return Rates[i] != s.ModelValue && Set(s, Rates[i].ToString(CultureInfo.InvariantCulture));
        },
    };

    private static Item Cycle(string label, Func<string> get, IReadOnlyList<string> options, Func<string, bool> set, Func<string?>? applied = null) => new()
    {
        Label = label,
        Get = get,
        Applied = applied ?? (() => null),
        Step = dir =>
        {
            if (options.Count == 0) return false;
            int i = options.ToList().FindIndex(o => string.Equals(o, get(), StringComparison.OrdinalIgnoreCase));
            int next = ((i < 0 ? 0 : i) + dir + options.Count) % options.Count;
            return set(options[next]);
        },
    };

    private static Item Toggle(string label, Func<bool> get, Func<bool, bool> set, Func<string?>? applied = null) => new()
    {
        Label = label,
        Get = () => get() ? "On" : "Off",
        Applied = applied ?? (() => null),
        Step = _ => set(!get()),
        Activate = () => set(!get()),
    };

    private static string Humanize(string name) =>
        Regex.Replace(name, "(?<=[a-z])([A-Z])", " $1");

    // ------------------------------------------------------------------ pages

    public List<Item> CurveItems()
    {
        var p = Profile;
        var items = new List<Item>
        {
            Cycle("Profile", () => Profile.Name.ModelValue,
                  backEnd.Profiles.Profiles.Select(x => x.Name.ModelValue).ToList(),
                  n => { SelectProfile(n); return true; }),
            Item.Section("Sensitivity"),
            new Item
            {
                Label = "Sensitivity",
                Get = () => Num(p.OutputDPI.ModelValue / 1000.0),
                Applied = () => int.TryParse(AppliedOf("OutputDPI"), out var d) ? Num(d / 1000.0) : null,
                Set = t => double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0
                           && Set(p.OutputDPI, Math.Round(v * 1000).ToString(CultureInfo.InvariantCulture)),
                Step = dir => Set(p.OutputDPI, Math.Max(1, p.OutputDPI.ModelValue + dir * 50).ToString(CultureInfo.InvariantCulture)),
            },
            NumberItem("Y/X ratio", p.YXRatio, () => AppliedOf("YXRatio"), step: 0.05),
            Item.Section("Acceleration"),
            Cycle("Curve", () => CurveType, CurveTypes, SetCurveType, () => AppliedCurveType),
        };

        var accel = p.Acceleration as AccelerationModel;
        if (accel?.FormulaAccel is { } formula && Enum.TryParse<AccelerationFormulaType>(CurveType, out var ft))
        {
            items.Add(Toggle("Gain", () => formula.Gain.ModelValue, v => Set(formula.Gain, v ? "True" : "False"),
                             () => AppliedOf("Acceleration/Gain") is { } g ? (bool.Parse(g) ? "On" : "Off") : null));
            var model = formula.GetSelectable(ft);
            bool appliedIsThis = AppliedCurveType == CurveType;
            foreach (var prop in model.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
                         .Where(pi => typeof(IEditableSetting).IsAssignableFrom(pi.PropertyType))
                         .OrderBy(pi => pi.MetadataToken))
            {
                var setting = (IEditableSetting)prop.GetValue(model)!;
                string path = $"Acceleration/{prop.Name}";
                items.Add(NumberItem(Humanize(prop.Name), setting, () => appliedIsThis ? AppliedOf(path) : null));
            }
        }

        return items;
    }

    /// <summary>Profiles page: manage, start from a preset, share, fine tuning.</summary>
    public List<Item> ProfileItems()
    {
        var p = Profile;
        bool isDefault = p == backEnd.Profiles.DefaultProfile;
        var items = new List<Item>
        {
            Cycle("Profile", () => Profile.Name.ModelValue,
                  backEnd.Profiles.Profiles.Select(x => x.Name.ModelValue).ToList(),
                  n => { SelectProfile(n); return true; }),
        };
        items.Add(new Item { Label = "New profile", Get = () => "", Activate = () => Report(NewProfile()) });
        items.Add(new Item { Label = "Copy profile", Get = () => "", Activate = () => Report(CopyProfile()) });
        items.Add(new Item
        {
            Label = "Rename profile",
            Get = () => Profile.Name.ModelValue,
            Set = t => { Report(RenameProfile(t)); return true; },
        });
        if (!isDefault)
            items.Add(new Item
            {
                Label = "Delete profile",
                Get = () => DateTime.Now < deleteArmedUntil ? "press again" : "delete",
                Danger = true,
                Activate = () =>
                {
                    if (DateTime.Now < deleteArmedUntil) { deleteArmedUntil = default; Report(DeleteProfile()); }
                    else { deleteArmedUntil = DateTime.Now.AddSeconds(3); Say($"PRESS AGAIN TO DELETE {Profile.Name.ModelValue}"); }
                },
            });
        items.Add(Item.Section("Fine tuning"));
        items.Add(NumberItem("Rotation", p.Hidden.RotationDegrees, () => AppliedOf("Hidden/RotationDegrees"), "deg", 1));
        items.Add(Item.Section("Share"));
        items.Add(new Item { Label = "Copy share code", Get = () => "C", Activate = () => Report(CopyShareCode()) });
        items.Add(new Item { Label = "Paste share code", Get = () => "V", Activate = () => Report(PasteShareCode(null)) });
        items.Add(Item.Section("Start from"));
        foreach (var preset in ProfilePresets.Names)
            items.Add(new Item { Label = $"Start from {preset}", Get = () => "", Activate = () => ProfilePresets.TryApply(p, preset) });
        return items;
    }

    private bool SetCurveType(string type)
    {
        if (Profile.Acceleration is not AccelerationModel accel) return false;
        if (type == "Off") return Set(accel.DefinitionType, "None");
        return Set(accel.DefinitionType, "Formula") && accel.FormulaAccel != null && Set(accel.FormulaAccel.FormulaType, type);
    }

    // ------------------------------------------------------------------ profile manager

    private void Report(string message) => Say(message);

    private string UniqueName(string baseName)
    {
        var name = baseName;
        for (int i = 2; backEnd.Profiles.TryGetProfile(name, out _); i++) name = $"{baseName} {i}";
        return name;
    }

    public string SelectProfile(string name)
    {
        var match = backEnd.Profiles.Profiles.FirstOrDefault(x => string.Equals(x.Name.ModelValue, name, StringComparison.OrdinalIgnoreCase))
                    ?? backEnd.Profiles.Profiles.FirstOrDefault(x => x.Name.ModelValue.StartsWith(name, StringComparison.OrdinalIgnoreCase));
        if (match == null) return $"NO PROFILE CALLED {name}";
        profileName = match.Name.ModelValue;
        UseSelected();
        return $"PROFILE {profileName}";
    }

    /// <summary>The shown profile is the one that runs, unless several device groups have their own.</summary>
    private void UseSelected()
    {
        var groups = backEnd.Mappings.GetActiveMapping()?.IndividualMappings;
        if (groups is { Count: 1 }) groups[0].Profile = Profile;
    }

    /// <summary>False when no device group uses the shown profile.</summary>
    public bool InUse => backEnd.Mappings.GetActiveMapping()?.IndividualMappings.Any(g => g.Profile == Profile) == true;

    public string NewProfile(string? name = null)
    {
        name = string.IsNullOrWhiteSpace(name) ? UniqueName("Profile") : name.Trim();
        if (backEnd.Profiles.TryGetProfile(name, out _)) return $"{name} ALREADY EXISTS";
        if (!backEnd.Profiles.TryAddNewDefaultProfile(name)) return "COULD NOT CREATE THE PROFILE";
        profileName = name;
        UseSelected();
        return $"CREATED {name}";
    }

    public string CopyProfile(string? name = null)
    {
        var source = Profile;
        name = string.IsNullOrWhiteSpace(name) ? UniqueName(source.Name.ModelValue + " copy") : name.Trim();
        if (backEnd.Profiles.TryGetProfile(name, out _)) return $"{name} ALREADY EXISTS";
        if (!backEnd.Profiles.TryAddNewDefaultProfile(name) || !backEnd.Profiles.TryGetProfile(name, out var copy) || copy == null)
            return "COULD NOT COPY THE PROFILE";
        var data = source.MapToData();
        data.Name = name;
        copy.TryMapFromData(data);
        profileName = name;
        UseSelected();
        return $"COPIED TO {name}";
    }

    public string RenameProfile(string name)
    {
        name = name.Trim();
        var p = Profile;
        if (p == backEnd.Profiles.DefaultProfile) return "THE DEFAULT PROFILE KEEPS ITS NAME";
        if (name.Length == 0) return "TYPE A NAME";
        if (string.Equals(name, "default", StringComparison.OrdinalIgnoreCase)) return "DEFAULT IS TAKEN";
        if (string.Equals(name, p.Name.ModelValue, StringComparison.Ordinal)) return "SAME NAME";
        if (backEnd.Profiles.TryGetProfile(name, out var other) && other != p) return $"{name} ALREADY EXISTS";
        if (!Set(p.Name, name)) return "NAME NOT ACCEPTED";
        profileName = name;
        return $"RENAMED TO {name}";
    }

    public string DeleteProfile()
    {
        var p = Profile;
        if (p == backEnd.Profiles.DefaultProfile) return "THE DEFAULT PROFILE CAN'T BE DELETED";
        string name = p.Name.ModelValue;
        Remove(p);
        return $"DELETED {name} · U TO UNDO";
    }

    private void Remove(IProfileModel p)
    {
        foreach (var m in backEnd.Mappings.Mappings)
            foreach (var ig in m.IndividualMappings.Where(x => x.Profile == p).ToList())
                ig.Profile = DefaultOrFirst();
        backEnd.Profiles.RemoveProfile(p);
        if (profileName == p.Name.ModelValue) profileName = null;
    }

    // ------------------------------------------------------------------ share codes

    private const string CodePrefix = "RA2-", OldCodePrefix = "RA1-";   // RA1: up to 1.7.12

    /// <summary>The current profile's curve as one line of text: "RA1-" + deflated JSON, base64url.</summary>
    public string ShareCode()
    {
        var data = Profile.MapToData();
        data.Name = "shared";
        var json = Encoding.UTF8.GetBytes(profileRW.Serialize(data));
        using var buffer = new MemoryStream();
        using (var z = new DeflateStream(buffer, CompressionLevel.SmallestSize)) z.Write(json);
        return CodePrefix + Convert.ToBase64String(buffer.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public string CopyShareCode() =>
        Clipboard.SetText(ShareCode()) ? $"SHARE CODE FOR {Profile.Name.ModelValue} COPIED" : "CLIPBOARD BUSY, TRY AGAIN";

    /// <summary>Loads a share code into the current profile (the name stays). Null code = clipboard.</summary>
    public string PasteShareCode(string? code)
    {
        code = (code ?? Clipboard.GetText() ?? "").Trim();
        bool oldCode = code.StartsWith(OldCodePrefix, StringComparison.Ordinal);
        if (!oldCode && !code.StartsWith(CodePrefix, StringComparison.Ordinal)) return "NO SHARE CODE (RA2-…) ON THE CLIPBOARD";
        try
        {
            string b64 = code[CodePrefix.Length..].Replace('-', '+').Replace('_', '/');
            b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
            using var z = new DeflateStream(new MemoryStream(Convert.FromBase64String(b64)), CompressionMode.Decompress);
            using var reader = new StreamReader(z, Encoding.UTF8);
            var data = profileRW.Deserialize(reader.ReadToEnd());
            if (oldCode) SettingsRepair.Upgrade(data);
            data.Name = Profile.Name.ModelValue;
            if (!Profile.TryMapFromData(data)) return "SHARE CODE LOADED WITH ERRORS";
            return $"SHARE CODE LOADED INTO {Profile.Name.ModelValue}";
        }
        catch (Exception)
        {
            return "THAT SHARE CODE IS BROKEN";
        }
    }

    // ------------------------------------------------------------------ undo

    private readonly LinkedList<Dictionary<string, string>> history = new();

    private Dictionary<string, string> Capture() =>
        backEnd.Profiles.Profiles.ToDictionary(x => x.Name.ModelValue, x => profileRW.Serialize(x.MapToData()));

    private static bool Same(Dictionary<string, string> a, Dictionary<string, string> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && v == kv.Value);

    /// <summary>Remembers the profiles as they are now (skipped when nothing changed since the last one).</summary>
    public void Checkpoint()
    {
        var now = Capture();
        if (history.First is { } top && Same(top.Value, now)) return;
        history.AddFirst(now);
        while (history.Count > 60) history.RemoveLast();
    }

    /// <summary>Steps the profiles back to the last different state.</summary>
    public bool Undo()
    {
        var now = Capture();
        while (history.First is { } top)
        {
            history.RemoveFirst();
            if (Same(top.Value, now)) continue;
            Restore(top.Value);
            return true;
        }
        return false;
    }

    private void Restore(Dictionary<string, string> snap, int version = SettingsRepair.Version)
    {
        foreach (var p in backEnd.Profiles.Profiles.ToList())
            if (!snap.ContainsKey(p.Name.ModelValue) && p != backEnd.Profiles.DefaultProfile) Remove(p);
        foreach (var (name, json) in snap)
        {
            if (!backEnd.Profiles.TryGetProfile(name, out var p) || p == null)
            {
                if (!backEnd.Profiles.TryAddNewDefaultProfile(name) || !backEnd.Profiles.TryGetProfile(name, out p) || p == null) continue;
            }
            var data = profileRW.Deserialize(json);
            if (version < SettingsRepair.Version) SettingsRepair.Upgrade(data);
            p.TryMapFromData(data);
        }
    }

    // ------------------------------------------------------------------ cm/360

    public sealed record Game(string Name, double Yaw);

    /// <summary>Degrees turned per count at sensitivity 1.</summary>
    public static readonly Game[] Games =
    {
        new("Valorant", 0.07),
        new("CS2 / Source", 0.022),
        new("Apex Legends", 0.022),
        new("Overwatch 2", 0.0066),
        new("Custom", 0.022),
    };

    private sealed class CalcState
    {
        public string Game { get; set; } = "Valorant";
        public double Sens { get; set; } = 0.4;
        public int Dpi { get; set; }
        public double CustomYaw { get; set; } = 0.022;
        public bool SignInAsked { get; set; }
        public List<string> Mice { get; set; } = new();
    }

    private CalcState calc = new();
    private static string CalcFile => Path.Combine(Paths.DataDirectory, "terminal.json");

    private void LoadCalc()
    {
        try { if (File.Exists(CalcFile)) calc = JsonSerializer.Deserialize<CalcState>(File.ReadAllText(CalcFile)) ?? new(); }
        catch (Exception) { calc = new(); }
        if (calc.Dpi <= 0) calc.Dpi = DriverDpi() is > 0 and var d ? d : 800;
    }

    private void SaveCalc()
    {
        try { File.WriteAllText(CalcFile, JsonSerializer.Serialize(calc)); } catch (Exception) { }
    }

    /// <summary>DPI set on the first used device (the driver normalizes by it), 0 when none.</summary>
    private int DriverDpi() =>
        backEnd.Devices.Elements.Where(d => !d.Ignore.ModelValue).Select(d => d.DPI.ModelValue).FirstOrDefault(v => v > 0);

    private double Yaw => calc.Game == "Custom" ? calc.CustomYaw : (Games.FirstOrDefault(g => g.Name == calc.Game)?.Yaw ?? 0.07);

    /// <summary>Curve sensitivity at an input speed (counts/ms), from the preview points.</summary>
    private double CurveAt(double speed)
    {
        var pts = Points();
        if (pts.Length == 0) return 1;
        Array.Sort(pts, (a, b) => a.X.CompareTo(b.X));
        if (speed <= pts[0].X) return pts[0].Y;
        for (int i = 1; i < pts.Length; i++)
            if (speed <= pts[i].X)
            {
                var (x0, y0) = pts[i - 1];
                var (x1, y1) = pts[i];
                return x1 > x0 ? y0 + (y1 - y0) * (speed - x0) / (x1 - x0) : y1;
            }
        return pts[^1].Y;
    }

    /// <summary>
    /// cm per 360° at a hand speed. Counts reaching the game per inch =
    /// mouse DPI × (1000 / device DPI when set) × curve (which includes the sensitivity).
    /// </summary>
    public double Cm360(double speed)
    {
        int driverDpi = DriverDpi();
        double norm = driverDpi > 0 ? 1000.0 / driverDpi : 1;
        double cpi = calc.Dpi * norm * CurveAt(speed);
        double degPerInch = cpi * Yaw * calc.Sens;
        return degPerInch > 0 ? 360.0 / degPerInch * 2.54 : 0;
    }

    private static Item DoubleItem(string label, Func<double> get, Action<double> set, double step, double min, string unit = "") => new()
    {
        Label = label,
        Get = () => Num(get()),
        Unit = unit,
        Set = t =>
        {
            if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || v < min) return false;
            set(v);
            return true;
        },
        Step = dir =>
        {
            double next = Math.Round(get() + dir * step, 6);
            if (next < min) return false;
            set(next);
            return true;
        },
    };

    private IEnumerable<Item> CalcItems()
    {
        yield return Item.Section("cm/360");
        yield return Cycle("Game", () => calc.Game, Games.Select(g => g.Name).ToList(), g => { calc.Game = g; SaveCalc(); return true; });
        yield return DoubleItem("Game sensitivity", () => calc.Sens, v => { calc.Sens = v; SaveCalc(); }, StepFor(calc.Sens), 0.0001);
        if (calc.Game == "Custom")
            yield return DoubleItem("Game yaw", () => calc.CustomYaw, v => { calc.CustomYaw = v; SaveCalc(); }, 0.001, 0.00001, "deg");
        yield return DoubleItem("Mouse DPI", () => calc.Dpi, v => { calc.Dpi = (int)Math.Round(v); SaveCalc(); }, 50, 50);
        yield return new Item { Label = "eDPI", Get = () => Num(Math.Round(calc.Dpi * calc.Sens, 1)) };
        yield return new Item { Label = "Slow hand", Get = () => Cm(0) };
        yield return new Item { Label = "At 25 counts/ms", Get = () => Cm(25) };
        yield return new Item { Label = "At 75 counts/ms", Get = () => Cm(75) };
    }

    private string Cm(double speed) => Cm360(speed).ToString("0.0", CultureInfo.InvariantCulture) + " cm/360";

    /// <summary>Devices that have moved the pointer, by vendor and product id (set by the UI).</summary>
    public Func<IReadOnlyCollection<string>> MovedMice { get; set; } = () => Array.Empty<string>();

    public bool ShowAllDevices { get; set; }

    /// <summary>
    /// Many keyboards and hubs also report as a mouse. A device is listed once it has
    /// moved the pointer (remembered); the others keep neutral settings.
    /// </summary>
    private List<IDeviceModel> Mice()
    {
        var all = backEnd.Devices.Elements.Cast<IDeviceModel>().ToList();
        if (ShowAllDevices) return all;
        var known = all.Select(d => RawMouse.VidPid(d.HardwareID.ModelValue)).OfType<string>().ToHashSet();
        var fresh = MovedMice().Where(id => known.Contains(id) && !calc.Mice.Contains(id)).ToList();
        if (fresh.Count > 0) { calc.Mice.AddRange(fresh); SaveCalc(); }
        return all.Where(d => RawMouse.VidPid(d.HardwareID.ModelValue) is { } id && calc.Mice.Contains(id)).ToList();
    }

    public List<Item> DeviceItems()
    {
        var items = new List<Item>();
        var groups = backEnd.Devices.DeviceGroups.DeviceGroupModels.ToList();
        var mice = Mice();
        if (mice.Count == 0) items.Add(new Item { Label = "Move your mouse to list it", Get = () => "" });
        foreach (var d in mice)
        {
            items.Add(Item.Section(d.Name.ModelValue));
            items.Add(NumberItem("DPI", d.DPI, () => null, "dpi", 50));
            items.Add(RateItem(d.PollRate));
            if (TestedHzFor(d.HardwareID.ModelValue) is > 0 and var tested)
            {
                items.Add(new Item { Label = "Tested rate", Get = () => PollMeter.Label(tested).ToLowerInvariant() });
                items.Add(new Item
                {
                    Label = "Use tested rate",
                    Get = () => "",
                    Activate = () => Say(Set(d.PollRate, PollMeter.Snap(tested).ToString(CultureInfo.InvariantCulture))
                        ? $"POLLING RATE SET TO {PollMeter.Snap(tested)} HZ" : "COULD NOT SET THE POLLING RATE"),
                });
            }
            items.Add(Toggle("No acceleration", () => d.Ignore.ModelValue, v => Set(d.Ignore, v ? "True" : "False")));
            // Groups only show up for setups that already use them.
            if (groups.Count > 1) items.Add(Cycle("Group", () => d.DeviceGroup.ModelValue, groups, g => Set(d.DeviceGroup, g)));
        }
        items.Add(Item.Section("List"));
        items.Add(Toggle("Show everything that reports as a mouse", () => ShowAllDevices, v => { ShowAllDevices = v; return true; }));
        items.Add(new Item { Label = "Rescan devices", Get = () => "", Activate = backEnd.ReloadSystemDevices });
        if (groups.Count > 1) items.AddRange(MappingItems());
        return items;
    }

    /// <summary>Tools page: cm/360, converter, checks.</summary>
    public List<Item> ToolItems()
    {
        var items = CalcItems().ToList();
        items.Add(Item.Section("Converter"));
        items.Add(new Item { Label = "Type", Get = () => ":match cs2 1.1" });
        items.Add(Item.Section("Checks"));
        items.Add(new Item { Label = "Test polling rate", Get = () => "", Activate = () => StartHzTest() });
        items.Add(new Item { Label = "Measure real DPI (10 cm)", Get = () => "", Activate = () => StartDpiCheck() });
        return items;
    }

    private List<Item> MappingItems()
    {
        var items = new List<Item>();
        var mappings = backEnd.Mappings;
        var active = mappings.GetActiveMapping();
        var profiles = backEnd.Profiles.Profiles.Select(x => x.Name.ModelValue).ToList();

        items.Add(Item.Section("Mapping"));
        items.Add(Cycle("Active mapping", () => mappings.GetActiveMapping()?.Name.ModelValue ?? "",
                        mappings.Mappings.Select(m => m.Name.ModelValue).ToList(),
                        n => mappings.TryGetMapping(n, out var m) && m != null && mappings.SetActiveMapping(m)));
        if (active != null)
        {
            foreach (var g in active.IndividualMappings.ToList())
                items.Add(Cycle($"{g.DeviceGroup} uses", () => g.Profile.Name.ModelValue, profiles,
                                n => { if (backEnd.Profiles.TryGetProfile(n, out var pr) && pr != null) { g.Profile = pr; return true; } return false; }));
            foreach (var g in active.DeviceGroupsStillUnmapped.ToList())
                items.Add(new Item { Label = $"Map {g}", Get = () => "not mapped",
                                     Activate = () => active.TryAddMapping(g, DefaultOrFirst().Name.ModelValue) });
        }
        return items;
    }

    public List<Item> SettingsItems(Action<string> say) => StartupItems(say).Concat(new List<Item>
    {
        Item.Section("Raw Accel 1.7"),
        new Item
        {
            Label = "Import 1.7 curve",
            Get = () => "",
            Activate = () =>
            {
                var file = Legacy17Importer.FindSettingsFile();
                if (file == null) { say("NO RAW ACCEL 1.7 SETTINGS.JSON FOUND"); return; }
                var notes = Legacy17Importer.ImportInto(Profile, file);
                say(notes.Count == 0 ? "LOADED THE 1.7 CURVE" : "LOADED WITH NOTES: " + string.Join("; ", notes));
            },
        },
        Item.Section("Backup"),
        new Item { Label = "Export backup", Get = () => "", Activate = () => say(ExportBackup()) },
        new Item
        {
            Label = "Restore latest backup",
            Get = () => Backup.List().FirstOrDefault() is { } f ? f.LastWriteTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "none yet",
            Activate = () => say(RestoreBackup(null)),
        },
        new Item { Label = "Open backup folder", Get = () => "", Activate = () => say(OpenBackupFolder()) },
        Item.Section("About"),
        new Item
        {
            Label = "Update",
            Get = () => UpdateVersion() is { } v ? $"install {v}" : "up to date",
            Activate = () => { if (UpdateVersion() != null) InstallUpdate(); else Say("NOTHING NEWER FOUND"); },
        },
        new Item { Label = "Version", Get = () => typeof(Engine).Assembly.GetName().Version?.ToString(3) ?? "" },
        new Item { Label = "Based on", Get = () => "Raw Accel 1.7.1 (MIT license)" },
        new Item { Label = "Open settings folder", Get = () => "", Activate = () => Say(OpenFolder(Paths.DataDirectory)) },
    }).ToList();

    // ------------------------------------------------------------------ sign-in

    /// <summary>Kept for the uninstall hook and older callers; see <see cref="SignIn"/>.</summary>
    public static bool ApplyAtSignIn
    {
        get => SignIn.Enabled;
        set => SignIn.Enabled = value;
    }

    /// <summary>Other things that start Raw Accel with Windows (looked up once, in the background).</summary>
    private Task<IReadOnlyList<string>>? otherStartup;

    public IReadOnlyList<string>? OtherStartup
    {
        get
        {
            otherStartup ??= Task.Run(SignIn.OtherRawAccelAtStartup);
            return otherStartup.IsCompletedSuccessfully ? otherStartup.Result : null;
        }
    }

    /// <summary>True once the one-time "keep after restart?" question was answered.</summary>
    public bool SignInAsked
    {
        get => calc.SignInAsked;
        set { calc.SignInAsked = value; SaveCalc(); }
    }

    private List<Item> StartupItems(Action<string> say)
    {
        var items = new List<Item>
        {
            Item.Section("Startup"),
            Toggle("Start with Windows", () => SignIn.Enabled, v =>
            {
                if (v && SignIn.IsDevBuild()) say("ON, BUT THIS IS A TEST BUILD · INSTALL WITH SETUP SO IT KEEPS WORKING");
                SignIn.Enabled = v;
                return true;
            }),
            new Item { Label = "Starts", Get = () => SignIn.Exe ?? "nothing" },
        };
        if (SignIn.Problem() is { } problem)
        {
            items.Add(new Item { Label = "Problem", Get = () => problem });
            items.Add(new Item
            {
                Label = "Point it to this app",
                Get = () => "",
                Activate = () => { SignIn.Enabled = true; say(SignIn.IsDevBuild() ? "POINTED TO THIS TEST BUILD · INSTALL WITH SETUP" : "SIGN-IN NOW RUNS THIS APP"); },
            });
        }
        if (SignIn.IsDevBuild())
            items.Add(new Item { Label = "This copy", Get = () => "test build: install with setup" });

        var others = OtherStartup;
        if (others == null)
            items.Add(new Item { Label = "Other Raw Accel at startup", Get = () => "checking…" });
        else if (others.Count == 0)
            items.Add(new Item { Label = "Other Raw Accel at startup", Get = () => "none" });
        else
        {
            foreach (var o in others) items.Add(new Item { Label = "Also starts Raw Accel", Get = () => o });
            items.Add(new Item { Label = "Fix", Get = () => "turn that one off yourself" });
        }
        return items;
    }
}
