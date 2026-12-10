using System;
using System.Globalization;
using System.Linq;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// Raster paint window over HENGINETwoD.dll. The engine owns the pixels, layers and undo history; this
// class maps input to engine calls and blits the engine's dirty rectangle into a WriteableBitmap.
// Zoom/pan position the bitmap inside the viewport (no ScrollViewer), so canvas coordinates are just
// (pointer - pan) / zoom.
public partial class PaintWindow : XoerisWindow
{
    enum Tool { Brush, Eraser, Fill, Picker }

    IntPtr _canvas;
    int _w, _h;
    WriteableBitmap? _bitmap;
    Tool _tool = Tool.Brush;
    Color _color = Colors.Black;

    double _zoom = 1;
    Point _pan;
    bool _painting, _panning, _spaceHeld;
    Point _panGrab;
    float _opacityDragStartValue = -1;
    bool _refreshingLayers;

    static readonly string[] PaletteHex =
        { "#000000", "#FFFFFF", "#7F7F7F", "#E53935", "#FB8C00", "#FDD835", "#43A047", "#00ACC1", "#1E88E5", "#5E35B1", "#D81B60", "#6D4C41" };

    public PaintWindow() : this(1920, 1080) { }

    public PaintWindow(int width, int height)
    {
        InitializeComponent();
        HookColorPicker();   // the colour swatch opens the full colour picker
        CanvasImage.Stretch = Stretch.Fill;
        foreach (var hex in PaletteHex)
        {
            var c = Color.Parse(hex);
            var b = new Button { Width = 16, Height = 16, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), Background = new SolidColorBrush(c),
                                 BorderBrush = new SolidColorBrush(Color.Parse("#3A3A48")), BorderThickness = new Thickness(1) };
            b.Click += (_, _) => SetColor(c);
            Palette.Items.Add(b);
        }

        Viewport.PointerPressed += Viewport_PointerPressed;
        Viewport.PointerMoved += Viewport_PointerMoved;
        Viewport.PointerReleased += Viewport_PointerReleased;
        Viewport.PointerWheelChanged += Viewport_PointerWheelChanged;
        Viewport.PointerExited += (_, _) => BrushCursor.IsVisible = false;
        Viewport.SizeChanged += (_, _) => { if (_zoom <= 0 || !_fitted) FitToView(); };
        SliderLayerOpacity.AddHandler(PointerReleasedEvent, (_, _) => CommitLayerOpacity(), RoutingStrategies.Tunnel | RoutingStrategies.Bubble, true);
        AddHandler(KeyDownEvent, Window_KeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, (_, e) => { if (e.Key == Key.Space) _spaceHeld = false; }, RoutingStrategies.Tunnel);
        Closed += (_, _) => { if (_canvas != IntPtr.Zero) { TwoDNative.TwoD_Destroy(_canvas); _canvas = IntPtr.Zero; } };

