using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Controllers;
using LenovoLegionToolkit.Lib.Features.Hybrid.Notify;
using LenovoLegionToolkit.Lib.System;
using LenovoLegionToolkit.Lib.System.Management;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Lib.Features.Hybrid;

public class HybridModeFeature(GSyncFeature gSyncFeature, IGPUModeFeature igpuModeFeature, DGPUNotify dgpuNotify, BiosHybridModeFeature biosHybridMode) : IFeature<HybridModeState>
{
    private static readonly TimeSpan EjectCheckTimeout = TimeSpan.FromSeconds(2);
    private readonly Lock _ensureLock = new();
    private CancellationTokenSource? _ensureDGPUEjectedIfNeededCancellationTokenSource;
    private int _ejectNotificationInFlight;

    private HybridModeState? _lastState;

    private static bool IsHybridMode(HybridModeState s) => s
        is HybridModeState.On
        or HybridModeState.OnIGPUOnly
        or HybridModeState.OnAuto;

    public async Task<bool> IsSupportedAsync()
    {
        if (AppFlags.Instance.Debug)
        {
            return true;
        }

        var mi = await Compatibility.GetMachineInformationAsync().ConfigureAwait(false);
        return mi.Properties.SupportsGSync || mi.Properties.SupportsIGPUMode;
    }

    public async Task<HybridModeState[]> GetAllStatesAsync()
    {
        var mi = await Compatibility.GetMachineInformationAsync().ConfigureAwait(false);

        HybridModeState[] hybridModeStates = [HybridModeState.On, HybridModeState.Off];
        var states = (mi.Properties.SupportsGSync, mi.Properties.SupportsIGPUMode) switch
        {
            (true, true) => [HybridModeState.On, HybridModeState.OnIGPUOnly, HybridModeState.OnAuto, HybridModeState.Off],
            (false, true) => [HybridModeState.On, HybridModeState.OnIGPUOnly, HybridModeState.OnAuto],
            (true, false) => hybridModeStates,
            _ => []
        };

        if (states.Length > 0 && await biosHybridMode.IsSupportedAsync().ConfigureAwait(false))
            states = [.. states, HybridModeState.UMA];

        return states;
    }

    public async Task<HybridModeState> GetStateAsync()
    {
        if (_lastState.HasValue)
        {
            return _lastState.Value;
        }

        if (await biosHybridMode.IsSupportedAsync().ConfigureAwait(false) && await biosHybridMode.IsUMAEnabledAsync().ConfigureAwait(false))
        {
            Log.Instance.Trace($"State is {HybridModeState.UMA}");
            _lastState = HybridModeState.UMA;
            return HybridModeState.UMA;
        }

        var gSyncSupported = await gSyncFeature.IsSupportedAsync().ConfigureAwait(false);
        var igpuModeSupported = await igpuModeFeature.IsSupportedAsync().ConfigureAwait(false);

        var gSync = GSyncState.Off;
        var igpuMode = IGPUModeState.Default;

        if (gSyncSupported)
            gSync = await gSyncFeature.GetStateAsync().ConfigureAwait(false);

        if (igpuModeSupported)
            igpuMode = await igpuModeFeature.GetStateAsync().ConfigureAwait(false);

        var state = Pack(gSync, igpuMode);

        Log.Instance.Trace($"State is {state} [gSync={gSync}, igpuMode={igpuMode}]");

        _lastState = state;
        return state;
    }

