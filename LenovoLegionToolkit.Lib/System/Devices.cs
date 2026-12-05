using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Extensions;
using LenovoLegionToolkit.Lib.Utils;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Devices.DeviceAndDriverInstallation;
using Windows.Win32.Devices.HumanInterfaceDevice;
using Windows.Win32.Devices.Properties;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.Power;


namespace LenovoLegionToolkit.Lib.System;

public static class Devices
{
    private static readonly Lock Lock = new();

    private static SafeFileHandle? _battery;
    private static SafeFileHandle? _rgbKeyboard;
    private static List<SafeFileHandle>? _spectrumRgbKeyboards;

    #region All devices

    public static List<Device> GetAll()
    {
        using var deviceInfoSet = PInvoke.SetupDiGetClassDevs(null as Guid?,
            null,
            HWND.Null,
            SETUP_DI_GET_CLASS_DEVS_FLAGS.DIGCF_ALLCLASSES);

        if (deviceInfoSet.IsInvalid)
            return [];

        var devices = new List<Device>();

        var index = 0u;
        while (true)
        {
            var currentIndex = index;
            index++;

            var deviceInfoData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            if (!PInvoke.SetupDiEnumDeviceInfo(deviceInfoSet, currentIndex, ref deviceInfoData))
            {
                if (Marshal.GetLastWin32Error() == PInvokeExtensions.ERROR_NO_MORE_ITEMS)
                    break;

                continue;
            }

            var (removable, isDisconnected) = GetFlags(deviceInfoData);

            if (isDisconnected)
            {
                var capabilities = (CM_DEVCAP)GetUInt32Property(deviceInfoSet, deviceInfoData, PInvoke.DEVPKEY_Device_Capabilities);
                removable = capabilities.HasFlag(CM_DEVCAP.CM_DEVCAP_REMOVABLE);
            }

            var name = GetStringProperty(deviceInfoSet, deviceInfoData, PInvoke.DEVPKEY_NAME);
            var description = GetStringProperty(deviceInfoSet, deviceInfoData, PInvoke.DEVPKEY_Device_DeviceDesc);
            var busReportedDeviceDescription = GetStringProperty(deviceInfoSet, deviceInfoData, PInvoke.DEVPKEY_Device_BusReportedDeviceDesc);
            var deviceInstanceId = GetStringProperty(deviceInfoSet, deviceInfoData, PInvoke.DEVPKEY_Device_InstanceId);
            var classGuid = GetGuidProperty(deviceInfoSet, deviceInfoData, PInvoke.DEVPKEY_Device_ClassGuid);
            var className = GetClassName(classGuid);

            if (deviceInstanceId.Contains("ROOT"))
                continue;

            devices.Add(new(name, description, busReportedDeviceDescription, deviceInstanceId, classGuid, className, removable, isDisconnected));
        }

        return devices;
    }

    private static unsafe string GetClassName(Guid guid)
    {
        var requiredSize = 0u;
        PInvoke.SetupDiClassNameFromGuid(guid, [], out requiredSize);

        var chars = new char[requiredSize];
        PInvoke.SetupDiClassNameFromGuid(guid, chars, out _);
        return chars.ToString() ?? string.Empty;
    }

    private static unsafe string GetStringProperty(SetupDiDestroyDeviceInfoListSafeHandle deviceInfoSet, SP_DEVINFO_DATA deviceInfoData, DEVPROPKEY propertyKey)
    {
        var requiredSize = 0u;
        PInvoke.SetupDiGetDeviceProperty(deviceInfoSet, deviceInfoData, propertyKey, out var propertyType, null, out requiredSize, 0);

        if (propertyType == DEVPROPTYPE.DEVPROP_TYPE_EMPTY)
            return string.Empty;

        if (propertyType != DEVPROPTYPE.DEVPROP_TYPE_STRING)
            throw new InvalidOperationException("Device property is not a string");

        var buffer = new byte[requiredSize];
        var propertyBuffer = new Span<byte>(buffer);
        PInvoke.SetupDiGetDeviceProperty(deviceInfoSet, deviceInfoData, propertyKey, out _, propertyBuffer, out _, 0);

        return Encoding.Unicode.GetString(buffer).TrimEnd('\0');
    }

