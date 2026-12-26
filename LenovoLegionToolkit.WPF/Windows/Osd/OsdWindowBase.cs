using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Sensors;
using LenovoLegionToolkit.Lib.Listeners;
using LenovoLegionToolkit.Lib.Messaging;
using LenovoLegionToolkit.Lib.Messaging.Messages;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.Lib.Utils;
using LenovoLegionToolkit.WPF.Extensions;
using LenovoLegionToolkit.WPF.Resources;
using Microsoft.Win32;
using Windows.Win32;
using Windows.Win32.Foundation;
using WpfScreenHelper;

namespace LenovoLegionToolkit.WPF.Windows.Osd;

public abstract class OsdWindowBase : Window
{
    public static readonly uint TaskbarCreatedMsg = WindowExtensions.RegisterWindowMessage("TaskbarCreated");

    #region Threshold Constants

    protected int _uiUpdateThrottleMs = 0;
    protected const double MAX_FRAME_TIME_MS = 10.0;
    protected const long FRAMETIME_TIMEOUT_TICKS = 2 * 10_000_000;

    protected Brush _categoryBrush = Brushes.White;
    protected Brush _labelBrush = Brushes.White;
    protected Brush _valueBrush = Brushes.White;
    protected Brush _warningBrush = Brushes.Goldenrod;
    protected Brush _criticalBrush = Brushes.Red;

    #endregion

    #region Services

    protected readonly OsdSettings _OsdSettings = IoCContainer.Resolve<OsdSettings>();
    protected readonly SensorsController _controller = IoCContainer.Resolve<SensorsController>();
    protected readonly SensorsGroupController _sensorsGroupControllers = IoCContainer.Resolve<SensorsGroupController>();
    protected readonly FpsSensorController _fpsController = IoCContainer.Resolve<FpsSensorController>();
    protected readonly HardwareSensorSettings _hardwareSensorSettings = IoCContainer.Resolve<HardwareSensorSettings>();
    protected readonly ApplicationSettings _applicationSettings = IoCContainer.Resolve<ApplicationSettings>();
    protected readonly SessionLockUnlockListener _sessionListener = IoCContainer.Resolve<SessionLockUnlockListener>();

    #endregion

    #region State

    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    protected readonly StringBuilder _stringBuilder = new(64);

    protected DateTime _lastUpdate = DateTime.MinValue;
    private long _lastValidFpsTick;
    private long _lastFpsUiUpdateTick;

    private CancellationTokenSource? _cts;
    private IDisposable? _sensorSubscription;
    protected bool _positionSet;
    private bool _isDragging;
    private bool _fpsMonitoringStarted;
    private bool _hasLenovoController;
    private bool _wasVisibleBeforeLock;
    private HWND _lastForeground;
    private bool _desktopInForeground;

    private int VisibleSystemFanCount { get; set; }
    protected HashSet<OsdItem> _activeItems = [];
    protected Dictionary<OsdItem, FrameworkElement> _itemsMap = [];
    protected Dictionary<FrameworkElement, (List<OsdItem> Items, FrameworkElement? Separator)> _measurementGroups = [];

    #endregion

    #region Initialization

    protected void InitOsd()
    {
        _activeItems = new HashSet<OsdItem>(_OsdSettings.Store.Items);
        ShowInTaskbar = false;

        IsVisibleChanged += OnVisibilityChanged;
        SourceInitialized += OnSourceInitialized;
        Closed += OnWindowClosed;
        Loaded += OnLoaded;
        MouseLeftButtonDown += OnMouseLeftButtonDown;
        SizeChanged += OnSizeChanged;
        DpiChanged += OnDpiChanged;

        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        _sessionListener.Changed += OnSessionLockStateChanged;

        InitializeComponentSpecifics();
        SubscribeEvents();
        _fpsController.FpsDataUpdated += OnFpsDataUpdated;

        ApplyAppearanceSettings();
        UpdateMeasurementControlsVisibility();
    }

