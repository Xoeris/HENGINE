using System;
using System.Collections.Generic;
using System.Linq;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // Grease Pencil data (Blender's 2D drawing in 3D): layers, each with keyframes; a keyframe's drawing is held
    // until the layer's next keyframe. Stroke points are world positions.
    public sealed class GPStrokeData
    {
        public float[] Points { get; set; } = Array.Empty<float>();   // x y z ...
        public float[] Color { get; set; } = { 0, 0, 0, 1 };
        public float Thickness { get; set; } = 4;                      // pixels
        public GPStrokeData Clone() => new() { Points = (float[])Points.Clone(), Color = (float[])Color.Clone(), Thickness = Thickness };
    }

    public sealed class GPFrameData
    {
        public int Frame { get; set; } = 1;
        public List<GPStrokeData> Strokes { get; set; } = new();
        public GPFrameData Clone() => new() { Frame = Frame, Strokes = Strokes.Select(s => s.Clone()).ToList() };
    }

    public sealed class GPLayerData
    {
        public string Name { get; set; } = "Lines";
        public bool Visible { get; set; } = true;
        public bool Locked { get; set; }
        public float Opacity { get; set; } = 1;
        public List<GPFrameData> Frames { get; set; } = new();
        public GPLayerData Clone() => new() { Name = Name, Visible = Visible, Locked = Locked, Opacity = Opacity, Frames = Frames.Select(f => f.Clone()).ToList() };

        // the keyframe shown at a frame: the last one at or before it (before the first key: the first one)
        public GPFrameData? At(int frame)
        {
            GPFrameData? best = null;
            foreach (var f in Frames.OrderBy(f => f.Frame)) { if (f.Frame <= frame) best = f; else break; }
            return best ?? Frames.OrderBy(f => f.Frame).FirstOrDefault();
        }
    }

    public sealed class GreasePencilData
    {
        public List<GPLayerData> Layers { get; set; } = new();
        public int ActiveLayer { get; set; }
        public float[] BrushColor { get; set; } = { 0.05f, 0.05f, 0.06f, 1 };
        public float BrushThickness { get; set; } = 5;
        public int Plane { get; set; }                  // 0 view, 1 floor, 2 front, 3 side
        public bool Onion { get; set; }
        public int OnionBefore { get; set; } = 1;
        public int OnionAfter { get; set; } = 1;

        public GreasePencilData Clone() => new()
        {
            Layers = Layers.Select(l => l.Clone()).ToList(), ActiveLayer = ActiveLayer, BrushColor = (float[])BrushColor.Clone(), BrushThickness = BrushThickness,
            Plane = Plane, Onion = Onion, OnionBefore = OnionBefore, OnionAfter = OnionAfter,
        };

        public GPLayerData Active
        {
            get
            {
                if (Layers.Count == 0) Layers.Add(new GPLayerData());
                ActiveLayer = Math.Clamp(ActiveLayer, 0, Layers.Count - 1);
                return Layers[ActiveLayer];
            }
        }

        public bool HasStrokes => Layers.Any(l => l.Frames.Any(f => f.Strokes.Count > 0));
    }
}
