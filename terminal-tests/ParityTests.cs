using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using userspace_backend;

namespace RawAccel.Terminal.Tests;

/// <summary>
/// Same settings in, same mouse out: an official Raw Accel 1.7 settings.json and
/// our app (import, save, reload, Apply) must end in the same driver settings and
/// the same movement. Everything runs in user space; driver writes are blocked and
/// the config Apply would have sent is captured instead.
/// </summary>
[TestClass]
public class ParityTests
{
    private string dir = "";

    [TestInitialize]
    public void Init()
    {
        dir = Path.Combine(Path.GetTempPath(), "rawaccel-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ".legacy-imported"), "test");
        Environment.SetEnvironmentVariable("RAWACCEL_DATA_DIR", dir);
        NoDriverWritesActivator.Last = null;
    }

    [TestCleanup]
    public void Cleanup()
    {
        Environment.SetEnvironmentVariable("RAWACCEL_DATA_DIR", null);
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    private static Engine Compose()
    {
        var (services, _) = Program.Compose(quiet: true, noDriver: true);
        Assert.IsInstanceOfType(services.GetRequiredService<IDriverConfigActivator>(), typeof(NoDriverWritesActivator));
        return new Engine(services);
    }

    private static JsonObject Args(string mode, bool gain, string capMode = "output") => new()
    {
        ["mode"] = mode, ["Gain / Velocity"] = gain,
        ["inputOffset"] = mode is "natural" or "classic" ? 7.5 : 0.0, ["outputOffset"] = mode == "power" ? 0.2 : 0.0,
        ["acceleration"] = 0.0123456789, ["decayRate"] = 0.1, ["gamma"] = 1.3, ["motivity"] = 1.6,
        ["exponentClassic"] = 2.4, ["scale"] = 0.9, ["exponentPower"] = 0.25, ["limit"] = 1.7,
        ["syncSpeed"] = 12.0, ["smooth"] = 0.4, ["Cap / Jump"] = new JsonObject { ["x"] = 18.0, ["y"] = 1.8 },
        ["Cap mode"] = capMode, ["data"] = new JsonArray(),
    };

    private static JsonObject Official(string mode, bool gain, bool whole, bool fancy) => new()
    {
        ["version"] = "1.7.0",
        ["defaultDeviceConfig"] = new JsonObject
        {
            ["disable"] = false, ["Use constant time interval based on polling rate"] = false,
            ["DPI (normalizes input speed unit: counts/ms -> in/s)"] = 0,
            ["Polling rate Hz (keep at 0 for automatic adjustment)"] = 0,
        },
        ["profiles"] = new JsonArray(new JsonObject
        {
            ["name"] = "default",
            ["Stretches domain for horizontal vs vertical inputs"] = new JsonObject { ["x"] = fancy ? 1.2 : 1.0, ["y"] = fancy ? 0.8 : 1.0 },
            ["Stretches accel range for horizontal vs vertical inputs"] = new JsonObject { ["x"] = 1.0, ["y"] = fancy ? 0.7 : 1.0 },
            ["Whole or horizontal accel parameters"] = Args(mode, gain),
            ["Vertical accel parameters"] = Args(mode, gain),
            ["Input speed calculation parameters"] = new JsonObject
            {
                ["Whole/combined accel (set false for 'by component' mode)"] = whole,
                ["lpNorm"] = fancy ? 3.0 : 2.0,
                ["Time in ms after which an input is weighted at half its original value."] = fancy ? 4.0 : 0.0,
                ["Time in ms after which scale is weighted at half its original value."] = fancy ? 3.0 : 0.0,
                ["Time in ms after which an output is weighted at half its original value."] = fancy ? 2.0 : 0.0,
            },
            ["Output DPI"] = fancy ? 1250.0 : 1000.0,
            ["Y/X output DPI ratio (vertical sens multiplier)"] = fancy ? 0.9 : 1.0,
            ["L/R output DPI ratio (left sens multiplier)"] = fancy ? 1.1 : 1.0,
            ["U/D output DPI ratio (up sens multiplier)"] = fancy ? 0.95 : 1.0,
            ["Degrees of rotation"] = fancy ? 3.0 : 0.0,
            ["Degrees of angle snapping"] = fancy ? 2.0 : 0.0,
            ["Input Speed Cap"] = fancy ? 90.0 : 0.0,
        }),
        ["devices"] = new JsonArray(),
    };

    private static void AssertSameMovement(Profile expected, Profile actual, string what)
    {
        var a = new ManagedAccel(expected);
        var b = new ManagedAccel(actual);
        foreach (double time in new[] { 1.0, 0.5, 0.25, 0.125, 8.0 })
            foreach (double angle in new[] { 0.0, 30, 45, 90, 135, 180, 225, 270, 315 })
                foreach (double speed in new[] { 1.0, 6, 14, 25, 40, 80, 150 })
                {
                    double counts = speed * time, rad = angle * Math.PI / 180;
                    double x = counts * Math.Cos(rad), y = counts * Math.Sin(rad);
                    var e = a.Accelerate(x, y, 1, time);
                    var r = b.Accelerate(x, y, 1, time);
                    Assert.AreEqual(e.Item1, r.Item1, 1e-9, $"{what}: X at {speed} c/ms, {angle} deg, {time} ms");
                    Assert.AreEqual(e.Item2, r.Item2, 1e-9, $"{what}: Y at {speed} c/ms, {angle} deg, {time} ms");
                }
    }

    /// <summary>Import the file, save, reload as a new start, Apply: the profile the driver would get.</summary>
    private (DriverConfig Config, List<string> Notes) ThroughOurApp(JsonObject official)
    {
        var file = Path.Combine(dir, "official.json");
        File.WriteAllText(file, official.ToJsonString());
        var engine = Compose();
        var notes = Legacy17Importer.ImportInto(engine.Profile, file);
        engine.Apply();                       // blocked driver write; saves the settings files
        var again = Compose();
        NoDriverWritesActivator.Last = null;
        again.Apply();
        Assert.IsNotNull(NoDriverWritesActivator.Last, "Apply built a driver config");
        return (NoDriverWritesActivator.Last!, notes);
    }

    private static IEnumerable<object[]> Cases()
    {
        foreach (var mode in new[] { "noaccel", "natural", "classic", "power", "jump", "synchronous" })
            foreach (bool gain in new[] { true, false })
                foreach (bool whole in new[] { true, false })
                    foreach (bool fancy in new[] { false, true })
                        yield return new object[] { mode, gain, whole, fancy };
    }

    [DataTestMethod]
    [DynamicData(nameof(Cases), DynamicDataSourceType.Method)]
    public void OfficialSettings_MoveTheMouseTheSameInOurApp(string mode, bool gain, bool whole, bool fancy)
    {
        var official = Official(mode, gain, whole, fancy);
        var expected = JsonConvert.DeserializeObject<Profile>(official["profiles"]![0]!.ToJsonString())!;
        var (config, notes) = ThroughOurApp(official);
        Assert.AreEqual(0, notes.Count, string.Join("; ", notes));
        Assert.AreEqual(1, config.profiles.Count);
        var actual = config.profiles[0];
        Assert.AreEqual(whole, actual.inputSpeedArgs.combineMagnitudes, "whole / by component");
        AssertSameMovement(expected, actual, $"{mode} gain={gain} whole={whole} fancy={fancy}");
        Assert.IsNull(config.Errors(), "the official validator accepts it");
    }

    /// <summary>The preview must see the mode: without it this test could not catch the by-component bug.</summary>
    [TestMethod]
    public void Preview_TellsWholeAndByComponentApart()
    {
        var p = JsonConvert.DeserializeObject<Profile>(Official("natural", true, false, false)["profiles"]![0]!.ToJsonString())!;
        p.argsY = new Profile().argsY;   // noaccel
        var r = new ManagedAccel(p).Accelerate(0, 40, 1, 1);
        Assert.AreEqual(40, r.Item2, 1e-9, "by component with no vertical curve: vertical is unchanged");
    }

    [TestMethod]
    public void NewProfile_IsWholeLikeTheOfficialDefault()
    {
        var engine = Compose();
        engine.NewProfile("fresh");
        var p = engine.Profile.CurrentValidatedDriverProfile;
        Assert.IsTrue(p.inputSpeedArgs.combineMagnitudes);
        AssertSameMovement(new Profile(), p, "a new profile with the curve off");
    }

    /// <summary>Picking a curve in a new profile starts from the official defaults and can be applied as is.</summary>
    [DataTestMethod]
    [DataRow("Linear", "classic")]
    [DataRow("Classic", "classic")]
    [DataRow("Power", "power")]
    [DataRow("Natural", "natural")]
    [DataRow("Jump", "jump")]
    [DataRow("Synchronous", "synchronous")]
    public void PickingACurve_StartsFromTheOfficialDefaults(string curve, string mode)
    {
        var engine = Compose();
        var row = engine.CurveItems().First(i => i.Label == "Curve");
        for (int i = 0; i < 10 && engine.CurveType != curve; i++) row.Step!(1);
        Assert.AreEqual(curve, engine.CurveType);
        engine.CurveItems().First(i => i.Label == "Gain" ).Step!(1);
        engine.Apply();
        var expected = new Profile();
        expected.argsX.mode = Enum.Parse<AccelMode>(mode);
        var actual = NoDriverWritesActivator.Last!.profiles[0];
        expected.argsX.gain = actual.argsX.gain;
        AssertSameMovement(expected, actual, curve);
    }

    [TestMethod]
    public void Devices_UseAutomaticRateAndTheOfficialTimeLimits()
    {
        var (config, _) = ThroughOurApp(Official("natural", true, true, false));
        var d = DriverConfig.GetDefault().defaultDeviceConfig;
        Assert.AreEqual(0, d.pollingRate);
        foreach (var device in config.devices)
        {
            Assert.AreEqual(0, device.config.pollingRate, device.name + ": 0 = automatic");
            Assert.AreEqual(d.minimumTime, device.config.minimumTime, 1e-12, device.name);
            Assert.AreEqual(d.maximumTime, device.config.maximumTime, 1e-12, device.name);
            Assert.AreEqual(d.pollTimeLock, device.config.pollTimeLock);
            Assert.AreEqual(d.setExtraInfo, device.config.setExtraInfo);
            // 0 (no normalization) and 1000 are the same factor in the driver: 1000 / dpi.
            Assert.IsTrue(device.config.dpi is 0 or 1000, device.name);
        }
    }

    [TestMethod]
    public void InvalidSettings_AreNeverSentToTheDriver()
    {
        var engine = Compose();
        Legacy17Importer.ImportInto(engine.Profile, WriteOfficial("natural"));
        engine.CurveItems().First(i => i.Label == "Limit").Set!("-1");
        NoDriverWritesActivator.Last = null;
        Assert.ThrowsException<InvalidOperationException>(() => engine.Apply());
        Assert.IsNull(NoDriverWritesActivator.Last, "nothing was sent");
    }

    [TestMethod]
    public void Import_SaysWhatItCannotCarryOver()
    {
        var official = Official("classic", true, true, false);
        official["profiles"]![0]!["Whole or horizontal accel parameters"] = Args("classic", true, "in_out");
        Assert.IsTrue(Notes(official).Any(n => n.Contains("cap")));

        official = Official("natural", true, false, false);
        official["profiles"]![0]!["Vertical accel parameters"]!["limit"] = 2.5;
        Assert.IsTrue(Notes(official).Any(n => n.Contains("vertical")));

        official = Official("natural", true, true, false);
        official["defaultDeviceConfig"]!["DPI (normalizes input speed unit: counts/ms -> in/s)"] = 1600;
        Assert.IsTrue(Notes(official).Any(n => n.Contains("DPI")));
    }

    private List<string> Notes(JsonObject official)
    {
        var file = Path.Combine(dir, "n.json");
        File.WriteAllText(file, official.ToJsonString());
        return Legacy17Importer.ImportInto(Compose().Profile, file);
    }

    private string WriteOfficial(string mode)
    {
        var file = Path.Combine(dir, "o.json");
        File.WriteAllText(file, Official(mode, true, true, false).ToJsonString());
        return file;
    }

    // ------------------------------------------------------------------ settings written by 1.7.12 and older

    private const string OldDefault = """
        {"Name":"Default","OutputDPI":1000,"YXRatio":1,"Acceleration":{"FormulaType":"Natural","DecayRate":0.1,"InputOffset":10,"Limit":1.7,"Type":"Formula","Gain":true,
        "Anisotropy":{"Domain":{"X":1,"Y":1},"Range":{"X":1,"Y":1},"LPNorm":2,"CombineXYComponents":false},"Coalescion":{"InputSmoothingHalfLife":0,"ScaleSmoothingHalfLife":0}},
        "Hidden":{"RotationDegrees":0,"AngleSnappingDegrees":0,"LeftRightRatio":1,"UpDownRatio":1,"SpeedCap":0,"OutputSmoothingHalfLife":0}}
        """;

    private void WriteOldInstall()
    {
        Directory.CreateDirectory(Path.Combine(dir, "profiles"));
        File.WriteAllText(Path.Combine(dir, "profiles", "Default.json"), OldDefault);
        File.WriteAllText(Path.Combine(dir, "devices.json"), """[{"Name":"Mouse","HWID":"HID\\VID_0001&PID_0002","DPI":1000,"PollingRate":1000,"DeviceGroup":"Default"}]""");
        File.WriteAllText(Path.Combine(dir, "mappings.json"), """{"Mappings":[{"Name":"Default","GroupsToProfiles":{"Default":"Default"}}],"ActiveMappingIndex":0}""");
    }

    [TestMethod]
    public void OldInstall_IsRepairedOnceAndLaterChoicesStay()
    {
        WriteOldInstall();
        var engine = Compose();
        Assert.IsTrue(engine.Profile.CurrentValidatedDriverProfile.inputSpeedArgs.combineMagnitudes);
        Assert.AreEqual("Natural", engine.CurveType, "the curve itself is kept");
        var mouse = engine.BackEnd.Devices.Elements.First(d => d.Name.ModelValue == "Mouse");
        Assert.AreEqual(0, mouse.PollRate.ModelValue);
        Assert.IsFalse(engine.Pending);

        mouse.PollRate.InterfaceValue = "2000";
        Assert.IsTrue(mouse.PollRate.TryUpdateFromInterface());
        engine.Apply();
        var again = Compose();
        Assert.AreEqual(2000, again.BackEnd.Devices.Elements.First(d => d.Name.ModelValue == "Mouse").PollRate.ModelValue, "a later choice is kept");
        Assert.IsTrue(again.Profile.CurrentValidatedDriverProfile.inputSpeedArgs.combineMagnitudes);
    }

    [TestMethod]
    public void OldDraftBackupAndShareCode_AreRepairedToo()
    {
        // Draft without a version.
        var draft = new JsonObject { ["Profiles"] = new JsonObject { ["Default"] = OldDefault } };
        File.WriteAllText(Path.Combine(dir, "draft.json"), draft.ToJsonString());
        var engine = Compose();
        engine.RestoreDraft();
        Assert.AreEqual("Natural", engine.CurveType);
        Assert.IsTrue(engine.Profile.CurrentValidatedDriverProfile.inputSpeedArgs.combineMagnitudes, "draft");

        // Backup version 1.
        var backup = new JsonObject { ["Format"] = Backup.FormatName, ["Version"] = 1, ["Profiles"] = new JsonObject { ["Default"] = OldDefault },
            ["Devices"] = """[{"Name":"Mouse","HWID":"HID\\VID_0001&PID_0002","DPI":1000,"PollingRate":1000,"DeviceGroup":"Default"}]""" };
        var file = Path.Combine(dir, "b.json");
        File.WriteAllText(file, backup.ToJsonString());
        StringAssert.Contains(engine.RestoreBackup(file), "RESTORED");
        Assert.IsTrue(engine.Profile.CurrentValidatedDriverProfile.inputSpeedArgs.combineMagnitudes, "backup");
        Assert.AreEqual(0, engine.BackEnd.Devices.Elements.First(d => d.Name.ModelValue == "Mouse").PollRate.ModelValue, "backup device");

        // Share code from 1.7.6 - 1.7.12.
        using var buffer = new MemoryStream();
        using (var z = new System.IO.Compression.DeflateStream(buffer, System.IO.Compression.CompressionLevel.Optimal))
            z.Write(System.Text.Encoding.UTF8.GetBytes(OldDefault));
        string code = "RA1-" + Convert.ToBase64String(buffer.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        StringAssert.Contains(engine.PasteShareCode(code), "LOADED INTO");
        Assert.IsTrue(engine.Profile.CurrentValidatedDriverProfile.inputSpeedArgs.combineMagnitudes, "share code");
        StringAssert.StartsWith(engine.ShareCode(), "RA2-");
    }
}
