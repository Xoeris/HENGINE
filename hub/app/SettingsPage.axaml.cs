using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace HENGINE;

// Hub Settings shell: the global Preferences viewer (same EngineSettings as the Editor's Preferences) with the
// Editor's header bar, trimmed to what the Hub can act on. Project Settings stays in the Editor / project file.
public partial class SettingsPage : UserControl
{
    public SettingsPage()
    {
        InitializeComponent();
        var back = new Button
        {
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand), Background = Brushes.Transparent, BorderThickness = new Avalonia.Thickness(0),
            Foreground = Brush.Parse("#DDDDDD"), Padding = new Avalonia.Thickness(8, 4),
            Content = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Children = { new TextBlock { Text = "←", FontSize = 14, Margin = new Avalonia.Thickness(0, 0, 6, 0), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center }, new TextBlock { Text = "Back to Hub", VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center } },
            },
        };
        ToolTip.SetTip(back, "Back to the Hub (Esc)");
        back.Click += (_, _) => (TopLevel.GetTopLevel(this) as HubWindow)?.CloseSettings();
        var header = new Border
        {
            Height = 36, Background = Brush.Parse("#141418"), BorderBrush = Brush.Parse("#2A2A2E"), BorderThickness = new Avalonia.Thickness(0, 0, 0, 1),
            Child = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Margin = new Avalonia.Thickness(10, 0), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, Children = { back } },
        };
        var grid = new Grid { RowDefinitions = new RowDefinitions("36,*") };
        grid.Children.Add(header);
        var prefs = new PreferencesView(hubOnly: true);
        Grid.SetRow(prefs, 1);
        grid.Children.Add(prefs);
        Content = grid;
    }
}
