using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Extensions;
using LenovoLegionToolkit.Lib.Features.Hybrid;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.Lib.System;
using LenovoLegionToolkit.Lib.System.Management;
using LenovoLegionToolkit.Lib.Utils;
using NeoSmart.AsyncLock;
using NvAPIWrapper.Native.Exceptions;
using NvAPIWrapper.Native.General;
using NvAPIWrapper.Native.GPU;
using NvAPIWrapper.Native.Interfaces.GPU;
using Windows.Win32.Foundation;
using Resource = LenovoLegionToolkit.Lib.Resources.Resource;

namespace LenovoLegionToolkit.Lib.Controllers;

public class GPUController
{
    private readonly AsyncLock _stateLock = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly SemaphoreSlim _pStateGate = new(1, 1);
    private readonly Lock _ownersLock = new();
    private readonly HashSet<object> _owners = [];

    public int Interval { get; set; } = 5000;

    private CancellationTokenSource? _refreshCancellationTokenSource;

    private GPUState _state = GPUState.Unknown;
    private List<Process> _processes = [];
    private List<Process> _systemProcesses = [];
    private List<Process> _allProcesses = [];
    private string? _gpuInstanceId;
    private string? _kernelGpuInstanceId;
    private string? _performanceState;
    private string? _sleepBlockerReason;

    public PerformanceStateId? CurrentPerformanceState { get; private set; }

    public event EventHandler<GPUStatus>? Refreshed;
    public bool IsStarted => Volatile.Read(ref _refreshCancellationTokenSource) is not null;

    public bool IsSupported()
    {
        if (NVAPI.IsInitialized)
        {
            return true;
        }

        return Devices.GetNvidiaGpuKernelPowerState(_kernelGpuInstanceId, out _kernelGpuInstanceId) != NvidiaGpuKernelPowerState.NotPresent;
    }

    public async Task<GPUState> GetLastKnownStateAsync()
    {
        using (await _stateLock.LockAsync().ConfigureAwait(false))
        {
            return _state;
        }
    }

