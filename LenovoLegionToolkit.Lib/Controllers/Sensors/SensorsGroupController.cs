// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// If a copy of the MPL was not distributed with this file, You can obtain one at http://mozilla.org/MPL/2.0/.
// Copyright (C) RAMSPDToolkit and Contributors.
// Partial Copyright (C) Michael Möller <mmoeller@openhardwaremonitor.org> and Contributors.
// All Rights Reserved.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Controllers.Sensors.Providers;
using LenovoLegionToolkit.Lib.Features.Hybrid;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.Lib.System;
using LenovoLegionToolkit.Lib.Utils;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.Hardware.Gpu;

namespace LenovoLegionToolkit.Lib.Controllers.Sensors;

public class SensorsGroupController : IDisposable
{
    #region Constants

    private const string UNKNOWN_NAME = "UNKNOWN";

    private const string REGEX_STRIP_AMD = @"\s+(?:with|w/)\s+(?:Radeon|Vega)\b.*$";
    private const string REGEX_STRIP_INTEL = @"\s*\d+(?:th|st|nd|rd)?\s+Gen\b";
    private const string REGEX_STRIP_NVIDIA = @"(?i)\b(?:Nvidia\s+)?(GeForce\s+(?:RTX|GTX)\s+\d{3,4}(?:\s+(Ti|SUPER|Ti\s+SUPER|M))?)\b(?:\s+Laptop\s+GPU)?(?!\S)";
    private const string REGEX_CLEAN_SPACES = @"\s+";

    #endregion

    private bool _initialized;
    public LibreHardwareMonitorInitialState InitialState { get; private set; }
    public bool IsHybrid => _cpuProvider.IsHybrid;

    private readonly SemaphoreSlim _initSemaphore = new(1, 1);
    private readonly List<IHardware> _hardware = [];

    private Computer? _computer;

    private readonly HardwareSensorSettings _settings;
    private readonly CpuSensorProvider _cpuProvider;
    private readonly GpuSensorProvider _gpuProvider;
    private readonly MemorySensorProvider _memoryProvider;
    private readonly StorageSensorProvider _storageProvider;
    private readonly List<ISensorProvider> _allProviders = [];

    private volatile bool _isResetting;
    private bool _dgpuHardwareSkipped;
    private long _nvidiaHardwareVersion;
    private long _discoveredNvidiaHardwareVersion;
    private string? _nvidiaGpuInstanceId;
    private volatile NvidiaPowerSample? _nvidiaPowerSample;
    internal NvidiaPowerSample? LatestNvidiaPowerSample =>
        _nvidiaPowerSample is { } sample && sample.HardwareVersion == Volatile.Read(ref _nvidiaHardwareVersion) ? sample : null;

    public float GetCpuFrequency(HardwareSensorSnapshot snapshot)
    {
        var showAverageFrequency = _settings.Store.ShowCpuAverageFrequency;
        if (IsHybrid)
        {
            return snapshot[showAverageFrequency ? SensorItem.CpuPAverageFrequency : SensorItem.CpuPMaxFrequency];
        }

        return snapshot[showAverageFrequency ? SensorItem.CpuAverageFrequency : SensorItem.CpuMaxFrequency];
    }

    public int AvailableVoltageCoreCount => _cpuProvider.AvailableCoreCount;

    private volatile bool _isDgpuConnected = true;
    public bool IsDgpuConnected
    {
        get => _isDgpuConnected;
        set
        {
            if (_isDgpuConnected == value)
            {
                return;
            }

            _isDgpuConnected = value;
            Interlocked.Increment(ref _nvidiaHardwareVersion);
        }
    }

    private volatile string _cachedCpuName = UNKNOWN_NAME;
    private (IHardware? Hardware, string? Name) _cachedGpuName;

    private readonly Lock _hardwareLock = new();
    public HardwareSensorSnapshot Snapshot { get; private set; } = new();
    private volatile bool _hardwareInitialized;

    private long _lastUpdateTick;
    private const int MIN_UPDATE_INTERVAL_MS = 100;

    private readonly Dictionary<object, SensorSubscription> _subscribers = [];
    private CancellationTokenSource? _producerCts;
    private Task? _producerTask;
    public event Action<HardwareSensorSnapshot>? SensorsUpdated;

    private readonly HybridModeFeature _hybridModeFeature = IoCContainer.Resolve<HybridModeFeature>();

