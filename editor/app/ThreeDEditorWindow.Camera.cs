using System;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// The scene camera, Blender style (viewport_camera.inc in the viewport): lens (focal length / sensor), clipping,
// output resolution (the camera frame and F12's default size), depth of field for the path tracer, and the camera
// view: Numpad 0 looks through the camera, Ctrl+Alt+Numpad 0 moves it to the current view, Lock Camera to View
// makes navigation move the camera.
public partial class ThreeDEditorWindow
{
    private EditorProject.CameraSettings _camera = new();
    private bool _cameraView;
    private bool _buildingCamUi;

    public int CameraResolutionX => CamFor(_activeCamera).ResolutionX;
    public int CameraResolutionY => CamFor(_activeCamera).ResolutionY;

    private void SendCamera() => SendLightsAndCameras();

    private void CameraEdited(string label)
    {
        SendCameraFor(_camUiId);
        if (_camUiId != _activeCamera) SendCameraFor(_activeCamera);
        MarkChanged(label);
    }

    private void RebuildCameraUi()
    {
        if (CameraPropsPanel == null) return;
        _buildingCamUi = true;
        try { BuildCameraUi(); }
        finally { _buildingCamUi = false; }
    }

    private Control CSlider(string label, double min, double max, double value, Action<float> set, string undo, double? def = null) =>
        SliderRow(label, min, max, value, v => { if (_buildingCamUi) return; set((float)v); CameraEdited(undo); }, def: def);

    private void BuildCameraUi()
    {
        var p = CameraPropsPanel!;
        p.Children.Clear();
        var c = CamFor(_camUiId);
        bool isActive = _camUiId == _activeCamera;
        p.Children.Add(new TextBlock
        {
            Text = CameraName(_camUiId) + (isActive ? "   (active camera)" : ""), FontSize = 11, FontWeight = FontWeight.Bold,
            Foreground = new SolidColorBrush(Color.Parse(isActive ? "#FFC94A" : "#F0F0F5")),
        });
        if (!isActive)
            p.Children.Add(Btn("Set Active Camera", "Numpad 0 looks through this camera and F12 renders it (Ctrl+Numpad 0 in Blender)", () => SetActiveCamera(_camUiId)));

        p.Children.Add(Hint("Camera view, Align Camera to View and Lock Camera to View are in the viewport's View menu."));

        p.Children.Add(Section("LENS"));
        p.Children.Add(CSlider("Focal Length", 8, 300, c.FocalLength, v => c.FocalLength = v, "Focal length", def: Def(c, "FocalLength")));
        p.Children.Add(Hint($"{c.FocalLength:0} mm  =  {HorizontalFov(c):0.0}° horizontal field of view"));
        p.Children.Add(CSlider("Sensor (mm)", 4, 70, c.SensorWidth, v => c.SensorWidth = v, "Sensor width", def: Def(c, "SensorWidth")));
        p.Children.Add(CSlider("Clip Start", 0.01, 10, c.ClipStart, v => c.ClipStart = v, "Clip start", def: Def(c, "ClipStart")));
        p.Children.Add(CSlider("Clip End", 10, 5000, c.ClipEnd, v => c.ClipEnd = v, "Clip end", def: Def(c, "ClipEnd")));

        p.Children.Add(Section("OUTPUT"));
        var rx = new NumericUpDown { Minimum = 16, Maximum = 8192, Value = c.ResolutionX, Increment = 16, FormatString = "0", FontSize = 10, Width = 90 };
        var ry = new NumericUpDown { Minimum = 16, Maximum = 8192, Value = c.ResolutionY, Increment = 16, FormatString = "0", FontSize = 10, Width = 90 };
        rx.ValueChanged += (_, e) => { if (_buildingCamUi || e.NewValue is not decimal v) return; c.ResolutionX = (int)v; CameraEdited("Resolution"); };
        ry.ValueChanged += (_, e) => { if (_buildingCamUi || e.NewValue is not decimal v) return; c.ResolutionY = (int)v; CameraEdited("Resolution"); };
        p.Children.Add(Row("Resolution X", rx));
        p.Children.Add(Row("Resolution Y", ry));
        var presets = new WrapPanel();
        foreach (var (name, w, h) in new[] { ("HD", 1920, 1080), ("4K", 3840, 2160), ("Square", 1080, 1080), ("Portrait", 1080, 1920), ("Cinema", 2048, 858) })
            presets.Children.Add(Btn(name, $"{w} x {h}", () => { c.ResolutionX = w; c.ResolutionY = h; CameraEdited($"Resolution {name}"); RebuildCameraUi(); }));
        p.Children.Add(presets);

        p.Children.Add(Section("DEPTH OF FIELD"));
        var dof = new CheckBox { Content = "Depth of Field", IsChecked = c.DepthOfField, FontSize = 10, Foreground = new SolidColorBrush(Color.Parse("#F0F0F5")) };
        dof.IsCheckedChanged += (_, _) => { if (_buildingCamUi) return; c.DepthOfField = dof.IsChecked == true; CameraEdited("Depth of field"); RebuildCameraUi(); };
        p.Children.Add(dof);
        if (c.DepthOfField)
        {
            p.Children.Add(CSlider("Focus Distance", 0.1, 100, c.FocusDistance, v => c.FocusDistance = v, "Focus distance", def: Def(c, "FocusDistance")));
            p.Children.Add(CSlider("F-Stop", 0.5, 32, c.FStop, v => c.FStop = v, "F-stop", def: Def(c, "FStop")));
            p.Children.Add(Hint("Blur shows in Aetheris renders: F12, and Rendered mode while looking through the camera. Lower f-stop = more blur."));
        }

        p.Children.Add(Section("RENDER REGION"));
        var region = new CheckBox { Content = "Render Region (F12)", IsChecked = c.UseRenderRegion, FontSize = 10, Foreground = new SolidColorBrush(Color.Parse("#F0F0F5")) };
        region.IsCheckedChanged += (_, _) => { if (_buildingCamUi) return; c.UseRenderRegion = region.IsChecked == true; CameraEdited("Render region"); RebuildCameraUi(); };
        p.Children.Add(region);
        if (c.UseRenderRegion)
        {
            p.Children.Add(CSlider("X Offset", 0, 1, c.RegionX, v => c.RegionX = v, "Region X", def: Def(c, "RegionX")));
            p.Children.Add(CSlider("Y Offset", 0, 1, c.RegionY, v => c.RegionY = v, "Region Y", def: Def(c, "RegionY")));
            p.Children.Add(CSlider("Width", 0.01, 1, c.RegionW, v => c.RegionW = v, "Region W", def: Def(c, "RegionW")));
            p.Children.Add(CSlider("Height", 0.01, 1, c.RegionH, v => c.RegionH = v, "Region H", def: Def(c, "RegionH")));
            p.Children.Add(Hint("Fraction of the image to render (0 to 1)."));
        }
    }

