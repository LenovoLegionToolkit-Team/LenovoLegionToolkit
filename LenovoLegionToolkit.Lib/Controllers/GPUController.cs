using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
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
using NvAPIWrapper.Native.GPU.Structures;
using Resource = LenovoLegionToolkit.Lib.Resources.Resource;

namespace LenovoLegionToolkit.Lib.Controllers;

public class GPUController
{
    private readonly AsyncLock _stateLock = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly SemaphoreSlim _pStateGate = new(1, 1);

    public int Interval { get; set; } = 5000;

    private CancellationTokenSource? _refreshCancellationTokenSource;

    private GPUState _state = GPUState.Unknown;
    private List<Process> _processes = [];
    private List<Process> _allProcesses = [];
    private string? _gpuInstanceId;
    private string? _performanceState;
    private string? _sleepBlockerReason;

    public PerformanceStateId? CurrentPerformanceState { get; private set; }

    public event EventHandler<GPUStatus>? Refreshed;
    public bool IsStarted => _refreshCancellationTokenSource is not null;

    public bool IsSupported() => NVAPI.IsAvailable();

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
        }
        finally
        {
            _refreshGate.Release();
        }

        using (await _stateLock.LockAsync().ConfigureAwait(false))
        {
            return new GPUStatus(_state, _performanceState, _processes, _sleepBlockerReason);
        }
    }

    public Task StartAsync(int delay = -1, int interval = 5_000)
    {
        if (IsStarted)
        {
            return Task.CompletedTask;
        }

        Interval = interval;

        var startupDelay = delay >= 0 ? delay : IoCContainer.Resolve<ApplicationSettings>().Store.GPUMonitoringStartupDelay;

        _refreshCancellationTokenSource = new CancellationTokenSource();
        var token = _refreshCancellationTokenSource.Token;

        // Do not flow the automation step context into the long-lived refresh
        // loop. Events raised by the loop are independent of the step that
        // happened to start it.
        if (ExecutionContext.IsFlowSuppressed())
        {
            _ = RefreshLoopAsync(startupDelay, token);
        }
        else
        {
            using (ExecutionContext.SuppressFlow())
            {
                _ = RefreshLoopAsync(startupDelay, token);
            }
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(bool waitForFinish = false)
    {
        if (_refreshCancellationTokenSource is null)
        {
            return;
        }

        await _refreshCancellationTokenSource.CancelAsync().ConfigureAwait(false);

        await _refreshGate.WaitAsync().ConfigureAwait(false);
        _refreshGate.Release();

        _refreshCancellationTokenSource = null;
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

        foreach (var process in processes)
        {
            try
            {
                process.Kill(true);
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Instance.Trace($"Couldn't kill process. [pid={process.Id}, name={process.ProcessName}]", ex);
            }
        }
    }

    private async Task RefreshLoopAsync(int delay, CancellationToken token)
    {
        try
        {
            Log.Instance.Trace($"Initializing NVAPI...");

            NVAPI.Initialize();

            Log.Instance.Trace($"Initialized NVAPI");

            var settings = IoCContainer.Resolve<ApplicationSettings>();
            if (IsPStateSelectionActive(settings.Store.LockedPStateId))
            {
                await ApplyPStateAsync(settings.Store.LockedPStateId).ConfigureAwait(false);
            }

            await Task.Delay(delay, token).ConfigureAwait(false);

            while (true)
            {
                token.ThrowIfCancellationRequested();

                await _refreshGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    await DoRefreshAsync(token).ConfigureAwait(false);

                    using (await _stateLock.LockAsync(token).ConfigureAwait(false))
                    {
                        Refreshed?.Invoke(this, new GPUStatus(_state, _performanceState, _processes, _sleepBlockerReason));
                    }
                }
                finally
                {
                    _refreshGate.Release();
                }

                if (Interval > 0)
                {
                    await Task.Delay(Interval, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Exception occurred", ex);
            throw;
        }
    }

    private async Task DoRefreshAsync(CancellationToken token)
    {
        var hybridModeFeature = IoCContainer.Resolve<HybridModeFeature>();
        if (hybridModeFeature.ShouldKeepDGPUAsleep())
        {
            using (await _stateLock.LockAsync(token).ConfigureAwait(false))
            {
                SetPoweredOffState();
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

        var gpu = NVAPI.GetGPU();
        if (gpu is null)
        {
            using (await _stateLock.LockAsync(token).ConfigureAwait(false))
            {
                _state = GPUState.NvidiaGpuNotFound;
                _performanceState = null;
                _processes = [];
                _allProcesses = [];
                _gpuInstanceId = null;
                _sleepBlockerReason = null;
            }

            return;
        }

        var coprocInfo = NVAPI.GetCoprocInfo(gpu);
        if (coprocInfo != null && coprocInfo.PowerState is CoprocPowerState.Gc6 or CoprocPowerState.GcOff)
        {
            CurrentPerformanceState = null;
            using (await _stateLock.LockAsync(token).ConfigureAwait(false))
            {
                SetPoweredOffState();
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
            CurrentPerformanceState = null;
            using (await _stateLock.LockAsync(token).ConfigureAwait(false))
            {
                SetPoweredOffState();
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
                _state = GPUState.Unknown;
                _performanceState = null;
                _processes = [];
                _allProcesses = [];
                _gpuInstanceId = null;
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

        string? newSleepBlockerReason = null;
        if (newState == GPUState.Inactive)
        {
            var gc6Debug = NVAPI.GetGC6DebugInfo(gpu);
            if (gc6Debug.HasValue)
            {
                var reason = FormatBlockerReason(gc6Debug.Value);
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

    private void SetPoweredOffState()
    {
        _state = GPUState.PoweredOff;
        _performanceState = Resource.GPUController_PoweredOff;
        _processes = [];
        _allProcesses = [];
        _gpuInstanceId = null;
        _sleepBlockerReason = null;
    }

    private static string FormatBlockerReason(GC6DebugInfoV2 debugInfo)
    {
        if (!debugInfo.HasVbiosSupport)
        {
            return Resource.GPUController_GC6_NoVbiosSupport;
        }

        if (!debugInfo.HasSbiosSupport)
        {
            return Resource.GPUController_GC6_NoSbiosSupport;
        }

        var flags = debugInfo.BlockerReasons;
        if (flags == GC6BlockerReason.None)
        {
            return string.Empty;
        }

        var reasons = new List<string>();
        if (flags.HasFlag(GC6BlockerReason.AudioMonitor))
            reasons.Add(Resource.GPUController_GC6_Blocker_Audio);
        if (flags.HasFlag(GC6BlockerReason.RefMsHybrid))
            reasons.Add(Resource.GPUController_GC6_Blocker_HybridGraphics);
        if (flags.HasFlag(GC6BlockerReason.CpuVisibleSurface))
            reasons.Add(Resource.GPUController_GC6_Blocker_CpuSharedSurface);
        if (flags.HasFlag(GC6BlockerReason.OutstandingLock))
            reasons.Add(Resource.GPUController_GC6_Blocker_ResourceLock);
        if (flags.HasFlag(GC6BlockerReason.DdiAcquire) || flags.HasFlag(GC6BlockerReason.SrlessMonitor))
            reasons.Add(Resource.GPUController_GC6_Blocker_Display);
        if (flags.HasFlag(GC6BlockerReason.SoftwareDisabled))
            reasons.Add(Resource.GPUController_GC6_Blocker_SoftwareDisabled);
        if (flags.HasFlag(GC6BlockerReason.BusScan))
            reasons.Add(Resource.GPUController_GC6_Blocker_BusScan);
        if (flags.HasFlag(GC6BlockerReason.PowerEvent))
            reasons.Add(Resource.GPUController_GC6_Blocker_PowerEvent);
        if (flags.HasFlag(GC6BlockerReason.Acpi))
            reasons.Add(Resource.GPUController_GC6_Blocker_Acpi);
        if (flags.HasFlag(GC6BlockerReason.Device) || flags.HasFlag(GC6BlockerReason.RefResourceManager) || flags.HasFlag(GC6BlockerReason.Misc))
            reasons.Add(Resource.GPUController_GC6_Blocker_DriverHold);

        var reasonText = reasons.Count > 0
            ? string.Join(", ", reasons.Distinct())
            : $"0x{debugInfo.BlockerFlags:X}";

        return string.Format(Resource.GPUController_GC6_SleepBlocked, reasonText);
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
