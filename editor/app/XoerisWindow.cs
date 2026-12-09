using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace HENGINE;

/// <summary>
/// Base class for every HENGINE tool window (Render, Graph Editor, Sequencer, ...): the HENGINE window chrome -
/// native decorations extended into the client area with the app's caption buttons (App.axaml WindowDrawnDecorations), a
/// 37.5px title bar with the engine logo and the window's Title, native drag / double-click maximize / snap, and the
/// system's smooth rounded corners on Windows 11 (WindowCorners). The window's own Content is placed under the title bar when it's first shown.
/// </summary>
public class XoerisWindow : Window
{
    public const double TitleBarHeight = 37.5;
    private bool _chromed;
    private TextBlock? _titleText;

    public XoerisWindow()
    {
        // same setup as the 3D editor: real window decorations extended into the client area, so the OS frame (resize, snap,
        // shadow, rounded corners) and the app's caption buttons (App.axaml WindowDrawnDecorations) are the real ones
        WindowDecorations = Avalonia.Controls.WindowDecorations.Full;
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = TitleBarHeight;
        Background = new SolidColorBrush(Color.Parse("#0A0A0F"));
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        WindowCorners.Round(this, Color.Parse("#2E2E38"));
    }

    protected override Type StyleKeyOverride => typeof(Window);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ApplyChrome();   // fallback for Content assigned after construction
    }

    /// <summary>
    /// Wraps the window's Content in the default chrome (title bar + gold gradient border).
    /// Idempotent. Call it at the end of every derived constructor once Content is final -
    /// construction-time wrapping is deterministic, unlike visual-tree attach timing.
    /// </summary>
    protected void ApplyChrome()
    {
        if (_chromed) return;
        _chromed = true;
        var body = Content as Control;
        Content = null;

        _titleText = new TextBlock
        {
            Text = Title, Foreground = new SolidColorBrush(Color.Parse("#CCCCCC")), FontSize = 12, FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), IsHitTestVisible = false,
        };
        var logo = new SvgIcon { Source = "avares://HENGINE/resources/svg/xoeris_hengine.svg", Height = 13, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        var left = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(OperatingSystem.IsMacOS() ? 78 : 14, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        left.Children.Add(logo);
        left.Children.Add(_titleText);

        var bar = new DockPanel { Height = TitleBarHeight, LastChildFill = true };
        var captionSpace = new Border { Width = 138, Background = Brushes.Transparent, IsVisible = !OperatingSystem.IsMacOS() };
        WindowDecorationProperties.SetElementRole(captionSpace, WindowDecorationsElementRole.TitleBar);
        DockPanel.SetDock(captionSpace, Dock.Right);
        DockPanel.SetDock(left, Dock.Left);
        var drag = new Border { Background = Brushes.Transparent };
        drag.PointerPressed += (s, e) => { if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e); };
        WindowDecorationProperties.SetElementRole(drag, WindowDecorationsElementRole.TitleBar);
        bar.Children.Add(captionSpace);
        bar.Children.Add(left);
        bar.Children.Add(drag);
        var barBorder = new Border { Background = new SolidColorBrush(Color.Parse("#14141F")), BorderBrush = new SolidColorBrush(Color.Parse("#1A1A24")), BorderThickness = new Thickness(0, 0, 0, 1), Child = bar };

        var root = new DockPanel();
        DockPanel.SetDock(barBorder, Dock.Top);
        root.Children.Add(barBorder);
        if (body != null) root.Children.Add(body);

        // Windows 11: the system draws the rounded corners and the border (WindowCorners); elsewhere a plain 1 px frame
        var frame = new Border { Background = new SolidColorBrush(Color.Parse("#0A0A0F")), BorderBrush = new SolidColorBrush(Color.Parse("#2E2E38")), BorderThickness = new Thickness(WindowCorners.Native ? 0 : 1), Child = root };
        Content = frame;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TitleProperty && _titleText != null) _titleText.Text = Title;
    }
}
