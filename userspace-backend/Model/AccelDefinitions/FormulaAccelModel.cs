using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using userspace_backend.Data.Profiles;
using userspace_backend.Data.Profiles.Accel;
using userspace_backend.Data.Profiles.Accel.Formula;
using userspace_backend.Model.AccelDefinitions.Formula;
using userspace_backend.Model.EditableSettings;
using static userspace_backend.Data.Profiles.Accel.FormulaAccel;

namespace userspace_backend.Model.AccelDefinitions
{
    public interface IFormulaAccelModel:
        IAccelDefinitionModelSpecific<FormulaAccel>,
        IEditableSettingsSelector<AccelerationFormulaType, FormulaAccel>
    {
        IEditableSettingSpecific<AccelerationFormulaType> FormulaType { get; }

        IEditableSettingSpecific<bool> Gain { get; }
    }

    public class FormulaAccelModel : 
        EditableSettingsSelectableSelector<AccelerationFormulaType, FormulaAccel, Acceleration>,
        IFormulaAccelModel
    {
        public const string SelectionDIKey = $"{nameof(FormulaAccelModel)}.{nameof(Selection)}";
        public const string GainDIKey = $"{nameof(FormulaAccelModel)}.{nameof(Gain)}";

        public FormulaAccelModel(
            IServiceProvider serviceProvider,
            [FromKeyedServices(SelectionDIKey)]IEditableSettingSpecific<AccelerationFormulaType> formulaType,
            [FromKeyedServices(GainDIKey)]IEditableSettingSpecific<bool> gain)
            : base(serviceProvider, formulaType, [gain], [])
        {
            Gain = gain;
        }

        public IEditableSettingSpecific<AccelerationFormulaType> FormulaType => Selection;

        public IEditableSettingSpecific<bool> Gain { get; set; }

        // The gain switch lives here, not on the curve models, so it has to be added to
        // what they produce. Upstream left it out of both: the driver always got
        // gain = false (velocity mode) and the setting was lost on every save.
        public AccelArgs MapToDriver()
        {
            var args = ((IAccelDefinitionModel)Selected)?.MapToDriver() ?? userspace_backend.Common.DriverDefaults.Args();
            args.gain = Gain.ModelValue;
            return args;
        }

        public override FormulaAccel MapToData()
        {
            var data = base.MapToData();
            if (data != null)
                data.Gain = Gain.ModelValue;
            return data;
        }

        protected override bool TryMapEditableSettingsCollectionsFromData(FormulaAccel data)
        {
            return Selected.TryMapFromData(data);
        }

        protected override bool TryMapEditableSettingsFromData(FormulaAccel data)
        {
            // Select the formula from the data first. Without this the collections step
            // maps e.g. ClassicAccel data onto whichever formula was selected before
            // (Synchronous by default), the cast fails and the whole load is rejected.
            return FormulaType.TryUpdateModelDirectly(data.FormulaType)
                & Gain.TryUpdateModelDirectly(data.Gain);
        }
    }
}