    public async Task<GPUStatus> RefreshNowAsync()
    {
        await _refreshGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await DoRefreshAsync(CancellationToken.None).ConfigureAwait(false);

            using (await _stateLock.LockAsync().ConfigureAwait(false))
            {
                return CreateStatusLocked();
            }
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public Task StartAsync(int delay = -1, int? interval = null, object? owner = null)
    {
        var startupDelay = delay >= 0 ? delay : IoCContainer.Resolve<ApplicationSettings>().Store.GPUMonitoringStartupDelay;

        CancellationTokenSource source;
        lock (_ownersLock)
        {
            if (owner is not null)
            {
                _owners.Add(owner);
            }

            if (interval.HasValue)
            {
                Interval = interval.Value;
            }

            if (_refreshCancellationTokenSource is not null)
            {
                return Task.CompletedTask;
            }

            source = new CancellationTokenSource();
            _refreshCancellationTokenSource = source;
        }

        _ = Task.Run(() => RefreshLoopAsync(startupDelay, source, source.Token));

        return Task.CompletedTask;
    }

    public async Task StopAsync(bool waitForFinish = false, object? owner = null)
    {
        CancellationTokenSource? source;
        lock (_ownersLock)
        {
            if (owner is not null)
            {
                if (!_owners.Remove(owner) || _owners.Count > 0)
                {
                    return;
                }
            }
            else
            {
                _owners.Clear();
            }

            source = _refreshCancellationTokenSource;
            _refreshCancellationTokenSource = null;
        }

        if (source is null)
        {
            return;
        }

        try
        {
            await source.CancelAsync().ConfigureAwait(false);

            await _refreshGate.WaitAsync().ConfigureAwait(false);
            _refreshGate.Release();
        }
        finally
        {
            source.Dispose();
        }
    }

    public async Task RestartGPUAsync()
    {
        string? gpuInstanceId;

        using (await _stateLock.LockAsync().ConfigureAwait(false))
        {
            if (_state is not GPUState.Active and not GPUState.Inactive)
            {
                return;
            }

            gpuInstanceId = _gpuInstanceId;
        }

        if (string.IsNullOrEmpty(gpuInstanceId))
        {
            return;
        }

        Log.Instance.Trace($"Restarting GPU... [gpuInstanceId={gpuInstanceId}]");

        await CMD.RunAsync("pnputil", $"/restart-device \"{gpuInstanceId}\"").ConfigureAwait(false);
    }

    public async Task KillGPUProcessesAsync()
    {
        List<Process> processes;
        string? gpuInstanceId;

        using (await _stateLock.LockAsync().ConfigureAwait(false))
        {
            if (_state is not GPUState.Active)
            {
                return;
            }

            processes = [.. _processes];
            gpuInstanceId = _gpuInstanceId;
        }

        if (string.IsNullOrEmpty(gpuInstanceId) || processes.Count == 0)
        {
            return;
        }

        Log.Instance.Trace($"Killing GPU processes... [gpuInstanceId={gpuInstanceId}]");

        using var currentProcess = Process.GetCurrentProcess();
        var currentSessionId = currentProcess.SessionId;
        foreach (var process in processes)
        {
            try
            {
                if (currentSessionId == 0 || process.Id == currentProcess.Id || process.SessionId != currentSessionId || process.HasExited)
                    continue;

                process.Kill(true);
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == (int)WIN32_ERROR.ERROR_ACCESS_DENIED)
            {
                Log.Instance.Trace($"Access denied when stopping a process. [pid={process.Id}]");
            }
            catch (InvalidOperationException) { }
            catch (Exception ex)
            {
                Log.Instance.Trace($"Couldn't kill process. [pid={process.Id}]", ex);
            }
        }
    }

    private async Task RefreshLoopAsync(int delay, CancellationTokenSource source, CancellationToken token)
    {
        try
        {
            await Task.Delay(delay, token).ConfigureAwait(false);

            while (true)
            {
                token.ThrowIfCancellationRequested();

                GPUStatus? status = null;
                await _refreshGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    await DoRefreshAsync(token).ConfigureAwait(false);

                    using (await _stateLock.LockAsync(token).ConfigureAwait(false))
                    {
                        status = CreateStatusLocked();
                    }
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    Log.Instance.Trace($"GPU refresh failed. Retrying on the next interval.", ex);
                }
                finally
                {
                    _refreshGate.Release();
                }

                if (status is { } refreshedStatus && !token.IsCancellationRequested)
                    Refreshed?.Invoke(this, refreshedStatus);

                var interval = Interval;
                if (interval > 0 || status is null)
                {
                    await Task.Delay(interval > 0 ? interval : 1000, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Instance.Trace($"GPU refresh loop stopped.", ex);
        }
        finally
        {
            var shouldDispose = false;
            lock (_ownersLock)
            {
                if (ReferenceEquals(_refreshCancellationTokenSource, source))
                {
                    _refreshCancellationTokenSource = null;
                    shouldDispose = true;
                }
            }

            if (shouldDispose)
                source.Dispose();
        }
    }

    private async Task DoRefreshAsync(CancellationToken token)
    {
        var hybridModeFeature = IoCContainer.Resolve<HybridModeFeature>();
        if (hybridModeFeature.ShouldKeepDGPUAsleep())
        {
            using (await _stateLock.LockAsync(token).ConfigureAwait(false))
            {
                ResetStateLocked(GPUState.PoweredOff, Resource.GPUController_PoweredOff);
            }
            Log.Instance.Trace($"dGPU eject is being ensured — skipping NVAPI refresh.");

            return;
        }

        string? cachedGpuInstanceId;
        GPUState oldState;
        using (await _stateLock.LockAsync(token).ConfigureAwait(false))
        {
            oldState = _state;
            cachedGpuInstanceId = _gpuInstanceId;
        }

        var kernelState = Devices.GetNvidiaGpuKernelPowerState(_kernelGpuInstanceId ?? cachedGpuInstanceId, out _kernelGpuInstanceId);
        if (kernelState == NvidiaGpuKernelPowerState.NotPresent)
        {
            using (await _stateLock.LockAsync(token).ConfigureAwait(false))
            {
                ResetStateLocked(GPUState.NvidiaGpuNotFound);
            }

            return;
        }

        if (kernelState == NvidiaGpuKernelPowerState.LowPower)
        {
            using (await _stateLock.LockAsync(token).ConfigureAwait(false))
            {
                ResetStateLocked(GPUState.PoweredOff, Resource.GPUController_PoweredOff);
            }

            if (oldState != GPUState.PoweredOff)
                Log.Instance.Trace($"dGPU is powered off. [reason=kernelPowerState]");

            return;
        }

        NVAPI.Initialize();

        var gpu = NVAPI.GetGPU();
        if (gpu is null)
        {
            using (await _stateLock.LockAsync(token).ConfigureAwait(false))
            {
                ResetStateLocked(GPUState.NvidiaGpuNotFound);
            }

            return;
        }

        var coprocInfo = NVAPI.GetCoprocInfo(gpu);
        if (coprocInfo != null && coprocInfo.PowerState is CoprocPowerState.Gc6 or CoprocPowerState.GcOff)
        {
            using (await _stateLock.LockAsync(token).ConfigureAwait(false))
            {
                ResetStateLocked(GPUState.PoweredOff, Resource.GPUController_PoweredOff);
            }

            if (oldState != GPUState.PoweredOff)
                Log.Instance.Trace($"dGPU is powered off. [reason=coprocPowerState, powerState={coprocInfo.PowerState}]");

            return;
        }

        GPUState newState;
        List<Process> newProcesses;
        List<Process> newAllProcesses;
        string? newGpuInstanceId;
        string? newPerformanceState;

        try
        {
            CurrentPerformanceState = NVAPI.GetCurrentPerformanceState(gpu);
            var pState = CurrentPerformanceState ?? gpu.PerformanceStatesInfo?.CurrentPerformanceState?.StateId;
            var stateId = pState != null ? $"P{(uint)pState}" : null;
            newPerformanceState = Resource.GPUController_PoweredOn;
            if (!string.IsNullOrWhiteSpace(stateId))
            {
                newPerformanceState += $", {stateId}";
            }
        }
        catch (NVIDIAApiException ex) when (ex.Status == Status.PortIdNotFound || ex.Status == Status.GpuNotPowered)
        {
            using (await _stateLock.LockAsync(token).ConfigureAwait(false))
            {
                ResetStateLocked(GPUState.PoweredOff, Resource.GPUController_PoweredOff);
            }

            if (oldState != GPUState.PoweredOff)
                Log.Instance.Trace($"dGPU is powered off. [reason=nvapiException, status={ex.Status}]");

            return;
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"GPU status exception.", ex);
            newPerformanceState = null;
        }

        newGpuInstanceId = cachedGpuInstanceId;
        if (string.IsNullOrEmpty(newGpuInstanceId))
        {
            var pnpDeviceIdPart = NVAPI.GetGPUId(gpu);
            if (!string.IsNullOrEmpty(pnpDeviceIdPart))
            {
                newGpuInstanceId = await WMI.Win32.PnpEntity.GetDeviceIDAsync(pnpDeviceIdPart).ConfigureAwait(false);
            }

        }

        List<Process> processNames;
        try
        {
            var (allProcessNames, filteredProcessNames) = NVAPIExtensions.GetActiveProcesses(gpu);
            newAllProcesses = allProcessNames;
            processNames = filteredProcessNames;
        }
        catch (NVIDIAApiException ex)
        {
            Log.Instance.Trace($"NVAPI exception in GetActiveProcesses.", ex);
            NVAPI.IsInitialized = false;
            using (await _stateLock.LockAsync(token).ConfigureAwait(false))
            {
                ResetStateLocked(GPUState.Unknown);
            }

            return;
        }

        var feature = IoCContainer.Resolve<HybridModeFeature>();

        if (await feature.GetStateAsync().ConfigureAwait(false) == HybridModeState.Off)
        {
            newProcesses = processNames;
            newState = GPUState.MonitorConnected;
        }
        else if (processNames.Count != 0)
        {
            newProcesses = processNames;
            newState = GPUState.Active;
        }
        else if (NVAPI.IsDisplayConnected(gpu))
        {
            newProcesses = processNames;
            newState = GPUState.MonitorConnected;
        }
        else
        {
            newProcesses = [];
            newState = GPUState.Inactive;
        }

        var newSystemProcesses = newAllProcesses.Count > 0
            ? newAllProcesses.Except(newProcesses).ToList()
            : [];

        string? newSleepBlockerReason = null;
        if (newState is GPUState.Active or GPUState.Inactive)
        {
            var blockerInfo = NVAPI.GetCoprocInfo(gpu) ?? coprocInfo;
            if (blockerInfo is not null)
            {
                var reason = FormatBlockerReason(blockerInfo);
                if (!string.IsNullOrWhiteSpace(reason))
                {
                    newSleepBlockerReason = reason;
                }
            }
        }

        using (await _stateLock.LockAsync(token).ConfigureAwait(false))
        {
            _state = newState;
            _performanceState = newPerformanceState;
            _processes = newProcesses;
            _systemProcesses = newSystemProcesses;
            _allProcesses = newAllProcesses;
            _gpuInstanceId = newGpuInstanceId;
            _sleepBlockerReason = newSleepBlockerReason;
        }

        if ((oldState is GPUState.PoweredOff or GPUState.Unknown or GPUState.NvidiaGpuNotFound) &&
            (newState is GPUState.Active or GPUState.Inactive or GPUState.MonitorConnected))
        {
            var lockedPState = IoCContainer.Resolve<ApplicationSettings>().Store.LockedPStateId;
            if (IsPStateSelectionActive(lockedPState))
            {
                _ = ApplyPStateAsync(lockedPState);
            }
        }
    }

    public IReadOnlyList<Process> ActiveProcesses => _processes;
    public IReadOnlyList<Process> AllActiveProcesses => _allProcesses;

    public const string GPU_PREFERENCES_HIVE = "HKEY_CURRENT_USER";
    public const string GPU_PREFERENCES_KEY = @"SOFTWARE\Microsoft\DirectX\UserGpuPreferences";

    public GpuPreference GetGpuPreference(string exePath)
    {
        var prefString = ReadGpuPreferenceValue(exePath);

        var isOurApp = string.Equals(exePath, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);
        var aumid = isOurApp ? GetAppUserModelId() : null;

        if (string.IsNullOrEmpty(prefString) && !string.IsNullOrEmpty(aumid))
            prefString = ReadGpuPreferenceValue(aumid);

        return ParseGpuPreference(prefString);
    }

    public bool SetGpuPreference(string exePath, GpuPreference preference)
    {
        try
        {
            var isOurApp = string.Equals(exePath, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);
            var aumid = isOurApp ? GetAppUserModelId() : null;

            var names = new List<string> { exePath };
            if (!string.IsNullOrEmpty(aumid))
                names.Add(aumid);

            foreach (var name in names)
                WriteGpuPreference(name, preference);

            return names.TrueForAll(name => ParseGpuPreference(ReadGpuPreferenceValue(name)) == preference);
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to set GPU preference for {exePath}.", ex);
            return false;
        }
    }

    private static string ReadGpuPreferenceValue(string name) => Registry.GetValue(GPU_PREFERENCES_HIVE, GPU_PREFERENCES_KEY, name, string.Empty);

    private static GpuPreference ParseGpuPreference(string prefString)
    {
        foreach (var flag in prefString.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (flag == "GpuPreference=1")
                return GpuPreference.Integrated;

            if (flag == "GpuPreference=2")
                return GpuPreference.Discrete;
        }

        return GpuPreference.Default;
    }

    private static void WriteGpuPreference(string name, GpuPreference preference)
    {
        if (preference == GpuPreference.Default)
        {
            Registry.DeleteValue(GPU_PREFERENCES_HIVE, GPU_PREFERENCES_KEY, name);
            return;
        }

        var existing = Registry.GetValue(GPU_PREFERENCES_HIVE, GPU_PREFERENCES_KEY, name, string.Empty);
        var flags = existing.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Where(flag => !flag.StartsWith("GpuPreference=", StringComparison.Ordinal))
            .ToList();

        flags.Add(preference == GpuPreference.Integrated ? "GpuPreference=1" : "GpuPreference=2");

        Registry.SetValue(GPU_PREFERENCES_HIVE, GPU_PREFERENCES_KEY, name, $"{string.Join(';', flags)};", false, Microsoft.Win32.RegistryValueKind.String);
    }

    private List<PerformanceStateId>? _cachedSupportedPerformanceStates;

    public List<PerformanceStateId> GetSupportedPerformanceStates()
    {
        if (_cachedSupportedPerformanceStates is { Count: > 0 } cached)
            return cached;

        try
        {
            var gpu = NVAPI.GetGPU();
            if (gpu is null)
                return [];

            var states = NVAPI.GetSupportedPerformanceStates(gpu);
            if (states.Count > 0)
            {
                _cachedSupportedPerformanceStates = states;
            }

            return states;
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to get supported performance states.", ex);
            return [];
        }
    }

    public const int AutoPStateId = -1;

    public const int RatedTdpPStateId = -2;

    public static bool IsPStateSelectionActive(int pStateId) => pStateId >= 0 || pStateId == RatedTdpPStateId;

    public async Task<PStateApplyResult> SetPStateAsync(int pStateId)
    {
        var settings = IoCContainer.Resolve<ApplicationSettings>();
        settings.Store.LockedPStateId = pStateId;
        settings.SynchronizeStore();

        return await ApplyPStateAsync(pStateId).ConfigureAwait(false);
    }

    public async Task<PStateApplyResult> SetPStatePinModeAsync(PStatePinMode pinMode)
    {
        var settings = IoCContainer.Resolve<ApplicationSettings>();
        settings.Store.PStatePinMode = pinMode;
        settings.SynchronizeStore();

        var pStateId = settings.Store.LockedPStateId;
        if (pStateId < 0)
            return PStateApplyResult.Skipped;

        return await ApplyPStateAsync(pStateId).ConfigureAwait(false);
    }

    public async Task<PStateApplyResult> ApplyPStateAsync(int pStateId)
    {
        await _pStateGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IoCContainer.Resolve<HybridModeFeature>().ShouldKeepDGPUAsleep())
            {
                Log.Instance.Trace($"dGPU eject is being ensured, skipping P-State apply.");
                return PStateApplyResult.Skipped;
            }

            var gpu = NVAPI.GetGPU();
            if (gpu is null)
                return PStateApplyResult.Skipped;

            if (pStateId == RatedTdpPStateId)
            {
                Log.Instance.Trace($"Setting GPU to rated TDP mode.");
                return NVAPI.SetRatedTdp(gpu) ? PStateApplyResult.Applied : PStateApplyResult.Failed;
            }

            if (pStateId < 0)
            {
                Log.Instance.Trace($"Resetting GPU to dynamic P-State mode.");
                return NVAPI.ResetDynamicPerformanceStates(gpu) ? PStateApplyResult.Applied : PStateApplyResult.Failed;
            }

            var pinMode = IoCContainer.Resolve<ApplicationSettings>().Store.PStatePinMode;
            var targetState = (PerformanceStateId)(uint)pStateId;

            var supportedStates = GetSupportedPerformanceStates();
            if (supportedStates.Count > 0 && !supportedStates.Contains(targetState))
            {
                Log.Instance.Trace($"P-State {targetState} is not reported as supported, skipping apply.");
                return PStateApplyResult.Failed;
            }

            Log.Instance.Trace($"Setting GPU P-State lock to: {targetState}, pin mode: {pinMode}");
            return NVAPI.SetPerformanceState(gpu, targetState, pinMode) ? PStateApplyResult.Applied : PStateApplyResult.Failed;
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to apply P-State {pStateId}.", ex);
            return PStateApplyResult.Failed;
        }
        finally
        {
            _pStateGate.Release();
        }
    }

