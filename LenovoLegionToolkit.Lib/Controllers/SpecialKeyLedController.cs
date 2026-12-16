using System;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.SoftwareDisabler;
using LenovoLegionToolkit.Lib.System.Management;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Lib.Controllers;

public sealed class SpecialKeyLedController(FnKeysDisabler fnKeysDisabler)
{
    private readonly SemaphoreSlim _ledGate = new(1, 1);
    private readonly Lazy<Task<bool>> _utilityDataAvailable = new(WMI.LenovoUtilityData.ExistsAsync);

    public Task SetMicrophoneLedAsync(bool muted) =>
        SetLedAsync(muted ? SpecialKeyLedState.MicrophoneOn : SpecialKeyLedState.MicrophoneOff);

    public Task SetSpeakerLedAsync(bool muted) =>
        SetLedAsync(muted ? SpecialKeyLedState.SpeakerOn : SpecialKeyLedState.SpeakerOff);

    private async Task SetLedAsync(SpecialKeyLedState state)
    {
        await _ledGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var mi = await Compatibility.GetMachineInformationAsync().ConfigureAwait(false);
            switch (mi.LegionSeries)
            {
                case LegionSeries.ZhaoYang:
                    if (!await _utilityDataAvailable.Value.ConfigureAwait(false) ||
                        await fnKeysDisabler.GetStatusAsync().ConfigureAwait(false) == SoftwareStatus.Enabled)
                        return;
                    break;
                case LegionSeries.ThinkBook or LegionSeries.IdeaPad or LegionSeries.Motorola or LegionSeries.YOGA:
                    break;
                default:
                    return;
            }

            await WMI.LenovoUtilityData.SetFeatureAsync(state).ConfigureAwait(false);
            Log.Instance.Trace($"LED sync completed [state={state}]");
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"LED sync failed [state={state}]", ex);
        }
        finally
        {
            _ledGate.Release();
        }
    }
}
