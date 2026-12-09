using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;

namespace HENGINE
{
    /// <summary>
    /// Win32 child window that hosts the native BGFX/GLFW renderer. Avalonia equivalent of WPF's
    /// HwndHost: subclasses NativeControlHost and overrides CreateNativeControlCore/
    /// DestroyNativeControlCore. On Windows, parent.Handle is still a raw Win32 HWND, so the
    /// CreateWindowEx logic carries over unchanged from the WPF source.
    ///
    /// Rendering itself is NOT done in-process here: the real HWND this class creates is handed to
    /// the out-of-process engine (HENGINECore.exe) via HENGINEController.SendMessage's
    /// "ipc_attach_viewport" message (see ThreeDEditorWindow.AttachToEngine, which polls Hwnd until
    /// it's non-zero) - the engine subprocess renders directly into that HWND, not this process.
    /// Resize is likewise forwarded over IPC ("ipc_resize_viewport" - see SendResizeToEngine), not
    /// via a direct in-process bridge call, so there is exactly one renderer per HWND.
    ///
    /// (The WPF source also had a second, parallel HwndHost - Bridge/UiBridgeViewportView.xaml.cs -
    /// with real BridgeViewport_* P/Invoke calls into HENGINEBridge.dll and its own render thread,
    /// but it built its window with "IntPtr hwnd = IntPtr.Zero; // Mock HWND creation" and was never
    /// actually wired into ThreeDEditorWindow.xaml - dead/unused code there too, not a second
    /// intended rendering path. Left unported for that reason.)
    /// </summary>
    public class ViewportHost : NativeControlHost
    {
        public IntPtr Hwnd { get; private set; }

        protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
        {
            // Linux / macOS use OffscreenViewport instead; never touch user32 there
            if (!OperatingSystem.IsWindows()) return base.CreateNativeControlCore(parent);
            // WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS
            // Own window class with the viewport's dark background instead of "static": while the window grows, the host is
            // resized at once but the engine's window (another process) follows a moment later, and the uncovered strip was
            // painted by "static" in the light system colour - the one-frame flicker on window resize.
            Hwnd = CreateWindowEx(
                0,
                EnsureHostClass(),
                "",
                WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS,
                0, 0, 1, 1,
                parent.Handle,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero);

            return new PlatformHandle(Hwnd, "HWND");
        }

        protected override void DestroyNativeControlCore(IPlatformHandle control)
        {
            if (!OperatingSystem.IsWindows()) { base.DestroyNativeControlCore(control); return; }
            DestroyWindow(control.Handle);
            Hwnd = IntPtr.Zero;
        }

        private const string HostClass = "HENGINEViewportHost";
        private static bool _classRegistered;

        private static string EnsureHostClass()
        {
            if (_classRegistered) return HostClass;
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                style = 0,                                           // no CS_HREDRAW / CS_VREDRAW: no full repaint per resize
                lpfnWndProc = GetProcAddress(GetModuleHandle("user32.dll"), "DefWindowProcW"),
                hInstance = GetModuleHandle(null),
                hbrBackground = CreateSolidBrush(0x001E1E1E),         // COLORREF 0x00BBGGRR: #1E1E1E, the engine window's own colour
                lpszClassName = HostClass,
            };
            _classRegistered = RegisterClassEx(ref wc) != 0 || Marshal.GetLastWin32Error() == 1410;   // 1410: already registered
            return _classRegistered ? HostClass : "static";
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public uint cbSize;
            public uint style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string? lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr GetProcAddress(IntPtr module, string name);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateSolidBrush(uint colorref);

        [DllImport("user32.dll", EntryPoint = "CreateWindowEx", CharSet = CharSet.Unicode)]
        internal static extern IntPtr CreateWindowEx(
            int    dwExStyle,
            string lpszClassName,
            string lpszWindowName,
            int    style,
            int x, int y, int width, int height,
            IntPtr hwndParent,
            IntPtr hMenu,
            IntPtr hInst,
            IntPtr lpvParam);

        [DllImport("user32.dll", EntryPoint = "DestroyWindow", CharSet = CharSet.Unicode)]
        internal static extern bool DestroyWindow(IntPtr hwnd);

        internal const int WS_CHILD        = 0x40000000;
        internal const int WS_VISIBLE      = 0x10000000;
        internal const int WS_CLIPCHILDREN = 0x02000000;
        internal const int WS_CLIPSIBLINGS = 0x04000000;
    }
}
