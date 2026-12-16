using System.Windows;

namespace LenovoLegionToolkit.WPF.Windows.Dashboard;

public partial class ITSModeSettingsWindow
{
    public ITSModeSettingsWindow() => InitializeComponent();

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        _loopControl.Save();
        Close();
    }
}
