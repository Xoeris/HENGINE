using System;
using System.Collections.Generic;
using System.Linq;

namespace HENGINE.Engine.App.Ui.Bridge
{
    // Keyframe animation, modelled on Blender: each animated entity has an action = a set of F-curves, one
    // per animated channel (location / rotation / scale x X/Y/Z). A curve is keyframes with an interpolation
    // to the next key (Constant, Linear, Bezier) and Bezier handles whose type decides how they're placed
    // (Auto Clamped - Blender's default: smooth, no overshoot at peaks; Auto; Vector; Free).

    public enum Interp { Constant = 0, Linear = 1, Bezier = 2 }
    public enum HandleType { AutoClamped = 0, Auto = 1, Vector = 2, Free = 3 }

    public sealed class Keyframe
    {
        public float Frame { get; set; }
        public float Value { get; set; }
        public Interp Interp { get; set; } = Interp.Bezier;
        public HandleType Handle { get; set; } = HandleType.AutoClamped;
        // absolute handle points (frame, value), like Blender's
        public float LX { get; set; }
        public float LY { get; set; }
        public float RX { get; set; }
        public float RY { get; set; }

        public Keyframe Clone() => (Keyframe)MemberwiseClone();
    }

    public sealed class FCurve
    {
        public string Path { get; set; } = "location";   // location | rotation | scale
        public int Index { get; set; }                     // 0 X, 1 Y, 2 Z
        public List<Keyframe> Keys { get; set; } = new();

        // object transform channel 0..8, or -1 for bone channels ("pose:<bone>:location|rotation|scale|ik")
        public int Channel => IsPose || IsShape ? -1 : (Path switch { "rotation" => 3, "scale" => 6, _ => 0 }) + Index;
        public bool IsPose => Path.StartsWith("pose:", StringComparison.Ordinal);
        public bool IsShape => Path.StartsWith("shape:", StringComparison.Ordinal);   // shape key value (Index 0)
        public string ShapeName => IsShape ? Path[6..] : "";
        public string Bone => IsPose ? Path.Split(':')[1] : "";
        public string Prop => IsPose ? Path.Split(':')[2] : Path;
        public string Title => IsShape ? $"Shape {ShapeName}" : (IsPose ? Bone + " " : "") + $"{"XYZ"[Index]} {Prop switch { "rotation" => "Rotation", "scale" => "Scale", "ik" => "IK Target", _ => "Location" }}";

        public FCurve Clone() => new() { Path = Path, Index = Index, Keys = Keys.Select(k => k.Clone()).ToList() };

        public void Sort() => Keys.Sort((a, b) => a.Frame.CompareTo(b.Frame));

        // Blender's automatic handles: 1/3 of the neighbouring intervals, slope from the neighbours,
        // clamped (flat) at extremes for AutoClamped, pointing at the neighbours for Vector.
        public void RecalcHandles()
        {
            Sort();
            int n = Keys.Count;
            for (int i = 0; i < n; i++)
            {
                var k = Keys[i];
                var p = i > 0 ? Keys[i - 1] : null;
                var q = i < n - 1 ? Keys[i + 1] : null;
                float dl = p != null ? (k.Frame - p.Frame) / 3f : 1f, dr = q != null ? (q.Frame - k.Frame) / 3f : 1f;
                if (k.Handle == HandleType.Free)
                {
                    // keep them, but never past the neighbouring keys (the curve must stay a function of time)
                    k.LX = Math.Clamp(k.LX, p?.Frame ?? k.Frame - 1e6f, k.Frame);
                    k.RX = Math.Clamp(k.RX, k.Frame, q?.Frame ?? k.Frame + 1e6f);
                    continue;
                }
                if (k.Handle == HandleType.Vector)
                {
                    k.LX = k.Frame - dl; k.LY = p != null ? k.Value + (p.Value - k.Value) / 3f : k.Value;
                    k.RX = k.Frame + dr; k.RY = q != null ? k.Value + (q.Value - k.Value) / 3f : k.Value;
                    continue;
                }
                float slope = 0;
                if (p != null && q != null)
                {
                    slope = (q.Value - p.Value) / Math.Max(q.Frame - p.Frame, 1e-6f);
                    bool extreme = (k.Value >= p.Value && k.Value >= q.Value) || (k.Value <= p.Value && k.Value <= q.Value);
                    if (k.Handle == HandleType.AutoClamped && extreme) slope = 0;
                }
                k.LX = k.Frame - dl; k.LY = k.Value - slope * dl;
                k.RX = k.Frame + dr; k.RY = k.Value + slope * dr;
                if (k.Handle == HandleType.AutoClamped && p != null && q != null)
                {
                    // no overshoot past the neighbours' values
                    float lo = Math.Min(p.Value, q.Value), hi = Math.Max(p.Value, q.Value);
                    k.LY = Math.Clamp(k.LY, lo, hi); k.RY = Math.Clamp(k.RY, lo, hi);
                }
            }
        }