    private static unsafe uint GetUInt32Property(SetupDiDestroyDeviceInfoListSafeHandle deviceInfoSet, SP_DEVINFO_DATA deviceInfoData, DEVPROPKEY propertyKey)
    {
        var requiredSize = 0u;
        PInvoke.SetupDiGetDeviceProperty(deviceInfoSet, deviceInfoData, propertyKey, out var propertyType, null, out requiredSize, 0);

        if (propertyType == DEVPROPTYPE.DEVPROP_TYPE_EMPTY)
            return 0;

        if (propertyType != DEVPROPTYPE.DEVPROP_TYPE_UINT32)
            throw new InvalidOperationException("Device property is not a string");

        var buffer = new byte[requiredSize];
        var propertyBuffer = new Span<byte>(buffer);
        PInvoke.SetupDiGetDeviceProperty(deviceInfoSet, deviceInfoData, propertyKey, out _, propertyBuffer, out _, 0);

        return BitConverter.ToUInt32(buffer);
    }

    private static unsafe Guid GetGuidProperty(SetupDiDestroyDeviceInfoListSafeHandle deviceInfoSet, SP_DEVINFO_DATA deviceInfoData, DEVPROPKEY propertyKey)
    {
        var requiredSize = 0u;
        PInvoke.SetupDiGetDeviceProperty(deviceInfoSet, deviceInfoData, propertyKey, out var propertyType, null, out requiredSize, 0);

        if (propertyType == DEVPROPTYPE.DEVPROP_TYPE_EMPTY)
            return Guid.Empty;

        if (propertyType != DEVPROPTYPE.DEVPROP_TYPE_GUID)
            throw new InvalidOperationException("Device property is not a GUID");

        var buffer = new byte[requiredSize];
        var propertyBuffer = new Span<byte>(buffer);
        PInvoke.SetupDiGetDeviceProperty(deviceInfoSet, deviceInfoData, propertyKey, out _, propertyBuffer, out _, 0);

        return new Guid(buffer);
    }

    private static (bool noShow, bool disconnected) GetFlags(SP_DEVINFO_DATA deviceInfoData)
    {
        var result = PInvoke.CM_Get_DevNode_Status(out var flags, out _, deviceInfoData.DevInst, 0);
        return (flags.HasFlag(CM_DEVNODE_STATUS_FLAGS.DN_REMOVABLE), result == CONFIGRET.CR_NO_SUCH_DEVINST);
    }

    #endregion

    #region Battery

    private static readonly TimeSpan BatteryProbeInterval = TimeSpan.FromSeconds(15);

    private static DateTime _batteryProbedAt = DateTime.MinValue;

    public static bool TryGetBattery(out SafeFileHandle? battery)
    {
        lock (Lock)
        {
            if (_battery is not null)
            {
                battery = _battery;
                return true;
            }

            if (DateTime.UtcNow - _batteryProbedAt < BatteryProbeInterval)
            {
                battery = null;
                return false;
            }

            _batteryProbedAt = DateTime.UtcNow;

            var candidates = OpenBatteryDeviceHandles();
            try
            {
                foreach (var candidate in candidates)
                {
                    if (!PInvokeExtensions.TryDeviceIoControl(candidate, PInvoke.IOCTL_BATTERY_QUERY_TAG, 0u, out uint tag) || tag == 0)
                    {
                        continue;
                    }

                    _battery = candidate;
                    battery = candidate;
                    return true;
                }
            }
            finally
            {
                foreach (var candidate in candidates)
                {
                    if (!ReferenceEquals(candidate, _battery))
                    {
                        candidate.Dispose();
                    }
                }
            }

            battery = null;
            return false;
        }
    }

    public static void InvalidateBattery()
    {
        lock (Lock)
        {
            _battery?.Dispose();
            _battery = null;
            _batteryProbedAt = DateTime.MinValue;
        }
    }

