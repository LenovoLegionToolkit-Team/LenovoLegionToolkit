using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Controllers;
using LenovoLegionToolkit.Lib.Extensions;
using LenovoLegionToolkit.Lib.Listeners;
using LenovoLegionToolkit.Lib.Messaging;
using LenovoLegionToolkit.Lib.Messaging.Messages;
using LenovoLegionToolkit.Lib.Resources;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.Lib.System;
using LenovoLegionToolkit.Lib.Utils;
using Microsoft.Win32;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Registry = Microsoft.Win32.Registry;

namespace LenovoLegionToolkit.Lib.Features;

public partial class ITSModeFeature : IFeature<ITSMode>
{
    #region Magic Constants
    private const string REG_KEY_LITSSVC_MMC = @"SYSTEM\CurrentControlSet\Services\LITSSVC\LNBITS\IC\MMC";
    private const string REG_KEY_DISPATCHER = @"SYSTEM\CurrentControlSet\Services\LenovoProcessManagement\Performance\PowerSlider";

    private const string VAL_VERSION = "Version";
    private const string VAL_AUTO_SETTING = "AutomaticModeSetting";
    private const string VAL_CURRENT_SETTING = "CurrentSetting";
    private const string VAL_ITS_FN_CAP = "ITS_FN_Capability";
    private const string VAL_ITS_CUR_SET = "ITS_CurrentSetting";
    private const string VAL_ITS_CUR_SET_V = "ITS_CurrentSettingV";

    private const string DISPATCHER_SERVICE_NAME = "LenovoProcessManagement";
    private const string ITS_SERVICE_NAME = "LITSSVC";

    private const uint DISPATCHER_VERSION_3 = 8192U;
    private const uint GEEK_MODE_CAPABILITY_QUERY = 10;
    private const uint GEEK_MODE_CAPABILITY_MASK = 0x00020001;
    private const uint LEGACY_GEEK_MODE_DISABLED = 0x000F100B;
    private const uint LEGACY_GEEK_MODE_ENABLED = 0x001F100B;
    #endregion

    private static readonly ITSMode[] _allStatesWithGeek = [ITSMode.ItsAuto, ITSMode.MmcCool, ITSMode.MmcPerformance, ITSMode.MmcGeek];
    private static readonly ITSMode[] _allStatesWithoutGeek = [ITSMode.ItsAuto, ITSMode.MmcCool, ITSMode.MmcPerformance];

    private readonly ITSModeListener _listener;
    private readonly PowerListener _powerListener;
    private readonly ITSModeFeatureDriver _driverFeature;
    private readonly ITSModeSettings _settings = IoCContainer.Resolve<ITSModeSettings>();

    private int? _dispatcherVersion;
    private bool? _showGeekAsCreatorMode;
    private bool? _energyDriverPresent;
    private bool? _geekModeSupported;
    private volatile bool _legacyGeekModeActive;
    private volatile bool _pendingOverlaySync;
    private CancellationTokenSource? _overlayTimeoutCts;

    public ITSMode LastItsMode { get; set; } = ITSMode.None;

    public ITSModeFeature(ITSModeListener listener, PowerListener powerListener, ITSModeFeatureDriver driverFeature)
    {
        _listener = listener;
        _powerListener = powerListener;
        _driverFeature = driverFeature;
        _powerListener.Changed += OnPowerChanged;
        MessagingCenter.Subscribe<ITSModeToggleRequestMessage>(this, OnToggleRequestAsync);
    }

    private async void OnToggleRequestAsync(ITSModeToggleRequestMessage msg)
    {
        try
        {
            if (!await IsSupportedAsync().ConfigureAwait(false))
            {
                return;
            }

            await ToggleItsMode().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Error handling ITS mode toggle request", ex);
        }
    }

    private async void OnPowerChanged(object? sender, PowerListener.ChangedEventArgs e)
    {
        Log.Instance.Trace($"Power overlay changed: AC={e.ActiveOverlayAc}, DC={e.ActiveOverlayDc}, Plan={e.ActivePowerPlan}");

        if (!_pendingOverlaySync)
        {
            return;
        }

        _pendingOverlaySync = false;
        _overlayTimeoutCts?.Cancel();

        await ApplyPowerChanges().ConfigureAwait(false);
    }

    private void SaveCurrentStateToSettings(ITSMode state)
    {
        _settings.Store.LastState = state;
        _settings.SynchronizeStore();
    }

