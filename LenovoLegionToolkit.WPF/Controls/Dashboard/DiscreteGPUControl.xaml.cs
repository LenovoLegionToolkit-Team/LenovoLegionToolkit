using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls.Primitives;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers;
using LenovoLegionToolkit.Lib.Listeners;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.Lib.Utils;
using LenovoLegionToolkit.WPF.Resources;
using LenovoLegionToolkit.WPF.Windows.Dashboard;

namespace LenovoLegionToolkit.WPF.Controls.Dashboard;

public partial class DiscreteGPUControl
{
    private readonly GPUController _gpuController = IoCContainer.Resolve<GPUController>();
    private readonly ApplicationSettings _settings = IoCContainer.Resolve<ApplicationSettings>();
    private readonly NativeWindowsMessageListener _nativeWindowsMessageListener = IoCContainer.Resolve<NativeWindowsMessageListener>();

    private long _displayDeviceVersion;

    public DiscreteGPUControl()
    {
        InitializeComponent();

        _gpuController.Refreshed += GpuController_Refreshed;
        _nativeWindowsMessageListener.Changed += NativeWindowsMessageListener_Changed;

        IsVisibleChanged += DiscreteGPUControl_IsVisibleChanged;
    }

    protected override void OnFinishedLoading() { }

    protected override async Task OnRefreshAsync()
    {
        if (!IsVisible || Window.GetWindow(this)?.WindowState == WindowState.Minimized)
            return;

        var version = _displayDeviceVersion;
        var isSupported = await Task.Run(_gpuController.IsSupported);
        if (version != _displayDeviceVersion)
            return;

        if (!IsVisible || Window.GetWindow(this)?.WindowState == WindowState.Minimized)
            return;

        if (!isSupported)
            throw new InvalidOperationException("Unsupported operation");

        _gpuController.Interval = _settings.Store.GPUMonitoringInterval;
        await _gpuController.StartAsync();
    }

    private async void NativeWindowsMessageListener_Changed(object? sender, NativeWindowsMessageListener.ChangedEventArgs e)
    {
        if (e.Message != NativeWindowsMessage.DisplayDeviceChanged)
            return;

        _displayDeviceVersion++;
        if (Window.GetWindow(this)?.WindowState == WindowState.Minimized)
            return;

        Visibility = Visibility.Visible;
        await RefreshAsync();
    }

    private async void DiscreteGPUControl_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
            return;

        _content.Visibility = Visibility.Hidden;

