using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;

namespace HENGINE;

// ═══════════════════════════════════════════════════════════════════════════════════════════════════════════
// Xoeris dialogs + toasts in HIDE's design. Identical copy in every Xoeris Avalonia app (HENGINE
// Engine, Musify, APEX); only the namespace line differs. Self-contained: needs only PanelGradient.cs.
//
//   Window  - square corners, 1px gold gradient border (PanelGradient), 32px title bar with the IDE's caption
//             close button (#E81123 hover), Esc closes, drag by the title bar.
//   Body    - IDE DialogPanelBrush #1F1F1F, text #ECECEC 12.5px, 20px padding, buttons right-aligned.
//   Buttons - IDE IDEStyles.axaml: primary gold #FFC94A (hover #FFD770, pressed #E6B23F, text #1E1E1E),
//             secondary green #2EE56B, inactive #25272C / border #33353B / text #CCCCCC (hover #2D3139),
//             danger red; 6px radius, 26px min height, 12px SemiBold.
//   Toast   - IDE ResourceToast: bottom-right card #1F1F1F / #333333, 8px radius, 12px padding, 380px wide,
//             coloured icon, message, close ×, optional action buttons; auto-hides.
// ═══════════════════════════════════════════════════════════════════════════════════════════════════════════

public enum XoerisKind { None, Info, Success, Warning, Error, Question }
public enum XoerisButtonStyle { Primary, Secondary, Inactive, Danger }

public sealed record XoerisButton(string Text, string Id, XoerisButtonStyle Style = XoerisButtonStyle.Inactive, bool IsDefault = false, bool IsCancel = false);

public static class XoerisDialog
{
    internal static IBrush B(string hex) => new SolidColorBrush(Color.Parse(hex));

    // ── One-liners ──
    public static async Task AlertAsync(Window? owner, string message, string title = "", XoerisKind kind = XoerisKind.Info) =>
        await ShowAsync(owner, title, message, kind, new XoerisButton("OK", "ok", XoerisButtonStyle.Primary, IsDefault: true, IsCancel: true));

    public static async Task<bool> ConfirmAsync(Window? owner, string message, string title = "", string okText = "OK", string cancelText = "Cancel",
                                                XoerisKind kind = XoerisKind.Question, bool danger = false) =>
        await ShowAsync(owner, title, message, kind,
                        new XoerisButton(cancelText, "cancel", XoerisButtonStyle.Inactive, IsCancel: true),
                        new XoerisButton(okText, "ok", danger ? XoerisButtonStyle.Danger : XoerisButtonStyle.Primary, IsDefault: true)) == "ok";

    /// Returns the entered text, or null when cancelled.
    public static async Task<string?> InputAsync(Window? owner, string prompt, string title = "", string defaultText = "", string okText = "OK")
    {
        var box = new TextBox { Text = defaultText };
        StyleTextBox(box);
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(Message(prompt));
        body.Children.Add(box);
        var id = await ShowCustomAsync(owner, title, body, XoerisKind.None, box,
                                       new XoerisButton("Cancel", "cancel", XoerisButtonStyle.Inactive, IsCancel: true),
                                       new XoerisButton(okText, "ok", XoerisButtonStyle.Primary, IsDefault: true));
        return id == "ok" ? box.Text ?? "" : null;
    }

    /// Message dialog with any buttons; returns the clicked button's Id (the cancel button's Id when closed with × / Esc, else null).
    public static Task<string?> ShowAsync(Window? owner, string title, string message, XoerisKind kind, params XoerisButton[] buttons) =>
        ShowCustomAsync(owner, title, Message(message), kind, null, buttons);

