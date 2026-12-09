using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using HENGINE.Core;

namespace HENGINE;

// Blender's Scripting workspace, simplified: a Text Editor (Run Script = Alt+P / Ctrl+Enter) over a Console, both driving
// the scene through the "hz" API in C# (Roslyn scripting in the engine, EditorConsole.cs; variables persist between runs).
// Their changes come back as one undo step.
public sealed class ScriptEditorWindow : XoerisWindow
{
    readonly ThreeDEditorWindow _editor;
    readonly TextBox _text;
    readonly TextBox _console;
    readonly TextBox _input;
    readonly TextBlock _status;
    readonly System.Collections.Generic.List<string> _hist = new();
    int _histPos;

    public const string Help =
        "hz.Objects, hz.Selected, hz.Get(name), hz.Add(primitive, name:, location:, rotation:, scale:, color:), hz.Delete(obj)\n" +
        "obj.Name / Location / Rotation / Scale / Color (settable, Vec3: obj.Location = new Vec3(0, 1, 0)), obj.Move(dx, dy, dz), obj.KeyframeInsert(frame)\n" +
        "obj.SetPhysics(\"Active\"|\"Passive\"|\"Cloth\"|\"Collision\"|\"None\", new { Mass = 1, Friction = 0.6 }), obj.SetParticles(new { Enabled = true, Count = 3000 })\n" +
        "obj.AddModifier(\"Subdivision\" ...), obj.Select(), hz.Frame / FrameSet(f), hz.SetFrameRange(a, b), hz.SetGravity(g), hz.BakePhysics()\n" +
        "Also available: System, System.Linq, Math, Random, Vec3. hz.Print() and Console.WriteLine go to the console. A console line shows an expression's value.";

    static readonly (string name, string code)[] Templates =
    {
        ("Grid of cubes", "// 5 x 5 grid of cubes with a colour gradient\nfor (int i = 0; i < 5; i++)\n    for (int j = 0; j < 5; j++)\n        hz.Add(\"cube\", location: new Vec3(i * 1.5f - 3, 0.5f, j * 1.5f - 3),\n               scale: new Vec3(0.5f, 0.5f + (i + j) * 0.2f, 0.5f), color: new Vec3(i / 4f, 0.4f, j / 4f));\n"),
        ("Bouncing animation", "// keyframe the selected object bouncing over 48 frames\nvar obj = hz.Selected ?? hz.Objects[0];\nfor (int f = 1; f < 49; f += 4)\n{\n    obj.Location = new Vec3(obj.Location.X, 0.5f + MathF.Abs(MathF.Sin(f / 48f * MathF.PI * 3)) * 3, obj.Location.Z);\n    obj.KeyframeInsert(f);\n}\nhz.Print(\"keyed\", obj.Name);\n"),
        ("Rigid body tower", "// a tower of boxes that falls onto the ground\nvar rnd = new Random();\nfor (int k = 0; k < 8; k++)\n{\n    var b = hz.Add(\"cube\", location: new Vec3((float)rnd.NextDouble() * 0.2f - 0.1f, 0.5f + k * 1.05f, 0), rotation: new Vec3(0, (float)rnd.NextDouble() * 40 - 20, 0));\n    b.SetPhysics(\"Active\", new { Mass = 1, Friction = 0.6 });\n}\nvar ball = hz.Add(\"sphere\", location: new Vec3(-6, 4, 0), scale: new Vec3(0.8f, 0.8f, 0.8f));\nball.SetPhysics(\"Active\", new { Shape = \"Sphere\", Mass = 20 });\nhz.BakePhysics();\n"),
        ("Campfire particles", "// fire from a small cylinder\nvar log = hz.Add(\"cylinder\", name: \"Campfire\", location: new Vec3(0, 0.1f, 0), scale: new Vec3(0.6f, 0.1f, 0.6f), color: new Vec3(0.3f, 0.15f, 0.05f));\nlog.SetParticles(new { Enabled = true, Count = 3000, Lifetime = 24, NormalVelocity = 0.6, GravityFactor = -0.25, Drag = 0.6,\n                       Turbulence = 2.5, Size = 0.07, SizeEnd = 0.2, ColorStart = \"#FFC850FF\", ColorEnd = \"#FF200000\", Additive = true });\n"),
        ("List objects", "foreach (var o in hz.Objects)\n    hz.Print(o.Name, o.Primitive, o.Location);\n"),
    };

