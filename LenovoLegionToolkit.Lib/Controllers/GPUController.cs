using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Controllers.Sensors;
using LenovoLegionToolkit.Lib.Extensions;
using LenovoLegionToolkit.Lib.Features.Hybrid;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.Lib.System;
using LenovoLegionToolkit.Lib.System.Management;
using LenovoLegionToolkit.Lib.Utils;
using NeoSmart.AsyncLock;
using NvAPIWrapper.GPU;
using NvAPIWrapper.Native.Exceptions;
using NvAPIWrapper.Native.General;
using NvAPIWrapper.Native.GPU;
using NvAPIWrapper.Native.Interfaces.GPU;
using Windows.Win32.Foundation;
using Resource = LenovoLegionToolkit.Lib.Resources.Resource;

namespace LenovoLegionToolkit.Lib.Controllers;

public class GPUController
{
    private const float IdleEjectPowerLimitWatts = 10;
    private static readonly TimeSpan EjectPowerSampleMaxAge = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AutoWakeScanCooldown = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan TransientWakeRetention = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DefaultWakeScanDuration = TimeSpan.FromSeconds(8);
    private static readonly long UnattributedWakeWindowMs = 60_000;
    private const int UnattributedWakeThreshold = 2;
    private const int ConsecutiveInactiveScanThreshold = 3;

    private readonly AsyncLock _stateLock = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly SemaphoreSlim _pStateGate = new(1, 1);
    private readonly Queue<long> _unattributedWakeTicks = new();

    public int Interval { get; set; } = 5000;

    private CancellationTokenSource? _refreshCancellationTokenSource;

    private GPUState _state = GPUState.Unknown;
    private List<Process> _processes = [];
    private List<Process> _systemProcesses = [];
    private List<Process> _allProcesses = [];
    private List<GPUTransientWakeProcess> _transientWakeProcesses = [];
    private string? _gpuInstanceId;
    private string? _kernelGpuInstanceId;
    private string? _performanceState;
    private string? _sleepBlockerReason;
    private DateTime _lastAutoWakeScanUtc = DateTime.MinValue;
    private NvidiaGpuKernelPowerState _lastKernelPowerState = NvidiaGpuKernelPowerState.NotPresent;
    private int _consecutiveInactiveCount;
    private int _isWakeScanRunning;
    private bool _wasProtectedLastRefresh;
    private NvidiaPowerSample? _lastIdlePowerSample;

    private PerformanceStateId? _currentPerformanceState;

    private int _restartInProgress;

    public event EventHandler<GPUStatus>? Refreshed;
    internal bool IsRestarting => Volatile.Read(ref _restartInProgress) != 0;
    public bool IsStarted => Volatile.Read(ref _refreshCancellationTokenSource) is not null;

