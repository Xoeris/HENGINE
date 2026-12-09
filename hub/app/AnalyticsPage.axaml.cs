using Avalonia.Controls;
using Avalonia.Interactivity;

namespace HENGINE;

public partial class AnalyticsPage : UserControl
{
    public AnalyticsPage() => InitializeComponent();

    private void BtnTemplate3D_Click(object? sender, RoutedEventArgs e)
    {
        // New empty scene in the editor, then close the Hub window
        if (EngineLauncher.Start("--scene")) (TopLevel.GetTopLevel(this) as Window)?.Close();
    }
}