    public ScriptEditorWindow(ThreeDEditorWindow editor)
    {
        _editor = editor;
        Title = "Scripting";
        Width = 900; Height = 760;
        Background = new SolidColorBrush(Color.Parse("#0E0E14"));
        var mono = new FontFamily("Cascadia Mono,Consolas,monospace");

        _text = new TextBox
        {
            AcceptsReturn = true, AcceptsTab = true, FontFamily = mono, FontSize = 13, TextWrapping = TextWrapping.NoWrap,
            Text = "// HENGINE scripting (C#): the `hz` object drives the scene (see Help)\nforeach (var o in hz.Objects)\n    hz.Print(o.Name, o.Location);\n",
            Background = new SolidColorBrush(Color.Parse("#08080E")), Foreground = new SolidColorBrush(Color.Parse("#E8E8F0")),
        };
        _console = new TextBox
        {
            IsReadOnly = true, AcceptsReturn = true, FontFamily = mono, FontSize = 12, TextWrapping = TextWrapping.Wrap,
            Background = new SolidColorBrush(Color.Parse("#050508")), Foreground = new SolidColorBrush(Color.Parse("#A8E0A8")),
            Text = "C# console (hz API). Type an expression or statement and press Enter; variables stay between runs.\n",
        };
        _input = new TextBox { FontFamily = mono, FontSize = 12, PlaceholderText = ">>> hz.Objects.Count" };
        _status = new TextBlock { Foreground = new SolidColorBrush(Color.Parse("#888899")), FontSize = 11, Margin = new Thickness(8, 4), TextWrapping = TextWrapping.Wrap };

        var bar = new WrapPanel { Margin = new Thickness(6) };
        void B(string t, string tip, Action a)
        {
            var b = new Button { Content = Glyph.Content(t, 11), FontSize = 11, Padding = new Thickness(8, 3), Margin = new Thickness(0, 0, 4, 4) };
            ToolTip.SetTip(b, tip);
            b.Click += (_, _) => a();
            bar.Children.Add(b);
        }
        B("▶ Run Script", "Alt+P / Ctrl+Enter", () => _ = Run(_text.Text ?? "", "exec"));
        B("Open...", "Load a .cs file", () => _ = OpenFile());
        B("Save...", "Save as a .cs file", () => _ = SaveFile());
        B("Clear Console", "", () => _console.Text = "");
        B("Help", "The hz API", () => Append(Help + "\n"));
        var tmpl = new ComboBox { FontSize = 11, PlaceholderText = "Templates", MinWidth = 160 };
        foreach (var (n, _) in Templates) tmpl.Items.Add(n);
        tmpl.SelectionChanged += (_, _) => { if (tmpl.SelectedIndex >= 0) { _text.Text = Templates[tmpl.SelectedIndex].code; tmpl.SelectedIndex = -1; } };
        bar.Children.Add(tmpl);

        KeyDown += (_, e) =>
        {
            if ((e.Key == Key.P && e.KeyModifiers == KeyModifiers.Alt) || (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.Control))
            { e.Handled = true; _ = Run(_text.Text ?? "", "exec"); }
        };
        _input.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                var line = _input.Text ?? "";
                if (line.Trim().Length == 0) return;
                _hist.Add(line); _histPos = _hist.Count;
                _input.Text = "";
                Append(">>> " + line + "\n");
                _ = Run(line, "eval");
            }
            else if (e.Key == Key.Up && _hist.Count > 0) { _histPos = Math.Max(0, _histPos - 1); _input.Text = _hist[_histPos]; e.Handled = true; }
            else if (e.Key == Key.Down && _hist.Count > 0) { _histPos = Math.Min(_hist.Count, _histPos + 1); _input.Text = _histPos < _hist.Count ? _hist[_histPos] : ""; e.Handled = true; }
        };

        var consolePanel = new DockPanel();
        DockPanel.SetDock(_input, Dock.Bottom);
        consolePanel.Children.Add(_input);
        consolePanel.Children.Add(_console);

        var grid = new Grid { RowDefinitions = new RowDefinitions("3*,Auto,2*") };
        Grid.SetRow(_text, 0);
        var split = new GridSplitter { Height = 5, Background = new SolidColorBrush(Color.Parse("#1A1A24")), ResizeDirection = GridResizeDirection.Rows };
        Grid.SetRow(split, 1);
        Grid.SetRow(consolePanel, 2);
        grid.Children.Add(_text); grid.Children.Add(split); grid.Children.Add(consolePanel);

        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        DockPanel.SetDock(_status, Dock.Bottom);
        root.Children.Add(bar);
        root.Children.Add(_status);
        root.Children.Add(grid);
        Content = root;
        ApplyChrome();
    }

    void Append(string s)
    {
        _console.Text = (_console.Text ?? "") + s;
        if (_console.Text.Length > 60000) _console.Text = _console.Text[^50000..];
        _console.CaretIndex = _console.Text.Length;
    }

    async Task Run(string source, string mode)
    {
        _status.Text = "Running...";
        var r = await _editor.RunEditorScript(source, mode);
        if (r == null) { _status.Text = "The engine isn't running (or didn't answer)."; return; }
        if (r.Output.Length > 0) Append(r.Output);
        if (!r.Ok)
        {
            Append($"{r.Error}{(r.Line is int l ? $"  (line {l})" : "")}\n");
            _status.Text = $"Error{(r.Line is int ln ? $" on line {ln}" : "")}: {r.Error}";
            if (mode == "exec" && r.Line is int line) SelectLine(line);
        }
        else _status.Text = r.Applied > 0 ? $"Done: {r.Applied} change{(r.Applied == 1 ? "" : "s")} applied (Ctrl+Z undoes them)" : "Done";
    }

    void SelectLine(int line)
    {
        var t = _text.Text ?? "";
        int start = 0;
        for (int i = 1; i < line && start >= 0; i++) { start = t.IndexOf('\n', start); if (start >= 0) start++; }
        if (start < 0) return;
        int end = t.IndexOf('\n', start);
        _text.SelectionStart = start;
        _text.SelectionEnd = end < 0 ? t.Length : end;
        _text.Focus();
    }

    async Task OpenFile()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open script", AllowMultiple = false, FileTypeFilter = new[] { new FilePickerFileType("C#") { Patterns = new[] { "*.cs", "*.csx", "*.txt" } } },
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is string p) _text.Text = await File.ReadAllTextAsync(p);
    }

    async Task SaveFile()
    {
        var f = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { Title = "Save script", SuggestedFileName = "script.cs", DefaultExtension = "cs" });
        if (f?.TryGetLocalPath() is string p) { await File.WriteAllTextAsync(p, _text.Text ?? ""); _status.Text = "Saved " + p; }
    }
}