    private GPUStatus CreateStatusLocked() => new(_state, _performanceState, _processes, _sleepBlockerReason, _systemProcesses, CurrentPerformanceState);

    private void ResetStateLocked(GPUState state, string? performanceState = null)
    {
        CurrentPerformanceState = null;
        _state = state;
        _performanceState = performanceState;
        _processes = [];
        _systemProcesses = [];
        _allProcesses = [];
        _gpuInstanceId = null;
        _sleepBlockerReason = null;
    }

    private static string? GetBlockerReasonText(int bit) => bit switch
    {
        0 => Resource.GPUController_Coproc_Blocker_Workload,
        2 => Resource.GPUController_Coproc_Blocker_WakeLock,
        5 => Resource.GPUController_Coproc_Blocker_WakeCooldown,
        6 => Resource.GPUController_Coproc_Blocker_Peripheral,
        7 => Resource.GPUController_Coproc_Blocker_ActiveResources,
        10 => Resource.GPUController_Coproc_Blocker_DisplayActive,
        13 => Resource.GPUController_Coproc_Blocker_PowerTransition,
        14 => Resource.GPUController_Coproc_Blocker_PerfBoost,
        17 => Resource.GPUController_Coproc_Blocker_DeviceCheck,
        19 or 20 => Resource.GPUController_Coproc_Blocker_DriverNotReady,
        22 => Resource.GPUController_Coproc_Blocker_DriverQuery,
        25 => Resource.GPUController_Coproc_Blocker_DriverBusy,
        26 => Resource.GPUController_Coproc_Blocker_PowerPolicy,
        27 => Resource.GPUController_Coproc_Blocker_GraphicsDriverHold,
        28 => Resource.GPUController_Coproc_Blocker_PowerBudget,
        _ => null
    };

