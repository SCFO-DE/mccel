using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using userspace_backend;

namespace RawAccel.Terminal.Tests;

/// <summary>
/// Opening starts it, changes go out by themselves, the indicator tells the truth.
/// Driver writes are blocked; NoDriverWritesActivator.Last is what would be sent.
/// </summary>
[TestClass]
public class RunningTests
{
    private string dir = "";
    private Engine engine = null!;
    private Ui ui = null!;

    [TestInitialize]
    public void Init()
    {
        dir = Path.Combine(Path.GetTempPath(), "rawaccel-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ".legacy-imported"), "test");
        Environment.SetEnvironmentVariable("RAWACCEL_DATA_DIR", dir);
        var (services, _) = Program.Compose(quiet: true, noDriver: true);
        Assert.IsInstanceOfType(services.GetRequiredService<IDriverConfigActivator>(), typeof(NoDriverWritesActivator));
        engine = new Engine(services) { SignInAsked = true };
        ui = new Ui(engine, new RawMouse());
        NoDriverWritesActivator.Last = null;
        NoDriverWritesActivator.Active = "";
    }

    [TestCleanup]
    public void Cleanup()
    {
        Environment.SetEnvironmentVariable("RAWACCEL_DATA_DIR", null);
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    private string Screen() => ui.Snapshot("curve", 160, 50);
    private static DateTime Later => DateTime.Now.AddSeconds(2);

    [TestMethod]
    public void Opening_StartsItWithoutAnyKey()
    {
        Assert.IsFalse(Screen().Contains("● RUNNING"));
        ui.Script("!F24");                    // any input marks it due, like opening does
        Assert.IsTrue(ui.ApplyIfDue(Later));
        Assert.IsNotNull(NoDriverWritesActivator.Last, "sent although nothing was changed");
        StringAssert.Contains(Screen(), "● RUNNING");
    }

    [TestMethod]
    public void AChange_GoesOutByItself_ButOnlyAfterAPause()
    {
        ui.Script("A");
        NoDriverWritesActivator.Last = null;
        ui.Script("sens 1.4");
        Assert.IsFalse(ui.ApplyIfDue(DateTime.Now), "still typing");
        Assert.IsNull(NoDriverWritesActivator.Last);
        Assert.IsTrue(ui.ApplyIfDue(Later));
        Assert.AreEqual(1400, NoDriverWritesActivator.Last!.profiles[0].outputDPI);
        Assert.IsFalse(engine.Pending);

        NoDriverWritesActivator.Last = null;
        ui.Script("tools;curve");             // looking around changes nothing
        ui.ApplyIfDue(Later);
        Assert.IsNull(NoDriverWritesActivator.Last);
    }

    [TestMethod]
    public void NothingIsSentWhileAValueIsBeingTyped()
    {
        ui.Script("A");
        NoDriverWritesActivator.Last = null;
        ui.Script("@>SENSITIVITY;~1");
        Assert.IsFalse(ui.ApplyIfDue(Later));
        ui.Script("~.6;!Enter");
        Assert.IsTrue(ui.ApplyIfDue(Later));
        Assert.AreEqual(1600, NoDriverWritesActivator.Last!.profiles[0].outputDPI);
    }

    [TestMethod]
    public void AnInvalidValue_IsNotSentAndSaysSo_AndDGoesBack()
    {
        ui.Script("curve natural;A");
        NoDriverWritesActivator.Last = null;
        ui.Script("limit -1");
        ui.ApplyIfDue(Later);
        Assert.IsNull(NoDriverWritesActivator.Last);
        var snap = Screen();
        StringAssert.Contains(snap, "RUNNING THE OLD VALUES");
        StringAssert.Contains(snap, "LIMIT");

        ui.Script("D");
        ui.ApplyIfDue(Later);
        Assert.IsFalse(engine.Pending);
        StringAssert.Contains(Screen(), "● RUNNING");
        Assert.IsFalse(Screen().Contains("OLD VALUES"));
    }

    [TestMethod]
    public void EditsDuringAWrite_AreStillPendingAfterIt()
    {
        var job = engine.Prepare();
        engine.CurveItems().First(i => !i.Header && i.Label == "Sensitivity").Set!("1.7");
        engine.Write(job);
        engine.Commit(job);
        Assert.IsTrue(engine.Pending, "the write did not contain this edit");
        Assert.AreEqual(1000, job.Config.profiles[0].outputDPI);
    }

    [TestMethod]
    public void TheShownProfileIsTheOneThatRuns()
    {
        ui.Script("new valo;sens 0.8");
        ui.ApplyIfDue(Later);
        var sent = NoDriverWritesActivator.Last!;
        Assert.AreEqual("valo", sent.profiles.Single().name);
        Assert.AreEqual(800, sent.profiles[0].outputDPI);
        Assert.IsTrue(sent.devices.All(d => d.profile == "valo"));

        ui.Script("profile default");
        ui.ApplyIfDue(Later);
        Assert.AreEqual("Default", NoDriverWritesActivator.Last!.profiles.Single().name);
    }

    [TestMethod]
    public void Devices_ListsOnlyWhatMovedThePointer()
    {
        File.WriteAllText(Path.Combine(dir, "devices.json"), """
            [{"Name":"Mouse","HWID":"HID\\VID_046D&PID_C54F&MI_00","DPI":1000,"PollingRate":0,"DeviceGroup":"Default"},
             {"Name":"Keyboard","HWID":"HID\\VID_31E3&PID_1322&MI_03&Col03","DPI":1000,"PollingRate":0,"DeviceGroup":"Default"}]
            """);
        Engine Fresh() => new(Program.Compose(quiet: true, noDriver: true).Item1);
        static List<string> Names(Engine e) => e.DeviceItems().Where(i => i.Header).Select(i => i.Label).ToList();

        var e1 = Fresh();
        Assert.IsTrue(e1.DeviceItems().Any(i => i.Label == "Move your mouse to list it"));
        e1.MovedMice = () => new[] { "VID_046D&PID_C54F" };
        CollectionAssert.Contains(Names(e1), "Mouse");
        CollectionAssert.DoesNotContain(Names(e1), "Keyboard");
        CollectionAssert.Contains(Names(Fresh()), "Mouse", "remembered");

        e1.ShowAllDevices = true;
        CollectionAssert.Contains(Names(e1), "Keyboard");
        foreach (var gone in new[] { "Group", "Add group", "Active mapping", "New mapping", "Hardware id" })
            Assert.IsFalse(e1.DeviceItems().Any(i => i.Label == gone), gone);
    }

    [TestMethod]
    public void NoOldNamesOnAnyPage()
    {
        foreach (var page in new[] { "curve", "profiles", "devices", "tools" })
        {
            ui.Script(page);
            var snap = Screen();
            Assert.IsFalse(snap.Contains("NOIZ") || snap.Contains("TERMINAL") || snap.Contains("ADVANCED"), page);
        }
    }

    [TestMethod]
    public void Status_SaysWhatTheDriverReallyHolds()
    {
        ui.Script("A");
        ui.CheckDriverNow();
        StringAssert.Contains(Screen(), "● RUNNING");

        NoDriverWritesActivator.Active = "";              // somebody stopped it
        ui.CheckDriverNow();
        StringAssert.Contains(Screen(), "● OFF");
        ui.Script("A");
        ui.CheckDriverNow();
        StringAssert.Contains(Screen(), "● RUNNING");

        NoDriverWritesActivator.Active = "{\"other\":1}";  // the official app applied
        ui.CheckDriverNow();
        StringAssert.Contains(Screen(), "ANOTHER APP TOOK OVER");
        Assert.IsFalse(Screen().Contains("● RUNNING"));
        ui.Script("A");
        ui.CheckDriverNow();
        StringAssert.Contains(Screen(), "● RUNNING");
    }

    [TestMethod]
    public void Chart_RoundNumbersAndALineWithoutAJumpAtTheEnd()
    {
        CollectionAssert.AreEqual(new[] { 1.0, 1.2, 1.4, 1.6 }, Chart.Ticks(0.95, 1.71, 6));
        CollectionAssert.AreEqual(new[] { 0.0, 100, 200, 300 }, Chart.Ticks(0, 350, 6));
        CollectionAssert.AreEqual(new[] { 0.6, 0.8, 1.0, 1.2, 1.4 }, Chart.Ticks(0.5, 1.5, 6));
        Assert.IsFalse(double.IsNegative(Chart.Ticks(0, 350, 6)[0]), "not -0");
        foreach (var (a, b) in new[] { (10, 9), (10, 8), (3, 7), (0, 0) })
        {
            const int steps = 21;
            Assert.AreEqual(a, Chart.Between(a, b, 0, steps));
            Assert.AreEqual(b, Chart.Between(a, b, steps, steps));
            for (int k = 0; k <= steps; k++)
                Assert.IsTrue(Math.Abs(Chart.Between(a, b, k, steps) - (a + (b - a) * (double)k / steps)) <= 0.5 + 1e-9);
        }
    }

    [TestMethod]
    public void ThereIsNoPause()
    {
        ui.Script("A");
        string active = NoDriverWritesActivator.Active;
        ui.Script("P");
        ui.Script("pause");
        Assert.AreEqual(active, NoDriverWritesActivator.Active, "P and :pause leave the driver alone");
        ui.CheckDriverNow();
        StringAssert.Contains(Screen(), "● RUNNING");
        Assert.IsFalse(Screen().Contains("PAUSED") || Screen().Contains("P PAUSE"));
    }

    [TestMethod]
    public void StoppedFromOutside_TheChartShowsTheRawMouse()
    {
        ui.Script("A");
        ui.Script("sens 1.3");
        ui.ApplyIfDue(Later);
        ui.CheckDriverNow();
        Assert.IsTrue(ui.ChartCurves().Main.All(p => p.Y > 1.2), "running: the dot is on the curve");

        NoDriverWritesActivator.Active = "";
        ui.CheckDriverNow();
        Assert.IsTrue(ui.ChartCurves().Main.All(p => p.Y == 1.0), "the dot's line is the raw mouse");
        Assert.IsNotNull(ui.ChartCurves().Dashed);
        StringAssert.Contains(Screen(), "RAW, DASHED = YOUR CURVE");
    }

    [TestMethod]
    public void Help_OpensAndAnyKeyCloses()
    {
        ui.Script("help");
        StringAssert.Contains(Screen(), "ANY KEY CLOSES");
        ui.Script("x");
        Assert.IsFalse(Screen().Contains("ANY KEY CLOSES"));
    }

    [TestMethod]
    public void Update_NothingWithoutASource()
    {
        Assert.IsNull(Updater.Check().GetAwaiter().GetResult());
        File.WriteAllText(Path.Combine(dir, "update-source.txt"), dir);
        Assert.IsNull(Updater.Check().GetAwaiter().GetResult(), "not an installed copy");
    }

    [TestMethod]
    public void Shortcuts_AreRepairedAndOthersLeftAlone()
    {
        string menu = Path.Combine(dir, "menu"), desk = Path.Combine(dir, "desk"), exe = Path.Combine(dir, "current", "mccel.exe"), other = Path.Combine(dir, "other.exe");
        foreach (var d in new[] { menu, desk, Path.GetDirectoryName(exe)! }) Directory.CreateDirectory(d);
        File.WriteAllText(exe, ""); File.WriteAllText(other, "");
        void Make(string path, string target) { dynamic sh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!; var l = sh.CreateShortcut(path); l.TargetPath = target; l.Save(); }

        Shortcuts.Repair(menu, desk, exe);
        Assert.AreEqual(exe, Shortcuts.Target(Path.Combine(menu, Brand.Name + ".lnk")), true);
        Assert.AreEqual(0, Directory.GetFiles(desk).Length, "a missing desktop shortcut stays missing");

        File.Delete(Path.Combine(menu, Brand.Name + ".lnk"));
        Make(Path.Combine(desk, "Raw Accel.lnk"), exe);
        Make(Path.Combine(menu, "Raw Accel.lnk"), other);
        Shortcuts.Repair(menu, desk, exe);
        Assert.IsTrue(File.Exists(Path.Combine(desk, Brand.Name + ".lnk")));
        Assert.IsFalse(File.Exists(Path.Combine(desk, "Raw Accel.lnk")), "ours is renamed");
        Assert.IsTrue(File.Exists(Path.Combine(menu, "Raw Accel.lnk")), "another program's shortcut is left alone");
        Assert.IsTrue(File.Exists(Path.Combine(menu, Brand.Name + ".lnk")));
    }

    [TestMethod]
    public void MainScreen_IsOnlyTheCurve()
    {
        ui.Script("curve natural");
        var snap = Screen();
        foreach (var gone in new[] { "CM/360", "GAME SENS", "SHARE CODE", "START FROM", "INPUT LOGGER", "DPI" })
            Assert.IsFalse(snap.Contains(gone), gone);
        foreach (var kept in new[] { "SENSITIVITY", "Y/X RATIO", "CURVE", "GAIN", "DECAY RATE", "LIMIT" })
            StringAssert.Contains(snap, kept);
        ui.Script("tools");
        StringAssert.Contains(Screen(), "GAME SENSITIVITY");
        ui.Script("profiles");
        StringAssert.Contains(Screen(), "COPY SHARE CODE");
    }
}
