using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace HENGINE
{
    /// <summary>
    /// High-performance 3D viewport on Linux and macOS: maps HENGINECore's double-buffered RGBA8 shared-memory
    /// ring buffer ("HZVP") with zero-copy pointer blits directly into a WriteableBitmap, synchronized to
    /// Avalonia's native compositor vsync via TopLevel.RequestAnimationFrame, and coalesces high-rate pointer
    /// moves so camera orbit/pan/drag stays silky smooth at 60-240 Hz.
    ///
    /// Shared file: 32-byte header ("HZVP", uint32 frame counter, width, height, slot, 0), then two RGBA frames
    /// of width*height*4 bytes; `slot` names the one holding the latest complete frame.
    /// </summary>
    public sealed class OffscreenViewport : Control
    {
        readonly Action<string> _send;
        MemoryMappedFile? _map;
        MemoryMappedViewAccessor? _view;
        long _capacity;
        uint _lastSeq;
        WriteableBitmap? _bmp;
        MouseButtons _held;
        bool _running;
        TopLevel? _topLevel;

        // Coalesce high-frequency pointer moves (e.g., 500-1000 Hz mice/touchpads) so stdin IPC never backs up
        bool _hasPendingMove;
        Point _pendingMovePos;
        KeyModifiers _pendingMoveMods;
        long _lastMoveTicks;

        static readonly IBrush BackgroundBrush = new SolidColorBrush(Color.Parse("#0A0A0F"));

        [Flags] enum MouseButtons { None = 0, Left = 1, Right = 2, Middle = 0x10 }

        public string SharedPath { get; }

        public OffscreenViewport(Action<string> send)
        {
            _send = send;
            Focusable = true;
            ClipToBounds = true;
            // The frame is drawn 1:1 in device pixels; HighQuality made Skia rebuild mipmaps for every new frame.
            RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.LowQuality);
            SharedPath = Path.Combine(Path.GetTempPath(), $"hengine_viewport_{Environment.ProcessId}.bin");
            try { using (File.Create(SharedPath)) { } } catch (IOException) { }
        }

        public void Start()
        {
            if (_running) return;
            _running = true;
            _topLevel = TopLevel.GetTopLevel(this);
            ScheduleNextFrame();
        }

        void ScheduleNextFrame()
        {
            if (!_running) return;
            _topLevel ??= TopLevel.GetTopLevel(this);
            if (_topLevel != null)
                _topLevel.RequestAnimationFrame(_ => OnAnimationFrame());
            else
                Avalonia.Threading.DispatcherTimer.RunOnce(OnAnimationFrame, TimeSpan.FromMilliseconds(16));
        }

        void OnAnimationFrame()
        {
            if (!_running) return;
            FlushPendingMove();
            Poll();
            ScheduleNextFrame();
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromVisualTree(e);
            _running = false;
            _topLevel = null;
            _view?.Dispose(); _map?.Dispose();
            _view = null; _map = null;
            _bmp?.Dispose(); _bmp = null;
            try { File.Delete(SharedPath); } catch { }
        }

        bool EnsureMapping(long minNeeded)
        {
            if (_view != null && _capacity >= minNeeded) return true;
            long len = new FileInfo(SharedPath).Length;
            if (len < Math.Max(32L, minNeeded)) return false;
            _view?.Dispose(); _map?.Dispose();
            _view = null; _map = null;
            var fs = new FileStream(SharedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            _map = MemoryMappedFile.CreateFromFile(fs, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, false);
            _view = _map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            _capacity = len;
            return _capacity >= minNeeded;
        }

        // ── frames (zero-copy direct pointer transfer from mmap -> WriteableBitmap) ──
        unsafe void Poll()
        {
            try
            {
                if (_view == null && !EnsureMapping(32)) return;

                byte* basePtr = null;
                _view!.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
                if (basePtr == null) return;
                try
                {
                    uint* hdr = (uint*)basePtr;
                    if (Volatile.Read(ref hdr[0]) != 0x5056_5A48u) return;   // "HZVP"
                    uint seq = Volatile.Read(ref hdr[1]);
                    if (seq == _lastSeq) return;
                    Thread.MemoryBarrier();
                    int w = (int)hdr[2], h = (int)hdr[3], slot = (int)hdr[4];
                    if (w <= 0 || h <= 0 || (uint)slot > 2u) return;
                    long bytes = (long)w * h * 4L;
                    long offset = 32L + slot * bytes;
                    if (offset + bytes > _capacity)
                    {
                        // Viewport grew: release pointer and remap the expanded shared file
                        _view.SafeMemoryMappedViewHandle.ReleasePointer();
                        basePtr = null;
                        if (!EnsureMapping(offset + bytes)) return;
                        _view!.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
                        if (basePtr == null) return;
                        hdr = (uint*)basePtr;
                        seq = Volatile.Read(ref hdr[1]);
                        w = (int)hdr[2]; h = (int)hdr[3]; slot = (int)hdr[4];
                        bytes = (long)w * h * 4L;
                        offset = 32L + slot * bytes;
                        if (w <= 0 || h <= 0 || (uint)slot > 2u || offset + bytes > _capacity) return;
                    }

                    _lastSeq = seq;
                    if (_bmp == null || _bmp.PixelSize.Width != w || _bmp.PixelSize.Height != h)
                    {
                        _bmp?.Dispose();
                        _bmp = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Opaque);
                    }
                    long t0 = Stopwatch.GetTimestamp();
                    using (var fb = _bmp.Lock())
                        CopyRows(basePtr + offset, (byte*)fb.Address, w * 4, fb.RowBytes, h);
                    InvalidateVisual();
                    PerfSample(seq, Stopwatch.GetTimestamp() - t0);
                }
                finally
                {
                    if (basePtr != null) _view?.SafeMemoryMappedViewHandle.ReleasePointer();
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // Frame copy spread over the CPU cores in row bands (a 1440p frame is ~15 MB); small frames stay on one thread.
        static unsafe void CopyRows(byte* src, byte* dst, int srcRow, int dstRow, int h)
        {
            long total = (long)srcRow * h;
            int bands = total < (1 << 21) ? 1 : Math.Clamp(Environment.ProcessorCount / 2, 1, 8);
            if (bands == 1 || srcRow != dstRow)
            {
                if (srcRow == dstRow) { Buffer.MemoryCopy(src, dst, total, total); return; }
                for (int y = 0; y < h; y++) Buffer.MemoryCopy(src + (long)y * srcRow, dst + (long)y * dstRow, dstRow, Math.Min(srcRow, dstRow));
                return;
            }
            long s = (long)src, d = (long)dst;
            System.Threading.Tasks.Parallel.For(0, bands, b =>
            {
                int y0 = h * b / bands, y1 = h * (b + 1) / bands;
                long n = (long)(y1 - y0) * srcRow;
                Buffer.MemoryCopy((byte*)(s + (long)y0 * srcRow), (byte*)(d + (long)y0 * srcRow), n, n);
            });
        }

        // HENGINE_PERF=1: every 2 s, frames shown, frames the engine produced, and the average copy time
        static readonly bool Perf = Environment.GetEnvironmentVariable("HENGINE_PERF") == "1";
        long _perfStart, _perfCopyTicks; int _perfShown; uint _perfSeq0;
        void PerfSample(uint seq, long copyTicks)
        {
            if (!Perf) return;
            long now = Stopwatch.GetTimestamp();
            if (_perfStart == 0) { _perfStart = now; _perfSeq0 = seq; }
            _perfShown++;
            _perfCopyTicks += copyTicks;
            double secs = (now - _perfStart) / (double)Stopwatch.Frequency;
            if (secs < 2) return;
            Console.Error.WriteLine($"[perf] viewport shown {_perfShown / secs:F1} fps, engine {(seq - _perfSeq0) / secs:F1} fps, copy {_perfCopyTicks * 1000.0 / Stopwatch.Frequency / _perfShown:F2} ms");
            _perfStart = now; _perfSeq0 = seq; _perfShown = 0; _perfCopyTicks = 0;
        }

        public override void Render(DrawingContext ctx)
        {
            if (_bmp != null)
                ctx.DrawImage(_bmp, new Rect(0, 0, _bmp.PixelSize.Width, _bmp.PixelSize.Height), new Rect(Bounds.Size));
            else
                ctx.FillRectangle(BackgroundBrush, new Rect(Bounds.Size));
        }

        // ── input → Win32-style messages ──
        double Scale => (_topLevel ?? TopLevel.GetTopLevel(this))?.RenderScaling ?? 1.0;

        void Send(int msg, long wparam, Point p, KeyModifiers mods, bool withPos = true)
        {
            int x = (int)Math.Round(p.X * Scale), y = (int)Math.Round(p.Y * Scale);
            long lparam = ((long)(y & 0xFFFF) << 16) | (uint)(x & 0xFFFF);
            var keys = new List<int>(3);
            if (mods.HasFlag(KeyModifiers.Shift)) keys.Add(0x10);
            if (mods.HasFlag(KeyModifiers.Control) || mods.HasFlag(KeyModifiers.Meta)) keys.Add(0x11);   // Cmd acts as Ctrl on macOS
            if (mods.HasFlag(KeyModifiers.Alt)) keys.Add(0x12);
            bool inside = p.X >= 0 && p.Y >= 0 && p.X < Bounds.Width && p.Y < Bounds.Height;
            object data = withPos ? new { msg, wparam, lparam, keys, x, y, inside } : new { msg, wparam, lparam, keys };
            _send(JsonSerializer.Serialize(new { type = "ipc_vp_input", data }));
        }

        void FlushPendingMove()
        {
            if (!_hasPendingMove) return;
            _hasPendingMove = false;
            _lastMoveTicks = Stopwatch.GetTimestamp();
            Send(0x0200, Flags(_pendingMoveMods), _pendingMovePos, _pendingMoveMods);
        }

        long Flags(KeyModifiers mods)
        {
            long f = (long)_held;
            if (mods.HasFlag(KeyModifiers.Shift)) f |= 0x4;
            if (mods.HasFlag(KeyModifiers.Control) || mods.HasFlag(KeyModifiers.Meta)) f |= 0x8;
            return f;
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            FlushPendingMove();
            Focus();
            var pt = e.GetCurrentPoint(this);
            var (button, msg) = pt.Properties.PointerUpdateKind switch
            {
                PointerUpdateKind.LeftButtonPressed => (MouseButtons.Left, 0x0201),
                PointerUpdateKind.RightButtonPressed => (MouseButtons.Right, 0x0204),
                PointerUpdateKind.MiddleButtonPressed => (MouseButtons.Middle, 0x0207),
                _ => (MouseButtons.None, 0),
            };
            if (msg == 0) return;
            if (msg == 0x0201 && e.ClickCount == 2) msg = 0x0203;   // WM_LBUTTONDBLCLK
            _held |= button;
            e.Pointer.Capture(this);
            Send(msg, Flags(e.KeyModifiers), pt.Position, e.KeyModifiers);
            e.Handled = true;
        }

        protected override void OnPointerReleased(PointerReleasedEventArgs e)
        {
            base.OnPointerReleased(e);
            FlushPendingMove();
            var pt = e.GetCurrentPoint(this);
            var (button, msg) = pt.Properties.PointerUpdateKind switch
            {
                PointerUpdateKind.LeftButtonReleased => (MouseButtons.Left, 0x0202),
                PointerUpdateKind.RightButtonReleased => (MouseButtons.Right, 0x0205),
                PointerUpdateKind.MiddleButtonReleased => (MouseButtons.Middle, 0x0208),
                _ => (MouseButtons.None, 0),
            };
            if (msg == 0) return;
            _held &= ~button;
            if (_held == MouseButtons.None) e.Pointer.Capture(null);
            Send(msg, Flags(e.KeyModifiers), pt.Position, e.KeyModifiers);
            e.Handled = true;
        }

        protected override void OnPointerMoved(PointerEventArgs e)
        {
            base.OnPointerMoved(e);
            _pendingMovePos = e.GetPosition(this);
            _pendingMoveMods = e.KeyModifiers;
            _hasPendingMove = true;
            // Send immediately if >= 4ms elapsed (~250 Hz cap); otherwise coalesce until next compositor frame
            long now = Stopwatch.GetTimestamp();
            if ((now - _lastMoveTicks) * 1000.0 / Stopwatch.Frequency >= 4.0)
                FlushPendingMove();
        }

        protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
        {
            base.OnPointerWheelChanged(e);
            FlushPendingMove();
            long delta = (long)Math.Round(e.Delta.Y * 120) & 0xFFFF;
            Send(0x020A, (delta << 16) | Flags(e.KeyModifiers), e.GetPosition(this), e.KeyModifiers);
            if (e.Delta.X != 0) Send(0x020E, ((long)Math.Round(e.Delta.X * 120) & 0xFFFF) << 16 | Flags(e.KeyModifiers), e.GetPosition(this), e.KeyModifiers);   // sideways two-finger scroll
            e.Handled = true;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            FlushPendingMove();
            int vk = VirtualKey(e.Key);
            if (vk == 0 || vk is 0x10 or 0x11 or 0x12) return;
            bool alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
            Send(alt ? 0x0104 : 0x0100, vk, default, e.KeyModifiers, withPos: false);
            e.Handled = true;
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            base.OnKeyUp(e);
            int vk = VirtualKey(e.Key);
            if (vk == 0) return;
            Send(0x0101, vk, default, e.KeyModifiers, withPos: false);
        }

        // Avalonia key -> Windows virtual-key code (what the engine's keymap is written against)
        static int VirtualKey(Key k)
        {
            if (k is >= Key.A and <= Key.Z) return 0x41 + (k - Key.A);
            if (k is >= Key.D0 and <= Key.D9) return 0x30 + (k - Key.D0);
            if (k is >= Key.NumPad0 and <= Key.NumPad9) return 0x60 + (k - Key.NumPad0);
            if (k is >= Key.F1 and <= Key.F12) return 0x70 + (k - Key.F1);
            return k switch
            {
                Key.Escape => 0x1B, Key.Enter => 0x0D, Key.Space => 0x20, Key.Back => 0x08, Key.Delete => 0x2E, Key.Tab => 0x09,
                Key.OemPeriod => 0xBE, Key.OemMinus => 0xBD, Key.OemPlus => 0xBB, Key.OemComma => 0xBC,
                Key.Decimal => 0x6E, Key.Subtract => 0x6D, Key.Add => 0x6B, Key.Multiply => 0x6A, Key.Divide => 0x6F,
                Key.OemOpenBrackets => 0xDB, Key.OemCloseBrackets => 0xDD,
                Key.Left => 0x25, Key.Up => 0x26, Key.Right => 0x27, Key.Down => 0x28,
                Key.Home => 0x24, Key.End => 0x23, Key.PageUp => 0x21, Key.PageDown => 0x22,
                Key.LeftShift or Key.RightShift => 0x10, Key.LeftCtrl or Key.RightCtrl => 0x11, Key.LeftAlt or Key.RightAlt => 0x12,
                _ => 0,
            };
        }
    }
}
