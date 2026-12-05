using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers;
using LenovoLegionToolkit.Lib.Extensions;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.Lib.System;
using LenovoLegionToolkit.Lib.Utils;
using Wpf.Ui.Common;
using LenovoLegionToolkit.WPF.Resources;
using LenovoLegionToolkit.WPF.Utils;
using LenovoLegionToolkit.WPF.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Drawing;
using System.Windows.Interop;
using NvAPIWrapper.Native.GPU;

namespace LenovoLegionToolkit.WPF.Windows.Dashboard;

public partial class DiscreteGPUManagementWindow : BaseWindow
{
    private readonly ApplicationSettings _settings = IoCContainer.Resolve<ApplicationSettings>();
    private readonly GPUController _gpuController = IoCContainer.Resolve<GPUController>();
    private readonly ObservableCollection<DiscreteGPUAppViewModel> _apps = new();
    private bool _isInitializing = true;
    private bool _isRefreshingPStateOptions;
    private bool _isClosed;

    public DiscreteGPUManagementWindow()
    {
        InitializeComponent();

        _keepDgpuAwakeToggle.IsChecked = _settings.Store.KeepDgpuAwake;

        InitializePStateOptions([]);

        _intervalSlider.Value = _settings.Store.GPUMonitoringInterval / 1000.0;
        _intervalText.Text = string.Format(Resource.Seconds, (int)_intervalSlider.Value);

        _startupDelaySlider.Value = Math.Round(_settings.Store.GPUMonitoringStartupDelay / 1000.0, 1);
        _startupDelayText.Text = string.Format(Resource.Seconds, _startupDelaySlider.Value);

        _killDelaySlider.Value = Math.Round(_settings.Store.GPUKillProcessDelay / 1000.0, 1);
        _killDelayText.Text = string.Format(Resource.Seconds, _killDelaySlider.Value);


        _processListView.ItemsSource = _apps;

        Loaded += DiscreteGPUManagementWindow_Loaded;
        _gpuController.Refreshed += GpuController_Refreshed;

        _isInitializing = false;
    }

    private void InitializePStateOptions(IReadOnlyList<PerformanceStateId> supportedStates)
    {
        var items = new List<PStateItemViewModel>
        {
            new() { Id = GPUController.AutoPStateId, DisplayName = Resource.DiscreteGPUControl_PStateAuto }
        };

        if (supportedStates.Contains(PerformanceStateId.P0_3DPerformance))
        {
            items.Add(new PStateItemViewModel { Id = GPUController.RatedTdpPStateId, DisplayName = Resource.DiscreteGPUControl_PStateRatedTdp });
        }

        foreach (var state in supportedStates)
        {
            items.Add(new PStateItemViewModel { Id = (int)state, DisplayName = $"P{(uint)state}" });
        }

        var previouslySelectedId = _settings.Store.LockedPStateId;

        _pStateComboBox.ItemsSource = items;
        _pStateComboBox.DisplayMemberPath = nameof(PStateItemViewModel.DisplayName);
        _pStateComboBox.SelectedValuePath = nameof(PStateItemViewModel.Id);

        var selected = items.FirstOrDefault(i => i.Id == previouslySelectedId) ?? items[0];
        _pStateComboBox.SelectedItem = selected;

        InitializePinModeOptions();
        UpdatePinModeEnabled();
    }

    private void InitializePinModeOptions()
    {
        var items = new List<PStatePinModeItemViewModel>
        {
            new() { Mode = PStatePinMode.Max, DisplayName = Resource.DiscreteGPUControl_PStatePinMax },
            new() { Mode = PStatePinMode.Min, DisplayName = Resource.DiscreteGPUControl_PStatePinMin },
            new() { Mode = PStatePinMode.None, DisplayName = Resource.DiscreteGPUControl_PStatePinNone }
        };

        _pinModeComboBox.ItemsSource = items;
        _pinModeComboBox.DisplayMemberPath = nameof(PStatePinModeItemViewModel.DisplayName);
        _pinModeComboBox.SelectedValuePath = nameof(PStatePinModeItemViewModel.Mode);
        _pinModeComboBox.SelectedItem = items.FirstOrDefault(i => i.Mode == _settings.Store.PStatePinMode) ?? items[0];
    }