    // ── View menu: camera view controls, shown while at least one camera exists ──
    private bool AnyCamera => !_builtinCameraDeleted || _extraCameras.Count > 0;

    private void ViewMenu_Opening(object? sender, EventArgs e)
    {
        bool has = AnyCamera;
        foreach (var c in new Control?[] { ViewCamSeparator, ViewCamHeader, ViewCamToggle, ViewCamAlign, ViewCamLock })
            if (c != null) c.IsVisible = has;
        if (!has) return;
        if (ViewCamHeader != null) ViewCamHeader.Header = "CAMERA  ·  " + CameraName(_activeCamera);
        if (ViewCamToggle != null) ViewCamToggle.Header = _cameraView ? "Leave Camera View (Numpad 0)" : "View Through Camera (Numpad 0)";
        if (ViewCamLock != null) ViewCamLock.IsChecked = CamFor(_activeCamera).LockToView;
    }

    private void ViewCamToggle_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_camera_view", data = new { mode = _cameraView ? 0 : 1 } }));

    private void ViewCamAlign_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        _controller.SendMessage("{\"type\": \"ipc_camera_to_view\"}");

    private void ViewCamLock_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var c = CamFor(_activeCamera);
        c.LockToView = !c.LockToView;
        if (ViewCamLock != null) ViewCamLock.IsChecked = c.LockToView;
        SendCameraFor(_activeCamera);
        MarkChanged("Lock camera to view");
        if (_camUiId == _activeCamera) RebuildCameraUi();
    }

    private static double HorizontalFov(EditorProject.CameraSettings c)
    {
        double aspect = (double)c.ResolutionX / Math.Max(1, c.ResolutionY);
        double t = c.SensorWidth * 0.5 / Math.Max(0.1, c.FocalLength);   // Auto fit: the sensor spans the longer side
        double th = aspect >= 1 ? t : t * aspect;
        return 2 * Math.Atan(th) * 180 / Math.PI;
    }
}