    private static unsafe List<SafeFileHandle> OpenBatteryDeviceHandles()
    {
        var handles = new List<SafeFileHandle>();

        var devClassBatteryGuid = PInvoke.GUID_DEVCLASS_BATTERY;
        using var deviceHandle = PInvoke.SetupDiGetClassDevs(devClassBatteryGuid,
            null,
            HWND.Null,
            SETUP_DI_GET_CLASS_DEVS_FLAGS.DIGCF_PRESENT | SETUP_DI_GET_CLASS_DEVS_FLAGS.DIGCF_DEVICEINTERFACE);

        if (deviceHandle.IsInvalid)
        {
            Log.Instance.Trace($"Failed to enumerate battery devices. [error={Marshal.GetLastWin32Error()}]");
            return handles;
        }

        for (uint index = 0; ; index++)
        {
            var deviceInterfaceData = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            if (!PInvoke.SetupDiEnumDeviceInterfaces(deviceHandle, null, devClassBatteryGuid, index, ref deviceInterfaceData))
            {
                var errorCode = Marshal.GetLastWin32Error();
                if (errorCode != PInvokeExtensions.ERROR_NO_MORE_ITEMS)
                {
                    Log.Instance.Trace($"Failed to enumerate battery device interfaces. [index={index}, error={errorCode}]");
                }

                break;
            }

            var fileHandle = OpenBatteryDeviceHandle(deviceHandle, deviceInterfaceData);
            if (fileHandle is not null)
            {
                handles.Add(fileHandle);
            }
        }

        return handles;
    }

    private static unsafe SafeFileHandle? OpenBatteryDeviceHandle(SetupDiDestroyDeviceInfoListSafeHandle deviceHandle, SP_DEVICE_INTERFACE_DATA deviceInterfaceData)
    {
        var requiredSize = 0u;
        _ = PInvoke.SetupDiGetDeviceInterfaceDetail(new HDEVINFO(deviceHandle.DangerousGetHandle()), &deviceInterfaceData, null, 0, &requiredSize, null);

        if (requiredSize == 0)
        {
            return null;
        }

        string devicePath;
        var output = IntPtr.Zero;
        try
        {
            output = Marshal.AllocHGlobal((int)requiredSize);
            var deviceDetailData = (SP_DEVICE_INTERFACE_DETAIL_DATA_W*)output.ToPointer();
            deviceDetailData->cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DETAIL_DATA_W>();

            if (!PInvoke.SetupDiGetDeviceInterfaceDetail(new HDEVINFO(deviceHandle.DangerousGetHandle()), &deviceInterfaceData, deviceDetailData, requiredSize, null, null))
            {
                Log.Instance.Trace($"Failed to get battery device interface detail. [error={Marshal.GetLastWin32Error()}]");
                return null;
            }

            fixed (char* e0Ptr = &deviceDetailData->DevicePath.e0)
                devicePath = new string(e0Ptr);
        }
        finally
        {
            Marshal.FreeHGlobal(output);
        }

        var fileHandle = PInvoke.CreateFile(devicePath,
            (uint)FILE_ACCESS_RIGHTS.FILE_READ_DATA | (uint)FILE_ACCESS_RIGHTS.FILE_WRITE_DATA,
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE,
            null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_NORMAL,
            null);

        if (fileHandle.IsInvalid)
        {
            Log.Instance.Trace($"Failed to open battery device. [path={devicePath}, error={Marshal.GetLastWin32Error()}]");
            return null;
        }

        return fileHandle;
    }

    #endregion

    #region Keyboard

    public static SafeFileHandle? GetRGBKeyboard(bool forceRefresh = false)
    {
        if (_rgbKeyboard is not null && !forceRefresh)
            return _rgbKeyboard;

        lock (Lock)
        {
            if (_rgbKeyboard is not null && !forceRefresh)
                return _rgbKeyboard;

            const ushort vendorId = 0x048D;
            const ushort productIdMasked = 0xC900;
            const ushort productIdMask = 0xFF00;
            const ushort descriptorLength = 0x21;

            _rgbKeyboard = FindHidDevice(vendorId, productIdMask, productIdMasked, descriptorLength);
        }

        return _rgbKeyboard;
    }

    public static Task<List<SafeFileHandle>> GetSpectrumRGBKeyboardsAsync(bool forceRefresh = false)
    {
        if (!forceRefresh && _spectrumRgbKeyboards is not null)
        {
            return Task.FromResult(_spectrumRgbKeyboards);
        }

        lock (Lock)
        {
            if (forceRefresh || _spectrumRgbKeyboards is null)
            {
                const ushort vendorId = 0x048D;
                const ushort descriptorLength = 0x03C0;

                _spectrumRgbKeyboards = FindHidDevices(vendorId, descriptorLength);
            }

            return Task.FromResult(_spectrumRgbKeyboards);
        }
    }

