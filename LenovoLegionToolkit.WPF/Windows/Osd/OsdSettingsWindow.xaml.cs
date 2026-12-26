using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Controllers.Sensors;
using LenovoLegionToolkit.Lib.Extensions;
using LenovoLegionToolkit.Lib.Messaging;
using LenovoLegionToolkit.Lib.Messaging.Messages;
using LenovoLegionToolkit.Lib.Settings;
using LenovoLegionToolkit.Lib.Utils;
using LenovoLegionToolkit.WPF.Extensions;
using LenovoLegionToolkit.WPF.Resources;

namespace LenovoLegionToolkit.WPF.Windows.Osd;

public class OsdItemGroup
{
    public string Header { get; set; } = string.Empty;
    public List<OsdItem> Items { get; set; } = new List<OsdItem>();
}

public partial class OsdSettingsWindow
{
    private readonly OsdSettings _OsdSettings = IoCContainer.Resolve<OsdSettings>();
    private readonly SensorsGroupController _controller = IoCContainer.Resolve<SensorsGroupController>();
    private readonly SensorsController _fanController = IoCContainer.Resolve<SensorsController>();
    private bool _isInitializing = true;

    public OsdSettingsWindow()
    {
        InitializeComponent();
        this.Loaded += OsdSettingsWindow_Loaded;
    }

    private async void OsdSettingsWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await _fanController.IsSupportedAsync();
        InitializeCheckboxes();

        _osdRefreshInterval.Value = _OsdSettings.Store.OsdRefreshInterval;
        _osdStyleComboBox.SelectedIndex = _OsdSettings.Store.SelectedStyleIndex;

        _osdOpacitySlider.Value = _OsdSettings.Store.BackgroundOpacity;
        _opacityValueText.Text = $"{(_OsdSettings.Store.BackgroundOpacity * 100):0}{Resource.Percent}";

        _osdFontSize.Value = _OsdSettings.Store.FontSize;

        _osdCornerRadiusTopSlider.Value = _OsdSettings.Store.CornerRadiusTop;
        _osdCornerRadiusBottomSlider.Value = _OsdSettings.Store.CornerRadiusBottom;
        _cornerRadiusValueText.Text = $"{_OsdSettings.Store.CornerRadiusTop} / {_OsdSettings.Store.CornerRadiusBottom}";

        _osdAlwaysOnTop.IsChecked = _OsdSettings.Store.AlwaysOnTop;
        _osdLockPosition.IsChecked = _OsdSettings.Store.IsLocked;

        try
        {
            var color = (Color)ColorConverter.ConvertFromString(_OsdSettings.Store.BackgroundColor);
            _osdBackgroundColorPicker.SelectedColor = color;
        }
        catch
        {
            _osdBackgroundColorPicker.SelectedColor = Color.FromRgb(0x1E, 0x1E, 0x1E);
        }

        _tempWarning.Value = _OsdSettings.Store.TempThresholdWarning;
        _tempCritical.Value = _OsdSettings.Store.TempThresholdCritical;
        _usageWarning.Value = _OsdSettings.Store.UsageThresholdWarning;
        _usageCritical.Value = _OsdSettings.Store.UsageThresholdCritical;
        _fpsCritical.Value = _OsdSettings.Store.FpsThresholdCritical;
        _lowFpsDelta.Value = _OsdSettings.Store.LowFpsDeltaThreshold;
        _osdSnapThreshold.Value = _OsdSettings.Store.SnapThreshold;

        _categoryColorPicker.SelectedColor = GetColorFromHex(_OsdSettings.Store.CategoryColor) ?? Colors.Transparent;
        _labelColorPicker.SelectedColor = GetColorFromHex(_OsdSettings.Store.LabelColor) ?? Colors.Transparent;
        _valueColorPicker.SelectedColor = GetColorFromHex(_OsdSettings.Store.ValueColor) ?? Colors.Transparent;
        _warningColorPicker.SelectedColor = GetColorFromHex(_OsdSettings.Store.WarningColor) ?? Colors.Transparent;
        _criticalColorPicker.SelectedColor = GetColorFromHex(_OsdSettings.Store.CriticalColor) ?? Colors.Transparent;