    /// Dialog around any content (forms, checkboxes, lists); same chrome and buttons.
    public static Task<string?> ShowCustomAsync(Window? owner, string title, Control content, XoerisKind kind, Control? focus, params XoerisButton[] buttons) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var w = new XoerisDialogWindow(title, content, kind, buttons, focus);
            owner ??= ActiveWindow();
            if (owner is { IsVisible: true }) await w.ShowDialog(owner);
            else
            {
                var closed = new TaskCompletionSource();
                w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                w.Closed += (_, _) => closed.TrySetResult();
                w.Show();
                await closed.Task;
            }
            return w.Result;
        });

    internal static Window? ActiveWindow() =>
        (Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?
            .Windows.FirstOrDefault(x => x.IsActive) ??
        (Application.Current?.ApplicationLifetime as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    /// A Xoeris-chromed window around any body (forms with their own buttons); the caller shows it and closes it.
    public static Window CreateShell(string title, Control body, double width, double height) =>
        new XoerisDialogWindow(title, body, XoerisKind.None, Array.Empty<XoerisButton>(), null, padded: false)
        {
            Width = width, Height = height, SizeToContent = SizeToContent.Manual,
        };

    // ── Building blocks (also for custom dialog content) ──
    public static TextBlock Message(string text) =>
        new() { Text = text, Foreground = B("#ECECEC"), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, LineHeight = 18 };

    public static void StyleTextBox(TextBox box)
    {
        box.Background = B("#181818"); box.Foreground = B("#ECECEC"); box.BorderBrush = B("#33353B");
        box.BorderThickness = new Thickness(1); box.CornerRadius = new CornerRadius(6);
        box.Padding = new Thickness(8, 5); box.FontSize = 12.5; box.MinHeight = 28; box.CaretBrush = B("#FFC94A");
    }

    public static Button MakeButton(string text, XoerisButtonStyle style)
    {
        var b = new Button { Content = text, MinWidth = 84 };
        b.Classes.Add("xoeris");
        b.Classes.Add(style.ToString().ToLowerInvariant());
        return b;
    }

    // The IDE's button look, as code styles so the component works in any app regardless of its App.axaml.
    internal static Styles ButtonStyles()
    {
        var s = new Styles();
        var tpl = new FuncControlTemplate<Button>((btn, _) =>
        {
            var cp = new ContentPresenter { Name = "PART_ContentPresenter", VerticalAlignment = VerticalAlignment.Center };
            cp.Bind(ContentPresenter.ContentProperty, btn.GetObservable(ContentControl.ContentProperty));
            cp.Bind(ContentPresenter.ForegroundProperty, btn.GetObservable(TemplatedControl.ForegroundProperty));
            cp.Bind(ContentPresenter.HorizontalAlignmentProperty, btn.GetObservable(ContentControl.HorizontalContentAlignmentProperty));
            var bd = new Border { Name = "Bd", CornerRadius = new CornerRadius(6), Child = cp };
            bd.Bind(Border.BackgroundProperty, btn.GetObservable(TemplatedControl.BackgroundProperty));
            bd.Bind(Border.BorderBrushProperty, btn.GetObservable(TemplatedControl.BorderBrushProperty));
            bd.Bind(Border.BorderThicknessProperty, btn.GetObservable(TemplatedControl.BorderThicknessProperty));
            bd.Bind(Border.PaddingProperty, btn.GetObservable(TemplatedControl.PaddingProperty));
            return bd;
        });
        s.Add(new Style(x => x.OfType<Button>().Class("xoeris"))
        {
            Setters =
            {
                new Setter(TemplatedControl.TemplateProperty, tpl),
                new Setter(Layoutable.MinHeightProperty, 26.0),
                new Setter(TemplatedControl.PaddingProperty, new Thickness(12, 5)),
                new Setter(TemplatedControl.FontSizeProperty, 12.0),
                new Setter(TemplatedControl.FontWeightProperty, FontWeight.SemiBold),
                new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(1)),
                new Setter(InputElement.CursorProperty, new Cursor(StandardCursorType.Hand)),
                new Setter(ContentControl.HorizontalContentAlignmentProperty, HorizontalAlignment.Center),
            },
        });
        void Look(string cls, string bg, string border, string fg, string hover, string pressed)
        {
            s.Add(new Style(x => x.OfType<Button>().Class("xoeris").Class(cls))
            {
                Setters = { new Setter(TemplatedControl.BackgroundProperty, B(bg)), new Setter(TemplatedControl.BorderBrushProperty, B(border)), new Setter(TemplatedControl.ForegroundProperty, B(fg)) },
            });
            s.Add(new Style(x => x.OfType<Button>().Class("xoeris").Class(cls).Class(":pointerover"))
            {
                Setters = { new Setter(TemplatedControl.BackgroundProperty, B(hover)), new Setter(TemplatedControl.BorderBrushProperty, B(cls == "inactive" ? border : hover)) },
            });
            s.Add(new Style(x => x.OfType<Button>().Class("xoeris").Class(cls).Class(":pressed"))
            {
                Setters = { new Setter(TemplatedControl.BackgroundProperty, B(pressed)), new Setter(TemplatedControl.BorderBrushProperty, B(cls == "inactive" ? border : pressed)) },
            });
        }
        Look("primary", "#FFC94A", "#FFC94A", "#1E1E1E", "#FFD770", "#E6B23F");
        Look("secondary", "#2EE56B", "#2EE56B", "#1E1E1E", "#5CF08D", "#25C058");
        Look("inactive", "#25272C", "#33353B", "#CCCCCC", "#2D3139", "#1F2126");
        Look("danger", "#E5484D", "#E5484D", "#FFFFFF", "#F06368", "#C93A3F");
        s.Add(new Style(x => x.OfType<Button>().Class("xoeris").Class(":disabled"))
        {
            Setters = { new Setter(TemplatedControl.BackgroundProperty, B("#2A2A2E")), new Setter(TemplatedControl.BorderBrushProperty, B("#2A2A2E")), new Setter(TemplatedControl.ForegroundProperty, B("#6A6A72")) },
        });
        // caption close button (title bar ×), as in the IDE's Button#PART_CloseButton
        s.Add(new Style(x => x.OfType<Button>().Class("xoerisCaption"))
        {
            Setters =
            {
                new Setter(TemplatedControl.TemplateProperty, new FuncControlTemplate<Button>((btn, _) =>
                {
                    var cp = new ContentPresenter { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                    cp.Bind(ContentPresenter.ContentProperty, btn.GetObservable(ContentControl.ContentProperty));
                    var bd = new Border { Child = cp };
                    bd.Bind(Border.BackgroundProperty, btn.GetObservable(TemplatedControl.BackgroundProperty));
                    return bd;
                })),
                new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent),
                new Setter(TemplatedControl.ForegroundProperty, B("#A0A0A8")),
            },
        });
        s.Add(new Style(x => x.OfType<Button>().Class("xoerisCaption").Class(":pointerover"))
        { Setters = { new Setter(TemplatedControl.BackgroundProperty, B("#E81123")), new Setter(TemplatedControl.ForegroundProperty, Brushes.White) } });
        s.Add(new Style(x => x.OfType<Button>().Class("xoerisCaption").Class(":pressed"))
        { Setters = { new Setter(TemplatedControl.BackgroundProperty, B("#F1707A")), new Setter(TemplatedControl.ForegroundProperty, Brushes.White) } });
        // toast icon buttons (IDE iconToolbar): rounded hover, no square block
        s.Add(new Style(x => x.OfType<Button>().Class("xoerisIcon"))
        {
            Setters =
            {
                new Setter(TemplatedControl.TemplateProperty, new FuncControlTemplate<Button>((btn, _) =>
                {
                    var cp = new ContentPresenter { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                    cp.Bind(ContentPresenter.ContentProperty, btn.GetObservable(ContentControl.ContentProperty));
                    var bd = new Border { CornerRadius = new CornerRadius(4), Child = cp };
                    bd.Bind(Border.BackgroundProperty, btn.GetObservable(TemplatedControl.BackgroundProperty));
                    return bd;
                })),
                new Setter(TemplatedControl.BackgroundProperty, Brushes.Transparent),
                new Setter(TemplatedControl.ForegroundProperty, B("#888888")),
            },
        });
        s.Add(new Style(x => x.OfType<Button>().Class("xoerisIcon").Class(":pointerover"))
        { Setters = { new Setter(TemplatedControl.BackgroundProperty, B("#2D3139")), new Setter(TemplatedControl.ForegroundProperty, B("#ECECEC")) } });
        return s;
    }

    // Icons as geometry so no app-specific SVG asset path is needed.
    internal static Control KindIcon(XoerisKind kind, double size)
    {
        if (kind == XoerisKind.None) return new Panel { Width = 0 };
        var (glyph, color) = kind switch
        {
            XoerisKind.Success => ("M4,8.5 L7,11.5 L12.5,5", "#2EE56B"),
            XoerisKind.Warning => ("M8,4.5 L8,9 M8,11.2 L8,11.6", "#FFC94A"),
            XoerisKind.Error => ("M5.5,5.5 L10.5,10.5 M10.5,5.5 L5.5,10.5", "#FF6B6B"),
            XoerisKind.Question => ("M6,6.2 C6,4.6 10,4.6 10,6.4 C10,7.8 8,7.8 8,9.4 M8,11.4 L8,11.8", "#FFC94A"),
            _ => ("M8,7.2 L8,11.5 M8,4.6 L8,5", "#FFC94A"),
        };
        var g = new Grid { Width = size, Height = size };
        g.Children.Add(new Viewbox
        {
            Child = new Canvas
            {
                Width = 16, Height = 16,
                Children =
                {
                    new Avalonia.Controls.Shapes.Ellipse { Width = 15, Height = 15, Stroke = B(color), StrokeThickness = 1.3, [Canvas.LeftProperty] = 0.5, [Canvas.TopProperty] = 0.5 },
                    new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse(glyph), Stroke = B(color), StrokeThickness = 1.6, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round },
                },
            },
        });
        return g;
    }

    internal static Control CloseGlyph(double size) =>
        new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse("M0,0 L10,10 M10,0 L0,10"), StrokeThickness = 1.1, Width = size, Height = size, Stretch = Stretch.Uniform,
            [!Avalonia.Controls.Shapes.Shape.StrokeProperty] = new Avalonia.Data.Binding("Foreground") { RelativeSource = new Avalonia.Data.RelativeSource(Avalonia.Data.RelativeSourceMode.FindAncestor) { AncestorType = typeof(Button) } },
        };

    // Windows 11: square corners, no system outline under the gold border (same as WindowFrame.Square).
    internal static void SquareCorners(Window w)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        var h = w.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (h == IntPtr.Zero) return;
        int corner = 1, none = unchecked((int)0xFFFFFFFE);
        DwmSetWindowAttribute(h, 33, ref corner, 4);
        DwmSetWindowAttribute(h, 34, ref none, 4);
    }

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}

