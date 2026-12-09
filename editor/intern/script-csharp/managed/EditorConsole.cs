// The editor's scripting console (Blender's Scripting workspace, simplified): a script or a console line runs against a snapshot of
// the scene through the `hz` object, and every change it makes is recorded as an op. The editor applies the ops as one undo step,
// so scripts never touch the viewport and stay in sync with the editor's own state. Roslyn scripting keeps the variables between
// runs, like a REPL. The op names and the snapshot format are the editor's (ThreeDEditorWindow.Scripting.cs).
//
//     foreach (var o in hz.Objects) hz.Print(o.Name, o.Location);
//     var c = hz.Add("cube", location: new Vec3(0, 1, 0), color: new Vec3(1, .4f, .2f));
//     c.Location = new Vec3(2, 1, 0);
//     c.SetPhysics("Active", new { Mass = 2, Friction = 0.6 });
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;

namespace HENGINE.Scripting;

/// <summary>An object of the scene snapshot; writes are recorded as ops.</summary>
public sealed class HzObject
{
    readonly HzApi _api;
    readonly string _id;
    string _name, _primitive;
    Vec3 _loc, _rot, _scale, _color;
    internal bool Selected;

    internal HzObject(HzApi api, string id, string name, string primitive, Vec3 loc, Vec3 rot, Vec3 scale, Vec3 color)
    {
        _api = api; _id = id; _name = name; _primitive = primitive; _loc = loc; _rot = rot; _scale = scale; _color = color;
    }

    public string Id => _id;
    public string Primitive => _primitive;

    public string Name
    {
        get => _name;
        set { _name = value; _api.Op(new JsonObject { ["op"] = "name", ["id"] = _id, ["name"] = value }); }
    }

    public Vec3 Color
    {
        get => _color;
        set { _color = value; _api.Op(new JsonObject { ["op"] = "color", ["id"] = _id, ["color"] = Arr(value) }); }
    }

    public Vec3 Location { get => _loc; set { _loc = value; Transform(); } }
    /// <summary>Degrees, XYZ Euler.</summary>
    public Vec3 Rotation { get => _rot; set { _rot = value; Transform(); } }
    public Vec3 Scale { get => _scale; set { _scale = value; Transform(); } }

    public void Move(float dx, float dy, float dz) => Location += new Vec3(dx, dy, dz);

    internal static JsonArray Arr(Vec3 v) => new() { v.X, v.Y, v.Z };
    internal JsonArray Tf() => new() { _loc.X, _loc.Y, _loc.Z, _rot.X, _rot.Y, _rot.Z, _scale.X, _scale.Y, _scale.Z };
    void Transform() => _api.Op(new JsonObject { ["op"] = "transform", ["id"] = _id, ["t"] = Tf() });

    /// <summary>Records a keyframe of the transform at this frame (default: the current frame).</summary>
    public void KeyframeInsert(float? frame = null) =>
        _api.Op(new JsonObject { ["op"] = "key", ["id"] = _id, ["frame"] = frame ?? _api.Frame, ["t"] = Tf() });

    /// <summary>type: None | Active | Passive | Cloth | Collision; settings: an object like new { Mass = 1, Friction = 0.6, Shape = "Sphere" }.</summary>
    public void SetPhysics(string type = "Active", object? settings = null)
    {
        var s = Settings(settings);
        s["Type"] = type;
        _api.Op(new JsonObject { ["op"] = "physics", ["id"] = _id, ["settings"] = s });
    }

    /// <summary>Enabled, Count, Lifetime, Velocity, Size, Gravity, Turbulence, ColorStart, ColorEnd, EmitFrom, ... as an object.</summary>
    public void SetParticles(object settings) =>
        _api.Op(new JsonObject { ["op"] = "particles", ["id"] = _id, ["settings"] = Settings(settings) });

    /// <summary>type: a modifier name ("Subdivision Surface", "Array", "Bevel", ...); parameters: its settings by key.</summary>
    public void AddModifier(string type, object? parameters = null) =>
        _api.Op(new JsonObject { ["op"] = "modifier", ["id"] = _id, ["type"] = type, ["params"] = Settings(parameters) });

    public void Select() => _api.Op(new JsonObject { ["op"] = "select", ["id"] = _id });

    static JsonObject Settings(object? o)
    {
        if (o == null) return new JsonObject();
        if (o is JsonObject jo) return jo;
        return JsonSerializer.SerializeToNode(o)?.AsObject() ?? new JsonObject();
    }

    public override string ToString() => $"<Object '{_name}' ({_primitive})>";
}