    public async Task SetStateAsync(HybridModeState state)
    {
        if (state == HybridModeState.UMA)
        {
            await biosHybridMode.SetUMAAsync().ConfigureAwait(false);
            _lastState = state;
            _ = IoCContainer.Resolve<DgpuAwakeManager>().UpdateStateAsync();
            return;
        }

        if (await NeedsGraphicsDeviceSwitchAsync(state).ConfigureAwait(false))
        {
            if (state == HybridModeState.Off)
                await biosHybridMode.SetDiscreteAsync().ConfigureAwait(false);
            else
                await biosHybridMode.SetSwitchableAsync().ConfigureAwait(false);
        }

        CancelEnsureDgpuEjected();

        var (gSync, igpuMode) = Unpack(state);

        Log.Instance.Trace($"Setting state to {state}... [gSync={gSync}, igpuMode={igpuMode}]");

        var gSyncSupported = await gSyncFeature.IsSupportedAsync().ConfigureAwait(false);
        var igpuModeSupported = await igpuModeFeature.IsSupportedAsync().ConfigureAwait(false);

        var gSyncChanged = false;

        if (gSyncSupported && await gSyncFeature.GetStateAsync().ConfigureAwait(false) != gSync)
        {
            await gSyncFeature.SetStateAsync(gSync).ConfigureAwait(false);
            gSyncChanged = true;
        }

        var igpuModeAttempted = false;
        if (igpuModeSupported && await igpuModeFeature.GetStateAsync().ConfigureAwait(false) != igpuMode)
        {
            igpuModeAttempted = true;
            try
            {
                await igpuModeFeature.SetStateAsync(igpuMode).ConfigureAwait(false);
            }
            catch (IGPUModeChangeException)
            {
                if (!gSyncChanged)
                {
                    await dgpuNotify.NotifyLaterIfNeededAsync().ConfigureAwait(false);
                    throw;
                }
            }
        }

        Log.Instance.Trace($"State set to {state} [gSync={gSync}, igpuMode={igpuMode}]");

        _lastState = state;
        await IoCContainer.Resolve<DgpuAwakeManager>().UpdateStateAsync().ConfigureAwait(false);

        if (igpuModeAttempted && !gSyncChanged)
        {
            if (await ShouldDGPUBeEjectedAsync().ConfigureAwait(false))
            {
                await EnsureDGPUEjectedIfNeededAsync().ConfigureAwait(false);
            }
            else if (igpuMode is IGPUModeState.Default or IGPUModeState.Auto)
            {
                await dgpuNotify.NotifyLaterIfNeededAsync().ConfigureAwait(false);
            }
        }
    }

