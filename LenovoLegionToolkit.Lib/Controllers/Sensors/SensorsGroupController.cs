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
using LibreHardwareMonitor.KernelDriver;

namespace LenovoLegionToolkit.Lib.Controllers.Sensors;

public class SensorsGroupController : IDisposable
{
    #region Constants

    private const string UNKNOWN_NAME = "UNKNOWN";
    private const string HARDWARE_ID_NVIDIA_GPU = "NvidiaGPU";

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
        set => _isDgpuConnected = value;
    }

    private string _cachedCpuName = string.Empty;
    private (IHardware? Hardware, string? Name) _cachedGpuName;
    private (string? InstanceId, string? Name) _cachedSleepingNvidiaGpuName;

    private readonly Lock _hardwareLock = new();
    private readonly Lock _configLock = new();
    public HardwareSensorSnapshot Snapshot { get; private set; } = new();
    private volatile bool _hardwareInitialized;

    private long _lastUpdateTick;
    private const int MIN_UPDATE_INTERVAL_MS = 100;

    private readonly Dictionary<object, SensorSubscription> _subscribers = [];
    private readonly SemaphoreSlim _gpuOwnershipGate = new(1, 1);
    private CancellationTokenSource? _producerCts;
    private Task? _producerTask;
    private volatile bool _hasGpuSubscribers;
    private volatile bool _ownsGpuController;
    public event Action<HardwareSensorSnapshot>? SensorsUpdated;

    private readonly GPUController _gpuController = IoCContainer.Resolve<GPUController>();
    private readonly HybridModeFeature _hybridModeFeature = IoCContainer.Resolve<HybridModeFeature>();
    private readonly ApplicationSettings _applicationSettings = IoCContainer.Resolve<ApplicationSettings>();

    private readonly struct SensorSubscription(TimeSpan interval, HardwareUpdateScope scope)
    {
        public TimeSpan Interval { get; } = interval;
        public HardwareUpdateScope Scope { get; } = scope;
    }

    private static readonly IDisposable NoOpDisposable = new LambdaDisposable(() => { });

    private bool IsDgpuEjectInProgress() => _hybridModeFeature.ShouldKeepDGPUAsleep();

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
            .Where(p => p.IsAvailable && set.Overlaps(p.ProvidedSensorItems))
            .Select(p => p.Scope)
            .Aggregate(HardwareUpdateScope.None, (a, b) => a | b);
    }

    private HardwareUpdateScope ComputeScopeFromOsdItems(IEnumerable<OsdItem> items)
    {
        var set = items as HashSet<OsdItem> ?? new HashSet<OsdItem>(items);
        return _allProviders
            .Where(p => p.IsAvailable && set.Overlaps(p.ProvidedOsdItems))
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

    private void PopulateHardware(bool updateSensors)
    {
        if (_computer is null)
        {
            return;
        }

        foreach (var h in _computer.Hardware)
        {
            try
            {
                if (h.HardwareType == HardwareType.GpuNvidia && IsDgpuEjectInProgress())
                {
                    _dgpuHardwareSkipped = true;
                    _hardware.Add(h);
                    continue;
                }

                if (updateSensors)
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
                HardwareDriver.Kind = HardwareDriverKind.PawnIo;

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

                var dgpuEjectInProgress = IsDgpuEjectInProgress();
                if (!dgpuEjectInProgress)
                {
                    _computer.Accept(new UpdateVisitor());
                }

                PopulateHardware(updateSensors: !dgpuEjectInProgress);
                DiscoverHardware();
            }
            catch (Exception ex)
            {
                Log.Instance.Trace($"GetHardware failed: {ex}");
                if (_computer is { } computer)
                {
                    computer.HardwareAdded -= OnHardwareChanged;
                    computer.HardwareRemoved -= OnHardwareChanged;
                    computer.Close();
                    _computer = null;
                }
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

    private bool RefreshNvidiaHardwareIfNeeded(Computer computer, long hardwareVersion)
    {
        if (hardwareVersion == _discoveredNvidiaHardwareVersion)
            return false;

        _hardware.RemoveAll(h => h.HardwareType == HardwareType.GpuNvidia);
        _hardware.AddRange(computer.Hardware.Where(h => h.HardwareType == HardwareType.GpuNvidia));
        _discoveredNvidiaHardwareVersion = hardwareVersion;
        return true;
    }

    private void DiscoverHardware()
    {
        _cachedGpuName = default;
        _cachedSleepingNvidiaGpuName = default;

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

    public Task<string> GetCpuNameAsync()
    {
        lock (_configLock)
        {
            if (_isResetting || !IsLibreHardwareMonitorInitialized() || !_cpuProvider.IsAvailable)
                return Task.FromResult(UNKNOWN_NAME);

            if (!string.IsNullOrEmpty(_cachedCpuName))
                return Task.FromResult(_cachedCpuName);

            var cpu = _hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
            var name = cpu is not null ? StripName(cpu.Name) : UNKNOWN_NAME;

            if (name != UNKNOWN_NAME)
            {
                _cachedCpuName = name;
            }

            return Task.FromResult(name);
        }
    }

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

    private string? GetSleepingNvidiaGpuName()
    {
        var instanceId = Volatile.Read(ref _nvidiaGpuInstanceId);
        if (!string.IsNullOrWhiteSpace(instanceId) && _cachedSleepingNvidiaGpuName.InstanceId == instanceId)
            return _cachedSleepingNvidiaGpuName.Name;

        var rawName = Devices.GetNvidiaGpuName(instanceId, out var resolvedId);
        Volatile.Write(ref _nvidiaGpuInstanceId, resolvedId);

        var stripped = string.IsNullOrWhiteSpace(rawName) ? null : StripName(rawName);
        if (!string.IsNullOrWhiteSpace(resolvedId) && !string.IsNullOrWhiteSpace(stripped))
            _cachedSleepingNvidiaGpuName = (resolvedId, stripped);

        return stripped;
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

        if (!preferIgpu && _isDgpuConnected && !IsDgpuEjectInProgress() && GetSleepingNvidiaGpuName() is { } sleepingName)
        {
            Log.Instance.Trace($"Selected dGPU is sleeping — keeping inactive dGPU card instead of falling back to iGPU. [dGPU={sleepingName}]");
            return;
        }

        Log.Instance.Trace($"Selected GPU is unavailable — falling back. [selected={(preferIgpu ? "iGPU" : "dGPU")}, used={(selection.IsIgpu ? "iGPU" : "dGPU")}, hardware={selection.Hardware?.Name ?? "<null>"}]");
    }

    #endregion

    #region Hardware Refresh

    public void NeedRefreshHardware(string hardwareId)
    {
        if (!IsLibreHardwareMonitorInitialized() || _computer == null || hardwareId != HARDWARE_ID_NVIDIA_GPU) return;
        if (IsDgpuEjectInProgress() || Devices.GetNvidiaGpuKernelPowerState(null, out _) != NvidiaGpuKernelPowerState.Active) return;
        lock (_hardwareLock)
        {
            ResetSensors();

            try
            {
                NVAPI.Initialize();
            }
            catch { }
        }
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

    private async Task PerformUpdateInternal(HardwareUpdateScope scope)
    {
        try
        {
            var now = Environment.TickCount64;
            _lastUpdateTick = now;

            if (scope == HardwareUpdateScope.None)
                return;

            var includesGpu = Includes(scope, HardwareUpdateScope.Gpu);
            var dgpuEjectInProgress = IsDgpuEjectInProgress();
            var gpuInactive = false;
            var nvidiaKernelState = NvidiaGpuKernelPowerState.Unknown;
            if (includesGpu)
            {
                await EnsureGpuControllerForSubscribersAsync().ConfigureAwait(false);
                var gpuState = await _gpuController.GetLastKnownStateAsync().ConfigureAwait(false);
                var instanceId = Volatile.Read(ref _nvidiaGpuInstanceId);
                nvidiaKernelState = Devices.GetNvidiaGpuKernelPowerState(instanceId, out instanceId);
                Volatile.Write(ref _nvidiaGpuInstanceId, instanceId);
                gpuInactive = IsGpuInActive(gpuState) || dgpuEjectInProgress || nvidiaKernelState != NvidiaGpuKernelPowerState.Active;
            }

            await Task.Run(() =>
            {
                lock (_hardwareLock)
                {
                    if (_isResetting || _computer == null || !_hardwareInitialized) return;
                    try
                    {
                        var hardwareVersion = Volatile.Read(ref _nvidiaHardwareVersion);
                        var nvidiaChanged = includesGpu && RefreshNvidiaHardwareIfNeeded(_computer, hardwareVersion);

                        foreach (var h in _hardware)
                        {
                            if (h == null) continue;
                            if (!ShouldUpdateHardware(h, scope, gpuInactive)) continue;
                            try
                            {
                                h.Update();
                            }
                            catch (Exception ex)
                            {
                                Log.Instance.Trace($"Failed to update hardware {h.Name}: {ex.Message}. It will be retried on the next update.", ex);
                            }
                        }

                        if (nvidiaChanged || (!dgpuEjectInProgress && _dgpuHardwareSkipped))
                        {
                            DiscoverHardware();
                            _dgpuHardwareSkipped = false;
                        }

                        var settings = _settings.Store;
                        if (_cpuProvider.IsAvailable && Includes(scope, HardwareUpdateScope.Cpu))
                        {
                            _cpuProvider.Read(settings);
                        }

                        string? gpuName = null;
                        IReadOnlyDictionary<SensorItem, float> gpuValues = new Dictionary<SensorItem, float>();

                        var sleepingNvidiaName = !settings.SelectedGpuIsIgpu
                            && Includes(scope, HardwareUpdateScope.Gpu)
                            && _gpuProvider.DgpuHardware is null
                            && _isDgpuConnected
                            && !dgpuEjectInProgress
                            && nvidiaKernelState != NvidiaGpuKernelPowerState.NotPresent
                            ? GetSleepingNvidiaGpuName()
                            : null;

                        if (sleepingNvidiaName is not null)
                        {
                            gpuName = sleepingNvidiaName;
                            gpuValues = GpuSensorProvider.ReadInactive();
                        }
                        else if (_gpuProvider.IsAvailable && Includes(scope, HardwareUpdateScope.Gpu))
                        {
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
                            else if (gpuInactive)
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
            }).ConfigureAwait(false);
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
                if (_computer is { } computer)
                {
                    computer.HardwareAdded -= OnHardwareChanged;
                    computer.HardwareRemoved -= OnHardwareChanged;
                    computer.Close();
                    _hardware.Clear();
                    computer.HardwareAdded += OnHardwareChanged;
                    computer.HardwareRemoved += OnHardwareChanged;
                    computer.ShouldPauseNvidiaPolling = _hybridModeFeature.ShouldKeepDGPUAsleep;
                    computer.Open();
                    computer.Reset();
                }
                else
                {
                    _hardware.Clear();
                    return;
                }

                var dgpuEjectInProgress = IsDgpuEjectInProgress();
                if (!dgpuEjectInProgress)
                {
                    _computer.Accept(new UpdateVisitor());
                }

                PopulateHardware(updateSensors: !dgpuEjectInProgress);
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

    public bool IsGpuInActive(GPUState state) => state is GPUState.Inactive or GPUState.PoweredOff or GPUState.NvidiaGpuNotFound;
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

        _hasGpuSubscribers = _subscribers.Values.Any(s => Includes(s.Scope, HardwareUpdateScope.Gpu));
        if (!_hasGpuSubscribers)
        {
            ReleaseGpuControllerOwnership();
        }

        StopProducerLoop(clearGpuSubscribers: false);

        _producerCts = new CancellationTokenSource();
        var token = _producerCts.Token;
        _producerTask = Task.Run(() => ProducerLoop(token), token);
    }

    private void StopProducerLoop(bool clearGpuSubscribers = true)
    {
        if (clearGpuSubscribers && _hasGpuSubscribers)
        {
            _hasGpuSubscribers = false;
            ReleaseGpuControllerOwnership();
        }

        _producerCts?.Cancel();
        _producerCts?.Dispose();
        _producerCts = null;
        _producerTask = null;
    }

    private async Task EnsureGpuControllerForSubscribersAsync()
    {
        if (!_hasGpuSubscribers || (_ownsGpuController && _gpuController.IsStarted))
        {
            return;
        }

        await _gpuOwnershipGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_hasGpuSubscribers)
            {
                return;
            }

            if (!_gpuController.IsStarted)
            {
                if (!await Task.Run(_gpuController.IsSupported).ConfigureAwait(false))
                    return;

                await _gpuController.StartAsync(delay: 0, interval: _applicationSettings.Store.GPUMonitoringInterval, owner: this).ConfigureAwait(false);
                _ownsGpuController = true;
                await _gpuController.RefreshNowAsync().ConfigureAwait(false);
            }
            else if (!_ownsGpuController)
            {
                await _gpuController.StartAsync(owner: this).ConfigureAwait(false);
                _ownsGpuController = true;
            }

            if (!_hasGpuSubscribers)
            {
                _ownsGpuController = false;
                await _gpuController.StopAsync(owner: this).ConfigureAwait(false);
            }
        }
        finally
        {
            _gpuOwnershipGate.Release();
        }
    }

    private void ReleaseGpuControllerOwnership() => _ = ReleaseGpuControllerOwnershipAsync();

    private async Task ReleaseGpuControllerOwnershipAsync()
    {
        await _gpuOwnershipGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_hasGpuSubscribers || !_ownsGpuController)
            {
                return;
            }

            _ownsGpuController = false;
            await _gpuController.StopAsync(owner: this).ConfigureAwait(false);
        }
        finally
        {
            _gpuOwnershipGate.Release();
        }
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

    private static bool ShouldUpdateHardware(IHardware hardware, HardwareUpdateScope scope, bool gpuInactive)
    {
        if (gpuInactive && hardware.HardwareType == HardwareType.GpuNvidia)
            return false;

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
            if (_computer is { } computer)
            {
                computer.HardwareAdded -= OnHardwareChanged;
                computer.HardwareRemoved -= OnHardwareChanged;
                computer.Close();
                _computer = null;
            }
            _hardwareInitialized = false;
            _cachedGpuName = default;
            _cachedSleepingNvidiaGpuName = default;
        }
        Volatile.Write(ref _nvidiaGpuInstanceId, null);
        _initSemaphore.Dispose();
        _gpuOwnershipGate.Dispose();
        GC.SuppressFinalize(this);
    }
}
