using System;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.SoftwareDisabler;
using LenovoLegionToolkit.Lib.System.Management;

namespace LenovoLegionToolkit.Lib.Utils;

public static class SpecialKeyLedHelper
{
    // VolumeListener can start before the IoC container has finished building.
    private static readonly FnKeysDisabler FnKeys = new();

    public static async Task SetLedAsync(SpecialKeyLedState state)
    {
        try
        {
            var mi = await Compatibility.GetMachineInformationAsync().ConfigureAwait(false);
            if (mi.LegionSeries is not (LegionSeries.ThinkBook or LegionSeries.IdeaPad or
                LegionSeries.Motorola or LegionSeries.YOGA or LegionSeries.ZhaoYang))
                return;

            // Volume notifications also arrive when Lenovo's hotkey service owns the LEDs.
            if (mi.LegionSeries == LegionSeries.ZhaoYang &&
                await FnKeys.GetStatusAsync().ConfigureAwait(false) == SoftwareStatus.Enabled)
                return;

            await WMI.LenovoUtilityData.SetFeatureAsync(state).ConfigureAwait(false);
            Log.Instance.Trace($"LED sync completed [state={state}]");
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"LED sync failed [state={state}]", ex);
        }
    }
}