    private static unsafe SafeFileHandle? FindHidDevice(ushort vendorId, ushort productIdMask, ushort productIdMasked, ushort descriptorLength)
    {
        PInvoke.HidD_GetHidGuid(out var devClassHidGuid);

        using var deviceHandle = PInvoke.SetupDiGetClassDevs(devClassHidGuid,
            null,
            HWND.Null,
            SETUP_DI_GET_CLASS_DEVS_FLAGS.DIGCF_PRESENT | SETUP_DI_GET_CLASS_DEVS_FLAGS.DIGCF_DEVICEINTERFACE);

        uint index = 0;
        while (true)
        {
            var currentIndex = index;
            index++;

            var deviceInfoData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            var result1 = PInvoke.SetupDiEnumDeviceInfo(deviceHandle, currentIndex, ref deviceInfoData);
            if (!result1)
            {
                var errorCode = Marshal.GetLastWin32Error();
                if (errorCode == PInvokeExtensions.ERROR_NO_MORE_ITEMS)
                    break;

                PInvokeExtensions.ThrowIfWin32Error(errorCode, "SetupDiEnumDeviceInfo");
            }

            var deviceInterfaceData = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };

            var result2 = PInvoke.SetupDiEnumDeviceInterfaces(deviceHandle, null, devClassHidGuid, currentIndex,
                ref deviceInterfaceData);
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
                    PInvokeExtensions.ThrowIfWin32Error("SetupDiEnumDeviceInterfaces");

                fixed (char* e0Ptr = &deviceDetailData->DevicePath.e0)
                    devicePath = new string(e0Ptr);
            }
            finally
            {
                Marshal.FreeHGlobal(output);
            }

            var fileHandle = PInvoke.CreateFile(devicePath,
                (uint)FILE_ACCESS_RIGHTS.FILE_READ_DATA | (uint)FILE_ACCESS_RIGHTS.FILE_WRITE_DATA,
                FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE,
                null,
                FILE_CREATION_DISPOSITION.OPEN_EXISTING,
                FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_NORMAL,
                null);

            if (!PInvoke.HidD_GetAttributes(fileHandle, out var hidAttributes))
                continue;

