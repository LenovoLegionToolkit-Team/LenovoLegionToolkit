using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using LenovoLegionToolkit.Lib;
using LenovoLegionToolkit.Lib.Features;
using LenovoLegionToolkit.Lib.Utils;
using LenovoLegionToolkit.WPF.Resources;
using LenovoLegionToolkit.WPF.Utils;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using NumberBox = Wpf.Ui.Controls.NumberBox;
using TextBlock = System.Windows.Controls.TextBlock;

namespace LenovoLegionToolkit.WPF.Pages;

public partial class BiosSettingsPage
{
    private sealed class SettingRow
    {
        public required DirectBiosSettingItem Item { get; init; }
        public required Border Card { get; init; }
        public required Ellipse ModifiedDot { get; init; }
        public required FrameworkElement Editor { get; init; }
        public required Action<int?> RefreshValue { get; init; }
    }

    private readonly DirectBiosFeature _feature = IoCContainer.Resolve<DirectBiosFeature>();
    private readonly Dictionary<int, SettingRow> _rows = [];
    private readonly Dictionary<int, int> _pendingChanges = [];
    private bool _hasAppliedRebootPending;
    private bool _isUpdatingControls;

    public BiosSettingsPage()
    {
        InitializeComponent();
        Loaded += BiosSettingsPage_Loaded;
    }

    public static Task<bool> IsSupportedAsync() => IoCContainer.Resolve<DirectBiosFeature>().IsSupportedAsync();

    private async void BiosSettingsPage_Loaded(object sender, RoutedEventArgs e)
    {
        await LoadSettingsAsync();
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await LoadSettingsAsync();
    }

    private void DiscardButton_Click(object sender, RoutedEventArgs e)
    {
        _pendingChanges.Clear();
        _isUpdatingControls = true;

        try
        {
            foreach (var row in _rows.Values)
            {
                row.RefreshValue(row.Item.CurrentValue);
            }
        }
        finally
        {
            _isUpdatingControls = false;
        }

        UpdatePendingAndDependencies();
    }