        NewCanvas(width, height);
        ApplyChrome();
    }

    bool _fitted;

    // ── canvas lifetime ────────────────────────────────────────────────────────────────────────────
    void NewCanvas(int w, int h)
    {
        var c = TwoDNative.TwoD_Create(w, h);
        if (c == IntPtr.Zero) { SetStatus($"Could not create a {w}×{h} canvas"); return; }
        _docPath = null;
        AdoptCanvas(c);
    }

    // Makes `c` the window's canvas (new or loaded), replacing and freeing the previous one.
    void AdoptCanvas(IntPtr c)
    {
        TwoDNative.TwoD_GetSize(c, out int w, out int h);
        if (_canvas != IntPtr.Zero) TwoDNative.TwoD_Destroy(_canvas);
        _canvas = c;
        _w = w; _h = h;
        _bitmap = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        CanvasImage.Source = _bitmap;
        ApplyBrush();
        Refresh();
        RefreshLayers();
        _fitted = false;
        FitToView();
        Title = _docPath != null ? $"HENGINE Paint - {System.IO.Path.GetFileName(_docPath)}" : $"HENGINE Paint - {w}×{h}";
    }

    // ── .hzpaint documents ──
    string? _docPath;
    static readonly FilePickerFileType PaintFileType = new("HENGINE painting") { Patterns = new[] { "*" + PaintDocument.Extension } };

    async void BtnSave_Click(object? sender, RoutedEventArgs e)
    {
        if (_painting) return;
        string? path = _docPath;
        if (path == null)
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save painting", SuggestedFileName = "painting" + PaintDocument.Extension,
                DefaultExtension = PaintDocument.Extension, FileTypeChoices = new[] { PaintFileType },
            });
            path = file?.TryGetLocalPath();
            if (path == null) return;
        }
        SaveDocument(path);
    }

    public void SaveDocument(string path)
    {
        try
        {
            PaintDocument.Save(_canvas, path);
            _docPath = path;
            Title = $"HENGINE Paint - {System.IO.Path.GetFileName(path)}";
            SetStatus($"Saved {System.IO.Path.GetFileName(path)} ({TwoDNative.TwoD_GetLayerCount(_canvas)} layers)");
        }
        catch (Exception ex) { SetStatus("Save failed: " + ex.Message); }
    }

    async void BtnOpen_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Open painting", FileTypeFilter = new[] { PaintFileType } });
        if (files.Count > 0 && files[0].TryGetLocalPath() is string path) OpenDocument(path);
    }

    public void OpenDocument(string path)
    {
        if (_painting) return;
        try
        {
            var c = PaintDocument.Load(path);
            _docPath = path;
            AdoptCanvas(c);
            SetStatus($"Opened {System.IO.Path.GetFileName(path)}");
        }
        catch (Exception ex) { SetStatus($"Can't open {System.IO.Path.GetFileName(path)}: {ex.Message}"); }
    }

    // Opens a PNG/JPEG/BMP as a new one-layer painting (Save then asks for a .hzpaint name).
    public void ImportImage(string path)
    {
        if (_painting) return;
        try
        {
            var c = PaintDocument.ImportImage(path);
            _docPath = null;
            AdoptCanvas(c);
            Title = $"HENGINE Paint - {System.IO.Path.GetFileName(path)} (imported)";
            SetStatus($"Imported {System.IO.Path.GetFileName(path)}");
        }
        catch (Exception ex) { SetStatus($"Can't import {System.IO.Path.GetFileName(path)}: {ex.Message}"); }
    }

    // Blit whatever the engine changed since last time into the bitmap.
    void Refresh()
    {
        if (_canvas == IntPtr.Zero || _bitmap == null) return;
        var r = new int[4];
        if (TwoDNative.TwoD_TakeDirtyRect(_canvas, r) != 0)
        {
            using (var fb = _bitmap.Lock())
                TwoDNative.TwoD_Composite(_canvas, fb.Address, fb.RowBytes, r[0], r[1], r[2], r[3], 1);
            CanvasImage.InvalidateVisual();
        }
        TwoDNative.TwoD_GetHistory(_canvas, out int u, out int re);
        BtnUndo.IsEnabled = u > 0;
        BtnRedo.IsEnabled = re > 0;
    }

    // ── view transform ─────────────────────────────────────────────────────────────────────────────
    void FitToView()
    {
        var vb = Viewport.Bounds;
        if (vb.Width < 10 || vb.Height < 10 || _w == 0) return;
        _zoom = Math.Min(1.0, Math.Min((vb.Width - 40) / _w, (vb.Height - 40) / _h));
        _pan = new Point((vb.Width - _w * _zoom) / 2, (vb.Height - _h * _zoom) / 2);
        _fitted = true;
        ApplyView();
    }

    void ApplyView()
    {
        double dw = _w * _zoom, dh = _h * _zoom;
        foreach (var c in new Control[] { CanvasImage, PageShadow })
        {
            Canvas.SetLeft(c, _pan.X); Canvas.SetTop(c, _pan.Y);
            c.Width = dw; c.Height = dh;
        }
        RenderOptions.SetBitmapInterpolationMode(CanvasImage, _zoom >= 2 ? BitmapInterpolationMode.None : BitmapInterpolationMode.HighQuality);
        UpdateStatus(null);
    }

    Point ToCanvas(Point p) => new((p.X - _pan.X) / _zoom, (p.Y - _pan.Y) / _zoom);

    void ZoomAt(Point screen, double factor)
    {
        double z = Math.Clamp(_zoom * factor, 0.05, 32);
        var c = ToCanvas(screen);
        _zoom = z;
        _pan = new Point(screen.X - c.X * z, screen.Y - c.Y * z);
        ApplyView();
        UpdateCursor(screen);
    }

    // ── input ──────────────────────────────────────────────────────────────────────────────────────
    static float Pressure(PointerEventArgs e, PointerPoint pt) =>
        e.Pointer.Type == PointerType.Pen ? Math.Clamp(pt.Properties.Pressure, 0.05f, 1f) : 1f;

    void Viewport_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        Viewport.Focus();
        var pt = e.GetCurrentPoint(Viewport);
        if (pt.Properties.IsMiddleButtonPressed || (pt.Properties.IsLeftButtonPressed && _spaceHeld))
        {
            _panning = true;
            _panGrab = new Point(pt.Position.X - _pan.X, pt.Position.Y - _pan.Y);
            e.Pointer.Capture(Viewport);
            return;
        }
        if (!pt.Properties.IsLeftButtonPressed || _canvas == IntPtr.Zero) return;
        var c = ToCanvas(pt.Position);
        switch (_tool)
        {
            case Tool.Brush:
            case Tool.Eraser:
                _painting = true;
                TwoDNative.TwoD_BeginStroke(_canvas, (float)c.X, (float)c.Y, Pressure(e, pt));
                e.Pointer.Capture(Viewport);
                break;
            case Tool.Fill:
                int n = TwoDNative.TwoD_FloodFill(_canvas, (int)Math.Floor(c.X), (int)Math.Floor(c.Y), (float)SliderTolerance.Value);
                SetStatus(n > 0 ? $"Filled {n:N0} px" : "Nothing to fill there");
                break;
            case Tool.Picker:
                var rgba = new float[4];
                if (TwoDNative.TwoD_SampleColor(_canvas, (int)Math.Floor(c.X), (int)Math.Floor(c.Y), rgba) != 0 && rgba[3] > 0)
                    SetColor(Color.FromRgb((byte)Math.Round(rgba[0] * 255), (byte)Math.Round(rgba[1] * 255), (byte)Math.Round(rgba[2] * 255)));
                break;
        }
        Refresh();
    }

    void Viewport_PointerMoved(object? sender, PointerEventArgs e)
    {
        var pos = e.GetPosition(Viewport);
        if (_panning)
        {
            _pan = new Point(pos.X - _panGrab.X, pos.Y - _panGrab.Y);
            ApplyView();
            return;
        }
        if (_painting)
        {
            // pens report more samples than move events; use them all for smooth strokes
            foreach (var p in e.GetIntermediatePoints(Viewport))
            {
                var c = ToCanvas(p.Position);
                TwoDNative.TwoD_StrokeTo(_canvas, (float)c.X, (float)c.Y, Pressure(e, p));
            }
            Refresh();
        }
        UpdateCursor(pos);
        UpdateStatus(ToCanvas(pos));
    }

    void Viewport_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        e.Pointer.Capture(null);
        if (_panning) { _panning = false; return; }
        if (_painting)
        {
            _painting = false;
            TwoDNative.TwoD_EndStroke(_canvas);
            Refresh();
        }
    }

    void Viewport_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        ZoomAt(e.GetPosition(Viewport), e.Delta.Y > 0 ? 1.15 : 1 / 1.15);
        e.Handled = true;
    }

    void UpdateCursor(Point screen)
    {
        bool round = _tool is Tool.Brush or Tool.Eraser;
        BrushCursor.IsVisible = round && !_panning;
        if (!round) return;
        double d = Math.Max(4, SliderSize.Value * _zoom);
        BrushCursor.Width = d; BrushCursor.Height = d;
        Canvas.SetLeft(BrushCursor, screen.X - d / 2);
        Canvas.SetTop(BrushCursor, screen.Y - d / 2);
    }

    void Window_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is TextBox) return;
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        switch (e.Key)
        {
            case Key.Z when ctrl && e.KeyModifiers.HasFlag(KeyModifiers.Shift): DoRedo(); break;
            case Key.Z when ctrl: DoUndo(); break;
            case Key.Y when ctrl: DoRedo(); break;
            case Key.S when ctrl: BtnSave_Click(null, new RoutedEventArgs()); break;
            case Key.O when ctrl: BtnOpen_Click(null, new RoutedEventArgs()); break;
            case Key.B: SelectTool(Tool.Brush); break;
            case Key.E: SelectTool(Tool.Eraser); break;
            case Key.G: SelectTool(Tool.Fill); break;
            case Key.I: SelectTool(Tool.Picker); break;
            case Key.OemOpenBrackets: SliderSize.Value = Math.Max(1, SliderSize.Value / 1.2); break;
            case Key.OemCloseBrackets: SliderSize.Value = Math.Min(300, SliderSize.Value * 1.2); break;
            case Key.D0: FitToView(); break;
            case Key.Space: _spaceHeld = true; break;
            default: return;
        }
        e.Handled = true;
    }

    // ── tools / brush ──────────────────────────────────────────────────────────────────────────────
    void Tool_Click(object? sender, RoutedEventArgs e)
    {
        if (sender == ToolBrush) SelectTool(Tool.Brush);
        else if (sender == ToolEraser) SelectTool(Tool.Eraser);
        else if (sender == ToolFill) SelectTool(Tool.Fill);
        else SelectTool(Tool.Picker);
    }

    void SelectTool(Tool t)
    {
        _tool = t;
        ToolBrush.IsChecked = t == Tool.Brush; ToolEraser.IsChecked = t == Tool.Eraser;
        ToolFill.IsChecked = t == Tool.Fill; ToolPicker.IsChecked = t == Tool.Picker;
        Viewport.Cursor = new Cursor(t is Tool.Fill or Tool.Picker ? StandardCursorType.Hand : StandardCursorType.Cross);
        ApplyBrush();
    }

    void BrushSetting_Changed(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (TxtSize != null) TxtSize.Text = ((int)SliderSize.Value).ToString();
        if (TxtOpacity != null) TxtOpacity.Text = $"{SliderOpacity.Value * 100:0}%";
        ApplyBrush();
    }

    void ApplyBrush()
    {
        if (_canvas == IntPtr.Zero || SliderSize == null) return;
        TwoDNative.TwoD_SetBrush(_canvas, (float)SliderSize.Value, (float)SliderHardness.Value, (float)SliderOpacity.Value, 0.12f,
                                 _color.R / 255f, _color.G / 255f, _color.B / 255f, _tool == Tool.Eraser ? 1 : 0);
    }

    bool _pickerHooked;
    void HookColorPicker()
    {
        if (_pickerHooked || ColorSwatch == null) return;
        _pickerHooked = true;
        global::HENGINE.XimeColorPicker.AttachTo(ColorSwatch, () => new[] { _color.R / 255f, _color.G / 255f, _color.B / 255f },
            (r, g, b) => SetColor(Color.FromRgb((byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255))));
    }

    void SetColor(Color c)
    {
        HookColorPicker();
        _color = c;
        ColorSwatch.Background = new SolidColorBrush(c);
        TxtHex.Text = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        TxtHex.ClearValue(TextBox.BorderBrushProperty);
        if (_tool is Tool.Eraser or Tool.Picker) SelectTool(Tool.Brush); else ApplyBrush();
    }

    void CommitHex()
    {
        var t = (TxtHex.Text ?? "").Trim();
        if (!t.StartsWith('#')) t = "#" + t;
        if (t.Length == 7 && Color.TryParse(t, out var c)) SetColor(c);
        else TxtHex.BorderBrush = Brushes.IndianRed;
    }
    void TxtHex_KeyDown(object? sender, KeyEventArgs e) { if (e.Key == Key.Enter) { CommitHex(); Viewport.Focus(); } }
    void TxtHex_LostFocus(object? sender, RoutedEventArgs e) => CommitHex();

    // ── history ────────────────────────────────────────────────────────────────────────────────────
    void DoUndo() { if (!_painting && TwoDNative.TwoD_Undo(_canvas) != 0) { Refresh(); RefreshLayers(); } }
    void DoRedo() { if (!_painting && TwoDNative.TwoD_Redo(_canvas) != 0) { Refresh(); RefreshLayers(); } }
    void BtnUndo_Click(object? sender, RoutedEventArgs e) => DoUndo();
    void BtnRedo_Click(object? sender, RoutedEventArgs e) => DoRedo();

    // ── layers ─────────────────────────────────────────────────────────────────────────────────────
    // The list shows the top layer first; engine index = count - 1 - list index.
    void RefreshLayers()
    {
        if (_canvas == IntPtr.Zero) return;
        _refreshingLayers = true;
        int n = TwoDNative.TwoD_GetLayerCount(_canvas), active = TwoDNative.TwoD_GetActiveLayer(_canvas);
        LayerList.Items.Clear();
        for (int li = n - 1; li >= 0; li--)
        {
            var name = new StringBuilder(128);
            TwoDNative.TwoD_GetLayerInfo(_canvas, li, name, name.Capacity, out float op, out int vis);
            int index = li;
            var eye = new CheckBox { IsChecked = vis != 0, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, MinWidth = 0 };
            eye.IsCheckedChanged += (_, _) =>
            {
                if (_refreshingLayers) return;
                TwoDNative.TwoD_GetLayerInfo(_canvas, index, new StringBuilder(4), 4, out float o, out _);
                TwoDNative.TwoD_SetLayerProps(_canvas, index, o, eye.IsChecked == true ? 1 : 0, 1);
                Refresh();
            };
            var row = new DockPanel();
            DockPanel.SetDock(eye, Dock.Left);
            row.Children.Add(eye);
            row.Children.Add(new TextBlock
            {
                Text = $"{name}{(op < 0.999f ? $"  ({op * 100:0}%)" : "")}", FontSize = 12, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Foreground = new SolidColorBrush(Color.Parse(vis != 0 ? "#E0E0E8" : "#6A6A78")),
            });
            LayerList.Items.Add(new ListBoxItem { Content = row, Tag = li, Padding = new Thickness(6, 2) });
        }
        LayerList.SelectedIndex = n - 1 - active;
        TwoDNative.TwoD_GetLayerInfo(_canvas, active, new StringBuilder(4), 4, out float aop, out _);
        SliderLayerOpacity.Value = aop;
        TxtLayerOpacity.Text = $"{aop * 100:0}%";
        _refreshingLayers = false;
    }

    int ActiveLayer => TwoDNative.TwoD_GetActiveLayer(_canvas);

    void LayerList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_refreshingLayers || LayerList.SelectedItem is not ListBoxItem { Tag: int li }) return;
        TwoDNative.TwoD_SetActiveLayer(_canvas, li);
        RefreshLayers();
    }

    void SliderLayerOpacity_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_refreshingLayers || _canvas == IntPtr.Zero) return;
        int li = ActiveLayer;
        TwoDNative.TwoD_GetLayerInfo(_canvas, li, new StringBuilder(4), 4, out float cur, out int vis);
        if (_opacityDragStartValue < 0) _opacityDragStartValue = cur;
        TwoDNative.TwoD_SetLayerProps(_canvas, li, (float)e.NewValue, vis, 0);  // live, no history entry
        TxtLayerOpacity.Text = $"{e.NewValue * 100:0}%";
        Refresh();
    }

    // one undo step per slider drag, recorded on release
    void CommitLayerOpacity()
    {
        if (_opacityDragStartValue < 0 || _canvas == IntPtr.Zero) return;
        int li = ActiveLayer;
        TwoDNative.TwoD_GetLayerInfo(_canvas, li, new StringBuilder(4), 4, out float now, out int vis);
        TwoDNative.TwoD_CommitLayerProps(_canvas, li, _opacityDragStartValue, vis, now, vis);
        _opacityDragStartValue = -1;
        Refresh();
        RefreshLayers();
    }

    void BtnAddLayer_Click(object? sender, RoutedEventArgs e) { TwoDNative.TwoD_AddLayer(_canvas, null); Refresh(); RefreshLayers(); }
    void BtnDeleteLayer_Click(object? sender, RoutedEventArgs e)
    {
        if (TwoDNative.TwoD_DeleteLayer(_canvas, ActiveLayer) == 0) SetStatus("The last layer can't be deleted");
        Refresh(); RefreshLayers();
    }
    void BtnLayerUp_Click(object? sender, RoutedEventArgs e)
    {
        int li = ActiveLayer;
        if (li < TwoDNative.TwoD_GetLayerCount(_canvas) - 1) TwoDNative.TwoD_MoveLayer(_canvas, li, li + 1);
        Refresh(); RefreshLayers();
    }
    void BtnLayerDown_Click(object? sender, RoutedEventArgs e)
    {
        int li = ActiveLayer;
        if (li > 0) TwoDNative.TwoD_MoveLayer(_canvas, li, li - 1);
        Refresh(); RefreshLayers();
    }
    void BtnClearLayer_Click(object? sender, RoutedEventArgs e) { TwoDNative.TwoD_ClearLayer(_canvas, ActiveLayer); Refresh(); }

    // ── file ───────────────────────────────────────────────────────────────────────────────────────
    void NewCanvas_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string s } && s.Split('x') is { Length: 2 } p &&
            int.TryParse(p[0], out int w) && int.TryParse(p[1], out int h))
            NewCanvas(w, h);
    }

    async void BtnExport_Click(object? sender, RoutedEventArgs e)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export PNG", SuggestedFileName = "painting.png",
            FileTypeChoices = new[] { new FilePickerFileType("PNG image") { Patterns = new[] { "*.png" } } },
        });
        if (file == null) return;
        try
        {
            // composite without the checkerboard so transparency survives
            using var outBmp = new WriteableBitmap(new PixelSize(_w, _h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            using (var fb = outBmp.Lock()) TwoDNative.TwoD_Composite(_canvas, fb.Address, fb.RowBytes, 0, 0, _w, _h, 0);
            await using var s = await file.OpenWriteAsync();
            outBmp.Save(s);
            SetStatus($"Exported {file.Name}");
        }
        catch (Exception ex) { SetStatus("Export failed: " + ex.Message); }
    }

    // ── status ─────────────────────────────────────────────────────────────────────────────────────
    string _message = "";
    void SetStatus(string msg) { _message = msg; UpdateStatus(null); }

    void UpdateStatus(Point? canvasPos)
    {
        if (TxtStatus == null) return;
        string pos = canvasPos is Point p && p.X >= 0 && p.Y >= 0 && p.X < _w && p.Y < _h ? $"  ·  {(int)p.X}, {(int)p.Y}" : "";
        TxtStatus.Text = $"{_w}×{_h}  ·  {_zoom * 100:0}%{pos}{(_message.Length > 0 ? "  ·  " + _message : "")}";
    }
}
