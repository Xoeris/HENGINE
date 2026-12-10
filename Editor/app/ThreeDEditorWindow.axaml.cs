using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Chrome;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Markup.Xaml.Converters;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Markup.Xaml.MarkupExtensions.CompiledBindings;
using Avalonia.Markup.Xaml.Templates;
using Avalonia.Markup.Xaml.XamlIl.Runtime;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CompiledAvaloniaXaml;
using HENGINE.Core;
using HENGINE.Engine.App.Ui.Bridge;
using Microsoft.Win32;

namespace HENGINE;

public partial class ThreeDEditorWindow : Window
{
	private TransformViewModel _transformViewModel = new TransformViewModel();
	private MeshInfoViewModel _meshViewModel = new MeshInfoViewModel();
	private PlayheadViewModel _timelineViewModel = new PlayheadViewModel();
	private EditableMesh _defaultCubeMesh = EditableMesh.MakeUnitCube();
	private readonly List<SceneObject> _objects = new List<SceneObject> { SceneObject.CreateDefaultCube() };
	private string? _activeId = "CubeNode";
	private readonly SubdivisionViewModel _subdivisionViewModel = new SubdivisionViewModel();
	private EditableMesh _currentCubeMesh;
	private int _smoothPasses;
	private BooleanOp _booleanOp = BooleanOp.None;
	private float _cutterRadius = 0.8f;
	private float _cutterX = 1f;
	private float _cutterY = 1f;
	private float _cutterZ = 1f;
	private bool _remesh;
	private float _remeshEdge = 0.15f;
	private readonly HENGINEController _controller;
	private bool _isEngineLinked;
	private bool _isSyncingFromEngine;
	private bool _isUpdatingSelectionSilently;
	private int _activeDragCount;
	private bool _isPendingResize;
	private int _viewportRevealToken;
	private nint _hiddenViewportChild;
	private bool _revealPending;
	private DispatcherTimer _resizeDebounceTimer;
	private int _lastViewportWidth;
	private int _lastViewportHeight;
	private Point _lastMousePosition;
	private bool _isMiddleMouseDown;
	private bool _isLeftMouseDown;
	private bool _isRightMouseDown;
	private bool _isDragSelecting;
	private Point _dragStartPoint;
	private string _currentGizmoMode = "none";
	private string _currentGizmoAxis = "";
	private bool _isGizmoModeActive;
	private bool _isGizmoDragging;
	private OffscreenViewport? _offscreen;
	private bool _loadDone;
	private bool _projectLoading;
	private bool _firstFrameSeen;
	private string _selectedEntityId = "";
	private readonly Dictionary<string, float[]> _pendingTransforms = new Dictionary<string, float[]>();
	private float[]? _pendingViewCamera;   // orbit view stashed while the engine is not linked yet
	private bool _editMode;
	private string? _editObjectId;
	private bool _editModal;
	private bool _editBakeSculpt;
	private bool _syncingEditUi;
	private bool _rebuildRunning;
	private bool _rebuildPending;
	private string? _projectPath;
	private bool _loadingProject;
	private TaskCompletionSource<Dictionary<string, float[]>>? _sceneRequest;
	private float[]? _reportedCamera;
	private static readonly FilePickerFileType ProjectFileType = new FilePickerFileType("HENGINE project")
	{
		Patterns = new string[1] { "*.hzproj" }
	};
	private readonly EditorHistory _history = new EditorHistory();
	private bool _applyingHistory;
	private bool _checkpointRunning;
	private string _pendingLabel = "";
	private DispatcherTimer? _checkpointTimer;
	private Task _historyChain = Task.CompletedTask;
	private readonly Dictionary<string, string> _scripts = new Dictionary<string, string>();
		private string _scriptTarget = "CubeNode";
	private bool _isPlaying;
	private bool _particlesPlaying = true;
	private bool _applyingParticlePreset;
	private DispatcherTimer? _particleStatusTimer;
	private static readonly (float, float, float, float, float, float, float, string, string, bool, bool)[] ParticlePresets = new(float, float, float, float, float, float, float, string, string, bool, bool)[5]
	{
		(120f, 3f, 20f, -9.8f, 2f, 0.08f, 1.2f, "1, 0.75, 0.25, 1", "0.9, 0.15, 0.05, 0", true, true),
		(220f, 0.9f, 18f, 1.6f, 1.2f, 0.22f, 1.05f, "1, 0.55, 0.12, 0.9", "0.6, 0.08, 0.02, 0", true, false),
		(60f, 0.8f, 30f, 0.5f, 4f, 0.35f, 1.05f, "0.55, 0.55, 0.6, 0.35", "0.3, 0.3, 0.32, 0", false, false),
		(300f, 5f, 10f, -9.8f, 2.5f, 0.05f, 1.05f, "0.5, 0.8, 1, 0.9", "0.2, 0.45, 1, 0.2", false, true),
		(80f, 0.3f, 180f, -0.6f, 8f, 0.04f, 4f, "1, 1, 1, 0.9", "0.9, 0.95, 1, 0.6", false, true)
	};
	private readonly ShaderGraph _materialGraph = ShaderGraph.CreateDefault();
	private string _materialGlsl = "";
	private ShaderGraphWindow? _materialWindow;
	private bool _isSculpted;
	private static readonly (string Id, string Title, string Key)[] SculptBrushes = new(string, string, string)[16]
	{
		("draw", "Draw", "X"),
		("draw_sharp", "Draw Sharp", "V"),
		("clay", "Clay", "Shift+C"),
		("clay_strips", "Clay Strips", "C"),
		("layer", "Layer", "L"),
		("inflate", "Inflate", "I"),
		("blob", "Blob", "B"),
		("crease", "Crease", ""),
		("smooth", "Smooth", "S / hold Shift"),
		("flatten", "Flatten", "T"),
		("fill", "Fill", ""),
		("scrape", "Scrape", ""),
		("pinch", "Pinch", "P"),
		("grab", "Grab", "G"),
		("snake_hook", "Snake Hook", "K"),
		("mask", "Mask", "M")
	};
	private int _sculptBrush;
	private bool _syncingSculpt;
	private readonly List<ToggleButton> _sculptBrushButtons = new List<ToggleButton>();
	private bool _applyingLens;
	private const double MacTrafficLightsWidth = 78.0;
	private SceneObject? Active => _objects.FirstOrDefault((SceneObject o) => o.Id == _activeId);
	public bool IsEditMode => _editMode;
	private static bool EmulateNumpad => EngineSettings.GetBool("input.emulateNumpad", fallback: false);
	public bool IsSculptMode => (ChkSculpt?.IsChecked == true);
	public event Action<string, string, double>? LoadProgress;
	public event Action? LoadCompleted;
	private SceneObject? FindObject(string? id)
	{
		return _objects.FirstOrDefault((SceneObject o) => o.Id == id);
	}
	[DllImport("user32.dll")]
	private static extern nint FindWindowEx(nint parent, nint after, string? cls, string? title);
	[DllImport("user32.dll")]
	private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
	private void ResizeDockedViewportNow()
	{
		if (!OperatingSystem.IsWindows())
		{
			if (_offscreen != null && _isEngineLinked)
			{
				SendResizeToEngine();
			}
			return;
		}
		nint? num = EngineViewport?.Hwnd;
		if (!num.HasValue)
		{
			return;
		}
		nint valueOrDefault = num.GetValueOrDefault();
		if (valueOrDefault == IntPtr.Zero)
		{
			return;
		}
		nint num2 = FindWindowEx(valueOrDefault, IntPtr.Zero, null, null);
		if (num2 != IntPtr.Zero)
		{
			double renderScaling = base.RenderScaling;
			int num3 = (int)(ViewportContainer.Bounds.Width * renderScaling);
			int num4 = (int)(ViewportContainer.Bounds.Height * renderScaling);
			if (num3 > 0 && num4 > 0)
			{
				SetWindowPos(num2, IntPtr.Zero, 0, 0, num3, num4, 16406u);
			}
		}
	}
	[DllImport("user32.dll")]
	private static extern bool ShowWindow(nint hwnd, int cmd);
	private void HideViewportUntilRendered(int fallbackMs = 250)
	{
		if (!OperatingSystem.IsWindows() || !_isEngineLinked)
		{
			return;
		}
		nint? num = EngineViewport?.Hwnd;
		if (!num.HasValue)
		{
			return;
		}
		nint valueOrDefault = num.GetValueOrDefault();
		if (valueOrDefault == IntPtr.Zero)
		{
			return;
		}
		nint num2 = FindWindowEx(valueOrDefault, IntPtr.Zero, null, null);
		if (num2 != IntPtr.Zero)
		{
			int token = ++_viewportRevealToken;
			_hiddenViewportChild = num2;
			_revealPending = true;
			ShowWindow(num2, 0);
			DispatcherTimer.RunOnce(delegate
			{
				RevealViewport(token);
			}, TimeSpan.FromMilliseconds(fallbackMs));
		}
	}
	private void RevealViewport(int token)
	{
		if (token == _viewportRevealToken && _hiddenViewportChild != IntPtr.Zero)
		{
			ShowWindow(_hiddenViewportChild, 8);
			_hiddenViewportChild = IntPtr.Zero;
			_revealPending = false;
		}
	}
	private void ResizeDockedViewportTo(double width, double height)
	{
		if (!OperatingSystem.IsWindows() || !_isEngineLinked)
		{
			return;
		}
		nint? num = EngineViewport?.Hwnd;
		if (!num.HasValue)
		{
			return;
		}
		nint valueOrDefault = num.GetValueOrDefault();
		if (valueOrDefault == IntPtr.Zero)
		{
			return;
		}
		nint num2 = FindWindowEx(valueOrDefault, IntPtr.Zero, null, null);
		if (num2 != IntPtr.Zero)
		{
			int num3 = (int)(width * base.RenderScaling);
			int num4 = (int)(height * base.RenderScaling);
			if (num3 > 0 && num4 > 0)
			{
				SetWindowPos(num2, IntPtr.Zero, 0, 0, num3, num4, 22u);
			}
			if (num3 > 0 && num4 > 0 && (num3 != _lastViewportWidth || num4 != _lastViewportHeight))
			{
				_lastViewportWidth = num3;
				_lastViewportHeight = num4;
				_controller.SendMessage($"{{\"type\": \"ipc_resize_viewport\", \"data\": {{\"width\": {num3}, \"height\": {num4}, \"sync\": true}}}}");
			}
			if (_revealPending && num3 > 0 && num4 > 0)
			{
				_controller.SendMessage(JsonSerializer.Serialize(new
				{
					type = "ipc_reveal_when_ready",
					data = new
					{
						token = _viewportRevealToken,
						width = num3,
						height = num4
					}
				}));
			}
		}
	}
	public ThreeDEditorWindow()
	{
		InitializeComponent();
        Xoeris.Shared.ManualDpiScale.ApplySaved(this);
		ApplySuiteTools();   // the 3D window has no scripting / Game mode (GameWindow has)
		ApplyInspectorTheme();
		ApplyBottomTabs();
		HierarchyTree.AddHandler(PointerPressedEvent, Hierarchy_PointerPressed, Avalonia.Interactivity.RoutingStrategies.Tunnel);   // before the row selects itself
		ApplyPlatformCaptionLayout();
		BuildInspectorTabs();
		RestoreLastShading();
		InitPreferences();
		if (ChkSculpt != null)
		{
			ChkSculpt.IsCheckedChanged += delegate
			{
				RefreshInteractionMode();
			};
		}
		RestoreGameMode();
		base.KeyBindings.Add(new KeyBinding
		{
			Gesture = new KeyGesture(Key.G, KeyModifiers.Alt | KeyModifiers.Control),
			Command = new PrefsCommand(delegate
			{
				if (GameModeToggle != null && CanToggleGame)
				{
					GameModeToggle.IsChecked = GameModeToggle.IsChecked != true;
				}
			})
		});
		base.Opened += delegate
		{
			WindowFrame.Square(this);
		};
		_controller = new HENGINEController();
		InitPlayMode();
		_controller.LogMessage += delegate(object? s, string msg)
		{
			Avalonia.Threading.Dispatcher.UIThread.Post(delegate
			{
				AppendLog(msg);
			});
		};
		_controller.MessageReceived += delegate(object? s, string json)
		{
			Avalonia.Threading.Dispatcher.UIThread.Post(delegate
			{
				HandleEngineMessage(json);
			});
		};
		_resizeDebounceTimer = new DispatcherTimer();
		_resizeDebounceTimer.Interval = TimeSpan.FromMilliseconds(120.0);
		_resizeDebounceTimer.Tick += delegate
		{
			_resizeDebounceTimer.Stop();
			if (_isPendingResize)
			{
				_isPendingResize = false;
				SendResizeToEngine();
			}
		};
		MeshInspectorPanel.DataContext = _meshViewModel;
		TransformBorder.DataContext = _transformViewModel;
		_transformViewModel.TransformChanged += TransformViewModel_TransformChanged;
		_currentCubeMesh = _defaultCubeMesh;
		_objects[0].Mesh = _currentCubeMesh;
		_meshViewModel.VertexCount = _defaultCubeMesh.VertCount;
		_meshViewModel.FaceCount = _defaultCubeMesh.FaceCount;
		RebuildHierarchy();
		base.PropertyChanged += delegate(object? _, AvaloniaPropertyChangedEventArgs e)
		{
			if (!(e.Property != Window.WindowStateProperty))
			{
				_ = base.WindowState;
			}
		};
		base.KeyDown += Window_KeyDown;
		InitModifierUi();
		InitSculptUi();
		InitAnimationUi();
		TrackNormalWindow();
		InstallHierarchyDrag();
		InstallTextBoxBehavior();
		RebuildCameraUi();
		UseOffscreenViewportOffWindows();
		WireInputHandlers();
	}
	private void UseOffscreenViewportOffWindows()
	{
		if (OperatingSystem.IsWindows() || !(EngineViewport.Parent is Panel panel))
		{
			return;
		}
		int val = panel.Children.IndexOf(EngineViewport);
		panel.Children.Remove(EngineViewport);
		_offscreen = new OffscreenViewport(delegate(string msg)
		{
			if (_isEngineLinked)
			{
				_controller.SendMessage(msg);
			}
		});
		panel.Children.Insert(Math.Max(0, val), _offscreen);
	}
	private void WireInputHandlers()
	{
		foreach (GridSplitter item in this.GetVisualDescendants().OfType<GridSplitter>())
		{
			item.AddHandler(InputElement.PointerPressedEvent, Splitter_PointerPressed, RoutingStrategies.Tunnel);
			item.AddHandler(InputElement.PointerReleasedEvent, Splitter_PointerReleased, RoutingStrategies.Tunnel);
		}
		ViewportContainer.AddHandler(InputElement.PointerPressedEvent, Viewport_PointerPressed, RoutingStrategies.Tunnel);
		ViewportContainer.AddHandler(InputElement.PointerMovedEvent, Viewport_PointerMoved, RoutingStrategies.Tunnel);
		ViewportContainer.AddHandler(InputElement.PointerReleasedEvent, Viewport_PointerReleased, RoutingStrategies.Tunnel);
		ViewportContainer.AddHandler(InputElement.PointerWheelChangedEvent, Viewport_PointerWheelChanged, RoutingStrategies.Tunnel);
	}
	private void TopBar_PointerPressed(object? sender, PointerPressedEventArgs e)
	{
		if (e.GetCurrentPoint(TopBar).Properties.IsLeftButtonPressed)
		{
			if (e.ClickCount == 2)
			{
				base.WindowState = ((base.WindowState != WindowState.Maximized) ? WindowState.Maximized : WindowState.Normal);
			}
			else
			{
				BeginMoveDrag(e);
			}
		}
	}
	private void ReportLoad(string stage, string detail, double percent)
	{
		if (!_loadDone)
		{
			this.LoadProgress?.Invoke(stage, detail, percent);
		}
	}
	private void CompleteLoad()
	{
		if (!_loadDone && !_projectLoading)
		{
			_loadDone = true;
			this.LoadCompleted?.Invoke();
		}
	}
	protected override async void OnOpened(EventArgs e)
	{
		base.OnOpened(e);
		ReportLoad("Starting engine...", "HENGINE Core (HENGINECore.exe)", 10.0);
		AppendLog("[EDITOR] Initializing 3D Viewport...");
		AppendLog("[EDITOR] Linking Native Core Systems...");
		AppendLog("[EDITOR] Keyboard Shortcuts: G=Move | R=Rotate | S=Scale | X/Y/Z=Constrain | ESC=Cancel");
		await _controller.StartEngineAsync();
		StatusText.Text = "ENGINE STARTING...";
		ReportLoad("Starting engine...", "Waiting for the engine's viewport window", 25.0);
		base.SizeChanged += ThreeDEditorWindow_SizeChanged;
		ViewportContainer.SizeChanged += ThreeDEditorWindow_SizeChanged;
	}
	private void ThreeDEditorWindow_SizeChanged(object? sender, SizeChangedEventArgs e)
	{
		if (_isEngineLinked && !_gameSwapping)
		{
			ResizeDockedViewportNow();
			_isPendingResize = true;
			_resizeDebounceTimer.Stop();
			_resizeDebounceTimer.Start();
		}
	}
	private void HandleEngineMessage(string json)
	{
		try
		{
			using JsonDocument jsonDocument = JsonDocument.Parse(json);
			JsonElement rootElement = jsonDocument.RootElement;
			string text = rootElement.GetProperty("type").GetString();
			bool flag;
			switch (text)
			{
			case "transform_update":
			case "selection_update":
			case "transform_record":
				flag = true;
				break;
			default:
				flag = false;
				break;
			}
			if (flag)
			{
				RecordTransform(rootElement);
			}
			if (text == "first_frame")
			{
				_firstFrameSeen = true;
				ReportLoad("Rendering first frame...", "", 96.0);
				CompleteLoad();
				return;
			}
			if (text == "native_handle" && !_isEngineLinked)
			{
				ReportLoad("Docking viewport...", "Loading HENGINEViewport.dll and creating the OpenGL context", 45.0);
				AttachToEngine(rootElement.GetProperty("handle").GetInt64());
				return;
			}
			switch (text)
			{
			case "viewport_ready":
				RevealViewport(rootElement.GetProperty("token").GetInt32());
				return;
			case "log":
			{
				string text2 = rootElement.GetProperty("message").GetString();
				AppendLog("[ENGINE] " + text2);
				return;
			}
			case "selection_update":
			{
				string text4 = rootElement.GetProperty("entity_id").GetString();
				AppendLog("[EDITOR] Selected: " + text4);
				UpdateTreeViewSelection(text4);
				JsonElement value6;
				float x = (rootElement.TryGetProperty("px", out value6) ? value6.GetSingle() : 0f);
				JsonElement value7;
				float y = (rootElement.TryGetProperty("py", out value7) ? value7.GetSingle() : 0f);
				JsonElement value8;
				float z = (rootElement.TryGetProperty("pz", out value8) ? value8.GetSingle() : 0f);
				JsonElement value9;
				float x2 = (rootElement.TryGetProperty("rx", out value9) ? value9.GetSingle() : 0f);
				JsonElement value10;
				float y2 = (rootElement.TryGetProperty("ry", out value10) ? value10.GetSingle() : 0f);
				JsonElement value11;
				float z2 = (rootElement.TryGetProperty("rz", out value11) ? value11.GetSingle() : 0f);
				JsonElement value12;
				float x3 = (rootElement.TryGetProperty("sx", out value12) ? value12.GetSingle() : 1f);
				JsonElement value13;
				float y3 = (rootElement.TryGetProperty("sy", out value13) ? value13.GetSingle() : 1f);
				JsonElement value14;
				float z3 = (rootElement.TryGetProperty("sz", out value14) ? value14.GetSingle() : 1f);
				_isSyncingFromEngine = true;
				_transformViewModel.Position = new HzVec3
				{
					X = x,
					Y = y,
					Z = z
				};
				_transformViewModel.Rotation = new HzVec3
				{
					X = x2,
					Y = y2,
					Z = z2
				};
				_transformViewModel.Scale = new HzVec3
				{
					X = x3,
					Y = y3,
					Z = z3
				};
				_isSyncingFromEngine = false;
				return;
			}
			case "selection_multi":
			{
				string[] value5 = (from j in rootElement.GetProperty("ids").EnumerateArray()
					select j.GetString()).ToArray();
				UpdateTreeViewSelection(string.Join("\n", value5));
				return;
			}
			case "scene_state":
			{
				Dictionary<string, float[]> dictionary = new Dictionary<string, float[]>();
				foreach (JsonProperty item in rootElement.GetProperty("entities").EnumerateObject())
				{
					dictionary[item.Name] = (from v in item.Value.EnumerateArray()
						select v.GetSingle()).ToArray();
				}
				_reportedCamera = (rootElement.TryGetProperty("camera", out var value2) ? (from v in value2.EnumerateArray()
					select v.GetSingle()).ToArray() : null);
				_sceneRequest?.TrySetResult(dictionary);
				return;
			}
			case "play_state":
				OnPlayState(rootElement);
				return;
			case "script_status":
			case "script_error":
				OnScriptMessage(text, rootElement);
				return;
			case "emitter_status":
			{
				JsonElement value16;
				int value15 = (rootElement.TryGetProperty("count", out value16) ? value16.GetInt32() : 0);
				if (TxtParticleCount != null)
				{
					TxtParticleCount.Text = $"{value15} live";
				}
				return;
			}
			case "material_status":
			{
				JsonElement value3;
				bool flag2 = rootElement.TryGetProperty("ok", out value3) && value3.GetBoolean();
				JsonElement value4;
				string text3 = (rootElement.TryGetProperty("error", out value4) ? (value4.GetString() ?? "") : "");
				if (TxtMaterialStatus != null)
				{
					TxtMaterialStatus.Text = ((!flag2) ? ("Shader error: " + text3) : ((_materialGlsl.Length > 0) ? "Shader graph material applied" : "Plain colour"));
				}
				if (!flag2)
				{
					AppendLog("[EDITOR] Material rejected by the viewport: " + text3);
				}
				_materialWindow?.ReportEngineStatus(flag2, text3);
				return;
			}
			case "render_device":
			{
				RenderDevices.ActiveInfo = (rootElement.TryGetProperty("info", out var value) ? (value.GetString() ?? "") : "");
				return;
			}
			case "render_progress":
			case "render_done":
				flag = true;
				break;
			default:
				flag = false;
				break;
			}
			if (flag)
			{
				if (!(text == "render_done") || !OnAnimationRenderDone(rootElement))
				{
					OnRenderMessage(text, rootElement);
				}
				return;
			}
			switch (text)
			{
			case "gp_stroke":
				OnGpStroke(rootElement);
				break;
			case "gp_erase":
				OnGpErase(rootElement);
				break;
			case "camera_view":
			{
				_cameraView = rootElement.TryGetProperty("on", out var value26) && value26.GetBoolean();
				RebuildCameraUi();
				break;
			}
			case "editor_script_result":
				OnEditorScriptResult(rootElement);
				break;
			case "weights_painted":
				OnWeightsPainted(rootElement);
				break;
			case "sculpt_state":
				OnSculptState(rootElement);
				break;
			case "mesh_sculpted":
				OnMeshSculpted(rootElement);
				break;
			case "mesh_edited":
				OnMeshEdited(rootElement);
				break;
			case "edit_state":
				OnEditState(rootElement);
				break;
			case "editor_shortcut":
				OnEditorShortcut(rootElement);
				break;
			case "transform_update":
			{
				JsonElement value17;
				float x4 = (rootElement.TryGetProperty("px", out value17) ? value17.GetSingle() : 0f);
				JsonElement value18;
				float y4 = (rootElement.TryGetProperty("py", out value18) ? value18.GetSingle() : 0f);
				JsonElement value19;
				float z4 = (rootElement.TryGetProperty("pz", out value19) ? value19.GetSingle() : 0f);
				JsonElement value20;
				float x5 = (rootElement.TryGetProperty("rx", out value20) ? value20.GetSingle() : 0f);
				JsonElement value21;
				float y5 = (rootElement.TryGetProperty("ry", out value21) ? value21.GetSingle() : 0f);
				JsonElement value22;
				float z5 = (rootElement.TryGetProperty("rz", out value22) ? value22.GetSingle() : 0f);
				JsonElement value23;
				float x6 = (rootElement.TryGetProperty("sx", out value23) ? value23.GetSingle() : 1f);
				JsonElement value24;
				float y6 = (rootElement.TryGetProperty("sy", out value24) ? value24.GetSingle() : 1f);
				JsonElement value25;
				float z6 = (rootElement.TryGetProperty("sz", out value25) ? value25.GetSingle() : 1f);
				_isSyncingFromEngine = true;
				_transformViewModel.Position = new HzVec3
				{
					X = x4,
					Y = y4,
					Z = z4
				};
				_transformViewModel.Rotation = new HzVec3
				{
					X = x5,
					Y = y5,
					Z = z5
				};
				_transformViewModel.Scale = new HzVec3
				{
					X = x6,
					Y = y6,
					Z = z6
				};
				_isSyncingFromEngine = false;
				MarkChanged("Transform");
				break;
			}
			case "gizmo_mode_update":
			{
				string text5 = rootElement.GetProperty("mode").GetString();
				_isUpdatingSelectionSilently = true;
				try
				{
					switch (text5)
					{
					case "none":
						if (RadSelect != null)
						{
							RadSelect.IsChecked = true;
						}
						break;
					case "move":
					case "translate":
						if (RadTranslate != null)
						{
							RadTranslate.IsChecked = true;
						}
						break;
					case "rotate":
						if (RadRotate != null)
						{
							RadRotate.IsChecked = true;
						}
						break;
					case "scale":
						if (RadScale != null)
						{
							RadScale.IsChecked = true;
						}
						break;
					}
					break;
				}
				finally
				{
					_isUpdatingSelectionSilently = false;
				}
			}
			}
		}
		catch (Exception ex)
		{
			AppendLog("[EDITOR] Failed to parse engine message: " + ex.Message);
		}
	}
	private async void AttachToEngine(long engineHandle)
	{
		if (_offscreen != null)
		{
			double renderScaling = base.RenderScaling;
			int num = Math.Max(64, (int)(ViewportContainer.Bounds.Width * renderScaling));
			int num2 = Math.Max(64, (int)(ViewportContainer.Bounds.Height * renderScaling));
			AppendLog($"[EDITOR] Attaching offscreen viewport ({num}x{num2})");
			_controller.SendMessage(JsonSerializer.Serialize(new
			{
				type = "ipc_attach_viewport",
				data = new
				{
					handle = 0,
					offscreen = true,
					shm = _offscreen.SharedPath,
					width = num,
					height = num2
				}
			}));
			_offscreen.Start();
			await FinishAttach();
			return;
		}
		nint uiHandle = IntPtr.Zero;
		for (int retries = 0; retries < 20; retries++)
		{
			uiHandle = EngineViewport.Hwnd;
			if (uiHandle != IntPtr.Zero)
			{
				break;
			}
			await Task.Delay(100);
		}
		if (uiHandle == IntPtr.Zero)
		{
			AppendLog("[EDITOR] CRITICAL ERROR: Viewport Host HWND failed to materialize.");
			StatusText.Text = "HOST ERROR";
			return;
		}
		AppendLog($"[EDITOR] Attaching Engine Viewport to Host HWND: {uiHandle}");
		string json = $"{{\"type\": \"ipc_attach_viewport\", \"data\": {{\"handle\": {((IntPtr)uiHandle).ToInt64()}}}}}";
		_controller.SendMessage(json);
		await FinishAttach();
	}
	private async Task FinishAttach()
	{
		_isEngineLinked = true;
		SendOrbitSetting();
		ReportLoad("Loading scene...", $"{_objects.Count} objects, scripts, camera, lights", 65.0);
		SaveActive();
		foreach (SceneObject @object in _objects)
		{
			SendObjectToEngine(@object);
		}
		if ((ChkSculpt?.IsChecked == true))
		{
			ChkSculpt_Changed(null, new RoutedEventArgs());
		}
		if ((ChkParticles?.IsChecked == true))
		{
			ChkParticles_Changed(null, new RoutedEventArgs());
		}
		SendScripts();
		SendGp();
		SendCamera();
		SendLightIcons();
		ApplyBuiltinVisibility();
		_controller.SendMessage(JsonSerializer.Serialize(new
		{
			type = "ipc_set_view",
			data = new
			{
				fov = (float)(SliderFov?.Value ?? 45.0),
				light_intensity = (float)(SliderLightIntensity?.Value ?? 1.0)
			}
		}));
		if (_pendingViewCamera != null)
		{
			_controller.SendMessage(JsonSerializer.Serialize(new
			{
				type = "ipc_set_view",
				data = new
				{
					camera = _pendingViewCamera
				}
			}));
			_pendingViewCamera = null;
		}
		SendViewLens();
		RenderMode_CheckedChanged(null, new RoutedEventArgs());
		SendRenderScale();
		SendRenderDevice();
		SendRenderEngine();
		StatusText.Text = "READY";
		AppendLog("[EDITOR] Viewport linked successfully");
		ReportLoad("Rendering first frame...", "Compiling shaders", 85.0);
		_lastViewportWidth = (_lastViewportHeight = 0);
		SendResizeToEngine();
		await Task.Delay(300);
		SendResizeToEngine();
		if (!_history.CanUndo)
		{
			await ResetHistory();
		}
	}
	private void SendResizeToEngine()
	{
		if (_isEngineLinked)
		{
			double renderScaling = base.RenderScaling;
			int num = (int)(ViewportContainer.Bounds.Width * renderScaling);
			int num2 = (int)(ViewportContainer.Bounds.Height * renderScaling);
			if (num > 0 && num2 > 0 && (num != _lastViewportWidth || num2 != _lastViewportHeight))
			{
				_lastViewportWidth = num;
				_lastViewportHeight = num2;
				string json = $"{{\"type\": \"ipc_resize_viewport\", \"data\": {{\"width\": {num}, \"height\": {num2}, \"sync\": true}}}}";
				_controller.SendMessage(json);
			}
		}
	}
	private void Splitter_PointerPressed(object? sender, PointerPressedEventArgs e)
	{
		_activeDragCount++;
	}
	private void Splitter_PointerReleased(object? sender, PointerReleasedEventArgs e)
	{
		_activeDragCount = Math.Max(0, _activeDragCount - 1);
		if (_activeDragCount == 0)
		{
			Avalonia.Threading.Dispatcher.UIThread.Post(async delegate
			{
				await Task.Delay(50);
				SendResizeToEngine();
				ResizeOverlay.IsVisible = false;
			});
		}
	}
	private void AppendLog(string message)
	{
		string value = DateTime.Now.ToString("HH:mm:ss");
		TerminalTextBox.Text += $"[{value}] {message}\n";
		if (EngineSettings.GetBool("logs.autoScroll", fallback: true))
		{
			TerminalScroller.ScrollToEnd();
		}
	}
	private void ClearTerminal_Click(object? sender, RoutedEventArgs e)
	{
		TerminalTextBox.Text = string.Empty;
	}
	private void SelectAllTerminal_Click(object? sender, RoutedEventArgs e)
	{
		TerminalTextBox.Focus();
		TerminalTextBox.SelectAll();
	}
	private async void CopyTerminal_Click(object? sender, RoutedEventArgs e)
	{
		string text = (string.IsNullOrEmpty(TerminalTextBox.SelectedText) ? (TerminalTextBox.Text ?? string.Empty) : TerminalTextBox.SelectedText);
		IClipboard clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
		if (clipboard != null)
		{
			await clipboard.SetTextAsync(text);
		}
	}
	private void Minimize_Click(object? sender, RoutedEventArgs e)
	{
		base.WindowState = WindowState.Minimized;
	}
	private void Maximize_Click(object? sender, RoutedEventArgs e)
	{
		base.WindowState = ((base.WindowState != WindowState.Maximized) ? WindowState.Maximized : WindowState.Normal);
	}
	private void Close_Click(object? sender, RoutedEventArgs e)
	{
		Close();
	}
	private void OpenHub_Click(object? sender, RoutedEventArgs e)
	{
		ShowHub();
	}
	private void CloseToHub_Click(object? sender, RoutedEventArgs e)
	{
		if (HubLauncher.Show()) Close();
	}
	private static void ShowHub() => HubLauncher.Show();
	protected override void OnClosed(EventArgs e)
	{
		_resizeDebounceTimer?.Stop();
		_controller.Dispose();
		base.OnClosed(e);
	}
	private void Action_Placeholder(object? sender, RoutedEventArgs e)
	{
		Console.WriteLine("[EDITOR] This engine feature is coming soon in the next Beta update.");
	}
	private string Px(double logical)
	{
		return (logical * base.RenderScaling).ToString(CultureInfo.InvariantCulture);
	}
	private void Viewport_PointerPressed(object? sender, PointerPressedEventArgs e)
	{
		if (_offscreen != null || !_isEngineLinked)
		{
			return;
		}
		ViewportContainer.Focus();
		_lastMousePosition = e.GetPosition(ViewportContainer);
		PointerPointProperties properties = e.GetCurrentPoint(ViewportContainer).Properties;
		if (properties.IsMiddleButtonPressed)
		{
			_isMiddleMouseDown = true;
			e.Pointer.Capture(ViewportContainer);
			e.Handled = true;
		}
		else if (properties.IsLeftButtonPressed)
		{
			_isLeftMouseDown = true;
			_dragStartPoint = _lastMousePosition;
			_isDragSelecting = true;
			if (_isGizmoModeActive && !string.IsNullOrEmpty(_currentGizmoAxis))
			{
				_isGizmoDragging = true;
				AppendLog($"[EDITOR] {_currentGizmoMode.ToUpper()} on {_currentGizmoAxis.ToUpper()} axis - drag to transform");
			}
			KeyModifiers keyModifiers = e.KeyModifiers;
			string json = $"{{\"type\": \"ipc_left_mouse_down\", \"x\": {Px(_lastMousePosition.X)}, \"y\": {Px(_lastMousePosition.Y)}, \"shift\": {(keyModifiers.HasFlag(KeyModifiers.Shift) ? "true" : "false")}, \"ctrl\": {(keyModifiers.HasFlag(KeyModifiers.Control) ? "true" : "false")}, \"alt\": {(keyModifiers.HasFlag(KeyModifiers.Alt) ? "true" : "false")}}}";
			_controller.SendMessage(json);
			e.Pointer.Capture(ViewportContainer);
			e.Handled = true;
		}
		else
		{
			if (!properties.IsRightButtonPressed)
			{
				return;
			}
			_isRightMouseDown = true;
			if (_editMode)
			{
				_controller.SendMessage("{\"type\": \"ipc_right_mouse_down\"}");
				e.Handled = true;
				return;
			}
			_controller.SendMessage("{\"type\": \"ipc_right_mouse_down\"}");
			if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
			{
				string json2 = $"{{\"type\": \"ipc_circle_select_start\", \"x\": {Px(_lastMousePosition.X)}, \"y\": {Px(_lastMousePosition.Y)}, \"radius\": 50.0}}";
				_controller.SendMessage(json2);
				e.Pointer.Capture(ViewportContainer);
				e.Handled = true;
			}
		}
	}
	private void Viewport_PointerMoved(object? sender, PointerEventArgs e)
	{
		if (_offscreen != null || !_isEngineLinked)
		{
			return;
		}
		Point position = e.GetPosition(ViewportContainer);
		if (_isMiddleMouseDown)
		{
			double num = position.X - _lastMousePosition.X;
			double num2 = position.Y - _lastMousePosition.Y;
			_lastMousePosition = position;
			if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
			{
				_controller.SendMessage($"{{\"type\": \"ipc_mouse_pan\", \"dx\": {num.ToString(CultureInfo.InvariantCulture)}, \"dy\": {num2.ToString(CultureInfo.InvariantCulture)}}}");
			}
			else if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
			{
				_controller.SendMessage("{\"type\": \"ipc_mouse_zoom_drag\", \"dy\": " + num2.ToString(CultureInfo.InvariantCulture) + "}");
			}
			else
			{
				_controller.SendMessage($"{{\"type\": \"ipc_mouse_rotate\", \"dx\": {num.ToString(CultureInfo.InvariantCulture)}, \"dy\": {num2.ToString(CultureInfo.InvariantCulture)}}}");
			}
			e.Handled = true;
		}
		else if (_isLeftMouseDown)
		{
			string json = $"{{\"type\": \"ipc_left_mouse_move\", \"x\": {Px(position.X)}, \"y\": {Px(position.Y)}}}";
			_controller.SendMessage(json);
			e.Handled = true;
		}
		else if (_isGizmoDragging && _isGizmoModeActive && !string.IsNullOrEmpty(_currentGizmoAxis))
		{
			double num3 = position.X - _lastMousePosition.X;
			double num4 = position.Y - _lastMousePosition.Y;
			_lastMousePosition = position;
			string json2 = $"{{\"type\": \"ipc_gizmo_mode_drag\", \"x\": {Px(position.X)}, \"y\": {Px(position.Y)}, \"dx\": {num3.ToString(CultureInfo.InvariantCulture)}, \"dy\": {num4.ToString(CultureInfo.InvariantCulture)}}}";
			_controller.SendMessage(json2);
			e.Handled = true;
		}
		else if (_isRightMouseDown && e.KeyModifiers.HasFlag(KeyModifiers.Control))
		{
			_controller.SendMessage($"{{\"type\": \"ipc_circle_select_update\", \"x\": {Px(position.X)}, \"y\": {Px(position.Y)}, \"radius\": 50.0}}");
			e.Handled = true;
		}
		else
		{
			_lastMousePosition = position;
			_controller.SendMessage($"{{\"type\": \"ipc_gizmo_hover\", \"x\": {Px(position.X)}, \"y\": {Px(position.Y)}}}");
		}
	}
	private void Viewport_PointerReleased(object? sender, PointerReleasedEventArgs e)
	{
		if (_offscreen != null || !_isEngineLinked)
		{
			return;
		}
		Point position = e.GetPosition(ViewportContainer);
		switch (e.GetCurrentPoint(ViewportContainer).Properties.PointerUpdateKind)
		{
		case PointerUpdateKind.MiddleButtonReleased:
			_isMiddleMouseDown = false;
			e.Pointer.Capture(null);
			e.Handled = true;
			break;
		case PointerUpdateKind.LeftButtonReleased:
		{
			_isLeftMouseDown = false;
			_isGizmoDragging = false;
			e.Pointer.Capture(null);
			string json = $"{{\"type\": \"ipc_left_mouse_up\", \"x\": {Px(position.X)}, \"y\": {Px(position.Y)}}}";
			_controller.SendMessage(json);
			e.Handled = true;
			break;
		}
		case PointerUpdateKind.RightButtonReleased:
			_isRightMouseDown = false;
			e.Pointer.Capture(null);
			if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
			{
				_controller.SendMessage($"{{\"type\": \"ipc_circle_select_end\", \"x\": {Px(position.X)}, \"y\": {Px(position.Y)}}}");
				e.Handled = true;
			}
			break;
		}
	}
	private void Viewport_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
	{
		if (_offscreen == null && _isEngineLinked)
		{
			int value = (int)(e.Delta.Y * 120.0);
			_controller.SendMessage($"{{\"type\": \"ipc_mouse_zoom\", \"delta\": {value}}}");
			e.Handled = true;
		}
	}
	private void Window_KeyDown(object? sender, KeyEventArgs e)
	{
		if (e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) && e.Key == Key.Q)
		{
			Close();
			e.Handled = true;
			return;
		}
		if (!_isEngineLinked)
		{
			return;
		}
		IInputElement inputElement = base.FocusManager?.GetFocusedElement();
		bool flag = ((inputElement is TextBox || inputElement is CodeEditor) ? true : false);
		bool flag2 = flag;
		if (!flag2)
		{
			bool flag3 = e.KeyModifiers.HasFlag(KeyModifiers.Control);
			switch (ViewKey(e.Key))
			{
			case Key.NumPad0:
			{
				bool flag4 = flag3 && e.KeyModifiers.HasFlag(KeyModifiers.Alt);
				_controller.SendMessage(flag4 ? "{\"type\": \"ipc_camera_to_view\"}" : "{\"type\": \"ipc_camera_view\", \"data\": {\"mode\": 2}}");
				e.Handled = true;
				return;
			}
			case Key.NumPad1:
			{
				int num3 = ((!flag3) ? 1 : 2);
				_controller.SendMessage($"{{\"type\": \"ipc_set_view_preset\", \"preset\": {num3}}}");
				AppendLog("[EDITOR] Viewpoint preset: " + ((num3 == 1) ? "FRONT" : "BACK"));
				e.Handled = true;
				return;
			}
			case Key.NumPad3:
			{
				int num2 = (flag3 ? 6 : 5);
				_controller.SendMessage($"{{\"type\": \"ipc_set_view_preset\", \"preset\": {num2}}}");
				AppendLog("[EDITOR] Viewpoint preset: " + ((num2 == 5) ? "RIGHT" : "LEFT"));
				e.Handled = true;
				return;
			}
			case Key.NumPad7:
			{
				int num = (flag3 ? 4 : 3);
				_controller.SendMessage($"{{\"type\": \"ipc_set_view_preset\", \"preset\": {num}}}");
				AppendLog("[EDITOR] Viewpoint preset: " + ((num == 3) ? "TOP" : "BOTTOM"));
				e.Handled = true;
				return;
			}
			}
		}
		if (e.Key == Key.F12 && !flag2)
		{
			OpenRenderWindow(startNow: true);
			e.Handled = true;
			return;
		}
		flag = !flag2;
		bool flag5;
		if (flag)
		{
			Key key = e.Key;
			flag5 = ((key == Key.Space || (uint)(key - 23) <= 3u || key == Key.I) ? true : false);
			flag = flag5;
		}
		if (flag && HandleAnimationKey(e.Key.ToString(), e.KeyModifiers.HasFlag(KeyModifiers.Shift), e.KeyModifiers.HasFlag(KeyModifiers.Control), e.KeyModifiers.HasFlag(KeyModifiers.Alt)))
		{
			e.Handled = true;
			return;
		}
		flag = !flag2 && IsSculptMode && !_editMode;
		if (flag)
		{
			Key key = e.Key;
			bool flag6 = key >= Key.A && key <= Key.Z;
			if (!flag6)
			{
				key = e.Key;
				bool flag7 = ((key == Key.OemOpenBrackets || key == Key.OemCloseBrackets) ? true : false);
				flag6 = flag7;
			}
			flag = flag6;
		}
		flag5 = flag;
		if (flag5)
		{
			bool flag6 = e.KeyModifiers.HasFlag(KeyModifiers.Control);
			if (flag6)
			{
				Key key = e.Key;
				bool flag7 = ((key == Key.O || key == Key.S || (uint)(key - 68) <= 1u) ? true : false);
				flag6 = flag7;
			}
			flag5 = !flag6;
		}
		if (flag5)
		{
			_controller.SendMessage(JsonSerializer.Serialize(new
			{
				type = "ipc_sculpt_key",
				data = new
				{
					key = e.Key.ToString(),
					shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift),
					ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control),
					alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt)
				}
			}));
			e.Handled = true;
			return;
		}
		flag5 = !flag2 && e.KeyModifiers == KeyModifiers.None && !_editMode;
		if (flag5)
		{
			switch (e.Key)
			{
			case Key.Return:
			case Key.Escape:
			case Key.G:
			case Key.R:
			case Key.S:
			case Key.X:
			case Key.Y:
			case Key.Z:
				flag = true;
				break;
			default:
				flag = false;
				break;
			}
			flag5 = flag;
		}
		if (flag5)
		{
			int value = e.Key switch
			{
				Key.Escape => 27, 
				Key.Return => 13, 
				_ => (int)(65 + (e.Key - 44)), 
			};
			_controller.SendMessage($"{{\"type\": \"ipc_viewport_key\", \"vk\": {value}}}");
			e.Handled = true;
		}
		else if (flag2 && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift)
		{
			return;   // typing in a text field: the tool shortcuts below must not eat G, Q, R, S, X, Y, Z
		}
		else if (e.Key == Key.G)
		{
			if (RadTranslate != null)
			{
				RadTranslate.IsChecked = true;
			}
			e.Handled = true;
		}
		else if (e.Key == Key.R)
		{
			if (RadRotate != null)
			{
				RadRotate.IsChecked = true;
			}
			e.Handled = true;
		}
		else if (e.Key == Key.S)
		{
			if (RadScale != null)
			{
				RadScale.IsChecked = true;
			}
			e.Handled = true;
		}
		else if (e.Key == Key.Q)
		{
			if (RadSelect != null)
			{
				RadSelect.IsChecked = true;
			}
			e.Handled = true;
		}
		else if (e.Key == Key.X)
		{
			if (_isGizmoModeActive)
			{
				_currentGizmoAxis = ((_currentGizmoAxis == "x") ? "" : "x");
				_controller.SendMessage("{\"type\": \"ipc_gizmo_axis\", \"axis\": \"" + _currentGizmoAxis + "\"}");
				AppendLog("[EDITOR] Gizmo Axis: " + ((_currentGizmoAxis == "x") ? "X (Constrained)" : "FREE"));
			}
			e.Handled = true;
		}
		else if (e.Key == Key.Y)
		{
			if (_isGizmoModeActive)
			{
				_currentGizmoAxis = ((_currentGizmoAxis == "y") ? "" : "y");
				_controller.SendMessage("{\"type\": \"ipc_gizmo_axis\", \"axis\": \"" + _currentGizmoAxis + "\"}");
				AppendLog("[EDITOR] Gizmo Axis: " + ((_currentGizmoAxis == "y") ? "Y (Constrained)" : "FREE"));
			}
			e.Handled = true;
		}
		else if (e.Key == Key.Z)
		{
			if (_isGizmoModeActive)
			{
				_currentGizmoAxis = ((_currentGizmoAxis == "z") ? "" : "z");
				_controller.SendMessage("{\"type\": \"ipc_gizmo_axis\", \"axis\": \"" + _currentGizmoAxis + "\"}");
				AppendLog("[EDITOR] Gizmo Axis: " + ((_currentGizmoAxis == "z") ? "Z (Constrained)" : "FREE"));
			}
			e.Handled = true;
		}
		else if (e.Key == Key.Escape)
		{
			_isGizmoDragging = false;
			_controller.SendMessage("{\"type\": \"ipc_gizmo_cancel\"}");
			AppendLog("[EDITOR] Transformation cancelled");
			e.Handled = true;
		}
		else if (e.Key == Key.Return || e.Key == Key.Return)
		{
			_isGizmoDragging = false;
			_controller.SendMessage("{\"type\": \"ipc_gizmo_confirm\"}");
			AppendLog("[EDITOR] Transformation confirmed");
			e.Handled = true;
		}
	}
	private void Hierarchy_SelectionChanged(object? sender, SelectionChangedEventArgs e)
	{
		Avalonia.Threading.Dispatcher.UIThread.Post(delegate
		{
			UpdateAnimationUi();
		});
		if (!_isUpdatingSelectionSilently && HandleSceneNodeSelection()) return;   // another scene's node: open that scene
		if (_isUpdatingSelectionSilently || !(sender is TreeView { SelectedItems: not null } treeView))
		{
			return;
		}
		List<TreeViewItem> list = treeView.SelectedItems.OfType<TreeViewItem>().Where(i => !IsFolderRow(i)).ToList();
		if (list.Count == 0)
		{
			return;
		}
		string entity_id = string.Join("\n", list.Select((TreeViewItem selectedNode) => (selectedNode.Tag as string) ?? BuiltinNodeIdOf(selectedNode) ?? ""));
		string text = (list.Last().Tag as string) ?? BuiltinNodeIdOf(list.Last()) ?? "";
		if (_editMode && text != _editObjectId)
		{
			SetEditMode(on: false);
		}
		ShowInspectorFor(text);
		if (_isEngineLinked)
		{
			_controller.SendMessage(JsonSerializer.Serialize(new
			{
				type = "ipc_select_entity",
				entity_id = entity_id
			}));
		}
	}
	private void ShowInspectorFor(string? entityId)
	{
		bool flag = FindObject(entityId) != null;
		if (!flag)
		{
			bool flag2 = IsBuiltinNodeId(entityId);
			flag = flag2;
		}
		_selectedEntityId = ((flag || FindLight(entityId) != null || FindVfx(entityId) != null || IsCameraId(entityId)) ? entityId : "");
		NoSelectionPanel.IsVisible = false;
		MeshInspectorPanel.IsVisible = false;
		CameraInspectorPanel.IsVisible = false;
		LightInspectorPanel.IsVisible = false;
		if (SkyObjPanel != null) SkyObjPanel.IsVisible = false;
		if (WeatherObjPanel != null) WeatherObjPanel.IsVisible = false;
		if (VfxObjPanel != null) VfxObjPanel.IsVisible = false;
		if (LightObjPanel != null)
		{
			LightObjPanel.IsVisible = false;
		}
		if (FindObject(entityId) != null)
		{
			ActivateObject(entityId);
			MeshInspectorPanel.IsVisible = true;
		}
		else if (FindVfx(entityId) != null)
		{
			VfxObjPanel.IsVisible = true;
			RebuildVfxUi();
		}
		else if (FindLight(entityId) != null)
		{
			LightObjPanel.IsVisible = true;
			RebuildLightUi();
		}
		else if (IsCameraId(entityId))
		{
			_camUiId = entityId;
			CameraInspectorPanel.IsVisible = true;
			RebuildCameraUi();
		}
		else if (entityId == "SkyNode")
		{
			SkyObjPanel.IsVisible = true;
			RebuildSkyUi();
		}
		else if (IsWeatherId(entityId))
		{
			WeatherObjPanel.IsVisible = true;
			RebuildWeatherUi(entityId!);
		}
		else if (entityId == "LightNode")
		{
			LightInspectorPanel.IsVisible = true;
		}
		else
		{
			NoSelectionPanel.IsVisible = true;
		}
		RebuildScriptAttachUi();
	}
	private void UpdateTreeViewSelection(string? entityId)
	{
		Avalonia.Threading.Dispatcher.UIThread.Post(delegate
		{
			UpdateAnimationUi();
		});
		_isUpdatingSelectionSilently = true;
		try
		{
			HierarchyTree.SelectedItems.Clear();
			string[] array = (entityId ?? "").Split('\n');
			string entityId2 = ((array.Length != 0) ? array[0] : "");
			string[] array2 = array;
			foreach (string id in array2)
			{
				if (!string.IsNullOrEmpty(id))
				{
					TreeViewItem treeViewItem = FindRow(id);
					if (treeViewItem != null)
					{
						HierarchyTree.SelectedItems.Add(treeViewItem);
					}
				}
			}
			ShowInspectorFor(entityId2);
		}
		finally
		{
			_isUpdatingSelectionSilently = false;
		}
	}
	private string GetSelectedEntityId()
	{
		return _selectedEntityId;
	}
	private void RebuildHierarchy()
	{
		string selected = GetSelectedEntityId();
		_isUpdatingSelectionSilently = true;
		try
		{
			FlattenHierarchy();   // folders and parent nesting are rebuilt below
			foreach (TreeViewItem item in (from i in SceneRootNode.Items.OfType<TreeViewItem>()
				where i.Tag is string
				select i).ToList())
			{
				SceneRootNode.Items.Remove(item);
			}
			for (int num = 0; num < _objects.Count; num++)
			{
				SceneRootNode.Items.Insert(num, new TreeViewItem
				{
					Header = _objects[num].Name,
					Tag = _objects[num].Id,
					Foreground = Brush.Parse("#888899")
				});
			}
			foreach (EditorProject.LightData light in _lights)
			{
				SceneRootNode.Items.Add(new TreeViewItem
				{
					Header = light.Name,
					Tag = light.Id,
					Foreground = Brush.Parse("#C8B070")
				});
			}
			foreach (EditorProject.VfxData vfx in _vfx)
			{
				SceneRootNode.Items.Add(new TreeViewItem
				{
					Header = vfx.Name,
					Tag = vfx.Id,
					Foreground = Brush.Parse(IsWorldKind(vfx.Kind) ? "#8FD0A0" : "#D08AE8")
				});
			}
			foreach (EditorProject.CameraData extraCamera in _extraCameras)
			{
				SceneRootNode.Items.Add(new TreeViewItem
				{
					Header = extraCamera.Name + ((extraCamera.Id == _activeCamera) ? "  (active)" : ""),
					Tag = extraCamera.Id,
					Foreground = Brush.Parse("#8FB0D0")
				});
			}
			CameraNode.Header = BuiltinName("CameraNode") + ((_activeCamera == "CameraNode") ? "  (active)" : "");
			LightNode.Header = BuiltinName("LightNode");
			SkyNode.Header = BuiltinName("SkyNode");
			RainNode.Header = BuiltinName("RainNode");
			SnowNode.Header = BuiltinName("SnowNode");
			LightningNode.Header = BuiltinName("LightningNode");
			FogNode.Header = BuiltinName("FogNode");
			WindNode.Header = BuiltinName("WindNode");
			MoonNode.Header = BuiltinName("MoonNode");
			GravityNode.Header = BuiltinName("GravityNode");
			TornadoNode.Header = BuiltinName("TornadoNode");
			StormNode.Header = BuiltinName("StormNode");
			TimeNode.Header = BuiltinName("TimeNode");
			TxtCameraTitle.Text = BuiltinName("CameraNode");
			TxtLightTitle.Text = BuiltinName("LightNode");
			TxtSkyTitle.Text = BuiltinName("SkyNode");
			ApplyHierarchyStructure();
			TreeViewItem treeViewItem = FindRow(selected);
			if (treeViewItem != null)
			{
				treeViewItem.IsSelected = true;
			}
		}
		finally
		{
			_isUpdatingSelectionSilently = false;
		}
		RebuildSceneRoots();
		DecorateHierarchyRows();
		ApplyEntityVisibility();
		RefreshTimelineLayers();
		RebuildScriptTargets();
		RebuildScriptAttachUi();
	}
	private void RebuildScriptTargets(bool storeText = true)
	{
		// Separated scripts (Unity-style): no per-object combo beside the viewport. Just keep
		// the selection valid and refresh the docked pane.
		// Legacy _scripts / _scriptTarget are kept only so old status messages still resolve.
		if (storeText)
		{
			StoreScriptAssetText();
		}
		if (!string.IsNullOrWhiteSpace(_scriptTarget) && _scriptAssets.ContainsKey(_scriptTarget) && !_scriptAssets.ContainsKey(_scriptAssetSel))
			_scriptAssetSel = _scriptTarget;
		if (string.IsNullOrWhiteSpace(_scriptAssetSel) || !_scriptAssets.ContainsKey(_scriptAssetSel))
			_scriptAssetSel = _scriptAssets.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).FirstOrDefault() ?? "";
		if (!string.IsNullOrWhiteSpace(_scriptAssetSel))
			_scriptTarget = _scriptAssetSel;
		RebuildDockedScriptEditor();
	}
	private void SaveActive()
	{
		SceneObject active = Active;
		if (active != null)
		{
			active.Geometry = CurrentGeometry();
			active.Mesh = _currentCubeMesh;
			active.IsSculpted = _isSculpted;
			active.MaterialGraph = ShaderGraph.FromJson(_materialGraph.ToJson());
			active.MaterialGlsl = _materialGlsl;
		}
	}
	private void LoadActive(string? id)
	{
		_materialWindow?.Close();
		if (_rigMode == RigMode.WeightPaint)
		{
			_rigMode = RigMode.Object;
			LeaveWeightPaint();
		}
		_activeId = FindObject(id)?.Id;
		SceneObject active = Active;
		if (active == null)
		{
			return;
		}
		_loadingProject = true;
		try
		{
			EditorProject.GeometrySettings geometry = active.Geometry;
			geometry.MigrateLegacy();
			_modifiers = geometry.Modifiers.Select((ModifierData m) => m.Clone()).ToList();
			RebuildModifierUi();
			SliderSubdivision.Value = geometry.Subdivision;
			_meshViewModel.SubdivisionLevel = geometry.Subdivision;
			SliderSmooth.Value = geometry.SmoothPasses;
			ComboBox comboBooleanOp = ComboBooleanOp;
			comboBooleanOp.SelectedIndex = Enum.Parse<BooleanOp>(geometry.BooleanOp) switch
			{
				BooleanOp.Union => 1, 
				BooleanOp.Difference => 2, 
				BooleanOp.Intersection => 3, 
				_ => 0, 
			};
			SliderCutterRadius.Value = geometry.CutterRadius;
			SliderCutterX.Value = geometry.CutterCenter[0];
			SliderCutterY.Value = geometry.CutterCenter[1];
			SliderCutterZ.Value = geometry.CutterCenter[2];
			ChkRemesh.IsChecked = geometry.Remesh;
			SliderRemeshEdge.Value = geometry.RemeshEdge;
		}
		finally
		{
			_loadingProject = false;
		}
		_defaultCubeMesh = active.BaseMesh;
		_currentCubeMesh = active.Mesh;
		_isSculpted = active.IsSculpted;
		_meshViewModel.VertexCount = active.Mesh.VertCount;
		_meshViewModel.FaceCount = active.Mesh.FaceCount;
		if (TxtVertexCount != null)
		{
			TxtVertexCount.Text = active.Mesh.VertCount.ToString();
		}
		if (TxtFaceCount != null)
		{
			TxtFaceCount.Text = active.Mesh.FaceCount.ToString();
		}
		double d = UiBridgeModelingViewModel.BridgeModel_Volume(active.Mesh.Verts, active.Mesh.VertCount, active.Mesh.Faces, active.Mesh.FaceCount);
		if (TxtMeshVolume != null)
		{
			TxtMeshVolume.Text = (double.IsNaN(d) ? "n/a" : d.ToString("F3"));
		}
		ShaderGraph shaderGraph = ShaderGraph.FromJson(active.MaterialGraph.ToJson());
		_materialGraph.Nodes = shaderGraph.Nodes;
		_materialGraph.Links = shaderGraph.Links;
		_materialGraph.NextId = shaderGraph.NextId;
		_materialGlsl = active.MaterialGlsl;
		RebuildMaterialPanel();
		if (TxtMaterialStatus != null)
		{
			TxtMaterialStatus.Text = ((_materialGlsl.Length > 0) ? "Shader graph material applied" : "Plain colour");
		}
		if (TxtMeshName != null)
		{
			TxtMeshName.Text = active.Name;
		}
		if (TxtMeshKind != null)
		{
			TxtMeshKind.Text = Primitives.Title(active.Primitive) + " mesh object";
		}
		_uvWindow?.Refresh();
		if (active.Rig == null && _rigMode != RigMode.Object)
		{
			_rigMode = RigMode.Object;
		}
		RebuildRigUi();
		RebuildPhysicsUi();
		RebuildParticlesUi();
		RebuildShapeKeysUi();
		RebuildScriptAttachUi();
	}
	private void ActivateObject(string id)
	{
		if (!(id == _activeId))
		{
			SaveActive();
			LoadActive(id);
		}
	}
	private string NewObjectId()
	{
		int n = 1;
		while (_objects.Any((SceneObject o) => o.Id == $"Mesh{n}"))
		{
			n++;
		}
		return $"Mesh{n}";
	}
	public Task AddObject(string primitive)
	{
		return DiscreteEdit(delegate
		{
			if (!Primitives.Kinds.Contains(primitive))
			{
				return (string?)null;
			}
			SaveActive();
			SceneObject sceneObject = new SceneObject
			{
				Id = NewObjectId(),
				Primitive = primitive,
				Mesh = Primitives.Make(primitive),
				Name = SceneObject.UniqueName(Primitives.Title(primitive), _objects.Select((SceneObject x) => x.Name))
			};
			float num = 1.6f * (float)_objects.Count;
			_objects.Add(sceneObject);
			ThreeDEditorWindow threeDEditorWindow = this;
			float[] obj = new float[9] { 0f, 0.5f, 0f, 0f, 0f, 0f, 1f, 1f, 1f };
			obj[0] = num;
			threeDEditorWindow.SendObjectToEngine(sceneObject, obj);
			RebuildHierarchy();
			UpdateTreeViewSelection(sceneObject.Id);
			if (_isEngineLinked)
			{
				_controller.SendMessage(JsonSerializer.Serialize(new
				{
					type = "ipc_select_entity",
					entity_id = sceneObject.Id
				}));
			}
			AppendLog("[EDITOR] Added " + sceneObject.Name);
			return "Add " + sceneObject.Name;
		});
	}
	public Task DuplicateSelected()
	{
		return DiscreteEdit(delegate
		{
			if (FindVfx(GetSelectedEntityId()) is { } vfxSrc)
			{
				return DuplicateVfx(vfxSrc);
			}
			SceneObject sceneObject = FindObject(GetSelectedEntityId());
			if (sceneObject == null)
			{
				return (string?)null;
			}
			SaveActive();
			SceneObject sceneObject2 = sceneObject.Clone(NewObjectId(), SceneObject.UniqueName(sceneObject.Name, _objects.Select((SceneObject x) => x.Name)));
			HzVec3 position = _transformViewModel.Position;
			HzVec3 rotation = _transformViewModel.Rotation;
			HzVec3 scale = _transformViewModel.Scale;
			_objects.Insert(_objects.IndexOf(sceneObject) + 1, sceneObject2);
			SendObjectToEngine(sceneObject2, new float[9]
			{
				position.X + 1.2f,
				position.Y,
				position.Z,
				rotation.X,
				rotation.Y,
				rotation.Z,
				scale.X,
				scale.Y,
				scale.Z
			});
			if (_scriptAttach.TryGetValue(sceneObject.Id, out List<string> attached))
			{
				_scriptAttach[sceneObject2.Id] = new List<string>(attached);   // duplicate runs the same scripts
			}
			if (_anim.Actions.TryGetValue(sceneObject.Id, out List<FCurve> value2))
			{
				_anim.Actions[sceneObject2.Id] = value2.Select((FCurve cv) => cv.Clone()).ToList();
			}
			RebuildHierarchy();
			UpdateTreeViewSelection(sceneObject2.Id);
			if (_isEngineLinked)
			{
				_controller.SendMessage(JsonSerializer.Serialize(new
				{
					type = "ipc_select_entity",
					entity_id = sceneObject2.Id
				}));
			}
			AppendLog("[EDITOR] Duplicated " + sceneObject.Name + " as " + sceneObject2.Name);
			return "Duplicate " + sceneObject.Name;
		});
	}
	public Task DeleteSelected()
	{
		return DiscreteEdit(delegate
		{
			// every selected row, not just the active one
			var ids = SelectedEntityIds();
			string active = GetSelectedEntityId();
			if (ids.Count == 0 && !string.IsNullOrEmpty(active)) ids.Add(active);
			string? last = null;
			int n = 0;
			foreach (var id in ids)
			{
				var r = DeleteEntity(id);
				if (r != null) { last = r; n++; }
			}
			return n > 1 ? $"Delete {n} objects" : last;
		});
	}
	private string? DeleteEntity(string selectedEntityId)
	{
		{
			if (FindVfx(selectedEntityId) is { } vfxData)
			{
				string vfxName = vfxData.Name;
				DeleteVfx(selectedEntityId);
				AppendLog("[EDITOR] Deleted " + vfxName);
				return "Delete " + vfxName;
			}
			EditorProject.LightData lightData = FindLight(selectedEntityId);
			if (lightData != null)
			{
				string name = lightData.Name;
				DeleteLightOrCamera(selectedEntityId);
				AppendLog("[EDITOR] Deleted " + name);
				return "Delete " + name;
			}
			if (IsBuiltinNodeId(selectedEntityId))
			{
				return DeleteBuiltin(selectedEntityId);
			}
			if (IsCameraId(selectedEntityId))
			{
				string text = CameraName(selectedEntityId);
				DeleteLightOrCamera(selectedEntityId);
				AppendLog("[EDITOR] Deleted " + text);
				return "Delete " + text;
			}
			SceneObject sceneObject = FindObject(selectedEntityId);
			if (sceneObject == null)
			{
				return (string?)null;
			}
			if (sceneObject.Id == _activeId)
			{
				_activeId = null;
				_materialWindow?.Close();
			}
			_objects.Remove(sceneObject);
			_anim.Actions.Remove(sceneObject.Id);
			_scriptAttach.Remove(sceneObject.Id);
			if (_isEngineLinked)
			{
				_controller.SendMessage(JsonSerializer.Serialize(new
				{
					type = "ipc_remove_entity",
					data = new
					{
						entity_id = sceneObject.Id
					}
				}));
			}
			RebuildHierarchy();
			UpdateTreeViewSelection(null);
			AppendLog("[EDITOR] Deleted " + sceneObject.Name);
			return "Delete " + sceneObject.Name;
		}
	}
	private void SendObjectToEngine(SceneObject o, float[]? transform = null)
	{
		if (!_isEngineLinked)
		{
			if (transform != null)
			{
				_pendingTransforms[o.Id] = transform;
			}
			return;
		}
		if (!o.IsSculpted && SceneObject.IsIdentity(o.Geometry))
		{
			SendPolyToEngine(o.Id, o.ShapedCage);
		}
		else
		{
			SendMeshToEngine(o.Id, o.Mesh);
		}
		_controller.SendMessage(JsonSerializer.Serialize(new
		{
			type = "ipc_set_entity_color",
			data = new
			{
				entity_id = o.Id,
				color = o.Color
			}
		}));
		_controller.SendMessage(JsonSerializer.Serialize(new
		{
			type = "ipc_set_material",
			data = new
			{
				entity_id = o.Id,
				glsl = o.MaterialGlsl
			}
		}));
		SendTexturesToEngine(o.Id, o.MaterialGraph, o.MaterialGlsl.Length > 0);
		if (transform == null)
		{
			transform = _pendingTransforms.GetValueOrDefault(o.Id);
		}
		_pendingTransforms.Remove(o.Id);
		if (transform != null && transform.Length == 9)
		{
			float[] array = transform;
			_controller.SendMessage(JsonSerializer.Serialize(new
			{
				type = "ipc_set_transform",
				data = new { },
				entity_id = o.Id,
				px = array[0],
				py = array[1],
				pz = array[2],
				rx = array[3],
				ry = array[4],
				rz = array[5],
				sx = array[6],
				sy = array[7],
				sz = array[8]
			}));
		}
	}
	private void ToggleEditModeKey()
	{
		if (_editMode)
		{
			SetEditMode(on: false);
			UpdateEditUi();
			return;
		}
		if (FindObject(GetSelectedEntityId()) == null)
		{
			AppendLog("[EDITOR] Tab: select a mesh object first");
			return;
		}
		if (!_isEngineLinked)
		{
			AppendLog("[EDITOR] Tab: Edit Mode needs the engine to be running");
			return;
		}
		SetEditMode(on: true);
		if (!_editMode)
		{
			AppendLog("[EDITOR] Tab: couldn't enter Edit Mode");
		}
		UpdateEditUi();
	}
	public void SetEditMode(bool on)
	{
		if (on == _editMode)
		{
			return;
		}
		if (on)
		{
			if (_isPlaying)
			{
				return;
			}
			SceneObject sceneObject = FindObject(GetSelectedEntityId());
			if (sceneObject == null)
			{
				return;
			}
			if (!_isEngineLinked)
			{
				AppendLog("[EDITOR] Edit Mode needs the engine to be running");
				return;
			}
			ToggleSwitch chkSculpt = ChkSculpt;
			if (chkSculpt != null && chkSculpt.IsChecked == true)
			{
				ChkSculpt.IsChecked = false;
			}
			ActivateObject(sceneObject.Id);
			SaveActive();
			_editBakeSculpt = sceneObject.IsSculpted;
			if (!sceneObject.IsSculpted)
			{
				SendPolyToEngine(sceneObject.Id, sceneObject.BaseCage);
			}
			_controller.SendMessage(JsonSerializer.Serialize(new
			{
				type = "ipc_edit_mode",
				data = new
				{
					on = true,
					entity_id = sceneObject.Id
				}
			}));
			_editMode = true;
			_editObjectId = sceneObject.Id;
			if (sceneObject.Rig != null)
			{
				SendRig(sceneObject);
			}
			AppendLog("[EDITOR] Edit Mode: " + sceneObject.Name + "  (1/2/3 vertex/edge/face, G/R/S, E extrude, I inset, Ctrl+B bevel, Ctrl+R loop cut, X delete, Tab to leave)");
		}
		else
		{
			_controller.SendMessage(JsonSerializer.Serialize(new
			{
				type = "ipc_edit_mode",
				data = new
				{
					on = false
				}
			}));
			_editMode = false;
			Avalonia.Threading.Dispatcher.UIThread.Post(delegate
			{
				SceneObject active = Active;
				if (active != null && active.Rig != null)
				{
					SendRig(active);
				}
				if (_shapeEdit.HasValue)
				{
					FinishShapeEdit();
				}
				else
				{
					SceneObject active2 = Active;
					if (active2 != null && active2.ShapeKeys.Count > 0)
					{
						_shapeSig.Remove(active2.Id);
						RefreshShapeDisplay(active2);
					}
				}
			}, DispatcherPriority.Background);
			_editModal = false;
			AppendLog("[EDITOR] Object Mode");
		}
		UpdateEditUi();
	}
	private void OnMeshEdited(JsonElement root)
	{
		string id = root.GetProperty("entity_id").GetString();
		SceneObject sceneObject = FindObject(id);
		if (sceneObject == null)
		{
			return;
		}
		JsonElement value;
		string text = (root.TryGetProperty("label", out value) ? (value.GetString() ?? "Edit") : "Edit");
		JsonElement value2;
		PolyData polyData = new PolyData
		{
			Verts = (from el in root.GetProperty("verts").EnumerateArray()
				select el.GetSingle() * 2f).ToArray(),
			FaceSizes = (from el in root.GetProperty("face_sizes").EnumerateArray()
				select el.GetInt32()).ToArray(),
			Indices = (from el in root.GetProperty("indices").EnumerateArray()
				select el.GetInt32()).ToArray(),
			Selection = (root.TryGetProperty("selection", out value2) ? (from el in value2.EnumerateArray()
				select (byte)el.GetInt32()).ToArray() : null)
		};
		try
		{
			polyData.Validate();
		}
		catch (FormatException ex)
		{
			AppendLog("[EDITOR] Ignored an invalid edited mesh: " + ex.Message);
			return;
		}
		PolyData polyData2 = polyData;
		if (polyData2.UVs == null)
		{
			polyData2.UVs = UVTools.CarryUVs(sceneObject.BasePoly ?? (sceneObject.IsSculpted ? null : sceneObject.BaseCage), polyData);
		}
		bool flag = sceneObject.Id == _activeId;
		bool flag2 = !polyData.SameGeometry(sceneObject.BasePoly ?? (sceneObject.IsSculpted ? null : sceneObject.BaseCage));
		sceneObject.BasePoly = polyData;
		if (_editBakeSculpt && sceneObject.Id == _editObjectId)
		{
			_editBakeSculpt = false;
			sceneObject.IsSculpted = false;
			if (flag)
			{
				_isSculpted = false;
				ResetGeometryControls();
			}
			sceneObject.Geometry = new EditorProject.GeometrySettings();
			AppendLog("[EDITOR] " + sceneObject.Name + ": sculpted shape is now the base mesh for editing");
		}
		if (flag)
		{
			_defaultCubeMesh = polyData.ToMesh();
			if (SceneObject.IsIdentity(CurrentGeometry()))
			{
				_currentCubeMesh = _defaultCubeMesh;
				_isSculpted = false;
				_meshViewModel.VertexCount = _currentCubeMesh.VertCount;
				_meshViewModel.FaceCount = _currentCubeMesh.FaceCount;
				if (TxtVertexCount != null)
				{
					TxtVertexCount.Text = polyData.VertCount.ToString();
				}
				if (TxtFaceCount != null)
				{
					TxtFaceCount.Text = polyData.FaceCount.ToString();
				}
			}
			SaveActive();
		}
		else
		{
			sceneObject.Mesh = polyData.ToMesh();
			sceneObject.IsSculpted = false;
		}
		if (text == "Exit Edit Mode")
		{
			_editObjectId = null;
			if (flag && !SceneObject.IsIdentity(CurrentGeometry()))
			{
				RebuildCubeMesh();
			}
		}
		else if (!(text == "Enter Edit Mode") && (flag2 || !(text != "Select")))
		{
			RecordDiscrete(text);
		}
	}
	private void ResetGeometryControls()
	{
		_loadingProject = true;
		try
		{
			SliderSubdivision.Value = 0.0;
			_meshViewModel.SubdivisionLevel = 0;
			SliderSmooth.Value = 0.0;
			ComboBooleanOp.SelectedIndex = 0;
			ChkRemesh.IsChecked = false;
			_modifiers.Clear();
			RebuildModifierUi();
		}
		finally
		{
			_loadingProject = false;
		}
	}
	private Task RecordDiscrete(string label)
	{
		return DiscreteEdit(() => label);
	}
	private void OnEditorShortcut(JsonElement root)
	{
		string text = root.GetProperty("key").GetString() ?? "";
		JsonElement value;
		bool flag = root.TryGetProperty("ctrl", out value) && value.GetBoolean();
		if (text == "P" && flag)
		{
			TogglePlayStop();
		}
		else
		{
			if (_isPlaying)
			{
				return;
			}
			if (text == "Space" && !flag)
			{
				TogglePlayback();
				return;
			}
			JsonElement value2;
			bool flag2 = root.TryGetProperty("shift", out value2) && value2.GetBoolean();
			string text2 = text;
			if (text2 == null)
			{
				return;
			}
			JsonElement value3;
			switch (text2.Length)
			{
			case 3:
				switch (text2[0])
				{
				case 'T':
					if (text2 == "Tab")
					{
						ToggleEditModeKey();
					}
					break;
				case 'F':
					if (text2 == "F12")
					{
						OpenRenderWindow(startNow: true);
					}
					break;
				}
				break;
			case 1:
				switch (text2[0])
				{
				default:
					return;
				case 'I':
					break;
				case 'Z':
					goto IL_0209;
				case 'Y':
					if (flag)
					{
						Redo();
					}
					return;
				case 'S':
					if (flag)
					{
						BtnSaveProject_Click(null, new RoutedEventArgs());
					}
					return;
				case 'O':
					if (flag)
					{
						BtnOpenProject_Click(null, new RoutedEventArgs());
					}
					return;
				case 'D':
					if (flag && !_editMode)
					{
						DuplicateSelected();
					}
					return;
				case 'X':
					goto IL_025d;
				}
				goto IL_01e4;
			case 5:
				switch (text2[0])
				{
				default:
					return;
				case 'S':
					if (!(text2 == "Space"))
					{
						return;
					}
					break;
				case 'R':
					if (!(text2 == "Right"))
					{
						return;
					}
					break;
				}
				goto IL_01e4;
			case 4:
				switch (text2[0])
				{
				default:
					return;
				case 'L':
					if (!(text2 == "Left"))
					{
						return;
					}
					break;
				case 'D':
					if (!(text2 == "Down"))
					{
						return;
					}
					break;
				}
				goto IL_01e4;
			case 2:
				if (!(text2 == "Up"))
				{
					break;
				}
				goto IL_01e4;
			case 6:
				{
					if (!(text2 == "Delete"))
					{
						break;
					}
					goto IL_025d;
				}
				IL_025d:
				if (!_editMode && !flag)
				{
					DeleteSelected();
				}
				break;
				IL_01e4:
				HandleAnimationKey(text, flag2, flag, root.TryGetProperty("alt", out value3) && value3.GetBoolean());
				break;
				IL_0209:
				if (flag)
				{
					if (!flag2)
					{
						Undo();
					}
					else
					{
						Redo();
					}
				}
				break;
			}
		}
	}
	private void OnEditState(JsonElement root)
	{
		bool boolean = root.GetProperty("on").GetBoolean();
		if (!boolean && _editMode)
		{
			_editMode = false;
			_editModal = false;
			UpdateEditUi();
		}
		JsonElement value;
		string text = (root.TryGetProperty("modal", out value) ? (value.GetString() ?? "") : "");
		_editModal = text.Length > 0;
		if (!boolean)
		{
			if (TxtEditStatus != null)
			{
				TxtEditStatus.Text = "";
			}
			return;
		}
		int @int = root.GetProperty("mode").GetInt32();
		_syncingEditUi = true;
		try
		{
			if (BtnSelVert != null)
			{
				BtnSelVert.IsChecked = @int == 0;
			}
			if (BtnSelEdge != null)
			{
				BtnSelEdge.IsChecked = @int == 1;
			}
			if (BtnSelFace != null)
			{
				BtnSelFace.IsChecked = @int == 2;
			}
		}
		finally
		{
			_syncingEditUi = false;
		}
		string text2 = $"Verts {root.GetProperty("sel_verts").GetInt32()}/{root.GetProperty("verts").GetInt32()} · Edges {root.GetProperty("sel_edges").GetInt32()}/{root.GetProperty("edges").GetInt32()} · Faces {root.GetProperty("sel_faces").GetInt32()}/{root.GetProperty("faces").GetInt32()}";
		JsonElement value2;
		string text3 = (root.TryGetProperty("numeric", out value2) ? (value2.GetString() ?? "") : "");
		string text4;
		switch (text)
		{
		case "transform":
		case "extrude_move":
			text4 = "X/Y/Z axis · type a value" + ((text3.Length > 0) ? (" [" + text3 + "]") : "") + " · Enter/click confirm · Esc/right-click cancel";
			break;
		case "inset":
		case "bevel":
			text4 = "move the mouse to size it" + ((text3.Length > 0) ? (" [" + text3 + "]") : "") + " · Enter/click confirm · Esc cancel";
			break;
		case "loopcut":
			text4 = "move the mouse to slide · Enter/click confirm · Esc keeps the cut centred";
			break;
		default:
			text4 = "";
			break;
		}
		string text5 = text4;
		if (TxtEditStatus != null)
		{
			TxtEditStatus.Text = ((text5.Length > 0) ? (text2 + "   —   " + text5) : text2);
		}
	}
	private void UpdateEditUi()
	{
		_syncingEditUi = true;
		try
		{
			if (BtnEditMode != null)
			{
				BtnEditMode.IsChecked = _editMode;
			}
			if (EditModeTools != null)
			{
				EditModeTools.IsVisible = _editMode;
			}
			if (TxtEditStatus != null && !_editMode)
			{
				TxtEditStatus.Text = "";
			}
		}
		finally
		{
			_syncingEditUi = false;
		}
		RefreshInteractionMode();
	}
	private void BtnEditMode_Changed(object? sender, RoutedEventArgs e)
	{
		if (!_syncingEditUi && BtnEditMode != null)
		{
			SetEditMode(BtnEditMode.IsChecked == true);
			UpdateEditUi();
		}
	}
	private void EditSelMode_Changed(object? sender, RoutedEventArgs e)
	{
		if (!_syncingEditUi && _editMode && sender is RadioButton { IsChecked: var isChecked } radioButton && isChecked.HasValue && isChecked == true && radioButton.Tag is string s)
		{
			_controller.SendMessage(JsonSerializer.Serialize(new
			{
				type = "ipc_edit_select_mode",
				data = new
				{
					mode = int.Parse(s)
				}
			}));
		}
	}
	private void EditMenu_Click(object? sender, RoutedEventArgs e)
	{
		if (_editMode && sender is MenuItem { Tag: string tag })
		{
			string[] array = tag.Split(':');
			float a = ((array.Length > 1) ? float.Parse(array[1], CultureInfo.InvariantCulture) : 0f);
			if (array[0] == "duplicate_move")
			{
				_controller.SendMessage(JsonSerializer.Serialize(new
				{
					type = "ipc_edit_key",
					data = new
					{
						key = "D",
						shift = true,
						ctrl = false,
						alt = false
					}
				}));
				return;
			}
			_controller.SendMessage(JsonSerializer.Serialize(new
			{
				type = "ipc_edit_op",
				data = new
				{
					op = array[0],
					a = a
				}
			}));
			EngineViewport?.Focus();
		}
	}
	private void BtnAddObject_Click(object? sender, RoutedEventArgs e)
	{
		if (sender is MenuItem { Tag: string tag })
		{
			if (tag.StartsWith("light:"))
			{
				AddLight(tag.Substring(6));
			}
			else if (tag == "camera")
			{
				AddCamera();
			}
			else if (tag == "sky")
			{
				AddSky();
			}
			else if (tag == "directional")
			{
				AddDirectionalLight();
			}
			else if (tag.StartsWith("weather:"))
			{
				AddWeather(tag.Substring(8));
			}
			else if (tag.StartsWith("world:"))
			{
				AddWorld(tag.Substring(6));
			}
			else if (tag.StartsWith("vfx:"))
			{
				AddVfx(tag.Substring(4));
			}
			else if (tag == "scene")
			{
				_ = AddScene();
			}
			else
			{
				AddObject(tag);
			}
		}
	}
	private void BtnDuplicateObject_Click(object? sender, RoutedEventArgs e)
	{
		DuplicateSelected();
	}
	private void BtnDeleteObject_Click(object? sender, RoutedEventArgs e)
	{
		DeleteSelected();
	}
	private void TransformViewModel_TransformChanged(object? sender, EventArgs e)
	{
		if (_isEngineLinked && !_isSyncingFromEngine)
		{
			MarkChanged("Transform");
			string selectedEntityId = GetSelectedEntityId();
			if (!string.IsNullOrEmpty(selectedEntityId))
			{
				HzVec3 position = _transformViewModel.Position;
				HzVec3 rotation = _transformViewModel.Rotation;
				HzVec3 scale = _transformViewModel.Scale;
				string json = $"{{\"type\": \"ipc_set_transform\", \"entity_id\": \"{selectedEntityId}\", \"px\": {position.X.ToString(CultureInfo.InvariantCulture)}, \"py\": {position.Y.ToString(CultureInfo.InvariantCulture)}, \"pz\": {position.Z.ToString(CultureInfo.InvariantCulture)}, \"rx\": {rotation.X.ToString(CultureInfo.InvariantCulture)}, \"ry\": {rotation.Y.ToString(CultureInfo.InvariantCulture)}, \"rz\": {rotation.Z.ToString(CultureInfo.InvariantCulture)}, \"sx\": {scale.X.ToString(CultureInfo.InvariantCulture)}, \"sy\": {scale.Y.ToString(CultureInfo.InvariantCulture)}, \"sz\": {scale.Z.ToString(CultureInfo.InvariantCulture)}}}";
				_controller.SendMessage(json);
			}
		}
	}

	private TextBlock? TxtSubdivisionLevel => this.FindControl<TextBlock>("TxtSubdivisionLevel");
	private TextBlock? TxtSmoothPasses => this.FindControl<TextBlock>("TxtSmoothPasses");
	private TextBlock? TxtCutterRadius => this.FindControl<TextBlock>("TxtCutterRadius");
	private TextBlock? TxtCutterX => this.FindControl<TextBlock>("TxtCutterX");
	private TextBlock? TxtCutterY => this.FindControl<TextBlock>("TxtCutterY");
	private TextBlock? TxtCutterZ => this.FindControl<TextBlock>("TxtCutterZ");
	private TextBlock? TxtRemeshEdge => this.FindControl<TextBlock>("TxtRemeshEdge");
	private TextBlock? TxtFovVal => this.FindControl<TextBlock>("TxtFovVal");
	private TextBlock? TxtLightIntensity => this.FindControl<TextBlock>("TxtLightIntensity");

	private void SliderSubdivision_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
	{
		_meshViewModel.SubdivisionLevel = (int)e.NewValue;
		if (TxtSubdivisionLevel != null)
		{
			TxtSubdivisionLevel.Text = ((int)e.NewValue).ToString();
		}
		RebuildCubeMesh();
	}
	private void SliderSmooth_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
	{
		_smoothPasses = (int)e.NewValue;
		if (TxtSmoothPasses != null)
		{
			TxtSmoothPasses.Text = _smoothPasses.ToString();
		}
		RebuildCubeMesh();
	}
	private void ComboBooleanOp_SelectionChanged(object? sender, SelectionChangedEventArgs e)
	{
		_booleanOp = (ComboBooleanOp?.SelectedIndex ?? 0) switch
		{
			1 => BooleanOp.Union, 
			2 => BooleanOp.Difference, 
			3 => BooleanOp.Intersection, 
			_ => BooleanOp.None, 
		};
		if (base.IsInitialized)
		{
			RebuildCubeMesh();
		}
	}
	private void SliderCutterRadius_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
	{
		_cutterRadius = (float)e.NewValue;
		if (TxtCutterRadius != null)
		{
			TxtCutterRadius.Text = _cutterRadius.ToString("F2");
		}
		if (base.IsInitialized && _booleanOp != BooleanOp.None)
		{
			RebuildCubeMesh();
		}
	}
	private void SliderCutterPos_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
	{
		float num = (float)e.NewValue;
		if (sender == SliderCutterX)
		{
			_cutterX = num;
			if (TxtCutterX != null)
			{
				TxtCutterX.Text = num.ToString("F2");
			}
		}
		else if (sender == SliderCutterY)
		{
			_cutterY = num;
			if (TxtCutterY != null)
			{
				TxtCutterY.Text = num.ToString("F2");
			}
		}
		else if (sender == SliderCutterZ)
		{
			_cutterZ = num;
			if (TxtCutterZ != null)
			{
				TxtCutterZ.Text = num.ToString("F2");
			}
		}
		if (base.IsInitialized && _booleanOp != BooleanOp.None)
		{
			RebuildCubeMesh();
		}
	}
	private void ChkRemesh_Changed(object? sender, RoutedEventArgs e)
	{
		_remesh = (ChkRemesh?.IsChecked == true);
		if (base.IsInitialized)
		{
			RebuildCubeMesh();
		}
	}
	private void SliderRemeshEdge_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
	{
		_remeshEdge = (float)e.NewValue;
		if (TxtRemeshEdge != null)
		{
			TxtRemeshEdge.Text = _remeshEdge.ToString("F2");
		}
		if (base.IsInitialized && _remesh)
		{
			RebuildCubeMesh();
		}
	}
	private async void RebuildCubeMesh()
	{
		if (_loadingProject || Active == null)
		{
			return;
		}
		MarkChanged("Geometry");
		if (_rebuildRunning)
		{
			_rebuildPending = true;
			return;
		}
		_rebuildRunning = true;
		try
		{
			do
			{
				_rebuildPending = false;
				int level = _meshViewModel.SubdivisionLevel;
				_ = _smoothPasses;
				_ = _booleanOp;
				_ = _cutterRadius;
				_ = _cutterX;
				_ = _cutterY;
				_ = _cutterZ;
				if (_remesh)
				{
					_ = _remeshEdge;
				}
				PolyData cage = Active.ShapedCage.Clone();
				List<ModifierData> mods = _modifiers.Select((ModifierData m) => m.Clone()).ToList();
				string target = _activeId;
				var (mesh, errors, volume) = await Task.Run(delegate
				{
					ModifierResult modifierResult = ModifierStack.Evaluate(cage, mods);
					EditableMesh editableMesh = modifierResult.Poly.ToMesh();
					return (m: editableMesh, Errors: modifierResult.Errors, UiBridgeModelingViewModel.BridgeModel_Volume(editableMesh.Verts, editableMesh.VertCount, editableMesh.Faces, editableMesh.FaceCount));
				});
				if (_rebuildPending)
				{
					continue;
				}
				int boolStatus = 0;
				ShowModifierErrors(errors);
				if (target != _activeId)
				{
					SceneObject sceneObject = FindObject(target);
					if (sceneObject != null)
					{
						sceneObject.Mesh = mesh;
						sceneObject.IsSculpted = false;
						SendMeshToEngine(sceneObject.Id, mesh);
					}
				}
				else
				{
					ApplyRebuiltMesh(mesh, boolStatus, volume, level);
				}
			}
			while (_rebuildPending);
		}
		catch (Exception ex)
		{
			AppendLog("[EDITOR] Mesh rebuild failed: " + ex.Message);
		}
		finally
		{
			_rebuildRunning = false;
		}
	}
	private void ApplyRebuiltMesh(EditableMesh mesh, int boolStatus, double volume, int level)
	{
		if (_isSculpted)
		{
			AppendLog("[EDITOR] Geometry settings changed: rebuilt DEFAULT_CUBE, discarding sculpted detail");
			_isSculpted = false;
		}
		switch (boolStatus)
		{
		case -1000:
			AppendLog("[EDITOR] Geometry settings skipped: the mesh has flipped faces or edges shared by more than two faces. In Edit Mode use Mesh > Normals > Recalculate Outside (Shift+N) or Merge by Distance.");
			break;
		default:
			AppendLog($"[EDITOR] Boolean {_booleanOp} rejected by Manifold (status {boolStatus}); showing the mesh without it");
			break;
		case 0:
			break;
		}
		if (TxtMeshVolume != null)
		{
			TxtMeshVolume.Text = (double.IsNaN(volume) ? "n/a" : volume.ToString("F3"));
		}
		_currentCubeMesh = mesh;
		_meshViewModel.VertexCount = mesh.VertCount;
		_meshViewModel.FaceCount = mesh.FaceCount;
		if (TxtVertexCount != null)
		{
			TxtVertexCount.Text = mesh.VertCount.ToString();
		}
		if (TxtFaceCount != null)
		{
			TxtFaceCount.Text = mesh.FaceCount.ToString();
		}
		string value = ((_modifiers.Count((ModifierData m) => m.Enabled) == 0) ? "no modifiers" : string.Join(" > ", from m in _modifiers
			where m.Enabled
			select m.Name));
		AppendLog($"[EDITOR] {Active?.Name} evaluated ({value}) -> {mesh.VertCount} verts, {mesh.FaceCount} tris");
		SendCubeMeshToEngine();
	}
	private async Task<EditorProject> GatherProject()
	{
		StoreScriptAssetText();
		SaveActive();
		EditorProject p = new EditorProject
		{
			Objects = _objects.Select((SceneObject o) => new EditorProject.ObjectData
			{
				Id = o.Id,
				Name = o.Name,
				Primitive = o.Primitive,
				Color = (float[])o.Color.Clone(),
				Geometry = o.Geometry,
				SculptedMesh = (o.IsSculpted ? EditorProject.MeshData.From(o.Mesh) : null),
				Poly = ((o.BasePoly == null) ? null : EditorProject.PolyMeshData.From(o.BasePoly)),
				Rig = o.Rig?.Clone(),
				Physics = o.Physics.Clone(),
				Particles = (o.Particles.Enabled ? o.Particles.Clone() : null),
				ShapeKeys = ((o.ShapeKeys.Count > 0) ? o.ShapeKeys.Select((ShapeKeyData k) => k.Clone()).ToList() : null),
				MaterialGraph = o.MaterialGraph,
				MaterialApplied = (o.MaterialGlsl.Length > 0),
				ParentId = o.ParentId
			}).ToList(),
			Particles = new EditorProject.ParticleSettings
			{
				Enabled = ((ChkParticles?.IsChecked == true)),
				Playing = _particlesPlaying,
				Preset = (ComboParticlePreset?.SelectedIndex ?? 0),
				Rate = SliderParticleRate.Value,
				Speed = SliderParticleSpeed.Value,
				Spread = SliderParticleSpread.Value,
				Gravity = SliderParticleGravity.Value,
				Lifetime = SliderParticleLifetime.Value,
				Size = SliderParticleSize.Value,
				Height = SliderParticleHeight.Value,
				ColorStart = (TxtParticleColorStart?.Text ?? ""),
				ColorEnd = (TxtParticleColorEnd?.Text ?? ""),
				Additive = ((ComboParticleBlend?.SelectedIndex ?? 0) == 0),
				Collide = ((ChkParticleCollide?.IsChecked == true))
			},
			Scripts = new Dictionary<string, string>(),
			ScriptAssets = new Dictionary<string, string>(_scriptAssets),
			ScriptAttachments = _scriptAttach.ToDictionary((KeyValuePair<string, List<string>> kv) => kv.Key, (KeyValuePair<string, List<string>> kv) => new List<string>(kv.Value)),
			Animation = _anim.Clone(),
			Physics = _physScene.Clone(),
			Camera = _camera.Clone(),
			Lights = _lights.Select((EditorProject.LightData l) => l.Clone()).ToList(),
			Vfx = _vfx.Count > 0 ? _vfx.Select((EditorProject.VfxData v) => v.Clone()).ToList() : null,
			Cameras = _extraCameras.Select((EditorProject.CameraData x) => x.Clone()).ToList(),
			ActiveCamera = _activeCamera,
			BuiltinCameraDeleted = _builtinCameraDeleted,
			BuiltinLightDeleted = _builtinLightDeleted,
			BuiltinSkyDeleted = _builtinSkyDeleted,
			Scenes = CloneScenes(_activeScene),
			ActiveScene = _activeScene,
			HiddenInViewport = _hiddenView.Count > 0 ? _hiddenView.ToList() : null,
			HiddenInRender = _hiddenRender.Count > 0 ? _hiddenRender.ToList() : null,
			DisabledInScene = _disabledScene.Count > 0 ? _disabledScene.ToList() : null,
			BuiltinNames = _builtinNames.Count > 0 ? new Dictionary<string, string>(_builtinNames) : null,
			Ui = CaptureLayout(),
			Folders = _folders.Count > 0 ? _folders.Select(f => new EditorProject.FolderData { Id = f.Id, Name = f.Name, Parent = f.Parent, Expanded = f.Expanded }).ToList() : null,
			FolderOf = _folderOf.Count > 0 ? new Dictionary<string, string>(_folderOf) : null,
			Sky = _sky.Clone(),
			Weather = _weather.Clone(),
			Compositor = _compositor.Clone(),
			Drivers = ((_drivers.Count > 0) ? _drivers.Select((DriverData d) => d.Clone()).ToList() : null),
			GreasePencil = ((_gp.Layers.Count > 0) ? _gp.Clone() : null),
			Sequencer = ((_sequencer.Clips.Count > 0) ? _sequencer.Clone() : null),
			Tracking = ((_tracking.Frames.Count > 0) ? _tracking.Clone() : null),
			Settings = _projectSettings.Clone(),
			View = new EditorProject.ViewSettings
			{
				Fov = (float)(SliderFov?.Value ?? 45.0),
				LightIntensity = (float)(SliderLightIntensity?.Value ?? 1.0),
				LensMm = (float)(NumViewLens?.Value ?? 50m),
				ClipStart = (float)(NumClipStart?.Value ?? 0.01m),
				ClipEnd = (float)(NumClipEnd?.Value ?? 1000m),
				Shading = CurrentShading
			}
		};
		if (_isEngineLinked)
		{
			TaskCompletionSource<Dictionary<string, float[]>> request = _sceneRequest;
			if (request == null || request.Task.IsCompleted)
			{
				request = (_sceneRequest = new TaskCompletionSource<Dictionary<string, float[]>>(TaskCreationOptions.RunContinuationsAsynchronously));
				_controller.SendMessage("{\"type\": \"ipc_get_scene\"}");
			}
			if (await Task.WhenAny(request.Task, Task.Delay(3000)) == request.Task)
			{
				p.Transforms = request.Task.Result;
				p.View.Camera = _reportedCamera;
			}
			else
			{
				AppendLog("[PROJECT] Engine didn't report the scene in time - saving without object transforms");
			}
			if (_sceneRequest == request)
			{
				_sceneRequest = null;
			}
		}
		return p;
	}
	private async Task SaveProjectTo(string path, bool auto = false)
	{
		_ = 2;
		try
		{
			EditorProject p = await GatherProject();
			if (p.View.Shading == "rendered" && auto)
			{
				p.View.Shading = "shaded";   // an auto save never asks
			}
			else if (p.View.Shading == "rendered")
			{
				bool? flag = await RenderedModeWarning("save");
				if (!flag.HasValue)
				{
					SetProjectStatus("Save cancelled", ok: false);
					return;
				}
				if (flag == false)
				{
					p.View.Shading = "shaded";
				}
			}
			string tmp = path + ".tmp";
			await File.WriteAllTextAsync(tmp, p.ToJson());
			File.Move(tmp, path, overwrite: true);
			_projectPath = path;
			_autoSaveDirty = false;
			UpdateAssetRoot();
			RecentProjects.Add(path, "3D");
			base.Title = "HENGINE - " + System.IO.Path.GetFileNameWithoutExtension(path);
			SetProjectStatus($"{(auto ? "Auto saved" : "Saved")} {System.IO.Path.GetFileName(path)} ({p.Transforms.Count} objects{((p.SculptedMesh != null) ? ", sculpt" : "")})", ok: true);
		}
		catch (Exception ex)
		{
			SetProjectStatus("Save failed: " + ex.Message, ok: false);
		}
	}
	private async void BtnSaveProject_Click(object? sender, RoutedEventArgs e)
	{
		if (_projectPath != null)
		{
			await SaveProjectTo(_projectPath);
		}
		else
		{
			BtnSaveProjectAs_Click(sender, e);
		}
	}
	private async void BtnSaveProjectAs_Click(object? sender, RoutedEventArgs e)
	{
		string text = (await base.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
		{
			Title = "Save project",
			SuggestedFileName = "scene.hzproj",
			DefaultExtension = ".hzproj",
			FileTypeChoices = new FilePickerFileType[1] { ProjectFileType }
		}))?.TryGetLocalPath();
		if (text != null)
		{
			await SaveProjectTo(text);
		}
	}
	private async void BtnOpenProject_Click(object? sender, RoutedEventArgs e)
	{
		if (!await ConfirmUnsavedChanges("opening another project"))
		{
			return;
		}
		IReadOnlyList<IStorageFile> readOnlyList = await base.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
		{
			Title = "Open project",
			FileTypeFilter = new FilePickerFileType[1] { ProjectFileType }
		});
		if (readOnlyList.Count > 0)
		{
			string text = readOnlyList[0].TryGetLocalPath();
			if (text != null)
			{
				await OpenProject(text);
			}
		}
	}
	public async Task CreateNewProject(string path)
	{
		for (int i = 0; i < 100; i++)
		{
			if (_isEngineLinked)
			{
				break;
			}
			await Task.Delay(50);
		}
		_restoringShading = true;
		try
		{
			SetShading(EngineSettings.GetString("viewport.newProjectShading", "shaded"));
		}
		finally
		{
			_restoringShading = false;
		}
		// Unity style: every project gets an Assets folder next to its .hzproj (the ASSETS tab opens there)
		try
		{
			Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path)) ?? "", "Assets"));
		}
		catch (Exception ex)
		{
			AppendLog("[PROJECT] Can't create the Assets folder: " + ex.Message);
		}
		await SaveProjectTo(path);
		AppendLog("[PROJECT] Created " + path);
		await ResetHistory();
	}
	public async Task OpenProject(string path)
	{
		_projectLoading = true;
		try
		{
			await OpenProjectCore(path);
		}
		finally
		{
			_projectLoading = false;
			if (_isEngineLinked && _firstFrameSeen)
			{
				CompleteLoad();
			}
		}
	}
	private async Task OpenProjectCore(string path)
	{
		ReportLoad("Opening project...", System.IO.Path.GetFileName(path), 30.0);
		EditorProject p;
		try
		{
			p = EditorProject.FromJson(await File.ReadAllTextAsync(path));
		}
		catch (Exception ex)
		{
			SetProjectStatus("Can't open " + System.IO.Path.GetFileName(path) + ": " + ex.Message, ok: false);
			return;
		}
		_applyingHistory = true;
		try
		{
			await ApplyProject(p);
		}
		finally
		{
			_applyingHistory = false;
		}
		_projectPath = path;
		RecentProjects.Add(path, "3D");
		base.Title = "HENGINE - " + System.IO.Path.GetFileNameWithoutExtension(path);
		SetProjectStatus($"Opened {System.IO.Path.GetFileName(path)} (saved {p.SavedUtc.ToLocalTime():g})", ok: true);
		AppendLog("[PROJECT] Opened " + path);
		await ResetHistory();
		_autoSaveDirty = false;   // just loaded: nothing to save yet
		UpdateAssetRoot();
		RestoreLayout(p.Ui);   // window, side panel, bottom panel as they were when the project was saved
	}
	private async Task ApplyProject(EditorProject p)
	{
		if (_isPlaying)
		{
			_controller.SendMessage("{\"type\": \"ipc_stop\"}");
		}
		_materialWindow?.Close();
		_scenes = p.Scenes is { Count: > 0 } ? p.Scenes.Select(s => new EditorProject.SceneSlot { Name = s.Name, Data = s.Data }).ToList() : new List<EditorProject.SceneSlot> { new() { Name = "Current Scene" } };
		_activeScene = Math.Clamp(p.ActiveScene, 0, _scenes.Count - 1);
		while (_rebuildRunning || _rebuildPending)
		{
			await Task.Delay(20);
		}
		SaveActive();
		Dictionary<string, SceneObject> old = _objects.ToDictionary((SceneObject sceneObject2) => sceneObject2.Id);
		List<SceneObject> loaded = new List<SceneObject>();
		foreach (EditorProject.ObjectData @object in p.Objects)
		{
			SceneObject o = new SceneObject
			{
				Id = @object.Id,
				Name = (string.IsNullOrWhiteSpace(@object.Name) ? @object.Id : @object.Name),
				Primitive = @object.Primitive,
				Color = (float[])@object.Color.Clone(),
				Geometry = @object.Geometry,
				MaterialGraph = (@object.MaterialGraph ?? ShaderGraph.CreateDefault()),
				Rig = @object.Rig?.Clone(),
				Physics = (@object.Physics?.Clone() ?? new PhysicsSettings()),
				Particles = (@object.Particles?.Clone() ?? new ParticleSystemSettings()),
				ShapeKeys = (@object.ShapeKeys?.Select((ShapeKeyData k) => k.Clone()).ToList() ?? new List<ShapeKeyData>()),
				ParentId = @object.ParentId
			};
			ShaderCompileResult shaderCompileResult = ShaderGraphCompiler.Compile(o.MaterialGraph);
			o.MaterialGlsl = ((@object.MaterialApplied && shaderCompileResult.Ok) ? shaderCompileResult.Glsl : "");
			old.TryGetValue(o.Id, out var value);
			o.BasePoly = @object.Poly?.ToPoly();
			bool flag = value != null && value.Primitive == o.Primitive && ((value.BasePoly == null) ? (o.BasePoly == null) : value.BasePoly.SameGeometry(o.BasePoly));
			if (@object.SculptedMesh != null)
			{
				o.Mesh = @object.SculptedMesh.ToMesh();
				o.IsSculpted = true;
			}
			else if (value != null && !value.IsSculpted && flag && JsonSerializer.Serialize(value.Geometry) == JsonSerializer.Serialize(o.Geometry))
			{
				o.Mesh = value.Mesh;
			}
			else
			{
				SceneObject sceneObject = o;
				sceneObject.Mesh = await Task.Run(() => BuildObjectMesh(o));
			}
			loaded.Add(o);
		}
		if (_isEngineLinked)
		{
			foreach (string item in old.Keys.Where((string text) => !loaded.Any((SceneObject sceneObject2) => sceneObject2.Id == text)))
			{
				_controller.SendMessage(JsonSerializer.Serialize(new
				{
					type = "ipc_remove_entity",
					data = new
					{
						entity_id = item
					}
				}));
			}
			foreach (SceneObject item2 in loaded)
			{
				old.TryGetValue(item2.Id, out var value2);
				bool flag2 = item2.BasePoly?.Selection != null && (value2?.BasePoly?.Selection == null || !item2.BasePoly.Selection.AsSpan().SequenceEqual(value2.BasePoly.Selection));
				if (value2 == null || value2.Mesh != item2.Mesh || flag2)
				{
					if (!item2.IsSculpted && SceneObject.IsIdentity(item2.Geometry))
					{
						SendPolyToEngine(item2.Id, item2.ShapedCage);
					}
					else
					{
						SendMeshToEngine(item2.Id, item2.Mesh);
					}
				}
				if (value2 == null || !value2.Color.SequenceEqual(item2.Color))
				{
					_controller.SendMessage(JsonSerializer.Serialize(new
					{
						type = "ipc_set_entity_color",
						data = new
						{
							entity_id = item2.Id,
							color = item2.Color
						}
					}));
				}
				if (value2 == null || value2.MaterialGlsl != item2.MaterialGlsl)
				{
					_controller.SendMessage(JsonSerializer.Serialize(new
					{
						type = "ipc_set_material",
						data = new
						{
							entity_id = item2.Id,
							glsl = item2.MaterialGlsl
						}
					}));
					SendTexturesToEngine(item2.Id, item2.MaterialGraph, item2.MaterialGlsl.Length > 0);
				}
			}
		}
		_objects.Clear();
		_objects.AddRange(loaded);
		string id = ((_activeId != null && FindObject(_activeId) != null) ? _activeId : _objects.FirstOrDefault()?.Id);
		_activeId = null;
		LoadActive(id);
		string selectedEntityId = GetSelectedEntityId();
		RebuildHierarchy();
		bool flag3 = FindObject(selectedEntityId) != null;
		if (!flag3)
		{
			bool flag4 = IsBuiltinNodeId(selectedEntityId);
			flag3 = flag4;
		}
		UpdateTreeViewSelection(flag3 ? selectedEntityId : null);
		if (_isEngineLinked)
		{
			foreach (SceneObject item3 in loaded)
			{
				if (!string.IsNullOrEmpty(item3.ParentId))
				{
					_controller.SendMessage(JsonSerializer.Serialize(new
					{
						type = "ipc_set_parent",
						child = item3.Id,
						parent = item3.ParentId
					}));
				}
			}
		}
		List<EditorProject.LightData> newLights = p.Lights?.Select((EditorProject.LightData l) => l.Clone()).ToList() ?? new List<EditorProject.LightData>();
		List<EditorProject.CameraData> newCams = p.Cameras?.Select((EditorProject.CameraData x) => x.Clone()).ToList() ?? new List<EditorProject.CameraData>();
		if (_isEngineLinked)
		{
			foreach (string item4 in from text in _lights.Select((EditorProject.LightData l) => l.Id).Concat(_extraCameras.Select((EditorProject.CameraData x) => x.Id))
				where !newLights.Any((EditorProject.LightData l) => l.Id == text) && !newCams.Any((EditorProject.CameraData x) => x.Id == text)
				select text)
			{
				_controller.SendMessage(JsonSerializer.Serialize(new
				{
					type = "ipc_remove_entity",
					data = new
					{
						entity_id = item4
					}
				}));
			}
		}
		_lights = newLights;
		_extraCameras = newCams;
		LoadVfx(p.Vfx);
		_camera = p.Camera?.Clone() ?? new EditorProject.CameraSettings();
		_projectSettings = p.Settings?.Clone() ?? new EditorProject.ProjectSettingsData();
		_projSettingsView = null;
		ApplyProjectSettings();
		_activeCamera = ((string.IsNullOrEmpty(p.ActiveCamera) || !IsCameraId(p.ActiveCamera)) ? "CameraNode" : p.ActiveCamera);
		_builtinCameraDeleted = p.BuiltinCameraDeleted;
		_builtinLightDeleted = p.BuiltinLightDeleted;
		_builtinSkyDeleted = p.BuiltinSkyDeleted;
		_hiddenView = new HashSet<string>(p.HiddenInViewport ?? new List<string>());
		_hiddenRender = new HashSet<string>(p.HiddenInRender ?? new List<string>());
		_disabledScene = new HashSet<string>(p.DisabledInScene ?? new List<string>());
		_builtinNames = p.BuiltinNames != null ? new Dictionary<string, string>(p.BuiltinNames) : new Dictionary<string, string>();
		_folders = p.Folders?.Select(f => new EditorProject.FolderData { Id = f.Id, Name = f.Name, Parent = f.Parent, Expanded = f.Expanded }).ToList() ?? new List<EditorProject.FolderData>();
		_folderOf = p.FolderOf != null ? new Dictionary<string, string>(p.FolderOf) : new Dictionary<string, string>();
		foreach (var legacy in _objects.Where(o => o.Name == "DEFAULT_CUBE")) legacy.Name = SceneObject.UniqueName("Cube", _objects.Where(o => o != legacy).Select(o => o.Name));
		_sky = p.Sky?.Clone() ?? new EditorProject.SkySettings();
		_weather = p.Weather?.Clone() ?? new EditorProject.WeatherSettings();
		ApplyBuiltinVisibility();
		_compositor = p.Compositor?.Clone() ?? new CompositorSettings();
		_drivers = p.Drivers?.Select((DriverData d) => d.Clone()).ToList() ?? new List<DriverData>();
		_shapeSig.Clear();
		_shapeEdit = null;
		_gp = p.GreasePencil?.Clone() ?? new GreasePencilData();
		SendGp();
		RebuildGpUi();
		if (!_applyingHistory)
		{
			_sequencer = p.Sequencer?.Clone() ?? new SequencerData();
			_sequencerWindow?.Close();
		}
		if (!IsCameraId(_camUiId))
		{
			_camUiId = "CameraNode";
		}
		SendLightsAndCameras();
		RebuildHierarchy();
		string key;
		float[] value3;
		if (_isEngineLinked)
		{
			foreach (KeyValuePair<string, float[]> transform in p.Transforms)
			{
				transform.Deconstruct(out key, out value3);
				string entity_id = key;
				float[] array = value3;
				_controller.SendMessage(JsonSerializer.Serialize(new
				{
					type = "ipc_set_transform",
					data = new { },
					entity_id = entity_id,
					px = array[0],
					py = array[1],
					pz = array[2],
					rx = array[3],
					ry = array[4],
					rz = array[5],
					sx = array[6],
					sy = array[7],
					sz = array[8]
				}));
			}
		}
		else if (p.Transforms.Count > 0)
		{
			// engine not linked yet (fresh window): stash so FinishAttach sends them with the meshes.
			// empty (e.g. an undo snapshot taken while unlinked holds no transforms) must not wipe it.
			_pendingTransforms.Clear();
			foreach (KeyValuePair<string, float[]> transform2 in p.Transforms)
			{
				transform2.Deconstruct(out key, out value3);
				if (value3 != null && value3.Length == 9)
				{
					_pendingTransforms[key] = (float[])value3.Clone();
				}
			}
		}
		if (p.Transforms.TryGetValue(GetSelectedEntityId(), out float[] value4) && value4.Length >= 9)
		{
			_isSyncingFromEngine = true;
			_transformViewModel.Position = new HzVec3
			{
				X = value4[0],
				Y = value4[1],
				Z = value4[2]
			};
			_transformViewModel.Rotation = new HzVec3
			{
				X = value4[3],
				Y = value4[4],
				Z = value4[5]
			};
			_transformViewModel.Scale = new HzVec3
			{
				X = value4[6],
				Y = value4[7],
				Z = value4[8]
			};
			_isSyncingFromEngine = false;
		}
		_anim = p.Animation?.Clone() ?? new AnimationData();
		_physScene = p.Physics?.Clone() ?? new PhysicsScene();
		RebuildCameraUi();
		if (FindLight(_selectedEntityId) != null)
		{
			RebuildLightUi();
		}
		if (FindVfx(_selectedEntityId) != null)
		{
			RebuildVfxUi();
		}
		if (!_applyingHistory)
		{
			_tracking = p.Tracking?.Clone() ?? new TrackingData();
			_trackingWindow?.Close();
		}
		_physStale = true;
		RebuildPhysicsUi();
		foreach (KeyValuePair<string, float[]> transform2 in p.Transforms)
		{
			transform2.Deconstruct(out key, out value3);
			string key2 = key;
			float[] array2 = value3;
			_lastTransforms[key2] = (float[])array2.Clone();
		}
		UpdateAnimationUi(!_applyingHistory);
		ApplyAnimationAt(_anim.Frame);
		if (SliderFov != null)
		{
			SliderFov.Value = p.View.Fov;
		}
		if (SliderLightIntensity != null)
		{
			SliderLightIntensity.Value = p.View.LightIntensity;
		}
		_applyingLens = true;
		try
		{
			if (NumViewLens != null)
			{
				NumViewLens.Value = (decimal)p.View.LensMm;
			}
			if (NumClipStart != null)
			{
				NumClipStart.Value = (decimal)p.View.ClipStart;
			}
			if (NumClipEnd != null)
			{
				NumClipEnd.Value = (decimal)p.View.ClipEnd;
			}
		}
		finally
		{
			_applyingLens = false;
		}
		SendViewLens();
		if (p.View.Shading != null)
		{
			SetShading(p.View.Shading);
		}
		if (_isEngineLinked && p.View.Camera != null)
		{
			_pendingViewCamera = null;
			_controller.SendMessage(JsonSerializer.Serialize(new
			{
				type = "ipc_set_view",
				data = new
				{
					camera = p.View.Camera
				}
			}));
		}
		else if (p.View.Camera != null)
		{
			// engine not linked yet (fresh window): stash so FinishAttach restores the orbit view
			_pendingViewCamera = (float[])p.View.Camera.Clone();
		}
		EditorProject.ParticleSettings particles = p.Particles;
		if (ComboParticlePreset != null)
		{
			ComboParticlePreset.SelectedIndex = Math.Clamp(particles.Preset, 0, ParticlePresets.Length - 1);
		}
		_applyingParticlePreset = true;
		SliderParticleRate.Value = particles.Rate;
		SliderParticleSpeed.Value = particles.Speed;
		SliderParticleSpread.Value = particles.Spread;
		SliderParticleGravity.Value = particles.Gravity;
		SliderParticleLifetime.Value = particles.Lifetime;
		SliderParticleSize.Value = particles.Size;
		SliderParticleHeight.Value = particles.Height;
		TxtParticleColorStart.Text = particles.ColorStart;
		TxtParticleColorEnd.Text = particles.ColorEnd;
		ComboParticleBlend.SelectedIndex = ((!particles.Additive) ? 1 : 0);
		ChkParticleCollide.IsChecked = particles.Collide;
		_particlesPlaying = particles.Playing;
		if (BtnParticlePlay != null)
		{
			BtnParticlePlay.Content = (_particlesPlaying ? "Pause" : "Play");
		}
		_applyingParticlePreset = false;
		if (ChkParticles != null)
		{
			bool valueOrDefault = ChkParticles.IsChecked == true;
			ChkParticles.IsChecked = particles.Enabled;
			if (valueOrDefault == particles.Enabled)
			{
				SendEmitter(reset: true);
			}
		}
		_scripts.Clear();
		_scriptAssets.Clear();
		_scriptAttach.Clear();
		// EditorProject.FromJson already migrated legacy p.Scripts -> ScriptAssets/ScriptAttachments.
		foreach (var kv in p.ScriptAssets)
			_scriptAssets[kv.Key] = kv.Value;
		foreach (var kv in p.ScriptAttachments)
			_scriptAttach[kv.Key] = new List<string>(kv.Value);
		// Legacy fallback: if an old file still carries per-object sources, keep them too.
		foreach (KeyValuePair<string, string> script in p.Scripts)
			_scripts[script.Key] = script.Value;
		if (_scriptAssets.Count == 0 && _scripts.Count > 0)
		{
			foreach (var kv in _scripts)
			{
				string name = HENGINE.Engine.App.Ui.Bridge.EditorProject.SanitizeAssetName(
					_objects.FirstOrDefault(o => o.Id == kv.Key)?.Name ?? kv.Key);
				name = HENGINE.Engine.App.Ui.Bridge.EditorProject.UniqueAssetName(name, _scriptAssets.Keys);
				if (string.IsNullOrWhiteSpace(kv.Value)) continue;
				_scriptAssets[name] = kv.Value;
				if (!_scriptAttach.TryGetValue(kv.Key, out var l)) _scriptAttach[kv.Key] = l = new List<string>();
				if (!l.Contains(name)) l.Add(name);
			}
		}
		if (!_scriptAssets.ContainsKey(_scriptAssetSel))
			_scriptAssetSel = _scriptAssets.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).FirstOrDefault() ?? "";
		_scriptTarget = _scriptAssetSel;
		RebuildScriptTargets(storeText: false);
		RebuildScriptAttachUi();
		if (_isEngineLinked)
		{
			SendScripts();
		}
		while (_rebuildRunning || _rebuildPending)
		{
			await Task.Delay(20);
		}
	}
	private void MarkChanged(string label)
	{
		if (_applyingHistory || _loadingProject || _isPlaying)
		{
			return;
		}
		if (label == "Transform")
		{
			AutoKeyTransform();
		}
		_pendingLabel = label;
		NoteAutoSaveChange();
		if (_checkpointTimer == null)
		{
			_checkpointTimer = new DispatcherTimer
			{
				Interval = TimeSpan.FromMilliseconds(450.0)
			};
			_checkpointTimer.Tick += async delegate
			{
				_checkpointTimer.Stop();
				await Checkpoint();
			};
		}
		_checkpointTimer.Stop();
		_checkpointTimer.Start();
	}
	private async Task<string> Snapshot()
	{
		EditorProject obj = await GatherProject();
		obj.SavedUtc = default(DateTime);
		obj.View.Shading = null;
		obj.View.Camera = null;
		return obj.ToJson();
	}
	private async Task Checkpoint()
	{
		if (_checkpointRunning)
		{
			_checkpointTimer?.Start();
			return;
		}
		_checkpointRunning = true;
		try
		{
			while (_rebuildRunning || _rebuildPending)
			{
				await Task.Delay(20);
			}
			EditorHistory history = _history;
			if (history.Record(await Snapshot(), _pendingLabel))
			{
				UpdateHistoryUi();
			}
		}
		finally
		{
			_checkpointRunning = false;
		}
	}
	private async Task ResetHistory()
	{
		_checkpointTimer?.Stop();
		while (_checkpointRunning || _rebuildRunning || _rebuildPending)
		{
			await Task.Delay(20);
		}
		EditorHistory history = _history;
		history.Reset(await Snapshot());
		UpdateHistoryUi();
	}
	public Task Undo()
	{
		return _historyChain = Queue(() => StepHistory(redo: false));
	}
	public Task Redo()
	{
		return _historyChain = Queue(() => StepHistory(redo: true));
	}
	private async Task Queue(Func<Task> op)
	{
		Task historyChain = _historyChain;
		try
		{
			await historyChain;
		}
		catch (Exception)
		{
		}
		await op();
	}
	private Task DiscreteEdit(Func<string?> apply)
	{
		return _historyChain = Queue(async delegate
		{
			if (!_isPlaying)
			{
				if (_checkpointTimer?.IsEnabled ?? false)
				{
					_checkpointTimer.Stop();
					await Checkpoint();
				}
				while (_checkpointRunning)
				{
					await Task.Delay(20);
				}
				string text = apply();
				if (text != null)
				{
					_checkpointTimer?.Stop();
					_pendingLabel = text;
					await Checkpoint();
				}
			}
		});
	}
	private async Task StepHistory(bool redo)
	{
		if (_isPlaying)
		{
			return;
		}
		while (_applyingHistory)
		{
			await Task.Delay(20);
		}
		if (_checkpointTimer?.IsEnabled ?? false)
		{
			_checkpointTimer.Stop();
			await Checkpoint();
		}
		while (_checkpointRunning)
		{
			await Task.Delay(20);
		}
		string label = (redo ? _history.RedoLabel : _history.UndoLabel);
		string text = (redo ? _history.Redo() : _history.Undo());
		if (text != null)
		{
			_applyingHistory = true;
			try
			{
				await ApplyProject(EditorProject.FromJson(text));
			}
			finally
			{
				_applyingHistory = false;
			}
			AppendLog("[EDITOR] " + (redo ? "Redo" : "Undo") + ": " + label);
			UpdateHistoryUi();
		}
	}
	private void UpdateHistoryUi()
	{
		if (BtnUndo3D != null)
		{
			BtnUndo3D.IsEnabled = _history.CanUndo;
			ToolTip.SetTip(BtnUndo3D, _history.CanUndo ? ("Undo " + _history.UndoLabel + " (Ctrl+Z)") : "Nothing to undo");
		}
		if (BtnRedo3D != null)
		{
			BtnRedo3D.IsEnabled = _history.CanRedo;
			ToolTip.SetTip(BtnRedo3D, _history.CanRedo ? ("Redo " + _history.RedoLabel + " (Ctrl+Y)") : "Nothing to redo");
		}
		if (TxtHistory != null)
		{
			TxtHistory.Text = (_history.CanUndo ? $"Last change: {_history.UndoLabel} ({_history.UndoCount} undo steps)" : "No changes to undo");
		}
	}
	private async void BtnUndo3D_Click(object? sender, RoutedEventArgs e)
	{
		await Undo();
	}
	private async void BtnRedo3D_Click(object? sender, RoutedEventArgs e)
	{
		await Redo();
	}
	private static EditableMesh BuildObjectMesh(SceneObject o)
	{
		o.Geometry.MigrateLegacy();
		return ModifierStack.Evaluate(o.ShapedCage, o.Geometry.Modifiers).Poly.ToMesh();
	}
	private void SetProjectStatus(string text, bool ok)
	{
		if (TxtProjectStatus != null)
		{
			TxtProjectStatus.Text = text;
			TxtProjectStatus.Foreground = (ok ? Brushes.MediumSeaGreen : Brushes.IndianRed);
			if (!ok)
			{
				AppendLog("[PROJECT] " + text);
			}
			XoerisToast.Show(this, text, "Project", ok ? XoerisKind.Success : XoerisKind.Error, ok ? 4 : 8);
		}
	}
	private void ProjectKey_Down(object? sender, KeyEventArgs e)
	{
		bool flag = !_isPlaying && e.Key == Key.Tab && e.KeyModifiers == KeyModifiers.None;
		bool flag2;
		if (flag)
		{
			object source = e.Source;
			if (source is TextBox textBox)
			{
				if (textBox.AcceptsTab)
				{
					goto IL_0044;
				}
			}
			else if (source is CodeEditor)
			{
				goto IL_0044;
			}
			flag2 = false;
			goto IL_004a;
		}
		goto IL_004f;
		IL_004a:
		flag = !flag2;
		goto IL_004f;
		IL_0044:
		flag2 = true;
		goto IL_004a;
		IL_004f:
		if (flag)
		{
			ToggleEditModeKey();
			e.Handled = true;
			return;
		}
		flag = !_isPlaying;
		if (flag)
		{
			object source = e.Source;
			flag2 = ((source is TextBox || source is CodeEditor) ? true : false);
			flag = !flag2;
		}
		if (flag && _editMode)
		{
			bool flag3 = e.KeyModifiers.HasFlag(KeyModifiers.Control);
			flag = flag3;
			Key key;
			if (flag)
			{
				key = e.Key;
				flag2 = ((key == Key.O || key == Key.S || (uint)(key - 68) <= 1u) ? true : false);
				flag = flag2;
			}
			bool num = flag;
			key = ViewKey(e.Key);
			bool flag4 = key >= Key.NumPad0 && key <= Key.NumPad9 && !_editModal;
			if (!num && !flag4)
			{
				_controller.SendMessage(JsonSerializer.Serialize(new
				{
					type = "ipc_edit_key",
					data = new
					{
						key = e.Key.ToString(),
						shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift),
						ctrl = flag3,
						alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt),
						x = _lastMousePosition.X * base.RenderScaling,
						y = _lastMousePosition.Y * base.RenderScaling
					}
				}));
				e.Handled = true;
				return;
			}
		}
		if ((e.Key == Key.Delete || e.Key == Key.Back) && e.KeyModifiers == KeyModifiers.None && !(e.Source is TextBox) && !(e.Source is CodeEditor)
			&& !_isPlaying && !_editMode && SelectedFolders() is { Count: > 0 } selFolders)
		{
			// Backspace removes the folder only (contents stay, unparented); Delete removes the folder with everything in it
			if (e.Key == Key.Back) DeleteFolders(selFolders); else DeleteFoldersWithContents(selFolders);
			e.Handled = true;
			return;
		}
		flag = e.Key == Key.Delete && e.KeyModifiers == KeyModifiers.None;
		if (flag)
		{
			object source = e.Source;
			flag2 = ((source is TextBox || source is CodeEditor) ? true : false);
			flag = !flag2;
		}
		if (flag && !_isPlaying && !string.IsNullOrEmpty(GetSelectedEntityId()) && !_editMode)
		{
			DeleteSelected();
			e.Handled = true;
		}
		else
		{
			if (_isPlaying || !e.KeyModifiers.HasFlag(KeyModifiers.Control))
			{
				return;
			}
			if (e.Key == Key.S)
			{
				BtnSaveProject_Click(null, new RoutedEventArgs());
				e.Handled = true;
				return;
			}
			object source = e.Source;
			if ((!(source is TextBox) && !(source is CodeEditor)) || 1 == 0)
			{
				if ((e.Key == Key.Z && e.KeyModifiers.HasFlag(KeyModifiers.Shift)) || e.Key == Key.Y)
				{
					Redo();
					e.Handled = true;
				}
				else if (e.Key == Key.Z)
				{
					Undo();
					e.Handled = true;
				}
				else if (e.Key == Key.D)
				{
					DuplicateSelected();
					e.Handled = true;
				}
				else if (e.Key == Key.O)
				{
					BtnOpenProject_Click(null, new RoutedEventArgs());
					e.Handled = true;
				}
			}
		}
	}
	private void InitPlayMode()
	{
		if (!_scriptAssets.ContainsKey("Movement"))
			_scriptAssets["Movement"] = CSharpDefaultScript;   // first-run sample, attached to the default cube below
		if (!_scriptAttach.ContainsKey("CubeNode"))
			_scriptAttach["CubeNode"] = new List<string> { "Movement" };
		if (string.IsNullOrWhiteSpace(_scriptAssetSel) || !_scriptAssets.ContainsKey(_scriptAssetSel))
			_scriptAssetSel = "Movement";
		_scriptTarget = _scriptAssetSel;
		AddHandler(InputElement.KeyDownEvent, PlaybackKeys_Down, RoutingStrategies.Tunnel);
		AddHandler(InputElement.KeyUpEvent, PlaybackKeys_Up, RoutingStrategies.Tunnel);
		Deactivated += (_, _) => _spaceLatch = false;
		AddHandler(InputElement.KeyDownEvent, PlayKey_Down, RoutingStrategies.Tunnel);
		AddHandler(InputElement.KeyUpEvent, PlayKey_Up, RoutingStrategies.Tunnel);
		AddHandler(InputElement.KeyDownEvent, ProjectKey_Down, RoutingStrategies.Tunnel);
	}
	private void StoreScriptAssetText()
	{
		// The docked SCRIPT ASSETS editor holds the only editable text; pull it through.
		if (DockedScriptCode != null && _scriptAssets.ContainsKey(_scriptAssetSel))
		{
			_scriptAssets[_scriptAssetSel] = DockedScriptCode.Text ?? "";
		}
	}
	// Selects an asset and shows it in the separated editor. Public so inspector rows can jump to it.
	public void SelectScriptAsset(string name)
	{
		if (!_scriptAssets.ContainsKey(name)) return;
		StoreScriptAssetText();
		_scriptAssetSel = name;
		_scriptTarget = name;
		RebuildScriptPanel();
		RebuildDockedScriptEditor();
	}
	private void SendScripts()
	{
		StoreScriptAssetText();
		MarkChanged("Script");
		if (!_isEngineLinked)
		{
			return;
		}
		// New Unity-style model: whole asset table once, then per-entity attach lists.
		_controller.SendMessage(JsonSerializer.Serialize(new
		{
			type = "ipc_set_script_assets",
			// each asset's language picks its runtime in the engine (C#, C++, Java)
			data = new { assets = _scriptAssets, languages = _scriptAssets.ToDictionary(kv => kv.Key, kv => ScriptLanguage(kv.Value ?? "")) }
		}));
		var known = new HashSet<string>(_objects.Select(o => o.Id), StringComparer.OrdinalIgnoreCase)
		{
			"LightNode", "CameraNode",
		};
		foreach (var l in _lights) known.Add(l.Id);
		foreach (var c in _extraCameras) known.Add(c.Id);
		foreach (var id in known)
		{
			_scriptAttach.TryGetValue(id, out var list);
			list ??= new List<string>();
			_controller.SendMessage(JsonSerializer.Serialize(new
			{
				type = "ipc_attach_script",
				data = new { entity_id = id, scripts = list }
			}));
		}
		// Legacy per-object sources (kept empty after migration) still clear stale engine state.
		foreach (var (entity_id, source) in _scripts)
		{
			_controller.SendMessage(JsonSerializer.Serialize(new
			{
				type = "ipc_set_script",
				data = new { entity_id, source }
			}));
		}
		AppendLog($"[GAME] Scripts sent: {_scriptAssets.Count} assets, {_scriptAttach.Values.Sum(l => l.Count)} attachments on {_scriptAttach.Count} entities");
	}
	private void BtnGamePlay_Click(object? sender, RoutedEventArgs e)
	{
		BtnPlay_Click(sender, e);
	}
	/// <summary>Ctrl+P from either focus: stops whatever is playing (timeline and/or game),
	/// starts the game when nothing plays. A timeline-only stop never starts the game by accident.
	/// The game stop is sent unconditionally (not via the _isPlaying flag) so a desynced flag
	/// can never wedge play on: ipc_stop is a safe no-op when nothing runs.</summary>
	private void TogglePlayStop()
	{
		bool animWas = _animPlaying;
		if (!SupportsGameTools) { if (animWas) StopPlayback(); return; }   // Play is a game tool (GameWindow); the 3D editor's Ctrl+P only stops a playing timeline
		AppendLog($"[KEY] Ctrl+P state (game={_isPlaying}, timeline={animWas})");
		if (animWas) StopPlayback();
		if (_isPlaying || animWas)
		{
			if (_isEngineLinked) _controller.SendMessage("{\"type\": \"ipc_stop\"}");
		}
		else BtnPlay_Click(null, new RoutedEventArgs());
	}
	private void BtnPlay_Click(object? sender, RoutedEventArgs e)
	{
		if (!_isEngineLinked)
		{
			if (TxtGamePlayState != null)
			{
				TxtGamePlayState.Text = "Engine not linked";
			}
		}
		else if (_isPlaying)
		{
			AppendLog("[GAME] Stop button → stopping");
			_controller.SendMessage("{\"type\": \"ipc_stop\"}");
		}
		else
		{
			AppendLog("[GAME] Play button → starting");
			SendScripts();
			SendGamePhysics();
			_controller.SendMessage("{\"type\": \"ipc_play\"}");
		}
	}
	private void OnPlayState(JsonElement root)
	{
		bool boolean = root.GetProperty("playing").GetBoolean();
		JsonElement value2;
		double value = (root.TryGetProperty("time", out value2) ? value2.GetDouble() : 0.0);
		if (boolean != _isPlaying)
		{
			_isPlaying = boolean;
			if (BtnGamePlay != null)
			{
				BtnGamePlay.Content = Glyph.Content(boolean ? "■ Stop" : "▶ Play", 11);
			}
			DockSetPlaying(boolean);
			// Stopping leaves GAME Mode entirely (script pane undocks, EDITOR layout returns):
			// GAME Mode on means a run is live or imminent, never a leftover after Stop.
			if (!boolean) { SetGameMode(false); SendAllVfx(); }   // scripts change VFX live only: back to the saved values
			AppendLog(boolean ? $"[GAME] Play started ({(root.TryGetProperty("scripts", out var value3) ? value3.GetInt32() : 0)} scripts, {(root.TryGetProperty("bodies", out var value4) ? value4.GetInt32() : 0)} physics bodies - live game physics, not the timeline bake)" : $"[GAME] Stopped after {value:F1} s - scene restored");
		}
		if (TxtGamePlayState != null)
		{
			TxtGamePlayState.Text = (boolean ? $"Playing  {value:F1} s" : "Stopped");
		}
	}
	private void OnScriptMessage(string type, JsonElement root)
	{
		JsonElement value;
		string text = (root.TryGetProperty("entity_id", out value) ? (value.GetString() ?? "") : "");
		if (string.IsNullOrEmpty(text) && root.TryGetProperty("asset", out var assetEl))
			text = assetEl.GetString() ?? "";
		JsonElement value2;
		bool num = type == "script_status" && root.TryGetProperty("ok", out value2) && value2.GetBoolean();
		JsonElement value4;
		string value3 = (root.TryGetProperty("message", out value4) ? (value4.GetString() ?? "") : "");
		JsonElement value6;
		string value5 = ((root.TryGetProperty("line", out value6) && value6.ValueKind == JsonValueKind.Number) ? $" (line {value6.GetInt32()})" : "");
		if (num)
		{
			if (text == _scriptTarget || text == _scriptAssetSel)
			{
				DockReportStatus(text + ": script OK", true);
			}
			AppendLog("[GAME] Script OK - " + text);
			return;
		}
		JsonElement value8;
		string value7 = (root.TryGetProperty("phase", out value8) ? (" in " + value8.GetString() + "()") : "");
		string text2 = $"{text}{value7}{value5}: {value3}";
		AppendLog("[GAME] Script error - " + text2);
		DockReportStatus(text2, false);
	}
	private static string? PlayKeyName(Key k)
	{
		switch (k)
		{
		case Key.A:
		case Key.B:
		case Key.C:
		case Key.D:
		case Key.E:
		case Key.F:
		case Key.G:
		case Key.H:
		case Key.I:
		case Key.J:
		case Key.K:
		case Key.L:
		case Key.M:
		case Key.N:
		case Key.O:
		case Key.P:
		case Key.Q:
		case Key.R:
		case Key.S:
		case Key.T:
		case Key.U:
		case Key.V:
		case Key.W:
		case Key.X:
		case Key.Y:
		case Key.Z:
			return k.ToString();
		case Key.D0:
		case Key.D1:
		case Key.D2:
		case Key.D3:
		case Key.D4:
		case Key.D5:
		case Key.D6:
		case Key.D7:
		case Key.D8:
		case Key.D9:
			return ((int)(k - 34)).ToString();
		case Key.Left:
			return "LEFT";
		case Key.Right:
			return "RIGHT";
		case Key.Up:
			return "UP";
		case Key.Down:
			return "DOWN";
		case Key.Space:
			return "SPACE";
		case Key.LeftShift:
		case Key.RightShift:
			return "SHIFT";
		case Key.LeftCtrl:
		case Key.RightCtrl:
			return "CTRL";
		case Key.Return:
			return "ENTER";
		case Key.Tab:
			return "TAB";
		default:
			return null;
		}
	}
	// Space toggles the timeline once per press: holding it (key repeat) must not toggle again, and the release must not
	// "click" a focused button (the Play button) on top of it - either one flipped the playback back and forth.
	private bool _spaceLatch, _spaceHandled;
	private void PlaybackKeys_Up(object? sender, KeyEventArgs e)
	{
		if (e.Key != Key.Space) return;
		_spaceLatch = false;
		if (_spaceHandled) { _spaceHandled = false; e.Handled = true; }
	}
	private void PlaybackKeys_Down(object? sender, KeyEventArgs e)
	{
		object source = e.Source;
		bool flag = ((source is TextBox || source is CodeEditor) ? true : false);
		bool flag2 = flag;
		if (!flag2)
		{
			IInputElement inputElement = base.FocusManager?.GetFocusedElement();
			bool flag3 = ((inputElement is TextBox || inputElement is CodeEditor) ? true : false);
			flag2 = flag3;
		}
		bool flag4 = flag2;
		bool flag5 = e.Source is TextBox || base.FocusManager?.GetFocusedElement() is TextBox;
		bool flag6 = e.Source is CodeEditor || base.FocusManager?.GetFocusedElement() is CodeEditor;
		if ((e.Key == Key.NumPad0 && !flag5) || (EmulateNumpad && e.Key == Key.D0 && !flag5 && !flag6))
		{
			AppendLog("[KEY] Numpad 0 → camera view");
			CameraViewKey(e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.KeyModifiers.HasFlag(KeyModifiers.Alt));
			e.Handled = true;
		}
		else if (e.Key == Key.P && e.KeyModifiers.HasFlag(KeyModifiers.Control))
		{
			AppendLog("[KEY] Ctrl+P → play toggle");
			TogglePlayStop();
			e.Handled = true;
		}
		else if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.None && !flag4 && !_isPlaying)
		{
			e.Handled = true;
			if (_spaceLatch) return;   // key repeat
			_spaceLatch = _spaceHandled = true;
			AppendLog("[KEY] Space → timeline toggle");
			TogglePlayback();
		}
	}
	private static Key ViewKey(Key k)
	{
		if (!EmulateNumpad || k < Key.D0 || k > Key.D9)
		{
			return k;
		}
		return 74 + (k - 34);
	}
	private void SendInputSettings()
	{
		if (_isEngineLinked)
		{
			_controller.SendMessage("{\"type\": \"ipc_set_input\", \"emulate_numpad\": " + (EmulateNumpad ? "true" : "false") + "}");
		}
	}
	private void CameraViewKey(bool ctrlAlt)
	{
		if (_isEngineLinked)
		{
			// While playing, Numpad 0 always ENTERS camera view (mode 1): key auto-repeat
			// must be a no-op, not an on-off flicker. Outside play it toggles (mode 2).
			int mode = (!ctrlAlt && _isPlaying) ? 1 : 2;
			_controller.SendMessage(ctrlAlt ? "{\"type\": \"ipc_camera_to_view\"}" : "{\"type\": \"ipc_camera_view\", \"data\": {\"mode\": " + mode + "}}");
		}
	}
	private void PlayKey_Down(object? sender, KeyEventArgs e)
	{
		if (!_isPlaying)
		{
			return;
		}
		// Play/Stop lives on Ctrl+P (PlaybackKeys_Down, plus the viewport's
		// editor_shortcut path): ESC no longer stops, so a run can't die by accident.
		string text = PlayKeyName(e.Key);
		if (text != null)
		{
			_controller.SendMessage(JsonSerializer.Serialize(new
			{
				type = "ipc_play_key",
				key = text,
				down = true
			}));
			e.Handled = true;
		}
	}
	private void PlayKey_Up(object? sender, KeyEventArgs e)
	{
		if (_isPlaying)
		{
			string text = PlayKeyName(e.Key);
			if (text != null)
			{
				_controller.SendMessage(JsonSerializer.Serialize(new
				{
					type = "ipc_play_key",
					key = text,
					down = false
				}));
				e.Handled = true;
			}
		}
	}
	private void ChkParticles_Changed(object? sender, RoutedEventArgs e)
	{
		bool flag = (ChkParticles?.IsChecked == true);
		SendEmitter(flag);
		if (flag)
		{
			if (_particleStatusTimer == null)
			{
				_particleStatusTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(500.0), DispatcherPriority.Background, delegate
				{
					if (_isEngineLinked)
					{
						_controller.SendMessage("{\"type\": \"ipc_get_emitter_status\"}");
					}
				});
			}
			_particleStatusTimer.Start();
		}
		else
		{
			_particleStatusTimer?.Stop();
			if (TxtParticleCount != null)
			{
				TxtParticleCount.Text = "0 live";
			}
		}
	}
	private void BtnParticlePlay_Click(object? sender, RoutedEventArgs e)
	{
		_particlesPlaying = !_particlesPlaying;
		if (BtnParticlePlay != null)
		{
			BtnParticlePlay.Content = (_particlesPlaying ? "Pause" : "Play");
		}
		SendEmitter();
	}
	private void BtnParticleReset_Click(object? sender, RoutedEventArgs e)
	{
		SendEmitter(reset: true);
	}
	private void ComboParticlePreset_SelectionChanged(object? sender, SelectionChangedEventArgs e)
	{
		int num = ComboParticlePreset?.SelectedIndex ?? (-1);
		if (num >= 0 && num < ParticlePresets.Length && SliderParticleRate != null)
		{
			(float, float, float, float, float, float, float, string, string, bool, bool) tuple = ParticlePresets[num];
			float item = tuple.Item1;
			float item2 = tuple.Item2;
			float item3 = tuple.Item3;
			float item4 = tuple.Item4;
			float item5 = tuple.Item5;
			float item6 = tuple.Item6;
			float item7 = tuple.Item7;
			string item8 = tuple.Rest.Item1;
			string item9 = tuple.Rest.Item2;
			bool item10 = tuple.Rest.Item3;
			bool item11 = tuple.Rest.Item4;
			_applyingParticlePreset = true;
			SliderParticleRate.Value = item;
			SliderParticleSpeed.Value = item2;
			SliderParticleSpread.Value = item3;
			SliderParticleGravity.Value = item4;
			SliderParticleLifetime.Value = item5;
			SliderParticleSize.Value = item6;
			SliderParticleHeight.Value = item7;
			TxtParticleColorStart.Text = item8;
			TxtParticleColorEnd.Text = item9;
			ComboParticleBlend.SelectedIndex = ((!item10) ? 1 : 0);
			ChkParticleCollide.IsChecked = item11;
			_applyingParticlePreset = false;
			SendEmitter(reset: true);
		}
	}
	private void SliderParticle_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
	{
		if (sender is Control ctrl)
		{
			string? name = ctrl.Name;
			if (name != null && name.StartsWith("SliderParticle"))
			{
				TextBlock? textBlock = this.FindControl<TextBlock>("TxtParticle" + name.Substring("SliderParticle".Length));
				if (textBlock != null)
				{
					textBlock.Text = ((name.EndsWith("Rate") || name.EndsWith("Spread")) ? e.NewValue.ToString("0") : ((name.EndsWith("Size") || name.EndsWith("Height")) ? e.NewValue.ToString("0.00") : e.NewValue.ToString("0.0")));
				}
			}
		}
		SendEmitter();
	}
	private void ComboParticleBlend_SelectionChanged(object? sender, SelectionChangedEventArgs e)
	{
		SendEmitter();
	}
	private void ParticleOption_Changed(object? sender, RoutedEventArgs e)
	{
		SendEmitter();
	}
	private void ParticleColor_LostFocus(object? sender, RoutedEventArgs e)
	{
		SendEmitter();
	}
	private void ParticleColor_KeyDown(object? sender, KeyEventArgs e)
	{
		if (e.Key == Key.Return)
		{
			SendEmitter();
		}
	}
	private static float[]? ParseRgba(TextBox? box)
	{
		if (box == null)
		{
			return null;
		}
		string[] array = (box.Text ?? "").Split(new char[3] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
		float[] v = new float[4];
		if (array.Length == 4 && array.Select((string p, int k) => float.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out v[k])).All((bool b) => b))
		{
			for (int num = 0; num < 4; num++)
			{
				v[num] = Math.Clamp(v[num], 0f, 1f);
			}
			box.ClearValue(TemplatedControl.BorderBrushProperty);
			return v;
		}
		box.BorderBrush = Brushes.IndianRed;
		return null;
	}
	private void SendEmitter(bool reset = false)
	{
		if (!_applyingParticlePreset && ChkParticles != null && SliderParticleRate != null)
		{
			MarkChanged("Particles");
			if (_isEngineLinked)
			{
				float[] array = ParseRgba(TxtParticleColorStart);
				float[] array2 = ParseRgba(TxtParticleColorEnd);
				string json = JsonSerializer.Serialize(new
				{
					type = "ipc_set_emitter",
					data = new
					{
						enabled = (ChkParticles.IsChecked == true),
						playing = _particlesPlaying,
						reset = reset,
						rate = SliderParticleRate.Value,
						speed = SliderParticleSpeed.Value,
						spread = SliderParticleSpread.Value,
						gravity = SliderParticleGravity.Value,
						lifetime = SliderParticleLifetime.Value,
						size = SliderParticleSize.Value,
						position = new double[3] { 0.0, SliderParticleHeight.Value, 0.0 },
						color_start = (array ?? new float[4] { 1f, 0.75f, 0.25f, 1f }),
						color_end = (array2 ?? new float[4] { 0.9f, 0.15f, 0.05f, 0f }),
						additive = ((ComboParticleBlend?.SelectedIndex ?? 0) == 0),
						collide = ((ChkParticleCollide?.IsChecked == true))
					}
				});
				_controller.SendMessage(json);
			}
		}
	}
	private void BtnMaterialGraph_Click(object? sender, RoutedEventArgs e)
	{
		if (_materialWindow != null)
		{
			_materialWindow.Activate();
			return;
		}
		_materialWindow = new ShaderGraphWindow(_materialGraph);
		_materialWindow.MaterialCompiled += delegate(string glsl)
		{
			_materialGlsl = glsl;
			RebuildMaterialPanel();   // the graph window may have changed the constants
			SendMaterialToEngine();
		};
		_materialWindow.Closed += delegate
		{
			_materialWindow = null;
		};
		_materialWindow.Show(this);
	}
	private void BtnClearMaterial_Click(object? sender, RoutedEventArgs e)
	{
		_materialGlsl = "";
		SendMaterialToEngine();
		if (TxtMaterialStatus != null)
		{
			TxtMaterialStatus.Text = "Plain colour";
		}
	}
	private void SendMaterialToEngine()
	{
		if (!_isEngineLinked)
		{
			if (TxtMaterialStatus != null)
			{
				TxtMaterialStatus.Text = "Waiting for the engine to link...";
			}
		}
		else if (_activeId != null)
		{
			_controller.SendMessage(JsonSerializer.Serialize(new
			{
				type = "ipc_set_material",
				data = new
				{
					entity_id = _activeId,
					glsl = _materialGlsl
				}
			}));
			SendTexturesToEngine(_activeId, _materialGraph, _materialGlsl.Length > 0);
			_uvWindow?.Refresh();
			MarkChanged("Material");
		}
	}
	private void InitSculptUi()
	{
		if (SculptBrushPanel == null)
		{
			return;
		}
		for (int i = 0; i < SculptBrushes.Length; i++)
		{
			(string Id, string Title, string Key) tuple = SculptBrushes[i];
			string item = tuple.Title;
			string item2 = tuple.Key;
			int idx = i;
			ToggleButton toggleButton = new ToggleButton
			{
				Content = item,
				FontSize = 10.0,
				Padding = new Thickness(6.0, 2.0),
				Margin = new Thickness(0.0, 0.0, 4.0, 4.0),
				IsChecked = (i == _sculptBrush)
			};
			ToolTip.SetTip(toggleButton, (item2.Length > 0) ? (item + " (" + item2 + ")") : item);
			toggleButton.Click += delegate
			{
				SelectSculptBrush(idx, send: true);
			};
			_sculptBrushButtons.Add(toggleButton);
			SculptBrushPanel.Children.Add(toggleButton);
		}
	}
	private void SelectSculptBrush(int idx, bool send)
	{
		_sculptBrush = Math.Clamp(idx, 0, SculptBrushes.Length - 1);
		for (int i = 0; i < _sculptBrushButtons.Count; i++)
		{
			_sculptBrushButtons[i].IsChecked = i == _sculptBrush;
		}
		if (TxtSculptBrush != null)
		{
			TxtSculptBrush.Text = SculptBrushes[_sculptBrush].Title;
		}
		if (send)
		{
			SendSculptSettings();
		}
	}
	private void ChkSculpt_Changed(object? sender, RoutedEventArgs e)
	{
		ToggleSwitch chkSculpt = ChkSculpt;
		if (chkSculpt != null && chkSculpt.IsChecked == true && !ModeSupports("sculpt"))
		{
			chkSculpt.IsChecked = false;   // Animation / Node mode don't host Sculpt Mode
			AppendLog($"[EDITOR] {ModeLabel(_mode)} mode supports Object and Edit mode only");
			return;
		}
		if (chkSculpt != null && chkSculpt.IsChecked == true)
		{
			if (_editMode)
			{
				SetEditMode(on: false);
			}
			if (_isEngineLinked)
			{
				_controller.SendMessage(JsonSerializer.Serialize(new
				{
					type = "ipc_select_entity",
					entity_id = (_activeId ?? "")
				}));
			}
			AppendLog("[EDITOR] Sculpt Mode on: drag on the object; Ctrl inverts, Shift smooths");
		}
		RefreshBottomLayout();   // Sculpt replaces the Timeline while Sculpt Mode is on, and gives it back after
		SendSculptSettings();
	}
	private void SliderSculpt_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
	{
		SculptSetting_Changed();
	}
	private void ComboSculptFalloff_SelectionChanged(object? sender, SelectionChangedEventArgs e)
	{
		SculptSetting_Changed();
	}
	private void SculptToggle_Changed(object? sender, RoutedEventArgs e)
	{
		SculptSetting_Changed();
	}
	private void SculptSetting_Changed()
	{
		if (TxtSculptRadius != null && SliderSculptRadius != null)
		{
			TxtSculptRadius.Text = SliderSculptRadius.Value.ToString("F2");
		}
		if (TxtSculptStrength != null && SliderSculptStrength != null)
		{
			TxtSculptStrength.Text = SliderSculptStrength.Value.ToString("F2");
		}
		if (TxtSculptAutosmooth != null && SliderSculptAutosmooth != null)
		{
			TxtSculptAutosmooth.Text = SliderSculptAutosmooth.Value.ToString("F2");
		}
		if (!_syncingSculpt)
		{
			SendSculptSettings();
		}
	}
	private void SendSculptSettings()
	{
		if (_isEngineLinked && ChkSculpt != null)
		{
			bool num = (BtnSculptSymX?.IsChecked == true);
			ToggleButton btnSculptSymY = BtnSculptSymY;
			int num2 = (num ? 1 : 0) | ((btnSculptSymY != null && btnSculptSymY.IsChecked == true) ? 2 : 0);
			ToggleButton btnSculptSymZ = BtnSculptSymZ;
			int symmetry = num2 | ((btnSculptSymZ != null && btnSculptSymZ.IsChecked == true) ? 4 : 0);
			HENGINEController controller = _controller;
			bool valueOrDefault = ChkSculpt.IsChecked == true;
			int sculptBrush = _sculptBrush;
			double radius = SliderSculptRadius?.Value ?? 0.25;
			double strength = SliderSculptStrength?.Value ?? 0.5;
			int falloff = ComboSculptFalloff?.SelectedIndex ?? 0;
			double autosmooth = SliderSculptAutosmooth?.Value ?? 0.0;
			CheckBox chkSculptFrontOnly = ChkSculptFrontOnly;
			controller.SendMessage(JsonSerializer.Serialize(new
			{
				type = "ipc_set_sculpt",
				data = new
				{
					enabled = valueOrDefault,
					brush = sculptBrush,
					radius = radius,
					strength = strength,
					falloff = falloff,
					symmetry = symmetry,
					autosmooth = autosmooth,
					front_only = (chkSculptFrontOnly == null || chkSculptFrontOnly.IsChecked != false)
				}
			}));
		}
	}
	private void OnSculptState(JsonElement root)
	{
		_syncingSculpt = true;
		try
		{
			if (root.TryGetProperty("brush", out var value))
			{
				SelectSculptBrush(value.GetInt32(), send: false);
			}
			if (root.TryGetProperty("radius", out var value2) && SliderSculptRadius != null)
			{
				SliderSculptRadius.Value = Math.Clamp(value2.GetDouble(), SliderSculptRadius.Minimum, SliderSculptRadius.Maximum);
			}
			if (root.TryGetProperty("strength", out var value3) && SliderSculptStrength != null)
			{
				SliderSculptStrength.Value = value3.GetDouble();
			}
		}
		finally
		{
			_syncingSculpt = false;
		}
		SculptSetting_Changed();
	}
	private void SculptMask_Click(object? sender, RoutedEventArgs e)
	{
		if (_isEngineLinked && sender is Button { Tag: string tag })
		{
			_controller.SendMessage(JsonSerializer.Serialize(new
			{
				type = "ipc_sculpt_mask",
				op = tag
			}));
		}
	}
	private void SliderSculptVoxel_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
	{
		if (TxtSculptVoxel != null)
		{
			TxtSculptVoxel.Text = e.NewValue.ToString("F3");
		}
	}
	private async void BtnSculptRemesh_Click(object? sender, RoutedEventArgs e)
	{
		await BakeSculptDetail("Voxel Remesh", delegate(EditableMesh m)
		{
			float edgeLength = (float)(SliderSculptVoxel?.Value ?? 0.05) * 2f;
			if (!CubeMeshPipeline.IsCleanForNative(m))
			{
				throw new InvalidOperationException("the mesh isn't a clean closed solid (try Recalculate Normals in Edit Mode)");
			}
			return new RemeshViewModel
			{
				Target = m,
				EdgeLength = edgeLength
			}.Apply() ?? throw new InvalidOperationException("remesh failed");
		});
	}
	private async void BtnSculptSubdivide_Click(object? sender, RoutedEventArgs e)
	{
		await BakeSculptDetail("Subdivide", (EditableMesh m) => ModifierStack.Subsurf(PMesh.FromTriangles(m), 1, simple: false).ToTriangles());
	}
	private async Task BakeSculptDetail(string label, Func<EditableMesh, EditableMesh> op)
	{
		SceneObject o = Active;
		if (o == null)
		{
			AppendLog("[EDITOR] Select a mesh object first");
			return;
		}
		if (_editMode)
		{
			SetEditMode(on: false);
		}
		EditableMesh src = _currentCubeMesh;
		EditableMesh result;
		try
		{
			result = await Task.Run(() => op(src));
		}
		catch (Exception ex)
		{
			AppendLog("[EDITOR] " + label + " failed: " + ex.Message);
			return;
		}
		if (result.FaceCount > 2000000)
		{
			AppendLog($"[EDITOR] {label}: result too large ({result.FaceCount} tris), skipped");
			return;
		}
		await DiscreteEdit(delegate
		{
			PolyData basePoly = PMesh.FromTriangles(result).ToPoly();
			o.BasePoly = basePoly;
			_defaultCubeMesh = result;
			_currentCubeMesh = result;
			_isSculpted = false;
			if (_modifiers.Count > 0)
			{
				AppendLog("[EDITOR] " + label + ": modifier stack baked into the mesh");
			}
			_modifiers.Clear();
			RebuildModifierUi();
			SaveActive();
			if (_isEngineLinked)
			{
				SendMeshToEngine(o.Id, result);
			}
			if (TxtVertexCount != null)
			{
				TxtVertexCount.Text = result.VertCount.ToString();
			}
			if (TxtFaceCount != null)
			{
				TxtFaceCount.Text = result.FaceCount.ToString();
			}
			AppendLog($"[EDITOR] {label}: {o.Name} now {result.VertCount} verts, {result.FaceCount} tris");
			return label;
		});
	}
	private void OnMeshSculpted(JsonElement root)
	{
		string text = root.GetProperty("entity_id").GetString();
		float[] array = (from el in root.GetProperty("verts").EnumerateArray()
			select el.GetSingle() * 2f).ToArray();
		int[] array2 = (from el in root.GetProperty("faces").EnumerateArray()
			select el.GetInt32()).ToArray();
		if (array.Length == 0 || array2.Length == 0 || array.Length % 3 != 0 || array2.Length % 3 != 0)
		{
			return;
		}
		if (text != _activeId)
		{
			SceneObject sceneObject = FindObject(text);
			if (sceneObject != null)
			{
				sceneObject.Mesh = new EditableMesh(array, array2);
				sceneObject.IsSculpted = true;
				MarkChanged("Sculpt stroke");
			}
			return;
		}
		_currentCubeMesh = new EditableMesh(array, array2);
		_isSculpted = true;
		double num = UiBridgeModelingViewModel.BridgeModel_Volume(array, array.Length / 3, array2, array2.Length / 3);
		if (TxtMeshVolume != null)
		{
			TxtMeshVolume.Text = (double.IsNaN(num) ? "n/a" : num.ToString("F3"));
		}
		AppendLog($"[EDITOR] Sculpt stroke applied to DEFAULT_CUBE: {array.Length / 3} verts, volume {num:F3}");
		MarkChanged("Sculpt stroke");
	}
	private void SendCubeMeshToEngine()
	{
		if (_activeId == null)
		{
			return;
		}
		if (!_isSculpted && SceneObject.IsIdentity(CurrentGeometry()))
		{
			SceneObject active = Active;
			if (active != null)
			{
				SendPolyToEngine(active.Id, active.ShapedCage);
				return;
			}
		}
		SendMeshToEngine(_activeId, _currentCubeMesh);
	}
	private EditorProject.GeometrySettings CurrentGeometry()
	{
		EditorProject.GeometrySettings geometrySettings = new EditorProject.GeometrySettings();
		geometrySettings.Subdivision = _meshViewModel.SubdivisionLevel;
		geometrySettings.SmoothPasses = _smoothPasses;
		geometrySettings.BooleanOp = _booleanOp.ToString();
		geometrySettings.CutterRadius = _cutterRadius;
		geometrySettings.CutterCenter = new float[3] { _cutterX, _cutterY, _cutterZ };
		geometrySettings.Remesh = _remesh;
		geometrySettings.RemeshEdge = _remeshEdge;
		geometrySettings.Modifiers = _modifiers.Select((ModifierData m) => m.Clone()).ToList();
		return geometrySettings;
	}
	private void SendPolyToEngine(string id, PolyData poly)
	{
		if (_isEngineLinked)
		{
			float[] array = new float[poly.Verts.Length];
			for (int i = 0; i < array.Length; i++)
			{
				array[i] = poly.Verts[i] * 0.5f;
			}
			_controller.SendMessage(JsonSerializer.Serialize(new
			{
				type = "ipc_set_poly",
				data = new
				{
					entity_id = id,
					verts = array,
					face_sizes = poly.FaceSizes,
					indices = poly.Indices,
					selection = poly.Selection,
					uvs = CornerUVs(poly)
				}
			}));
			AfterMeshSent(id, poly.Verts);
		}
	}
	private void SendMeshToEngine(string id, EditableMesh mesh)
	{
		if (_isEngineLinked)
		{
			float[] array = new float[mesh.Verts.Length];
			for (int i = 0; i < array.Length; i++)
			{
				array[i] = mesh.Verts[i] * 0.5f;
			}
			string json = JsonSerializer.Serialize(new
			{
				type = "ipc_set_mesh",
				data = new
				{
					entity_id = id,
					verts = array,
					faces = mesh.Faces,
					uvs = mesh.CornerUV
				}
			});
			_controller.SendMessage(json);
			AfterMeshSent(id, mesh.Verts);
		}
	}
	private void ViewLens_Changed(object? sender, NumericUpDownValueChangedEventArgs e)
	{
		if (!_applyingLens)
		{
			SendViewLens();
			MarkChanged("View Lens");
		}
	}
	private void SendViewLens()
	{
		if (_isEngineLinked && NumViewLens != null)
		{
			float num = (float)(NumViewLens.Value ?? 50m);
			float num2 = (float)(NumClipStart?.Value ?? 0.01m);
			float num3 = (float)(NumClipEnd?.Value ?? 1000m);
			_controller.SendMessage(JsonSerializer.Serialize(new
			{
				type = "ipc_set_view",
				data = new
				{
					lens = new float[3] { num, num2, num3 }
				}
			}));
		}
	}
	private void SliderFov_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
	{
		if (TxtFovVal != null)
		{
			TxtFovVal.Text = $"{(int)e.NewValue}°";
		}
		MarkChanged("Field of view");
		if (_isEngineLinked)
		{
			_controller.SendMessage(JsonSerializer.Serialize(new
			{
				type = "ipc_set_view",
				data = new
				{
					fov = (float)e.NewValue
				}
			}));
		}
	}
	private void SliderLightIntensity_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
	{
		if (TxtLightIntensity != null)
		{
			TxtLightIntensity.Text = e.NewValue.ToString("F1");
		}
		MarkChanged("Light intensity");
		if (_isEngineLinked)
		{
			_controller.SendMessage(JsonSerializer.Serialize(new
			{
				type = "ipc_set_view",
				data = new
				{
					light_intensity = SunOff ? 0f : (float)e.NewValue
				}
			}));
		}
	}
	private void RenderMode_CheckedChanged(object? sender, RoutedEventArgs e)
	{
		if (!_restoringShading)
		{
			EngineSettings.Set("viewport.lastShading", CurrentShading);
		}
		if (!_isEngineLinked)
		{
			return;
		}
		if (BtnModeShaded != null && BtnModeShaded.IsChecked == true)
		{
			_controller.SendMessage("{\"type\": \"ipc_set_render_mode\", \"mode\": 1}");
			if (TxtRenderModeName != null)
			{
				TxtRenderModeName.Text = "SHADED";
			}
			AppendLog("[EDITOR] Render Mode updated: SHADED");
		}
		else if (BtnModeMaterial != null && BtnModeMaterial.IsChecked == true)
		{
			_controller.SendMessage("{\"type\": \"ipc_set_render_mode\", \"mode\": 2}");
			if (TxtRenderModeName != null)
			{
				TxtRenderModeName.Text = "MATERIAL";
			}
			AppendLog("[EDITOR] Render Mode updated: MATERIAL");
		}
		else if (BtnModeUnshaded != null && BtnModeUnshaded.IsChecked == true)
		{
			_controller.SendMessage("{\"type\": \"ipc_set_render_mode\", \"mode\": 3}");
			if (TxtRenderModeName != null)
			{
				TxtRenderModeName.Text = "UNSHADED";
			}
			AppendLog("[EDITOR] Render Mode updated: UNSHADED");
		}
		else if (BtnModeRendered != null && BtnModeRendered.IsChecked == true)
		{
			_controller.SendMessage("{\"type\": \"ipc_set_render_mode\", \"mode\": 4}");
			string text = ((EngineSettings.GetString("render.engine", "aetheris") == "volcane") ? "Volcane" : "Aetheris");
			AppendLog("[EDITOR] Render Mode updated: RENDERED (" + text + " path tracer; refines while the view is still)");
		}
	}
	private void XRay_CheckedChanged(object? sender, RoutedEventArgs e)
	{
		if (_isEngineLinked)
		{
			bool flag = (BtnXRay?.IsChecked == true);
			_controller.SendMessage("{\"type\": \"ipc_set_xray\", \"enabled\": " + flag.ToString().ToLower() + "}");
			AppendLog("[EDITOR] X-Ray Mode: " + (flag ? "ENABLED" : "DISABLED"));
		}
	}
	private void GizmoMode_CheckedChanged(object? sender, RoutedEventArgs e)
	{
		if (_isEngineLinked && !_isUpdatingSelectionSilently)
		{
			if (RadSelect != null && RadSelect.IsChecked == true)
			{
				_currentGizmoMode = "none";
				_isGizmoModeActive = false;
				_controller.SendMessage("{\"type\": \"ipc_gizmo_mode\", \"mode\": \"none\"}");
				AppendLog("[EDITOR] Gizmo Mode: SELECT (None)");
			}
			else if (RadTranslate != null && RadTranslate.IsChecked == true)
			{
				_currentGizmoMode = "move";
				_isGizmoModeActive = true;
				_controller.SendMessage("{\"type\": \"ipc_gizmo_mode\", \"mode\": \"move\"}");
				AppendLog("[EDITOR] Gizmo Mode: MOVE - Press X/Y/Z to constrain axis");
			}
			else if (RadRotate != null && RadRotate.IsChecked == true)
			{
				_currentGizmoMode = "rotate";
				_isGizmoModeActive = true;
				_controller.SendMessage("{\"type\": \"ipc_gizmo_mode\", \"mode\": \"rotate\"}");
				AppendLog("[EDITOR] Gizmo Mode: ROTATE - Press X/Y/Z to constrain axis");
			}
			else if (RadScale != null && RadScale.IsChecked == true)
			{
				_currentGizmoMode = "scale";
				_isGizmoModeActive = true;
				_controller.SendMessage("{\"type\": \"ipc_gizmo_mode\", \"mode\": \"scale\"}");
				AppendLog("[EDITOR] Gizmo Mode: SCALE - Press X/Y/Z to constrain axis");
			}
		}
	}
	private void PresetView_Click(object? sender, RoutedEventArgs e)
	{
		if (_isEngineLinked && sender is Control { Tag: string tag } && int.TryParse(tag, out var result))
		{
			_controller.SendMessage($"{{\"type\": \"ipc_set_view_preset\", \"preset\": {result}}}");
			AppendLog("[EDITOR] Viewpoint preset (HUD): " + result switch
			{
				1 => "FRONT", 
				2 => "BACK", 
				3 => "TOP", 
				4 => "BOTTOM", 
				5 => "RIGHT", 
				6 => "LEFT", 
				_ => "UNKNOWN", 
			});
		}
	}
	private async void BtnDracoCompress_Click(object? sender, RoutedEventArgs e)
	{
		AppendLog("[EDITOR] Triggering Google Draco buffer compression natively...");
		DracoStatsPanel.IsVisible = true;
		await Task.Run(delegate
		{
			float[] vertices = new float[12]
			{
				-1f, -1f, 1f, 1f, -1f, 1f, 1f, 1f, 1f, -1f,
				1f, 1f
			};
			byte[] value = new byte[1024];
			GCHandle gCHandle = GCHandle.Alloc(vertices, GCHandleType.Pinned);
			GCHandle gCHandle2 = GCHandle.Alloc(value, GCHandleType.Pinned);
			try
			{
				int compressedBytes = MathNativeMethods.BridgeMath_DracoCompress(gCHandle.AddrOfPinnedObject(), 4, gCHandle2.AddrOfPinnedObject());
				Avalonia.Threading.Dispatcher.UIThread.Post(delegate
				{
					if (compressedBytes <= 0)
					{
						DracoBytesText.Text = "unavailable";
						DracoSavingText.Text = "Draco not linked in HENGINEBridge.dll";
						AppendLog("[EDITOR] Draco compression unavailable: native BridgeMath_DracoCompress is a stub (returned 0 bytes)");
					}
					else
					{
						int num = vertices.Length * 4;
						DracoBytesText.Text = $"{compressedBytes} bytes";
						DracoSavingText.Text = $"{100.0 * (double)(num - compressedBytes) / (double)num:F1}% saved";
						AppendLog($"[EDITOR] Draco compressed {num} raw bytes into {compressedBytes} bytes");
					}
				});
			}
			catch (Exception ex)
			{
				Exception ex2 = ex;
				Exception ex3 = ex2;
				Avalonia.Threading.Dispatcher.UIThread.Post(delegate
				{
					AppendLog("[EDITOR] Draco interop failed: " + ex3.Message);
				});
			}
			finally
			{
				gCHandle.Free();
				gCHandle2.Free();
			}
		});
	}
	private async void BtnCgalConvexHull_Click(object? sender, RoutedEventArgs e)
	{
		EditableMesh mesh = _currentCubeMesh;
		AppendLog($"[EDITOR] Computing convex hull of DEFAULT_CUBE ({mesh.VertCount} verts) with Manifold QuickHull...");
		CgalStatsPanel.IsVisible = true;
		var (value, editableMesh) = await Task.Run(delegate
		{
			nint out_verts;
			int out_vcount;
			nint out_faces;
			int out_fcount;
			int num = UiBridgeModelingViewModel.BridgeModel_ConvexHull(mesh.Verts, mesh.VertCount, out out_verts, out out_vcount, out out_faces, out out_fcount);
			return (st: num, (num == 0) ? UiBridgeModelingViewModel.TakeMesh(out_verts, out_vcount, out_faces, out_fcount) : null);
		});
		if (editableMesh == null)
		{
			CgalHullVertsText.Text = $"failed (status {value})";
			AppendLog($"[EDITOR] Convex hull failed with Manifold status {value}");
		}
		else
		{
			CgalHullVertsText.Text = $"{editableMesh.VertCount} vertices, {editableMesh.FaceCount} faces";
			AppendLog($"[EDITOR] Convex hull of {mesh.VertCount} points: {editableMesh.VertCount} verts, {editableMesh.FaceCount} faces (Manifold QuickHull)");
		}
	}
	private void ApplyPlatformCaptionLayout()
	{
		if (OperatingSystem.IsMacOS())
		{
			CaptionButtonsSpace.IsVisible = false;
			TitleBarLogoStack.Margin = new Thickness(78.0, 0.0, 8.0, 0.0);
		}
	}
}
