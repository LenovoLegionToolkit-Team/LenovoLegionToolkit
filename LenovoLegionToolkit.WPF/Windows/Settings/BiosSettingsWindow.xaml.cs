using LenovoLegionToolkit.WPF.Pages;

namespace LenovoLegionToolkit.WPF.Windows.Settings;

public partial class BiosSettingsWindow
{
    public BiosSettingsWindow()
    {
        InitializeComponent();
        _frame.Navigate(new BiosSettingsPage());
    }
}