    private void UpdatePinModeEnabled()
    {
        var id = (_pStateComboBox.SelectedItem as PStateItemViewModel)?.Id ?? GPUController.AutoPStateId;
        _pinModeComboBox.IsEnabled = id >= 0;
    }

    private async void DiscreteGPUManagementWindow_Loaded(object sender, RoutedEventArgs e)
    {
        _ = RefreshAppListAsync();

        if (await _gpuController.GetLastKnownStateAsync() is GPUState.Active or GPUState.Inactive or GPUState.MonitorConnected)
            await RefreshPStateOptionsAsync();
    }

    private void GpuController_Refreshed(object? sender, GPUStatus e) => _ = Dispatcher.InvokeAsync(() =>
    {
        if (_isClosed)
            return;

        if (e.State is GPUState.Active or GPUState.Inactive or GPUState.MonitorConnected)
            _ = RefreshPStateOptionsAsync();

        _ = RefreshAppListAsync();
    });

    private async Task RefreshPStateOptionsAsync()
    {
        if (_isClosed || _isRefreshingPStateOptions || _pStateComboBox.ItemsSource is List<PStateItemViewModel> { Count: > 1 })
            return;

        _isRefreshingPStateOptions = true;
        try
        {
            var supported = await Task.Run(_gpuController.GetSupportedPerformanceStates);
            if (_isClosed || supported.Count == 0)
                return;

            _isInitializing = true;
            try
            {
                InitializePStateOptions(supported);
            }
            finally
            {
                _isInitializing = false;
            }
        }
        finally
        {
            _isRefreshingPStateOptions = false;
        }
    }

    private bool _isRefreshing;

    private async Task RefreshAppListAsync()
    {
        if (_isRefreshing) return;
        _isRefreshing = true;

        try
        {
            var transientWakes = await _gpuController.GetTransientWakeProcessesAsync();

            var data = await Task.Run(() =>
            {
                var activeProcesses = _gpuController.AllActiveProcesses.ToList();
                var processInfos = activeProcesses.Select(p =>
                    {
                        try { return new { p.Id, Path = p.GetFileName() }; }
                        catch { return null; }
                    })
                    .Where(p => !string.IsNullOrEmpty(p?.Path))
                    .ToList();

                var wakeInfos = transientWakes
                    .Where(w => !string.IsNullOrEmpty(w.ExecutablePath))
                    .ToList();

                var hasMultipleGpus = Displays.HasMultipleGpus();

                var configuredApps = new List<string>();
                try
                {
                    configuredApps.AddRange(Registry.GetValueNames(GPUController.GPU_PREFERENCES_HIVE, GPUController.GPU_PREFERENCES_KEY));
                }
                catch (Exception ex)
                {
                    Log.Instance.Trace($"Failed to read registry preferences.", ex);
                }

                var allPaths = processInfos.Select(p => p!.Path!)
                    .Concat(wakeInfos.Select(w => w.ExecutablePath!))
                    .Concat(configuredApps.Where(Path.IsPathRooted))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                return new { processInfos, wakeInfos, hasMultipleGpus, allPaths };
            });

            var currentProcessPath = Process.GetCurrentProcess().MainModule?.FileName;

            foreach (var path in data.allPaths)
            {
                var isLLT = currentProcessPath != null && path.Equals(currentProcessPath, StringComparison.OrdinalIgnoreCase);

                var activeIds = data.processInfos.Where(p => p!.Path!.Equals(path, StringComparison.OrdinalIgnoreCase))
                    .Select(p => p!.Id).ToList();
                var wakeMatches = data.wakeInfos.Where(w => w.ExecutablePath!.Equals(path, StringComparison.OrdinalIgnoreCase)).ToList();

                var processIds = activeIds.Concat(wakeMatches.Select(w => w.ProcessId)).Distinct().ToList();
                var isActive = activeIds.Count > 0;
                var transientWakeCount = isActive ? 0 : wakeMatches.Sum(w => w.WakeCount);

                var preference = _gpuController.GetGpuPreference(path).ToString();

                var existing = _apps.FirstOrDefault(a => a.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    existing.ProcessIds = processIds;
                    existing.IsActive = isActive;
                    existing.TransientWakeCount = transientWakeCount;
                    existing.Preference = preference;
                    existing.IsLLT = isLLT;
                    existing.IsPreferenceEnabled = data.hasMultipleGpus && !isLLT;
                }
                else
                {
                    var icon = await Task.Run(() => ExtractIcon(path));
                    _apps.Add(new DiscreteGPUAppViewModel
                    {
                        Name = Path.GetFileNameWithoutExtension(path),
                        Path = path,
                        IsActive = isActive,
                        TransientWakeCount = transientWakeCount,
                        ProcessIds = processIds,
                        Preference = preference,
                        IsPreferenceEnabled = data.hasMultipleGpus && !isLLT,
                        IsLLT = isLLT,
                        Icon = icon
                    });
                }
            }

            var toRemove = _apps.Where(a => !data.allPaths.Contains(a.Path, StringComparer.OrdinalIgnoreCase)).ToList();
            foreach (var app in toRemove)
                _apps.Remove(app);
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to refresh app list.", ex);
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private void IntervalSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing) return;

        var seconds = (int)e.NewValue;
        _intervalText.Text = string.Format(Resource.Seconds, seconds);
        _settings.Store.GPUMonitoringInterval = seconds * 1000;
        _gpuController.Interval = _settings.Store.GPUMonitoringInterval;
        _settings.SynchronizeStore();
    }

