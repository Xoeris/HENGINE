// Roslyn compiles each script source to an in-memory assembly (with its PDB, so runtime errors name the script's line), loaded
// into its own collectible context: hot reload and Stop unload the code that is no longer used.
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

namespace HENGINE.Scripting;

internal sealed class CompiledScript
{
    public string Key = "", Path = "";
    public ScriptContext Context = null!;
    public Type ScriptType = null!;
    public int Refs;                 // live instances using it; at 0 it is unloaded
}

/// <summary>A script's load context: HENGINE's own API resolves to the copy the engine loaded (one Script type for all).</summary>
internal sealed class ScriptContext : AssemblyLoadContext
{
    static readonly Assembly Api = typeof(Script).Assembly;
    public ScriptContext(string name) : base(name, isCollectible: true) { }
    protected override Assembly? Load(AssemblyName name) => name.Name == Api.GetName().Name ? Api : null;
}

internal static class ScriptCompiler
{
    static readonly Dictionary<string, CompiledScript> Cache = new();
    static readonly object Lock = new();
    static MetadataReference[]? _refs;
    static int _serial;

    // what every script can use without a using line
    const string GlobalUsings =
        "global using System;\n" +
        "global using System.Collections.Generic;\n" +
        "global using System.Linq;\n" +
        "global using HENGINE;\n" +
        "global using static HENGINE.Debug;\n";

    internal static MetadataReference[] References()
    {
        if (_refs != null) return _refs;
        var paths = ((AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string) ?? "")
            .Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !System.IO.Path.GetFileName(p).StartsWith("Microsoft.CodeAnalysis", StringComparison.OrdinalIgnoreCase))
            .ToList();
        paths.Add(typeof(Script).Assembly.Location);
        _refs = paths.Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists).Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToArray();
        return _refs;
    }

    /// <summary>The compiled script for this source (cached while in use), or null with the first error and its line.</summary>
    public static CompiledScript? Compile(string asset, string source, out string error, out int line)
    {
        error = "";
        line = 0;
        string key = asset + "\u0000" + source;
        lock (Lock)
            if (Cache.TryGetValue(key, out var hit)) return hit;

        string path = (string.IsNullOrEmpty(asset) ? "Script" : asset) + ".cs";
        var options = new CSharpParseOptions(LanguageVersion.Latest);
        var tree = CSharpSyntaxTree.ParseText(source, options, path, System.Text.Encoding.UTF8);
        var usings = CSharpSyntaxTree.ParseText(GlobalUsings, options, "<usings>.cs", System.Text.Encoding.UTF8);
        string name = "HzScript_" + new string(asset.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray()) + "_" + Interlocked.Increment(ref _serial);
        var compilation = CSharpCompilation.Create(name, new[] { usings, tree }, References(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Debug,
                                         allowUnsafe: true, nullableContextOptions: NullableContextOptions.Disable));
        using var pe = new MemoryStream();
        using var pdb = new MemoryStream();
        var result = compilation.Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
        if (!result.Success)
        {
            var d = result.Diagnostics.Where(x => x.Severity == DiagnosticSeverity.Error)
                                      .OrderBy(x => x.Location.SourceTree == tree ? 0 : 1)
                                      .ThenBy(x => x.Location.SourceSpan.Start).First();
            error = $"{d.Id}: {d.GetMessage()}";
            if (d.Location.SourceTree == tree) line = d.Location.GetLineSpan().StartLinePosition.Line + 1;
            return null;
        }
        pe.Position = 0;
        pdb.Position = 0;
        var context = new ScriptContext(name);
        var assembly = context.LoadFromStream(pe, pdb);
        var types = assembly.GetTypes().Where(t => typeof(Script).IsAssignableFrom(t) && !t.IsAbstract && t.GetConstructor(Type.EmptyTypes) != null).ToList();
        var type = types.FirstOrDefault(t => t.Name == asset) ?? types.FirstOrDefault();
        if (type == null)
        {
            context.Unload();
            error = $"'{asset}' has no class deriving from Script (public class {Safe(asset)} : Script {{ ... }})";
            return null;
        }
        var compiled = new CompiledScript { Key = key, Path = path, Context = context, ScriptType = type };
        lock (Lock)
        {
            if (Cache.TryGetValue(key, out var raced)) { context.Unload(); return raced; }
            Cache[key] = compiled;
        }
        return compiled;
    }

    public static void Release(CompiledScript s)
    {
        s.Refs--;
        ReleaseIfUnused(s);
    }

    public static void ReleaseIfUnused(CompiledScript s)
    {
        if (s.Refs > 0) return;
        lock (Lock)
            if (Cache.TryGetValue(s.Key, out var c) && c == s) Cache.Remove(s.Key);
        s.Context.Unload();
    }

    static string Safe(string asset)
    {
        var s = new string(asset.Where(char.IsLetterOrDigit).ToArray());
        return s.Length == 0 || char.IsDigit(s[0]) ? "MyScript" : s;
    }
}