    internal static bool IsDispatcherAvailable()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(REG_KEY_DISPATCHER);
            if (key is null || ReadRegistryInt(key, VAL_VERSION, 0) < DISPATCHER_VERSION_3 ||
                ReadRegistryInt(key, VAL_ITS_FN_CAP, 0) <= 0 || ReadDispatcherMode(key) == ITSMode.None)
                return false;

            using var service = new ServiceController(DISPATCHER_SERVICE_NAME);
            return service.Status == ServiceControllerStatus.Running && CheckEnergyDriver();
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to check ITS dispatcher availability.", ex);
            return false;
        }
    }

    public async Task<bool> IsSupportedAsync()
    {
        if (await UseExperimentalDriverAsync().ConfigureAwait(false))
        {
            return await _driverFeature.IsSupportedAsync().ConfigureAwait(false);
        }

        if (AppFlags.Instance.Debug)
        {
            return true;
        }

        var machineInfo = await Compatibility.GetMachineInformationAsync().ConfigureAwait(false);
        return machineInfo.Properties.SupportsITSMode;
    }

    public async Task<ITSMode[]> GetAllStatesAsync()
    {
        if (await UseExperimentalDriverAsync().ConfigureAwait(false))
        {
            return await _driverFeature.GetAllStatesAsync().ConfigureAwait(false);
        }

        if (AppFlags.Instance.Debug || IsGeekModeSupported())
        {
            return _allStatesWithGeek;
        }

        return _allStatesWithoutGeek;
    }

    public async Task<ITSMode> GetStateAsync()
    {
        try
        {
            if (await UseExperimentalDriverAsync().ConfigureAwait(false))
            {
                return await _driverFeature.GetStateAsync().ConfigureAwait(false);
            }

            return await GetITSModeEx().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to get ITS mode", ex);
            return ITSMode.None;
        }
    }

    public async Task SetStateAsync(ITSMode state)
    {
        await SetStateAsync(state, showNotification: false).ConfigureAwait(false);
    }

    public async Task SetStateAsync(ITSMode state, bool showNotification)
    {
        if (state == ITSMode.None)
        {
            Log.Instance.Trace($"Can't set ITS mode to None, operation aborted.");
            return;
        }

        if (await UseExperimentalDriverAsync().ConfigureAwait(false))
        {
            await _driverFeature.SetStateAsync(state).ConfigureAwait(false);
            LastItsMode = state;

            if (showNotification)
            {
                ITSModeListener.PublishNotification(state);
            }

            SaveCurrentStateToSettings(state);
            return;
        }

        if (!(await GetAllStatesAsync().ConfigureAwait(false)).Contains(state))
        {
            throw new InvalidOperationException($"Unsupported ITS mode {state}.");
        }

        Log.Instance.Trace($"Setting ITS mode to: {state}");

        try
        {
            await SetITSModeExAsync(state).ConfigureAwait(false);

            if (!await WaitForITSModeAsync(state, CancellationToken.None).ConfigureAwait(false))
            {
                throw new InvalidOperationException($"ITS mode did not change to {state}.");
            }

            LastItsMode = state;

            Log.Instance.Trace($"ITS mode set successfully to: {state}");

            if (WindowsPowerModeController.IsOverlaySupported)
            {
                _pendingOverlaySync = true;
                _overlayTimeoutCts?.Cancel();
                _overlayTimeoutCts?.Dispose();
                _overlayTimeoutCts = new CancellationTokenSource();
                _ = WaitForOverlayOrTimeoutAsync(_overlayTimeoutCts.Token);
            }
            else
            {
                await ApplyPowerChanges().ConfigureAwait(false);
            }

            if (showNotification)
            {
                ITSModeListener.PublishNotification(state);
            }

            SaveCurrentStateToSettings(state);
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to set ITS mode to {state}", ex);
            throw;
        }
    }

    public async Task<bool> RestoreStateAsync()
    {
        try
        {
            if (!await IsSupportedAsync().ConfigureAwait(false))
            {
                return false;
            }

            _powerListener.TrackPowerPlan = true;
            _powerListener.Enable();

            var currentState = await GetStateAsync().ConfigureAwait(false);
            var savedState = _settings.Store.LastState;

            if (_settings.Store.RestoreLastStateOnStartup && savedState != ITSMode.None && savedState != currentState)
            {
                Log.Instance.Trace($"Restoring saved ITS mode: {savedState}");
                await SetStateAsync(savedState).ConfigureAwait(false);
            }
            else
            {
                // On ZhaoYang, don't send a mode change when there's no user selection to restore.
                var mi = await Compatibility.GetMachineInformationAsync().ConfigureAwait(false);
                if (mi.LegionSeries == LegionSeries.ZhaoYang)
                {
                    LastItsMode = currentState;
                    return currentState != ITSMode.None;
                }

                await SetStateAsync(currentState).ConfigureAwait(false);

                if (savedState != currentState)
                {
                    _settings.Store.LastState = currentState;
                    _settings.SynchronizeStore();
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Couldn't ensure ITS mode state.", ex);
            return false;
        }
    }

    public async Task<ITSMode> ToggleItsMode()
    {
        try
        {
            var currentState = await GetStateAsync().ConfigureAwait(false);

            var supportedStates = await GetAllStatesAsync().ConfigureAwait(false);
            var supportedSet = new HashSet<ITSMode>(supportedStates);

            var userOrder = _settings.Store.FnQModeOrder;
            if (userOrder == null || userOrder.Count == 0)
            {
                userOrder = [ITSMode.MmcCool, ITSMode.ItsAuto, ITSMode.MmcPerformance, ITSMode.MmcGeek];
            }

            var disabledModes = _settings.Store.DisabledModes;
            var disabledSet = disabledModes is { Count: > 0 } ? new HashSet<ITSMode>(disabledModes) : null;

            var isConnected = await Power.IsPowerAdapterConnectedAsync().ConfigureAwait(false) == PowerAdapterStatus.Connected;

            var availableStates = userOrder.Where(s => supportedSet.Contains(s) && (disabledSet == null || !disabledSet.Contains(s)) && (isConnected || s != ITSMode.MmcGeek)).ToArray();

            if (availableStates.Length == 0)
            {
                return ITSMode.None;
            }

            ITSMode nextState;

            var currentIndex = Array.IndexOf(availableStates, currentState);

            if (currentIndex >= 0)
            {
                nextState = availableStates[(currentIndex + 1) % availableStates.Length];
            }
            else
            {
                if (!isConnected && currentState == ITSMode.MmcGeek)
                {
                    Log.Instance.Trace($"Currently in MMC Geek mode but on battery. Resetting to fallback state.");
                }

                nextState = (LastItsMode != ITSMode.None && availableStates.Contains(LastItsMode)) ? LastItsMode : availableStates[0];
            }

            if (currentState == nextState)
            {
                return currentState;
            }

            Log.Instance.Trace($"Toggling ITS mode: {currentState} -> {nextState}");
            await SetStateAsync(nextState, showNotification: true).ConfigureAwait(false);

            return nextState;
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to toggle ITS mode", ex);
            return ITSMode.None;
        }
    }


    private bool ShowGeekAsCreatorMode()
    {
        if (_showGeekAsCreatorMode.HasValue)
        {
            return _showGeekAsCreatorMode.Value;
        }

        _showGeekAsCreatorMode = false;

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(REG_KEY_DISPATCHER, false);
            if (key != null)
            {
                int capability = ReadRegistryInt(key, VAL_ITS_FN_CAP, 0);
                _showGeekAsCreatorMode = (capability & 0x20) != 0;
            }
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"ShowGeekAsCreatorMode() failed", ex);
        }

        return _showGeekAsCreatorMode.Value;
    }

    public string GetITSModeDisplayName(ITSMode mode)
    {
        if (mode == ITSMode.MmcGeek && ShowGeekAsCreatorMode())
        {
            return Resource.ITSMode_Intelligent_Creator;
        }

        return mode.GetDisplayName();
    }

    private static ITSMode ReadDispatcherMode(RegistryKey key)
    {
        var useVersioned = (ReadRegistryInt(key, VAL_ITS_FN_CAP, 0) & 0x10) != 0;
        var name = useVersioned ? VAL_ITS_CUR_SET_V : VAL_ITS_CUR_SET;
        var currentSetting = ReadRegistryInt(key, name, -1);
        if (currentSetting == -1)
        {
            name = useVersioned ? VAL_ITS_CUR_SET : VAL_ITS_CUR_SET_V;
            currentSetting = ReadRegistryInt(key, name, -1);
        }

        Log.Instance.Trace($"ITS mode check: {name}={currentSetting}");
        return currentSetting switch
        {
            0 => ITSMode.ItsAuto,
            1 => ITSMode.MmcCool,
            3 => ITSMode.MmcPerformance,
            4 => ITSMode.MmcGeek,
            _ => ITSMode.None
        };
    }

    public async Task<ITSMode> GetITSModeEx()
    {
        try
        {
            if (!IsEnergyDriverPresentEx())
            {
                Log.Instance.Trace($"EnergyDrv not found, returning None.");
                return ITSMode.None;
            }

            var dispatcherVersion = GetDispatcherVersionEx();

            if (dispatcherVersion >= DISPATCHER_VERSION_3)
            {
                using RegistryKey? key = Registry.LocalMachine.OpenSubKey(REG_KEY_DISPATCHER, false);
                return key is null ? ITSMode.None : ReadDispatcherMode(key);
            }
            else
            {
                using RegistryKey? key = Registry.LocalMachine.OpenSubKey(REG_KEY_LITSSVC_MMC, false);
                if (key != null)
                {
                    int autoSetting = ReadRegistryInt(key, VAL_AUTO_SETTING, -1);
                    int currentSetting = ReadRegistryInt(key, VAL_CURRENT_SETTING, -1);

                    Log.Instance.Trace($"ITS mode check: Legacy Auto={autoSetting}, Current={currentSetting}");

                    if (autoSetting == 2 && currentSetting == 0)
                    {
                        return ITSMode.ItsAuto;
                    }
                    else if (autoSetting == 1 && currentSetting == 1)
                    {
                        return ITSMode.MmcCool;
                    }
                    else if (autoSetting == 1 && currentSetting == 3)
                    {
                        return _legacyGeekModeActive ? ITSMode.MmcGeek : ITSMode.MmcPerformance;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"GetITSModeEx failed", ex);
        }

        return ITSMode.None;
    }

    private Task SetITSModeExAsync(ITSMode mode)
    {
        try
        {
            var dispatcherVersion = GetDispatcherVersionEx();

            if (dispatcherVersion >= DISPATCHER_VERSION_3)
            {
                var targetMessage = mode switch
                {
                    ITSMode.ItsAuto => ITSModeServiceControlMessage.IntelligentCoolingIntelligent,
                    ITSMode.MmcCool => ITSModeServiceControlMessage.IntelligentCoolingBsm,
                    ITSMode.MmcPerformance => ITSModeServiceControlMessage.IntelligentCoolingEpm,
                    ITSMode.MmcGeek => ITSModeServiceControlMessage.IntelligentCoolingGeek,
                    _ => throw new ArgumentOutOfRangeException(nameof(mode))
                };

                Log.Instance.Trace($"Setting ITS mode via service: {DISPATCHER_SERVICE_NAME} ({targetMessage})");
                ControlService(DISPATCHER_SERVICE_NAME, targetMessage);
            }
            else
            {
                SetLegacyITSMode(mode);
            }

            return Task.CompletedTask;
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"{nameof(SetITSModeExAsync)} failed", ex);
            throw;
        }
    }

    private static async Task<bool> UseExperimentalDriverAsync()
    {
        if (!AppFlags.Instance.ExperimentalITSMode)
        {
            return false;
        }

        var machineInformation = await Compatibility.GetMachineInformationAsync().ConfigureAwait(false);
        return machineInformation.LegionSeries == LegionSeries.ThinkBook;
    }

    private void SetLegacyITSMode(ITSMode mode)
    {
        ITSModeServiceControlMessage[] messages = mode switch
        {
            ITSMode.ItsAuto => [ITSModeServiceControlMessage.IntelligentCoolingEnable],
            ITSMode.MmcCool => [ITSModeServiceControlMessage.IntelligentCoolingDisable, ITSModeServiceControlMessage.IntelligentCoolingCool],
            ITSMode.MmcPerformance or ITSMode.MmcGeek => [ITSModeServiceControlMessage.IntelligentCoolingDisable, ITSModeServiceControlMessage.IntelligentCoolingHighPerformance],
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };

        if (mode != ITSMode.MmcGeek)
        {
            TryDisableLegacyGeekMode();
        }

        ControlService(ITS_SERVICE_NAME, messages);

        if (mode == ITSMode.MmcGeek)
        {
            SetLegacyGeekMode(true);
            _legacyGeekModeActive = true;
        }
    }

    private bool IsGeekModeSupported()
    {
        if (_geekModeSupported.HasValue)
        {
            return _geekModeSupported.Value;
        }

        try
        {
            var success = PInvokeExtensions.DeviceIoControl(
                Drivers.GetEnergy(),
                Drivers.IOCTL_ENERGY_SMART_POWER,
                GEEK_MODE_CAPABILITY_QUERY,
                out uint capability);
            _geekModeSupported = success && (capability & GEEK_MODE_CAPABILITY_MASK) == GEEK_MODE_CAPABILITY_MASK;
            Log.Instance.Trace($"Geek mode capability checked. [capability=0x{capability:X}, supported={_geekModeSupported}]");
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to check Geek mode capability.", ex);
            _geekModeSupported = false;
        }

        return _geekModeSupported.Value;
    }

    private void TryDisableLegacyGeekMode()
    {
        try
        {
            SetLegacyGeekMode(false);
            _legacyGeekModeActive = false;
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to disable legacy Geek mode. Continuing with the ITS mode transition.", ex);
        }
    }

    private static void SetLegacyGeekMode(bool enabled)
    {
        var value = enabled ? LEGACY_GEEK_MODE_ENABLED : LEGACY_GEEK_MODE_DISABLED;
        if (!PInvokeExtensions.DeviceIoControl(Drivers.GetEnergy(), Drivers.IOCTL_ENERGY_SMART_POWER, value, out uint result))
        {
            PInvokeExtensions.ThrowIfWin32Error($"DeviceIoControl, {nameof(Drivers.IOCTL_ENERGY_SMART_POWER)}");
        }

        Log.Instance.Trace($"Legacy Geek mode command sent. [value=0x{value:X8}, result=0x{result:X8}]");
    }

    private int GetDispatcherVersionEx()
    {
        if (_dispatcherVersion.HasValue)
        {
            return _dispatcherVersion.Value;
        }

        _dispatcherVersion = ReadRegistryVersion(REG_KEY_DISPATCHER, nameof(GetDispatcherVersionEx));
        return _dispatcherVersion.Value;
    }


    private bool IsEnergyDriverPresentEx()
    {
        if (_energyDriverPresent.HasValue)
        {
            return _energyDriverPresent.Value;
        }

        _energyDriverPresent = CheckEnergyDriver();

        return _energyDriverPresent.Value;
    }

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

    private void ControlService(string serviceName, params ITSModeServiceControlMessage[] messages)
    {
        try
        {
            using ServiceController serviceController = new(serviceName);
            Log.Instance.Trace($"Service {serviceName} status: {serviceController.Status}");

            foreach (var message in messages)
            {
                serviceController.ExecuteCommand((int)message);
                Log.Instance.Trace($"Service {serviceName} successfully executed command: {message}");
            }
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to control service", ex);
            throw;
        }
    }

    private int ReadRegistryVersion(string subKey, string caller)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(subKey, writable: false);
            return key != null ? ReadRegistryInt(key, VAL_VERSION, 0) : 0;
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"{caller} failed on reading registry", ex);
            return 0;
        }
    }

    private static int ReadRegistryInt(RegistryKey key, string valueName, int defaultValue)
    {
        return key.GetValue(valueName, defaultValue) switch
        {
            int i => i,
            long l => (int)l,
            uint u => (int)u,
            short s => s,
            ushort us => us,
            byte b => b,
            _ => defaultValue
        };
    }

    private async Task<bool> WaitForITSModeAsync(ITSMode expected, CancellationToken token)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(3);

        do
        {
            if (await GetITSModeEx().ConfigureAwait(false) == expected)
            {
                return true;
            }

            await Task.Delay(200, token).ConfigureAwait(false);
        }
        while (DateTimeOffset.UtcNow < deadline && !token.IsCancellationRequested);

        return false;
    }

    private async Task ApplyPowerChanges()
    {
        try
        {
            await _listener.OnChangedAsync(LastItsMode, false).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to notify ITS mode change.", ex);
        }
    }

    private async Task WaitForOverlayOrTimeoutAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(2000, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!_pendingOverlaySync)
        {
            return;
        }

        Log.Instance.Trace($"Overlay timeout, force overriding.");
        _pendingOverlaySync = false;
        await ApplyPowerChanges().ConfigureAwait(false);
    }
}
