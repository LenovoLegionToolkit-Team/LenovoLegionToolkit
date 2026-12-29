using System.Collections.Generic;
using LenovoLegionToolkit.Lib.Automation.Pipeline;
using LenovoLegionToolkit.Lib.Automation.Pipeline.Triggers;
using LenovoLegionToolkit.Lib.Automation.Resources;
using LenovoLegionToolkit.Lib.Automation.Steps;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.Lib.Extensions;

namespace LenovoLegionToolkit.Lib.Automation.Utils;

public class AutomationSettings() : AbstractSettings<AutomationSettings.AutomationSettingsStore>("automation.json")
{
    public class AutomationSettingsStore
    {
        public bool IsEnabled { get; set; }

        public bool TimesAreLocal { get; set; }

        public List<AutomationPipeline> Pipelines { get; set; } = [];
    }

    protected override AutomationSettingsStore Default => new()
    {
        TimesAreLocal = true,

        Pipelines =
        {
            new AutomationPipeline
            {
                Trigger = new ACAdapterConnectedAutomationPipelineTrigger(),
                Steps = { new PowerModeAutomationStep(PowerModeState.Balance) },
            },
            new AutomationPipeline
            {
                Trigger = new ACAdapterDisconnectedAutomationPipelineTrigger(),
                Steps = { new PowerModeAutomationStep(PowerModeState.Quiet) },
            },
            new AutomationPipeline
            {
                Name = Resource.DeactivateGpuQuickAction_Title,
                Steps = { new DeactivateGPUAutomationStep(DeactivateGPUAutomationStepState.KillApps) },
            },
        },
    };

    public override AutomationSettingsStore? LoadStore()
    {
        AutomationSettingsStore? store = base.LoadStore();

        if (store != null && !store.TimesAreLocal)
        {
            foreach (var pipeline in store.Pipelines)
            {
                if (pipeline.Trigger != null)
                    pipeline.Trigger = ConvertTrigger(pipeline.Trigger);
            }
            store.TimesAreLocal = true;

            Store = store;
            Save();
        }

        return store;
    }

    private static IAutomationPipelineTrigger ConvertTrigger(IAutomationPipelineTrigger trigger)
    {
        if (trigger is ITimeAutomationPipelineTrigger t && t.Time != null)
            return t.DeepCopy(t.IsSunrise, t.IsSunset, ToLocal(t.Time.Value), t.Days);

        return trigger;
    }

    private static Time ToLocal(Time utc)
    {
        var local = DateTimeExtensions.UtcFrom(utc.Hour, utc.Minute, utc.Second).ToLocalTime();

        return new Time(local.Hour, local.Minute, local.Second);
    }
}