public sealed class XoerisDialogWindow : Window
{
    public string? Result { get; private set; }
    private readonly string? _cancelId;

    public XoerisDialogWindow(string title, Control content, XoerisKind kind, IReadOnlyList<XoerisButton> buttons, Control? focus, bool padded = true)
    {
        Title = string.IsNullOrEmpty(title) ? AppName() : title;
        Width = 440; SizeToContent = SizeToContent.Height; CanResize = false; ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowDecorations = WindowDecorations.None;
        Background = XoerisDialog.B("#1F1F1F");
        Styles.Add(XoerisDialog.ButtonStyles());
        _cancelId = buttons.FirstOrDefault(b => b.IsCancel)?.Id;

        // title bar: app/dialog title left, caption × right; drag anywhere on it
        var close = new Button { Width = 46, Height = 32, Content = XoerisDialog.CloseGlyph(10), Focusable = false };
        close.Classes.Add("xoerisCaption");
        close.Click += (_, _) => Finish(_cancelId);
        var titleText = new TextBlock
        {
            Text = Title, Foreground = XoerisDialog.B("#CCCCCC"), FontSize = 12, FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 8, 0), TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var bar = new DockPanel { Height = 32, Background = XoerisDialog.B("#181818") };
        DockPanel.SetDock(close, Dock.Right);
        bar.Children.Add(close);
        bar.Children.Add(titleText);
        bar.PointerPressed += (_, e) => { if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e); };

