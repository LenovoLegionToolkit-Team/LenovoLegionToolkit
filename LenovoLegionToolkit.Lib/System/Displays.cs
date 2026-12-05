using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LenovoLegionToolkit.Lib.Utils;
using Windows.Win32;
using Windows.Win32.Devices.Display;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dxgi;
using WindowsDisplayAPI;

namespace LenovoLegionToolkit.Lib.System;

public static class Displays
{
    public static Display[] Get() => Display.GetDisplays().ToArray();

    public static string[] GetNvidiaGpuEngineKeys()
    {
        const uint NvidiaVendorId = 0x10DEU;

        if (PInvoke.CreateDXGIFactory2(0, typeof(IDXGIFactory6).GUID, out object factoryObject).Failed)
        {
            return [];
        }

        var keys = new List<string>();
        try
        {
            var factory = (IDXGIFactory6)factoryObject;
            for (uint index = 0; factory.EnumAdapters1(index, out var adapter).Succeeded; index++)
            {
                try
                {
                    var description = adapter.GetDesc1();
                    if (description.VendorId == NvidiaVendorId)
                    {
                        var luid = description.AdapterLuid;
                        keys.Add($"_luid_0x{luid.HighPart:X8}_0x{luid.LowPart:X8}_phys_");
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(adapter);
                }
            }
        }
        finally
        {
            Marshal.ReleaseComObject(factoryObject);
        }

        return keys.ToArray();
    }

    public static bool HasMultipleGpus()
    {
        try
        {
            return DisplayAdapter.GetDisplayAdapters().Count(da => da.DevicePath.Contains("PCI", StringComparison.OrdinalIgnoreCase)) > 1;
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Error checking for multiple GPUs via WindowsDisplayAPI", ex);
            return false;
        }
    }

    public static unsafe bool? HasActiveNvidiaDisplay()
    {
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var err = PInvoke.GetDisplayConfigBufferSizes(
                    QUERY_DISPLAY_CONFIG_FLAGS.QDC_ONLY_ACTIVE_PATHS,
                    out var pathCount,
                    out var modeCount);

                if (err != (int)WIN32_ERROR.ERROR_SUCCESS)
                {
                    return null;
                }

                if (pathCount == 0)
                {
                    return false;
                }

                var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
                var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];

                var queryErr = PInvoke.QueryDisplayConfig(
                    QUERY_DISPLAY_CONFIG_FLAGS.QDC_ONLY_ACTIVE_PATHS,
                    ref pathCount,
                    paths,
                    ref modeCount,
                    modes,
                    ref Unsafe.NullRef<DISPLAYCONFIG_TOPOLOGY_ID>());

                if (queryErr == WIN32_ERROR.ERROR_INSUFFICIENT_BUFFER)
                {
                    continue;
                }

                if (queryErr != WIN32_ERROR.ERROR_SUCCESS)
                {
                    return null;
                }

                var adapterQueryFailed = false;
                var checkedAdapters = new HashSet<LUID>();
                for (var i = 0; i < pathCount; i++)
                {
                    var adapterLuid = paths[i].sourceInfo.adapterId;
                    if (!checkedAdapters.Add(adapterLuid))
                    {
                        continue;
                    }

                    var adapterName = new DISPLAYCONFIG_ADAPTER_NAME
                    {
                        header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                        {
                            type = DISPLAYCONFIG_DEVICE_INFO_TYPE.DISPLAYCONFIG_DEVICE_INFO_GET_ADAPTER_NAME,
                            size = (uint)sizeof(DISPLAYCONFIG_ADAPTER_NAME),
                            adapterId = adapterLuid
                        }
                    };

                    if (PInvoke.DisplayConfigGetDeviceInfo(&adapterName.header) != (int)WIN32_ERROR.ERROR_SUCCESS)
                    {
                        adapterQueryFailed = true;
                        continue;
                    }

                    var devicePath = adapterName.adapterDevicePath.ToString();
                    if (devicePath.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }

                return adapterQueryFailed ? null : false;
            }
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Error checking active NVIDIA displays.", ex);
        }

        return null;
    }
}
