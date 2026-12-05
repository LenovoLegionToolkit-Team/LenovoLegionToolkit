using System;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Controllers;
using LenovoLegionToolkit.Lib.Extensions;
using LenovoLegionToolkit.Lib.System;
using LenovoLegionToolkit.Lib.System.Management;
using LenovoLegionToolkit.Lib.Utils;
using Windows.Win32;
using Windows.Win32.Devices.DeviceAndDriverInstallation;
using Windows.Win32.Foundation;

namespace LenovoLegionToolkit.Lib.Features.Hybrid.Notify;

public abstract partial class AbstractDGPUNotify : IDGPUNotify
{
    [GeneratedRegex("pci#ven_([0-9A-Fa-f]{4})|dev_([0-9A-Fa-f]{4})")]
    private static partial Regex HardwareIdRegex();

    private readonly object _lock = new();

    private CancellationTokenSource? _notifyLaterCancellationTokenSource;
    private bool _lastAvailability = true;
    private long _availabilitySequence;

    public event EventHandler<DgpuAvailabilityChanged>? AvailabilityChanged;

    public abstract Task<bool> IsSupportedAsync();

    public Task NotifyAsync(bool publish = true) => NotifyCoreAsync(publish);

    internal Task<bool> TryNotifyEjectAsync(string instanceId, Func<Task<bool>> canInvokeAsync) =>
        NotifyCoreAsync(publish: false, instanceId, canInvokeAsync);

    private async Task<bool> NotifyCoreAsync(bool publish, string? instanceId = null, Func<Task<bool>>? canInvokeAsync = null,
        CancellationTokenSource? scheduledSource = null)
    {
        var isEjectNotification = canInvokeAsync is not null;
        CancellationTokenSource? pending;
        lock (_lock)
        {
            pending = scheduledSource ?? _notifyLaterCancellationTokenSource;
        }

        var availabilityRead = false;
        try
        {
            var gpuController = IoCContainer.Resolve<GPUController>();
            if (gpuController.IsRestarting)
                return false;

            var dgpuHardwareId = await GetDGPUHardwareIdAsync().ConfigureAwait(false);
            if (scheduledSource?.IsCancellationRequested == true
                || string.IsNullOrEmpty(dgpuHardwareId.Vendor) || string.IsNullOrEmpty(dgpuHardwareId.Device))
                return false;

            var isAvailable = IsDGPUAvailable(dgpuHardwareId, instanceId);
            if (gpuController.IsRestarting || (!isAvailable && (instanceId is not null || !Devices.IsDisplayDeviceAbsent(dgpuHardwareId))))
            {
                return false;
            }

            availabilityRead = true;
            if (!isEjectNotification)
            {
                if (scheduledSource is null)
                    ReleasePendingNotification(pending, cancel: true);
                PublishAvailabilityChange(isAvailable, publish);
            }

            if (isAvailable && !isEjectNotification && IoCContainer.TryResolve<HybridModeFeature>() is { } hybridModeFeature)
            {
                canInvokeAsync = async () => !await hybridModeFeature.IsEjectModeAsync().ConfigureAwait(false);
            }

            async Task<bool> CanNotifyAsync()
            {
                if (gpuController.IsRestarting || scheduledSource?.IsCancellationRequested == true)
                {
                    return false;
                }

                if (!isAvailable)
                {
                    return Devices.IsDisplayDeviceAbsent(dgpuHardwareId) && !gpuController.IsRestarting;
                }

                return (canInvokeAsync is null || await canInvokeAsync().ConfigureAwait(false)) && !gpuController.IsRestarting;
            }

            if (!await NotifyDGPUStatusAsync(isAvailable, CanNotifyAsync).ConfigureAwait(false))
            {
                return false;
            }

            if (isEjectNotification)
            {
                ReleasePendingNotification(pending, cancel: true);
            }

            Log.Instance.Trace($"Notified BIOS of dGPU availability. [available={isAvailable}]");
            return true;
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to notify.", ex);
            return false;
        }
        finally
        {
            if (publish && !availabilityRead)
            {
                SchedulePendingNotification(replacePending: false);
            }
        }
    }

    private void PublishAvailabilityChange(bool isAvailable, bool showNotification)
    {
        DgpuAvailabilityChanged availability;
        lock (_lock)
        {
            if (_lastAvailability == isAvailable)
            {
                return;
            }

            _lastAvailability = isAvailable;
            availability = new(++_availabilitySequence, isAvailable, showNotification);
        }

        try
        {
            AvailabilityChanged?.Invoke(this, availability);
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to publish dGPU availability.", ex);
        }
    }

    private void ReleasePendingNotification(CancellationTokenSource? pending, bool cancel)
    {
        if (pending is null)
            return;

        lock (_lock)
        {
            if (!ReferenceEquals(_notifyLaterCancellationTokenSource, pending))
            {
                return;
            }

            _notifyLaterCancellationTokenSource = null;
        }

        if (cancel)
        {
            pending.Cancel();
        }

        pending.Dispose();
    }

    public Task NotifyLaterIfNeededAsync()
    {
        SchedulePendingNotification(replacePending: true);
        return Task.CompletedTask;
    }