    private readonly struct SensorSubscription(TimeSpan interval, HardwareUpdateScope scope)
    {
        public TimeSpan Interval { get; } = interval;
        public HardwareUpdateScope Scope { get; } = scope;
    }

    private static readonly IDisposable NoOpDisposable = new LambdaDisposable(() => { });

    private string? GetActiveNvidiaGpuInstanceId(IHardware hardware, bool isOnlyNvidiaGpu)
    {
        if (_hybridModeFeature.ShouldKeepDGPUAsleep())
            return null;

        if (hardware is GenericGpu { DeviceId: { Length: > 0 } instanceId })
        {
            var state = Devices.GetNvidiaGpuKernelPowerState(instanceId, out var resolvedId);
            return state == NvidiaGpuKernelPowerState.Active && string.Equals(instanceId, resolvedId, StringComparison.OrdinalIgnoreCase)
                ? resolvedId
                : null;
        }

        if (!isOnlyNvidiaGpu)
        {
            return null;
        }

        var fallbackState = Devices.GetNvidiaGpuKernelPowerState(_nvidiaGpuInstanceId, out _nvidiaGpuInstanceId);
        return fallbackState == NvidiaGpuKernelPowerState.Active ? _nvidiaGpuInstanceId : null;
    }

    public SensorsGroupController(HardwareSensorSettings settings)
    {
        _settings = settings;
        _cpuProvider = IoCContainer.Resolve<CpuSensorProvider>();
        _gpuProvider = IoCContainer.Resolve<GpuSensorProvider>();
        _memoryProvider = IoCContainer.Resolve<MemorySensorProvider>();
        _storageProvider = IoCContainer.Resolve<StorageSensorProvider>();

        _allProviders.Add(_cpuProvider);
        _allProviders.Add(_gpuProvider);
        _allProviders.Add(_memoryProvider);
        _allProviders.Add(_storageProvider);

        _cpuProvider.SensorResetNeeded += OnSensorResetNeeded;
    }

    private void OnSensorResetNeeded()
    {
        Task.Run(ResetSensors);
    }

    #region Subscription

    public IDisposable Subscribe(TimeSpan interval, IEnumerable<SensorItem> items)
    {
        if (items is null)
            return NoOpDisposable;
        var scope = ComputeScopeFromSensorItems(items);
        if (scope == HardwareUpdateScope.None)
            return NoOpDisposable;
        return Subscribe(interval, scope);
    }

    public IDisposable Subscribe(TimeSpan interval, IEnumerable<OsdItem> items)
    {
        if (items is null)
            return NoOpDisposable;
        var scope = ComputeScopeFromOsdItems(items);
        if (scope == HardwareUpdateScope.None)
            return NoOpDisposable;
        return Subscribe(interval, scope);
    }

    public IDisposable Subscribe(TimeSpan interval, HardwareUpdateScope scope)
    {
        var key = new object();
        Start(key, interval, scope);
        return new LambdaDisposable(() => Stop(key));
    }

    private HardwareUpdateScope ComputeScopeFromSensorItems(IEnumerable<SensorItem> items)
    {
        var set = items as HashSet<SensorItem> ?? new HashSet<SensorItem>(items);
        return _allProviders
            .Where(p => (p.IsAvailable || p == _gpuProvider) && set.Overlaps(p.ProvidedSensorItems))
            .Select(p => p.Scope)
            .Aggregate(HardwareUpdateScope.None, (a, b) => a | b);
    }

    private HardwareUpdateScope ComputeScopeFromOsdItems(IEnumerable<OsdItem> items)
    {
        var set = items as HashSet<OsdItem> ?? new HashSet<OsdItem>(items);
        return _allProviders
            .Where(p => (p.IsAvailable || p == _gpuProvider) && set.Overlaps(p.ProvidedOsdItems))
            .Select(p => p.Scope)
            .Aggregate(HardwareUpdateScope.None, (a, b) => a | b);
    }

    #endregion

    #region Initialization

    public async Task<LibreHardwareMonitorInitialState> IsSupportedAsync()
    {
        LibreHardwareMonitorInitialState result = await InitializeAsync().ConfigureAwait(false);
        try
        {
            bool haveHardware;
            lock (_hardwareLock) { haveHardware = _hardware.Count != 0; }
            if (haveHardware && result is LibreHardwareMonitorInitialState.Initialized or LibreHardwareMonitorInitialState.Success) return result;
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Sensor group check failed: {ex}");
            return result;
        }

        return LibreHardwareMonitorInitialState.Fail;
    }