    public async Task<bool> ShouldDGPUBeEjectedAsync(CancellationToken cancellationToken = default)
    {
        if (Displays.HasActiveNvidiaDisplay() == true)
        {
            return false;
        }

        try
        {
            return await IsEjectModeAsync().WaitAsync(EjectCheckTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            Log.Instance.Trace($"Timed out checking whether dGPU eject is expected.", ex);
            return false;
        }
    }

    internal async Task<bool> IsEjectModeAsync()
    {
        if (!await igpuModeFeature.IsSupportedAsync().ConfigureAwait(false))
        {
            return false;
        }

        var mode = await igpuModeFeature.GetStateAsync().ConfigureAwait(false);
        return mode switch
        {
            IGPUModeState.IGPUOnly => true,
            IGPUModeState.Auto => await Power.IsPowerAdapterConnectedAsync().ConfigureAwait(false) != PowerAdapterStatus.Connected,
            _ => false
        };
    }

    private async Task TryNotifyDgpuEjectAsync(string instanceId, CancellationTokenSource source, CancellationToken token)
    {
        if (Volatile.Read(ref _ejectNotificationInFlight) != 0)
        {
            return;
        }

        var notificationStarted = false;
        try
        {
            await dgpuNotify.TryNotifyEjectAsync(instanceId, async () =>
            {
                if (token.IsCancellationRequested || !await IsEjectModeAsync().WaitAsync(EjectCheckTimeout, token).ConfigureAwait(false)
                    || Displays.HasActiveNvidiaDisplay() is not false)
                {
                    return false;
                }

                var snapshot = Devices.GetNvidiaGpuPowerSnapshot(instanceId, out var resolvedId, inspectSiblings: false);
                if (!snapshot.IsD3 || !string.Equals(instanceId, resolvedId, StringComparison.OrdinalIgnoreCase))
                    return false;

                lock (_ensureLock)
                {
                    if (token.IsCancellationRequested || !ReferenceEquals(_ensureDGPUEjectedIfNeededCancellationTokenSource, source))
                    {
                        return false;
                    }

                    notificationStarted = Interlocked.CompareExchange(ref _ejectNotificationInFlight, 1, 0) == 0;
                    return notificationStarted;
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            if (notificationStarted)
            {
                Volatile.Write(ref _ejectNotificationInFlight, 0);
            }
        }
    }

    public Task EnsureDGPUEjectedIfNeededAsync(CancellationToken cancellationToken = default) =>
        TryStartEjectObservationAsync(null, checkD0Activity: !IoCContainer.Resolve<GPUController>().IsStarted, cancellationToken);

    internal Task<bool> TryWaitForDgpuSleepAsync(string instanceId, bool hasLowPowerSamples, CancellationToken cancellationToken) =>
        TryStartEjectObservationAsync(instanceId, checkD0Activity: !hasLowPowerSamples, cancellationToken);

    private async Task<bool> TryStartEjectObservationAsync(string? idleInstanceId, bool checkD0Activity, CancellationToken cancellationToken)
    {
        if (ShouldKeepDGPUAsleep())
        {
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var preflight = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        preflight.CancelAfter(EjectCheckTimeout);

        try
        {
            if (!await dgpuNotify.IsSupportedAsync().WaitAsync(preflight.Token).ConfigureAwait(false)
                || !await ShouldDGPUBeEjectedAsync(preflight.Token).ConfigureAwait(false))
            {
                return false;
            }

            var snapshot = Devices.GetNvidiaGpuPowerSnapshot(idleInstanceId, out var instanceId, inspectSiblings: false);
            if (instanceId is null
                || (idleInstanceId is not null && !string.Equals(idleInstanceId, instanceId, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            string[]? nvidiaEngineKeys = null;
            if (!snapshot.IsD3)
            {
                if (snapshot.GpuState != NvidiaGpuKernelPowerState.Active || (idleInstanceId is null && !checkD0Activity))
                {
                    return false;
                }

                if (checkD0Activity)
                {
                    nvidiaEngineKeys = await Task.Run(Displays.GetNvidiaGpuEngineKeys, preflight.Token).WaitAsync(preflight.Token).ConfigureAwait(false);
                    if (nvidiaEngineKeys.Length == 0 || !await WMI.Win32.AreGpuEnginesIdleAsync(nvidiaEngineKeys, preflight.Token)
                            .WaitAsync(preflight.Token).ConfigureAwait(false))
                    {
                        return false;
                    }
                }
            }

            CancellationTokenSource source;
            CancellationToken token;
            lock (_ensureLock)
            {
                preflight.Token.ThrowIfCancellationRequested();
                if (_ensureDGPUEjectedIfNeededCancellationTokenSource is not null)
                {
                    return false;
                }

                source = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                token = source.Token;
                Volatile.Write(ref _ensureDGPUEjectedIfNeededCancellationTokenSource, source);
            }

            _ = Task.Run(() => ObserveDgpuEjectAsync(instanceId, snapshot.IsD3, nvidiaEngineKeys, source, token));
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (preflight.IsCancellationRequested)
        {
            Log.Instance.Trace($"Timed out starting dGPU eject observation.");
            return false;
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to start dGPU eject observation.", ex);
            return false;
        }
    }

    private async Task ObserveDgpuEjectAsync(string instanceId, bool enteredD3, string[]? nvidiaEngineKeys,
        CancellationTokenSource source, CancellationToken token)
    {
        const int maxSteps = 12;
        const int notifyRetryDelaySteps = 2;
        var siblingWaitSteps = 0;
        var nextNotifyStep = 0;

        try
        {
            for (var step = 0; step < maxSteps; step++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(2500), token).ConfigureAwait(false);
                if (!await ShouldDGPUBeEjectedAsync(token).ConfigureAwait(false))
                {
                    return;
                }

                var snapshot = Devices.GetNvidiaGpuPowerSnapshot(instanceId, out var resolvedId, inspectSiblings: true);
                if (!string.Equals(instanceId, resolvedId, StringComparison.OrdinalIgnoreCase)
                    || (enteredD3 && snapshot.GpuState == NvidiaGpuKernelPowerState.Active))
                {
                    return;
                }

                if (!snapshot.IsD3)
                {
                    if (snapshot.GpuState == NvidiaGpuKernelPowerState.Active)
                    {
                        nvidiaEngineKeys ??= await Task.Run(Displays.GetNvidiaGpuEngineKeys, token)
                            .WaitAsync(EjectCheckTimeout, token).ConfigureAwait(false);
                        if (nvidiaEngineKeys.Length == 0 || !await WMI.Win32.AreGpuEnginesIdleAsync(nvidiaEngineKeys, token)
                                .WaitAsync(EjectCheckTimeout, token).ConfigureAwait(false))
                        {
                            return;
                        }
                    }

                    siblingWaitSteps = 0;
                    continue;
                }

                enteredD3 = true;
                var siblingsReady = !snapshot.HasActiveSiblingDevice || ++siblingWaitSteps >= 3;
                if (siblingsReady && step >= nextNotifyStep)
                {
                    await TryNotifyDgpuEjectAsync(instanceId, source, token).WaitAsync(token).ConfigureAwait(false);
                    nextNotifyStep = step + notifyRetryDelaySteps;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to observe dGPU eject.", ex);
        }
        finally
        {
            lock (_ensureLock)
            {
                if (ReferenceEquals(_ensureDGPUEjectedIfNeededCancellationTokenSource, source))
                {
                    Volatile.Write(ref _ensureDGPUEjectedIfNeededCancellationTokenSource, null);
                    source.Dispose();
                }
            }
        }
    }

    public bool ShouldKeepDGPUAsleep() => Volatile.Read(ref _ensureDGPUEjectedIfNeededCancellationTokenSource) is not null;

    public void CancelEnsureDgpuEjected()
    {
        CancellationTokenSource? source;
        lock (_ensureLock)
        {
            source = _ensureDGPUEjectedIfNeededCancellationTokenSource;
            Volatile.Write(ref _ensureDGPUEjectedIfNeededCancellationTokenSource, null);
        }

        source?.Cancel();
        source?.Dispose();
    }

    private async Task<bool> NeedsGraphicsDeviceSwitchAsync(HybridModeState target)
    {
        if (_lastState.HasValue && IsHybridMode(_lastState.Value) && IsHybridMode(target))
            return false;

        var mi = await Compatibility.GetMachineInformationAsync().ConfigureAwait(false);
        if (mi.LegionSeries != LegionSeries.ThinkBook)
            return false;

        return await biosHybridMode.IsUMAEnabledAsync().ConfigureAwait(false);
    }

    private static (GSyncState, IGPUModeState) Unpack(HybridModeState state) => state switch
    {
        HybridModeState.On => (GSyncState.Off, IGPUModeState.Default),
        HybridModeState.OnIGPUOnly => (GSyncState.Off, IGPUModeState.IGPUOnly),
        HybridModeState.OnAuto => (GSyncState.Off, IGPUModeState.Auto),
        HybridModeState.Off => (GSyncState.On, IGPUModeState.Default),
        _ => throw new InvalidOperationException("Invalid state"),
    };

    private static HybridModeState Pack(GSyncState state1, IGPUModeState state2) => (state1, state2) switch
    {
        (GSyncState.Off, IGPUModeState.Default) => HybridModeState.On,
        (GSyncState.Off, IGPUModeState.IGPUOnly) => HybridModeState.OnIGPUOnly,
        (GSyncState.Off, IGPUModeState.Auto) => HybridModeState.OnAuto,
        (GSyncState.On, _) => HybridModeState.Off,
        _ => throw new InvalidOperationException("Invalid state"),
    };
}