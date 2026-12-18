using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using userspace_backend;

namespace RawAccel.Terminal.Tests;

/// <summary>
/// Engine behaviour on a throw-away settings folder. The backend is always
/// composed with NoDriverWritesActivator, and nothing here calls Apply: these
/// tests can never reach the driver.
/// </summary>
[TestClass]
public class EngineTests
{
    private string dir = "";
    private Engine engine = null!;
    private IServiceProvider services = null!;

    [TestInitialize]
    public void Init()
    {
        dir = Path.Combine(Path.GetTempPath(), "rawaccel-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ".legacy-imported"), "test");   // never read a real 1.7 install
        Environment.SetEnvironmentVariable("RAWACCEL_DATA_DIR", dir);
        (services, _) = Program.Compose(quiet: true, noDriver: true);
        Assert.IsInstanceOfType(services.GetRequiredService<IDriverConfigActivator>(), typeof(NoDriverWritesActivator),
            "tests must never be able to write the driver");
        engine = new Engine(services) { ShowAllDevices = true };
        // Known device DPI so cm/360 has no normalization surprises.
        foreach (var d in engine.BackEnd.Devices.Elements) { d.DPI.InterfaceValue = "1000"; d.DPI.TryUpdateFromInterface(); }
    }

    [TestCleanup]
    public void Cleanup()
    {
        Environment.SetEnvironmentVariable("RAWACCEL_DATA_DIR", null);
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    private Item Row(string label) =>
        engine.CurveItems().Concat(engine.ToolItems()).Concat(engine.DeviceItems()).First(i => !i.Header && string.Equals(i.Label, label, StringComparison.OrdinalIgnoreCase));

    private void SetRow(string label, string value) => Assert.IsTrue(Row(label).Set!(value), $"{label} = {value}");

    private void StepTo(string label, string value)
    {
        var item = Row(label);
        for (int i = 0; i < 20 && !string.Equals(item.Get(), value, StringComparison.OrdinalIgnoreCase); i++)
        {
            item.Step!(1);
            item = Row(label);
        }
        Assert.AreEqual(value, item.Get(), true);
    }

    // ------------------------------------------------------------------ share codes

    [TestMethod]
    public void ShareCode_RoundTripsIntoAnotherProfile()
    {
        SetRow("Sensitivity", "1.37");
        StepTo("Curve", "Classic");
        string code = engine.ShareCode();
        StringAssert.StartsWith(code, "RA2-");

        engine.NewProfile("mate");
        Assert.AreEqual("mate", engine.Profile.Name.ModelValue);
        Assert.AreNotEqual("1.37", Row("Sensitivity").Get());

        StringAssert.Contains(engine.PasteShareCode(code), "LOADED");
        Assert.AreEqual("mate", engine.Profile.Name.ModelValue, "the name stays");
        Assert.AreEqual("1.37", Row("Sensitivity").Get());
        Assert.AreEqual("Classic", engine.CurveType);
    }

    [TestMethod]
    public void ShareCode_BrokenOrMissingIsRefused()
    {
        StringAssert.Contains(engine.PasteShareCode("RA1-not-a-code"), "BROKEN");
        StringAssert.Contains(engine.PasteShareCode("hello"), "NO SHARE CODE");
    }

    // ------------------------------------------------------------------ undo

    [TestMethod]
    public void Undo_StepsBackOneEditAtATime()
    {
        string start = Row("Sensitivity").Get();
        engine.Checkpoint(); SetRow("Sensitivity", "1.2");
        engine.Checkpoint(); SetRow("Sensitivity", "1.4");

        Assert.IsTrue(engine.Undo());
        Assert.AreEqual("1.2", Row("Sensitivity").Get());
        Assert.IsTrue(engine.Undo());
        Assert.AreEqual(start, Row("Sensitivity").Get());
        Assert.IsFalse(engine.Undo(), "nothing left");
    }

    [TestMethod]
    public void Undo_BringsBackADeletedProfile()
    {
        engine.NewProfile("valo");
        SetRow("Sensitivity", "0.8");
        engine.Checkpoint();
        StringAssert.Contains(engine.DeleteProfile(), "DELETED");
        CollectionAssert.DoesNotContain(engine.ProfileNames.ToList(), "valo");

        Assert.IsTrue(engine.Undo());
        CollectionAssert.Contains(engine.ProfileNames.ToList(), "valo");
        engine.SelectProfile("valo");
        Assert.AreEqual("0.8", Row("Sensitivity").Get());
    }

    // ------------------------------------------------------------------ profile manager

    [TestMethod]
    public void Profiles_CopyRenameDelete()
    {
        SetRow("Sensitivity", "1.1");
        StringAssert.Contains(engine.CopyProfile("copy"), "COPIED");
        Assert.AreEqual("copy", engine.Profile.Name.ModelValue);
        Assert.AreEqual("1.1", Row("Sensitivity").Get(), "copy keeps the values");

        StringAssert.Contains(engine.RenameProfile("renamed"), "RENAMED");
        Assert.AreEqual("renamed", engine.Profile.Name.ModelValue);
        StringAssert.Contains(engine.RenameProfile("Default"), "TAKEN");

        StringAssert.Contains(engine.DeleteProfile(), "DELETED");
        CollectionAssert.DoesNotContain(engine.ProfileNames.ToList(), "renamed");
    }

    [TestMethod]
    public void Profiles_DefaultCannotBeRenamedOrDeleted()
    {
        engine.SelectProfile("Default");
        StringAssert.Contains(engine.RenameProfile("x"), "KEEPS ITS NAME");
        StringAssert.Contains(engine.DeleteProfile(), "CAN'T BE DELETED");
        StringAssert.Contains(engine.NewProfile("Default"), "ALREADY EXISTS");
    }

    // ------------------------------------------------------------------ cm/360 and converter

    [TestMethod]
    public void Cm360_MatchesTheFormulaWithoutAcceleration()
    {
        StepTo("Curve", "Off");
        SetRow("Sensitivity", "1");
        StepTo("Game", "Valorant");
        SetRow("Game sensitivity", "0.4");
        SetRow("Mouse DPI", "800");
        // 360 / (0.07 × 0.4 × 800 counts per inch) inches → cm
        double expected = 360 / (0.07 * 0.4 * 800) * 2.54;
        Assert.AreEqual(expected, engine.Cm360(0), 1e-6);
        Assert.AreEqual(expected, engine.Cm360(75), 1e-6, "no acceleration: same at every speed");

        SetRow("Sensitivity", "2");
        Assert.IsTrue(engine.Points().All(p => Math.Abs(p.Y - 2) < 1e-9), "the chart follows the sensitivity at once");
        Assert.AreEqual(expected / 2, engine.Cm360(0), 1e-6, "and it counts exactly once");
    }

    [TestMethod]
    public void Cm360_AccelerationShortensFastTurns()
    {
        StepTo("Curve", "Linear");
        Assert.IsTrue(engine.Cm360(75) < engine.Cm360(0));
    }

    [TestMethod]
    public void Converter_KeepsCm360()
    {
        var cs = Engine.FindGame("cs2")!;
        var valo = Engine.FindGame("valo")!;
        Assert.AreEqual("CS2 / Source", cs.Name);
        Assert.AreEqual(1.1 * 0.022 / 0.07, Engine.ConvertSens(1.1, cs, valo), 1e-12);
        Assert.AreEqual("CS2 / Source 1.1 = Valorant 0.346", engine.Match("cs2 1.1 valorant"));
        StringAssert.Contains(engine.Match("nope 1"), "NO GAME");
        StringAssert.Contains(engine.Match("cs2"), "MATCH GAME SENS");
    }

    // ------------------------------------------------------------------ chart overlay

    [TestMethod]
    public void AppliedOverlay_OnlyWhenTheCurveChanged()
    {
        Assert.IsNull(engine.AppliedPointsIfDifferent());
        StepTo("Curve", engine.CurveType == "Classic" ? "Natural" : "Classic");
        Assert.IsNotNull(engine.AppliedPointsIfDifferent());
        engine.Discard();
        Assert.IsNull(engine.AppliedPointsIfDifferent());
    }

    // ------------------------------------------------------------------ command bar

    [TestMethod]
    public void TabCompletion_CommandsProfilesGames()
    {
        var ui = new Ui(engine, new RawMouse());
        Assert.AreEqual("sensitivity ", ui.Complete("sensi"));
        Assert.AreEqual("profile Default ", ui.Complete("profile def"));
        Assert.AreEqual("game Overwatch 2 ", ui.Complete("game ov"));
        Assert.AreEqual("match Apex Legends ", ui.Complete("match ap"));
        Assert.AreEqual("xyz", ui.Complete("xyz"), "no match leaves the text");
    }

    [TestMethod]
    public void Script_CommandsChangeRows()
    {
        var ui = new Ui(engine, new RawMouse());
        ui.Script("sens 1.25;sens 1.5;u");
        Assert.AreEqual("1.25", Row("Sensitivity").Get(), "u undid only the second command");
        var snap = ui.Snapshot("curve", 160, 60);
        StringAssert.Contains(snap, "UNDONE");
    }
}
