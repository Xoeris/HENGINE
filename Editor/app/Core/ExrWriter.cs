using System;
using System.IO;
using System.Text;

namespace HENGINE.Core;

// Minimal OpenEXR 2 writer: single-part scanline image, uncompressed, 32-bit float R/G/B channels.
// Enough for F12 renders to leave the engine scene-referred (before tonemapping) for compositing / grading.
public static class ExrWriter
{
    // rgb: width * height * 3 floats, rows top-down.
    public static void WriteRgb(string path, float[] rgb, int width, int height)
    {
        if (width <= 0 || height <= 0 || rgb.Length < (long)width * height * 3) throw new ArgumentException("bad image size");
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var w = new BinaryWriter(fs, Encoding.ASCII);   // BinaryWriter is little-endian, as EXR requires

        w.Write(20000630);          // magic 76 2f 31 01
        w.Write(2);                 // version 2, single-part scanline

        void Attr(string name, string type, byte[] value)
        {
            w.Write(Encoding.ASCII.GetBytes(name)); w.Write((byte)0);
            w.Write(Encoding.ASCII.GetBytes(type)); w.Write((byte)0);
            w.Write(value.Length); w.Write(value);
        }
        byte[] Bytes(Action<BinaryWriter> fill)
        {
            using var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true)) fill(bw);
            return ms.ToArray();
        }

        // channels are stored in alphabetical order: B, G, R
        string[] chans = { "B", "G", "R" };
        Attr("channels", "chlist", Bytes(b =>
        {
            foreach (var c in chans)
            {
                b.Write(Encoding.ASCII.GetBytes(c)); b.Write((byte)0);
                b.Write(2);                                   // pixel type FLOAT
                b.Write((byte)0); b.Write((byte)0); b.Write((byte)0); b.Write((byte)0);   // pLinear + reserved
                b.Write(1); b.Write(1);                       // x / y sampling
            }
            b.Write((byte)0);
        }));
        Attr("compression", "compression", new byte[] { 0 });  // NO_COMPRESSION
        byte[] box = Bytes(b => { b.Write(0); b.Write(0); b.Write(width - 1); b.Write(height - 1); });
        Attr("dataWindow", "box2i", box);
        Attr("displayWindow", "box2i", box);
        Attr("lineOrder", "lineOrder", new byte[] { 0 });      // INCREASING_Y
        Attr("pixelAspectRatio", "float", BitConverter.GetBytes(1.0f));
        Attr("screenWindowCenter", "v2f", Bytes(b => { b.Write(0.0f); b.Write(0.0f); }));
        Attr("screenWindowWidth", "float", BitConverter.GetBytes(1.0f));
        w.Write((byte)0);           // end of header

        // offset table: one uint64 per scanline, pointing at its chunk
        int lineBytes = width * 4 * chans.Length;
        long tableStart = fs.Position;
        long first = tableStart + 8L * height;
        for (int y = 0; y < height; y++) w.Write(first + (long)y * (8 + lineBytes));

        int[] src = { 2, 1, 0 };    // B, G, R from interleaved RGB
        for (int y = 0; y < height; y++)
        {
            w.Write(y);
            w.Write(lineBytes);
            for (int c = 0; c < 3; c++)
                for (int x = 0; x < width; x++)
                    w.Write(rgb[((long)y * width + x) * 3 + src[c]]);
        }
    }
}