    public bool IsSupported()
    {
        if (NVAPI.IsInitialized)
        {
            return true;
        }

        var kernelState = Devices.GetNvidiaGpuKernelPowerState(_kernelGpuInstanceId, out var resolvedId);
        if (resolvedId is not null)
        {
            _kernelGpuInstanceId = resolvedId;
        }

        return kernelState != NvidiaGpuKernelPowerState.NotPresent;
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
                PruneExpiredTransientWakeProcessesLocked();
                return CreateStatusLocked();
            }
        }
        finally
        {
            _refreshGate.Release();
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

        var source = new CancellationTokenSource();
        var token = source.Token;
        if (Interlocked.CompareExchange(ref _refreshCancellationTokenSource, source, null) is not null)
        {
            source.Dispose();
            return Task.CompletedTask;
        }

        _ = Task.Run(() => RefreshLoopAsync(startupDelay, source, token));

        return Task.CompletedTask;
    }

    public async Task StopAsync(bool waitForFinish = false)
    {
        using var source = Interlocked.Exchange(ref _refreshCancellationTokenSource, null);
        if (source is null)
        {
            return;
        }

        await source.CancelAsync().ConfigureAwait(false);

        await _refreshGate.WaitAsync().ConfigureAwait(false);
        _refreshGate.Release();
    }

    public async Task RestartGPUAsync()
    {
        string? gpuInstanceId;

        using (await _stateLock.LockAsync().ConfigureAwait(false))
        {
            if (IoCContainer.Resolve<HybridModeFeature>().ShouldKeepDGPUAsleep() || _state is not GPUState.Active and not GPUState.Inactive)
            {
                return;
            }

            gpuInstanceId = _gpuInstanceId;
        }

        if (string.IsNullOrEmpty(gpuInstanceId) || Interlocked.CompareExchange(ref _restartInProgress, 1, 0) != 0)
            return;

        try
        {
            Log.Instance.Trace($"Restarting GPU... [gpuInstanceId={gpuInstanceId}]");
            await CMD.RunAsync("pnputil", $"/restart-device \"{gpuInstanceId}\"").ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _restartInProgress, 0);
        }
    }

    public async Task KillGPUProcessesAsync()
    {
        List<Process> processes;
        string? gpuInstanceId;

        using (await _stateLock.LockAsync().ConfigureAwait(false))
        {
            if (IoCContainer.Resolve<HybridModeFeature>().ShouldKeepDGPUAsleep() || _state is not GPUState.Active)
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

                process.Kill();
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == (int)WIN32_ERROR.ERROR_ACCESS_DENIED)
            {
                Log.Instance.Trace($"Access denied when stopping a process. [pid={process.Id}]");
            }
            catch (InvalidOperationException) { /* Ignored */ }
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
                        PruneExpiredTransientWakeProcessesLocked();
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
            if (Interlocked.CompareExchange(ref _refreshCancellationTokenSource, null, source) == source)
                source.Dispose();
        }
    }

    private async Task DoRefreshAsync(CancellationToken token)
    {
        var hybridModeFeature = IoCContainer.Resolve<HybridModeFeature>();
        if (hybridModeFeature.ShouldKeepDGPUAsleep())
        {
            _lastIdlePowerSample = null;
            var preSnapshot = Devices.GetNvidiaGpuPowerSnapshot(_kernelGpuInstanceId, out var preResolvedId, inspectSiblings: false);
            if (preResolvedId is not null)
            {
                _kernelGpuInstanceId = preResolvedId;
            }

            if (preSnapshot.GpuState is NvidiaGpuKernelPowerState.LowPower or NvidiaGpuKernelPowerState.NotPresent)
            {
                _wasProtectedLastRefresh = true;
                _lastKernelPowerState = preSnapshot.GpuState;
                using (await _stateLock.LockAsync(token).ConfigureAwait(false))
                {
                    if (preSnapshot.GpuState == NvidiaGpuKernelPowerState.NotPresent)
                    {
                        SetGpuStateWithoutProcesses(GPUState.NvidiaGpuNotFound);
                    }
                    else
                    {
                        SetPoweredOffState();
                    }
                }

                return;
            }

            if (preSnapshot.GpuState == NvidiaGpuKernelPowerState.Active
                && (_lastKernelPowerState == NvidiaGpuKernelPowerState.LowPower || Displays.HasActiveNvidiaDisplay() == true))
            {
                hybridModeFeature.CancelEnsureDgpuEjected();
            }
            else
            {
                _wasProtectedLastRefresh = true;

                _lastKernelPowerState = preSnapshot.GpuState;

                using (await _stateLock.LockAsync(token).ConfigureAwait(false))
                {
                    if (preSnapshot.GpuState == NvidiaGpuKernelPowerState.Unknown)
                        SetGpuStateWithoutProcesses(GPUState.Unknown);
                    else
                        SetGpuStateWithoutProcesses(GPUState.Inactive, Resource.GPUController_PoweredOn);
                }

                Log.Instance.Trace($"dGPU eject observation — skipping NVAPI refresh.");

                return;
            }
        }

        var wasProtected = _wasProtectedLastRefresh;
        _wasProtectedLastRefresh = false;

        string? cachedGpuInstanceId;
        GPUState oldState;
        using (await _stateLock.LockAsync(token).ConfigureAwait(false))
        {
            oldState = _state;
            cachedGpuInstanceId = _gpuInstanceId;
        }

        var previousInstanceId = _kernelGpuInstanceId ?? cachedGpuInstanceId;
        var snapshot = Devices.GetNvidiaGpuPowerSnapshot(previousInstanceId, out var resolvedKernelInstanceId, inspectSiblings: true);
        _kernelGpuInstanceId = snapshot.GpuState == NvidiaGpuKernelPowerState.Unknown ? previousInstanceId : resolvedKernelInstanceId;
        var previousKernelPowerState = _lastKernelPowerState;
        _lastKernelPowerState = snapshot.GpuState;

        if (snapshot.ProblemCode.HasValue)
        {
            _lastIdlePowerSample = null;
            using (await _stateLock.LockAsync(token).ConfigureAwait(false))
                SetGpuStateWithoutProcesses(GPUState.Unknown);
            return;
        }

        if (snapshot.GpuState == NvidiaGpuKernelPowerState.NotPresent)
        {
            _lastIdlePowerSample = null;
            _consecutiveInactiveCount = 0;
            _unattributedWakeTicks.Clear();
            using (await _stateLock.LockAsync(token).ConfigureAwait(false))
            {
                _transientWakeProcesses.Clear();
                SetGpuStateWithoutProcesses(GPUState.NvidiaGpuNotFound);
            }

            return;
        }

        if (snapshot.GpuState == NvidiaGpuKernelPowerState.LowPower)
        {
            _lastIdlePowerSample = null;
            _consecutiveInactiveCount = 0;

            string? siblingBlocker = null;
            if (snapshot.HasActiveSiblingDevice && await hybridModeFeature.ShouldDGPUBeEjectedAsync(token).ConfigureAwait(false))
            {
                var sb = new StringBuilder(Resource.GPUController_Coproc_SleepBlocked);
                var siblingNames = snapshot.ActiveSiblingNames?
                    .Split(", ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                AppendBlockerSection(sb, Resource.GPUController_Coproc_Blocker_Peripheral, siblingNames);

                var siblingWakeNames = await GetTransientWakeProcessNamesAsync(token).ConfigureAwait(false);
                if (siblingWakeNames.Count > 0)
                {
                    AppendBlockerSection(sb, Resource.GPUController_Coproc_Blocker_DriverQuery, siblingWakeNames);
                }

                siblingBlocker = sb.ToString();
            }

            using (await _stateLock.LockAsync(token).ConfigureAwait(false))
            {
                SetPoweredOffState(siblingBlocker);
            }

            if (oldState != GPUState.PoweredOff)
            {
                Log.Instance.Trace($"dGPU is in low power. [reason=kernelPowerState, powerState={snapshot.GpuState}, activeSiblings={snapshot.ActiveSiblingNames ?? "<none>"}]");
            }

            if (snapshot.IsD3)
                await hybridModeFeature.EnsureDGPUEjectedIfNeededAsync(token).ConfigureAwait(false);
            return;
        }

        if (hybridModeFeature.ShouldKeepDGPUAsleep())
            return;

        NVAPI.Initialize();

        var gpu = NVAPI.GetGPU();
        if (gpu is null)
        {
            _lastIdlePowerSample = null;
            using (await _stateLock.LockAsync(token).ConfigureAwait(false))
            {
                SetGpuStateWithoutProcesses(GPUState.Unknown,
                    snapshot.GpuState == NvidiaGpuKernelPowerState.Active ? Resource.GPUController_PoweredOn : null);
            }

            return;
        }

        var coprocInfo = NVAPI.GetCoprocInfo(gpu);
        if (coprocInfo != null && coprocInfo.PowerState is CoprocPowerState.Gc6 or CoprocPowerState.GcOff)
        {
            _lastIdlePowerSample = null;
            _consecutiveInactiveCount = 0;
            _lastKernelPowerState = NvidiaGpuKernelPowerState.LowPower;
            using (await _stateLock.LockAsync(token).ConfigureAwait(false))
            {
                SetPoweredOffState();
            }

            if (oldState != GPUState.PoweredOff)
            {
                Log.Instance.Trace($"dGPU is in low power. [reason=coprocPowerState, powerState={coprocInfo.PowerState}]");
            }

            return;
        }

        GPUState newState;
        List<Process> newProcesses;
        List<Process> newAllProcesses;
        string? newGpuInstanceId;
        PerformanceStateId? newPerformanceStateId = null;

        try
        {
            newPerformanceStateId = NVAPI.GetCurrentPerformanceState(gpu) ?? gpu.PerformanceStatesInfo?.CurrentPerformanceState?.StateId;
        }
        catch (NVIDIAApiException ex) when (ex.Status == Status.PortIdNotFound || ex.Status == Status.GpuNotPowered) { /* Ignore */ }
        catch (Exception ex)
        {
            Log.Instance.Trace($"GPU status exception.", ex);
        }

        var newPerformanceState = newPerformanceStateId is { } pState
            ? $"{Resource.GPUController_PoweredOn}, P{(uint)pState}"
            : Resource.GPUController_PoweredOn;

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
            _lastIdlePowerSample = null;
            Log.Instance.Trace($"NVAPI exception in GetActiveProcesses.", ex);
            NVAPI.IsInitialized = false;
            using (await _stateLock.LockAsync(token).ConfigureAwait(false))
            {
                SetGpuStateWithoutProcesses(GPUState.Unknown,
                    snapshot.GpuState == NvidiaGpuKernelPowerState.Active || newPerformanceStateId.HasValue ? newPerformanceState : null,
                    newPerformanceStateId);
            }

            return;
        }

        if (await hybridModeFeature.GetStateAsync().ConfigureAwait(false) == HybridModeState.Off)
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
        var blockerInfo = NVAPI.GetCoprocInfo(gpu) ?? coprocInfo;
        if (await TryPauseForEjectAsync(hybridModeFeature, snapshot.GpuState, resolvedKernelInstanceId, newGpuInstanceId, newState,
                newPerformanceStateId, blockerInfo, token).ConfigureAwait(false))
        {
            using (await _stateLock.LockAsync(token).ConfigureAwait(false))
            {
                SetGpuStateWithoutProcesses(GPUState.Inactive, Resource.GPUController_PoweredOn);
            }

            return;
        }

        if (blockerInfo is not null)
        {
            var reason = FormatBlockerReason(blockerInfo);
            if (!string.IsNullOrWhiteSpace(reason))
            {
                newSleepBlockerReason = reason;
            }
        }

        if (newState == GPUState.Inactive)
        {
            _consecutiveInactiveCount++;
        }
        else
        {
            _consecutiveInactiveCount = 0;
        }

        var isWakeFromPoweredOff = ((!wasProtected && oldState == GPUState.PoweredOff) || previousKernelPowerState == NvidiaGpuKernelPowerState.LowPower)
            && newState == GPUState.Inactive;
        var hasFrequentUnattributedWakes = RecordAndCheckUnattributedWake(isWakeFromPoweredOff);
        var hasEscapeQueryBlocker = blockerInfo is not null && ((CoprocBlockerReason)blockerInfo.NotEnterGCOFFReason).HasFlag(CoprocBlockerReason.EscapeRequestHold);
        var canExpectSleep = !string.IsNullOrEmpty(newSleepBlockerReason) && !string.Equals(newSleepBlockerReason, Resource.GPUController_Coproc_NoSleepSupport, StringComparison.Ordinal);
        var isPersistentlyInactive = newState == GPUState.Inactive
            && canExpectSleep
            && (_consecutiveInactiveCount >= ConsecutiveInactiveScanThreshold || hasEscapeQueryBlocker);

        if (newState == GPUState.Inactive)
        {
            if (hasFrequentUnattributedWakes || isPersistentlyInactive)
            {
                TriggerAutoWakeScanIfNeeded(token);
            }

            var wakeProcessNames = await GetTransientWakeProcessNamesAsync(token).ConfigureAwait(false);
            if (wakeProcessNames.Count > 0)
            {
                newSleepBlockerReason = AppendTransientWakeSummary(newSleepBlockerReason, wakeProcessNames);
            }
            else if (string.IsNullOrEmpty(newSleepBlockerReason) && hasFrequentUnattributedWakes)
            {
                var fallbackSb = new StringBuilder(Resource.GPUController_Coproc_SleepBlocked);
                AppendBlockerSection(fallbackSb, Resource.GPUController_Coproc_Blocker_DriverQuery);
                newSleepBlockerReason = fallbackSb.ToString();
                Log.Instance.Trace($"Detected repeated PoweredOff -> Inactive wakes within 1 minute without active NVAPI processes.");
            }
        }

        using (await _stateLock.LockAsync(token).ConfigureAwait(false))
        {
            _state = newState;
            _performanceState = newPerformanceState;
            _currentPerformanceState = newPerformanceStateId;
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

        if (hybridModeFeature.ShouldKeepDGPUAsleep()
            && (newState is GPUState.Active or GPUState.MonitorConnected
                || (newPerformanceStateId is { } perfState && !NVAPI.IsIdlePerformanceState(perfState))))
        {
            hybridModeFeature.CancelEnsureDgpuEjected();
        }
    }

    public IReadOnlyList<Process> ActiveProcesses => _processes;
    public IReadOnlyList<Process> AllActiveProcesses => _allProcesses;

    public async Task<IReadOnlyList<GPUTransientWakeProcess>> GetTransientWakeProcessesAsync()
    {
        using (await _stateLock.LockAsync().ConfigureAwait(false))
        {
            PruneExpiredTransientWakeProcessesLocked();
            return [.. _transientWakeProcesses];
        }
    }

    private async Task RunAutoWakeScanAsync(CancellationToken token)
    {
        if (Interlocked.CompareExchange(ref _isWakeScanRunning, 1, 0) != 0)
        {
            return;
        }

        try
        {
            Log.Instance.Trace($"Starting automatic ETW scan for transient GPU wake sources... [duration={DefaultWakeScanDuration.TotalSeconds:0.#}s]");

            var detected = await GPUWakeTracer.DetectWakeProcessesAsync(DefaultWakeScanDuration, token).ConfigureAwait(false);

            if (token.IsCancellationRequested)
            {
                return;
            }

            GPUStatus snapshotStatus;
            using (await _stateLock.LockAsync(token).ConfigureAwait(false))
            {
                MergeTransientWakeProcessesLocked(detected);
                PruneExpiredTransientWakeProcessesLocked();

                if (_transientWakeProcesses.Count > 0
                    && (_state == GPUState.Inactive || (_state == GPUState.PoweredOff && !string.IsNullOrEmpty(_sleepBlockerReason))))
                {
                    var names = GetTransientWakeProcessNamesLocked();
                    if (names.Count > 0)
                    {
                        _sleepBlockerReason = AppendTransientWakeSummary(_sleepBlockerReason, names);
                    }
                }

                snapshotStatus = CreateStatusLocked();
            }

            if (detected.Count > 0)
            {
                var logNames = string.Join(", ", detected.Select(p => $"{p.ProcessName}(pid={p.ProcessId}, wakes={p.WakeCount})"));
                Log.Instance.Trace($"ETW wake scan detected transient dGPU wake/query source(s): {logNames}");
            }
            else
            {
                Log.Instance.Trace($"ETW wake scan completed with no user-mode dGPU wake or query event detected.");
            }

            Refreshed?.Invoke(this, snapshotStatus);
        }
        catch (OperationCanceledException) { /* Ignore */ }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Automatic ETW wake scan failed.", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _isWakeScanRunning, 0);
        }
    }

    private void TriggerAutoWakeScanIfNeeded(CancellationToken fallbackToken)
    {
        if (Volatile.Read(ref _isWakeScanRunning) != 0)
        {
            return;
        }

        if (DateTime.UtcNow - _lastAutoWakeScanUtc < AutoWakeScanCooldown)
        {
            return;
        }

        _lastAutoWakeScanUtc = DateTime.UtcNow;
        var scanToken = _refreshCancellationTokenSource?.Token ?? fallbackToken;
        _ = Task.Run(() => RunAutoWakeScanAsync(scanToken), CancellationToken.None);
    }

    private async Task<List<string>> GetTransientWakeProcessNamesAsync(CancellationToken token)
    {
        using (await _stateLock.LockAsync(token).ConfigureAwait(false))
        {
            PruneExpiredTransientWakeProcessesLocked();
            return GetTransientWakeProcessNamesLocked();
        }
    }

    private static string AppendTransientWakeSummary(string? existingReason, IReadOnlyList<string> processNames)
    {
        var sectionSb = new StringBuilder();
        AppendBlockerSection(sectionSb, Resource.GPUController_Coproc_Blocker_DriverQuery, processNames);
        var section = sectionSb.ToString().TrimStart('\r', '\n');

        if (string.IsNullOrEmpty(existingReason))
        {
            return $"{Resource.GPUController_Coproc_SleepBlocked}{Environment.NewLine}{section}";
        }

        var genericLine = $"- {Resource.GPUController_Coproc_Blocker_DriverQuery}";
        var lines = existingReason.Split(["\r\n", "\n"], StringSplitOptions.None);
        var rebuilt = new List<string>(lines.Length + 1);
        var skippingDriverQuerySubItems = false;

        foreach (var line in lines)
        {
            if (skippingDriverQuerySubItems)
            {
                if (line.StartsWith("  - ", StringComparison.Ordinal))
                {
                    continue;
                }

                skippingDriverQuerySubItems = false;
            }

            if (string.Equals(line, genericLine, StringComparison.Ordinal))
            {
                skippingDriverQuerySubItems = true;
                continue;
            }

            rebuilt.Add(line);
        }

        rebuilt.Add(section);
        return string.Join(Environment.NewLine, rebuilt);
    }

    private static void AppendBlockerSection(StringBuilder sb, string title, IEnumerable<string>? subItems = null)
    {
        sb.AppendLine().Append("- ").Append(title);
        if (subItems is null)
        {
            return;
        }

        foreach (var item in subItems)
        {
            if (string.IsNullOrWhiteSpace(item))
            {
                continue;
            }

            sb.AppendLine().Append("  - ").Append(item);
        }
    }

    private List<string> GetTransientWakeProcessNamesLocked() =>
        _transientWakeProcesses
            .Select(p => p.ProcessName)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private void MergeTransientWakeProcessesLocked(IReadOnlyList<GPUTransientWakeProcess> detected)
    {
        if (detected.Count == 0)
        {
            return;
        }

        var byPid = _transientWakeProcesses.ToDictionary(p => p.ProcessId);
        foreach (var item in detected)
        {
            if (byPid.TryGetValue(item.ProcessId, out var existing))
            {
                byPid[item.ProcessId] = item with { WakeCount = Math.Max(existing.WakeCount, item.WakeCount) };
            }
            else
            {
                byPid[item.ProcessId] = item;
            }
        }

        _transientWakeProcesses = byPid.Values
            .OrderByDescending(p => p.WakeCount)
            .ThenByDescending(p => p.LastSeenUtc)
            .ToList();
    }

    private void PruneExpiredTransientWakeProcessesLocked()
    {
        if (_transientWakeProcesses.Count == 0)
        {
            return;
        }

        var cutoff = DateTime.UtcNow - TransientWakeRetention;
        _transientWakeProcesses.RemoveAll(p => p.LastSeenUtc < cutoff || !IsProcessAlive(p.ProcessId));
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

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

        if (IoCContainer.Resolve<HybridModeFeature>().ShouldKeepDGPUAsleep())
            return [];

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

    private bool RecordAndCheckUnattributedWake(bool isNewWakeWithoutProcesses)
    {
        var now = Environment.TickCount64;
        while (_unattributedWakeTicks.Count > 0 && now - _unattributedWakeTicks.Peek() > UnattributedWakeWindowMs)
        {
            _unattributedWakeTicks.Dequeue();
        }

        if (isNewWakeWithoutProcesses)
        {
            _unattributedWakeTicks.Enqueue(now);
        }

        return _unattributedWakeTicks.Count >= UnattributedWakeThreshold;
    }

    private GPUStatus CreateStatusLocked() => new(_state, _performanceState, _processes, _sleepBlockerReason,
        _systemProcesses, [.. _transientWakeProcesses], _currentPerformanceState);

    private void SetPoweredOffState(string? sleepBlockerReason = null)
    {
        SetGpuStateWithoutProcesses(GPUState.PoweredOff, Resource.GPUController_PoweredOff);
        _sleepBlockerReason = sleepBlockerReason;
    }

    private void SetGpuStateWithoutProcesses(GPUState state, string? performanceState = null, PerformanceStateId? performanceStateId = null)
    {
        _state = state;
        _performanceState = performanceState;
        _currentPerformanceState = performanceStateId;
        _processes = [];
        _systemProcesses = [];
        _allProcesses = [];
        _gpuInstanceId = null;
        _sleepBlockerReason = null;
    }

    private async Task<bool> TryPauseForEjectAsync(HybridModeFeature hybridModeFeature, NvidiaGpuKernelPowerState kernelState,
        string? instanceId, string? monitoredGpuId, GPUState state, PerformanceStateId? performanceState, ICoprocInfo? coprocInfo,
        CancellationToken token)
    {
        if (kernelState != NvidiaGpuKernelPowerState.Active || instanceId is null
            || !string.Equals(instanceId, monitoredGpuId, StringComparison.OrdinalIgnoreCase)
            || state != GPUState.Inactive || !NVAPI.IsIdlePerformanceState(performanceState) || NVAPI.HasActiveSleepBlocker(coprocInfo))
        {
            _lastIdlePowerSample = null;
            return false;
        }

        var sample = IoCContainer.Resolve<SensorsGroupController>().LatestNvidiaPowerSample;
        var hasLowPowerSamples = false;
        if (sample is not null && string.Equals(sample.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase)
            && Environment.TickCount64 - sample.Tick <= EjectPowerSampleMaxAge.TotalMilliseconds)
        {
            if (sample.Watts >= IdleEjectPowerLimitWatts)
            {
                _lastIdlePowerSample = null;
                return false;
            }

            var previous = _lastIdlePowerSample;
            _lastIdlePowerSample = sample;
            if (previous is null || previous.HardwareVersion != sample.HardwareVersion || previous.Tick >= sample.Tick
                || !string.Equals(previous.InstanceId, sample.InstanceId, StringComparison.OrdinalIgnoreCase)
                || sample.Tick - previous.Tick > Math.Max(Interval * 2L, (long)EjectPowerSampleMaxAge.TotalMilliseconds))
            {
                return false;
            }

            hasLowPowerSamples = true;
        }
        else
        {
            _lastIdlePowerSample = null;
        }

        if (!await hybridModeFeature.TryWaitForDgpuSleepAsync(instanceId, hasLowPowerSamples, token).ConfigureAwait(false))
            return false;

        _lastIdlePowerSample = null;
        Log.Instance.Trace($"dGPU polling paused while waiting for D3. [hasLowPowerSamples={hasLowPowerSamples}, pState={performanceState}]");
        return true;
    }

    private static string? GetBlockerReasonText(CoprocBlockerReason flag) => flag switch
    {
        CoprocBlockerReason.ActiveWorkloadOrRemoveLock => Resource.GPUController_Coproc_Blocker_Workload,
        CoprocBlockerReason.Bit2 => Resource.GPUController_Coproc_Blocker_WakeLock,
        CoprocBlockerReason.GcOffCooldownLock => Resource.GPUController_Coproc_Blocker_WakeCooldown,
        CoprocBlockerReason.PeripheralSubStateLock => Resource.GPUController_Coproc_Blocker_Peripheral,
        CoprocBlockerReason.ActiveObjectListHold => Resource.GPUController_Coproc_Blocker_ActiveResources,
        CoprocBlockerReason.IdleHysteresisTimer => Resource.GPUController_Coproc_Blocker_IdleTimer,
        CoprocBlockerReason.PowerTransitionSync => Resource.GPUController_Coproc_Blocker_PowerTransition,
        CoprocBlockerReason.PerfBoostLock => Resource.GPUController_Coproc_Blocker_PerfBoost,
        CoprocBlockerReason.DeviceRelationsRefresh or CoprocBlockerReason.ControlFlagsRelationHold => Resource.GPUController_Coproc_Blocker_DeviceCheck,
        CoprocBlockerReason.RmPrerequisiteNotReady or CoprocBlockerReason.RmPrerequisiteHold => Resource.GPUController_Coproc_Blocker_DriverNotReady,
        CoprocBlockerReason.EscapeRequestHold => Resource.GPUController_Coproc_Blocker_DriverQuery,
        CoprocBlockerReason.ControlFlagsRuntimeHold or CoprocBlockerReason.KernelMutexHold => Resource.GPUController_Coproc_Blocker_DriverBusy,
        CoprocBlockerReason.PolicyOverrideHold => Resource.GPUController_Coproc_Blocker_PowerPolicy,
        CoprocBlockerReason.AdapterEngineActivity => Resource.GPUController_Coproc_Blocker_EngineActive,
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

        var useGcOff = coprocInfo.NotEnterGCOFFReason != 0;
        var rawReason = useGcOff ? coprocInfo.NotEnterGCOFFReason : coprocInfo.NotEnterGC6Reason;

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

                var text = GetBlockerReasonText((CoprocBlockerReason)bitMask);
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
                items.Add(string.Format(Resource.GPUController_Coproc_Blocker_Other, $"0x{unknownMask:X}"));
            }
        }
        else
        {
            if (coprocInfo.IsPipelineActive)
            {
                items.Add(Resource.GPUController_Coproc_Blocker_PipelineActive);
            }
            else if (coprocInfo.GcoffRefCount > 0 || coprocInfo.ActiveObjectCount > 0)
            {
                items.Add(Resource.GPUController_Coproc_Blocker_ActiveResources);
            }
        }

        if (items.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(Resource.GPUController_Coproc_SleepBlocked);
        foreach (var item in items.Distinct())
        {
            AppendBlockerSection(sb, item);
        }

        return sb.ToString();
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