    private async void InitializeComponentSpecifics()
    {
        try
        {
            _hasLenovoController = await _controller.IsSupportedAsync();
        }
        catch
        {
            _hasLenovoController = false;
        }

        if (IsLoaded)
            UpdateMeasurementControlsVisibility();

        var mi = await Compatibility.GetMachineInformationAsync();
        if (!IsLoaded)
            return;
    }

    private void SubscribeEvents()
    {
        MessagingCenter.Subscribe<OsdElementChangedMessage>(this, (message) =>
        {
            Dispatcher.Invoke(() =>
            {
                if (App.Current.OsdWindow == null) return;

                var newItemsSet = new HashSet<OsdItem>(message.Items);
                _activeItems = newItemsSet;
                UpdateSystemFans(_controller.SystemFans);
                UpdateMeasurementControlsVisibility();
                if (IsVisible && _applicationSettings.Store.EnableHardwareSensors)
                    StartHardwareSensorUpdates();
            });
        });

        MessagingCenter.Subscribe<OsdAppearanceChangedMessage>(this, _ =>
        {
            Dispatcher.Invoke(ApplyAppearanceSettings);
        });

        MessagingCenter.Subscribe<SensorDashboardSwappedMessage>(this, _ =>
        {
            Dispatcher.Invoke(() =>
            {
                if (IsVisible)
                    StartHardwareSensorUpdates();
            });
        });
    }

    #endregion