    private void StartupDelaySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing) return;

        _startupDelayText.Text = string.Format(Resource.Seconds, Math.Round(e.NewValue, 1));
        _settings.Store.GPUMonitoringStartupDelay = (int)(e.NewValue * 1000);
        _settings.SynchronizeStore();
    }

    private void KillDelaySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing) return;

        _killDelayText.Text = string.Format(Resource.Seconds, Math.Round(e.NewValue, 1));
        _settings.Store.GPUKillProcessDelay = (int)(e.NewValue * 1000);
        _settings.SynchronizeStore();
    }

    private void KeepDgpuAwakeToggle_CheckedChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;

        _settings.Store.KeepDgpuAwake = _keepDgpuAwakeToggle.IsChecked == true;
        _settings.SynchronizeStore();
        
        _ = IoCContainer.Resolve<DgpuAwakeManager>().UpdateStateAsync();
    }

    private void PStateComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || _pStateComboBox.SelectedItem is not PStateItemViewModel item)
            return;

        UpdatePinModeEnabled();

        if (item.Id == _settings.Store.LockedPStateId)
            return;

        _ = NotifyPStateFailureAsync(_gpuController.SetPStateAsync(item.Id));
    }

    private void PinModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || _pinModeComboBox.SelectedItem is not PStatePinModeItemViewModel item)
            return;

        if (item.Mode == _settings.Store.PStatePinMode)
            return;

        _ = NotifyPStateFailureAsync(_gpuController.SetPStatePinModeAsync(item.Mode));
    }

    private static async Task NotifyPStateFailureAsync(Task<PStateApplyResult> apply)
    {
        if (await apply != PStateApplyResult.Failed)
            return;

        SnackbarHelper.Show(Resource.DiscreteGPUControl_PStateApplyFailedTitle,
            Resource.DiscreteGPUControl_PStateApplyFailedMessage,
            SnackbarType.Error);
    }


    private void PreferenceComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || _isRefreshing || sender is not ComboBox comboBox || comboBox.DataContext is not DiscreteGPUAppViewModel vm)
            return;

        if (!comboBox.IsLoaded || e.RemovedItems.Count == 0)
            return;

        if (e.AddedItems.Count == 0 || e.AddedItems[0] is not ComboBoxItem selectedItem || selectedItem.Tag is not string tag)
            return;

        var preference = tag switch
        {
            "Integrated" => GpuPreference.Integrated,
            "Discrete" => GpuPreference.Discrete,
            _ => GpuPreference.Default
        };

        try
        {
            if (!_gpuController.SetGpuPreference(vm.Path, preference))
                SnackbarHelper.Show(Resource.Error, Resource.SettingsPage_HWA_GPUPreference_Error_Message, SnackbarType.Error);
            else
                SnackbarHelper.Show(Resource.DiscreteGPUControl_Title, Resource.SettingsPage_RestartRequired_Message, SnackbarType.Success);

            _ = RefreshAppListAsync();
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to set GPU preference for {vm.Name}.", ex);
        }
    }

    private ImageSource? ExtractIcon(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (icon == null) return null;
            var imageSource = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            imageSource.Freeze();
            return imageSource;
        }
        catch { return null; }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        _gpuController.Refreshed -= GpuController_Refreshed;
        base.OnClosed(e);
    }

    private void KillProcessMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem menuItem && menuItem.CommandParameter is List<int> pids)
        {
            foreach (var pid in pids)
            {
                try
                {
                    var process = Process.GetProcessById(pid);
                    process.Kill(true);
                }
                catch (Exception ex)
                {
                    Log.Instance.Trace($"Failed to kill process {pid}.", ex);
                }
            }
            Task.Run(async () =>
            {
                await Task.Delay(_settings.Store.GPUKillProcessDelay);
                await _gpuController.RefreshNowAsync();
            });
        }
    }
}

