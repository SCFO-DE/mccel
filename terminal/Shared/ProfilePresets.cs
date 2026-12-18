using System;
using System.Collections.Generic;
using userspace_backend.Model.AccelDefinitions;
using userspace_backend.Model.AccelDefinitions.Formula;
using userspace_backend.Model.EditableSettings;
using static userspace_backend.Data.Profiles.Acceleration;
using static userspace_backend.Data.Profiles.Accel.FormulaAccel;
using BE = userspace_backend.Model;

namespace RawAccel.Terminal
{
    /// <summary>
    /// One-click starting curves. A preset writes through the same editable
    /// settings the fields use (as if typed), so validation, the curve preview
    /// and the Apply summary all behave exactly as for manual edits. Nothing is
    /// sent to the driver until Apply.
    /// </summary>
    public static class ProfilePresets
    {
        public static readonly IReadOnlyList<string> Names = new[] { "Off", "Linear", "Classic", "Natural", "Jump", "Sync" };

        public static bool TryApply(BE.IProfileModel profile, string preset)
        {
            if (profile?.Acceleration is not AccelerationModel accel)
                return false;

            if (preset == "Off")
                return Set(accel.DefinitionType, nameof(AccelerationDefinitionType.None));

            if (!Set(accel.DefinitionType, nameof(AccelerationDefinitionType.Formula)) || accel.FormulaAccel is not FormulaAccelModel formula)
                return false;

            switch (preset)
            {
                case "Linear":
                    if (!Select(formula, AccelerationFormulaType.Linear, out LinearAccelerationDefinitionModel? linear)) return false;
                    return Set(linear!.Acceleration, "0.01") & Set(linear.Offset, "0") & Set(linear.Cap, "0");
                case "Classic":
                    if (!Select(formula, AccelerationFormulaType.Classic, out ClassicAccelerationDefinitionModel? classic)) return false;
                    return Set(classic!.Acceleration, "0.005") & Set(classic.Exponent, "2") & Set(classic.Offset, "0") & Set(classic.Cap, "0");
                case "Natural":
                    if (!Select(formula, AccelerationFormulaType.Natural, out NaturalAccelerationDefinitionModel? natural)) return false;
                    return Set(natural!.DecayRate, "0.1") & Set(natural.InputOffset, "0") & Set(natural.Limit, "1.5");
                case "Jump":
                    if (!Select(formula, AccelerationFormulaType.Jump, out JumpAccelerationDefinitionModel? jump)) return false;
                    return Set(jump!.Smooth, "0.5") & Set(jump.Input, "15") & Set(jump.Output, "1.5");
                case "Sync":
                    if (!Select(formula, AccelerationFormulaType.Synchronous, out SynchronousAccelerationDefinitionModel? sync)) return false;
                    return Set(sync!.SyncSpeed, "15") & Set(sync.Motivity, "1.5") & Set(sync.Gamma, "1") & Set(sync.Smoothness, "0.5");
                default:
                    return false;
            }
        }

        private static bool Select<T>(FormulaAccelModel formula, AccelerationFormulaType type, out T? model) where T : class
        {
            model = null;
            if (!Set(formula.FormulaType, type.ToString()))
                return false;
            model = formula.GetSelectable(type) as T;
            return model != null;
        }

        private static bool Set(IEditableSetting setting, string value)
        {
            setting.InterfaceValue = value;
            return setting.TryUpdateFromInterface();
        }
    }
}