        // body: optional kind icon beside the content, buttons right-aligned below
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        if (kind != XoerisKind.None)
        {
            var icon = XoerisDialog.KindIcon(kind, 20);
            icon.VerticalAlignment = VerticalAlignment.Top;
            icon.Margin = new Thickness(0, 0, 12, 0);
            row.Children.Add(icon);
        }
        Grid.SetColumn(content, 1);
        row.Children.Add(content);

        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        Button? def = null;
        foreach (var spec in buttons)
        {
            var b = XoerisDialog.MakeButton(spec.Text, spec.Style);
            string id = spec.Id;
            b.Click += (_, _) => Finish(id);
            if (spec.IsDefault) def = b;
            btnRow.Children.Add(b);
        }
        var body = new StackPanel { Margin = padded ? new Thickness(20, 18, 20, 18) : new Thickness(0) };
        body.Children.Add(row);
        if (buttons.Count > 0) body.Children.Add(btnRow);

        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        if (padded) root.Children.Add(body);
        else { row.Children.Remove(content); root.Children.Add(content); }   // shell: the body fills the window (its own scrolling)
        var frame = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(0), Child = root };
        PanelGradient.SetEnabled(frame, true);
        Content = frame;

        Opened += (_, _) =>
        {
            XoerisDialog.SquareCorners(this);
            (focus ?? def)?.Focus();
            if (focus is TextBox tb) tb.SelectAll();
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { Finish(_cancelId); e.Handled = true; }
            else if (e.Key == Key.Enter && def != null && e.Source is not TextBox { AcceptsReturn: true }) { Finish(buttons.First(b => b.IsDefault).Id); e.Handled = true; }
        };
    }

    private void Finish(string? id) { Result = id; Close(); }

    private static string AppName() =>
        System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name switch { "HENGINE" => "HENGINE", string n => n, _ => "Xoeris" };
}

