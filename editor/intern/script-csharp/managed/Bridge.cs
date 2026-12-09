// The engine <-> C# boundary: the script API table the engine hands over (hz_script_api.h, HzScriptApi) and the runtime table
// this assembly fills in (HzScriptRuntime). The layouts must match the C header field for field.
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace HENGINE.Scripting;

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct HzScriptApi
{
    public int Version;
    public delegate* unmanaged<byte*, byte*, void> Log;
    public delegate* unmanaged<byte*, int> ObjectExists;
    public delegate* unmanaged<byte*, int, int> ListObjects;
    public delegate* unmanaged<byte*, float*, int> GetTransform;
    public delegate* unmanaged<byte*, float*, int> SetTransform;
    public delegate* unmanaged<byte*, int> HasBody;
    public delegate* unmanaged<byte*, float*, int> GetVelocity;
    public delegate* unmanaged<byte*, float*, int> SetVelocity;
    public delegate* unmanaged<byte*, float*, int> GetAngularVelocity;
    public delegate* unmanaged<byte*, float*, int> SetAngularVelocity;
    public delegate* unmanaged<byte*, float*, int> AddForce;
    public delegate* unmanaged<byte*, float*, int> AddImpulse;
    public delegate* unmanaged<byte*, float*, int> AddTorque;
    public delegate* unmanaged<byte*, int> GetPhysicsEnabled;
    public delegate* unmanaged<byte*, int, int> SetPhysicsEnabled;
    public delegate* unmanaged<byte*, byte*, int, int> GetCollisions;
    public delegate* unmanaged<byte*, int> KeyDown;
    public delegate* unmanaged<byte*, int> KeyPressed;
    public delegate* unmanaged<float*, void> MouseDelta;
    public delegate* unmanaged<float*, void> MousePos;
    public delegate* unmanaged<int, int> MouseButton;
    public delegate* unmanaged<float> Scroll;
    public delegate* unmanaged<int, void> LockCursor;
    public delegate* unmanaged<double> Time;
    public delegate* unmanaged<long> Frame;
    public delegate* unmanaged<float> DeltaTime;
    public delegate* unmanaged<byte*, int> VfxStrike;
    public delegate* unmanaged<byte*, byte*, int> VfxSet;
    public delegate* unmanaged<byte*, byte*, int, int> VfxGet;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct HzScriptRuntime
{
    public int Version;
    public byte* Language;
    public byte* Name;
    public delegate* unmanaged<byte*, byte*, byte*, int, int*, int> Check;
    public delegate* unmanaged<byte*, byte*, byte*, byte*, int, int*, void*> Create;
    public delegate* unmanaged<void*, byte*, int, int*, int> Start;
    public delegate* unmanaged<void*, float, byte*, int, int*, int> Update;
    public delegate* unmanaged<void*, byte*, byte*, int, int*, int> Reload;
    public delegate* unmanaged<void*, void> Destroy;
    public delegate* unmanaged<byte*, byte*, byte*, int> EditorScript;
    public delegate* unmanaged<byte*, int, int> EditorScriptResult;
}

/// <summary>UTF-8 helpers for the calls into the engine.</summary>
internal static unsafe class Native
{
    internal static HzScriptApi* Api;

    internal static byte[] Z(string? s)
    {
        int n = Encoding.UTF8.GetByteCount(s ?? "");
        var b = new byte[n + 1];
        Encoding.UTF8.GetBytes(s ?? "", 0, (s ?? "").Length, b, 0);
        return b;
    }

    internal static string Str(byte* p) => p == null ? "" : Marshal.PtrToStringUTF8((IntPtr)p) ?? "";

    /// <summary>An "output buffer" call (returns the length it needs): asks for the size, then fills.</summary>
    internal static string Read(Func<IntPtr, int, int> call)
    {
        int n = call(IntPtr.Zero, 0);
        if (n <= 0) return "";
        var buf = new byte[n + 1];
        fixed (byte* p = buf) call((IntPtr)p, buf.Length);
        return Encoding.UTF8.GetString(buf, 0, n);
    }

    internal static void Write(byte* dst, int cap, string text)
    {
        if (dst == null || cap <= 0) return;
        byte[] b = Encoding.UTF8.GetBytes(text);
        int n = Math.Min(b.Length, cap - 1);
        while (n > 0 && n < b.Length && (b[n] & 0xC0) == 0x80) n--;   // don't cut a UTF-8 sequence in half
        Marshal.Copy(b, 0, (IntPtr)dst, n);
        dst[n] = 0;
    }

    internal static void Log(string tag, string message)
    {
        if (Api == null || Api->Log == null) return;
        fixed (byte* t = Z(tag)) fixed (byte* m = Z(message)) Api->Log(t, m);
    }
}

/// <summary>One script attached to one object.</summary>
internal sealed class ScriptInstance
{
    public string EntityId = "", Asset = "", Tag = "";
    public CompiledScript Script = null!;
    public Script Obj = null!;
    public Dictionary<string, object?> Init = new();   // the fields as the constructor left them (hot reload compares to these)
}

/// <summary>The functions the engine calls (HzScriptRuntime), filled in by Init.</summary>
public static unsafe class Bridge
{
    [UnmanagedCallersOnly]
    public static int Init(void* api, void* runtime)
    {
        try
        {
            var a = (HzScriptApi*)api;
            if (a == null || a->Version != 1) return 0;
            Native.Api = a;
            // scripts format numbers the same on every machine ("1.5", never "1,5"): the GAME thread and every other thread
            System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
            var rt = (HzScriptRuntime*)runtime;
            rt->Check = &Check;
            rt->Create = &Create;
            rt->Start = &Start;
            rt->Update = &Update;
            rt->Reload = &Reload;
            rt->Destroy = &Destroy;
            rt->EditorScript = &EditorConsole.Run;
            rt->EditorScriptResult = &EditorConsole.Result;
            Native.Log("C#", $".NET {Environment.Version} ready (Roslyn {typeof(Microsoft.CodeAnalysis.Compilation).Assembly.GetName().Version})");
            return 1;
        }
        catch (Exception e)
        {
            Native.Log("C#", "init failed: " + e);
            return 0;
        }
    }

    [UnmanagedCallersOnly]
    static int Check(byte* asset, byte* source, byte* err, int errCap, int* line)
    {
        try
        {
            var s = ScriptCompiler.Compile(Native.Str(asset), Native.Str(source), out string error, out int ln);
            if (s == null) { Fail(err, errCap, line, error, ln); return 0; }
            ScriptCompiler.ReleaseIfUnused(s);
            return 1;
        }
        catch (Exception e) { Fail(err, errCap, line, Describe(e), 0); return 0; }
    }

    [UnmanagedCallersOnly]
    static void* Create(byte* entityId, byte* asset, byte* source, byte* err, int errCap, int* line)
    {
        try
        {
            string eid = Native.Str(entityId), name = Native.Str(asset);
            var inst = new ScriptInstance { EntityId = eid, Asset = name, Tag = name == eid ? eid : eid + ":" + name };
            if (!Instantiate(inst, Native.Str(source), out string error, out int ln)) { Fail(err, errCap, line, error, ln); return null; }
            inst.Init = Fields(inst.Obj);
            return (void*)GCHandle.ToIntPtr(GCHandle.Alloc(inst));
        }
        catch (Exception e) { Fail(err, errCap, line, Describe(e), 0); return null; }
    }

    [UnmanagedCallersOnly]
    static int Start(void* handle, byte* err, int errCap, int* line) => Run(handle, err, errCap, line, o => o.OnStart());

    [UnmanagedCallersOnly]
    static int Update(void* handle, float dt, byte* err, int errCap, int* line) => Run(handle, err, errCap, line, o => o.OnUpdate(dt));

    // Hot reload: the new code, the state the script built up. Fields it changed while running keep their values; fields it still
    // holds at their original value take the edited value; objects and collections (state it builds in place) always carry over.
    [UnmanagedCallersOnly]
    static int Reload(void* handle, byte* source, byte* err, int errCap, int* line)
    {
        try
        {
            var inst = (ScriptInstance)GCHandle.FromIntPtr((IntPtr)handle).Target!;
            var fresh = new ScriptInstance { EntityId = inst.EntityId, Asset = inst.Asset, Tag = inst.Tag };
            if (!Instantiate(fresh, Native.Str(source), out string error, out int ln)) { Fail(err, errCap, line, error, ln); return 0; }
            var freshInit = Fields(fresh.Obj);
            var oldNow = Fields(inst.Obj);
            foreach (var (f, owner) in FieldInfos(fresh.Obj.GetType()))
            {
                if (!oldNow.TryGetValue(f.Name, out object? value)) continue;
                var oldField = FieldInfos(inst.Obj.GetType()).FirstOrDefault(x => x.Field.Name == f.Name).Field;
                if (oldField == null || oldField.FieldType != f.FieldType) continue;   // a type the script itself declared changed identity
                bool plain = f.FieldType.IsValueType || f.FieldType == typeof(string);
                bool changed = !plain || !Equals(value, inst.Init.GetValueOrDefault(f.Name));
                if (changed) f.SetValue(fresh.Obj, value);
            }
            ScriptCompiler.Release(inst.Script);
            inst.Script = fresh.Script;
            inst.Obj = fresh.Obj;
            inst.Init = freshInit;
            using (Debug.Scope(inst.Tag))
            {
                try { inst.Obj.OnReload(); }
                catch (Exception e) { Native.Log(inst.Tag, "OnReload: " + Describe(e)); }
            }
            return 1;
        }
        catch (Exception e) { Fail(err, errCap, line, Describe(e), 0); return 0; }
    }

    [UnmanagedCallersOnly]
    static void Destroy(void* handle)
    {
        try
        {
            var h = GCHandle.FromIntPtr((IntPtr)handle);
            if (h.Target is ScriptInstance inst) ScriptCompiler.Release(inst.Script);
            h.Free();
        }
        catch { }
    }

    // ── helpers ──

    static bool Instantiate(ScriptInstance inst, string source, out string error, out int line)
    {
        var compiled = ScriptCompiler.Compile(inst.Asset, source, out error, out line);
        if (compiled == null) return false;
        compiled.Refs++;
        try
        {
            using (Debug.Scope(inst.Tag))
            {
                var obj = (Script)Activator.CreateInstance(compiled.ScriptType)!;
                obj.Attach(inst.EntityId);
                inst.Obj = obj;
            }
            inst.Script = compiled;
            return true;
        }
        catch (Exception e)
        {
            ScriptCompiler.Release(compiled);
            var inner = e is TargetInvocationException t && t.InnerException != null ? t.InnerException : e;
            error = Describe(inner);
            line = LineOf(inner, compiled.Path);
            return false;
        }
    }

    static int Run(void* handle, byte* err, int errCap, int* line, Action<Script> call)
    {
        ScriptInstance? inst = null;
        try
        {
            inst = (ScriptInstance)GCHandle.FromIntPtr((IntPtr)handle).Target!;
            using (Debug.Scope(inst.Tag)) call(inst.Obj);
            return 1;
        }
        catch (Exception e)
        {
            Fail(err, errCap, line, Describe(e), inst != null ? LineOf(e, inst.Script.Path) : 0);
            return 0;
        }
    }

    // the script's own fields, base classes up to Script
    static IEnumerable<(FieldInfo Field, Type Owner)> FieldInfos(Type t)
    {
        for (; t != null && t != typeof(Script); t = t.BaseType!)
            foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                if (!f.IsInitOnly && !f.Name.Contains('<')) yield return (f, t);   // not readonly, not compiler-generated backing fields
    }

    static Dictionary<string, object?> Fields(Script obj)
    {
        var d = new Dictionary<string, object?>();
        foreach (var (f, _) in FieldInfos(obj.GetType())) d.TryAdd(f.Name, f.GetValue(obj));
        return d;
    }

    static string Describe(Exception e) => $"{e.GetType().Name}: {e.Message}";

    // the innermost line of the user's script in the exception's stack (not the runtime's frames)
    static int LineOf(Exception e, string path)
    {
        foreach (var f in new StackTrace(e, true).GetFrames())
            if (string.Equals(f.GetFileName(), path, StringComparison.Ordinal) && f.GetFileLineNumber() > 0) return f.GetFileLineNumber();
        return 0;
    }

    static void Fail(byte* err, int cap, int* line, string message, int ln)
    {
        Native.Write(err, cap, message);
        if (line != null) *line = ln;
    }
}
