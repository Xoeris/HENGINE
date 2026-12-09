using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // Video Sequence Editor data (Blender's VSE, simplified): strips on channels along a frame timeline. Strip kinds:
    // image (a still), sequence (a folder of numbered images - e.g. a Render Animation output), color and text.
    // Higher channels draw over lower ones; opacity and fade in / out give cross-fades. SequencerWindow shows it and
    // renders it out (PNG frames, plus MP4 when ffmpeg is installed).
    public sealed class SeqStrip
    {
        public int Id { get; set; }
        public string Kind { get; set; } = "color";   // image | sequence | color | text | sound
        public string Name { get; set; } = "Strip";
        public int Channel { get; set; } = 1;          // 1 = bottom
        public int Start { get; set; } = 1;            // first frame on the timeline
        public int Length { get; set; } = 48;          // frames shown
        public int Offset { get; set; }                // sequence: first image used
        public string Path { get; set; } = "";         // image file or sequence folder
        public float[] Color { get; set; } = { 0.1f, 0.1f, 0.12f };
        public string Text { get; set; } = "Title";
        public float FontSize { get; set; } = 72;      // at the output height 1080
        public float TextX { get; set; } = 0.5f;   // centre, 0..1
        public float TextY { get; set; } = 0.5f;
        public float[] TextColor { get; set; } = { 1, 1, 1 };
        public bool TextShadow { get; set; } = true;
        public float Opacity { get; set; } = 1;
        public int FadeIn { get; set; }
        public int FadeOut { get; set; }
        public string Fit { get; set; } = "Fit";       // Fit | Fill | Stretch
        public string Blend { get; set; } = "Alpha Over";   // how the strip combines with the channels below
        public float Volume { get; set; } = 1;         // sound strips

        public static readonly string[] BlendModes = { "Alpha Over", "Add", "Subtract", "Multiply", "Screen", "Overlay", "Darken", "Lighten", "Difference", "Color Dodge" };

        // one channel of a blend: base b and strip colour c in 0..1
        public static float BlendChannel(string mode, float b, float c) => mode switch
        {
            "Add" => Math.Min(b + c, 1),
            "Subtract" => Math.Max(b - c, 0),
            "Multiply" => b * c,
            "Screen" => 1 - (1 - b) * (1 - c),
            "Overlay" => b < 0.5f ? 2 * b * c : 1 - 2 * (1 - b) * (1 - c),
            "Darken" => Math.Min(b, c),
            "Lighten" => Math.Max(b, c),
            "Difference" => Math.Abs(b - c),
            "Color Dodge" => c >= 1 ? 1 : Math.Min(b / (1 - c), 1),
            _ => c,
        };

        public int End => Start + Length - 1;
        public SeqStrip Clone()
        {
            var s = (SeqStrip)MemberwiseClone();
            s.Color = (float[])Color.Clone(); s.TextColor = (float[])TextColor.Clone();
            return s;
        }

        // effective opacity at a timeline frame (fades included); 0 outside the strip
        public float AlphaAt(int frame)
        {
            if (frame < Start || frame > End) return 0;
            float a = Opacity;
            if (FadeIn > 0) a *= Math.Clamp((frame - Start + 1) / (float)FadeIn, 0, 1);
            if (FadeOut > 0) a *= Math.Clamp((End - frame + 1) / (float)FadeOut, 0, 1);
            return a;
        }

        // the image file shown at a frame (image / sequence strips)
        public string? FileAt(int frame, Func<string, List<string>> listFolder)
        {
            if (Kind == "image") return Path;
            if (Kind != "sequence") return null;
            var files = listFolder(Path);
            if (files.Count == 0) return null;
            int i = Math.Clamp(Offset + frame - Start, 0, files.Count - 1);
            return files[i];
        }
    }

    public sealed class SequencerData
    {
        public List<SeqStrip> Clips { get; set; } = new();
        public int Width { get; set; } = 1920;
        public int Height { get; set; } = 1080;
        public float Fps { get; set; } = 24;
        public int FrameStart { get; set; } = 1;
        public int FrameEnd { get; set; } = 250;
        public int NextId { get; set; } = 1;

        public SequencerData Clone() => new()
        {
            Clips = Clips.Select(c => c.Clone()).ToList(), Width = Width, Height = Height, Fps = Fps, FrameStart = FrameStart, FrameEnd = FrameEnd, NextId = NextId,
        };

        public static List<string> ListImages(string folder)
        {
            try
            {
                return Directory.EnumerateFiles(folder)
                    .Where(f => new[] { ".png", ".jpg", ".jpeg", ".bmp", ".webp" }.Contains(System.IO.Path.GetExtension(f).ToLowerInvariant()))
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch { return new List<string>(); }
        }

        public static readonly string[] AudioExtensions = { ".wav", ".mp3", ".ogg", ".flac", ".m4a", ".aac" };

        // strips visible at a frame, bottom channel first
        public IEnumerable<SeqStrip> At(int frame) => Clips.Where(c => c.Kind != "sound" && c.AlphaAt(frame) > 0).OrderBy(c => c.Channel).ThenBy(c => c.Start);
    }
}