        public float Evaluate(float f)
        {
            int n = Keys.Count;
            if (n == 0) return 0;
            if (f <= Keys[0].Frame) return Keys[0].Value;
            if (f >= Keys[n - 1].Frame) return Keys[n - 1].Value;
            int i = 0;
            while (i < n - 2 && f >= Keys[i + 1].Frame) i++;
            var a = Keys[i]; var b = Keys[i + 1];
            float span = Math.Max(b.Frame - a.Frame, 1e-6f);
            switch (a.Interp)
            {
                case Interp.Constant: return a.Value;
                case Interp.Linear: return a.Value + (b.Value - a.Value) * (f - a.Frame) / span;
            }
            // cubic Bezier: x(t) = frame, y(t) = value; handles clamped into the segment so x is monotonic
            float x0 = a.Frame, x1 = Math.Clamp(a.RX, a.Frame, b.Frame), x2 = Math.Clamp(b.LX, a.Frame, b.Frame), x3 = b.Frame;
            float y0 = a.Value, y1 = a.RY, y2 = b.LY, y3 = b.Value;
            float lo = 0, hi = 1, t = (f - x0) / span;
            for (int it = 0; it < 30; it++)
            {
                float x = Bez(x0, x1, x2, x3, t);
                if (Math.Abs(x - f) < 1e-5f) break;
                if (x < f) lo = t; else hi = t;
                t = (lo + hi) * 0.5f;
            }
            return Bez(y0, y1, y2, y3, t);
        }

        static float Bez(float p0, float p1, float p2, float p3, float t)
        {
            float u = 1 - t;
            return u * u * u * p0 + 3 * u * u * t * p1 + 3 * u * t * t * p2 + t * t * t * p3;
        }

        // Inserts or replaces the key at `frame` (keeps the existing key's interpolation / handle type).
        public void SetKey(float frame, float value)
        {
            var k = Keys.FirstOrDefault(x => Math.Abs(x.Frame - frame) < 0.5f);
            if (k != null) k.Value = value;
            else Keys.Add(new Keyframe { Frame = frame, Value = value });
            RecalcHandles();
        }
    }

    // Nonlinear animation (Blender's NLA): a strip plays a stored action (from ActionLibrary) at a place on the
    // timeline, optionally repeated / time-scaled, blended over what's below it (Replace or Add, with influence and
    // blend in / out). Strips evaluate under the object's active action, like Blender's NLA stack.
    public sealed class NlaStrip
    {
        public string Action { get; set; } = "";
        public float Start { get; set; } = 1;
        public float Repeat { get; set; } = 1;
        public float Scale { get; set; } = 1;
        public string Blend { get; set; } = "Replace";   // Replace | Add
        public float Influence { get; set; } = 1;
        public float BlendIn { get; set; }
        public float BlendOut { get; set; }
        public bool Mute { get; set; }
        public int Track { get; set; }                   // higher tracks evaluate later (on top)

        public NlaStrip Clone() => (NlaStrip)MemberwiseClone();
    }

    public sealed class AnimationData
    {
        public float Fps { get; set; } = 24;
        public int FrameStart { get; set; } = 1;
        public int FrameEnd { get; set; } = 250;
        public float Frame { get; set; } = 1;
        public Dictionary<string, List<FCurve>> Actions { get; set; } = new();   // entity id -> curves
        public Dictionary<string, List<FCurve>> ActionLibrary { get; set; } = new();   // stored actions (NLA), by name
        public Dictionary<string, List<NlaStrip>> Nla { get; set; } = new();          // entity id -> strips

        public static readonly string[] Paths = { "location", "rotation", "scale" };

        public AnimationData Clone() => new()
        {
            Fps = Fps, FrameStart = FrameStart, FrameEnd = FrameEnd, Frame = Frame,
            Actions = Actions.ToDictionary(kv => kv.Key, kv => kv.Value.Select(c => c.Clone()).ToList()),
            ActionLibrary = ActionLibrary.ToDictionary(kv => kv.Key, kv => kv.Value.Select(c => c.Clone()).ToList()),
            Nla = Nla.ToDictionary(kv => kv.Key, kv => kv.Value.Select(s => s.Clone()).ToList()),
        };

