using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;

namespace HENGINE;

/// <summary>
/// HIDE's code editor in the Engine: hosts the IDE's native C++ Direct2D editor core (HIDEEditorCore.dll)
/// as a child window, the same way the IDE does (HIDE/desktop/Editor/NativeEditorHost.cs, trimmed to what the
/// GAME Mode script editor needs). Native callbacks arrive on the Win32 thread and are marshalled to the UI thread.
/// When the DLL is missing (Linux / macOS, or a build without it) IsNative is false and the Engine shows CodeEditor.
/// </summary>
public sealed class NativeCodeEditor : NativeControlHost
{
    private const string Dll = "HIDEEditorCore.dll";
    public const int LanguageCFamily = 1;   // HIDE LanguageService: C / C++ / C# (and Java) -> 1

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void TextChangedCallback(IntPtr user);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void CaretMovedCallback(IntPtr user, int line, int col);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int KeyFilterCallback(IntPtr user, int virtualKey, int shift, int ctrl, int alt);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ZoomCallback(IntPtr user, int steps);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetZoomCallback(IntPtr h, ZoomCallback? cb, IntPtr user);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr Editor_Create(IntPtr parent, int x, int y, int w, int h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_Destroy(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_Resize(IntPtr h, int w, int height);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr Editor_GetHwnd(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] private static extern void Editor_SetText(IntPtr h, string text, int length);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int Editor_GetTextLength(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] private static extern int Editor_GetText(IntPtr h, StringBuilder buffer, int bufLen);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] private static extern void Editor_SetFont(IntPtr h, string family, float sizePt);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)] private static extern int Editor_AddFontFile(string path);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetLineHeight(IntPtr h, float px);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetTheme(IntPtr h, uint bg, uint fg, uint lnFg, uint lnBg, uint sel, uint caret);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetLanguage(IntPtr h, int languageId);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetGutterWidth(IntPtr h, int px);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetScrollPixelsPerNotch(IntPtr h, double px);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetIndentGuidesEnabled(IntPtr h, int enabled);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetIndentSize(IntPtr h, int spaces);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_Focus(IntPtr h);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetTextChangedCallback(IntPtr h, TextChangedCallback? cb, IntPtr user);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetCaretMovedCallback(IntPtr h, CaretMovedCallback? cb, IntPtr user);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void Editor_SetKeyFilterCallback(IntPtr h, KeyFilterCallback? cb, IntPtr user);

    private IntPtr _handle;
    private string _pendingText = "";
    private TextChangedCallback? _textCb;   // delegates must stay referenced while native code can call them
    private CaretMovedCallback? _caretCb;
    private KeyFilterCallback? _keyCb;
    private ZoomCallback? _zoomCb;
    private bool _settingText;

    // ── text zoom: Ctrl+wheel / Ctrl+Up / Ctrl+Down / Ctrl+0 in the editor. Its own size, separate from the window's
    //    Ctrl+= / Ctrl+- UI scale (that one scales the whole window, this only the code). ──
    public const float DefaultFontPt = 5.25f, MinFontPt = 2f, MaxFontPt = 21f;   // 100% = the old 50%; zoom 40% - 400%
    private float _fontPt = DefaultFontPt;
    /// <summary>The code's font size in points; raised after every zoom so the host can remember it.</summary>
    public event Action<float>? FontSizeChanged;

    public float FontSizePt
    {
        get => _fontPt;
        set
        {
            float v = Math.Clamp(value, MinFontPt, MaxFontPt);
            if (Math.Abs(v - _fontPt) < 0.01f) return;
            _fontPt = v;
            ApplyFontSize();
            FontSizeChanged?.Invoke(_fontPt);
        }
    }

    public void Zoom(int steps) => FontSizePt = DefaultFontPt * (float)Math.Round(_fontPt / DefaultFontPt + steps * 0.1f, 1);   // 10% steps
    public void ResetZoom() => FontSizePt = DefaultFontPt;

    private void ApplyFontSize()
    {
        if (_handle == IntPtr.Zero) return;
        Editor_SetLineHeight(_handle, (float)Math.Round(_fontPt * 1.85));
        Editor_SetFont(_handle, FontFamily(), _fontPt);
    }

    public bool IsNative => _handle != IntPtr.Zero;
    /// <summary>Why the native editor could not load (null when it did, or before it was created).</summary>
    public string? LoadError { get; private set; }
    /// <summary>Raised once the native window was created or failed (IsNative tells which).</summary>
    public event Action? Loaded;

    /// <summary>The user edited the text (not raised for Text set from code).</summary>
    public event Action? TextChanged;
    /// <summary>1-based line and column.</summary>
    public event Action<int, int>? CaretMoved;
    /// <summary>A key the native window got first: (virtual key, shift, ctrl, alt); true consumes it. The native child
    /// window swallows keys, so editor-level shortcuts (Ctrl+Enter apply, Ctrl+S save) are routed back through this.</summary>
    public event Func<int, bool, bool, bool, bool>? KeyFilter;

    public static bool DllPresent => OperatingSystem.IsWindows() && File.Exists(Path.Combine(AppContext.BaseDirectory, Dll));

    public string Text
    {
        get
        {
            if (_handle == IntPtr.Zero) return _pendingText;
            int len = Editor_GetTextLength(_handle);
            if (len <= 0) return "";
            var sb = new StringBuilder(len + 1);
            Editor_GetText(_handle, sb, len + 1);
            return sb.ToString();
        }
        set
        {
            _pendingText = value ?? "";
            if (_handle == IntPtr.Zero) return;
            _settingText = true;
            try { Editor_SetText(_handle, _pendingText, _pendingText.Length); }
            finally { _settingText = false; }
        }
    }

    public void FocusEditor() { if (_handle != IntPtr.Zero) Editor_Focus(_handle); }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        double scale = (VisualRoot as TopLevel)?.RenderScaling ?? 1.0;
        int w = Math.Max(1, (int)((Bounds.Width > 0 ? Bounds.Width : 600) * scale));
        int h = Math.Max(1, (int)((Bounds.Height > 0 ? Bounds.Height : 400) * scale));
        try
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The native editor core is Windows only.");
            _handle = Editor_Create(parent.Handle, 0, 0, w, h);
            if (_handle == IntPtr.Zero) throw new InvalidOperationException("Editor_Create returned a null handle.");

            ApplyDefaults();
            Editor_SetLanguage(_handle, LanguageCFamily);
            Editor_SetText(_handle, _pendingText, _pendingText.Length);

            _textCb = _ => { if (!_settingText) Dispatcher.UIThread.Post(() => TextChanged?.Invoke()); };
            _caretCb = (_, line, col) => Dispatcher.UIThread.Post(() => CaretMoved?.Invoke(line + 1, col + 1));
            _keyCb = (_, vk, shift, ctrl, alt) =>
            {
                // Ctrl+Down zooms in, Ctrl+Up out; Ctrl+0 resets (VK_UP 0x26, VK_DOWN 0x28, '0' 0x30 / numpad 0x60)
                if (ctrl != 0 && shift == 0 && alt == 0 && vk is 0x26 or 0x28 or 0x30 or 0x60)
                {
                    Dispatcher.UIThread.Post(() => { if (vk == 0x26) Zoom(-1); else if (vk == 0x28) Zoom(1); else ResetZoom(); });
                    return 1;
                }
                return KeyFilter?.Invoke(vk, shift != 0, ctrl != 0, alt != 0) == true ? 1 : 0;
            };
            _zoomCb = (_, steps) => Dispatcher.UIThread.Post(() => Zoom(steps));
            try { Editor_SetZoomCallback(_handle, _zoomCb, IntPtr.Zero); } catch (EntryPointNotFoundException) { }   // an older core: Ctrl+wheel scrolls
            Editor_SetTextChangedCallback(_handle, _textCb, IntPtr.Zero);
            Editor_SetCaretMovedCallback(_handle, _caretCb, IntPtr.Zero);
            Editor_SetKeyFilterCallback(_handle, _keyCb, IntPtr.Zero);

            Dispatcher.UIThread.Post(() => Loaded?.Invoke());
            return new PlatformHandle(Editor_GetHwnd(_handle), "HWND");
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException
                                       or InvalidOperationException or PlatformNotSupportedException)
        {
            _handle = IntPtr.Zero;
            LoadError = ex.Message;
            Dispatcher.UIThread.Post(() => Loaded?.Invoke());
            return base.CreateNativeControlCore(parent);
        }
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        if (_handle != IntPtr.Zero)
        {
            try { _pendingText = Text; } catch { }   // a re-created window (hidden / re-parented) starts where it left off
            Editor_SetTextChangedCallback(_handle, null, IntPtr.Zero);
            Editor_SetCaretMovedCallback(_handle, null, IntPtr.Zero);
            Editor_SetKeyFilterCallback(_handle, null, IntPtr.Zero);
            try { Editor_SetZoomCallback(_handle, null, IntPtr.Zero); } catch (EntryPointNotFoundException) { }
            Editor_Destroy(_handle);
            _handle = IntPtr.Zero;
            return;
        }
        base.DestroyNativeControlCore(control);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (_handle == IntPtr.Zero) return;
        double scale = (VisualRoot as TopLevel)?.RenderScaling ?? 1.0;
        Editor_Resize(_handle, Math.Max(1, (int)(e.NewSize.Width * scale)), Math.Max(1, (int)(e.NewSize.Height * scale)));
    }

    private static bool _fontsRegistered;

    // the IDE's bundled fonts (resources/fonts, real files: DirectWrite loads them by path), once per process
    private static void RegisterBundledFonts()
    {
        if (_fontsRegistered) return;
        _fontsRegistered = true;
        try
        {
            string dir = Path.Combine(AppContext.BaseDirectory, "resources", "fonts");
            if (!Directory.Exists(dir)) return;
            foreach (var f in Directory.EnumerateFiles(dir).Where(f => f.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".otf", StringComparison.OrdinalIgnoreCase)))
                Editor_AddFontFile(f);
        }
        catch { /* system fonts then */ }
    }

    private static string FontFamily()
    {
        foreach (var name in new[] { "Clear Sans", "Cascadia Code", "Cascadia Mono", "Consolas" })
        {
            if (name == "Clear Sans" && !File.Exists(Path.Combine(AppContext.BaseDirectory, "resources", "fonts", "ClearSans-Regular.ttf"))) continue;
            return name;
        }
        return "Consolas";
    }

    private void ApplyDefaults()
    {
        // 0xAARRGGBB: HIDE's dark editor (NativeEditorHost.ApplyTheme), caret in the Engine's gold
        Editor_SetTheme(_handle, 0xFF1F1F1F, 0xFFD0D0D5, 0xFF858585, 0xFF1A1A1A, 0x882D5B8A, 0xFFFFC94A);
        RegisterBundledFonts();
        ApplyFontSize();
        Editor_SetGutterWidth(_handle, 52);
        Editor_SetScrollPixelsPerNotch(_handle, 60.0);
        Editor_SetIndentGuidesEnabled(_handle, 1);
        Editor_SetIndentSize(_handle, 4);
    }
}
