using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using userspace_backend.Model.AccelDefinitions;
using userspace_backend.Model.EditableSettings;
using static userspace_backend.Data.Profiles.Accel.FormulaAccel;
using BE = userspace_backend.Model;

namespace RawAccel.Terminal
{
    /// <summary>
    /// Reads a Raw Accel 1.7 settings.json (the classic grapher's file) and copies
    /// its first profile into a profile of this app. Read only: the old file and
    /// the driver are never written. Every value goes through the editable
    /// settings, exactly as if typed into the fields.
    /// </summary>
    public static class Legacy17Importer
    {
        /// <summary>Looks for an old install's settings.json in the usual places.</summary>
        public static string? FindSettingsFile()
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var roots = new[]
            {
                Path.Combine(home, "Downloads"),
                Path.Combine(home, "Desktop"),
                Path.Combine(home, "OneDrive", "Desktop"),
                Path.Combine(home, "Documents"),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                @"C:\",
            };

            var found = new List<FileInfo>();
            foreach (var root in roots.Where(Directory.Exists))
            {
                try
                {
                    foreach (var dir in Directory.EnumerateDirectories(root, "*rawaccel*", SearchOption.TopDirectoryOnly))
                    {
                        foreach (var candidate in new[] { dir, Path.Combine(dir, "RawAccel") })
                        {
                            var file = Path.Combine(candidate, "settings.json");
                            if (File.Exists(file) && IsLegacy(file))
                                found.Add(new FileInfo(file));
                        }
                    }
                }
                catch (Exception)
                {
                    // Unreadable folder: skip it.
                }
            }

            // Newest file wins when there are several old installs.
            return found.OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()?.FullName;
        }

