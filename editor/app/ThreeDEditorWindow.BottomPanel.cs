using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace HENGINE;

// Bottom panel (HIDE BottomPanel style): TIMELINE / CONSOLE tabs in a 35px header, resized by the splitter
// above it; maximize fills the viewport column, hide collapses it to the header.
public partial class ThreeDEditorWindow
{
    private GridLength _bottomRestore = new(170);
    private bool _bottomHidden;

    // The mode's panel: "timeline" | "sculpt" | "animation" | "node" (ThreeDEditorWindow.Layouts.cs picks it from the mode).
    // The Console beside it is always shown.
    private void ShowBottomTab(string tab)
    {
        if (tab is not ("timeline" or "sculpt" or "animation" or "node")) tab = "timeline";
        bool changed = tab != _bottomKind;
        if (changed)
        {
            if (_bottomKind == "animation") HideAnimationPanel();
            else if (_bottomKind == "node") HideNodePanel();
        }
        _bottomKind = tab;
        // Animation / Node keep the Timeline and add their editor as a tab beside it; Sculpt still takes the Timeline's place
        TxtBottomTitle.Text = tab == "sculpt" ? "SCULPT" : "TIMELINE";
        TxtHostTab.Text = tab == "node" ? "NODE" : "ANIMATION";
        if (changed) { _hostTab = tab is "animation" or "node"; if (_hostTab) { _consoleTab = false; _speedTab = false; } }
        if (tab == "animation") ShowAnimationPanel();
        else if (tab == "node") RefreshNodePanel();
        ApplyBottomTabs();
        if (changed && _bottomHidden) BottomHide_Click(null, new RoutedEventArgs());   // a new panel brings the area back
        // the sculpt shelf needs room for its header row + brushes
        if (tab == "sculpt" && BottomRow.Height.IsAbsolute && BottomRow.Height.Value < 190) BottomRow.Height = new GridLength(190);
        // the curve and node editors need more height than the timeline
        if (tab is "animation" or "node" && BottomRow.Height.IsAbsolute && BottomRow.Height.Value < 260) BottomRow.Height = new GridLength(260);
    }

    // The panel under the viewport has two tabs: the mode's own panel and the Console.
    private bool _consoleTab;

    private bool _speedTab;   // the Time object's speed graph tab (ThreeDEditorWindow.Time.cs) is the one showing
    private bool _hostTab;    // Animation / Node mode: the mode's editor tab is the one showing (the Timeline tab stays beside it)

    private void BottomTabHost_Click(object? sender, RoutedEventArgs e) { _consoleTab = false; _speedTab = false; _hostTab = true; ApplyBottomTabs(); if (_bottomHidden) BottomHide_Click(null, new RoutedEventArgs()); }

    private void BottomTabSpeed_Click(object? sender, RoutedEventArgs e) { _consoleTab = false; _speedTab = true; _hostTab = false; ApplyBottomTabs(); if (_bottomHidden) BottomHide_Click(null, new RoutedEventArgs()); }
    private void BottomTabMode_Click(object? sender, RoutedEventArgs e) { _consoleTab = false; _speedTab = false; _hostTab = false; ApplyBottomTabs(); if (_bottomHidden) BottomHide_Click(null, new RoutedEventArgs()); }
    private void BottomTabConsole_Click(object? sender, RoutedEventArgs e) { _consoleTab = true; _speedTab = false; _hostTab = false; ApplyBottomTabs(); if (_bottomHidden) BottomHide_Click(null, new RoutedEventArgs()); }

    private void ApplyBottomTabs()
    {
        BottomConsolePage.IsVisible = _consoleTab;
        ConsoleActions.IsVisible = _consoleTab;
        bool hosted = _bottomKind is "animation" or "node";
        if (!hosted) _hostTab = false;
        bool mode = !_consoleTab && !_speedTab && !_hostTab;
        BottomSpeedPage.IsVisible = _speedTab;
        BtnTabSpeed.IsVisible = BtnTabSpeed.IsVisible || _speedTab;
        BtnTabHost.IsVisible = hosted;
        BottomTimelinePage.IsVisible = mode && (_bottomKind == "timeline" || hosted);   // the Timeline stays in Animation / Node mode
        BottomSculptPage.IsVisible = mode && _bottomKind == "sculpt";
        BottomHostPage.IsVisible = _hostTab && hosted;
        TxtBottomTitle.Foreground = new SolidColorBrush(Color.Parse(mode ? "#FFC94A" : "#888888"));
        TxtHostTab.Foreground = new SolidColorBrush(Color.Parse(_hostTab ? "#FFC94A" : "#888888"));
        TxtSpeedTab.Foreground = new SolidColorBrush(Color.Parse(_speedTab ? "#FFC94A" : "#888888"));
        TxtConsoleTab.Foreground = new SolidColorBrush(Color.Parse(_consoleTab ? "#FFC94A" : "#888888"));
    }

    private RowDefinition ViewRow => MainLayout.RowDefinitions[0];
    private RowDefinition BottomRow => MainLayout.RowDefinitions[2];

    private void BottomHide_Click(object? sender, RoutedEventArgs e)
    {
        if (!_bottomHidden)
        {
            if (BottomRow.Height.Value > 28) _bottomRestore = BottomRow.Height;
            BottomRow.Height = new GridLength(28);   // header only
        }
        else BottomRow.Height = _bottomRestore;
        _bottomHidden = !_bottomHidden;
    }
}
