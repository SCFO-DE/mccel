namespace userspace_backend.Common
{
    /// <summary>
    /// The driver's own defaults. Everything sent to the driver starts from these, as
    /// the official app does: a zeroed AccelArgs is rejected by the driver's validator.
    /// </summary>
    public static class DriverDefaults
    {
        /// <summary>No acceleration, every parameter at its official default.</summary>
        public static AccelArgs Args() => new Profile().argsX;

        /// <summary>Automatic polling rate, no DPI normalization, official time limits.</summary>
        public static DeviceConfig Device() => DriverConfig.GetDefault().defaultDeviceConfig;
    }
}
