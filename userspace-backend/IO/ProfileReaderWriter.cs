using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using userspace_backend.Data.Profiles;
using userspace_backend.Data.Profiles.Accel;
using userspace_backend.Data.Profiles.Accel.Formula;
using DATA = userspace_backend.Data;

namespace userspace_backend.IO
{
    public class ProfileReaderWriter : ReaderWriterBase<DATA.Profile>
    {
        public static JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters =
            {
                new JsonStringEnumConverter(),
            }
        };

        protected override string FileType => "Profile";

        public override DATA.Profile Deserialize(string toRead)
        {
            var profile = JsonSerializer.Deserialize<DATA.Profile>(toRead, JsonOptions);

            // Serialize writes the concrete acceleration ("Type": "Formula" plus
            // "FormulaType": "Classic"), but plain deserialization only builds the base
            // Acceleration class, so the curve type and its parameters were lost on
            // every reload. Rebuild the concrete class from those two fields.
            if (profile != null)
            {
                var concrete = ReadConcreteAcceleration(toRead);
                if (concrete != null)
                    profile.Acceleration = concrete;
            }

            return profile;
        }

        public override string Serialize(DATA.Profile toWrite)
        {
            return JsonSerializer.Serialize(toWrite, JsonOptions);
        }

        private static Acceleration? ReadConcreteAcceleration(string json)
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty(nameof(DATA.Profile.Acceleration), out var accel)
                || accel.ValueKind != JsonValueKind.Object)
                return null;

            string? type = accel.TryGetProperty("Type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            string? formula = accel.TryGetProperty("FormulaType", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;

            // Also accept the "Formula/Classic" form used by AccelerationJsonConverter.
            if (type != null && type.Contains('/'))
            {
                var parts = type.Split('/', 2);
                type = parts[0];
                formula ??= parts[1];
            }

            if (!Enum.TryParse(type, ignoreCase: true, out Acceleration.AccelerationDefinitionType definition))
                return null;

            Type? target = definition switch
            {
                Acceleration.AccelerationDefinitionType.None => typeof(NoAcceleration),
                Acceleration.AccelerationDefinitionType.LookupTable => typeof(LookupTableAccel),
                Acceleration.AccelerationDefinitionType.Formula => FormulaClass(formula),
                _ => null,
            };
            if (target == null)
                return null;

            return JsonSerializer.Deserialize(accel.GetRawText(), target, JsonOptions) as Acceleration;
        }

        private static Type? FormulaClass(string? formula)
        {
            if (!Enum.TryParse(formula, ignoreCase: true, out FormulaAccel.AccelerationFormulaType kind))
                return null;

            return kind switch
            {
                FormulaAccel.AccelerationFormulaType.Synchronous => typeof(SynchronousAccel),
                FormulaAccel.AccelerationFormulaType.Linear => typeof(LinearAccel),
                FormulaAccel.AccelerationFormulaType.Classic => typeof(ClassicAccel),
                FormulaAccel.AccelerationFormulaType.Power => typeof(PowerAccel),
                FormulaAccel.AccelerationFormulaType.Natural => typeof(NaturalAccel),
                FormulaAccel.AccelerationFormulaType.Jump => typeof(JumpAccel),
                _ => null,
            };
        }
    }
}