    private async void ApplyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingChanges.Count == 0)
        {
            return;
        }

        var requiresReboot = _pendingChanges.Keys.Any(id => _rows.TryGetValue(id, out var row) && row.Item.Setting.RebootFlag != 0);
        var confirmMessage = string.Format(
            requiresReboot ? Resource.BiosSettingsPage_ApplyConfirm_Reboot_Message : Resource.BiosSettingsPage_ApplyConfirm_Message,
            _pendingChanges.Count);

        _pendingBar.IsEnabled = false;
        _settingsPanel.IsEnabled = false;
        _refreshButton.IsEnabled = false;

        try
        {
            var confirmed = await MessageBoxHelper.ShowAsync(this, Resource.BiosSettingsPage_Title, confirmMessage, Resource.Apply, Resource.Cancel);
            if (!confirmed)
            {
                return;
            }

            var changesToApply = BuildOrderedPendingChanges();
            var result = await _feature.ApplySettingsAsync(changesToApply);

            if (result.Errors.Count == 0)
            {
                if (requiresReboot)
                {
                    _hasAppliedRebootPending = true;
                }

                SnackbarHelper.Show(Resource.BiosSettingsPage_Title, Resource.BiosSettingsPage_ApplySuccess_Message, SnackbarType.Success);
            }
            else
            {
                if (result.Succeeded > 0 && changesToApply.Keys.Any(id => !result.Errors.ContainsKey(id) && _rows.TryGetValue(id, out var row) && row.Item.Setting.RebootFlag != 0))
                {
                    _hasAppliedRebootPending = true;
                }

                var firstError = result.Errors.First();
                var name = _rows.TryGetValue(firstError.Key, out var r) ? r.Item.Setting.Name : $"0x{firstError.Key:X8}";
                SnackbarHelper.Show(
                    Resource.BiosSettingsPage_Title,
                    string.Format(Resource.BiosSettingsPage_ApplyPartialFailure_Message, result.Succeeded, result.Errors.Count, name, firstError.Value),
                    SnackbarType.Warning);
            }

            await LoadSettingsAsync();
        }
        finally
        {
            _pendingBar.IsEnabled = true;
            _settingsPanel.IsEnabled = true;
            _refreshButton.IsEnabled = true;
        }
    }

    private async Task LoadSettingsAsync()
    {
        _loadingRing.Visibility = Visibility.Visible;
        _statusTextBlock.Visibility = Visibility.Collapsed;
        _settingsPanel.Children.Clear();
        _rows.Clear();
        _pendingChanges.Clear();
        _refreshButton.IsEnabled = false;

        try
        {
            var items = await _feature.GetSettingsAsync();
            if (items.Count == 0)
            {
                _statusTextBlock.Text = Resource.BiosSettingsPage_Empty_Message;
                _statusTextBlock.Visibility = Visibility.Visible;
                UpdatePendingAndDependencies();
                return;
            }

            BuildSettingsList(items);
            UpdatePendingAndDependencies();
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to load DirectBIOS settings.", ex);
            _statusTextBlock.Text = string.Format(Resource.BiosSettingsPage_LoadFailed_Message, ex.Message);
            _statusTextBlock.Visibility = Visibility.Visible;
            UpdatePendingAndDependencies();
        }
        finally
        {
            _loadingRing.Visibility = Visibility.Collapsed;
            _refreshButton.IsEnabled = true;
        }
    }

    private void BuildSettingsList(IReadOnlyList<DirectBiosSettingItem> items)
    {
        var hasCategories = items.Any(i => !string.IsNullOrWhiteSpace(i.Setting.BiosCategory));

        if (!hasCategories)
        {
            BuildCategoryItems(items);
            return;
        }

        var groups = items
            .GroupBy(i => string.IsNullOrWhiteSpace(i.Setting.BiosCategory) ? Resource.BiosSettingsPage_Category_Other : i.Setting.BiosCategory!)
            .OrderBy(g => g.Min(i => i.Setting.BiosCategoryValue ?? int.MaxValue))
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

        foreach (var group in groups)
        {
            var header = new TextBlock
            {
                Text = group.Key,
                Margin = new Thickness(4, _settingsPanel.Children.Count == 0 ? 0 : 16, 0, 8),
                FontSize = 13,
                FontWeight = FontWeights.Medium
            };
            header.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            _settingsPanel.Children.Add(header);

            BuildCategoryItems(group.ToList());
        }
    }

    private void BuildCategoryItems(IReadOnlyList<DirectBiosSettingItem> items)
    {
        var itemIds = items.Select(i => i.Setting.SetupId).ToHashSet();
        var childrenByParent = items
            .Where(i => i.Setting.DependOnId != 0 && itemIds.Contains(i.Setting.DependOnId))
            .GroupBy(i => i.Setting.DependOnId)
            .ToDictionary(g => g.Key, g => g.ToList());
        var renderedIds = new HashSet<int>();

        void AddSettingWithChildren(Panel parentPanel, DirectBiosSettingItem item)
        {
            if (!renderedIds.Add(item.Setting.SetupId))
            {
                return;
            }

            var row = CreateSettingRow(item);
            _rows[item.Setting.SetupId] = row;
            parentPanel.Children.Add(row.Card);

            if (!childrenByParent.TryGetValue(item.Setting.SetupId, out var children))
            {
                return;
            }

            var unrenderedChildren = children.Where(c => !renderedIds.Contains(c.Setting.SetupId)).ToList();
            if (unrenderedChildren.Count == 0)
            {
                return;
            }

            var childContainer = new Grid
            {
                Margin = new Thickness(0, 0, 0, 8)
            };
            childContainer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
            childContainer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var connector = new Rectangle
            {
                Width = 1,
                Margin = new Thickness(12, 0, 0, 8),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            connector.SetResourceReference(Shape.FillProperty, "ControlStrokeColorDefaultBrush");
            Grid.SetColumn(connector, 0);
            childContainer.Children.Add(connector);

            var childStack = new StackPanel();
            foreach (var child in unrenderedChildren)
            {
                AddSettingWithChildren(childStack, child);
            }

            Grid.SetColumn(childStack, 1);
            childContainer.Children.Add(childStack);
            parentPanel.Children.Add(childContainer);
        }

        foreach (var item in items)
        {
            if (item.Setting.DependOnId != 0 && itemIds.Contains(item.Setting.DependOnId))
            {
                continue;
            }

            AddSettingWithChildren(_settingsPanel, item);
        }

        foreach (var item in items)
        {
            if (!renderedIds.Contains(item.Setting.SetupId))
            {
                AddSettingWithChildren(_settingsPanel, item);
            }
        }
    }

    private SettingRow CreateSettingRow(DirectBiosSettingItem item)
    {
        var setting = item.Setting;

        var card = new Border
        {
            Margin = new Thickness(0, 0, 0, 8),
            Padding = new Thickness(20, 14, 20, 14),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1)
        };
        card.SetResourceReference(Border.BackgroundProperty, "ControlFillColorDefaultBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "ControlElevationBorderBrush");

        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var infoStack = new StackPanel
        {
            Margin = new Thickness(0, 0, 20, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        var titleStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var modifiedDot = new Ellipse
        {
            Width = 7,
            Height = 7,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        modifiedDot.SetResourceReference(Shape.FillProperty, "SystemAccentColorBrush");
        titleStack.Children.Add(modifiedDot);

        var titleBlock = new TextBlock
        {
            Text = setting.Name,
            FontSize = 14,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        titleStack.Children.Add(titleBlock);

        infoStack.Children.Add(titleStack);

        if (!string.IsNullOrWhiteSpace(setting.Help))
        {
            var helpBlock = new TextBlock
            {
                Text = setting.Help.Trim(),
                Margin = new Thickness(0, 3, 0, 0),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            };
            helpBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            infoStack.Children.Add(helpBlock);
        }

        Grid.SetColumn(infoStack, 0);
        layout.Children.Add(infoStack);

        var (editor, refreshValue) = CreateEditor(item);
        editor.VerticalAlignment = VerticalAlignment.Center;
        editor.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(editor, 1);
        layout.Children.Add(editor);

        card.Child = layout;

        return new SettingRow
        {
            Item = item,
            Card = card,
            ModifiedDot = modifiedDot,
            Editor = editor,
            RefreshValue = refreshValue
        };
    }

    private (FrameworkElement Element, Action<int?> RefreshValue) CreateEditor(DirectBiosSettingItem item)
    {
        var setting = item.Setting;

        if (!item.CurrentValue.HasValue)
        {
            return (new TextBlock
            {
                Text = Resource.BiosSettingsPage_Unavailable,
                FontSize = 12
            }, _ => { });
        }

        if (IsRangeSetting(setting))
        {
            return CreateRangeEditor(item);
        }

        if (setting.DiscreteData == DirectBiosDiscreteData.Switch && TryResolveSwitchOptions(setting.Options, out var offOption, out var onOption))
        {
            return CreateSwitchEditor(item, offOption, onOption);
        }

        return CreateSelectEditor(item);
    }

    private (FrameworkElement, Action<int?>) CreateRangeEditor(DirectBiosSettingItem item)
    {
        var setting = item.Setting;
        var step = setting.Step > 0 ? setting.Step : 1;

        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var minLabel = new TextBlock
        {
            Text = setting.MinValue.ToString(),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12
        };
        minLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");

        var slider = new Slider
        {
            Width = 180,
            Minimum = setting.MinValue,
            Maximum = setting.MaxValue,
            TickFrequency = step,
            IsSnapToTickEnabled = true,
            VerticalAlignment = VerticalAlignment.Center
        };

        var maxLabel = new TextBlock
        {
            Text = setting.MaxValue.ToString(),
            Margin = new Thickness(8, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12
        };
        maxLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");

        var numberBox = new NumberBox
        {
            Width = 96,
            Minimum = setting.MinValue,
            Maximum = setting.MaxValue,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden,
            MaxDecimalPlaces = 0,
            ClearButtonEnabled = false,
            VerticalAlignment = VerticalAlignment.Center
        };

        void SetVisualValue(int? value)
        {
            var clamped = Math.Clamp(value ?? setting.MinValue, setting.MinValue, setting.MaxValue);
            slider.Value = clamped;
            numberBox.Value = clamped;
        }

        _isUpdatingControls = true;
        SetVisualValue(item.CurrentValue);
        _isUpdatingControls = false;

        slider.ValueChanged += (_, _) =>
        {
            if (_isUpdatingControls)
            {
                return;
            }

            var val = (int)Math.Round(slider.Value);
            _isUpdatingControls = true;
            numberBox.Value = val;
            _isUpdatingControls = false;
            RecordPendingChange(item, val);
        };

        numberBox.ValueChanged += (_, _) =>
        {
            if (_isUpdatingControls || !numberBox.Value.HasValue || double.IsNaN(numberBox.Value.Value))
            {
                return;
            }

            var val = Math.Clamp((int)Math.Round(numberBox.Value.Value), setting.MinValue, setting.MaxValue);
            _isUpdatingControls = true;
            slider.Value = val;
            if (numberBox.Value.Value != val)
            {
                numberBox.Value = val;
            }
            _isUpdatingControls = false;
            RecordPendingChange(item, val);
        };

        panel.Children.Add(minLabel);
        panel.Children.Add(slider);
        panel.Children.Add(maxLabel);
        panel.Children.Add(numberBox);

        return (panel, SetVisualValue);
    }

    private (FrameworkElement, Action<int?>) CreateSwitchEditor(DirectBiosSettingItem item, DirectBiosOption offOption, DirectBiosOption onOption)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var label = new TextBlock
        {
            Margin = new Thickness(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 13
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");

        var toggle = new ToggleSwitch
        {
            VerticalAlignment = VerticalAlignment.Center
        };

        void SetVisualValue(int? value)
        {
            var isOn = value == onOption.Value;
            toggle.IsChecked = isOn;
            label.Text = isOn ? onOption.Name : offOption.Name;
            toggle.ToolTip = isOn ? NullIfBlank(onOption.Help) : NullIfBlank(offOption.Help);
        }

        _isUpdatingControls = true;
        SetVisualValue(item.CurrentValue);
        _isUpdatingControls = false;

        toggle.Checked += (_, _) =>
        {
            if (_isUpdatingControls)
            {
                return;
            }

            label.Text = onOption.Name;
            toggle.ToolTip = NullIfBlank(onOption.Help);
            RecordPendingChange(item, onOption.Value);
        };

        toggle.Unchecked += (_, _) =>
        {
            if (_isUpdatingControls)
            {
                return;
            }

            label.Text = offOption.Name;
            toggle.ToolTip = NullIfBlank(offOption.Help);
            RecordPendingChange(item, offOption.Value);
        };

        panel.Children.Add(label);
        panel.Children.Add(toggle);

        return (panel, SetVisualValue);
    }

    private (FrameworkElement, Action<int?>) CreateSelectEditor(DirectBiosSettingItem item)
    {
        var options = item.Setting.Options.ToList();
        if (item.CurrentValue.HasValue && options.All(o => o.Value != item.CurrentValue.Value))
        {
            options.Add(new DirectBiosOption(item.CurrentValue.Value.ToString(), string.Empty, item.CurrentValue.Value));
        }

        var comboBox = new ComboBox
        {
            MinWidth = 180,
            VerticalAlignment = VerticalAlignment.Center
        };

        foreach (var option in options)
        {
            var cbItem = new ComboBoxItem
            {
                Content = option.Name,
                Tag = option.Value,
                ToolTip = NullIfBlank(option.Help)
            };
            comboBox.Items.Add(cbItem);
        }

        void SetVisualValue(int? value)
        {
            comboBox.SelectedItem = comboBox.Items
                .OfType<ComboBoxItem>()
                .FirstOrDefault(i => i.Tag is int tag && tag == value);
        }

        _isUpdatingControls = true;
        SetVisualValue(item.CurrentValue);
        _isUpdatingControls = false;

        comboBox.SelectionChanged += (_, _) =>
        {
            if (_isUpdatingControls)
            {
                return;
            }

            if (comboBox.SelectedItem is ComboBoxItem { Tag: int val })
            {
                RecordPendingChange(item, val);
            }
        };

        return (comboBox, SetVisualValue);
    }

    private void RecordPendingChange(DirectBiosSettingItem item, int newValue)
    {
        if (item.CurrentValue == newValue)
        {
            _pendingChanges.Remove(item.Setting.SetupId);
        }
        else
        {
            _pendingChanges[item.Setting.SetupId] = newValue;
        }

        UpdatePendingAndDependencies();
    }

    private void UpdatePendingAndDependencies()
    {
        var enabledById = new Dictionary<int, bool>(_rows.Count);
        bool removedPending;

        do
        {
            removedPending = false;
            enabledById.Clear();

            foreach (var row in _rows.Values)
            {
                enabledById[row.Item.Setting.SetupId] = IsRowEnabled(row);
            }

            foreach (var row in _rows.Values)
            {
                var id = row.Item.Setting.SetupId;
                if (!enabledById[id] && _pendingChanges.Remove(id))
                {
                    _isUpdatingControls = true;
                    try
                    {
                        row.RefreshValue(row.Item.CurrentValue);
                    }
                    finally
                    {
                        _isUpdatingControls = false;
                    }

                    removedPending = true;
                }
            }
        }
        while (removedPending);

        foreach (var row in _rows.Values)
        {
            var id = row.Item.Setting.SetupId;
            var isModified = _pendingChanges.ContainsKey(id);
            var enabled = enabledById[id];

            row.ModifiedDot.Visibility = isModified ? Visibility.Visible : Visibility.Collapsed;
            row.Editor.IsEnabled = enabled;
            row.Card.Opacity = enabled ? 1.0 : 0.6;
        }

        var count = _pendingChanges.Count;
        _pendingBar.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _pendingCountTextBlock.Text = string.Format(Resource.BiosSettingsPage_PendingChanges, count);

        var showReboot = _hasAppliedRebootPending
            || _pendingChanges.Keys.Any(id => _rows.TryGetValue(id, out var row) && row.Item.Setting.RebootFlag != 0);
        _rebootInfoBar.IsOpen = showReboot;
        _rebootInfoBar.Visibility = showReboot ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool IsRowEnabled(SettingRow row, HashSet<int>? visiting = null)
    {
        if (!row.Item.CurrentValue.HasValue)
        {
            return false;
        }

        var dependOnId = row.Item.Setting.DependOnId;
        if (dependOnId == 0)
        {
            return true;
        }

        visiting ??= [];
        if (!visiting.Add(row.Item.Setting.SetupId))
        {
            return false;
        }

        if (!_rows.TryGetValue(dependOnId, out var parentRow) || !IsRowEnabled(parentRow, visiting))
        {
            return false;
        }

        var effectiveParentValue = _pendingChanges.TryGetValue(parentRow.Item.Setting.SetupId, out var pendingVal)
            ? pendingVal
            : parentRow.Item.CurrentValue;
        return effectiveParentValue == row.Item.Setting.DependOnValue;
    }

    private Dictionary<int, int> BuildOrderedPendingChanges()
    {
        var ordered = new Dictionary<int, int>(_pendingChanges.Count);
        var visited = new HashSet<int>();
        var visiting = new HashSet<int>();

        void Visit(int setupId)
        {
            if (visited.Contains(setupId) || !visiting.Add(setupId))
            {
                return;
            }

            if (_rows.TryGetValue(setupId, out var row)
                && row.Item.Setting.DependOnId != 0
                && _pendingChanges.ContainsKey(row.Item.Setting.DependOnId))
            {
                Visit(row.Item.Setting.DependOnId);
            }

            visiting.Remove(setupId);
            visited.Add(setupId);
            ordered[setupId] = _pendingChanges[setupId];
        }

        foreach (var setupId in _pendingChanges.Keys)
        {
            Visit(setupId);
        }

        return ordered;
    }

    private static bool IsRangeSetting(DirectBiosSetting setting)
    {
        if (setting.MaxValue <= setting.MinValue || setting.Step <= 0)
        {
            return false;
        }

        if (setting.DiscreteData == DirectBiosDiscreteData.Slider)
        {
            return true;
        }

        return setting.DiscreteData == DirectBiosDiscreteData.Select
            && setting.Options.Length <= 2
            && setting.MaxValue - setting.MinValue > setting.Step
            && setting.Options.All(o => o.Value == setting.MinValue || o.Value == setting.MaxValue);
    }

    private static bool TryResolveSwitchOptions(DirectBiosOption[] options, out DirectBiosOption offOption, out DirectBiosOption onOption)
    {
        offOption = default;
        onOption = default;

        if (options.Length != 2)
        {
            return false;
        }

        static bool LooksOff(string name)
        {
            var lower = name.ToLowerInvariant();
            return lower.Contains("off") || lower.Contains("disable");
        }

        var firstOff = LooksOff(options[0].Name);
        var secondOff = LooksOff(options[1].Name);

        if (firstOff && !secondOff)
        {
            offOption = options[0];
            onOption = options[1];
            return true;
        }

        if (secondOff && !firstOff)
        {
            offOption = options[1];
            onOption = options[0];
            return true;
        }

        return false;
    }

    private static string? NullIfBlank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