        private static bool IsLegacy(string file)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                return doc.RootElement.TryGetProperty("version", out var v)
                    && v.GetString()?.StartsWith("1.") == true
                    && doc.RootElement.TryGetProperty("profiles", out _);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Copies the first profile of <paramref name="file"/> into <paramref name="profile"/>.</summary>
        /// <returns>Short notes on anything that could not be carried over.</returns>
        public static List<string> ImportInto(BE.IProfileModel profile, string file)
        {
            var notes = new List<string>();
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var p = doc.RootElement.GetProperty("profiles").EnumerateArray().FirstOrDefault();
            if (p.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("The file has no profile.");

            // Sensitivity, ratios, rotation, snapping, speed cap.
            Set(profile.OutputDPI, Num(p, "Output DPI"), notes, "Output DPI", integer: true);
            Set(profile.YXRatio, Num(p, "Y/X output DPI ratio (vertical sens multiplier)"), notes, "Y/X ratio");
            var hidden = profile.Hidden;
            Set(hidden.RotationDegrees, Num(p, "Degrees of rotation"), notes, "Rotation");
            Set(hidden.AngleSnappingDegrees, Num(p, "Degrees of angle snapping"), notes, "Angle snapping");
            Set(hidden.LeftRightRatio, Num(p, "L/R output DPI ratio (left sens multiplier)"), notes, "L/R ratio");
            Set(hidden.UpDownRatio, Num(p, "U/D output DPI ratio (up sens multiplier)"), notes, "U/D ratio");
            Set(hidden.SpeedCap, Num(p, "Input Speed Cap"), notes, "Speed cap");

            // The curve (horizontal / whole parameters).
            if (!p.TryGetProperty("Whole or horizontal accel parameters", out var a))
            {
                notes.Add("no curve parameters in the file");
                return notes;
            }

            var accel = profile.Acceleration as AccelerationModel;
            string mode = a.TryGetProperty("mode", out var m) ? (m.GetString() ?? "noaccel") : "noaccel";
            double? capX = null, capY = null;
            if (a.TryGetProperty("Cap / Jump", out var cap))
            {
                capX = cap.TryGetProperty("x", out var cx) ? cx.GetDouble() : null;
                capY = cap.TryGetProperty("y", out var cy) ? cy.GetDouble() : null;
            }

            if (accel == null)
            {
                notes.Add("curve type not supported by this profile");
                return notes;
            }

            if (mode == "noaccel")
            {
                SetText(accel.DefinitionType, "None");
            }
            else if (mode == "lut")
            {
                notes.Add("lookup-table curves are not imported");
            }
            else
            {
                var type = mode switch
                {
                    "classic" => AccelerationFormulaType.Classic,
                    "jump" => AccelerationFormulaType.Jump,
                    "natural" => AccelerationFormulaType.Natural,
                    "synchronous" => AccelerationFormulaType.Synchronous,
                    "power" => AccelerationFormulaType.Power,
                    "linear" => AccelerationFormulaType.Linear,
                    _ => AccelerationFormulaType.Natural,
                };
                SetText(accel.DefinitionType, "Formula");
                var formula = accel.FormulaAccel!;
                SetText(formula.FormulaType, type.ToString());
                if (a.TryGetProperty("Gain / Velocity", out var g))
                    SetText(formula.Gain, g.GetBoolean() ? "True" : "False");

                object model = formula.GetSelectable(type);
                switch (type)
                {
                    case AccelerationFormulaType.Natural:
                        SetProp(model, "DecayRate", Num(a, "decayRate"), notes);
                        SetProp(model, "InputOffset", Num(a, "inputOffset"), notes);
                        SetProp(model, "Limit", Num(a, "limit"), notes);
                        break;
                    case AccelerationFormulaType.Classic:
                        SetProp(model, "Acceleration", Num(a, "acceleration"), notes);
                        SetProp(model, "Exponent", Num(a, "exponentClassic"), notes);
                        SetProp(model, "Offset", Num(a, "inputOffset"), notes);
                        SetProp(model, "Cap", capY, notes);
                        break;
                    case AccelerationFormulaType.Linear:
                        SetProp(model, "Acceleration", Num(a, "acceleration"), notes);
                        SetProp(model, "Offset", Num(a, "inputOffset"), notes);
                        SetProp(model, "Cap", capY, notes);
                        break;
                    case AccelerationFormulaType.Power:
                        SetProp(model, "Scale", Num(a, "scale"), notes);
                        SetProp(model, "Exponent", Num(a, "exponentPower"), notes);
                        SetProp(model, "OutputOffset", Num(a, "outputOffset"), notes);
                        SetProp(model, "Cap", capY, notes);
                        break;
                    case AccelerationFormulaType.Jump:
                        SetProp(model, "Smooth", Num(a, "smooth"), notes);
                        SetProp(model, "Input", capX, notes);
                        SetProp(model, "Output", capY, notes);
                        break;
                    case AccelerationFormulaType.Synchronous:
                        SetProp(model, "SyncSpeed", Num(a, "syncSpeed"), notes);
                        SetProp(model, "Motivity", Num(a, "motivity"), notes);
                        SetProp(model, "Gamma", Num(a, "gamma"), notes);
                        SetProp(model, "Smoothness", Num(a, "smooth"), notes);
                        break;
                }
            }

            // Anisotropy (domain / range stretches, lp norm, by-component mode).
            var aniso = accel.Anisotropy;
            if (p.TryGetProperty("Stretches domain for horizontal vs vertical inputs", out var dom))
            {
                Set(aniso.DomainX, Num(dom, "x"), notes, "Domain X");
                Set(aniso.DomainY, Num(dom, "y"), notes, "Domain Y");
            }
            if (p.TryGetProperty("Stretches accel range for horizontal vs vertical inputs", out var rng))
            {
                Set(aniso.RangeX, Num(rng, "x"), notes, "Range X");
                Set(aniso.RangeY, Num(rng, "y"), notes, "Range Y");
            }
            if (p.TryGetProperty("Input speed calculation parameters", out var speed))
            {
                Set(aniso.LPNorm, Num(speed, "lpNorm"), notes, "LP norm");
                if (speed.TryGetProperty("Whole/combined accel (set false for 'by component' mode)", out var whole))
                {
                    SetText(aniso.CombineXYComponents, whole.GetBoolean() ? "True" : "False");
                    if (!whole.GetBoolean() && p.TryGetProperty("Vertical accel parameters", out var vertical) && Flat(vertical) != Flat(a))
                        notes.Add("the vertical curve differs from the horizontal one; the horizontal one is used for both");
                }
                Set(accel.Coalescion.InputSmoothingHalfLife, Num(speed, "Time in ms after which an input is weighted at half its original value."), notes, "Input smoothing");
                Set(accel.Coalescion.ScaleSmoothingHalfLife, Num(speed, "Time in ms after which scale is weighted at half its original value."), notes, "Scale smoothing");
                Set(hidden.OutputSmoothingHalfLife, Num(speed, "Time in ms after which an output is weighted at half its original value."), notes, "Output smoothing");
            }

            if (mode is "classic" or "power" && a.TryGetProperty("Cap mode", out var capMode) && capMode.GetString() != "output")
                notes.Add($"cap mode {capMode.GetString()} is not supported; the output cap is used, so the curve differs");
            if (Num(p, "Output DPI") is { } dpi && Math.Abs(dpi - Math.Round(dpi)) > 1e-9)
                notes.Add("Output DPI was rounded to a whole number");
            if (doc.RootElement.TryGetProperty("profiles", out var all) && all.GetArrayLength() > 1)
                notes.Add("only the first profile was imported");
            if (doc.RootElement.TryGetProperty("devices", out var devices) && devices.ValueKind == JsonValueKind.Array && devices.GetArrayLength() > 0)
                notes.Add("per-device settings were not imported; check the Devices page");
            if (doc.RootElement.TryGetProperty("defaultDeviceConfig", out var def))
            {
                // 0 and 1000 are the same in the driver (1000 / DPI).
                if (Num(def, "DPI (normalizes input speed unit: counts/ms -> in/s)") is { } d && d is not (0 or 1000))
                    notes.Add($"DPI {d:0} was not imported; set it on the Devices page");
                if (Num(def, "Polling rate Hz (keep at 0 for automatic adjustment)") is { } hz && hz != 0)
                    notes.Add($"polling rate {hz:0} was not imported; set it on the Devices page");
                if (def.TryGetProperty("Use constant time interval based on polling rate", out var lockRate) && lockRate.ValueKind == JsonValueKind.True)
                    notes.Add("the constant time interval option is not supported");
            }

            return notes;
        }

        private static string Flat(JsonElement e) => System.Text.RegularExpressions.Regex.Replace(e.GetRawText(), @"\s+", "");

        private static double? Num(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

        private static void Set(IEditableSetting setting, double? value, List<string> notes, string label, bool integer = false)
        {
            if (value == null) return;
            var text = integer
                ? Math.Round(value.Value).ToString(CultureInfo.InvariantCulture)
                : ((decimal)value.Value).ToString(CultureInfo.InvariantCulture);
            if (!SetText(setting, text))
                notes.Add($"{label} {text} was not accepted");
        }

        private static void SetProp(object model, string property, double? value, List<string> notes)
        {
            var setting = model.GetType().GetProperty(property, BindingFlags.Public | BindingFlags.Instance)?.GetValue(model) as IEditableSetting;
            if (setting == null)
            {
                notes.Add($"{property} not found");
                return;
            }
            Set(setting, value, notes, property);
        }

        private static bool SetText(IEditableSetting setting, string text)
        {
            setting.InterfaceValue = text;
            return setting.TryUpdateFromInterface();
        }
    }
}