        public bool IsAnimated(string id) => (Actions.TryGetValue(id, out var c) && c.Any(x => x.Keys.Count > 0))
                                             || (Nla.TryGetValue(id, out var s) && s.Any(x => !x.Mute && ActionLibrary.ContainsKey(x.Action)));
        public IEnumerable<string> AnimatedIds() => Actions.Keys.Concat(Nla.Keys).Distinct().ToList();

        // first / last key frame of a stored action
        public (float start, float end) ActionRange(string name)
        {
            if (!ActionLibrary.TryGetValue(name, out var cs) || !cs.Any(c => c.Keys.Count > 0)) return (1, 1);
            var keys = cs.SelectMany(c => c.Keys).Select(k => k.Frame).ToList();
            return (keys.Min(), keys.Max());
        }

        public float StripEnd(NlaStrip s)
        {
            var (a, b) = ActionRange(s.Action);
            return s.Start + Math.Max(b - a, 1) * Math.Max(s.Repeat, 0.01f) * Math.Max(s.Scale, 0.01f);
        }

        // Blender's Push Down: the active action becomes a stored action + a strip where its keys start
        public NlaStrip? PushDown(string id, string baseName)
        {
            if (!Actions.TryGetValue(id, out var cs) || !cs.Any(c => c.Keys.Count > 0)) return null;
            string name = baseName;
            for (int i = 1; ActionLibrary.ContainsKey(name); i++) name = $"{baseName}.{i:D3}";
            ActionLibrary[name] = cs.Select(c => c.Clone()).ToList();
            var (a, _) = ActionRange(name);
            if (!Nla.TryGetValue(id, out var strips)) Nla[id] = strips = new List<NlaStrip>();
            var strip = new NlaStrip { Action = name, Start = a, Track = strips.Count == 0 ? 0 : strips.Max(x => x.Track) + 1 };
            strips.Add(strip);
            Actions.Remove(id);
            return strip;
        }

        // the strips' blended transform channels at `frame` over t (in place)
        void EvaluateNla(string id, float frame, float[] t)
        {
            if (!Nla.TryGetValue(id, out var strips)) return;
            foreach (var s in strips.Where(x => !x.Mute).OrderBy(x => x.Track).ThenBy(x => x.Start))
            {
                if (!ActionLibrary.TryGetValue(s.Action, out var curves)) continue;
                float end = StripEnd(s);
                if (frame < s.Start || frame > end) continue;
                var (a, b) = ActionRange(s.Action);
                float len = Math.Max(b - a, 1);
                float local = (frame - s.Start) / Math.Max(s.Scale, 0.01f);
                if (local > len) local = Math.Abs(local - len * Math.Max(s.Repeat, 0.01f)) < 1e-4f ? len : local % len;
                float af = a + local;
                float infl = Math.Clamp(s.Influence, 0, 1);
                if (s.BlendIn > 0) infl *= Math.Clamp((frame - s.Start) / s.BlendIn, 0, 1);
                if (s.BlendOut > 0) infl *= Math.Clamp((end - frame) / s.BlendOut, 0, 1);
                foreach (var c in curves)
                {
                    if (c.Keys.Count == 0 || c.Channel is < 0 or >= 9) continue;
                    float v = c.Evaluate(af);
                    int ch = c.Channel;
                    if (s.Blend == "Add") t[ch] += (ch >= 6 ? v - 1 : v) * infl;   // scale adds its difference from 1
                    else t[ch] += (v - t[ch]) * infl;
                }
            }
        }

        public FCurve Curve(string id, string path, int index, bool create)
        {
            if (!Actions.TryGetValue(id, out var list))
            {
                if (!create) return null!;
                Actions[id] = list = new List<FCurve>();
            }
            var c = list.FirstOrDefault(x => x.Path == path && x.Index == index);
            if (c == null && create)
            {
                c = new FCurve { Path = path, Index = index };
                list.Add(c);
                list.Sort((a, b) => a.Channel.CompareTo(b.Channel));
            }
            return c!;
        }

        // Keys every transform channel (t = px,py,pz, rx,ry,rz, sx,sy,sz) at `frame`, like Blender's "LocRotScale".
        public void InsertTransformKey(string id, float frame, float[] t, bool loc = true, bool rot = true, bool scale = true)
        {
            for (int ch = 0; ch < 9; ch++)
            {
                int group = ch / 3;
                if ((group == 0 && !loc) || (group == 1 && !rot) || (group == 2 && !scale)) continue;
                Curve(id, Paths[group], ch % 3, true).SetKey(frame, t[ch]);
            }
        }