    #region Window Events

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        this.SetClickThrough(_OsdSettings.Store.IsLocked);

        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.RemoveHook(WindowExtensions.WndProcHook);
            source.AddHook(WindowExtensions.WndProcHook);
        }

        ApplyWindowLayer();
    }

    internal void ApplyWindowLayer()
    {
        Topmost = _OsdSettings.Store.AlwaysOnTop;
        if (Topmost)
        {
            this.EscalateZBand();
            return;
        }

        _lastForeground = HWND.Null;
        _desktopInForeground = false;
        this.PlaceOnDesktop(HWND.Null);
        UpdateDesktopPosition();
    }

    private void UpdateDesktopPosition()
    {
        var foreground = PInvoke.GetForegroundWindow();
        if (foreground != _lastForeground)
        {
            _lastForeground = foreground;
            var wasDesktop = _desktopInForeground;
            _desktopInForeground = WindowExtensions.IsDesktopWindow(foreground);
            if (wasDesktop && !_desktopInForeground)
                this.PlaceOnDesktop(HWND.Null);
        }

        if (_desktopInForeground)
            this.PlaceOnDesktop(foreground);
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_OsdSettings.Store.IsLocked && e.ChangedButton == MouseButton.Left)
        {
            _isDragging = true;
            try
            {
                DragMove();
            }
            finally
            {
                _isDragging = false;
            }

            var screen = Screen.FromWindow(this);
            if (screen is not null)
            {
                var workArea = screen.WpfWorkingArea;

                double snapThreshold = _OsdSettings.Store.SnapThreshold;

                double left = this.Left;
                double top = this.Top;
                double width = WindowWidth;
                double height = WindowHeight;

                if (Math.Abs(left - workArea.Left) < snapThreshold)
                {
                    left = workArea.Left;
                }
                else if (Math.Abs(workArea.Right - (left + width)) < snapThreshold)
                {
                    left = workArea.Right - width;
                }

                if (Math.Abs(top - workArea.Top) < snapThreshold)
                {
                    top = workArea.Top;
                }
                else if (Math.Abs(workArea.Bottom - (top + height)) < snapThreshold)
                {
                    top = workArea.Bottom - height;
                }

                if (left < workArea.Left) left = workArea.Left;
                if (left + width > workArea.Right) left = workArea.Right - width;

                if (top < workArea.Top) top = workArea.Top;
                if (top + height > workArea.Bottom) top = workArea.Bottom - height;

                this.Left = left;
                this.Top = top;

                SavePosition();
                SetWindowPosition();
                _OsdSettings.SynchronizeStore();
            }
        }
    }

    private async void OnLoaded(object? sender, RoutedEventArgs e)
    {
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);

        UpdateMeasurementControlsVisibility();
        UpdateLayout();
        SetWindowPosition();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isDragging)
            return;

        if (SavedPosition is not null)
            return;

        if (!_positionSet)
            return;

        SetDefaultWindowPosition();
    }

    public virtual void SetWindowPosition()
    {
        if (_isDragging)
            return;

        var savedPosition = SavedPosition;
        var workArea = ScreenWorkArea(savedPosition?.MonitorName);

        MaxWidth = workArea.Width;
        MaxHeight = workArea.Height;

        if (savedPosition is null)
        {
            SetDefaultWindowPosition();
            return;
        }

        UpdateLayout();

        var freeWidth = Math.Max(workArea.Width - WindowWidth, 0);
        var freeHeight = Math.Max(workArea.Height - WindowHeight, 0);

        Left = Math.Clamp(workArea.Left + savedPosition.XRatio * freeWidth, workArea.Left, workArea.Left + freeWidth);
        Top = Math.Clamp(workArea.Top + savedPosition.YRatio * freeHeight, workArea.Top, workArea.Top + freeHeight);
        _positionSet = true;
    }

    protected abstract void SetDefaultWindowPosition();
    protected abstract OsdPosition? SavedPosition { get; set; }

    private double WindowWidth => ActualWidth > 0 ? ActualWidth : 0;
    private double WindowHeight => ActualHeight > 0 ? ActualHeight : 0;

    protected Rect CurrentWorkArea => Screen.FromWindow(this).WpfWorkingArea;

    private Rect ScreenWorkArea(string? deviceName)
    {
        if (!string.IsNullOrEmpty(deviceName))
        {
            foreach (var screen in Screen.AllScreens)
            {
                if (string.Equals(screen.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase))
                    return screen.WpfWorkingArea;
            }
        }

        return CurrentWorkArea;
    }

    private void SavePosition()
    {
        try
        {
            var screen = Screen.FromWindow(this);
            if (screen is null)
                return;

            var workArea = screen.WpfWorkingArea;
            if (workArea.Width <= 0 || workArea.Height <= 0)
                return;

            var freeWidth = Math.Max(workArea.Width - WindowWidth, 0);
            var freeHeight = Math.Max(workArea.Height - WindowHeight, 0);

            SavedPosition = new OsdPosition
            {
                XRatio = freeWidth > 0 ? Math.Clamp((Left - workArea.Left) / freeWidth, 0, 1) : 0,
                YRatio = freeHeight > 0 ? Math.Clamp((Top - workArea.Top) / freeHeight, 0, 1) : 0,
                MonitorName = screen.DeviceName
            };
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to save the OSD position.", ex);
        }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(SetWindowPosition);
    }

    private void OnDpiChanged(object sender, DpiChangedEventArgs e)
    {
        SetWindowPosition();
    }

    private void OnSessionLockStateChanged(object? sender, SessionLockUnlockListener.ChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (e.Locked)
            {
                if (IsVisible)
                {
                    _wasVisibleBeforeLock = true;
                    Hide();
                }
            }
            else
            {
                if (_wasVisibleBeforeLock)
                {
                    _wasVisibleBeforeLock = false;
                    Show();
                }
            }
        });
    }

    private async void OnVisibilityChanged(object? sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = new CancellationTokenSource();

            CheckAndUpdateFpsMonitoring();
            UpdateMeasurementControlsVisibility();

            StartHardwareSensorUpdates();

            await TheRing(_cts.Token);
        }
        else
        {
            _cts?.Cancel();
            _sensorSubscription?.Dispose();
            CheckAndUpdateFpsMonitoring();
        }
    }

    private void StartHardwareSensorUpdates()
    {
        _sensorSubscription?.Dispose();

        if (!_applicationSettings.Store.EnableHardwareSensors)
            return;

        if (_activeItems.Count == 0)
            return;

        _sensorSubscription = _sensorsGroupControllers.Subscribe(TimeSpan.FromSeconds(_OsdSettings.Store.OsdRefreshInterval), _activeItems);
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _OsdSettings.SynchronizeStore();

        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _sessionListener.Changed -= OnSessionLockStateChanged;

        _cts?.Cancel();
        _cts?.Dispose();
        _refreshLock.Dispose();

        _fpsController.FpsDataUpdated -= OnFpsDataUpdated;
        _fpsController.Dispose();

        MessagingCenter.Unsubscribe(this);

        App.Current.OsdWindow = null;
    }

    protected virtual void ApplyAppearanceSettings()
    {
        var converter = new BrushConverter();

        _categoryBrush = (Brush)converter.ConvertFromString(_OsdSettings.Store.CategoryColor)!;
        _labelBrush = (Brush)converter.ConvertFromString(_OsdSettings.Store.LabelColor)!;
        _valueBrush = (Brush)converter.ConvertFromString(_OsdSettings.Store.ValueColor)!;
        _warningBrush = (Brush)converter.ConvertFromString(_OsdSettings.Store.WarningColor)!;
        _criticalBrush = (Brush)converter.ConvertFromString(_OsdSettings.Store.CriticalColor)!;

        if (Topmost != _OsdSettings.Store.AlwaysOnTop)
            ApplyWindowLayer();

        this.SetClickThrough(_OsdSettings.Store.IsLocked);

        if (SavedPosition is null)
        {
            SetDefaultWindowPosition();
        }
    }

    protected void ApplyCornerRadius(Border border)
    {
        if (border != null)
        {
            border.CornerRadius = new CornerRadius(
                _OsdSettings.Store.CornerRadiusTop,
                _OsdSettings.Store.CornerRadiusTop,
                _OsdSettings.Store.CornerRadiusBottom,
                _OsdSettings.Store.CornerRadiusBottom);
        }
    }

    #endregion

    #region Visibility

    private bool IsMeasurementAvailable(OsdItem item) => item switch
    {
        OsdItem.SystemFans => _controller.SystemFans.Any(fan => _OsdSettings.Store.VisibleSystemFanIds is not { } ids || ids.Contains(fan.FanId)),
        _ => true
    };

    protected void UpdateMeasurementControlsVisibility()
    {
        bool isHybrid = _sensorsGroupControllers.IsHybrid;

        foreach (var (item, element) in _itemsMap)
        {
            bool shouldShow = _activeItems.Contains(item) && IsMeasurementAvailable(item);

            if (isHybrid)
            {
                if (item == OsdItem.CpuFrequency) shouldShow = false;
            }
            else
            {
                if (item is OsdItem.CpuPCoreFrequency or OsdItem.CpuECoreFrequency)
                    shouldShow = false;
            }

            element.Visibility = shouldShow ? Visibility.Visible : Visibility.Collapsed;
            OnItemVisibilityChanged(element, shouldShow);
        }

        var visibleGroups = new List<FrameworkElement>();

        foreach (var (groupPanel, (items, _)) in _measurementGroups)
        {
            bool isGroupActive = items.Any(item =>
            {
                if (!_activeItems.Contains(item) || !IsMeasurementAvailable(item)) return false;
                if (isHybrid && item == OsdItem.CpuFrequency) return false;
                if (!isHybrid && item is OsdItem.CpuPCoreFrequency or OsdItem.CpuECoreFrequency) return false;
                return true;
            });

            groupPanel.Visibility = isGroupActive ? Visibility.Visible : Visibility.Collapsed;
            if (isGroupActive) visibleGroups.Add(groupPanel);
        }

        foreach (var (groupPanel, (_, separator)) in _measurementGroups)
        {
            if (separator == null) continue;

            int index = visibleGroups.IndexOf(groupPanel);
            separator.Visibility = (index >= 0 && index < visibleGroups.Count - 1)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        CheckAndUpdateFpsMonitoring();
        ApplyWindowLayer();
    }

    protected void UpdateSystemFans(IReadOnlyList<FanData> fans)
    {
        var visibleIds = _OsdSettings.Store.VisibleSystemFanIds;
        var visible = visibleIds is null
            ? fans
            : fans.Where(fan => visibleIds.Contains(fan.FanId)).ToArray();

        UpdateSystemFansCore(visible);

        if (VisibleSystemFanCount != visible.Count)
        {
            VisibleSystemFanCount = visible.Count;
            UpdateMeasurementControlsVisibility();
        }
    }

    protected abstract void UpdateSystemFansCore(IReadOnlyList<FanData> fans);

    protected virtual void OnItemVisibilityChanged(FrameworkElement element, bool visible) { }

    #endregion

    #region UI Helpers

    protected void UpdateTextBlock(TextBlock tb, double value, string format,
        double warningThreshold = double.MaxValue, double criticalThreshold = double.MaxValue)
    {
        if (tb.Visibility != Visibility.Visible) return;

        string text;
        Brush foreground = _valueBrush;

        if (double.IsNaN(value) || value < 0)
        {
            text = "-";
        }
        else
        {
            _stringBuilder.Clear();
            _stringBuilder.AppendFormat(format, value);
            text = _stringBuilder.ToString();

            if (warningThreshold != double.MaxValue)
                foreground = SeverityBrush(value, warningThreshold, criticalThreshold);
        }

        SetTextIfChanged(tb, text);
        SetForegroundIfChanged(tb, foreground);
    }

    protected void UpdateTextBlock(TextBlock tb, int value, string? suffix = null)
    {
        if (suffix == null)
            suffix = $" {Resource.RPM}";
        if (tb.Visibility != Visibility.Visible) return;
        SetTextIfChanged(tb, value < 0 ? "-" : $"{value}{suffix}");
        SetForegroundIfChanged(tb, _valueBrush);
    }

    protected Brush SeverityBrush(double value, double warningThreshold, double criticalThreshold)
    {
        if (value >= criticalThreshold) return _criticalBrush;
        return value >= warningThreshold ? _warningBrush : _valueBrush;
    }

    protected string GetMemoryDisplayText(double usage, double used, double total)
    {
        if (_hardwareSensorSettings.Store.DisplayMemoryInGigabytes)
        {
            if (used >= 0 && total > 0) return $"{used:F1}/{total:F1} {Resource.GB}";
            if (used >= 0) return $"{used:F1} {Resource.GB}";
            return "-";
        }

        return usage >= 0 ? $"{usage:F0}{Resource.Percent}" : "-";
    }

    protected string GetMemoryDisplayText(SensorSnapshot data) => GetMemoryDisplayText(data.MemUsage, data.MemUsed, data.MemTotal);

    protected string GetGpuVramDisplayText(SensorSnapshot data) => GetMemoryDisplayText(data.GpuVramUsage, data.GpuVramUsed, data.GpuVramTotal);

    protected string GetTemperatureFormat(double rawCelsius)
    {
        if (double.IsNaN(rawCelsius) || rawCelsius < 0) return "-";

        if (_applicationSettings.Store.TemperatureUnit == TemperatureUnit.F)
        {
            var fahrenheit = rawCelsius * 9.0 / 5.0 + 32.0;
            return $"{fahrenheit:F0}{Resource.Fahrenheit}";
        }

        return $"{rawCelsius:F0}{Resource.Celsius}";
    }

    protected void UpdateTemperatureTextBlock(TextBlock tb, double rawCelsius,
        double warningThreshold = double.MaxValue, double criticalThreshold = double.MaxValue)
    {
        if (tb.Visibility != Visibility.Visible) return;

        var text = GetTemperatureFormat(rawCelsius);
        var foreground = _valueBrush;

        if (warningThreshold != double.MaxValue && !double.IsNaN(rawCelsius) && rawCelsius >= 0)
            foreground = SeverityBrush(rawCelsius, warningThreshold, criticalThreshold);

        SetTextIfChanged(tb, text);
        SetForegroundIfChanged(tb, foreground);
    }

    protected static void SetTextIfChanged(TextBlock tb, string text)
    {
        if (!string.Equals(tb.Text, text, StringComparison.Ordinal))
            tb.Text = text;
    }

    protected static void SetForegroundIfChanged(TextBlock tb, Brush brush)
    {
        if (!ReferenceEquals(tb.Foreground, brush))
            tb.Foreground = brush;
    }

    #endregion

    #region FPS Monitoring

    private async void CheckAndUpdateFpsMonitoring()
    {
        bool shouldMonitor = IsVisible && ShouldMonitorFps();

        switch (shouldMonitor)
        {
            case true when !_fpsMonitoringStarted:
                _fpsMonitoringStarted = true;
                await StartFpsMonitoringAsync();
                break;
            case false when _fpsMonitoringStarted:
                _fpsMonitoringStarted = false;
                StopFpsMonitoring();
                break;
        }
    }

    private bool ShouldMonitorFps() =>
        _activeItems.Contains(OsdItem.Fps) ||
        _activeItems.Contains(OsdItem.LowFps) ||
        _activeItems.Contains(OsdItem.FrameTime);

    private async Task StartFpsMonitoringAsync()
    {
        try { await _fpsController.StartMonitoringAsync(); }
        catch (Exception ex) { Log.Instance.Trace($"Failed to start FPS monitoring", ex); }
    }

    private void StopFpsMonitoring()
    {
        try { _fpsController.StopMonitoring(); }
        catch (Exception ex) { Log.Instance.Trace($"Failed to stop FPS monitoring", ex); }
    }

    private void OnFpsDataUpdated(object? sender, FpsSensorController.FpsData fpsData)
    {
        if (!_fpsMonitoringStarted) return;
        if (string.IsNullOrWhiteSpace(fpsData.Fps)) return;

        long currentTick = DateTime.Now.Ticks;

        int.TryParse(fpsData.Fps?.Trim(), out var fpsVal);
        int.TryParse(fpsData.LowFps?.Trim(), out var lowVal);
        double.TryParse(fpsData.FrameTime?.Trim(), out var ftVal);

        bool isSampleValid = fpsVal > 0;

        string? fpsText = null, lowText = null, ftText = null;
        Brush? fpsBrush = null, lowBrush = null, ftBrush = null;

        if (isSampleValid)
        {
            long elapsedTicks = currentTick - _lastFpsUiUpdateTick;
            var intervalTicks = TimeSpan.FromSeconds(_OsdSettings.Store.OsdRefreshInterval).Ticks;
            if (elapsedTicks < intervalTicks) return;

            _lastFpsUiUpdateTick = currentTick;
            _lastValidFpsTick = currentTick;

            const string dash = "-";

            fpsText = fpsVal.ToString();
            fpsBrush = (fpsVal < _OsdSettings.Store.FpsThresholdCritical) ? _criticalBrush : _valueBrush;

            lowText = (lowVal > 0) ? lowVal.ToString() : dash;
            lowBrush = (lowVal > 0 && (fpsVal - lowVal) >= _OsdSettings.Store.LowFpsDeltaThreshold) ? _criticalBrush : _valueBrush;

            if (ftVal > 0.1)
            {
                ftText = $"{ftVal,5:F1}ms";
                ftBrush = (ftVal > MAX_FRAME_TIME_MS) ? _criticalBrush : _valueBrush;
            }
            else
            {
                ftText = dash;
                ftBrush = _valueBrush;
            }
        }
        else
        {
            if (currentTick - _lastValidFpsTick > FRAMETIME_TIMEOUT_TICKS)
            {
                const string dash = "-";
                fpsText = dash; fpsBrush = _valueBrush;
                lowText = dash; lowBrush = _valueBrush;
                ftText = dash; ftBrush = _valueBrush;
                _lastFpsUiUpdateTick = currentTick;
            }
            else
            {
                return;
            }
        }

        var displayData = new FpsDisplayData
        {
            FpsText = fpsText,
            FpsBrush = fpsBrush,
            LowFpsText = lowText,
            LowFpsBrush = lowBrush,
            FrameTimeText = ftText,
            FrameTimeBrush = ftBrush
        };

        Dispatcher.BeginInvoke(() => UpdateFpsDisplay(displayData), DispatcherPriority.Normal);
    }

    protected abstract void UpdateFpsDisplay(FpsDisplayData data);

    #endregion

    #region Main Loop & Data Refresh

    private async Task TheRing(CancellationToken token)
    {
        try
        {
            await _refreshLock.WaitAsync(-1, token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            while (!token.IsCancellationRequested)
            {
                var loopStart = DateTime.Now;
                try
                {
                    if (!Topmost)
                        UpdateDesktopPosition();

                    await RefreshSensorsDataAsync(token);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    Log.Instance.Trace($"Exception occurred when executing TheRing()", ex);
                    await Task.Delay(1000, token);
                }

                var elapsed = DateTime.Now - loopStart;
                var delay = TimeSpan.FromSeconds(_OsdSettings.Store.OsdRefreshInterval) - elapsed;
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, token);
                }
            }
        }
        finally
        {
            try { _refreshLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task RefreshSensorsDataAsync(CancellationToken token)
    {
        var groupSnapshot = _sensorsGroupControllers.Snapshot;

        SensorsData? mainData = null;
        if (_hasLenovoController)
        {
            try
            {
                mainData = await _controller.GetDataAsync();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Instance.Trace($"Failed to refresh sensor data for OSD.", ex);
            }
        }

        if (token.IsCancellationRequested) return;

        if (_uiUpdateThrottleMs > 0 && (DateTime.Now - _lastUpdate).TotalMilliseconds < _uiUpdateThrottleMs) return;

        _lastUpdate = DateTime.Now;

        var showAverageCpuFrequency = _hardwareSensorSettings.Store.ShowCpuAverageFrequency;
        var snapshot = new SensorSnapshot
        {
            CpuUsage = groupSnapshot[SensorItem.CpuUtilization],
            CpuFrequency = showAverageCpuFrequency
                ? groupSnapshot[SensorItem.CpuAverageFrequency] : groupSnapshot[SensorItem.CpuMaxFrequency],
            CpuPClock = showAverageCpuFrequency
                ? groupSnapshot[SensorItem.CpuPAverageFrequency] : groupSnapshot[SensorItem.CpuPMaxFrequency],
            CpuEClock = showAverageCpuFrequency
                ? groupSnapshot[SensorItem.CpuEAverageFrequency] : groupSnapshot[SensorItem.CpuEMaxFrequency],
            CpuTemp = groupSnapshot[SensorItem.CpuTemperature],
            CpuPower = groupSnapshot[SensorItem.CpuPower],
            CpuVoltage = groupSnapshot[SensorItem.CpuVoltage],
            CpuFanSpeed = mainData?.CPU.FanSpeed ?? -1,

            GpuUsage = groupSnapshot[SensorItem.GpuUtilization],
            GpuFrequency = groupSnapshot[SensorItem.GpuFrequency],
            GpuTemp = groupSnapshot[SensorItem.GpuCoreTemperature],
            GpuVramUsage = groupSnapshot[SensorItem.GpuVramUtilization],
            GpuVramUsed = groupSnapshot[SensorItem.GpuVramUsed],
            GpuVramTotal = groupSnapshot[SensorItem.GpuVramTotal],
            GpuVramTemp = groupSnapshot[SensorItem.GpuVramTemperature],
            GpuPower = groupSnapshot[SensorItem.GpuPower],
            GpuFanSpeed = mainData?.GPU.FanSpeed ?? -1,

            MemUsage = groupSnapshot[SensorItem.MemoryUtilization],
            MemUsed = groupSnapshot[SensorItem.MemoryUsed],
            MemTotal = groupSnapshot[SensorItem.MemoryTotal],
            MemTemp = groupSnapshot[SensorItem.MemoryTemperature],

            MotherboardTemp = mainData?.MotherboardTemperature ?? -1,
            SystemFans = mainData?.SystemFans ?? Array.Empty<FanData>(),

            Disk1Temp = groupSnapshot[SensorItem.Disk1Temperature],
            Disk2Temp = groupSnapshot[SensorItem.Disk2Temperature]
        };

        await Dispatcher.BeginInvoke(() => UpdateSensorData(snapshot), DispatcherPriority.Normal);
    }

    protected abstract void UpdateSensorData(SensorSnapshot data);

    #endregion
}
