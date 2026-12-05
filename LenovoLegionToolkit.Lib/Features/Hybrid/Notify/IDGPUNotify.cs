using System;
using System.Threading.Tasks;

namespace LenovoLegionToolkit.Lib.Features.Hybrid.Notify;

public interface IDGPUNotify
{
    public event EventHandler<DgpuAvailabilityChanged>? AvailabilityChanged;

    Task<bool> IsSupportedAsync();
    Task NotifyAsync(bool publish = true);
    Task NotifyLaterIfNeededAsync();
}