/// <summary>The `hz` object a console script sees.</summary>
public sealed class HzApi
{
    public static readonly string[] Primitives = { "cube", "sphere", "cylinder", "cone", "plane" };

    List<HzObject> _objs = new();
    JsonArray _ops = new();
    StringBuilder _out = new();
    int _tmp;

    public float Frame { get; private set; } = 1;
    public int FrameStart { get; private set; } = 1;
    public int FrameEnd { get; private set; } = 250;
    public float Fps { get; private set; } = 24;

    internal JsonArray Ops => _ops;
    internal string Output => _out.ToString();
    internal void Op(JsonObject o) => _ops.Add(o);

    /// <summary>Starts a run: the scene snapshot the editor sent, no ops, no output.</summary>
    internal void Load(JsonElement scene)
    {
        _ops = new JsonArray();
        _out = new StringBuilder();
        _objs = new List<HzObject>();
        _tmp = 0;
        Frame = F(scene, "frame", 1); FrameStart = (int)F(scene, "frame_start", 1); FrameEnd = (int)F(scene, "frame_end", 250); Fps = F(scene, "fps", 24);
        if (scene.ValueKind != JsonValueKind.Object || !scene.TryGetProperty("objects", out var objs) || objs.ValueKind != JsonValueKind.Array) return;
        foreach (var o in objs.EnumerateArray())
        {
            string S(string k, string d) => o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? d : d;
            Vec3 V(string k, Vec3 d) => o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Array && v.GetArrayLength() >= 3
                ? new Vec3(v[0].GetSingle(), v[1].GetSingle(), v[2].GetSingle()) : d;
            _objs.Add(new HzObject(this, S("id", ""), S("name", ""), S("primitive", ""), V("location", Vec3.Zero), V("rotation", Vec3.Zero),
                                   V("scale", Vec3.One), V("color", new Vec3(0.8f, 0.8f, 0.8f)))
            { Selected = o.TryGetProperty("selected", out var s) && s.ValueKind == JsonValueKind.True });
        }
    }

    static float F(JsonElement e, string k, float d) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : d;

    public IReadOnlyList<HzObject> Objects => _objs.ToArray();
    public HzObject? Selected => _objs.FirstOrDefault(o => o.Selected);
    /// <summary>An object by name or id, or null.</summary>
    public HzObject? Get(string name) => _objs.FirstOrDefault(o => o.Name == name || o.Id == name);

    /// <summary>primitive: cube | sphere | cylinder | cone | plane.</summary>
    public HzObject Add(string primitive = "cube", string? name = null, Vec3? location = null, Vec3? rotation = null, Vec3? scale = null, Vec3? color = null)
    {
        primitive = primitive.ToLowerInvariant();
        if (!Primitives.Contains(primitive)) throw new ArgumentException($"primitive must be one of {string.Join(", ", Primitives)}");
        string id = $"__hz_new_{++_tmp}";
        string nm = string.IsNullOrEmpty(name) ? char.ToUpperInvariant(primitive[0]) + primitive[1..] : name;
        var o = new HzObject(this, id, nm, primitive, location ?? Vec3.Zero, rotation ?? Vec3.Zero, scale ?? Vec3.One, color ?? new Vec3(0.8f, 0.8f, 0.8f));
        _objs.Add(o);
        var op = new JsonObject { ["op"] = "add", ["id"] = id, ["primitive"] = primitive, ["name"] = name ?? "", ["t"] = o.Tf() };
        op["color"] = color is Vec3 c ? HzObject.Arr(c) : null;
        Op(op);
        return o;
    }

    public void Delete(HzObject obj)
    {
        _objs.Remove(obj);
        Op(new JsonObject { ["op"] = "delete", ["id"] = obj.Id });
    }

    public void FrameSet(float f) { Frame = f; Op(new JsonObject { ["op"] = "frame", ["frame"] = f }); }
    public void SetFrameRange(int start, int end) { FrameStart = start; FrameEnd = end; Op(new JsonObject { ["op"] = "frame_range", ["start"] = start, ["end"] = end }); }
    public void BakePhysics() => Op(new JsonObject { ["op"] = "bake" });
    public void SetGravity(float g) => Op(new JsonObject { ["op"] = "gravity", ["value"] = g });

    /// <summary>Writes to the console (values separated by spaces).</summary>
    public void Print(params object?[] values) => _out.Append(string.Join(" ", values.Select(v => v?.ToString() ?? "null"))).Append('\n');

    public override string ToString() => $"<hz: {_objs.Count} objects, frame {Frame:g}>";
}

/// <summary>The script's globals: `hz`.</summary>
public sealed class EditorGlobals
{
    public HzApi hz = new();
}