        _isInitializing = false;
    }

    private Color? GetColorFromHex(string? hex)
    {
        if (string.IsNullOrEmpty(hex)) return null;
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch { return null; }
    }

    private void InitializeCheckboxes()
    {
        _itemsStackPanel.Children.Clear();
        var groups = new List<OsdItemGroup>
        {
            new OsdItemGroup { Header = Resource.Osd_Game, Items =
                [OsdItem.Fps, OsdItem.LowFps, OsdItem.FrameTime]
            },
            new OsdItemGroup { Header = Resource.Osd_Cpu, Items =
                [
                    OsdItem.CpuUtilization, OsdItem.CpuFrequency,
                    OsdItem.CpuTemperature,
                    OsdItem.CpuPower, OsdItem.CpuVoltage,
                    OsdItem.CpuFan
                ]
            },
            new OsdItemGroup { Header = Resource.Osd_Gpu, Items =
                [
                    OsdItem.GpuUtilization, OsdItem.GpuFrequency,
                    OsdItem.GpuTemperature,
                    OsdItem.GpuVramUtilization, OsdItem.GpuVramTemperature,
                    OsdItem.GpuPower, OsdItem.GpuFan
                ]
            },
            new OsdItemGroup { Header = Resource.SensorsControl_MOBO_Title, Items =
                [
                    OsdItem.MemoryUtilization, OsdItem.MemoryTemperature,
                    OsdItem.Disk1Temperature, OsdItem.Disk2Temperature,
                    OsdItem.MotherboardTemperature, OsdItem.SystemFans
                ]
            }
        };

        var cpuGroup = groups[1];
        if (_controller.IsHybrid)
        {
            int baseFrequencyIndex = cpuGroup.Items.IndexOf(OsdItem.CpuFrequency);
            if (baseFrequencyIndex >= 0)
            {
                cpuGroup.Items.Insert(baseFrequencyIndex + 1, OsdItem.CpuPCoreFrequency);
                cpuGroup.Items.Insert(baseFrequencyIndex + 2, OsdItem.CpuECoreFrequency);
                cpuGroup.Items.Remove(OsdItem.CpuFrequency);
            }
        }

        var activeItems = new HashSet<OsdItem>(_OsdSettings.Store.Items);

        if (activeItems.Count == 0)
        {
            activeItems = new HashSet<OsdItem>(
                _OsdSettings.Store.Items.Cast<OsdItem>()
            );
        }

        bool isFirst = true;

        foreach (var group in groups)
        {
            var headerText = new TextBlock
            {
                Text = group.Header,
                Margin = new Thickness(0, isFirst ? 0 : 20, 0, 8),
                FontWeight = FontWeights.SemiBold,
                FontSize = 14,
                Foreground = (Brush)Application.Current.Resources["TextFillColorPrimaryBrush"]
            };

            _itemsStackPanel.Children.Add(headerText);
            isFirst = false;

            var stackPanel = new StackPanel
            {
                Margin = new Thickness(0, 0, 0, 0)
            };

            foreach (var item in group.Items)
            {
                if (item == OsdItem.SystemFans)
                {
                    foreach (var fan in _fanController.SystemFans)
                    {
                        var fanCheckBox = new CheckBox
                        {
                            Content = $"{Resource.SensorsControl_Fan_Title} {fan.DisplayNumber}",
                            Tag = fan.FanId,
                            IsChecked = activeItems.Contains(item) &&
                                (_OsdSettings.Store.VisibleSystemFanIds is not { } ids || ids.Contains(fan.FanId))
                        };
                        fanCheckBox.Checked += CheckBox_CheckedOrUnchecked;
                        fanCheckBox.Unchecked += CheckBox_CheckedOrUnchecked;
                        stackPanel.Children.Add(fanCheckBox);
                    }
                    continue;
                }

                var checkBox = new CheckBox
                {
                    Content = item.GetDisplayName(),
                    Tag = item,
                    IsChecked = activeItems.Contains(item)
                };
                checkBox.Checked += CheckBox_CheckedOrUnchecked;
                checkBox.Unchecked += CheckBox_CheckedOrUnchecked;

                stackPanel.Children.Add(checkBox);
            }

            _itemsStackPanel.Children.Add(stackPanel);
        }
    }

    private void CheckBox_CheckedOrUnchecked(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;

        var selectedItems = new List<OsdItem>();
        var selectedFanIds = new List<int>();
        var hasSystemFanCheckBoxes = false;

        foreach (var stackPanel in _itemsStackPanel.Children.OfType<StackPanel>())
        {
            foreach (var child in stackPanel.Children.OfType<CheckBox>())
            {
                if (child.Tag is int fanId)
                {
                    hasSystemFanCheckBoxes = true;

                    if (child.IsChecked == true)
                        selectedFanIds.Add(fanId);
                }

                if (child is { IsChecked: true, Tag: OsdItem item })
                {
                    selectedItems.Add(item);
                }
            }
        }

        if (selectedFanIds.Count > 0)
            selectedItems.Add(OsdItem.SystemFans);
        _OsdSettings.Store.VisibleSystemFanIds = hasSystemFanCheckBoxes ? selectedFanIds.ToArray() : null;
        _OsdSettings.Store.Items = selectedItems;
        _OsdSettings.SynchronizeStore();
        MessagingCenter.Publish(new OsdElementChangedMessage(selectedItems));

        App.Current.OsdWindow?.Dispatcher.BeginInvoke(new Action(() =>
        {
            (App.Current.OsdWindow as OsdWindowBase)?.SetWindowPosition();
        }), DispatcherPriority.Render);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OsdRefreshInterval_ValueChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || !IsLoaded)
            return;

        _OsdSettings.Store.OsdRefreshInterval = _osdRefreshInterval.Value ?? 1.0;
        _OsdSettings.SynchronizeStore();
    }

    private void StyleComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing || !IsLoaded)
            return;

        try
        {
            _OsdSettings.Store.SelectedStyleIndex = _osdStyleComboBox.SelectedIndex;
            _OsdSettings.SynchronizeStore();

            if (_OsdSettings.Store.ShowOsd && App.Current.OsdWindow != null)
            {
                var styleTypeMapping = new Dictionary<int, Type>
                {
                    [0] = typeof(OsdPanelWindow),
                    [1] = typeof(OsdBarWindow)
                };

                var constructorMapping = new Dictionary<int, Func<Window>>
                {
                    [0] = () => new OsdPanelWindow(),
                    [1] = () => new OsdBarWindow()
                };

                int selectedStyle = _OsdSettings.Store.SelectedStyleIndex;
                if (styleTypeMapping.TryGetValue(selectedStyle, out Type? targetType) &&
                    App.Current.OsdWindow.GetType() != targetType)
                {
                    App.Current.OsdWindow.Close();

                    if (constructorMapping.TryGetValue(selectedStyle, out Func<Window>? constructor))
                    {
                        App.Current.OsdWindow = constructor();
                        App.Current.OsdWindow.Show();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"StyleComboBox_SelectionChanged error: {ex.Message}");

            _isInitializing = true;
            _osdStyleComboBox.SelectedIndex = _OsdSettings.Store.SelectedStyleIndex;
            _isInitializing = false;
        }
    }

    private void OsdOpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing || !IsLoaded)
            return;

        _OsdSettings.Store.BackgroundOpacity = _osdOpacitySlider.Value;
        _opacityValueText.Text = $"{(_osdOpacitySlider.Value * 100):0}{Resource.Percent}";
        _OsdSettings.SynchronizeStore();
        MessagingCenter.Publish(new OsdAppearanceChangedMessage());
    }

    private void OsdBackgroundColorPicker_ColorChangedDelayed(object? sender, EventArgs e)
    {
        if (_isInitializing || !IsLoaded)
            return;

        var color = _osdBackgroundColorPicker.SelectedColor;
        _OsdSettings.Store.BackgroundColor = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        _OsdSettings.SynchronizeStore();
        MessagingCenter.Publish(new OsdAppearanceChangedMessage());
    }

    private void OsdSnapThreshold_ValueChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || !IsLoaded) return;
        _OsdSettings.Store.SnapThreshold = (int)(_osdSnapThreshold.Value ?? 20);
        _OsdSettings.SynchronizeStore();
    }

    private void OsdFontSize_ValueChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || !IsLoaded)
            return;

        _OsdSettings.Store.FontSize = (int)(_osdFontSize.Value ?? 12);
        _OsdSettings.SynchronizeStore();
        MessagingCenter.Publish(new OsdAppearanceChangedMessage());

        App.Current.OsdWindow?.Dispatcher.BeginInvoke(new Action(() =>
        {
            (App.Current.OsdWindow as OsdWindowBase)?.SetWindowPosition();
        }), DispatcherPriority.Render);
    }

    private void OsdCornerRadiusTopSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing || !IsLoaded)
            return;

        _OsdSettings.Store.CornerRadiusTop = (int)_osdCornerRadiusTopSlider.Value;
        _cornerRadiusValueText.Text = $"{(int)_osdCornerRadiusTopSlider.Value} / {(int)_osdCornerRadiusBottomSlider.Value}";
        _OsdSettings.SynchronizeStore();
        MessagingCenter.Publish(new OsdAppearanceChangedMessage());
    }

    private void OsdCornerRadiusBottomSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing || !IsLoaded)
            return;

        _OsdSettings.Store.CornerRadiusBottom = (int)_osdCornerRadiusBottomSlider.Value;
        _cornerRadiusValueText.Text = $"{(int)_osdCornerRadiusTopSlider.Value} / {(int)_osdCornerRadiusBottomSlider.Value}";
        _OsdSettings.SynchronizeStore();
        MessagingCenter.Publish(new OsdAppearanceChangedMessage());
    }

    private void OsdAlwaysOnTop_CheckedOrUnchecked(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || !IsLoaded)
            return;

        _OsdSettings.Store.AlwaysOnTop = _osdAlwaysOnTop.IsChecked == true;
        _OsdSettings.SynchronizeStore();
        MessagingCenter.Publish(new OsdAppearanceChangedMessage());
    }

    private void OsdLockPosition_CheckedOrUnchecked(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || !IsLoaded)
            return;

        _OsdSettings.Store.IsLocked = _osdLockPosition.IsChecked ?? false;
        _OsdSettings.SynchronizeStore();
        MessagingCenter.Publish(new OsdAppearanceChangedMessage());
    }

    private void ResetPositionButton_Click(object sender, RoutedEventArgs e)
    {
        _OsdSettings.Store.PanelPosition = null;
        _OsdSettings.Store.BarPosition = null;
        _OsdSettings.SynchronizeStore();
        MessagingCenter.Publish(new OsdAppearanceChangedMessage());
    }

    private void Threshold_ValueChanged(object sender, RoutedEventArgs e)
    {
        if (_isInitializing || !IsLoaded) return;

        _OsdSettings.Store.TempThresholdWarning = (int)(_tempWarning.Value ?? 75);
        _OsdSettings.Store.TempThresholdCritical = (int)(_tempCritical.Value ?? 90);
        _OsdSettings.Store.UsageThresholdWarning = (int)(_usageWarning.Value ?? 70);
        _OsdSettings.Store.UsageThresholdCritical = (int)(_usageCritical.Value ?? 90);
        _OsdSettings.Store.FpsThresholdCritical = (int)(_fpsCritical.Value ?? 30);
        _OsdSettings.Store.LowFpsDeltaThreshold = (int)(_lowFpsDelta.Value ?? 30);

        _OsdSettings.SynchronizeStore();
        MessagingCenter.Publish(new OsdAppearanceChangedMessage());
    }

    private void ColorPicker_ColorChangedDelayed(object? sender, EventArgs e)
    {
        if (_isInitializing || !IsLoaded) return;

        _OsdSettings.Store.CategoryColor = $"#{_categoryColorPicker.SelectedColor.R:X2}{_categoryColorPicker.SelectedColor.G:X2}{_categoryColorPicker.SelectedColor.B:X2}";
        _OsdSettings.Store.LabelColor = $"#{_labelColorPicker.SelectedColor.R:X2}{_labelColorPicker.SelectedColor.G:X2}{_labelColorPicker.SelectedColor.B:X2}";
        _OsdSettings.Store.ValueColor = $"#{_valueColorPicker.SelectedColor.R:X2}{_valueColorPicker.SelectedColor.G:X2}{_valueColorPicker.SelectedColor.B:X2}";
        _OsdSettings.Store.WarningColor = $"#{_warningColorPicker.SelectedColor.R:X2}{_warningColorPicker.SelectedColor.G:X2}{_warningColorPicker.SelectedColor.B:X2}";
        _OsdSettings.Store.CriticalColor = $"#{_criticalColorPicker.SelectedColor.R:X2}{_criticalColorPicker.SelectedColor.G:X2}{_criticalColorPicker.SelectedColor.B:X2}";

        _OsdSettings.SynchronizeStore();
        MessagingCenter.Publish(new OsdAppearanceChangedMessage());
    }

}
