using System;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Utils;
using NeoSmart.AsyncLock;

namespace LenovoLegionToolkit.Lib.Features.Hybrid.Notify;

public class DGPUNotify(DGPUGamezoneNotify gamezoneNotify, DGPUCapabilityNotify capabilityNotify, DGPUFeatureFlagsNotify featureFlagsNotify) : IDGPUNotify
{
    private readonly AsyncLock _lock = new();

    private bool _resolved;
    private AbstractDGPUNotify? _dgpuNotify;

    private DGPUCapabilityNotify CapabilityNotify => capabilityNotify;
    private DGPUFeatureFlagsNotify FeatureFlagsNotify => featureFlagsNotify;
    private DGPUGamezoneNotify GamezoneNotify => gamezoneNotify;

    public bool ExperimentalGPUWorkingMode { get; set; }

    public event EventHandler<DgpuAvailabilityChanged>? AvailabilityChanged
    {
        add
        {
            CapabilityNotify.AvailabilityChanged += value;
            FeatureFlagsNotify.AvailabilityChanged += value;
            GamezoneNotify.AvailabilityChanged += value;
        }
        remove
        {
            CapabilityNotify.AvailabilityChanged -= value;
            FeatureFlagsNotify.AvailabilityChanged -= value;
            GamezoneNotify.AvailabilityChanged -= value;
        }
    }

    public async Task<bool> IsSupportedAsync()
    {
        if (AppFlags.Instance.Debug)
        {
            return true;
        }

        var dgpuNotify = await ResolveInternalAsync().ConfigureAwait(false);
        if (dgpuNotify is null)
            return false;
        return await dgpuNotify.IsSupportedAsync().ConfigureAwait(false);
    }

    public async Task NotifyAsync(bool publish = true)
    {
        var dgpuNotify = await ResolveInternalAsync().ConfigureAwait(false) ?? throw new InvalidOperationException($"No supported feature found [type={GetType().Name}]");
        await dgpuNotify.NotifyAsync(publish).ConfigureAwait(false);
    }

    internal async Task<bool> TryNotifyEjectAsync(string instanceId, Func<Task<bool>> canInvokeAsync)
    {
        var dgpuNotify = await ResolveInternalAsync().ConfigureAwait(false);
        return dgpuNotify is not null && await dgpuNotify.IsSupportedAsync().ConfigureAwait(false)
            && await dgpuNotify.TryNotifyEjectAsync(instanceId, canInvokeAsync).ConfigureAwait(false);
    }

    public async Task NotifyLaterIfNeededAsync()
    {
        var dgpuNotify = await ResolveInternalAsync().ConfigureAwait(false) ?? throw new InvalidOperationException($"No supported feature found [type={GetType().Name}]");
        await dgpuNotify.NotifyLaterIfNeededAsync().ConfigureAwait(false);
    }

    private async Task<AbstractDGPUNotify?> ResolveAsync()
    {
        if (!ExperimentalGPUWorkingMode)
            return await GamezoneNotify.IsSupportedAsync().ConfigureAwait(false) ? GamezoneNotify : null;

        if (await CapabilityNotify.IsSupportedAsync().ConfigureAwait(false))
            return CapabilityNotify;

        if (await FeatureFlagsNotify.IsSupportedAsync().ConfigureAwait(false))
            return FeatureFlagsNotify;

        return null;
    }

    private async Task<AbstractDGPUNotify?> ResolveInternalAsync()
    {
        using (await _lock.LockAsync().ConfigureAwait(false))
        {
            if (_resolved)
                return _dgpuNotify;

            _dgpuNotify = await ResolveAsync().ConfigureAwait(false);
            _resolved = true;
            return _dgpuNotify;
        }
    }
}
