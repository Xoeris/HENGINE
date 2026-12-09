using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // Layered painting file (.hzpaint): a zip with manifest.json plus one deflated raw layer per entry
    // (premultiplied RGBA8, exactly the engine's own pixels, so save/load is lossless - a PNG round trip
    // would lose precision in low-alpha areas).
    public static class PaintDocument
    {
        public const string Extension = ".hzpaint";
        public const int CurrentVersion = 1;

        sealed class Manifest
        {
            public int Version { get; set; } = CurrentVersion;
            public int Width { get; set; }
            public int Height { get; set; }
            public int Active { get; set; }
            public List<LayerEntry> Layers { get; set; } = new();
        }

        sealed class LayerEntry
        {
            public string Name { get; set; } = "";
            public float Opacity { get; set; } = 1;
            public bool Visible { get; set; } = true;
            public string File { get; set; } = "";
        }

        static readonly JsonSerializerOptions Opts = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        public static void Save(IntPtr canvas, string path)
        {
            TwoDNative.TwoD_GetSize(canvas, out int w, out int h);
            var m = new Manifest { Width = w, Height = h, Active = TwoDNative.TwoD_GetActiveLayer(canvas) };
            var tmp = path + ".tmp";  // write-then-rename: a failed save never destroys the previous file
            using (var fs = File.Create(tmp))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var px = new byte[(long)w * h * 4];
                int n = TwoDNative.TwoD_GetLayerCount(canvas);
                for (int i = 0; i < n; i++)
                {
                    var name = new StringBuilder(256);
                    TwoDNative.TwoD_GetLayerInfo(canvas, i, name, name.Capacity, out float op, out int vis);
                    TwoDNative.TwoD_ReadLayerRaw(canvas, i, px);
                    var entry = $"layers/{i:D3}.rgba";
                    using (var s = zip.CreateEntry(entry, CompressionLevel.Fastest).Open()) s.Write(px, 0, px.Length);
                    m.Layers.Add(new LayerEntry { Name = name.ToString(), Opacity = op, Visible = vis != 0, File = entry });
                }
                using (var ms = zip.CreateEntry("manifest.json").Open())
                    ms.Write(JsonSerializer.SerializeToUtf8Bytes(m, Opts));
                // small flattened preview for the asset browser (optional - readers must not rely on it)
                using (var ts = zip.CreateEntry(ThumbEntry, CompressionLevel.NoCompression).Open())
                    WriteThumbnail(canvas, w, h, ts);
            }
            File.Move(tmp, path, overwrite: true);
        }

        const string ThumbEntry = "thumbnail.png";
        public const int ThumbSize = 256;

        // Flattens the canvas (no checkerboard, so transparency survives) and box-filters it down to at most
        // ThumbSize on the long side.
        static void WriteThumbnail(IntPtr canvas, int w, int h, Stream output)
        {
            var full = new byte[(long)w * h * 4];
            var pin = System.Runtime.InteropServices.GCHandle.Alloc(full, System.Runtime.InteropServices.GCHandleType.Pinned);
            try { TwoDNative.TwoD_Composite(canvas, pin.AddrOfPinnedObject(), w * 4, 0, 0, w, h, 0); }
            finally { pin.Free(); }
            double s = Math.Min(1.0, (double)ThumbSize / Math.Max(w, h));
            int tw = Math.Max(1, (int)Math.Round(w * s)), th = Math.Max(1, (int)Math.Round(h * s));
            var small = new byte[tw * th * 4];
            for (int ty = 0; ty < th; ty++)
            {
                int y0 = ty * h / th, y1 = Math.Max(y0 + 1, (ty + 1) * h / th);
                for (int tx = 0; tx < tw; tx++)
                {
                    int x0 = tx * w / tw, x1 = Math.Max(x0 + 1, (tx + 1) * w / tw);
                    // premultiplied values average correctly
                    long b = 0, g = 0, r = 0, a = 0, n = (long)(x1 - x0) * (y1 - y0);
                    for (int y = y0; y < y1; y++)
                        for (long k = ((long)y * w + x0) * 4, e = ((long)y * w + x1) * 4; k < e; k += 4)
                        { b += full[k]; g += full[k + 1]; r += full[k + 2]; a += full[k + 3]; }
                    int o = (ty * tw + tx) * 4;
                    small[o] = (byte)(b / n); small[o + 1] = (byte)(g / n); small[o + 2] = (byte)(r / n); small[o + 3] = (byte)(a / n);
                }
            }
            using var bmp = new WriteableBitmap(new PixelSize(tw, th), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            using (var fb = bmp.Lock())
                for (int y = 0; y < th; y++)
                    System.Runtime.InteropServices.Marshal.Copy(small, y * tw * 4, fb.Address + y * fb.RowBytes, tw * 4);
            bmp.Save(output);
        }

        // The embedded preview, or null (older files, damaged files, files from elsewhere).
        public static Bitmap? ReadThumbnail(string path)
        {
            try
            {
                using var zip = ZipFile.OpenRead(path);
                var e = zip.GetEntry(ThumbEntry);
                if (e == null) return null;
                using var s = e.Open();
                var ms = new MemoryStream();
                s.CopyTo(ms);
                ms.Position = 0;
                return new Bitmap(ms);
            }
            catch (Exception) { return null; }
        }

        // Canvas size and layer count from the manifest alone (no pixel data is read). Null if unreadable.
        public static (int Width, int Height, int Layers)? ReadInfo(string path)
        {
            try
            {
                using var zip = ZipFile.OpenRead(path);
                var me = zip.GetEntry("manifest.json");
                if (me == null) return null;
                using var s = me.Open();
                var m = JsonSerializer.Deserialize<Manifest>(s, Opts);
                return m == null ? null : (m.Width, m.Height, m.Layers.Count);
            }
            catch (Exception) { return null; }
        }

        // Builds a one-layer canvas from a PNG/JPEG/BMP. Throws FormatException if it can't be decoded.
        public static IntPtr ImportImage(string path)
        {
            Bitmap src;
            try { src = new Bitmap(path); }
            catch (Exception e) { throw new FormatException("not a readable image: " + e.Message); }
            using (src)
            {
                var ps = src.PixelSize;
                if ((long)ps.Width * ps.Height > 16384L * 16384L) throw new FormatException($"image is too large ({ps.Width}x{ps.Height})");
                // copy in the decoder's own layout, then swizzle to RGBA; premultiplied input goes in losslessly
                var fmt = src.Format;
                bool bgra = fmt == PixelFormat.Bgra8888;
                if (!bgra && fmt != PixelFormat.Rgba8888) throw new FormatException($"unsupported pixel format {fmt}");
                bool premul = src.AlphaFormat != AlphaFormat.Unpremul;
                var px = new byte[(long)ps.Width * ps.Height * 4];
                var pin = System.Runtime.InteropServices.GCHandle.Alloc(px, System.Runtime.InteropServices.GCHandleType.Pinned);
                try { src.CopyPixels(new PixelRect(ps), pin.AddrOfPinnedObject(), px.Length, ps.Width * 4); }
                finally { pin.Free(); }
                if (bgra) for (long k = 0; k < px.Length; k += 4) (px[k], px[k + 2]) = (px[k + 2], px[k]);
                if (src.AlphaFormat == AlphaFormat.Opaque) for (long k = 3; k < px.Length; k += 4) px[k] = 255;
                var c = TwoDNative.TwoD_CreateBlank(ps.Width, ps.Height);
                if (c == IntPtr.Zero) throw new FormatException("could not create the canvas");
                var name = Path.GetFileNameWithoutExtension(path);
                if (premul) TwoDNative.TwoD_AppendLayerRaw(c, name, px, 1, 1);
                else TwoDNative.TwoD_AppendLayer(c, name, px, 1, 1);
                return c;
            }
        }

        // Builds a new engine canvas from the file. Throws FormatException (nothing leaks) on bad input.
        public static IntPtr Load(string path)
        {
            try
            {
                using var zip = ZipFile.OpenRead(path);
                var me = zip.GetEntry("manifest.json") ?? throw new FormatException("missing manifest.json");
                Manifest m;
                using (var s = me.Open()) m = JsonSerializer.Deserialize<Manifest>(s, Opts) ?? throw new FormatException("empty manifest");
                if (m.Version < 1 || m.Version > CurrentVersion) throw new FormatException($"paint file version {m.Version} is not supported");
                if (m.Width <= 0 || m.Height <= 0 || (long)m.Width * m.Height > 16384L * 16384L) throw new FormatException($"bad canvas size {m.Width}x{m.Height}");
                if (m.Layers.Count == 0) throw new FormatException("the painting has no layers");
                long bytes = (long)m.Width * m.Height * 4;
                var buffers = m.Layers.Select(l =>
                {
                    var e = zip.GetEntry(l.File) ?? throw new FormatException($"missing layer data '{l.File}'");
                    if (e.Length != bytes) throw new FormatException($"layer '{l.Name}' has {e.Length} bytes, expected {bytes}");
                    var b = new byte[bytes];
                    using var s = e.Open();
                    s.ReadExactly(b);
                    return b;
                }).ToList();

                var c = TwoDNative.TwoD_CreateBlank(m.Width, m.Height);
                if (c == IntPtr.Zero) throw new FormatException("could not create the canvas");
                for (int i = 0; i < m.Layers.Count; i++)
                    TwoDNative.TwoD_AppendLayerRaw(c, m.Layers[i].Name, buffers[i], m.Layers[i].Opacity, m.Layers[i].Visible ? 1 : 0);
                TwoDNative.TwoD_SetActiveLayer(c, Math.Clamp(m.Active, 0, m.Layers.Count - 1));
                return c;
            }
            catch (Exception e) when (e is InvalidDataException or JsonException or EndOfStreamException or IOException and not FileNotFoundException)
            {
                throw new FormatException("not a valid paint file: " + e.Message);
            }
        }
    }
}