    private static string FormatBlockerReason(ICoprocInfo coprocInfo)
    {
        if (coprocInfo.PowerState is CoprocPowerState.Gc6 or CoprocPowerState.GcOff)
        {
            return string.Empty;
        }

        if (coprocInfo.GcOffVersion == 0 && !coprocInfo.IsRtd3Enabled && !coprocInfo.IsGc6Enabled)
        {
            return Resource.GPUController_Coproc_NoSleepSupport;
        }

        var rawReason = coprocInfo.NotEnterGCOFFReason | coprocInfo.NotEnterGC6Reason;
        var items = new List<string>();

        if (rawReason != 0)
        {
            uint unknownMask = 0;

            for (var bit = 0; bit < 32; bit++)
            {
                var bitMask = 1u << bit;
                if ((rawReason & bitMask) == 0)
                {
                    continue;
                }

                var text = GetBlockerReasonText(bit);
                if (text is not null)
                {
                    items.Add(text);
                }
                else
                {
                    unknownMask |= bitMask;
                }
            }

            if (unknownMask != 0)
            {
                items.Add($"0x{unknownMask:X}");
            }
        }
        else if (coprocInfo.IsPipelineActive)
        {
            items.Add(Resource.GPUController_Coproc_Blocker_PipelineActive);
        }
        else if (coprocInfo.GcoffRefCount > 0 || coprocInfo.Gc6RefCount > 0 || coprocInfo.ActiveObjectCount > 0)
        {
            items.Add(Resource.GPUController_Coproc_Blocker_ActiveResources);
        }

        return items.Count > 0
            ? string.Format(Resource.GPUController_Coproc_SleepBlocked, string.Join(", ", items.Distinct()))
            : string.Empty;
    }

    private static string? GetAppUserModelId()
    {
        try
        {
            return Windows.ApplicationModel.Package.Current.Id.FamilyName + "!App";
        }
        catch
        {
            return null;
        }
    }
}