            PHIDP_PREPARSED_DATA preParsedData = default;
            try
            {
                PInvoke.HidD_GetPreparsedData(fileHandle, out preParsedData);
                PInvoke.HidP_GetCaps(preParsedData, out var caps);

                if (hidAttributes.VendorID == vendorId && (hidAttributes.ProductID & productIdMask) == productIdMasked && caps.FeatureReportByteLength == descriptorLength)
                {
                    Log.Instance.Trace($"Found device. [vendorId={hidAttributes.VendorID:X2}, productId={hidAttributes.ProductID:X2}, descriptorLength={caps.FeatureReportByteLength}]");

                    return fileHandle;
                }
            }
            finally
            {
                PInvoke.HidD_FreePreparsedData(preParsedData);
            }
        }

        return null;
    }

    public static unsafe List<SafeFileHandle> FindHidDevices(ushort vendorId, ushort descriptorLength)
    {
        var devices = new List<SafeFileHandle>();
        PInvoke.HidD_GetHidGuid(out var devClassHidGuid);

        using var deviceHandle = PInvoke.SetupDiGetClassDevs(devClassHidGuid,
            null,
            HWND.Null,
            SETUP_DI_GET_CLASS_DEVS_FLAGS.DIGCF_PRESENT | SETUP_DI_GET_CLASS_DEVS_FLAGS.DIGCF_DEVICEINTERFACE);

        uint index = 0;
        while (true)
        {
            var currentIndex = index;
            index++;

            var deviceInfoData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            var result1 = PInvoke.SetupDiEnumDeviceInfo(deviceHandle, currentIndex, ref deviceInfoData);
            if (!result1)
            {
                var errorCode = Marshal.GetLastWin32Error();
                if (errorCode == PInvokeExtensions.ERROR_NO_MORE_ITEMS)
                    break;

                PInvokeExtensions.ThrowIfWin32Error(errorCode, "SetupDiEnumDeviceInfo");
            }

            var deviceInterfaceData = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };

            var result2 = PInvoke.SetupDiEnumDeviceInterfaces(deviceHandle, null, devClassHidGuid, currentIndex,
                ref deviceInterfaceData);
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
                    PInvokeExtensions.ThrowIfWin32Error("SetupDiEnumDeviceInterfaces");

                fixed (char* e0Ptr = &deviceDetailData->DevicePath.e0)
                    devicePath = new string(e0Ptr);
            }
            finally
            {
                Marshal.FreeHGlobal(output);
            }

            var fileHandle = PInvoke.CreateFile(devicePath,
                (uint)FILE_ACCESS_RIGHTS.FILE_READ_DATA | (uint)FILE_ACCESS_RIGHTS.FILE_WRITE_DATA,
                FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE,
                null,
                FILE_CREATION_DISPOSITION.OPEN_EXISTING,
                FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_NORMAL,
                null);

            if (fileHandle.IsInvalid)
                continue;

            if (!PInvoke.HidD_GetAttributes(fileHandle, out var hidAttributes))
            {
                fileHandle.Dispose();
                continue;
            }

            PHIDP_PREPARSED_DATA preParsedData = default;
            try
            {
                PInvoke.HidD_GetPreparsedData(fileHandle, out preParsedData);
                PInvoke.HidP_GetCaps(preParsedData, out var caps);

                if (hidAttributes.VendorID == vendorId &&
                    caps.FeatureReportByteLength == descriptorLength)
                {
                    Log.Instance.Trace($"Found device. [vendorId={hidAttributes.VendorID:X2}, productId={hidAttributes.ProductID:X2}, descriptorLength={caps.FeatureReportByteLength}]");

                    devices.Add(fileHandle);
                }
                else
                {
                    fileHandle.Dispose();
                }
            }
            finally
            {
                if (preParsedData != IntPtr.Zero)
                    PInvoke.HidD_FreePreparsedData(preParsedData);
            }
        }

        return devices;
    }

    #endregion

    #region PCI NVIDIA GPU Power State
    public readonly record struct NvidiaGpuPowerSnapshot(
        NvidiaGpuKernelPowerState GpuState,
        bool HasActiveSiblingDevice,
        string? ActiveSiblingNames,
        bool IsD3 = false,
        uint? ProblemCode = null);

    public static NvidiaGpuKernelPowerState GetNvidiaGpuKernelPowerState(string? cachedInstanceId, out string? resolvedInstanceId)
        => GetNvidiaGpuPowerSnapshot(cachedInstanceId, out resolvedInstanceId, inspectSiblings: false).GpuState;

    internal static bool IsDisplayDeviceAbsent(HardwareId hardwareId)
    {
        var prefix = $@"PCI\VEN_{hardwareId.Vendor}&DEV_{hardwareId.Device}&";
        TryLocatePresentDisplayDevNode(null, prefix, out _, out _, out var absenceConfirmed, out _);
        return absenceConfirmed;
    }

    internal static bool? HasStartedNvidiaDisplayDevice()
    {
        try
        {
            if (TryLocatePresentDisplayDevNode(null, @"PCI\VEN_10DE&", out _, out _, out var absenceConfirmed, out _, requireStarted: true))
            {
                return true;
            }

            return absenceConfirmed ? false : null;
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to query NVIDIA display device status.", ex);
            return null;
        }
    }

    public static NvidiaGpuPowerSnapshot GetNvidiaGpuPowerSnapshot(string? cachedInstanceId, out string? resolvedInstanceId, bool inspectSiblings = true)
    {
        resolvedInstanceId = cachedInstanceId;

        try
        {
            if (TryLocatePresentDisplayDevNode(cachedInstanceId, @"PCI\VEN_10DE&", out var devInst, out var instanceId, out var absenceConfirmed, out var problemCode))
            {
                resolvedInstanceId = instanceId;
                var gpuState = ReadDevNodePowerState(devInst, out var isD3);
                if (!inspectSiblings || gpuState == NvidiaGpuKernelPowerState.NotPresent)
                {
                    return new NvidiaGpuPowerSnapshot(gpuState, false, null, isD3);
                }

                var activeSiblings = CollectActiveSiblingDevices(devInst);
                return activeSiblings.Count > 0
                    ? new NvidiaGpuPowerSnapshot(gpuState, true, string.Join(", ", activeSiblings), isD3)
                    : new NvidiaGpuPowerSnapshot(gpuState, false, null, isD3);
            }

            resolvedInstanceId = null;
            return new NvidiaGpuPowerSnapshot(absenceConfirmed ? NvidiaGpuKernelPowerState.NotPresent : NvidiaGpuKernelPowerState.Unknown, false, null, ProblemCode: problemCode);
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to query NVIDIA GPU kernel power state.", ex);
            return new NvidiaGpuPowerSnapshot(NvidiaGpuKernelPowerState.Unknown, false, null);
        }
    }

    private static unsafe bool TryLocatePresentDisplayDevNode(string? cachedInstanceId, string instanceIdPrefix, out uint devInst, out string? instanceId,
        out bool absenceConfirmed, out uint? problemCode, bool requireStarted = false)
    {
        absenceConfirmed = false;
        problemCode = null;
        if (cachedInstanceId?.StartsWith(instanceIdPrefix, StringComparison.OrdinalIgnoreCase) == true)
        {
            CONFIGRET locateRes;
            fixed (char* idPtr = cachedInstanceId)
            {
                locateRes = PInvoke.CM_Locate_DevNode(out devInst, idPtr, CM_LOCATE_DEVNODE_FLAGS.CM_LOCATE_DEVNODE_NORMAL);
            }

            if (locateRes == CONFIGRET.CR_SUCCESS
                && PInvoke.CM_Get_DevNode_Status(out var cachedStatus, out _, devInst, 0) == CONFIGRET.CR_SUCCESS
                && IsUsableNvidiaDevNode(cachedStatus, requireStarted))
            {
                instanceId = cachedInstanceId;
                return true;
            }
        }

        using var deviceInfoSet = PInvoke.SetupDiGetClassDevs(PInvoke.GUID_DEVCLASS_DISPLAY,
            null,
            HWND.Null,
            SETUP_DI_GET_CLASS_DEVS_FLAGS.DIGCF_PRESENT);

        if (deviceInfoSet.IsInvalid)
        {
            devInst = 0;
            instanceId = null;
            return false;
        }

        absenceConfirmed = true;
        uint index = 0;
        while (true)
        {
            var deviceInfoData = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            if (!PInvoke.SetupDiEnumDeviceInfo(deviceInfoSet, index++, ref deviceInfoData))
            {
                absenceConfirmed &= Marshal.GetLastWin32Error() == PInvokeExtensions.ERROR_NO_MORE_ITEMS;
                break;
            }

            var candidateId = GetStringProperty(deviceInfoSet, deviceInfoData, PInvoke.DEVPKEY_Device_InstanceId);
            if (string.IsNullOrEmpty(candidateId))
            {
                absenceConfirmed = false;
                continue;
            }

            if (!candidateId.StartsWith(instanceIdPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            absenceConfirmed = false;
            if (PInvoke.CM_Get_DevNode_Status(out var status, out var problem, deviceInfoData.DevInst, 0) != CONFIGRET.CR_SUCCESS)
                continue;

            if (!IsUsableNvidiaDevNode(status, requireStarted))
            {
                if (status.HasFlag(CM_DEVNODE_STATUS_FLAGS.DN_HAS_PROBLEM))
                {
                    problemCode ??= (uint)problem;
                }

                continue;
            }

            devInst = deviceInfoData.DevInst;
            instanceId = candidateId;
            return true;
        }

        devInst = 0;
        instanceId = null;
        return false;
    }

    private static bool IsUsableNvidiaDevNode(CM_DEVNODE_STATUS_FLAGS status, bool requireStarted) =>
        !status.HasFlag(CM_DEVNODE_STATUS_FLAGS.DN_HAS_PROBLEM)
        && (!requireStarted || status.HasFlag(CM_DEVNODE_STATUS_FLAGS.DN_STARTED));

    private static unsafe NvidiaGpuKernelPowerState ReadDevNodePowerState(uint devInst, out bool isD3)
    {
        isD3 = false;
        CM_POWER_DATA powerData = default;
        var size = (uint)sizeof(CM_POWER_DATA);
        var buffer = new Span<byte>(&powerData, sizeof(CM_POWER_DATA));
        var res = PInvoke.CM_Get_DevNode_Property(devInst, PInvoke.DEVPKEY_Device_PowerData, out var propType, buffer, ref size, 0);
        if (res != CONFIGRET.CR_SUCCESS || propType != DEVPROPTYPE.DEVPROP_TYPE_BINARY || size != sizeof(CM_POWER_DATA))
        {
            return NvidiaGpuKernelPowerState.Unknown;
        }

        var powerState = powerData.PD_MostRecentPowerState;
        isD3 = powerState == DEVICE_POWER_STATE.PowerDeviceD3;
        return powerState switch
        {
            DEVICE_POWER_STATE.PowerDeviceD0 => NvidiaGpuKernelPowerState.Active,
            DEVICE_POWER_STATE.PowerDeviceD1 or DEVICE_POWER_STATE.PowerDeviceD2 or DEVICE_POWER_STATE.PowerDeviceD3 => NvidiaGpuKernelPowerState.LowPower,
            _ => NvidiaGpuKernelPowerState.Unknown
        };
    }

    private static List<string> CollectActiveSiblingDevices(uint gpuDevInst)
    {
        var active = new List<string>();

        if (PInvoke.CM_Get_Parent(out var parentDevInst, gpuDevInst, 0) != CONFIGRET.CR_SUCCESS)
        {
            return active;
        }

        if (PInvoke.CM_Get_Child(out var childDevInst, parentDevInst, 0) != CONFIGRET.CR_SUCCESS)
        {
            return active;
        }

        var current = childDevInst;
        while (true)
        {
            if (current != gpuDevInst && IsDevNodeActive(current))
            {
                active.Add(ReadDevNodeDisplayName(current));
            }

            if (PInvoke.CM_Get_Sibling(out var next, current, 0) != CONFIGRET.CR_SUCCESS)
            {
                break;
            }

            current = next;
        }

        return active;
    }

    private static bool IsDevNodeActive(uint devInst)
    {
        if (PInvoke.CM_Get_DevNode_Status(out var status, out _, devInst, 0) != CONFIGRET.CR_SUCCESS)
        {
            return false;
        }

        if (status.HasFlag(CM_DEVNODE_STATUS_FLAGS.DN_HAS_PROBLEM))
        {
            return false;
        }

        if (ReadDevNodePowerState(devInst, out _) == NvidiaGpuKernelPowerState.Active)
        {
            return true;
        }

        if (PInvoke.CM_Get_Child(out var grandChild, devInst, 0) == CONFIGRET.CR_SUCCESS)
        {
            var current = grandChild;
            while (true)
            {
                if (PInvoke.CM_Get_DevNode_Status(out var childStatus, out _, current, 0) == CONFIGRET.CR_SUCCESS
                    && !childStatus.HasFlag(CM_DEVNODE_STATUS_FLAGS.DN_HAS_PROBLEM)
                    && ReadDevNodePowerState(current, out _) == NvidiaGpuKernelPowerState.Active)
                {
                    return true;
                }

                if (PInvoke.CM_Get_Sibling(out var next, current, 0) != CONFIGRET.CR_SUCCESS)
                {
                    break;
                }

                current = next;
            }
        }

        return false;
    }

    private static unsafe string ReadDevNodeDisplayName(uint devInst)
    {
        var name = ReadDevNodeStringProperty(devInst, PInvoke.DEVPKEY_Device_FriendlyName);
        if (!string.IsNullOrWhiteSpace(name))
        {
            return name;
        }

        name = ReadDevNodeStringProperty(devInst, PInvoke.DEVPKEY_Device_DeviceDesc);
        if (!string.IsNullOrWhiteSpace(name))
        {
            return name;
        }

        return "PCIe sibling device";
    }

    private static unsafe string? ReadDevNodeStringProperty(uint devInst, DEVPROPKEY key)
    {
        uint size = 0;
        var res = PInvoke.CM_Get_DevNode_Property(devInst, key, out var propType, [], ref size, 0);
        if ((res != CONFIGRET.CR_BUFFER_SMALL && res != CONFIGRET.CR_SUCCESS) || propType != DEVPROPTYPE.DEVPROP_TYPE_STRING || size < 2)
        {
            return null;
        }

        Span<byte> buffer = size <= 256 ? stackalloc byte[(int)size] : new byte[size];
        if (PInvoke.CM_Get_DevNode_Property(devInst, key, out _, buffer, ref size, 0) != CONFIGRET.CR_SUCCESS || size < 2)
        {
            return null;
        }

        fixed (byte* ptr = buffer)
        {
            return new string((char*)ptr, 0, (int)(size / 2)).TrimEnd('\0');
        }
    }

    #endregion
}