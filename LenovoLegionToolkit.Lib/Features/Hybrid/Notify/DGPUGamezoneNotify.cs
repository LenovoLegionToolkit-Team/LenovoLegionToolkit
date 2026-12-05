using System;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.System.Management;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Lib.Features.Hybrid.Notify;

public class DGPUGamezoneNotify : AbstractDGPUNotify
{
    public override async Task<bool> IsSupportedAsync()
    {
        try
        {
            if (AppFlags.Instance.Debug)
            {
                return true;
            }

            var mi = await Compatibility.GetMachineInformationAsync().ConfigureAwait(false);
            return mi is { Properties.SupportsIGPUMode: true };
        }
        catch
        {
            return false;
        }
    }

    protected override Task<bool> NotifyDGPUStatusAsync(bool state, Func<Task<bool>>? canInvokeAsync) =>
        WMI.LenovoGameZoneData.NotifyDGPUStatusAsync(state ? 1 : 0, canInvokeAsync);

    protected override async Task<HardwareId> GetDGPUHardwareIdAsync()
    {
        try
        {
            return await WMI.LenovoGameZoneData.GetDGPUHWIdAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            return HardwareId.Empty;
        }
    }
}
