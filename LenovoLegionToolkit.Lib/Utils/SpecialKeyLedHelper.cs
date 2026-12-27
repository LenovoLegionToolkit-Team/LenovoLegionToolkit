using System;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.System.Management;

namespace LenovoLegionToolkit.Lib.Utils;

public static class SpecialKeyLedHelper
{
    private static MachineInformation? _cachedMachineInformation;
    private static bool? _isSupported;

    public static async Task<bool> IsSupportedAsync()
    {
        if (_isSupported.HasValue)
            return _isSupported.Value;

        _cachedMachineInformation ??= await Compatibility.GetMachineInformationAsync().ConfigureAwait(false);

        var isSupportedSeries = _cachedMachineInformation.Value.LegionSeries is
            LegionSeries.ThinkBook or
            LegionSeries.IdeaPad or
            LegionSeries.Motorola or
            LegionSeries.YOGA;

        if (!isSupportedSeries)
        {
            _isSupported = false;
            return false;
        }

        var exists = await WMI.LenovoUtilityData.ExistsAsync().ConfigureAwait(false);
        if (exists)
            _isSupported = true;

        return exists;
    }

    public static async Task<bool> SetLedAsync(SpecialKeyLedState state)
    {
        try
        {
            if (!await IsSupportedAsync().ConfigureAwait(false))
                return false;

            var result = await WMI.LenovoUtilityData.SetFeatureAsync(state).ConfigureAwait(false);
            if (result != 0)
            {
                Log.Instance.Trace($"LED sync returned non-zero status [state={state}, result={result}]");
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"LED sync failed [state={state}]", ex);
            return false;
        }
    }
}
