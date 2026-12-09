using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace HENGINE.Core;

/// <summary>Small JSON-backed settings store for HENGINE (%APPDATA%\HENGINE\settings.json).</summary>
public static class EngineSettings
{
    public const string LogAutoScroll = "logs.autoScroll";
    public const string LastShading = "viewport.lastShading";          // solid | shaded | material | rendered
    public const string WarnRenderedSave = "viewport.warnRenderedSave";
    public const string NewProjectShading = "viewport.newProjectShading";   // shading a new project starts in
    public const string AetherisViewportScale = "aetheris.viewportScale";   // Rendered view resolution scale (0.1 - 1)
    public const string AetherisBackend = "aetheris.backend";               // none (CPU) | gpu (GPU Compute)
    public const string ScriptHotReload = "scripts.hotReload";                // edited scripts reload live while the game plays (default on)
    public const string RenderEngine = "render.engine";                     // aetheris (Classic) | volcane (Nanite Cluster LOD)
    public const string WorldHdri = "world.hdri";                           // Radiance .hdr lighting Aetheris / Volcane ("" = physical sky)
    public const string WorldHdriStrength = "world.hdriStrength";
    public const string WorldHdriRotation = "world.hdriRotation";            // degrees around the up axis
    public const string SnapAlways = "viewport.snap";                        // snap every drag (Ctrl then turns it off)
    public const string SnapMove = "viewport.snapMove";                      // grid step in metres
    public const string SnapRotate = "viewport.snapRotate";                  // degrees
    public const string SnapScale = "viewport.snapScale";                    // scale factor step
    public const string RenderTimeLimit = "render.timeLimit";               // F12: stop after this many seconds (0 = samples only)
    public const string VolcaneLodBias = "volcane.lodBias";                 // cluster LOD bias (higher = coarser, faster)
    public const string VolcaneDebugLod = "volcane.debugLod";               // colour Rendered view by chosen LOD level
    public const string DisplayBackend = "display.backend";                 // opengl
    public const string EmulateNumpad = "input.emulateNumpad";              // top-row 0-9 act as the numpad (Blender's Emulate Numpad)
    public const string AdvancedNumeric = "input.advancedNumeric";        // numeric fields accept expressions (Blender's Default to Advanced Numeric Input)
    public const string Emulate3ButtonMouse = "input.emulate3ButtonMouse";
    public const string ContinuousGrab = "input.continuousGrab";          // drags wrap past the window edge
    public const string ReleaseConfirms = "input.releaseConfirms";       // releasing the button confirms a grab
    public const string DoubleClickSpeed = "input.doubleClickSpeed";      // ms: fastest two clicks that still double-click
    public const string MouseDragThreshold = "input.mouseDragThreshold"; // px before a mouse drag starts
    public const string TabletDragThreshold = "input.tabletDragThreshold";// px before a pen drag starts
    public const string DragThreshold = "input.dragThreshold";            // px for gizmo / list drags
    public const string MotionThreshold = "input.motionThreshold";       // px: smallest reported pointer motion
    public const string TabletApi = "input.tabletApi";                   // automatic | windows-ink | wintab
    public const string TabletMaxThreshold = "input.tabletMaxThreshold"; // pressure curve ceiling
    public const string TabletSoftness = "input.tabletSoftness";          // pressure curve softness
    public const string OrbitMethod = "nav.orbitMethod";                  // turntable | trackball
    public const string OrbitSensitivity = "nav.orbitSensitivity";        // orbit degrees per drag unit
    public const string OrbitAroundSelection = "nav.orbitAroundSelection";
    public const string AutoPerspective = "nav.autoPerspective";          // keep a perspective view while orbiting
    public const string AutoDepth = "nav.autoDepth";                      // keep depth-based navigation while orbiting
    public const string SmoothView = "nav.smoothView";                   // orbit animation time, ms
    public const string RotationAngle = "nav.rotationAngle";              // snap step for keypad orbit, degrees
    public const string ZoomMethod = "nav.zoomMethod";                    // dolly | continue | scale
    public const string ZoomAxis = "nav.zoomAxis";                        // vertical | horizontal
    public const string ZoomToMouse = "nav.zoomToMouse";                  // zoom towards the pointer
    public const string InvertZoomMouse = "nav.invertZoomMouse";
    public const string InvertZoomWheel = "nav.invertZoomWheel";
    public const string ViewNavigation = "nav.viewNavigation";            // walk | fly
    public const string AutoSave = "save.auto";                           // save the open project on a timer
    public const string AutoSaveMinutes = "save.autoMinutes";             // ...every this many minutes
    public const string ProjectsLocation = "projects.location";             // where New Project suggests folders

    public static string FilePath { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HENGINE", "settings.json");

    /// <summary>Raised on the calling thread after a value changes (the key), or with null after <see cref="Reset"/>.</summary>
    public static event Action<string?>? Changed;

    private static readonly object Gate = new();
    private static Dictionary<string, JsonElement>? _values;

    private static Dictionary<string, JsonElement> Values
    {
        get
        {
            lock (Gate)
            {
                if (_values != null) return _values;
                try
                {
                    _values = File.Exists(FilePath)
                        ? JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(FilePath)) ?? new()
                        : new();
                }
                catch { _values = new(); }   // unreadable file: fall back to defaults rather than failing startup
                return _values;
            }
        }
    }

    public static bool GetBool(string key, bool fallback) =>
        Values.TryGetValue(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : fallback;

    public static double GetDouble(string key, double fallback) =>
        Values.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;

    public static string GetString(string key, string fallback) =>
        Values.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? fallback : fallback;

    public static void Set<T>(string key, T value)
    {
        lock (Gate)
        {
            Values[key] = JsonSerializer.SerializeToElement(value);
            Save();
        }
        Changed?.Invoke(key);
    }

    public static void Reset()
    {
        lock (Gate)
        {
            _values = new();
            Save();
        }
        Changed?.Invoke(null);
    }

    /// <summary>Creates the file (with current values) if it doesn't exist yet, so it can be opened in an editor.</summary>
    public static void EnsureFile()
    {
        lock (Gate)
        {
            if (!File.Exists(FilePath)) Save();
        }
    }

    private static void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(Values, new JsonSerializerOptions { WriteIndented = true }));
    }
}