internal static unsafe class EditorConsole
{
    static readonly EditorGlobals Globals = new();
    static ScriptState<object>? _state;
    static byte[] _result = Array.Empty<byte>();
    static ScriptOptions? _options;

    static ScriptOptions Options()
    {
        // the scripts' own file name: runtime errors in the stack name it, so the line comes back with the error
        return _options ??= ScriptOptions.Default
            .WithReferences(ScriptCompiler.References())
            .WithImports("System", "System.Collections.Generic", "System.Linq", "HENGINE")
            .WithEmitDebugInformation(true)
            .WithFilePath("hz-script.csx")
            .WithFileEncoding(Encoding.UTF8);
    }

    [UnmanagedCallersOnly]
    public static int Run(byte* source, byte* scene, byte* mode)
    {
        string src = Native.Str(source), sceneJson = Native.Str(scene), m = Native.Str(mode);
        string json;
        try { json = Task.Run(() => Execute(src, sceneJson, m)).GetAwaiter().GetResult(); }
        catch (Exception e) { json = Result(false, "[]", "", m, e.GetType().Name + ": " + e.Message, 0); }
        _result = Encoding.UTF8.GetBytes(json);
        return _result.Length;
    }

    [UnmanagedCallersOnly]
    public static int Result(byte* dst, int cap)
    {
        if (dst == null || cap <= 0) return _result.Length;
        int n = Math.Min(_result.Length, cap - 1);
        Marshal.Copy(_result, 0, (IntPtr)dst, n);
        dst[n] = 0;
        return _result.Length;
    }

    static string Execute(string source, string sceneJson, string mode)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(sceneJson) ? "{}" : sceneJson);
        var hz = Globals.hz;
        hz.Load(doc.RootElement);
        var console = new StringWriter();
        var oldOut = Console.Out;
        Console.SetOut(console);
        bool ok = true;
        string error = "";
        int line = 0;
        try
        {
            Task<ScriptState<object>> task;
            if (_state == null)
            {
                // the loader hands scripts the HENGINE.Scripting that is already loaded (hz, Vec3), never a second copy of it
                var loader = new Microsoft.CodeAnalysis.Scripting.Hosting.InteractiveAssemblyLoader();
                loader.RegisterDependency(typeof(EditorGlobals).Assembly);
                task = CSharpScript.Create<object>(source, Options(), typeof(EditorGlobals), loader).RunAsync(Globals);
            }
            else task = _state.ContinueWithAsync(source, Options());
            var state = task.GetAwaiter().GetResult();
            _state = state;
            // a console line shows the value of an expression, like a REPL ("exec" scripts stay quiet)
            if (mode == "eval" && state.ReturnValue != null) hz.Print(Format(state.ReturnValue));
        }
        catch (CompilationErrorException e)
        {
            ok = false;
            var d = e.Diagnostics.FirstOrDefault(x => x.Severity == DiagnosticSeverity.Error);
            error = d != null ? $"{d.Id}: {d.GetMessage()}" : e.Message;
            line = d != null ? d.Location.GetLineSpan().StartLinePosition.Line + 1 : 0;
        }
        catch (Exception e)
        {
            ok = false;
            var inner = e is AggregateException { InnerException: { } i } ? i : e;
            error = $"{inner.GetType().Name}: {inner.Message}";
            line = LineOf(inner);
        }
        finally { Console.SetOut(oldOut); }
        string output = (hz.Output + console).Replace("\r\n", "\n");
        if (output.Length > 20000) output = output[^20000..];
        return Result(ok, hz.Ops.ToJsonString(), output, mode, error, line);
    }

    static string Format(object v) => v switch
    {
        string s => "\"" + s + "\"",
        System.Collections.IEnumerable e and not string => "[" + string.Join(", ", e.Cast<object?>().Select(x => x == null ? "null" : Format(x))) + "]",
        _ => v.ToString() ?? "",
    };

    static int LineOf(Exception e)
    {
        foreach (var f in new System.Diagnostics.StackTrace(e, true).GetFrames())
            if ((f.GetFileName() ?? "").EndsWith("hz-script.csx", StringComparison.OrdinalIgnoreCase) && f.GetFileLineNumber() > 0) return f.GetFileLineNumber();
        return 0;
    }

    static string Result(bool ok, string opsJson, string output, string mode, string error, int line)
    {
        var o = new JsonObject
        {
            ["type"] = "editor_script_result", ["ok"] = ok, ["ops"] = JsonNode.Parse(opsJson), ["output"] = output, ["mode"] = mode,
        };
        if (!ok) { o["error"] = error; o["line"] = line > 0 ? line : null; }
        return o.ToJsonString();
    }
}
