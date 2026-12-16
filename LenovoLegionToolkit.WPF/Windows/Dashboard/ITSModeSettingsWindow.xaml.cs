using System.Windows;

namespace LenovoLegionToolkit.WPF.Windows.Dashboard;

public partial class ITSModeSettingsWindow
{
    public ITSModeSettingsWindow() => InitializeComponent();

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        _buttonsPanel.IsEnabled = false;
        await _loopControl.SaveAsync();
        Close();
    }
}
