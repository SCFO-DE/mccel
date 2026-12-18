using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32;
using userspace_backend;

namespace RawAccel.Terminal.Tests;

/// <summary>Points every test at a throw-away Run key, so no test can touch the real sign-in list.</summary>
[TestClass]
public static class TestRegistry
{
    public const string Root = @"Software\mccelTests";
    public static readonly string RunKey = Root + @"\Run-" + Guid.NewGuid().ToString("N");

    [AssemblyInitialize]
    public static void Init(TestContext _) => Environment.SetEnvironmentVariable("RAWACCEL_RUN_KEY", RunKey);

    [AssemblyCleanup]
    public static void Cleanup()
    {
        try { Registry.CurrentUser.DeleteSubKeyTree(Root, throwOnMissingSubKey: false); } catch (Exception) { }
        Environment.SetEnvironmentVariable("RAWACCEL_RUN_KEY", null);
    }
}

/// <summary>Apply at sign-in, the one-time question and the after-Apply message. Driver writes are blocked.</summary>
[TestClass]
public class SignInTests
{
    private string dir = "";
    private Engine engine = null!;

    [TestInitialize]
    public void Init()
    {
        StringAssert.StartsWith(Environment.GetEnvironmentVariable("RAWACCEL_RUN_KEY"), TestRegistry.Root, "never the real Run key");
        SignIn.Enabled = false;
        dir = Path.Combine(Path.GetTempPath(), "rawaccel-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ".legacy-imported"), "test");
        Environment.SetEnvironmentVariable("RAWACCEL_DATA_DIR", dir);
        var (services, _) = Program.Compose(quiet: true, noDriver: true);
        Assert.IsInstanceOfType(services.GetRequiredService<IDriverConfigActivator>(), typeof(NoDriverWritesActivator));
        engine = new Engine(services);
    }

    [TestCleanup]
    public void Cleanup()
    {
        SignIn.Enabled = false;
        Environment.SetEnvironmentVariable("RAWACCEL_DATA_DIR", null);
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    [TestMethod]
    public void Toggle_WritesTheCommandForThisExe()
    {
        Assert.IsNull(SignIn.Command);
        SignIn.Enabled = true;
        Assert.AreEqual($"\"{SignIn.TrayExe}\"", SignIn.Command);
        StringAssert.EndsWith(SignIn.Exe, "mccel-tray.exe");
        SignIn.Enabled = false;
        Assert.IsNull(SignIn.Command);
    }

    [DataTestMethod]
    [DataRow("\"C:\\A B\\rawaccel.exe\" apply", "C:\\A B\\rawaccel.exe")]
    [DataRow("C:\\x\\rawaccel.exe apply", "C:\\x\\rawaccel.exe")]
    [DataRow("", null)]
    public void ExeOf_ReadsTheFirstPart(string command, string? exe) => Assert.AreEqual(exe, SignIn.ExeOf(command));

    [TestMethod]
    public void Problem_SpotsMissingAndTestBuilds()
    {
        Assert.IsTrue(SignIn.IsDevBuild(@"C:\x\rawaccel\publish-terminal-179\rawaccel.exe"));
        Assert.IsTrue(SignIn.IsDevBuild(@"C:\x\terminal\bin\x64\Release\net8.0-windows\rawaccel.exe"));
        Assert.IsFalse(SignIn.IsDevBuild(@"C:\Users\x\AppData\Local\mccel\current\mccel.exe"));

        using (var key = Registry.CurrentUser.CreateSubKey(TestRegistry.RunKey))
            key.SetValue("mccel", "\"C:\\nowhere\\mccel-tray.exe\"");
        Assert.AreEqual("the app it starts is missing", SignIn.Problem());
    }

    [TestMethod]
    public void FirstStart_AsksOnce_YesTurnsItOn()
    {
        var ui = new Ui(engine, new RawMouse());
        ui.Script("A");
        StringAssert.Contains(ui.Snapshot("curve", 160, 50), "START WITH WINDOWS?");
        ui.Script("Y");
        Assert.IsTrue(SignIn.Enabled);
        Assert.IsTrue(engine.SignInAsked);
        Assert.AreEqual("it points to a test build folder", SignIn.Problem(), "the test host is a build folder");
    }

    [TestMethod]
    public void FirstStart_NoIsRemembered()
    {
        new Ui(engine, new RawMouse()).Script("A;N");
        Assert.IsFalse(SignIn.Enabled);
        Assert.IsTrue(engine.SignInAsked);

        var again = new Ui(engine, new RawMouse());
        again.Script("A");
        Assert.IsFalse(again.Snapshot("curve", 160, 50).Contains("START WITH WINDOWS?"));
    }

    [TestMethod]
    public void OtherRawAccelAtStartup_ReadsWithoutThrowing()
    {
        var found = SignIn.OtherRawAccelAtStartup();
        Assert.IsNotNull(found);
    }
}
