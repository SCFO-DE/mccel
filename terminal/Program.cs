using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using userspace_backend;
using userspace_backend.IO;

namespace RawAccel.Terminal;

/// <summary>Where settings live: %AppData%\mccel (see Brand.DataDirectory).</summary>
public static class Paths
{
    public static string DataDirectory => Brand.DataDirectory;
}

internal static class Program
{
    /// <summary>
    ///   mccel                        interactive terminal UI
    ///   mccel apply                  start: saved settings to the driver, then exit (used by the tray)
    ///   mccel stop                   stop: the mouse is raw again (used by the tray)
    ///   mccel status                 is the driver running anything? (read only)
    ///   mccel use NAME               switch to a profile (used by the tray)
    ///   mccel update                 close, stop and install a newer version (opens nothing)
    ///   mccel close                  close window and tray and stop
    ///   mccel --render PAGE W H      print one page as plain text (tests; no console needed)
    ///   mccel --hz                   polling rate test in its own focused window (prints VID&PID HZ)
    /// </summary>
    private static int Main(string[] args)
    {
        Velopack.VelopackApp.Build()
            .OnBeforeUninstallFastCallback(_ => { try { Engine.ApplyAtSignIn = false; CloseEverything(); Stop(); } catch { } })
            .OnBeforeUpdateFastCallback(_ => { try { CloseEverything(); } catch { } })
            .OnAfterInstallFastCallback(_ => Shortcuts.RepairInstalled())
            .OnAfterUpdateFastCallback(_ => Shortcuts.RepairInstalled())
            .Run();

        string command = args.FirstOrDefault()?.ToLowerInvariant() ?? "";

        if (command == "--hz") return HzTest.Run();
        if (command == "close") { CloseEverything(); return Stop(); }
        if (command == "stop") return Stop();
        if (command == "status") return DriverStatus();
        if (command == "update") return Update();

        // One window: a second start brings the open one to the front.
        Mutex? window = null;
        if (command == "")
        {
            window = new Mutex(false, Instance.WindowMutex, out bool firstWindow);
            if (!firstWindow) { Instance.FocusWindow(); return 0; }
        }

        IServiceProvider services;
        string? firstMessage;
        try
        {
            (services, firstMessage) = Compose(quiet: command == "apply", log: command != "--render");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(Brand.Name + ": could not load settings: " + ex.Message);
            return 1;
        }

        var engine = new Engine(services);

        if (command == "apply")
        {
            try
            {
                engine.Apply();
                Console.WriteLine($"Applied profile \"{engine.Profile.Name.ModelValue}\" ({engine.CurveType}).");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Apply failed: " + ex.Message);
                return 2;
            }
        }

        if (command == "use")
        {
            try
            {
                string name = args.ElementAtOrDefault(1) ?? "";
                if (!engine.ProfileNames.Contains(name)) throw new InvalidOperationException("no profile called " + name);
                engine.SelectProfile(name);
                engine.Apply();
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 2;
            }
        }

        if (command == "--render")
        {
            if (services.GetRequiredService<IDriverConfigActivator>() is not NoDriverWritesActivator)
            {
                Console.Error.WriteLine("--render needs RAWACCEL_NO_DRIVER=1");
                return 3;
            }
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            int w = args.Length > 2 && int.TryParse(args[2], out var ww) ? ww : 140;
            int h = args.Length > 3 && int.TryParse(args[3], out var hh) ? hh : 42;
            var ui = new Ui(engine, new RawMouse());
            // Optional 5th argument: ";"-separated input typed before the snapshot.
            // One character = that key; anything else = a ":" command.
            ui.GoTo(args.ElementAtOrDefault(1) ?? "curve");
            if (args.Length > 4) ui.Script(args[4]);
            Console.Write(ui.Snapshot(args.ElementAtOrDefault(1) ?? "curve", w, h));
            return 0;
        }

        // Interactive. Unapplied changes from last time come back first.
        if (engine.RestoreDraft()) firstMessage = "RESTORED YOUR LAST CHANGES";
        // Closing the window (X), signing out or shutting down keeps changes not sent yet.
        closeHandler = _ => { try { engine.SaveDraft(); } catch { } return false; };
        SetConsoleCtrlHandler(closeHandler, true);
        Console.Title = Brand.Name;
        Shortcuts.RepairInstalled();
        var mouse = new RawMouse();
        mouse.Start();
        Screen.Enter();
        try
        {
            using var stop = new EventWaitHandle(false, EventResetMode.ManualReset, Instance.StopEvent);
            stop.Reset();
            using var incoming = new EventWaitHandle(false, EventResetMode.AutoReset, Instance.CommandEvent);
            new Ui(engine, mouse).Run(firstMessage, stop, incoming, StartTray());
        }
        finally
        {
            Screen.Leave();
            // The settings files hold what was applied; anything else goes to the draft.
            engine.SaveDraft();
            GC.KeepAlive(window);
        }
        return 0;
    }

