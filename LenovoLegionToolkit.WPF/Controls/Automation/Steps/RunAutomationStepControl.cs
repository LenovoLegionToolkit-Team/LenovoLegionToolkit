using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LenovoLegionToolkit.Lib.Automation.Steps;
using LenovoLegionToolkit.WPF.Resources;
using Wpf.Ui.Common;
using NumberBox = Wpf.Ui.Controls.NumberBox;
using TextBox = Wpf.Ui.Controls.TextBox;

namespace LenovoLegionToolkit.WPF.Controls.Automation.Steps;

public class RunAutomationStepControl : AbstractAutomationStepControl<RunAutomationStep>
{
    private readonly TextBox _scriptPath = new()
    {
        PlaceholderText = Resource.RunAutomationStepControl_ExePath,
        Width = 300,
        Margin = new(0, 0, 0, 8),
    };

    private readonly TextBox _scriptArguments = new()
    {
        PlaceholderText = Resource.RunAutomationStepControl_ExeArguments,
        Width = 300,
        Margin = new(0, 0, 0, 8),
    };

    private readonly CheckBox _checkBoxProcessRunSilently = new()
    {
        Content = Resource.RunAutomationStepControl_ProcessRunSilently,
        ToolTip = Resource.RunAutomationStepControl_ProcessRunSilently_Description
    };

    private readonly CheckBox _checkBoxProcessWaitUntilFinished = new()
    {
        Content = Resource.RunAutomationStepControl_ProcessWaitUntilFinished,
        ToolTip = Resource.RunAutomationStepControl_ProcessWaitUntilFinished_Description
    };

    private readonly CheckBox _checkBoxProcessCheckInstance = new()
    {
        Content = Resource.RunAutomationStepControl_ProcessCheckInstance,
        ToolTip = Resource.RunAutomationStepControl_ProcessCheckInstance_Description
    };

    private readonly NumberBox _timeoutSeconds = new()
    {
        Width = 150,
        ClearButtonEnabled = false,
        MaxDecimalPlaces = 0,
        Minimum = 0,
        Maximum = 3600,
        SmallChange = 10,
        LargeChange = 60,
        ToolTip = Resource.RunAutomationStepControl_Timeout_Description,
        IsEnabled = false,
    };

    private readonly TextBlock _timeoutLabel = new()
    {
        Text = Resource.RunAutomationStepControl_Timeout,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new(0, 0, 8, 0),
        IsEnabled = false,
    };

    private readonly StackPanel _timeoutStackPanel = new()
    {
        Orientation = Orientation.Horizontal,
        Margin = new(0, 0, 0, 8),
    };

    private readonly StackPanel _stackPanel = new();

    public RunAutomationStepControl(RunAutomationStep step) : base(step)
    {
        Icon = SymbolRegular.WindowConsole20;
        Title = Resource.RunAutomationStepControl_Title;
        Subtitle = Resource.RunAutomationStepControl_Message;
        TitleVerticalAlignment = VerticalAlignment.Bottom;
        SubtitleVerticalAlignment = VerticalAlignment.Top;

        AutomationProperties.SetName(_scriptPath, Resource.RunAutomationStepControl_ExePath);
        AutomationProperties.SetName(_scriptArguments, Resource.RunAutomationStepControl_ExeArguments);
        AutomationProperties.SetName(_checkBoxProcessRunSilently, Resource.RunAutomationStepControl_ProcessRunSilently);
        AutomationProperties.SetName(_checkBoxProcessWaitUntilFinished, Resource.RunAutomationStepControl_ProcessWaitUntilFinished);
        AutomationProperties.SetName(_checkBoxProcessCheckInstance, Resource.RunAutomationStepControl_ProcessCheckInstance);
        AutomationProperties.SetName(_timeoutSeconds, Resource.RunAutomationStepControl_Timeout);

        SizeChanged += RunAutomationStepControl_SizeChanged;
    }

