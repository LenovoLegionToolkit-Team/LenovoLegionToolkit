using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Features.Hybrid.Notify;
using LenovoLegionToolkit.Lib.System;
using LenovoLegionToolkit.Lib.System.Management;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Lib.Features.Hybrid;

public class HybridModeFeature(GSyncFeature gSyncFeature, IGPUModeFeature igpuModeFeature, DGPUNotify dgpuNotify, BiosHybridModeFeature biosHybridMode) : IFeature<HybridModeState>
{
    private readonly Lock _ensureLock = new();
    private CancellationTokenSource? _ensureDGPUEjectedIfNeededCancellationTokenSource;
    private int _isEnsuringEjected;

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

    public async Task<bool> ShouldDGPUBeEjectedAsync()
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

    public async Task EnsureDGPUEjectedIfNeededAsync()
    {
        if (Volatile.Read(ref _isEnsuringEjected) != 0)
        {
            return;
        }

        try
        {
            if (!await dgpuNotify.IsSupportedAsync().ConfigureAwait(false)
                || !await ShouldDGPUBeEjectedAsync().ConfigureAwait(false))
            {
                return;
            }

            var initialSnapshot = Devices.GetNvidiaGpuPowerSnapshot(null, out _, inspectSiblings: false);
            if (initialSnapshot.GpuState == NvidiaGpuKernelPowerState.NotPresent
                && !await dgpuNotify.IsDGPUAvailableAsync().ConfigureAwait(false))
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _isEnsuringEjected, 1, 0) != 0)
            {
                return;
            }
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to check initial dGPU eject state.", ex);
            return;
        }

        var (myCts, token) = ResetEnsureCancellationToken();

        _ = Task.Run(async () =>
        {
            try
            {
                const int activeProtectDelayMs = 2500;
                const int backgroundWatchDelayMs = 10000;
                const int maxActiveProtectSteps = 10;
                const int maxTotalSteps = 14;

                var step = 1;
                var siblingWaitSteps = 0;
                string? cachedInstanceId = null;

                Log.Instance.Trace($"Will make sure that dGPU is ejected. [protectSteps={maxActiveProtectSteps}, totalSteps={maxTotalSteps}]");

                while (step <= maxTotalSteps)
                {
                    if (step == maxActiveProtectSteps + 1)
                    {
                        ReleaseProtectionFlagIfOwner(myCts);
                        Log.Instance.Trace($"Active eject protection window ended; continuing low-overhead background watch.");
                    }

                    var delayMs = step <= maxActiveProtectSteps ? activeProtectDelayMs : backgroundWatchDelayMs;
                    await Task.Delay(delayMs, token).ConfigureAwait(false);

                    if (token.IsCancellationRequested)
                    {
                        Log.Instance.Trace($"Cancelled, aborting...");
                        break;
                    }

                    if (!await ShouldDGPUBeEjectedAsync().ConfigureAwait(false))
                    {
                        Log.Instance.Trace($"dGPU eject is no longer expected, aborting...");
                        break;
                    }

                    var snapshot = Devices.GetNvidiaGpuPowerSnapshot(cachedInstanceId, out cachedInstanceId, inspectSiblings: true);
                    if (snapshot.GpuState == NvidiaGpuKernelPowerState.NotPresent
                        || !await dgpuNotify.IsDGPUAvailableAsync().ConfigureAwait(false))
                    {
                        Log.Instance.Trace($"dGPU already unavailable, aborting...");
                        break;
                    }

                    if (snapshot.GpuState == NvidiaGpuKernelPowerState.LowPower)
                    {
                        if (!snapshot.HasActiveSiblingDevice)
                        {
                            siblingWaitSteps = 0;
                            Log.Instance.Trace($"dGPU and sibling devices are in low power; notifying BIOS... [step={step}/{maxTotalSteps}]");
                            await dgpuNotify.NotifyAsync(false).ConfigureAwait(false);
                        }
                        else if (++siblingWaitSteps >= 3)
                        {
                            siblingWaitSteps = 0;
                            Log.Instance.Trace($"dGPU is in low power while sibling device remains active ({snapshot.ActiveSiblingNames}); sending fallback BIOS notify... [step={step}/{maxTotalSteps}]");
                            await dgpuNotify.NotifyAsync(false).ConfigureAwait(false);
                        }
                        else
                        {
                            Log.Instance.Trace($"Waiting for active PCIe sibling device(s) to enter D3: {snapshot.ActiveSiblingNames}");
                        }
                    }
                    else
                    {
                        siblingWaitSteps = 0;
                    }

                    step++;
                }
            }
            catch (OperationCanceledException)
            {
                Log.Instance.Trace($"Cancelled, aborting...");
            }
            catch (Exception ex)
            {
                Log.Instance.Trace($"Failed to ensure dGPU is ejected", ex);
            }
            finally
            {
                ReleaseProtectionFlagIfOwner(myCts);
            }
        }, token);
    }

    public bool ShouldKeepDGPUAsleep() => Volatile.Read(ref _isEnsuringEjected) != 0;

    private (CancellationTokenSource Cts, CancellationToken Token) ResetEnsureCancellationToken()
    {
        CancellationTokenSource? oldCts;
        var newCts = new CancellationTokenSource();
        lock (_ensureLock)
        {
            oldCts = _ensureDGPUEjectedIfNeededCancellationTokenSource;
            _ensureDGPUEjectedIfNeededCancellationTokenSource = newCts;
        }

        oldCts?.Cancel();
        oldCts?.Dispose();
        return (newCts, newCts.Token);
    }

    private void ReleaseProtectionFlagIfOwner(CancellationTokenSource ownerCts)
    {
        lock (_ensureLock)
        {
            if (ReferenceEquals(_ensureDGPUEjectedIfNeededCancellationTokenSource, ownerCts))
            {
                Interlocked.Exchange(ref _isEnsuringEjected, 0);
            }
        }
    }

    private void CancelEnsureDgpuEjected()
    {
        CancellationTokenSource? oldCts;
        lock (_ensureLock)
        {
            oldCts = _ensureDGPUEjectedIfNeededCancellationTokenSource;
            _ensureDGPUEjectedIfNeededCancellationTokenSource = null;
        }

        oldCts?.Cancel();
        oldCts?.Dispose();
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