        if (!_settings.Store.GameDetection.UseDiscreteGPU)
            await _gpuController.StopAsync();
    }

    private void GpuController_Refreshed(object? sender, GPUStatus e) => _ = Dispatcher.InvokeAsync(() => UpdateGpuStatus(e));

    private async Task HideIfGpuStillMissingAsync()
    {
        var version = _displayDeviceVersion;
        var isSupported = await Task.Run(_gpuController.IsSupported);
        if (version == _displayDeviceVersion && IsVisible && !isSupported)
        {
            Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateGpuStatus(GPUStatus e)
    {
        if (!IsVisible)
            return;

        if (e.State == GPUState.NvidiaGpuNotFound)
        {
            _ = HideIfGpuStillMissingAsync();
            return;
        }

        var tooltipStringBuilder = new StringBuilder(Resource.DiscreteGPUControl_PerformanceState);
        tooltipStringBuilder.AppendLine().Append(" · ").Append(e.PerformanceState ?? Resource.DiscreteGPUControl_PerformanceState_Unknown);

        if (e.State is GPUState.MonitorConnected)
            tooltipStringBuilder.AppendLine().AppendLine().Append(Resource.DiscreteGPUControl_MonitorConnected);

        if (e.State is GPUState.Unknown)
        {
            _discreteGPUStatusActiveIndicator.Visibility = Visibility.Collapsed;
            _discreteGPUStatusInactiveIndicator.Visibility = Visibility.Collapsed;
            _discreteGPUStatusPoweredOffIndicator.Visibility = Visibility.Collapsed;
            _discreteGPUStatusDescription.Text = e.PerformanceState ?? "-";
            _gpuInfoButton.ToolTip = tooltipStringBuilder.ToString();
            _gpuInfoButton.IsEnabled = false;
        }
        else if (e.State is GPUState.Active or GPUState.MonitorConnected)
        {
            var processesStringBuilder = new StringBuilder();

            if (e.ProcessCount > 0)
            {
                AppendProcessList(processesStringBuilder, Resource.DiscreteGPUControl_Processes, e.Processes);
            }
            else
            {
                processesStringBuilder.Append(Resource.DiscreteGPUControl_NoProcesses);
            }

            _discreteGPUStatusActiveIndicator.Visibility = Visibility.Visible;
            _discreteGPUStatusInactiveIndicator.Visibility = Visibility.Collapsed;
            _discreteGPUStatusPoweredOffIndicator.Visibility = Visibility.Collapsed;
            _discreteGPUStatusDescription.Text = e.PerformanceStateId is { } pState
                ? $"{Resource.Active} (P{(uint)pState})"
                : Resource.Active;
            tooltipStringBuilder.AppendLine().AppendLine().Append(processesStringBuilder);
            if (!string.IsNullOrEmpty(e.SleepBlockerReason))
            {
                tooltipStringBuilder.AppendLine().AppendLine().Append(e.SleepBlockerReason);
            }
            _gpuInfoButton.ToolTip = tooltipStringBuilder.ToString();
            _gpuInfoButton.IsEnabled = true;
        }
        else if (e.State is GPUState.PoweredOff)
        {
            _discreteGPUStatusActiveIndicator.Visibility = Visibility.Collapsed;
            _discreteGPUStatusInactiveIndicator.Visibility = Visibility.Collapsed;
            _discreteGPUStatusPoweredOffIndicator.Visibility = Visibility.Visible;
            _discreteGPUStatusDescription.Text = Resource.PoweredOff;
            if (!string.IsNullOrEmpty(e.SleepBlockerReason))
            {
                tooltipStringBuilder.AppendLine().AppendLine().Append(e.SleepBlockerReason);
            }
            _gpuInfoButton.ToolTip = tooltipStringBuilder.ToString();
            _gpuInfoButton.IsEnabled = true;
        }
        else
        {
            _discreteGPUStatusActiveIndicator.Visibility = Visibility.Collapsed;
            _discreteGPUStatusInactiveIndicator.Visibility = Visibility.Visible;
            _discreteGPUStatusPoweredOffIndicator.Visibility = Visibility.Collapsed;
            _discreteGPUStatusDescription.Text = e.PerformanceStateId is { } pState
                ? $"{Resource.Inactive} (P{(uint)pState})"
                : Resource.Inactive;
            if (e.SystemProcesses.Count > 0)
            {
                var systemProcessesBuilder = new StringBuilder();
                AppendProcessList(systemProcessesBuilder, Resource.DiscreteGPUControl_SystemProcesses, e.SystemProcesses);
                tooltipStringBuilder.AppendLine().AppendLine().Append(systemProcessesBuilder);
            }
            if (!string.IsNullOrEmpty(e.SleepBlockerReason))
            {
                tooltipStringBuilder.AppendLine().AppendLine().Append(e.SleepBlockerReason);
            }
            _gpuInfoButton.ToolTip = tooltipStringBuilder.ToString();
            _gpuInfoButton.IsEnabled = true;
        }

        _deactivateGPUButton.IsEnabled = e.State is GPUState.Active or GPUState.Inactive;
        _killAppsMenuItem.IsEnabled = e.State is GPUState.Active;
        _restartGPUMenuItem.IsEnabled = e.State is GPUState.Active or GPUState.Inactive;

        if (e.State is GPUState.Active or GPUState.Inactive)
        {
            _deactivateGPUButtonText.SetResourceReference(ForegroundProperty, "TextOnAccentFillColorPrimaryBrush");
            _deactivateGPUButtonIcon.SetResourceReference(ForegroundProperty, "TextOnAccentFillColorPrimaryBrush");
        }
        else
        {
            _deactivateGPUButtonText.SetResourceReference(ForegroundProperty, "TextFillColorDisabledBrush");
            _deactivateGPUButtonIcon.SetResourceReference(ForegroundProperty, "TextFillColorDisabledBrush");
        }

        _content.Visibility = Visibility.Visible;
    }

    private static void AppendProcessList(StringBuilder sb, string header, IEnumerable<Process> processes)
    {
        sb.Append(header);

        var names = processes
            .Select(p =>
            {
                try { return p.ProcessName; }
                catch { return null; }
            })
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase);

        foreach (var name in names)
        {
            sb.AppendLine().Append(" · ").Append(name);
        }
    }

    private void DeactivateGPUButton_Click(object sender, RoutedEventArgs e)
    {
        if (_deactivateGPUButton.ContextMenu is null)
            return;

        _deactivateGPUButton.ContextMenu.PlacementTarget = _deactivateGPUButton;
        _deactivateGPUButton.ContextMenu.Placement = PlacementMode.Bottom;
        _deactivateGPUButton.ContextMenu.IsOpen = true;
    }

    private async void KillAppsMenuItem_Click(object sender, RoutedEventArgs e)
    {
        _deactivateGPUButton.IsEnabled = false;
        await _gpuController.KillGPUProcessesAsync();
    }

    private async void RestartGPUMenuItem_Click(object sender, RoutedEventArgs e)
    {
        _deactivateGPUButton.IsEnabled = false;
        await _gpuController.RestartGPUAsync();
    }

    private void GpuInfoButton_Click(object sender, RoutedEventArgs e)
    {
        var window = new DiscreteGPUManagementWindow
        {
            Owner = Window.GetWindow(this)
        };
        window.ShowDialog();
    }
}