    /// <summary>Starts the tray when it is not there yet; a message when that failed.</summary>
    private static string? StartTray()
    {
        if (Instance.Exists(Instance.TrayMutex)) return null;
        try
        {
            // Through the shell: the tray must outlive this console.
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(SignIn.TrayExe, "--attached") { UseShellExecute = true })?.Dispose();
            return null;
        }
        catch (Exception ex) { return "THE TRAY ICON COULD NOT START: " + ex.Message; }
    }

    private static IDriverConfigActivator Driver() => Environment.GetEnvironmentVariable("RAWACCEL_NO_DRIVER") == "1"
        ? new NoDriverWritesActivator() : new DriverConfigActivator();

    private static int DriverStatus()
    {
        try
        {
            Console.WriteLine(Driver().ReadActive() == "" ? "OFF: the mouse is raw" : "ON: the driver is running settings");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine("Could not ask the driver: " + ex.Message); return 2; }
    }

    private static int Update()
    {
        var updater = Updater.Check().GetAwaiter().GetResult();
        if (updater == null) { Console.WriteLine("nothing newer found"); return 1; }
        CloseEverything();
        if (Stop() != 0) return 2;   // never left on without its icon
        updater.InstallAfterExit(restart: false);
        Console.WriteLine("installing " + updater.Version);
        return 0;
    }

    private static int Stop()
    {
        try { Driver().Reset(); return 0; }
        catch (Exception ex) { Console.Error.WriteLine("Stop failed: " + ex.Message); return 2; }
    }

    private static void CloseEverything()
    {
        Instance.Signal(Instance.StopEvent);
        Instance.Signal(Instance.TrayExitEvent);
        for (int i = 0; i < 100 && (Instance.Exists(Instance.WindowMutex) || Instance.Exists(Instance.TrayMutex)); i++) Thread.Sleep(50);
    }

    private delegate bool ConsoleCtrlHandler(int type);
    private static ConsoleCtrlHandler? closeHandler;   // kept alive for the native side
    [DllImport("kernel32.dll")] private static extern bool SetConsoleCtrlHandler(ConsoleCtrlHandler handler, bool add);


    internal static (IServiceProvider, string?) Compose(bool quiet, bool noDriver = false, bool log = false,
        Func<IServiceCollection, IServiceCollection>? replace = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(b =>
        {
            b.SetMinimumLevel(log ? LogLevel.Information : LogLevel.None);
            if (log) b.AddProvider(new FileLogProvider(Path.Combine(Paths.DataDirectory, "logs")));
        });

        string dataDir = Paths.DataDirectory + Path.DirectorySeparatorChar;
        services.AddSingleton<IBackEndLoader>(sp => new BackEndLoader(
            dataDir,
            sp.GetRequiredService<DevicesReaderWriter>(),
            sp.GetRequiredService<MappingsReaderWriter>(),
            sp.GetRequiredService<ProfileReaderWriter>(),
            sp.GetRequiredService<SettingsReaderWriter>()));

        if (noDriver || Environment.GetEnvironmentVariable("RAWACCEL_NO_DRIVER") == "1")
            services.AddSingleton<IDriverConfigActivator, NoDriverWritesActivator>();
        services = (ServiceCollection)(replace?.Invoke(services) ?? services);   // tests
        services.AddSingleton<ApplyChangeTracker>();

        var provider = BackEndComposer.Compose(services);
        var backEnd = provider.GetRequiredService<IBackEnd>();
        backEnd.Load();
        backEnd.ImportSystemDevices();

        string? repaired = SettingsRepair.Once(backEnd);
        string? message = repaired ?? ImportLegacyOnce(backEnd);
        provider.GetRequiredService<ApplyChangeTracker>().Snapshot();
        // Devices found on this PC and a first-start import belong to the baseline.
        if (log) backEnd.SaveToDisk();
        return (provider, message);
    }

    /// <summary>First start: copy the curve from a Raw Accel 1.7 install (read only).</summary>
    private static string? ImportLegacyOnce(IBackEnd backEnd)
    {
        var marker = Path.Combine(Paths.DataDirectory, ".legacy-imported");
        if (File.Exists(marker) || File.Exists(Path.Combine(Paths.DataDirectory, "app.json"))) return null;
        try
        {
            File.WriteAllText(marker, DateTime.Now.ToString("O"));
            var file = Legacy17Importer.FindSettingsFile();
            var target = backEnd.Profiles.DefaultProfile ?? backEnd.Profiles.Profiles.FirstOrDefault();
            if (file == null || target == null) return null;
            var notes = Legacy17Importer.ImportInto(target, file);
            backEnd.SaveToDisk();
            return notes.Count == 0 ? "Loaded your Raw Accel 1.7 curve" : "Loaded 1.7 curve: " + string.Join("; ", notes);
        }
        catch
        {
            return null;
        }
    }
}
