using System;
using Avalonia;
using Avalonia.Controls;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// The editor's own layout is part of the project: the window (maximized or not, its size and place), the width of the right side panel,
// the split between Hierarchy and Inspector, the height of the bottom panel (and whether it is folded, and its Console tab) and which
// side tab is open. It is written with the project and put back when the project is opened.
public partial class ThreeDEditorWindow
{
    private Size _lastNormalSize;
    private PixelPoint _lastNormalPos;
    private bool _haveNormalPos;

    private void TrackNormalWindow()
    {
        Resized += (_, _) => { if (WindowState == WindowState.Normal && ClientSize.Width > 100) _lastNormalSize = ClientSize; };
        PositionChanged += (_, _) => { if (WindowState == WindowState.Normal) { _lastNormalPos = Position; _haveNormalPos = true; } };
    }

    private EditorProject.UiLayoutData CaptureLayout()
    {
        var u = new EditorProject.UiLayoutData();
        try
        {
            u.Maximized = WindowState == WindowState.Maximized;
            var size = WindowState == WindowState.Normal || _lastNormalSize.Width < 100 ? ClientSize : _lastNormalSize;
            u.Width = size.Width; u.Height = size.Height;
            var pos = WindowState == WindowState.Normal ? Position : _lastNormalPos;
            u.HasPosition = WindowState == WindowState.Normal || _haveNormalPos;
            u.X = pos.X; u.Y = pos.Y;
            var side = MainLayout.ColumnDefinitions[InspectorCol].Width;
            if (side.IsAbsolute) u.SidePanelWidth = side.Value;
            var left = MainLayout.ColumnDefinitions[LeftPanelCol].Width;
            if (left.IsAbsolute) u.LeftPanelWidth = left.Value;
            var bottom = _bottomHidden ? _bottomRestore : BottomRow.Height;
            if (bottom.IsAbsolute) u.BottomHeight = bottom.Value;
            u.BottomHidden = _bottomHidden;
            u.ConsoleTab = _consoleTab;
            u.SideView = _sideView;
            u.ShowGrid = MenuShowGrid.IsChecked;
        }
        catch { }
        return u;
    }

    private void RestoreLayout(EditorProject.UiLayoutData? u)
    {
        if (u == null) return;
        try
        {
            // size and place first (kept inside the screen), then maximized
            var screen = Screens.ScreenFromVisual(this) ?? Screens.Primary;
            if (u.Width >= 400 && u.Height >= 300)
            {
                double scale = screen?.Scaling ?? 1.0;
                double maxW = screen != null ? screen.WorkingArea.Width / scale : u.Width, maxH = screen != null ? screen.WorkingArea.Height / scale : u.Height;
                if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
                Width = Math.Min(u.Width, maxW); Height = Math.Min(u.Height, maxH);
                if (u.HasPosition && screen != null)
                {
                    var wa = screen.WorkingArea;
                    int x = Math.Clamp(u.X, wa.X, Math.Max(wa.X, wa.Right - 200)), y = Math.Clamp(u.Y, wa.Y, Math.Max(wa.Y, wa.Bottom - 120));
                    Position = new PixelPoint(x, y);
                }
            }
            WindowState = u.Maximized ? WindowState.Maximized : WindowState.Normal;
            if (u.SidePanelWidth >= 240) MainLayout.ColumnDefinitions[InspectorCol].Width = new GridLength(u.SidePanelWidth);
            if (u.LeftPanelWidth >= 160) MainLayout.ColumnDefinitions[LeftPanelCol].Width = new GridLength(u.LeftPanelWidth);
            // HierarchyHeight (older projects) no longer applies: the Hierarchy moved from above the Inspector to the left panel
            if (u.BottomHeight >= 28)
            {
                _bottomRestore = new GridLength(u.BottomHeight);
                _bottomHidden = u.BottomHidden;
                BottomRow.Height = u.BottomHidden ? new GridLength(28) : _bottomRestore;
            }
            _consoleTab = u.ConsoleTab;
            ApplyBottomTabs();
            if (!string.IsNullOrEmpty(u.SideView)) SetSidePanelView(u.SideView!);
            if (u.ShowGrid is bool grid)
            {
                MenuShowGrid.IsChecked = grid;
                if (_isEngineLinked) _controller.SendMessage("{\"type\": \"ipc_set_grid\", \"enabled\": " + (grid ? "true" : "false") + "}");
            }
        }
        catch (Exception ex) { AppendLog("[EDITOR] Layout not restored: " + ex.Message); }
    }
}
