using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using HENGINE.Engine.App.Ui.Bridge;
using HENGINE.Core;

namespace HENGINE;

// UV mapping + material textures for the 3D editor:
//  * the "UV MAPPING" inspector card (unwrap operators, UV grid preview, UV Editor window)
//  * image textures: every Image Texture node's file is decoded here (Avalonia), cached as raw RGBA and
//    handed to the engine per texture slot ("ipc_set_texture"), which uploads it for the material shader.
public partial class ThreeDEditorWindow
{
    private UVEditorWindow? _uvWindow;

    // ── UV operators on the active object's base cage (one undo step each) ──
    private void UVOp_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Avalonia.Controls.Button { Tag: string op }) return;
        ApplyUVOp(op);
    }

    public void ApplyUVOp(string op)
    {
        Action<PolyData>? fn = op switch
        {
            "smart" => p => UVTools.Smart(p),
            "cube" => UVTools.Cube,
            "cylinder" => UVTools.Cylinder,
            "sphere" => UVTools.Sphere,
            "planar_x" => p => UVTools.Planar(p, 0),
            "planar_y" => p => UVTools.Planar(p, 1),
            "planar_z" => p => UVTools.Planar(p, 2),
            "reset" => UVTools.Reset,
            "pack" => p => { if (p.UVs == null) UVTools.Smart(p); else UVTools.Pack(p); },
            _ => null,
        };
        if (fn == null) return;
        string label = op switch
        {
            "smart" => "Smart UV Project", "cube" => "Cube Projection", "cylinder" => "Cylinder Projection", "sphere" => "Sphere Projection",
            "reset" => "Reset UVs", "pack" => "Pack Islands", _ => "Project From Axis",
        };
        SetObjectUVs(p => { fn(p); return true; }, label);
    }

    // Edits the active object's cage UVs. A sculpted object's current shape becomes its cage first.
    public void SetObjectUVs(Func<PolyData, bool> edit, string label)
    {
        if (Active is not SceneObject o) { AppendLog("[EDITOR] Select a mesh object first"); return; }
        if (_editMode) SetEditMode(false);
        _ = DiscreteEdit(() =>
        {
            PolyData cage;
            if (_isSculpted || o.IsSculpted)
            {
                cage = PMesh.FromTriangles(_currentCubeMesh).ToPoly();
                if (_modifiers.Count > 0) AppendLog($"[EDITOR] {label}: sculpted shape (with its modifiers) is now the base mesh");
                _modifiers.Clear();
                RebuildModifierUi();
                _isSculpted = false;
            }
            else cage = o.BaseCage.Clone();
            if (!edit(cage)) return null;
            o.BasePoly = cage;
            _defaultCubeMesh = cage.ToMesh();
            if (ModifierStack.IsEmpty(_modifiers)) _currentCubeMesh = _defaultCubeMesh;
            SaveActive();
            if (ModifierStack.IsEmpty(_modifiers)) SendPolyToEngine(o.Id, o.BaseCage);
            else RebuildCubeMesh();
            _uvWindow?.Refresh();
            AppendLog($"[EDITOR] {label}: {o.Name}");
            return label;
        });
    }

    private void ChkUVChecker_Changed(object? sender, RoutedEventArgs e)
    {
        if (_isEngineLinked)
            _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_set_uv_checker", on = ChkUVChecker?.IsChecked == true }));
    }

    private void BtnUVEditor_Click(object? sender, RoutedEventArgs e)
    {
        if (_uvDocked) return;   // UVMap mode already shows it in place of the Inspector
        if (_uvWindow != null) { _uvWindow.Activate(); return; }
        _uvWindow = new UVEditorWindow(this);
        _uvWindow.Closed += (_, _) => _uvWindow = null;
        _uvWindow.Show(this);
    }

    // For the UV editor.
    public PolyData? ActiveCage => Active is SceneObject o && !(_isSculpted || o.IsSculpted) ? o.BaseCage : null;
    public string? ActiveObjectName => Active?.Name;
    public string? ActiveTexturePath =>
        _materialGlsl.Length > 0 ? ShaderGraphCompiler.Compile(_materialGraph).Images.FirstOrDefault(p => !string.IsNullOrEmpty(p)) : null;

    // ── mesh UVs on the way to the engine ──
    private static float[]? CornerUVs(PolyData p) => p.UVs == null ? null : p.ToMesh().CornerUV;

    // ── textures ──
    private void SendTexturesToEngine(string id, ShaderGraph graph, bool applied)
    {
        if (!_isEngineLinked) return;
        var compiled = applied ? ShaderGraphCompiler.Compile(graph) : null;
        var images = compiled?.Images ?? new List<string>();
        for (int slot = 0; slot < 4; slot++)
        {
            string path = slot < images.Count ? images[slot] : "";
            bool video = compiled != null && slot < compiled.Videos.Count && compiled.Videos[slot];
            SetVideoTexture(id, slot, video && !string.IsNullOrEmpty(path) ? path : null);   // starts / stops the frame stream
            if (video) continue;
            string raw = "";
            if (!string.IsNullOrEmpty(path))
            {
                try { raw = RawTexture(path); }
                catch (Exception ex) { AppendLog($"[EDITOR] Texture '{Path.GetFileName(path)}' could not be loaded: {ex.Message}"); }
            }
            _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_set_texture", data = new { entity_id = id, slot, path = raw } }));
        }
        // the path tracer can't run GLSL: it gets the graph's constant PBR values (and the base colour image)
        var pt = applied ? ShaderGraphCompiler.EvaluateForPathTracer(graph) : null;
        _controller.SendMessage(JsonSerializer.Serialize(new
        {
            type = "ipc_set_pt_material",
            data = new
            {
                entity_id = id, set = pt != null,
                @base = pt?.Base ?? new[] { 0.8f, 0.8f, 0.8f }, metallic = pt?.Metallic ?? 0, roughness = pt?.Roughness ?? 0.5f,
                emission = pt?.Emission ?? new[] { 0f, 0f, 0f }, tex_slot = pt?.TexSlot ?? -1,
                transmission = pt?.Transmission ?? 0f, ior = pt?.IOR ?? 1.45f, alpha = pt?.Alpha ?? 1f, thin_wall = pt?.ThinWall ?? false,
                sheen = pt?.Sheen ?? 0f, lustre = pt?.Lustre ?? 0.5f, microdetail = pt?.Microdetail ?? 0f, subsurface = pt?.Subsurface ?? 0f,
                clearcoat = pt?.Clearcoat ?? 0f, coat_spread = pt?.CoatSpread ?? 0.1f, anisotropy = pt?.Anisotropy ?? 0f, clip = pt?.Clip ?? 0f, alpha_tex = pt?.AlphaTex ?? false,
            },
        }));
    }

    // ── Render Image (F12) ──
    private RenderWindow? _renderWindow;

    public void OpenRenderWindow(bool startNow)
    {
        if (!_isEngineLinked) { AppendLog("[EDITOR] Rendering needs the engine to be running"); return; }
        if (_renderWindow == null)
        {
            double aspect = ViewportContainer?.Bounds.Height > 0 ? ViewportContainer.Bounds.Width / ViewportContainer.Bounds.Height : 16.0 / 9;
            var cam = CamFor(_activeCamera);
            _renderWindow = new RenderWindow(
                (w, h, samples, bounces) => _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_render_image", data = new { width = w, height = h, samples, bounces, time_limit = EngineSettings.GetDouble(EngineSettings.RenderTimeLimit, 0), rx = cam.UseRenderRegion ? cam.RegionX : 0f, ry = cam.UseRenderRegion ? cam.RegionY : 0f, rw = cam.UseRenderRegion ? cam.RegionW : 1f, rh = cam.UseRenderRegion ? cam.RegionH : 1f } })),
                () => _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_render_cancel" })),
                aspect, RenderAnimation, CancelRenderAnimation, camera: (CameraResolutionX, CameraResolutionY),
                compositor: _compositor, compositorChanged: () => MarkChanged("Compositor"));
            _renderWindow.Closed += (_, _) => _renderWindow = null;
            _renderWindow.Show(this);
        }
        else _renderWindow.Activate();
        if (startNow) _renderWindow.StartRender();
    }

    private void BtnRender_Click(object? sender, RoutedEventArgs e) => OpenRenderWindow(startNow: false);

    private void OnRenderMessage(string type, JsonElement root)
    {
        if (_renderWindow == null) return;
        if (type == "render_progress")
            _renderWindow.OnProgress(root.GetProperty("samples").GetInt32(), root.GetProperty("total").GetInt32(), root.GetProperty("seconds").GetDouble());
        else
            _renderWindow.OnDone(root.TryGetProperty("ok", out var ok) && ok.GetBoolean(),
                root.TryGetProperty("path", out var p) ? p.GetString() : null,
                root.TryGetProperty("width", out var w) ? w.GetInt32() : 0, root.TryGetProperty("height", out var h) ? h.GetInt32() : 0,
                root.TryGetProperty("samples", out var sm) ? sm.GetInt32() : 0, root.TryGetProperty("seconds", out var sec) ? sec.GetDouble() : 0,
                root.TryGetProperty("error", out var er) ? er.GetString() : null,
                root.TryGetProperty("linear_path", out var lp) ? lp.GetString() : null);
    }

    // Decodes an image once into %TEMP%/HENGINE/textures/<hash>.rgba: int32 width, int32 height,
    // then RGBA8 rows bottom-up (OpenGL's texture origin), straight (not premultiplied) alpha.
    private static string RawTexture(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("file not found", path);
        string dir = Path.Combine(Path.GetTempPath(), "HENGINE", "textures");
        Directory.CreateDirectory(dir);
        string key = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes($"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}")));
        string outPath = Path.Combine(dir, key + ".rgba");
        if (File.Exists(outPath)) return outPath;

        using var bmp = new Bitmap(path);
        int w = bmp.PixelSize.Width, h = bmp.PixelSize.Height, stride = w * 4;
        var px = new byte[stride * h];
        var handle = GCHandle.Alloc(px, GCHandleType.Pinned);
        try { bmp.CopyPixels(new PixelRect(0, 0, w, h), handle.AddrOfPinnedObject(), px.Length, stride); }
        finally { handle.Free(); }
        bool bgra = bmp.Format == null || bmp.Format.Value.Equals(Avalonia.Platform.PixelFormats.Bgra8888);
        bool premul = bmp.AlphaFormat is null or Avalonia.Platform.AlphaFormat.Premul;
        var outBuf = new byte[8 + px.Length];
        BitConverter.GetBytes(w).CopyTo(outBuf, 0);
        BitConverter.GetBytes(h).CopyTo(outBuf, 4);
        for (int y = 0; y < h; y++)
        {
            int src = y * stride, dst = 8 + (h - 1 - y) * stride;
            for (int x = 0; x < w; x++, src += 4, dst += 4)
            {
                byte r = bgra ? px[src + 2] : px[src], g = px[src + 1], b = bgra ? px[src] : px[src + 2], a = px[src + 3];
                if (premul && a > 0 && a < 255)
                {
                    r = (byte)Math.Min(255, r * 255 / a); g = (byte)Math.Min(255, g * 255 / a); b = (byte)Math.Min(255, b * 255 / a);
                }
                outBuf[dst] = r; outBuf[dst + 1] = g; outBuf[dst + 2] = b; outBuf[dst + 3] = a;
            }
        }
        File.WriteAllBytes(outPath, outBuf);
        return outPath;
    }
}
