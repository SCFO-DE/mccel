using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using userspace_backend;

namespace RawAccel.Terminal.Tests;

/// <summary>
/// Typing values, unapplied-change drafts and the report-rate meter. Same
/// throw-away folder and forced NoDriverWritesActivator as EngineTests; no Apply.
/// </summary>
[TestClass]
public class InputAndDraftTests
{
    private string dir = "";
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
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ".legacy-imported"), "test");
        Environment.SetEnvironmentVariable("RAWACCEL_DATA_DIR", dir);
        engine = Compose();
    }

    [TestCleanup]
    public void Cleanup()
    {
        Environment.SetEnvironmentVariable("RAWACCEL_DATA_DIR", null);
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    private string Value(string label) =>
        engine.CurveItems().Concat(engine.ToolItems()).First(i => !i.Header && string.Equals(i.Label, label, StringComparison.OrdinalIgnoreCase)).Get();

    // ------------------------------------------------------------------ typing values

    [TestMethod]
    public void Typing_ReplacesTheSelectedValue()
    {
        var ui = new Ui(engine, new RawMouse());
        ui.Script("tools;@GAME SENSITIVITY;!Enter;~0.25;!Enter");
        Assert.AreEqual("0.25", Value("Game sensitivity"));
    }

    [TestMethod]
    public void Delete_ClearsTheField()
    {
        var ui = new Ui(engine, new RawMouse());
        ui.Script("tools;@GAME SENSITIVITY;!Enter;!RightArrow;!Delete;~1.5;!Enter");
        Assert.AreEqual("1.5", Value("Game sensitivity"));
    }

    [TestMethod]
    public void Backspace_FirstClearsThenRemovesOneCharacter()
    {
        var ui = new Ui(engine, new RawMouse());
        ui.Script("tools;@GAME SENSITIVITY;!Enter;!Backspace;~0.77;!Backspace;!Enter");
        Assert.AreEqual("0.7", Value("Game sensitivity"));
    }

    [TestMethod]
    public void ClickingElsewhere_SavesWhatWasTyped()
    {
        var ui = new Ui(engine, new RawMouse());
        ui.Script("tools;@GAME SENSITIVITY;!Enter;~0.31;@MOUSE DPI");
        Assert.AreEqual("0.31", Value("Game sensitivity"));
    }

    [TestMethod]
    public void TypingOnASelectedRow_OpensTheFieldDirectly()
    {
        var ui = new Ui(engine, new RawMouse());
        ui.Script("tools;@GAME SENSITIVITY;~0.27;!Enter");   // click the label only, then type
        Assert.AreEqual("0.27", Value("Game sensitivity"));
    }

    [TestMethod]
    public void CommaIsTheDecimalPoint()
    {
        var ui = new Ui(engine, new RawMouse());
        ui.Script("tools;@GAME SENSITIVITY;~0,35;!Enter");
        Assert.AreEqual("0.35", Value("Game sensitivity"));
    }

    [TestMethod]
    public void BackspaceOnASelectedRow_ClearsAndLetsYouType()
    {
        var ui = new Ui(engine, new RawMouse());
        ui.Script("tools;@GAME SENSITIVITY;!Backspace;~2;!Enter");
        Assert.AreEqual("2", Value("Game sensitivity"));
    }

    [TestMethod]
    public void Escape_KeepsTheOldValue()
    {
        string before = Value("Game sensitivity");
        var ui = new Ui(engine, new RawMouse());
        ui.Script("tools;@GAME SENSITIVITY;!Enter;~9;!Escape");
        Assert.AreEqual(before, Value("Game sensitivity"));
    }

    [TestMethod]
    public void ClickingTheValue_StartsTyping()
    {
        var ui = new Ui(engine, new RawMouse());
        ui.Script("curve;@>SENSITIVITY;~1.6;!Enter");
        Assert.AreEqual("1.6", Value("Sensitivity"));
    }

    // ------------------------------------------------------------------ drafts

    [TestMethod]
    public void Draft_UnappliedChangesSurviveARestart()
    {
        engine.CurveItems().First(i => !i.Header && i.Label == "Sensitivity").Set!("1.33");
        Assert.IsTrue(engine.Pending);
        engine.SaveDraft();
        Assert.IsTrue(File.Exists(Path.Combine(dir, "draft.json")));

        var next = Compose();   // like opening the app again
        Assert.IsFalse(next.Pending, "settings files still hold the applied values");
        Assert.IsTrue(next.RestoreDraft());
        Assert.IsTrue(next.Pending);
        Assert.AreEqual("1.33", next.CurveItems().First(i => !i.Header && i.Label == "Sensitivity").Get());
    }

    [TestMethod]
    public void Draft_DiscardRemovesItAndBringsDeletedProfilesBack()
    {
        engine.NewProfile("keep");
        engine.SaveDraft();
        var next = Compose();
        next.RestoreDraft();
        CollectionAssert.Contains(next.ProfileNames.ToList(), "keep");

        next.Discard();
        Assert.IsFalse(next.Pending);
        CollectionAssert.DoesNotContain(next.ProfileNames.ToList(), "keep", "keep was never applied");
        Assert.IsFalse(File.Exists(Path.Combine(dir, "draft.json")));
    }

    [TestMethod]
    public void Draft_NothingPendingWritesNothing()
    {
        engine.SaveDraft();
        Assert.IsFalse(File.Exists(Path.Combine(dir, "draft.json")));
        Assert.IsFalse(Compose().RestoreDraft());
    }

    // ------------------------------------------------------------------ report rate

    private static PollMeter Feed(double periodMs, double totalMs, double jitterMs = 0, double pauseEveryMs = 0, double pauseMs = 0, int seed = 1)
    {
        var meter = new PollMeter();
        var rng = new Random(seed);
        double t = 0, sincePause = 0;
        while (t < totalMs)
        {
            meter.Report(t + (jitterMs > 0 ? (rng.NextDouble() * 2 - 1) * jitterMs : 0));
            t += periodMs;
            sincePause += periodMs;
            if (pauseEveryMs > 0 && sincePause >= pauseEveryMs) { t += pauseMs; sincePause = 0; }
        }
        return meter;
    }

    [DataTestMethod]
    [DataRow(8.0, "125 HZ")]
    [DataRow(4.0, "250 HZ")]
    [DataRow(2.0, "500 HZ")]
    [DataRow(1.0, "1000 HZ")]
    [DataRow(0.5, "2000 HZ")]
    [DataRow(0.25, "4000 HZ")]
    [DataRow(0.125, "8000 HZ")]
    public void PollMeter_SteadyRates(double period, string expected)
    {
        Assert.AreEqual(expected, PollMeter.Label(Feed(period, 600).Hz));
    }

    [TestMethod]
    public void PollMeter_JitterAndShortPauses()
    {
        // 1000 Hz with ±0.4 ms jitter, the hand stopping for 40 ms every 150 ms.
        var m = Feed(1.0, 2000, jitterMs: 0.4, pauseEveryMs: 150, pauseMs: 40);
        Assert.AreEqual("1000 HZ", PollMeter.Label(m.Hz));
    }

    [TestMethod]
    public void PollMeter_NeedsMovementFirst()
    {
        var m = new PollMeter();
        for (int i = 0; i < 5; i++) m.Report(i);
        Assert.AreEqual(0, m.Hz);
        Assert.AreEqual("", PollMeter.Label(0));
        Assert.AreEqual("~700 HZ", PollMeter.Label(700));
    }
}