        // Keys one bone's pose (and its IK target when it has IK) at `frame`.
        public void InsertPoseKey(string id, Bone bone, BonePose p, float frame)
        {
            for (int i = 0; i < 3; i++)
            {
                Curve(id, $"pose:{bone.Name}:location", i, true).SetKey(frame, p.Loc[i]);
                Curve(id, $"pose:{bone.Name}:rotation", i, true).SetKey(frame, p.Rot[i]);
                Curve(id, $"pose:{bone.Name}:scale", i, true).SetKey(frame, p.Scale[i]);
                if (bone.IK) Curve(id, $"pose:{bone.Name}:ik", i, true).SetKey(frame, bone.IKTarget[i]);
            }
        }

        // Applies the bone curves of `id` at `frame` to the rig's pose. True when any bone is animated.
        public bool EvaluatePose(string id, float frame, RigData rig)
        {
            if (!Actions.TryGetValue(id, out var list)) return false;
            bool any = false;
            foreach (var c in list)
            {
                if (!c.IsPose || c.Keys.Count == 0) continue;
                var bone = rig.Bones.FirstOrDefault(b => b.Name == c.Bone);
                if (bone == null) continue;
                float v = c.Evaluate(frame);
                var p = rig.PoseOf(bone.Name);
                switch (c.Prop)
                {
                    case "location": p.Loc[c.Index] = v; break;
                    case "rotation": p.Rot[c.Index] = v; break;
                    case "scale": p.Scale[c.Index] = v; break;
                    case "ik": bone.IKTarget[c.Index] = v; break;
                }
                any = true;
            }
            return any;
        }

        public void RenameBone(string id, string oldName, string newName)
        {
            if (!Actions.TryGetValue(id, out var list)) return;
            foreach (var c in list.Where(c => c.IsPose && c.Bone == oldName)) c.Path = $"pose:{newName}:{c.Prop}";
        }

        public bool DeleteKeysAt(string id, float frame)
        {
            if (!Actions.TryGetValue(id, out var list)) return false;
            bool any = false;
            foreach (var c in list)
                if (c.Keys.RemoveAll(k => Math.Abs(k.Frame - frame) < 0.5f) > 0) { any = true; c.RecalcHandles(); }
            list.RemoveAll(c => c.Keys.Count == 0);
            if (list.Count == 0) Actions.Remove(id);
            return any;
        }

        // Transform at `frame`: animated channels from their curves, the rest from `fallback`.
        public float[] Evaluate(string id, float frame, float[] fallback)
        {
            var t = (float[])fallback.Clone();
            EvaluateNla(id, frame, t);
            if (Actions.TryGetValue(id, out var list))
                foreach (var c in list)
                    if (c.Keys.Count > 0 && c.Channel is >= 0 and < 9) t[c.Channel] = c.Evaluate(frame);
            return t;
        }

        public IEnumerable<float> KeyFrames(string id) =>
            Actions.TryGetValue(id, out var list) ? list.SelectMany(c => c.Keys.Select(k => k.Frame)).Distinct().OrderBy(f => f) : Enumerable.Empty<float>();

        // Moves every key at one of `frames` by `delta` frames (timeline drag).
        public void MoveKeys(string id, ICollection<float> frames, float delta)
        {
            if (!Actions.TryGetValue(id, out var list)) return;
            foreach (var c in list)
            {
                foreach (var k in c.Keys)
                    if (frames.Any(f => Math.Abs(f - k.Frame) < 0.5f))
                    {
                        k.Frame += delta; k.LX += delta; k.RX += delta;
                    }
                // keys landing on the same frame: keep the moved one
                c.Keys = c.Keys.GroupBy(k => MathF.Round(k.Frame)).Select(g => g.Last()).ToList();
                c.RecalcHandles();
            }
        }

        public void Validate()
        {
            if (!(Fps > 0 && Fps <= 1000)) throw new FormatException("animation fps out of range");
            if (FrameEnd < FrameStart) throw new FormatException("animation end frame is before the start frame");
            foreach (var (id, list) in Actions)
                foreach (var c in list)
                {
                    bool ok = c.IsShape ? c.Index == 0 : c.IsPose ? c.Path.Split(':').Length == 3 && (Paths.Contains(c.Prop) || c.Prop == "ik") : Paths.Contains(c.Path);
                    if (!ok || c.Index is < 0 or > 2) throw new FormatException($"'{id}': unknown animation channel {c.Path}[{c.Index}]");
                    if (c.Keys.Any(k => !float.IsFinite(k.Frame) || !float.IsFinite(k.Value))) throw new FormatException($"'{id}': invalid keyframe");
                    c.Sort();
                }
        }
    }
}