public class DiscreteGPUAppViewModel : INotifyPropertyChanged
{
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    
    private bool _isPreferenceEnabled;
    public bool IsPreferenceEnabled
    {
        get => _isPreferenceEnabled;
        set
        {
            if (_isPreferenceEnabled == value) return;
            _isPreferenceEnabled = value;
            OnPropertyChanged();
        }
    }

    private bool _isLLT;
    public bool IsLLT
    {
        get => _isLLT;
        set
        {
            if (_isLLT == value) return;
            _isLLT = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanKill));
        }
    }

    private List<int> _processIds = [];
    public List<int> ProcessIds
    {
        get => _processIds;
        set
        {
            if (_processIds == value) return;
            _processIds = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanKill));
        }
    }
    public bool CanKill => (IsActive || IsTransientWake) && ProcessIds.Count > 0 && !IsLLT;

    private bool _isActive;
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Status));
            OnPropertyChanged(nameof(CanKill));
            OnPropertyChanged(nameof(IsTransientWake));
        }
    }

    private int _transientWakeCount;
    public int TransientWakeCount
    {
        get => _transientWakeCount;
        set
        {
            if (_transientWakeCount == value)
            {
                return;
            }

            _transientWakeCount = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsTransientWake));
            OnPropertyChanged(nameof(Status));
            OnPropertyChanged(nameof(CanKill));
        }
    }

    public bool IsTransientWake => !IsActive && TransientWakeCount > 0;

    private string _preference = "Default";
    public string Preference
    {
        get => _preference;
        set
        {
            if (_preference == value) return;
            _preference = value;
            OnPropertyChanged();
        }
    }

    public string Status => IsActive || IsTransientWake
        ? Resource.Active
        : Resource.Inactive;

    private ImageSource? _icon;
    public ImageSource? Icon
    {
        get => _icon;
        set
        {
            if (_icon == value) return;
            _icon = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? binding = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(binding));
}

public class PStateItemViewModel
{
    public int Id { get; set; }
    public string DisplayName { get; set; } = string.Empty;

    public override string ToString() => DisplayName;
}

public class PStatePinModeItemViewModel
{
    public PStatePinMode Mode { get; set; }
    public string DisplayName { get; set; } = string.Empty;

    public override string ToString() => DisplayName;
}


