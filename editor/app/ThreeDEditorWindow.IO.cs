using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// File > Import / Export (Bridge/SceneIO.cs): glTF / GLB, FBX, OBJ, STL, PLY. An import adds objects as one undo
// step (through a project copy, like a script run); an export writes the evaluated meshes (modifiers applied),
// transforms, materials and, for glTF, the animation sampled per frame.
public partial class ThreeDEditorWindow
{
    static readonly FilePickerFileType ImportTypes = new("3D models") { Patterns = SceneIO.ImportExtensions.Select(e => "*" + e).ToArray() };

    private async void MenuImport_Click(object? sender, RoutedEventArgs e) => await ImportDialog();
    private async void MenuExport_Click(object? sender, RoutedEventArgs e) => await ExportDialog(selectedOnly: false);
    private async void MenuExportSelected_Click(object? sender, RoutedEventArgs e) => await ExportDialog(selectedOnly: true);
    private async void BtnLoadUsd_Click(object? sender, RoutedEventArgs e) => await ImportDialog();
    private async void BtnExportGltf_Click(object? sender, RoutedEventArgs e) => await ExportDialog(selectedOnly: false);

    private async Task ImportDialog()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import (hetrd, glTF, GLB, FBX, OBJ, STL, PLY, Collada, Alembic, USD, X3D, STEP)", AllowMultiple = true, FileTypeFilter = new[] { ImportTypes },
        });
        foreach (var f in files)
            if (f.TryGetLocalPath() is string p) await ImportFile(p);
    }

    public async Task ImportFile(string path)
    {
        if (!_isEngineLinked) { AppendLog("[IMPORT] The engine isn't running"); return; }
        string name = Path.GetFileName(path);
        AppendLog($"[IMPORT] Reading {name}...");
        IOScene scene;
        try { scene = await Task.Run(() => SceneIO.Import(path)); }
        catch (Exception ex) { AppendLog($"[IMPORT] {name}: {ex.Message}"); return; }
        foreach (var w in scene.Warnings.Distinct()) AppendLog($"[IMPORT] {name}: {w}");
        if (scene.Objects.Count == 0) { AppendLog($"[IMPORT] {name}: nothing to import"); return; }

        StopPlayback();
        var proj = EditorProject.FromJson((await GatherProject()).ToJson());
        string? first = null;
        int faces = 0, converted = 0;
        var matNotes = new List<string>();
        foreach (var io in scene.Objects)
        {
            int n = 1;
            while (proj.Objects.Any(x => x.Id == $"Mesh{n}")) n++;
            string id = $"Mesh{n}";
            first ??= id;
            faces += io.Poly.FaceCount;
            var od = new EditorProject.ObjectData
            {
                Id = id, Primitive = "cube", Name = SceneObject.UniqueName(io.Name, proj.Objects.Select(x => x.Name)),
                Color = (float[])io.Color.Clone(), Poly = EditorProject.PolyMeshData.From(io.Poly),
            };
            if (io.Material != null)
            {
                // every material in a file becomes an Aureon USR graph (AureonConvert); what Aureon cannot hold comes back as notes
                od.MaterialGraph = AureonConvert.From(io.Material, matNotes);
                od.MaterialApplied = true;
                converted++;
            }
            else
            {
                // STL, PLY, Alembic and the like carry no material: they still get an Aureon USR one (their colour), ready to edit
                od.MaterialGraph = MaterialFor(io);
                od.MaterialApplied = true;
            }
            proj.Objects.Add(od);
            proj.Transforms[id] = (float[])io.Transform.Clone();
        }
        // a model that came in as several parts (one per material, one per mesh) is parented to an Empty named after the file (Blender style)
        if (scene.Objects.Count > 1)
        {
            int en = 1;
            while (proj.Objects.Any(x => x.Id == $"Mesh{en}")) en++;
            string emptyId = $"Mesh{en}";
            var parts = proj.Objects.Skip(proj.Objects.Count - scene.Objects.Count).ToList();
            proj.Objects.Add(new EditorProject.ObjectData
            {
                Id = emptyId, Primitive = "empty", Name = SceneObject.UniqueName(Path.GetFileNameWithoutExtension(path), proj.Objects.Select(x => x.Name)),
                Poly = EditorProject.PolyMeshData.From(Primitives.MakePoly("empty")),
            });
            proj.Transforms[emptyId] = new float[] { 0, 0, 0, 0, 0, 0, 1, 1, 1 };
            foreach (var o in parts) o.ParentId = emptyId;
        }
        // a bake made before may hold motion for the ids these objects take (a deleted object's): forget it for them
        if (_physCache != null)
            foreach (var o in proj.Objects.Where(x => x.Physics == null || x.Physics.Type == PhysicsSettings.None))
            { _physCache.Transforms.Remove(o.Id); _physCache.Cloth.Remove(o.Id); _physCache.InitialTransforms.Remove(o.Id); }
        await ApplyProject(proj);
        if (converted > 0) AppendLog($"[IMPORT] {name}: {converted} material{(converted == 1 ? "" : "s")} converted to Aureon USR");
        foreach (var note in matNotes.Distinct()) AppendLog($"[IMPORT] {name}: {note}");
        if (first != null)
        {
            UpdateTreeViewSelection(first);
            _controller.SendMessage(System.Text.Json.JsonSerializer.Serialize(new { type = "ipc_select_entity", entity_id = first }));
        }
        await RecordDiscrete($"Import {name}");
        AppendLog($"[IMPORT] {name}: {scene.Objects.Count} object{(scene.Objects.Count == 1 ? "" : "s")}, {faces:N0} faces (double-click one to fly to it)");
    }

    // Aureon USR material for an imported object: its colour or texture, metal and spread (roughness).
    private static ShaderGraph MaterialFor(IOObject io)
    {
        var g = new ShaderGraph();
        var aureon = g.AddNode("aureon", 240, 40);
        var output = g.AddNode("output", 520, 60);
        if (io.TexturePath != null)
        {
            var img = g.AddNode(ShaderNodeLibrary.IsVideoFile(io.TexturePath) ? "video" : "image", 40, 60);
            img.Strings["Image"] = io.TexturePath;
            g.Connect(img.Id, "Color", aureon.Id, "Base");
        }
        else
        {
            var color = g.AddNode("color", 40, 60);
            color.Values["Color"] = (float[])io.Color.Clone();
            g.Connect(color.Id, "Color", aureon.Id, "Base");
        }
        aureon.Values["Metal"] = new[] { io.Metallic };
        aureon.Values["Spread"] = new[] { io.Roughness };
        g.Connect(aureon.Id, "Aureon", output.Id, "Surface");
        return g;
    }

    private async Task ExportDialog(bool selectedOnly)
    {
        if (!_isEngineLinked) { AppendLog("[EXPORT] The engine isn't running"); return; }
        var types = new[]
        {
            new FilePickerFileType("HENGINE 3D (.hetrd)") { Patterns = new[] { "*.hetrd" } },
            new FilePickerFileType("glTF Binary (.glb)") { Patterns = new[] { "*.glb" } },
            new FilePickerFileType("glTF (.gltf, embedded)") { Patterns = new[] { "*.gltf" } },
            new FilePickerFileType("FBX (.fbx)") { Patterns = new[] { "*.fbx" } },
            new FilePickerFileType("Wavefront OBJ (.obj)") { Patterns = new[] { "*.obj" } },
            new FilePickerFileType("STL (.stl)") { Patterns = new[] { "*.stl" } },
            new FilePickerFileType("Stanford PLY (.ply)") { Patterns = new[] { "*.ply" } },
        };
        var f = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = selectedOnly ? "Export Selected" : "Export Scene", SuggestedFileName = "scene.hetrd", DefaultExtension = "hetrd", FileTypeChoices = types,
        });
        if (f?.TryGetLocalPath() is not string path) return;
        if (!SceneIO.ExportExtensions.Contains(Path.GetExtension(path).ToLowerInvariant())) path += ".hetrd";
        await ExportFile(path, selectedOnly);
    }

    public async Task ExportFile(string path, bool selectedOnly)
    {
        StopPlayback();
        SaveActive();
        var transforms = await RequestSceneTransforms() ?? new Dictionary<string, float[]>();
        string sel = GetSelectedEntityId();
        var objs = _objects.Where(o => !selectedOnly || o.Id == sel).ToList();
        if (objs.Count == 0) { AppendLog("[EXPORT] Nothing to export" + (selectedOnly ? " (select an object)" : "")); return; }
        bool gltf = Path.GetExtension(path).ToLowerInvariant() is ".glb" or ".gltf";
        var scene = new IOScene { Fps = _anim.Fps };
        foreach (var o in objs)
        {
            var io = new IOObject
            {
                Name = o.Name, Poly = ExportPoly(o),
                Transform = transforms.TryGetValue(o.Id, out var t) && t.Length >= 9 ? (float[])t.Clone() : FallbackTransform(o.Id),
                Color = (float[])o.Color.Clone(),
            };
            if (o.MaterialGlsl.Length > 0)
            {
                var m = ShaderGraphCompiler.EvaluateForPathTracer(o.MaterialGraph);
                io.AureonJson = o.MaterialGraph.ToJson();   // .hetrd keeps the whole graph
                io.Color = m.Base.Length >= 3 ? new[] { m.Base[0], m.Base[1], m.Base[2] } : io.Color;
                io.Metallic = m.Metallic; io.Roughness = m.Roughness;
                if (m.TexSlot >= 0)
                {
                    var images = ShaderGraphCompiler.Compile(o.MaterialGraph).Images;
                    if (m.TexSlot < images.Count && File.Exists(images[m.TexSlot])) io.TexturePath = images[m.TexSlot];
                }
            }
            // animation (keyframes or baked physics), sampled per frame for glTF
            bool animated = _anim.IsAnimated(o.Id) || (_physCache?.Transforms.ContainsKey(o.Id) ?? false);
            if (gltf && animated)
                io.Frames = Enumerable.Range(_anim.FrameStart, _anim.FrameEnd - _anim.FrameStart + 1).Select(fr => (float[])EmitterTransformAt(o.Id, fr).Clone()).ToList();
            scene.Objects.Add(io);
        }
        try
        {
            await Task.Run(() => SceneIO.Export(scene, path));
            int anims = scene.Objects.Count(x => x.Frames != null);
            AppendLog($"[EXPORT] {Path.GetFileName(path)}: {scene.Objects.Count} object{(scene.Objects.Count == 1 ? "" : "s")}" +
                      (anims > 0 ? $", {anims} animated ({_anim.FrameEnd - _anim.FrameStart + 1} frames)" : "") + $" -> {path}");
        }
        catch (Exception ex) { AppendLog($"[EXPORT] Failed: {ex.Message}"); }
    }

    // The object's mesh as it looks: the polygon cage when nothing modifies it (keeps quads / n-gons), otherwise
    // the evaluated triangles (modifiers applied, like Blender's default "Apply Modifiers").
    private static PolyData ExportPoly(SceneObject o)
    {
        if (!o.IsSculpted && SceneObject.IsIdentity(o.Geometry)) return o.BaseCage.Clone();
        var m = o.Mesh;
        var faces = Enumerable.Range(0, m.FaceCount).Select(i => (IList<int>)new[] { m.Faces[i * 3], m.Faces[i * 3 + 1], m.Faces[i * 3 + 2] });
        var p = PolyData.FromFaces(m.Verts, faces);
        if (m.CornerUV != null && m.CornerUV.Length == m.Faces.Length * 2) p.UVs = (float[])m.CornerUV.Clone();
        return p;
    }
}