/// IDE-style toast in the bottom-right of a window. Stacks upward; closes on ×, an action, or after `seconds` (0 = stays).
public static class XoerisToast
{
    public static void Show(Window? host, string message, string? title = null, XoerisKind kind = XoerisKind.Info, double seconds = 6,
                            params (string Text, Action OnClick, XoerisButtonStyle Style)[] actions) =>
        Dispatcher.UIThread.Post(() =>
        {
            host ??= XoerisDialog.ActiveWindow();
            if (host == null) return;
            var layer = OverlayLayer.GetOverlayLayer(host);
            if (layer == null) return;

            var stack = layer.Children.OfType<StackPanel>().FirstOrDefault(p => p.Tag as string == "xoeris-toasts");
            if (stack == null)
            {
                stack = new StackPanel { Tag = "xoeris-toasts", Spacing = 8, Width = 380 };
                stack.Styles.Add(XoerisDialog.ButtonStyles());
                layer.Children.Add(stack);
                void Place()
                {
                    stack.Measure(Size.Infinity);
                    Canvas.SetLeft(stack, Math.Max(8, layer.Bounds.Width - 380 - 16));
                    Canvas.SetTop(stack, Math.Max(8, layer.Bounds.Height - stack.DesiredSize.Height - 36));   // above the status bar, as in the IDE
                }
                layer.PropertyChanged += (_, e) => { if (e.Property == Visual.BoundsProperty) Place(); };
                stack.LayoutUpdated += (_, _) => Place();
            }

            Border? card = null;
            void Close() { if (card != null) stack.Children.Remove(card); }

            var closeBtn = new Button { Width = 20, Height = 20, Padding = new Thickness(5), Content = XoerisDialog.CloseGlyph(9), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(6, 0, 0, 0) };
            closeBtn.Classes.Add("xoerisIcon");
            closeBtn.Click += (_, _) => Close();

            var text = new StackPanel { Margin = new Thickness(8, 0, 0, 0) };
            if (!string.IsNullOrEmpty(title))
                text.Children.Add(new TextBlock { Text = title, Foreground = XoerisDialog.B("#FFFFFF"), FontSize = 12, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 0, 0, 2) });
            text.Children.Add(new TextBlock { Text = message, Foreground = XoerisDialog.B("#ECECEC"), FontSize = 11.5, TextWrapping = TextWrapping.Wrap });

            var head = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            var icon = XoerisDialog.KindIcon(kind, 14); icon.VerticalAlignment = VerticalAlignment.Top; icon.Margin = new Thickness(0, 1, 0, 0);
            head.Children.Add(icon);
            Grid.SetColumn(text, 1); head.Children.Add(text);
            Grid.SetColumn(closeBtn, 2); head.Children.Add(closeBtn);

            var content = new StackPanel();
            content.Children.Add(head);
            if (actions.Length > 0)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
                foreach (var (t, onClick, style) in actions)
                {
                    var b = XoerisDialog.MakeButton(t, style);
                    b.MinWidth = 0; b.Padding = new Thickness(10, 4); b.FontSize = 11.5;
                    b.Click += (_, _) => { Close(); onClick(); };
                    row.Children.Add(b);
                }
                content.Children.Add(row);
            }

            card = new Border
            {
                Background = XoerisDialog.B("#1F1F1F"), BorderBrush = XoerisDialog.B("#333333"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(12), Child = content,
                BoxShadow = BoxShadows.Parse("0 6 18 0 #66000000"),
            };
            stack.Children.Add(card);
            if (seconds > 0)
            {
                bool hovered = false;
                card.PointerEntered += (_, _) => hovered = true;
                card.PointerExited += (_, _) => hovered = false;
                var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
                t.Tick += (_, _) => { if (hovered) return; t.Stop(); Close(); };   // hovering keeps it open
                t.Start();
            }
        });
}
