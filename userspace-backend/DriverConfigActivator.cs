namespace userspace_backend
{
    public interface IDriverConfigActivator
    {
        void Write(DriverConfig config);

        /// <summary>Stops acceleration: the mouse is raw again.</summary>
        void Reset() { }

        /// <summary>What the driver holds as JSON, "" when it holds nothing. Read only.</summary>
        string ReadActive() => "";
    }

    public sealed class DriverConfigActivator : IDriverConfigActivator
    {
        public void Write(DriverConfig config)
        {
            // Refuses a driver version these settings were not built for.
            VersionHelper.ValidOrThrow();
            config.Activate();
        }

        public void Reset()
        {
            VersionHelper.ValidOrThrow();
            DriverConfig.Deactivate();
        }

        public string ReadActive() => DriverConfig.IsRunning() ? DriverConfig.GetActive().ToJSON() : "";
    }

    /// <summary>
    /// Never touches the driver. Used when RAWACCEL_NO_DRIVER=1 (headless UI
    /// snapshots), because some UI actions, such as changing the theme, call Apply.
    /// </summary>
    public sealed class NoDriverWritesActivator : IDriverConfigActivator
    {
        /// <summary>The config the last Apply would have sent (tests).</summary>
        public static DriverConfig? Last { get; set; }

        public void Write(DriverConfig config)
        {
            Delay();
            Last = config;
            Active = config.ToJSON();
            System.Console.WriteLine("[NO-DRIVER] driver write skipped");
        }

        // RAWACCEL_FAKE_DELAY=MS: a real driver write takes about a second.
        private static void Delay()
        {
            if (int.TryParse(System.Environment.GetEnvironmentVariable("RAWACCEL_FAKE_DELAY"), out int ms)) System.Threading.Thread.Sleep(ms);
        }

        public void Reset()
        {
            Delay();
            Active = "";
            System.Console.WriteLine("[NO-DRIVER] driver stop skipped");
        }

        public string ReadActive() => Active;

        private static string active = "";

        // RAWACCEL_FAKE_DRIVER=FILE stands in for the driver across processes (tests).
        private static string? FakeFile => System.Environment.GetEnvironmentVariable("RAWACCEL_FAKE_DRIVER");

        /// <summary>What the pretend driver holds.</summary>
        public static string Active
        {
            get => FakeFile is { Length: > 0 } f ? (System.IO.File.Exists(f) ? System.IO.File.ReadAllText(f) : "") : active;
            set { if (FakeFile is { Length: > 0 } f) System.IO.File.WriteAllText(f, value); else active = value; }
        }
    }
}