    private void RunAutomationStepControl_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged)
            return;

        var newWidth = e.NewSize.Width / 3;
        _scriptPath.Width = newWidth;
        _scriptArguments.Width = newWidth;
    }

    public override IAutomationStep CreateAutomationStep()
    {
        var timeoutSeconds = (int?)_timeoutSeconds.Value;
        if (timeoutSeconds <= 0)
            timeoutSeconds = null;

        return new RunAutomationStep(_scriptPath.Text,
            _scriptArguments.Text,
            _checkBoxProcessRunSilently.IsChecked ?? true,
            _checkBoxProcessWaitUntilFinished.IsChecked ?? true,
            _checkBoxProcessCheckInstance.IsChecked ?? true,
            timeoutSeconds);
    }

    protected override UIElement GetCustomControl()
    {
        _scriptPath.TextChanged += (_, _) =>
        {
            if (_scriptPath.Text != AutomationStep.ScriptPath)
                RaiseChanged();
        };
        _scriptArguments.TextChanged += (_, _) =>
        {
            if (_scriptArguments.Text != AutomationStep.ScriptArguments)
                RaiseChanged();
        };
        _checkBoxProcessRunSilently.Checked += (_, _) =>
        {
            if (_checkBoxProcessRunSilently.IsChecked != AutomationStep.RunSilently)
                RaiseChanged();
        };
        _checkBoxProcessWaitUntilFinished.Checked += (_, _) =>
        {
            if (_checkBoxProcessWaitUntilFinished.IsChecked != AutomationStep.WaitUntilFinished)
                RaiseChanged();

            UpdateTimeoutState();
        };
        _checkBoxProcessRunSilently.Unchecked += (_, _) =>
        {
            if (_checkBoxProcessRunSilently.IsChecked != AutomationStep.RunSilently)
                RaiseChanged();
        };
        _checkBoxProcessWaitUntilFinished.Unchecked += (_, _) =>
        {
            if (_checkBoxProcessWaitUntilFinished.IsChecked != AutomationStep.WaitUntilFinished)
                RaiseChanged();

            UpdateTimeoutState();
        };
        _checkBoxProcessCheckInstance.Checked += (_, _) =>
        {
            if (_checkBoxProcessCheckInstance.IsChecked != AutomationStep.CheckInstance)
                RaiseChanged();
        };
        _checkBoxProcessCheckInstance.Unchecked += (_, _) =>
        {
            if (_checkBoxProcessCheckInstance.IsChecked != AutomationStep.CheckInstance)
                RaiseChanged();
        };
        _timeoutSeconds.ValueChanged += (_, _) =>
        {
            if (((int?)_timeoutSeconds.Value ?? 0) != (AutomationStep.TimeoutSeconds ?? 0))
                RaiseChanged();
        };

        _timeoutStackPanel.Children.Add(_timeoutLabel);
        _timeoutStackPanel.Children.Add(_timeoutSeconds);

        _stackPanel.Children.Add(_scriptPath);
        _stackPanel.Children.Add(_scriptArguments);
        _stackPanel.Children.Add(_checkBoxProcessRunSilently);
        _stackPanel.Children.Add(_checkBoxProcessWaitUntilFinished);
        _stackPanel.Children.Add(_checkBoxProcessCheckInstance);
        _stackPanel.Children.Add(_timeoutStackPanel);

        return _stackPanel;
    }

    protected override void OnFinishedLoading() { }

    protected override Task RefreshAsync()
    {
        _scriptPath.Text = AutomationStep.ScriptPath ?? string.Empty;
        _scriptArguments.Text = AutomationStep.ScriptArguments ?? string.Empty;
        _checkBoxProcessRunSilently.IsChecked = AutomationStep.RunSilently;
        _checkBoxProcessWaitUntilFinished.IsChecked = AutomationStep.WaitUntilFinished;
        _checkBoxProcessCheckInstance.IsChecked = AutomationStep.CheckInstance;
        _timeoutSeconds.Value = AutomationStep.TimeoutSeconds ?? 0;

        UpdateTimeoutState();

        return Task.CompletedTask;
    }

    private void UpdateTimeoutState()
    {
        var isEnabled = _checkBoxProcessWaitUntilFinished.IsChecked == true;
        _timeoutLabel.IsEnabled = isEnabled;
        _timeoutSeconds.IsEnabled = isEnabled;
    }
}
