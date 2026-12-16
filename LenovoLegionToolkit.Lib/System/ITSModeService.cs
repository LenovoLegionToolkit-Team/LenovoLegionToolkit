using System;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using LenovoLegionToolkit.Lib.Utils;
using Microsoft.Win32;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Win32Registry = Microsoft.Win32.Registry;

namespace LenovoLegionToolkit.Lib.System;

internal static class ITSModeService
{
    private const string DispatcherService = "LenovoProcessManagement";
    private const string LegacyService = "LITSSVC";
    private const string DispatcherKey = @"SYSTEM\CurrentControlSet\Services\LenovoProcessManagement\Performance\PowerSlider";
    private const string LegacyKey = @"SYSTEM\CurrentControlSet\Services\LITSSVC\LNBITS\IC\MMC";
    private const int DispatcherVersion3 = 8192;

    private static readonly bool EnergyDriverPresent = CheckEnergyDriver();
    private static readonly int DispatcherCapabilities = ReadDispatcherValue("ITS_FN_Capability");

    public static bool UsesDispatcher { get; } = ReadDispatcherValue("Version") >= DispatcherVersion3;
    public static bool ShowGeekAsCreatorMode => (DispatcherCapabilities & 0x20) != 0;

    private static string ServiceName => UsesDispatcher ? DispatcherService : LegacyService;

    public static bool IsAvailable()
    {
        if (UsesDispatcher && DispatcherCapabilities <= 0)
            return false;

        if (GetMode() == ITSMode.None)
            return false;

        try
        {
            using var service = new ServiceController(ServiceName);
            return service.Status == ServiceControllerStatus.Running;
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to check ITS service [service={ServiceName}]", ex);
            return false;
        }
    }

    public static ITSMode GetMode()
    {
        if (!EnergyDriverPresent)
            return ITSMode.None;

        try
        {
            using var key = Win32Registry.LocalMachine.OpenSubKey(UsesDispatcher ? DispatcherKey : LegacyKey);
            if (key is null)
                return ITSMode.None;

            return UsesDispatcher ? ReadDispatcherMode(key, DispatcherCapabilities) : ReadLegacyMode(key);
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to read ITS mode [service={ServiceName}]", ex);
            return ITSMode.None;
        }
    }

    public static void SetMode(ITSMode mode)
    {
        var command = (UsesDispatcher, mode) switch
        {
            (true, ITSMode.ItsAuto) => ITSModeServiceControlMessage.IntelligentCoolingIntelligent,
            (true, ITSMode.MmcCool) => ITSModeServiceControlMessage.IntelligentCoolingBsm,
            (true, ITSMode.MmcPerformance) => ITSModeServiceControlMessage.IntelligentCoolingEpm,
            (true, ITSMode.MmcGeek) => ITSModeServiceControlMessage.IntelligentCoolingGeek,
            (false, ITSMode.ItsAuto) => ITSModeServiceControlMessage.IntelligentCoolingEnable,
            (false, ITSMode.MmcCool) => ITSModeServiceControlMessage.IntelligentCoolingCool,
            (false, ITSMode.MmcPerformance or ITSMode.MmcGeek) => ITSModeServiceControlMessage.IntelligentCoolingHighPerformance,
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };

        using var service = new ServiceController(ServiceName);
        if (!UsesDispatcher && mode != ITSMode.ItsAuto)
            Send(ITSModeServiceControlMessage.IntelligentCoolingDisable);

        Send(command);

        void Send(ITSModeServiceControlMessage message)
        {
            service.ExecuteCommand((int)message);
            Log.Instance.Trace($"Service {ServiceName} successfully executed command: {message}");
        }
    }

    private static ITSMode ReadDispatcherMode(RegistryKey key, int capabilities)
    {
        const string current = "ITS_CurrentSetting";
        const string versioned = "ITS_CurrentSettingV";
        var useVersioned = (capabilities & 0x10) != 0;
        var name = useVersioned ? versioned : current;
        var setting = ReadInt(key, name);
        if (setting == -1)
        {
            name = useVersioned ? current : versioned;
            setting = ReadInt(key, name);
        }

        Log.Instance.Trace($"ITS mode check: {name}={setting}");
        return setting switch
        {
            0 => ITSMode.ItsAuto,
            1 => ITSMode.MmcCool,
            3 => ITSMode.MmcPerformance,
            4 => ITSMode.MmcGeek,
            _ => ITSMode.None
        };
    }

    private static ITSMode ReadLegacyMode(RegistryKey key)
    {
        var automatic = ReadInt(key, "AutomaticModeSetting");
        var current = ReadInt(key, "CurrentSetting");
        Log.Instance.Trace($"ITS mode check: Legacy Auto={automatic}, Current={current}");
        return (automatic, current) switch
        {
            (2, 0) => ITSMode.ItsAuto,
            (1, 1) => ITSMode.MmcCool,
            (1, 3) => ITSMode.MmcPerformance,
            _ => ITSMode.None
        };
    }

    private static int ReadDispatcherValue(string name)
    {
        try
        {
            using var key = Win32Registry.LocalMachine.OpenSubKey(DispatcherKey);
            return key is null ? 0 : ReadInt(key, name, 0);
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to read ITS dispatcher value [name={name}]", ex);
            return 0;
        }
    }

    private static int ReadInt(RegistryKey key, string name, int fallback = -1) =>
        key.GetValue(name) switch
        {
            int i => i,
            long l => (int)l,
            uint u => (int)u,
            short s => s,
            ushort us => us,
            byte b => b,
            _ => fallback
        };

    private static bool CheckEnergyDriver()
    {
        try
        {
            using var handle = PInvoke.CreateFile(
                @"\\.\EnergyDrv",
                0,
                FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE,
                null,
                FILE_CREATION_DISPOSITION.OPEN_EXISTING,
                FILE_FLAGS_AND_ATTRIBUTES.FILE_ATTRIBUTE_NORMAL,
                null);

            if (!handle.IsInvalid)
            {
                return true;
            }

            var error = Marshal.GetLastWin32Error();
            return error == (int)WIN32_ERROR.ERROR_ACCESS_DENIED;
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Energy driver check failed", ex);
            return false;
        }
    }
}
