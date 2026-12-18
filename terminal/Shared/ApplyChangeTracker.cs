using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using userspace_backend;
using userspace_backend.IO;

namespace RawAccel.Terminal
{
    /// <summary>
    /// Remembers the settings as they were at start-up or at the last Apply, and
    /// lists what changed since then, so Apply can show the changes first.
    /// Covers profiles, mappings and devices.
    /// </summary>
    public sealed class ApplyChangeTracker
    {
        private readonly IBackEnd backEnd;
        private readonly ProfileReaderWriter profileRW;
        private readonly MappingsReaderWriter mappingsRW;
        private readonly DevicesReaderWriter devicesRW;
        private Dictionary<string, string> baseline = new();
        private Dictionary<string, string> baselineProfiles = new();

        /// <summary>Raised after Snapshot, so "applied" columns can refresh.</summary>
        public event EventHandler? BaselineChanged;

        public ApplyChangeTracker(
            IBackEnd backEnd,
            ProfileReaderWriter profileRW,
            MappingsReaderWriter mappingsRW,
            DevicesReaderWriter devicesRW)
        {
            this.backEnd = backEnd;
            this.profileRW = profileRW;
            this.mappingsRW = mappingsRW;
            this.devicesRW = devicesRW;
        }

        /// <summary>The settings at one moment, to become the baseline once they are in the driver.</summary>
        public sealed record State(Dictionary<string, string> Flat, Dictionary<string, string> Profiles);

        public State Take() => new(Capture(),
            backEnd.Profiles.Profiles.ToDictionary(p => p.Name.ModelValue, p => profileRW.Serialize(p.MapToData())));

        public void Commit(State state)
        {
            baseline = state.Flat;
            baselineProfiles = state.Profiles;
            BaselineChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Snapshot() => Commit(Take());

        /// <summary>
        /// Value at start-up or the last Apply, by flattened path, e.g.
        /// "Profile Default/OutputDPI" or "Profile Default/Acceleration/Limit".
        /// </summary>
        public string? AppliedValue(string path) => baseline.TryGetValue(path, out var v) ? v : null;

        /// <summary>The profile as it was at start-up or the last Apply, for Reset.</summary>
        public string? AppliedProfileJson(string name) => baselineProfiles.TryGetValue(name, out var j) ? j : null;

        /// <summary>Every profile as applied, by name (for Discard).</summary>
        public Dictionary<string, string> AppliedProfiles() => new(baselineProfiles);

        /// <summary>One line per change, e.g. "Default > OutputDPI: 1000 -> 1600".</summary>
        public IReadOnlyList<string> Changes()
        {
            var now = Capture();
            var lines = new List<string>();

            foreach (var (key, value) in now)
            {
                if (!baseline.TryGetValue(key, out var old))
                    lines.Add($"{Pretty(key)}: (new) {value}");
                else if (old != value)
                    lines.Add($"{Pretty(key)}: {old} -> {value}");
            }
            foreach (var key in baseline.Keys.Where(k => !now.ContainsKey(k)))
                lines.Add($"{Pretty(key)}: removed");

            return lines;
        }

        private Dictionary<string, string> Capture()
        {
            var flat = new Dictionary<string, string>();
            try
            {
                foreach (var profile in backEnd.Profiles.Profiles)
                {
                    var json = profileRW.Serialize(profile.MapToData());
                    Flatten($"Profile {profile.Name.ModelValue}", JsonDocument.Parse(json).RootElement, flat);
                }
                Flatten("Mappings", JsonDocument.Parse(mappingsRW.Serialize(backEnd.Mappings.MapToData())).RootElement, flat);
                Flatten("Devices", JsonDocument.Parse(devicesRW.Serialize(backEnd.Devices.MapToData())).RootElement, flat);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[APPLY TRACKER] capture failed: {ex.Message}");
            }
            return flat;
        }

        private static void Flatten(string prefix, JsonElement element, Dictionary<string, string> into)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var prop in element.EnumerateObject())
                        Flatten($"{prefix}/{prop.Name}", prop.Value, into);
                    break;
                case JsonValueKind.Array:
                    int i = 0;
                    foreach (var item in element.EnumerateArray())
                    {
                        // Name array items by their Name field when they have one, so a
                        // reorder does not read as every item changing.
                        string label = item.ValueKind == JsonValueKind.Object
                            && item.TryGetProperty("Name", out var n) && n.ValueKind == JsonValueKind.String
                            ? n.GetString()!
                            : i.ToString();
                        Flatten($"{prefix}/{label}", item, into);
                        i++;
                    }
                    break;
                default:
                    into[prefix] = element.ToString();
                    break;
            }
        }

        private static string Pretty(string key) => key.Replace("/", " > ");
    }
}
