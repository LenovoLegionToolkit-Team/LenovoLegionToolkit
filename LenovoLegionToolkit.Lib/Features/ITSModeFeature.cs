using System;
using System.Linq;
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

namespace LenovoLegionToolkit.Lib.Features;

public partial class ITSModeFeature : IFeature<ITSMode>
{
    #region Magic Constants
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
            SetServiceMode(state);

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
                var mi = await Compatibility.GetMachineInformationAsync().ConfigureAwait(false);
                if (mi.LegionSeries == LegionSeries.ZhaoYang)
                {
                    if (currentState == ITSMode.None)
                        return false;

                    // Apply the Windows mappings without rewriting the current firmware mode.
                    LastItsMode = currentState;
                    await ApplyPowerChanges().ConfigureAwait(false);
                    return true;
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
            var isConnected = await Power.IsPowerAdapterConnectedAsync().ConfigureAwait(false) == PowerAdapterStatus.Connected;
            var availableStates = _settings.GetOrderedModes(supportedStates)
                .Except(_settings.Store.DisabledModes ?? [])
                .Where(mode => isConnected || mode != ITSMode.MmcGeek)
                .ToArray();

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

    public string GetITSModeDisplayName(ITSMode mode)
    {
        if (mode == ITSMode.MmcGeek && ITSModeService.ShowGeekAsCreatorMode)
        {
            return Resource.ITSMode_Intelligent_Creator;
        }

        return mode.GetDisplayName();
    }

    public Task<ITSMode> GetITSModeEx()
    {
        var mode = ITSModeService.GetMode();
        if (_legacyGeekModeActive && mode == ITSMode.MmcPerformance)
            mode = ITSMode.MmcGeek;

        return Task.FromResult(mode);
    }

    private void SetServiceMode(ITSMode mode)
    {
        if (!ITSModeService.UsesDispatcher && mode != ITSMode.MmcGeek)
            TryDisableLegacyGeekMode();

        ITSModeService.SetMode(mode);

        if (!ITSModeService.UsesDispatcher && mode == ITSMode.MmcGeek)
        {
            SetLegacyGeekMode(true);
            _legacyGeekModeActive = true;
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