    private void SchedulePendingNotification(bool replacePending)
    {
        CancellationTokenSource source;
        CancellationTokenSource? previous;
        CancellationToken token;
        lock (_lock)
        {
            previous = _notifyLaterCancellationTokenSource;
            if (!replacePending && previous is not null)
            {
                return;
            }

            source = new CancellationTokenSource();
            token = source.Token;
            _notifyLaterCancellationTokenSource = source;
        }

        previous?.Cancel();
        previous?.Dispose();
        _ = NotifyAfterDelayAsync(source, token);
    }

    private async Task NotifyAfterDelayAsync(CancellationTokenSource source, CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Log.Instance.Trace($"Retrying dGPU availability notification.");
            await NotifyCoreAsync(false, scheduledSource: source).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { /* Ignore */ }
        finally
        {
            ReleasePendingNotification(source, cancel: false);
        }
    }

    protected abstract Task<bool> NotifyDGPUStatusAsync(bool state, Func<Task<bool>>? canInvokeAsync);

    protected abstract Task<HardwareId> GetDGPUHardwareIdAsync();

    private unsafe bool IsDGPUAvailable(HardwareId dgpuHardwareId, string? instanceId = null)
    {
        uint? targetDevInst = null;
        if (instanceId is not null)
        {
            fixed (char* instanceIdPtr = instanceId)
            {
                if (PInvoke.CM_Locate_DevNode(out var devInst, instanceIdPtr, CM_LOCATE_DEVNODE_FLAGS.CM_LOCATE_DEVNODE_NORMAL) != CONFIGRET.CR_SUCCESS)
                {
                    return false;
                }

                targetDevInst = devInst;
            }
        }

        var guidDisplayDeviceArrival = PInvoke.GUID_DISPLAY_DEVICE_ARRIVAL;
        using var deviceHandle = PInvoke.SetupDiGetClassDevs(guidDisplayDeviceArrival,
            null,
            HWND.Null,
            SETUP_DI_GET_CLASS_DEVS_FLAGS.DIGCF_DEVICEINTERFACE | SETUP_DI_GET_CLASS_DEVS_FLAGS.DIGCF_PRESENT | SETUP_DI_GET_CLASS_DEVS_FLAGS.DIGCF_PROFILE);

        uint index = 0;
        while (true)
        {
            var currentIndex = index;
            index++;

            var deviceInfoData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            var result1 = PInvoke.SetupDiEnumDeviceInfo(deviceHandle, currentIndex, ref deviceInfoData);
            if (!result1)
            {
                if (Marshal.GetLastWin32Error() == PInvokeExtensions.ERROR_NO_MORE_ITEMS)
                    break;

                PInvokeExtensions.ThrowIfWin32Error("SetupDiEnumDeviceInfo");
            }

            if (targetDevInst is { } target && deviceInfoData.DevInst != target)
            {
                continue;
            }

            var deviceInterfaceData = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            var result2 = targetDevInst is null
                ? PInvoke.SetupDiEnumDeviceInterfaces(deviceHandle, null, guidDisplayDeviceArrival, currentIndex, ref deviceInterfaceData)
                : PInvoke.SetupDiEnumDeviceInterfaces(deviceHandle, deviceInfoData, guidDisplayDeviceArrival, 0, ref deviceInterfaceData);
            if (!result2)
                PInvokeExtensions.ThrowIfWin32Error("SetupDiEnumDeviceInterfaces");

            var requiredSize = 0u;
            _ = PInvoke.SetupDiGetDeviceInterfaceDetail(new HDEVINFO(deviceHandle.DangerousGetHandle()), &deviceInterfaceData, null, 0, &requiredSize, null);

            string devicePath;
            var output = IntPtr.Zero;
            try
            {
                output = Marshal.AllocHGlobal((int)requiredSize);
                var deviceDetailData = (SP_DEVICE_INTERFACE_DETAIL_DATA_W*)output.ToPointer();
                deviceDetailData->cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DETAIL_DATA_W>();

                var result3 = PInvoke.SetupDiGetDeviceInterfaceDetail(new HDEVINFO(deviceHandle.DangerousGetHandle()), &deviceInterfaceData, deviceDetailData, requiredSize, null, null);
                if (!result3)
                    PInvokeExtensions.ThrowIfWin32Error("SetupDiGetDeviceInterfaceDetail");

                fixed (char* e0Ptr = &deviceDetailData->DevicePath.e0)
                    devicePath = new string(e0Ptr);
            }
            finally
            {
                Marshal.FreeHGlobal(output);
            }

            if (!devicePath.Contains(guidDisplayDeviceArrival.ToString()))
                continue;

            if (dgpuHardwareId != HardwareIdFromDevicePath(devicePath))
                continue;

            if (PInvoke.CM_Get_DevNode_Status(out var status, out _, deviceInfoData.DevInst, 0) != 0)
                continue;

            if (status.HasFlag(CM_DEVNODE_STATUS_FLAGS.DN_HAS_PROBLEM))
                continue;

            return true;
        }

        return false;
    }

    private static HardwareId HardwareIdFromDevicePath(string devicePath)
    {
        try
        {
            var matches = HardwareIdRegex().Matches(devicePath);
            if (matches.Count != 2)
                return default;

            var vendor = matches[0].Groups[1].Value;
            var device = matches[1].Groups[2].Value;

            return new(vendor, device);
        }
        catch
        {
            return default;
        }
    }
}