    private void PopulateHardware()
    {
        if (_computer is null)
        {
            return;
        }

        var hardware = _computer.Hardware;
        var visitor = new UpdateVisitor();
        var isOnlyNvidiaGpu = hardware.Count(h => h.HardwareType == HardwareType.GpuNvidia) == 1;
        _dgpuHardwareSkipped = false;
        foreach (var h in hardware)
        {
            if (h.HardwareType == HardwareType.GpuNvidia && GetActiveNvidiaGpuInstanceId(h, isOnlyNvidiaGpu) is null)
            {
                _dgpuHardwareSkipped = true;
                continue;
            }

            h.Accept(visitor);
        }

        foreach (var h in hardware)
        {
            try
            {
                if (h.HardwareType != HardwareType.GpuNvidia)
                {
                    h.Update();
                }

                _hardware.Add(h);
            }
            catch { /* Ignore */ }
        }
    }

    private void GetHardware()
    {
        lock (_hardwareLock)
        {
            if (_hardwareInitialized)
            {
                return;
            }

            if (PawnIOHelper.GetPawnIOState() != PawnIOState.Installed)
            {
                return;
            }

            try
            {
                _computer = new Computer
                {
                    ShouldPauseNvidiaPolling = _hybridModeFeature.ShouldKeepDGPUAsleep,
                    IsCpuEnabled = true,
                    IsGpuEnabled = true,
                    IsMemoryEnabled = true,
                    IsMotherboardEnabled = false,
                    IsControllerEnabled = false,
                    IsNetworkEnabled = false,
                    IsStorageEnabled = true
                };

                _computer.HardwareAdded += OnHardwareChanged;
                _computer.HardwareRemoved += OnHardwareChanged;
                _computer.Open();
                PopulateHardware();
                DiscoverHardware();
            }
            catch (Exception ex)
            {
                Log.Instance.Trace($"GetHardware failed: {ex}");
                _computer?.Close();
                _computer = null;
                _hardware.Clear();
                throw;
            }
            finally { _hardwareInitialized = true; }
        }
    }

    private void OnHardwareChanged(IHardware hardware)
    {
        if (hardware.HardwareType == HardwareType.GpuNvidia)
            Interlocked.Increment(ref _nvidiaHardwareVersion);
    }

    private bool RefreshNvidiaHardware(Computer computer, long hardwareVersion)
    {
        if (hardwareVersion == _discoveredNvidiaHardwareVersion)
            return false;

        _nvidiaGpuInstanceId = null;
        var nvidiaHardware = computer.Hardware.Where(h => h.HardwareType == HardwareType.GpuNvidia).ToArray();
        _hardware.RemoveAll(h => h.HardwareType == HardwareType.GpuNvidia);
        _hardware.AddRange(nvidiaHardware);
        _discoveredNvidiaHardwareVersion = hardwareVersion;
        return true;
    }

    private void DiscoverHardware()
    {
        var cpu = _hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
        _cachedCpuName = cpu is not null ? StripName(cpu.Name) : UNKNOWN_NAME;
        _cachedGpuName = default;

        foreach (var provider in _allProviders)
        {
            provider.Discover(_hardware);
        }

        LogGpuFallback();
    }

