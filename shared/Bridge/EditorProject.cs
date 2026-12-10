using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // The 3D editor's project file (.hzproj): everything needed to restore a session. Plain data +
    // JSON (de)serialisation only; ThreeDEditorWindow gathers and applies it. Mesh arrays are stored
    // as base64 of their raw little-endian bytes - a 10k-vertex sculpt stays ~160 KB instead of the
    // several MB its decimal text would take.
    public sealed class EditorProject
    {
        // 1: a single DEFAULT_CUBE (Geometry/SculptedMesh/MaterialGraph/MaterialApplied at the top level).
        // 2: any number of mesh objects in Objects. Version-1 files are read into a one-object list.
        public const int CurrentVersion = 2;
        public const string Extension = ".hzproj";

        public int Version { get; set; } = CurrentVersion;
        public string App { get; set; } = "HENGINE";
        public DateTime SavedUtc { get; set; } = DateTime.UtcNow;

        // entity id -> [px, py, pz, rx, ry, rz, sx, sy, sz]
        public Dictionary<string, float[]> Transforms { get; set; } = new();
        public List<ObjectData> Objects { get; set; } = new();
        // version-1 fields (the single cube); only read, never written
        public GeometrySettings? Geometry { get; set; }
        public MeshData? SculptedMesh { get; set; }
        public ShaderGraph? MaterialGraph { get; set; }
        public bool? MaterialApplied { get; set; }
        public ParticleSettings Particles { get; set; } = new();

        // One mesh object. Its mesh is rebuilt from Primitive + Geometry unless SculptedMesh is set.
        public sealed class ObjectData
        {
            public string Id { get; set; } = "";
            public string Name { get; set; } = "";
            public string Primitive { get; set; } = "cube";
            public float[] Color { get; set; } = { 0.8f, 0.8f, 0.8f };
            public GeometrySettings Geometry { get; set; } = new();
            public MeshData? SculptedMesh { get; set; }
            public PolyMeshData? Poly { get; set; }
            public PhysicsSettings? Physics { get; set; }
            public ParticleSystemSettings? Particles { get; set; }
            public List<ShapeKeyData>? ShapeKeys { get; set; }
            public RigData? Rig { get; set; }      // edited base mesh (Edit Mode); null = the primitive
            public ShaderGraph? MaterialGraph { get; set; }
            public bool MaterialApplied { get; set; }
            public string? ParentId { get; set; }
        }

        // PolyData as base64 of raw little-endian arrays (same scheme as MeshData).
        public sealed class PolyMeshData
        {
            public string Verts { get; set; } = "";      // float32[]
            public string FaceSizes { get; set; } = "";  // int32[]
            public string Indices { get; set; } = "";    // int32[]
            public string? Selection { get; set; }       // byte per vertex
            public string? UVs { get; set; }             // float32[] per face corner

            public static PolyMeshData From(PolyData p) => new()
            {
                Verts = Convert.ToBase64String(Bytes(p.Verts)), FaceSizes = Convert.ToBase64String(Bytes(p.FaceSizes)),
                Indices = Convert.ToBase64String(Bytes(p.Indices)), Selection = p.Selection == null ? null : Convert.ToBase64String(p.Selection),
                UVs = p.UVs == null ? null : Convert.ToBase64String(Bytes(p.UVs)),
            };

            public PolyData ToPoly()
            {
                var vb = Convert.FromBase64String(Verts);
                var sb = Convert.FromBase64String(FaceSizes);
                var ib = Convert.FromBase64String(Indices);
                if (vb.Length % 12 != 0 || sb.Length % 4 != 0 || ib.Length % 4 != 0) throw new FormatException("polygon mesh data has the wrong size");
                var p = new PolyData { Verts = new float[vb.Length / 4], FaceSizes = new int[sb.Length / 4], Indices = new int[ib.Length / 4] };
                Buffer.BlockCopy(vb, 0, p.Verts, 0, vb.Length);
                Buffer.BlockCopy(sb, 0, p.FaceSizes, 0, sb.Length);
                Buffer.BlockCopy(ib, 0, p.Indices, 0, ib.Length);
                if (Selection != null) p.Selection = Convert.FromBase64String(Selection);
                if (UVs != null)
                {
                    var ub = Convert.FromBase64String(UVs);
                    if (ub.Length % 4 != 0) throw new FormatException("polygon mesh UV data has the wrong size");
                    p.UVs = new float[ub.Length / 4];
                    Buffer.BlockCopy(ub, 0, p.UVs, 0, ub.Length);
                }
                p.Validate();
                return p;
            }

            static byte[] Bytes<T>(T[] a) where T : struct
            {
                var b = new byte[Buffer.ByteLength(a)];
                Buffer.BlockCopy(a, 0, b, 0, b.Length);
                return b;
            }
        }
        public Dictionary<string, string> Scripts { get; set; } = new();   // legacy per-object sources (migrated to assets on load, never written)
        public Dictionary<string, string> ScriptAssets { get; set; } = new();   // standalone scripts: asset name -> source (Unity-style, shared)
        public Dictionary<string, List<string>> ScriptAttachments { get; set; } = new();   // entity id -> attached asset names, in run order
        public AnimationData Animation { get; set; } = new();   // keyframes (Bridge/Animation.cs)
        public PhysicsScene Physics { get; set; } = new();      // gravity, wind, ground (Bridge/Physics.cs)
        public TrackingData? Tracking { get; set; }              // motion tracking clip + tracks (Bridge/Tracking.cs)
        public ViewSettings View { get; set; } = new();
        public ProjectSettingsData Settings { get; set; } = new();   // Project Settings (per project; overrides Preferences)
        public CameraSettings Camera { get; set; } = new();     // the scene camera's lens / output (ThreeDEditorWindow.Camera.cs)
        public List<LightData> Lights { get; set; } = new();     // point / spot / sun / area lights (ThreeDEditorWindow.Lights.cs)
        public List<VfxData>? Vfx { get; set; }                  // superpower effects: Lightning / Fire / Water / Wind (ThreeDEditorWindow.Vfx.cs)
        public List<CameraData> Cameras { get; set; } = new();   // cameras added besides HENGINE_CAMERA
        public string ActiveCamera { get; set; } = "CameraNode";
        public bool BuiltinCameraDeleted { get; set; }   // the default camera / sun deleted (hidden)
        public bool BuiltinLightDeleted { get; set; }
        public Dictionary<string, string>? BuiltinNames { get; set; }   // renamed built-ins: CameraNode / LightNode / SkyNode -> name
        public List<FolderData>? Folders { get; set; }                  // Hierarchy folders
        public UiLayoutData? Ui { get; set; }                           // the editor's own layout (window, panels), put back when the project opens
        public sealed class UiLayoutData
        {
            public bool Maximized { get; set; }
            public double Width { get; set; }
            public double Height { get; set; }
            public bool HasPosition { get; set; }
            public int X { get; set; }
            public int Y { get; set; }
            public double SidePanelWidth { get; set; }        // the right panel (Hierarchy + Inspector)
            public double HierarchyHeight { get; set; }       // older layout: Hierarchy above the Inspector (no longer used)
            public double LeftPanelWidth { get; set; }        // the left panel (Hierarchy / Assets / Scripts)
            public double BottomHeight { get; set; }          // Timeline / Console area
            public bool BottomHidden { get; set; }
            public bool ConsoleTab { get; set; }
            public string? SideView { get; set; }             // hierarchy | assets | scripts
            public bool? ShowGrid { get; set; }               // View > Show Grid (null = an older project: leave it as it is)
        }
        public Dictionary<string, string>? FolderOf { get; set; }       // entity id -> the folder it is in
        public sealed class FolderData
        {
            public string Id { get; set; } = "";
            public string Name { get; set; } = "Folder";
            public string? Parent { get; set; }                         // the folder it is inside (null = the scene's top level)
            public bool Expanded { get; set; } = true;
        }
        public List<string>? HiddenInViewport { get; set; }   // eye icon: hidden while editing
        public List<string>? DisabledInScene { get; set; }    // flashlight icon: a light / sky switched off in the scene (and its icon hidden)
        public List<string>? HiddenInRender { get; set; }     // monitor icon: left out of renders
        public List<SceneSlot>? Scenes { get; set; }   // multiple scenes: every scene (the open one's Data is null: it is in the fields above)
        public int ActiveScene { get; set; }

        // One scene of a multi-scene project: its name and, while it is not open, a project snapshot of it.
        public sealed class SceneSlot
        {
            public string Name { get; set; } = "Scene";
            public string? Data { get; set; }
        }

        public bool BuiltinSkyDeleted { get; set; }   // SKY_ATMOSPHERE (clouds) deleted: no clouds
        public SkySettings Sky { get; set; } = new();

        public sealed class SkySettings
        {
            public float Coverage { get; set; } = 0.5f;
            public float Density { get; set; } = 1.2f;
            public float Speed { get; set; } = 1f;
            public bool Animate { get; set; }   // endless real-time cloud drift
            public float Height { get; set; } = 1500f;   // metres: cloud altitude / base (default 1.5 km)
            public string HeightUnit { get; set; } = "km";
            public SkySettings Clone() => (SkySettings)MemberwiseClone();
        }
        public WeatherSettings Weather { get; set; } = new();   // Rain / Snow / Lightning objects (ThreeDEditorWindow.Weather.cs)

        public sealed class WeatherSettings
        {
            public bool Rain { get; set; }          // which weather objects are in the scene (each is its own object, like the Sky)
            public bool Snow { get; set; }
            public bool Lightning { get; set; }
            public bool Fog { get; set; }
            public bool Wind { get; set; }          // the Wind object: one global wind for weather, VFX and physics
            public bool Gravity { get; set; }       // the Gravity object (Physics group): it edits the scene gravity (Physics.Gravity) while it is in the scene
            public bool GravityUp { get; set; }     // gravity pulls up instead of down
            public bool Tornado { get; set; }       // the Tornado object
            public float TornadoRadius { get; set; } = 30f;         // metres, at the top of the funnel
            public float TornadoHeight { get; set; } = 300f;        // metres, used when TornadoAutoHeight is off
            public bool TornadoAutoHeight { get; set; } = true;     // from the ground to the cloud base, like a Lightning bolt
            public float TornadoPower { get; set; } = 1f;           // how hard it pulls light objects in and up (physics)
            public bool TornadoFollow { get; set; }                 // travels along the wind instead of standing still
            public float TornadoTravel { get; set; } = 1f;          // how fast it travels (x half the wind speed)
            public float[] TornadoColor { get; set; } = { 0.22f, 0.20f, 0.18f };   // the dust and cloud of the funnel
            public bool Time { get; set; }          // the Time object (Physics group): the scene's clock
            public float TimeScale { get; set; } = 1f;              // base speed (1 = real time)
            public bool TimePaused { get; set; }
            public bool TimeReverse { get; set; }                   // runs backwards
            public bool TimeLoop { get; set; } = true;              // the speed graph repeats
            public float TimeDuration { get; set; } = 10f;          // length of the speed graph (s)
            public List<float[]> TimePoints { get; set; } = new() { new[] { 0f, 1f }, new[] { 10f, 1f } };   // the speed graph: (seconds, speed)
            public float TornadoSpeed { get; set; } = 1f;           // rotation speed
            public float TornadoDebris { get; set; } = 1f;          // 0..2: debris and dust thrown around it
            public float TornadoIntensity { get; set; } = 1f;       // 0..2: how dense and dark the funnel is
            public bool Storm { get; set; }         // the Storm object: while it is in the scene it overrides the sky's clouds, rain, wind and lightning
            public int StormType { get; set; } = 1; // 0 Thunderstorm, 1 Supercell, 2 Tropical Storm, 3 Hurricane, 4 Superstorm
            public float StormSize { get; set; } = 25f;             // km: radius of the storm
            public float StormEye { get; set; }                     // km: radius of the clear eye (0 = none)
            public float StormIntensity { get; set; } = 0.8f;       // 0..1.5: strength of the rain, wind and lightning it drives
            public float StormSpin { get; set; } = 1f;              // how fast the clouds turn
            public float StormDarkness { get; set; } = 1f;          // 0..1.5: how dark the storm clouds are
            public float StormOffsetX { get; set; }                 // km from the Storm object's icon
            public float StormOffsetZ { get; set; }
            public bool Moon { get; set; } = true;  // the Moon object: the night sky's moon and moonlight (deleting it leaves a moonless night)
            public float MoonIntensity { get; set; } = 1f;          // moonlight strength (0..5, 1 = the default dim blue light)
            public float[] MoonColor { get; set; } = { 0.55f, 0.68f, 1f };   // moonlight and glow tint
            public float MoonSize { get; set; } = 1f;               // the disk's size in the sky
            public float MoonPhase { get; set; } = 0.35f;           // lit fraction: 0 new moon .. 1 full moon
            public float MoonGlow { get; set; } = 1f;               // the glow around the disk
            public float Stars { get; set; } = 1f;                  // star density at night (0 = none)
            public float RainIntensity { get; set; } = 0.6f;
            public float RainSpeed { get; set; } = 18f;
            public float RainWind { get; set; } = 2f;
            public float RainLength { get; set; } = 0.7f;
            public float RainOpacity { get; set; } = 0.55f;
            public bool RainRealistic { get; set; }   // Realistic Rain: ground impacts (rings + droplets)
            public float SnowIntensity { get; set; } = 0.5f;
            public float SnowSpeed { get; set; } = 1.4f;
            public float SnowWind { get; set; } = 0.6f;
            public float SnowSize { get; set; } = 0.05f;
            public float SnowTurbulence { get; set; } = 0.6f;
            public float LightningRate { get; set; } = 6f;         // strikes per minute
            public float LightningBrightness { get; set; } = 1f;   // flash strength
            public float[] LightningColor { get; set; } = { 0.55f, 0.75f, 1f };   // the bolt's tint (same default as the Lightning VFX)
            public float LightningRadius { get; set; } = 80f;     // strikes land within this many metres of the Lightning object
            public float LightningGlow { get; set; } = 1f;          // Bolt Glow: the glow around the channel (1 = the style's own)
            public float LightningOuterGlow { get; set; } = 1f;     // Outer Glow: the wide haze and the contact halo
            public int LightningStyle { get; set; }                 // 0 Classic, 1 Crackle, 2 Braided, 3 Branching, 4 Plasma
            public float FogDensity { get; set; } = 0.4f;          // 0..1: how thick (1 = things ~15 m away are nearly gone)
            public float FogHeight { get; set; } = 12f;            // metres: how fast it thins out going up
            public float FogNoise { get; set; } = 0.6f;            // 0 = even, 1 = broken into drifting banks and wisps
            public float FogWind { get; set; } = 1f;               // drift speed (m/s)
            public float FogScatter { get; set; } = 0.6f;          // sunlight glowing through it toward the sun
            public float WindSpeed { get; set; } = 5f;              // m/s
            public float WindDirection { get; set; } = 0f;          // degrees around Y (0 = +X), like the physics wind
            public float WindGust { get; set; } = 0.3f;             // 0..1: how much the speed breathes
            public float WindTurbulence { get; set; } = 0.2f;       // 0..2: extra swirl (snow, VFX)
            public bool WindPhysics { get; set; } = true;           // also drive the physics wind (cloth, particles, bodies)
            public WeatherSettings Clone() { var c = (WeatherSettings)MemberwiseClone(); c.MoonColor = (float[])MoonColor.Clone(); c.LightningColor = (float[])LightningColor.Clone();c.TornadoColor = (float[])TornadoColor.Clone(); c.TimePoints = TimePoints.Select(p => (float[])p.Clone()).ToList(); return c; }
        }
        public CompositorSettings Compositor { get; set; } = new();   // post effects on renders (Bridge/Compositor.cs)
        public List<DriverData>? Drivers { get; set; }                 // expression drivers (Bridge/Drivers.cs)
        public SequencerData? Sequencer { get; set; }                 // video sequence editor (Bridge/Sequencer.cs)
        public GreasePencilData? GreasePencil { get; set; }           // 2D drawing in 3D (Bridge/GreasePencil.cs)

        public sealed class LightData
        {
            public string Id { get; set; } = "";
            public string Name { get; set; } = "Light";
            public string Type { get; set; } = "Point";   // Point | Sun | Spot | Area
            public float[] Color { get; set; } = { 1, 1, 1 };
            public float Power { get; set; } = 1000;       // W (sun: strength)
            public float Radius { get; set; } = 0.1f;
            public float SpotSize { get; set; } = 45;
            public float SpotBlend { get; set; } = 0.15f;
            public LightData Clone() { var l = (LightData)MemberwiseClone(); l.Color = (float[])Color.Clone(); return l; }
        }

        // A VFX object: an effect (Lightning / Fire / Water / Wind) in a mode (Strike / Surround / Dynamic / Statical), connected to
        // a Target object (the player or any object) for every mode but Statical, which stays where the VFX object is placed.
        public sealed class VfxData
        {
            public string Id { get; set; } = "";
            public string Name { get; set; } = "VFX";
            public string Kind { get; set; } = "Lightning";   // Lightning | Fire | Water | Wind
            public string Mode { get; set; } = "Surround";    // Strike | Strand | Surround | Dynamic | Statical
            public string Target { get; set; } = "";          // connected object id ("" = none)
            public string Player { get; set; } = "";          // Strand: where it is thrown from; Strike: who summons it; Surround / Dynamic / Statical: who channels it ("" = Strand: camera, else nobody)
            public float[] Color { get; set; } = { 0.55f, 0.75f, 1f };
            public float Intensity { get; set; } = 1f;        // 0..3
            public float Size { get; set; } = 1f;             // scale on top of the target's size (Statical: metres)
            public float Speed { get; set; } = 1f;            // animation speed
            public float Rate { get; set; } = 12f;            // Strike: strikes per minute
            public float InnerGlow { get; set; } = 1f;        // Lightning: the glow hugging the bolt channel (0..3, 1 = default)
            public float OuterGlow { get; set; } = 1f;        // Lightning: the wide haze and the flash sprite around the bolt (0..3, 1 = default)
            public bool SurroundPlayer { get; set; }          // Strand: the Player wears the power as a Surround aura while throwing it
            public bool Playing { get; set; } = true;
            // World tiles (Kind = Ocean | Mountain | Landscape; Add > World) are stored in this same list: they are objects of the same
            // kind - an icon you place, an Inspector card, saved with the project - and their settings live here
            public float WSize { get; set; } = 1000f;         // tile edge (m)
            public int WSeed { get; set; } = 3;
            public float WHeight { get; set; } = 100f;        // Ocean: wave height; Mountain: peak height; Landscape: relief (m)
            public float WScale { get; set; } = 300f;         // Ocean: wave length; Landscape: feature size (m)
            public float WRugged { get; set; } = 0.5f;        // Ocean: choppiness; Mountain / Landscape: ruggedness
            public float WErosion { get; set; } = 0.5f;
            public int WCount { get; set; } = 1;              // Mountain: number of peaks
            public float WSpread { get; set; } = 0.6f;        // Mountain: how far the peaks scatter
            public float WSnow { get; set; } = 0.5f;          // snow line as a fraction of the height
            public float WVeg { get; set; } = 0.6f;           // grass and forest
            public float WSpeed { get; set; } = 1f;           // Ocean: wave speed
            public float WFoam { get; set; } = 1f;
            public float WLevel { get; set; } = 1.5f;         // Ocean: water level above the ground (m)
            public bool WBlend { get; set; } = true;          // Landscape: fade to the ground at the edges
            public float[] WDeep { get; set; } = { 0.02f, 0.10f, 0.16f };
            public float[] WShallow { get; set; } = { 0.06f, 0.34f, 0.38f };
            public VfxData Clone() { var v = (VfxData)MemberwiseClone(); v.Color = (float[])Color.Clone(); v.WDeep = (float[])WDeep.Clone(); v.WShallow = (float[])WShallow.Clone(); return v; }
        }

        public sealed class CameraData
        {
            public string Id { get; set; } = "";
            public string Name { get; set; } = "Camera";
            public CameraSettings Settings { get; set; } = new();
            public CameraData Clone() => new() { Id = Id, Name = Name, Settings = Settings.Clone() };
        }

        public sealed class CameraSettings
        {
            public float FocalLength { get; set; } = 50;      // mm
            public float SensorWidth { get; set; } = 36;      // mm
            public float ClipStart { get; set; } = 0.1f;
            public float ClipEnd { get; set; } = 1000;
            public int ResolutionX { get; set; } = 1920;
            public int ResolutionY { get; set; } = 1080;
            public bool DepthOfField { get; set; }
            public float FStop { get; set; } = 2.8f;
            public float FocusDistance { get; set; } = 5;
            public bool LockToView { get; set; }
            public bool UseRenderRegion { get; set; }
            public float RegionX { get; set; } = 0.0f;
            public float RegionY { get; set; } = 0.0f;
            public float RegionW { get; set; } = 1.0f;
            public float RegionH { get; set; } = 1.0f;
            public CameraSettings Clone() => (CameraSettings)MemberwiseClone();
        }

        // Camera and light. Camera is the orbit view (target xyz, yaw, pitch, distance, fov, 0) and is
        // left out of undo snapshots; Fov and LightIntensity are scene settings.
        // Project Settings: what this project renders with. Empty / null = use the Preferences value.
        public sealed class ProjectSettingsData
        {
            public string RenderEngine { get; set; } = "";      // "" (Preferences) | "aetheris" | "volcane"
            public double? RenderScale { get; set; }             // Rendered view resolution (0.1 - 1); null = Preferences
            public string Hdri { get; set; } = "";              // "" = Preferences' World HDRI; "sky" = physical sky for this project
            public double HdriStrength { get; set; } = 1.0;
            public double HdriRotation { get; set; } = 0.0;
            public float FogDensity { get; set; } = 0.0f;
            public float[] FogColor { get; set; } = new float[] { 1.0f, 1.0f, 1.0f };
            public string Description { get; set; } = "";
            public ProjectSettingsData Clone() => (ProjectSettingsData)MemberwiseClone();
        }

        public sealed class ViewSettings
        {
            public float[]? Camera { get; set; }
            public float Fov { get; set; } = 45;
            public float LightIntensity { get; set; } = 1;
            public float LensMm { get; set; } = 50;        // the editor view's lens (Blender's View panel)
            public float ClipStart { get; set; } = 0.01f;
            public float ClipEnd { get; set; } = 1000;
            public string? Shading { get; set; }            // "solid" | "shaded" | "material" | "rendered"; null = keep the current mode
        }

        public sealed class GeometrySettings
        {
            public int Subdivision { get; set; }
            public int SmoothPasses { get; set; }
            public string BooleanOp { get; set; } = "None";
            public float CutterRadius { get; set; } = 0.8f;
            public float[] CutterCenter { get; set; } = { 1, 1, 1 };
            public bool Remesh { get; set; }
            public float RemeshEdge { get; set; } = 0.15f;
            // The modifier stack (Bridge/Modifiers.cs). The fields above are the pre-stack settings, kept
            // only so old projects load: MigrateLegacy turns them into modifiers.
            public List<ModifierData> Modifiers { get; set; } = new();

            public void MigrateLegacy()
            {
                Modifiers ??= new();
                bool legacy = Subdivision > 0 || SmoothPasses > 0 || BooleanOp != "None" || Remesh;
                if (!legacy) return;
                if (Modifiers.Count == 0) Modifiers.AddRange(ModifierStack.FromLegacy(this));
                Subdivision = 0; SmoothPasses = 0; BooleanOp = "None"; Remesh = false;
            }
        }

        public sealed class ParticleSettings
        {
            public bool Enabled { get; set; }
            public bool Playing { get; set; } = true;
            public int Preset { get; set; }
            public double Rate { get; set; } = 120;
            public double Speed { get; set; } = 3;
            public double Spread { get; set; } = 20;
            public double Gravity { get; set; } = -9.8;
            public double Lifetime { get; set; } = 2;
            public double Size { get; set; } = 0.08;
            public double Height { get; set; } = 1.2;
            public string ColorStart { get; set; } = "1, 0.75, 0.25, 1";
            public string ColorEnd { get; set; } = "0.9, 0.15, 0.05, 0";
            public bool Additive { get; set; } = true;
            public bool Collide { get; set; } = true;
        }

        public sealed class MeshData
        {
            public string Verts { get; set; } = "";  // base64 float32[]
            public string Faces { get; set; } = "";  // base64 int32[]

            public static MeshData From(EditableMesh m) => new()
            {
                Verts = Convert.ToBase64String(ToBytes(m.Verts)),
                Faces = Convert.ToBase64String(ToBytes(m.Faces)),
            };

            // Validates shape and indices; throws FormatException on anything malformed.
            public EditableMesh ToMesh()
            {
                var vb = Convert.FromBase64String(Verts);
                var fb = Convert.FromBase64String(Faces);
                if (vb.Length % 12 != 0 || fb.Length % 12 != 0 || vb.Length == 0 || fb.Length == 0)
                    throw new FormatException("sculpted mesh data has the wrong size");
                var v = new float[vb.Length / 4];
                var f = new int[fb.Length / 4];
                Buffer.BlockCopy(vb, 0, v, 0, vb.Length);
                Buffer.BlockCopy(fb, 0, f, 0, fb.Length);
                int vc = v.Length / 3;
                if (f.Any(i => i < 0 || i >= vc)) throw new FormatException("sculpted mesh has out-of-range face indices");
                if (v.Any(x => !float.IsFinite(x))) throw new FormatException("sculpted mesh has non-finite vertices");
                return new EditableMesh(v, f);
            }

            static byte[] ToBytes<T>(T[] a) where T : struct
            {
                var b = new byte[Buffer.ByteLength(a)];
                Buffer.BlockCopy(a, 0, b, 0, b.Length);
                return b;
            }
        }

        static readonly JsonSerializerOptions Opts = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        public string ToJson() => JsonSerializer.Serialize(this, Opts);

        // Reads and validates a project. Throws FormatException with a readable reason on bad input,
        // so the editor can show it instead of half-loading.
        public static EditorProject FromJson(string json)
        {
            EditorProject? p;
            try { p = JsonSerializer.Deserialize<EditorProject>(json, Opts); }
            catch (JsonException e) { throw new FormatException("not a valid project file: " + e.Message); }
            if (p == null) throw new FormatException("empty project file");
            if (p.Version < 1 || p.Version > CurrentVersion)
                throw new FormatException($"project version {p.Version} is not supported (this editor reads up to {CurrentVersion})");
            p.Animation ??= new AnimationData();
            p.Animation.Validate();
            foreach (var (id, t) in p.Transforms)
                if (t == null || t.Length != 9 || t.Any(x => !float.IsFinite(x)))
                    throw new FormatException($"transform of '{id}' must be 9 finite numbers");
            if (p.Version == 1 || p.Objects == null || p.Objects.Count == 0 && (p.Geometry != null || p.SculptedMesh != null))
            {
                // version 1: the single DEFAULT_CUBE
                p.Objects = new List<ObjectData>
                {
                    new()
                    {
                        Id = SceneObject.DefaultCubeId, Name = "Cube", Primitive = "cube", Color = (float[])SceneObject.DefaultCubeColor.Clone(),
                        Geometry = p.Geometry ?? new(), SculptedMesh = p.SculptedMesh, MaterialGraph = p.MaterialGraph, MaterialApplied = p.MaterialApplied ?? false,
                    },
                };
            }
            p.Geometry = null; p.SculptedMesh = null; p.MaterialGraph = null; p.MaterialApplied = null;  // never written back
            var ids = new HashSet<string>();
            foreach (var o in p.Objects)
            {
                string who = string.IsNullOrEmpty(o.Name) ? o.Id : o.Name;
                if (string.IsNullOrWhiteSpace(o.Id) || o.Id is "CameraNode" or "LightNode" or "SkyNode" or "RainNode" or "SnowNode" or "LightningNode" or "FogNode" or "WindNode" or "MoonNode" or "GravityNode" or "TornadoNode" or "StormNode" or "TimeNode" or "SceneRoot")
                    throw new FormatException($"object id '{o.Id}' is not allowed");
                if (!ids.Add(o.Id)) throw new FormatException($"two objects share the id '{o.Id}'");
                if (!Primitives.Kinds.Contains(o.Primitive)) throw new FormatException($"'{who}': unknown primitive '{o.Primitive}'");
                if (o.Color is not { Length: 3 } || o.Color.Any(x => !float.IsFinite(x))) throw new FormatException($"'{who}': colour must be 3 finite numbers");
                o.Geometry ??= new();
            o.Geometry.Modifiers ??= new();
            foreach (var md in o.Geometry.Modifiers)
                if (ModifierDefs.Find(md.Type) == null) throw new FormatException($"'{who}': unknown modifier '{md.Type}'");
                if (!Enum.TryParse<BooleanOp>(o.Geometry.BooleanOp, out _))
                    throw new FormatException($"'{who}': unknown boolean operation '{o.Geometry.BooleanOp}'");
                if (o.Geometry.CutterCenter is not { Length: 3 })
                    throw new FormatException($"'{who}': cutter centre must have 3 components");
                if (o.MaterialGraph != null)  // round-trip through ShaderGraph's own validation (unknown node types etc.)
                {
                    try { o.MaterialGraph = ShaderGraph.FromJson(JsonSerializer.Serialize(o.MaterialGraph)); }
                    catch (ArgumentException e) { throw new FormatException($"'{who}': material graph: " + e.Message); }
                }
                try { o.SculptedMesh?.ToMesh(); o.Poly?.ToPoly(); }
                catch (FormatException e) { throw new FormatException($"'{who}': {e.Message}"); }
                catch (ArgumentException e) { throw new FormatException($"'{who}': {e.Message}"); }
            }
            p.Version = CurrentVersion;
            p.Scripts ??= new();
            p.ScriptAssets ??= new();
            p.ScriptAttachments ??= new();
            MigrateLegacyScripts(p);   // per-object sources become shared assets (once; saves only write the new form)
            p.Scripts.Clear();
            // canonicalize the new form (also scrubs hand-edited files)
            foreach (var dead in p.ScriptAssets.Keys.Where(k => string.IsNullOrWhiteSpace(k)).ToList()) p.ScriptAssets.Remove(dead);
            foreach (var k in p.ScriptAttachments.Keys.ToList())
            {
                var l = p.ScriptAttachments[k] ?? new();
                l.RemoveAll(n => string.IsNullOrWhiteSpace(n) || !p.ScriptAssets.ContainsKey(n));
                if (l.Count == 0) p.ScriptAttachments.Remove(k); else p.ScriptAttachments[k] = l;
            }
            p.View ??= new();  // projects saved before view settings existed
            if (p.View.Camera != null && (p.View.Camera.Length != 8 || p.View.Camera.Any(x => !float.IsFinite(x))))
                throw new FormatException("camera must be 8 finite numbers");
            if (!float.IsFinite(p.View.Fov) || p.View.Fov < 10 || p.View.Fov > 120) throw new FormatException($"field of view {p.View.Fov} is out of range");
            if (!float.IsFinite(p.View.LightIntensity) || p.View.LightIntensity < 0 || p.View.LightIntensity > 10)
                throw new FormatException($"light intensity {p.View.LightIntensity} is out of range");
            return p;
        }

        // Legacy per-object gameplay scripts (Scripts: entity id -> source) become shared assets attached
        // to the same entities. Identical sources share one asset, named after the first object using it.
        private static void MigrateLegacyScripts(EditorProject p)
        {
            if (p.Scripts.Count == 0) return;
            var bySource = new Dictionary<string, string>();
            foreach (var (id, src) in p.Scripts)
            {
                if (string.IsNullOrWhiteSpace(src)) continue;
                if (!bySource.TryGetValue(src, out var name))
                {
                    string basis = SanitizeAssetName(p.Objects.FirstOrDefault(o => o.Id == id)?.Name ?? id);
                    name = UniqueAssetName(basis, p.ScriptAssets.Keys);
                    p.ScriptAssets[name] = src;
                    bySource[src] = name;
                }
                if (!p.ScriptAttachments.TryGetValue(id, out var list)) p.ScriptAttachments[id] = list = new();
                if (!list.Contains(name)) list.Add(name);
            }
        }

        // A name that also works as a .py file stem (the IDE connector exports assets by name).
        public static string SanitizeAssetName(string name)
        {
            foreach (char c in System.IO.Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            name = new string(name.Where(c => !char.IsControl(c)).ToArray()).Trim().Trim('.');
            return name.Length == 0 ? "Script" : name;
        }

        // "Movement", then "Movement.001", "Movement.002"... (Blender-style, like SceneObject.UniqueName).
        public static string UniqueAssetName(string baseName, IEnumerable<string> taken)
        {
            var set = new HashSet<string>(taken, StringComparer.OrdinalIgnoreCase);
            int dot = baseName.LastIndexOf('.');
            if (dot > 0 && baseName.Length - dot == 4 && baseName[(dot + 1)..].All(char.IsDigit)) baseName = baseName[..dot];
            if (!set.Contains(baseName)) return baseName;
            for (int i = 1; ; i++)
            {
                var n = $"{baseName}.{i:D3}";
                if (!set.Contains(n)) return n;
            }
        }
    }
}
