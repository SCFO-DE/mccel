using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using userspace_backend;

namespace RawAccel.Terminal.Tests;

/// <summary>Backups, changed-tab markers and mouse matching. Temp folders only; no Apply.</summary>
[TestClass]
public class BackupAndMarkerTests
{
    private string dir = "", backups = "";
    private Engine engine = null!;

    private Engine Compose()
    {
        var (services, _) = Program.Compose(quiet: true, noDriver: true);
        Assert.IsInstanceOfType(services.GetRequiredService<IDriverConfigActivator>(), typeof(NoDriverWritesActivator));
        return new Engine(services);
    }

    [TestInitialize]
    public void Init()
    {
        dir = Path.Combine(Path.GetTempPath(), "rawaccel-tests-" + Guid.NewGuid().ToString("N"));
        backups = Path.Combine(dir, "backups");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ".legacy-imported"), "test");
        Environment.SetEnvironmentVariable("RAWACCEL_DATA_DIR", dir);
        Environment.SetEnvironmentVariable("RAWACCEL_BACKUP_DIR", backups);
        engine = Compose();
    }

    [TestCleanup]
    public void Cleanup()
    {
        Environment.SetEnvironmentVariable("RAWACCEL_DATA_DIR", null);
        Environment.SetEnvironmentVariable("RAWACCEL_BACKUP_DIR", null);
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    private Item Row(Engine e, string label) =>
        e.CurveItems().Concat(e.ToolItems()).First(i => !i.Header && string.Equals(i.Label, label, StringComparison.OrdinalIgnoreCase));

    [TestMethod]
    public void Backup_ExportThenRestoreBringsEverythingBackAsUnapplied()
    {
        engine.NewProfile("valo");
        Row(engine, "Sensitivity").Set!("0.9");
        Row(engine, "Game sensitivity").Set!("0.31");
        StringAssert.Contains(engine.ExportBackup(), "BACKUP SAVED");
        Assert.AreEqual(1, Backup.List().Count);

        // A fresh install (another empty settings folder): only the default profile.
        var fresh = Path.Combine(dir, "fresh");
        Directory.CreateDirectory(fresh);
        File.WriteAllText(Path.Combine(fresh, ".legacy-imported"), "test");
        Environment.SetEnvironmentVariable("RAWACCEL_DATA_DIR", fresh);
        var next = Compose();
        Assert.AreNotEqual("0.31", Row(next, "Game sensitivity").Get());
        CollectionAssert.DoesNotContain(next.ProfileNames.ToList(), "valo");

        StringAssert.Contains(next.RestoreBackup(null), "RESTORED THE BACKUP");
        Assert.IsTrue(next.Pending, "restored = unapplied until A");
        CollectionAssert.Contains(next.ProfileNames.ToList(), "valo");
        next.SelectProfile("valo");
        Assert.AreEqual("0.9", Row(next, "Sensitivity").Get());
        Assert.AreEqual("0.31", Row(next, "Game sensitivity").Get());
    }

    [TestMethod]
    public void Backup_MissingOrWrongFileIsRefused()
    {
        StringAssert.Contains(engine.RestoreBackup(null), "NO BACKUP FOUND");
        Directory.CreateDirectory(backups);
        File.WriteAllText(Path.Combine(backups, "RawAccel-backup-x.json"), "{\"Format\":\"something else\"}");
        StringAssert.Contains(engine.RestoreBackup(null), "not an mccel backup");
    }

    [TestMethod]
    public void Backup_MadeBeforeTheRenameStillRestores()
    {
        engine.NewProfile("old");
        StringAssert.Contains(engine.ExportBackup(), "BACKUP SAVED");
        var file = Backup.List()[0].FullName;
        File.WriteAllText(file, File.ReadAllText(file).Replace("\"mccel-backup\"", "\"rawaccel-noiz-backup\""));
        StringAssert.Contains(File.ReadAllText(file), "rawaccel-noiz-backup");
        StringAssert.Contains(engine.RestoreBackup(null), "RESTORED THE BACKUP");
    }

    [TestMethod]
    public void Rename_OldSettingsFolderIsCopiedNotMoved()
    {
        string from = Path.Combine(dir, "old"), to = Path.Combine(dir, "new");
        Directory.CreateDirectory(Path.Combine(from, "profiles"));
        File.WriteAllText(Path.Combine(from, "profiles", "Default.json"), "{}");
        File.WriteAllText(Path.Combine(from, "update-source.txt"), "C:\\old builds");
        Brand.CopyFolder(from, to);
        Assert.IsTrue(File.Exists(Path.Combine(to, "profiles", "Default.json")));
        Assert.IsFalse(File.Exists(Path.Combine(to, "update-source.txt")), "it pointed at old test builds");
        Assert.IsTrue(File.Exists(Path.Combine(from, "profiles", "Default.json")), "the old folder stays as it was");
        Assert.IsFalse(Directory.Exists(to + ".copying"));
    }

    [TestMethod]
    public void ChangedAreas_FollowWhatChanged()
    {
        Assert.AreEqual(0, engine.ChangedAreas().Count);
        Row(engine, "Sensitivity").Set!("1.2");
        CollectionAssert.AreEquivalent(new[] { "Profiles" }, engine.ChangedAreas().ToList());
    }

    [DataTestMethod]
    [DataRow(@"HID\VID_046D&PID_C539&MI_01&Col01", "VID_046D&PID_C539")]
    [DataRow(@"\\?\HID#vid_046d&pid_c539&mi_01#8&2b5ca0b&0&0000#{378de44c-56ef-11d1-bc8c-00a0c91405dd}", "VID_046D&PID_C539")]
    [DataRow("no ids here", null)]
    public void VidPid_MatchesHardwareIdsAndDevicePaths(string text, string? expected)
    {
        Assert.AreEqual(expected, RawMouse.VidPid(text));
    }

    [TestMethod]
    public void HzTestOutput_IsParsedPerMouse()
    {
        var r = HzTest.ParseOutput("VID_046D&PID_C54F 998\r\nvid_31e3&pid_1322 125\nnoise\nVID_046D&PID_C54F 1003\n");
        Assert.AreEqual(1003, r["VID_046D&PID_C54F"], "highest reading per mouse");
        Assert.AreEqual(125, r["VID_31E3&PID_1322"]);
        Assert.AreEqual(2, r.Count);
    }

    [TestMethod]
    public void Devices_ShowTheTestedRateAndUseIt()
    {
        var device = engine.BackEnd.Devices.Elements.FirstOrDefault();   // its rows come first on the page
        if (device == null || RawMouse.VidPid(device.HardwareID.ModelValue) == null) Assert.Inconclusive("no HID mouse listed first on this machine");
        engine.ShowAllDevices = true;
        var rows = engine.DeviceItems();
        Assert.IsFalse(rows.Any(i => i.Label == "Tested rate"), "only once it was tested");

        engine.TestedHz[RawMouse.VidPid(device!.HardwareID.ModelValue)!] = 1002;
        rows = engine.DeviceItems();
        Assert.AreEqual("1000 hz", rows.First(i => i.Label == "Tested rate").Get());
        rows.First(i => i.Label == "Use tested rate").Activate!();
        Assert.AreEqual(1000, device.PollRate.ModelValue);
    }

    [TestMethod]
    public void Snap_RoundsToStandardRates()
    {
        Assert.AreEqual(1000, PollMeter.Snap(1043));
        Assert.AreEqual(8000, PollMeter.Snap(7600));
        Assert.AreEqual(700, PollMeter.Snap(700));
        Assert.AreEqual(0, PollMeter.Snap(0));
    }
}