    private async Task<LibreHardwareMonitorInitialState> InitializeAsync()
    {
        if (_initialized) { InitialState = LibreHardwareMonitorInitialState.Initialized; return InitialState; }
        await _initSemaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_initialized) { InitialState = LibreHardwareMonitorInitialState.Initialized; return InitialState; }
            await Task.Run(GetHardware).ConfigureAwait(false);
            _initialized = true;
            InitialState = _hardware.Count == 0 ? LibreHardwareMonitorInitialState.Fail : LibreHardwareMonitorInitialState.Success;
            return InitialState;
        }
        catch (DllNotFoundException) { HandleInitException("DLL Not Found"); InitialState = LibreHardwareMonitorInitialState.PawnIONotInstalled; return InitialState; }
        catch (Exception ex) { HandleInitException(ex.Message); throw; }
        finally { _initSemaphore.Release(); }
    }

    private void HandleInitException(string reason)
    {
        var settings = IoCContainer.Resolve<ApplicationSettings>();
        settings.Store.EnableHardwareSensors = false;
        settings.SynchronizeStore();
        InitialState = LibreHardwareMonitorInitialState.Fail;
    }

    #endregion

    #region Name Getters

    public Task<string> GetCpuNameAsync() => Task.FromResult(
        _isResetting || !IsLibreHardwareMonitorInitialized() || !_cpuProvider.IsAvailable ? UNKNOWN_NAME : _cachedCpuName);

    private string? GetGpuName(IHardware? gpu)
    {
        if (gpu is null)
            return null;

        if (ReferenceEquals(gpu, _cachedGpuName.Hardware))
            return _cachedGpuName.Name;

        var name = StripName(gpu.Name);
        if (!string.IsNullOrEmpty(name) && name != UNKNOWN_NAME)
        {
            _cachedGpuName = (gpu, name);
        }

        return name;
    }

    #endregion

    #region GPU Selection

    private readonly record struct GpuSelection(IHardware? Hardware, bool IsIgpu, bool IsFallback);

    private GpuSelection ResolveGpuSelection(bool preferIgpu)
    {
        var iGpu = _gpuProvider.IgpuHardware;
        var dGpu = _gpuProvider.DgpuHardware;
        var dGpuAvailable = dGpu is not null && _isDgpuConnected;

        if (preferIgpu)
        {
            return iGpu is not null
                ? new GpuSelection(iGpu, IsIgpu: true, IsFallback: false)
                : new GpuSelection(dGpuAvailable ? dGpu : null, IsIgpu: false, IsFallback: true);
        }

        return dGpuAvailable
            ? new GpuSelection(dGpu, IsIgpu: false, IsFallback: false)
            : new GpuSelection(iGpu, IsIgpu: true, IsFallback: true);
    }

    private void LogGpuFallback()
    {
        var preferIgpu = _settings.Store.SelectedGpuIsIgpu;
        var selection = ResolveGpuSelection(preferIgpu);
        if (!selection.IsFallback)
        {
            return;
        }

        Log.Instance.Trace($"Selected GPU is unavailable — falling back. [selected={(preferIgpu ? "iGPU" : "dGPU")}, used={(selection.IsIgpu ? "iGPU" : "dGPU")}, hardware={selection.Hardware?.Name ?? "<null>"}]");
    }

    #endregion

    #region Update

    private Task? _activeUpdateTask;
    private readonly Lock _updateTaskLock = new();

    public async Task UpdateAsync(bool force = false, HardwareUpdateScope scope = HardwareUpdateScope.All)
    {
        if (_isResetting || !IsLibreHardwareMonitorInitialized()) return;

        var now = Environment.TickCount64;
        if (!force && now - _lastUpdateTick < MIN_UPDATE_INTERVAL_MS) return;

        Task? updateTask;
        lock (_updateTaskLock)
        {
            if (_activeUpdateTask == null)
            {
                _activeUpdateTask = Task.Run(() => PerformUpdateInternal(scope));
            }
            updateTask = _activeUpdateTask;
        }

        if (updateTask != null)
            await updateTask.ConfigureAwait(false);
    }

    private void PerformUpdateInternal(HardwareUpdateScope scope)
    {
        try
        {
            var now = Environment.TickCount64;
            _lastUpdateTick = now;

            if (scope == HardwareUpdateScope.None)
                return;

            lock (_hardwareLock)
            {
                if (_isResetting || _computer == null || !_hardwareInitialized) return;
                try
                {
                    var includesGpu = Includes(scope, HardwareUpdateScope.Gpu);
                    var hardwareVersion = Volatile.Read(ref _nvidiaHardwareVersion);
                    var nvidiaHardwareChanged = includesGpu && RefreshNvidiaHardware(_computer, hardwareVersion);
                    var isOnlyNvidiaGpu = includesGpu && _hardware.Count(h => h.HardwareType == HardwareType.GpuNvidia) == 1;
                    Dictionary<IHardware, string>? updatedNvidiaGpus = null;
                    foreach (var h in _hardware)
                    {
                        if (!ShouldUpdateHardware(h, scope))
                            continue;

                        try
                        {
                            string? instanceId = null;
                            if (h.HardwareType == HardwareType.GpuNvidia)
                            {
                                instanceId = GetActiveNvidiaGpuInstanceId(h, isOnlyNvidiaGpu);
                                if (instanceId is null)
                                    continue;
                            }

                            h.Update();
                            if (instanceId is not null && !_hybridModeFeature.ShouldKeepDGPUAsleep())
                            {
                                updatedNvidiaGpus ??= new(ReferenceEqualityComparer.Instance);
                                updatedNvidiaGpus.Add(h, instanceId);
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.Instance.Trace($"Failed to update hardware {h.Name}: {ex.Message}. It will be retried on the next update.", ex);
                        }
                    }

                    if (nvidiaHardwareChanged || (_dgpuHardwareSkipped && _gpuProvider.DgpuHardware is { } dgpu
                            && updatedNvidiaGpus?.ContainsKey(dgpu) == true))
                    {
                        DiscoverHardware();
                        _dgpuHardwareSkipped = _gpuProvider.DgpuHardware is { HardwareType: HardwareType.GpuNvidia } discoveredGpu
                            && updatedNvidiaGpus?.ContainsKey(discoveredGpu) != true;
                    }

                    var settings = _settings.Store;
                    if (_cpuProvider.IsAvailable && Includes(scope, HardwareUpdateScope.Cpu))
                    {
                        _cpuProvider.Read(settings);
                    }

                    string? gpuName = null;
                    IReadOnlyDictionary<SensorItem, float> gpuValues = new Dictionary<SensorItem, float>();

                    if (includesGpu)
                    {
                        NvidiaPowerSample? nvidiaPowerSample = null;
                        if (_isDgpuConnected && _gpuProvider.DgpuHardware is { } gpu && updatedNvidiaGpus?.TryGetValue(gpu, out var instanceId) == true)
                        {
                            var watts = gpu.Sensors.FirstOrDefault(s => s.SensorType == SensorType.Power && s.Name == "GPU Package")?.Value;
                            if (watts is { } power && float.IsFinite(power) && power >= 0)
                            {
                                nvidiaPowerSample = new(instanceId, Environment.TickCount64, power, hardwareVersion);
                            }
                        }

                        _nvidiaPowerSample = nvidiaPowerSample;
                        var selection = ResolveGpuSelection(settings.SelectedGpuIsIgpu);
                        gpuName = GetGpuName(selection.Hardware);

                        if (selection.Hardware is null)
                        {
                            gpuValues = GpuSensorProvider.ReadInactive();
                        }
                        else if (selection.IsIgpu)
                        {
                            gpuValues = _gpuProvider.ReadIgpu();
                        }
                        else if (selection.Hardware.HardwareType == HardwareType.GpuNvidia
                            && updatedNvidiaGpus?.ContainsKey(selection.Hardware) != true)
                        {
                            gpuValues = GpuSensorProvider.ReadInactive();
                        }
                        else
                        {
                            gpuValues = _gpuProvider.ReadDgpu();
                        }
                    }

                    if (_memoryProvider.IsAvailable && Includes(scope, HardwareUpdateScope.Memory))
                        _memoryProvider.Read();

                    if (Includes(scope, HardwareUpdateScope.Storage))
                        _storageProvider.Read();

                    var snap = new HardwareSensorSnapshot { GpuName = gpuName };
                    snap = snap.WithValues(_cpuProvider.Values);
                    snap = snap.WithValues(gpuValues);
                    snap = snap.WithValues(_memoryProvider.Values);
                    snap = snap.WithValues(_storageProvider.Values);
                    Snapshot = snap;
                }
                catch (Exception ex)
                {
                    Log.Instance.Trace($"Sensor update failed.", ex);
                    if (ex is IndexOutOfRangeException) Task.Run(ResetSensors);
                    return;
                }
            }
            SensorsUpdated?.Invoke(Snapshot);
        }
        finally
        {
            lock (_updateTaskLock)
            {
                _activeUpdateTask = null;
            }
        }
    }

    private void ResetSensors()
    {
        _isResetting = true;
        try
        {
            lock (_hardwareLock)
            {
                Interlocked.Increment(ref _nvidiaHardwareVersion);
                _computer?.Close(); _hardware.Clear();
                _computer?.Open();
                if (_computer == null)
                {
                    return;
                }

                PopulateHardware();
                DiscoverHardware();
            }
        }
        finally { _isResetting = false; }
    }

    #endregion

    #region Name Helpers

    private static string StripName(string name)
    {
        if (string.IsNullOrEmpty(name)) return UNKNOWN_NAME;
        var cleaned = name.Trim();
        if (cleaned.Contains("AMD", StringComparison.OrdinalIgnoreCase)) cleaned = Regex.Replace(cleaned, REGEX_STRIP_AMD, "", RegexOptions.IgnoreCase);
        else if (cleaned.Contains("Intel", StringComparison.OrdinalIgnoreCase)) cleaned = Regex.Replace(cleaned, REGEX_STRIP_INTEL, "", RegexOptions.IgnoreCase);
        else if (cleaned.Contains("Nvidia", StringComparison.OrdinalIgnoreCase) || cleaned.Contains("GeForce", StringComparison.OrdinalIgnoreCase))
        {
            var m = Regex.Match(cleaned, REGEX_STRIP_NVIDIA);
            if (m.Success) cleaned = m.Groups[1].Value;
        }
        return Regex.Replace(cleaned, REGEX_CLEAN_SPACES, " ").Trim();
    }

    #endregion

    #region Helpers

    public bool IsLibreHardwareMonitorInitialized() => InitialState is LibreHardwareMonitorInitialState.Initialized or LibreHardwareMonitorInitialState.Success;

    #endregion

    #region Producer Loop

    public void Start(object subscriber, TimeSpan interval) => Start(subscriber, interval, HardwareUpdateScope.All);

    public void Start(object subscriber, TimeSpan interval, HardwareUpdateScope scope)
    {
        lock (_subscribers)
        {
            _subscribers[subscriber] = new SensorSubscription(interval, scope);
            UpdateProducerLoop();
        }
    }

    public void Stop(object subscriber)
    {
        lock (_subscribers)
        {
            if (_subscribers.Remove(subscriber))
            {
                UpdateProducerLoop();
            }
        }
    }

    private void UpdateProducerLoop()
    {
        if (_subscribers.Count == 0)
        {
            StopProducerLoop();
            return;
        }

        StopProducerLoop();

        _producerCts = new CancellationTokenSource();
        var token = _producerCts.Token;
        _producerTask = Task.Run(() => ProducerLoop(token), token);
    }

    private void StopProducerLoop()
    {
        _producerCts?.Cancel();
        _producerCts?.Dispose();
        _producerCts = null;
        _producerTask = null;
    }

    private async Task ProducerLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TimeSpan minInterval;
            HardwareUpdateScope scope;
            lock (_subscribers)
            {
                if (_subscribers.Count == 0) return;
                minInterval = _subscribers.Values.Min(s => s.Interval);
                scope = _subscribers.Values.Aggregate(HardwareUpdateScope.None, (current, s) => current | s.Scope);
            }

            try
            {
                if (!IsLibreHardwareMonitorInitialized())
                {
                    await Task.Delay(50, token).ConfigureAwait(false);
                    continue;
                }

                await UpdateAsync(true, scope).ConfigureAwait(false);

                await Task.Delay(minInterval, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Instance.Trace($"ProducerLoop error: {ex}");
                await Task.Delay(1000, token).ConfigureAwait(false);
            }
        }
    }

    #endregion

    #region Static Helpers

    private static bool ShouldUpdateHardware(IHardware hardware, HardwareUpdateScope scope)
    {
        return hardware.HardwareType switch
        {
            HardwareType.Cpu => Includes(scope, HardwareUpdateScope.Cpu),
            HardwareType.GpuAmd or HardwareType.GpuIntel or HardwareType.GpuNvidia => Includes(scope, HardwareUpdateScope.Gpu),
            HardwareType.Memory => Includes(scope, HardwareUpdateScope.Memory),
            HardwareType.Storage => Includes(scope, HardwareUpdateScope.Storage),
            _ => false
        };
    }

    private static bool Includes(HardwareUpdateScope scope, HardwareUpdateScope flag) => (scope & flag) != 0;

    #endregion

    public void Dispose()
    {
        StopProducerLoop();
        _cpuProvider.SensorResetNeeded -= OnSensorResetNeeded;
        lock (_hardwareLock)
        {
            Interlocked.Increment(ref _nvidiaHardwareVersion);
            if (_computer is { } computer)
            {
                computer.HardwareAdded -= OnHardwareChanged;
                computer.HardwareRemoved -= OnHardwareChanged;
                computer.Close();
                _computer = null;
            }

            _hardwareInitialized = false;
        }
        _initSemaphore.Dispose();
        GC.SuppressFinalize(this);
    }
}
