using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using HENGINE.Engine.App.Ui.Bridge;
using HENGINE.Core;

namespace HENGINE;

// Keyframe animation (Bridge/Animation.cs) in the 3D editor: the timeline strip, Blender's keys (I insert,
// Alt+I delete, Space play, arrows step / jump), auto-keying, the Graph Editor, and Render Animation.
// Evaluating a frame sends each animated entity's transform to the viewport ("ipc_set_transform").
public partial class ThreeDEditorWindow
{
    private AnimationData _anim = new();
    private readonly Dictionary<string, float[]> _lastTransforms = new();   // last known transform per entity
    private DispatcherTimer? _animTimer;
    private readonly Stopwatch _animClock = new();
    private float _animClockStartFrame;
    private double _animPos, _animLastClock, _animReal;   // playback position (frames) and the real seconds since Play, for the Time object's speed graph
    private bool _animPlaying;
    private bool _syncingAnimUi;
    private GraphEditorWindow? _graphWindow;

    public float CurrentFrame => _anim.Frame;
    public string? SelectedAnimName => GetSelectedEntityId() is { Length: > 0 } id ? (FindObject(id)?.Name ?? id) : null;

    public List<FCurve> SelectedCurves() =>
        GetSelectedEntityId() is { Length: > 0 } id && _anim.Actions.TryGetValue(id, out var list) ? list : new List<FCurve>();

    private void InitAnimationUi()
    {
        if (AnimTimeline == null) return;
        AnimTimeline.FrameChanged += f => SetFrame(f);
        AnimTimeline.KeysMoved += (frames, delta) =>
        {
            if (GetSelectedEntityId() is not { Length: > 0 } id) return;
            _anim.MoveKeys(id, frames, delta);
            AnimationEdited($"Move keyframes {(delta > 0 ? "+" : "")}{delta}");
        };
        if (ComboFps != null)
        {
            foreach (var f in new[] { "12", "24", "25", "30", "48", "50", "60" }) ComboFps.Items.Add(f);
            ComboFps.SelectedItem = "24";
        }
        UpdateAnimationUi(fitView: true);
    }

    // ── frame / evaluation ──
    public void SetFrame(float f, bool fromPlayback = false)
    {
        _anim.Frame = f;
        ApplyAnimationAt(f);
        _syncingAnimUi = true;
        try
        {
            if (NumFrame != null) NumFrame.Value = (decimal)Math.Round(f);
            AnimTimeline?.SetFrame(f);
        }
        finally { _syncingAnimUi = false; }
        if (!fromPlayback) _graphWindow?.Refresh();
        SendSceneTime(f);
    }

    private float[] FallbackTransform(string id)
    {
        if (_lastTransforms.TryGetValue(id, out var t)) return t;
        if (id == GetSelectedEntityId())
        {
            var p = _transformViewModel.Position; var r = _transformViewModel.Rotation; var s = _transformViewModel.Scale;
            return new[] { p.X, p.Y, p.Z, r.X, r.Y, r.Z, s.X, s.Y, s.Z };
        }
        return new float[] { 0, 0, 0, 0, 0, 0, 1, 1, 1 };
    }

    private void ApplyAnimationAt(float frame)
    {
        if (!_isEngineLinked) return;
        // bone animation: evaluate the pose curves, then send the rig's matrices
        bool posedActive = false;
        foreach (var ro in _objects)
            if (ro.Rig != null && _anim.EvaluatePose(ro.Id, frame, ro.Rig))
            {
                SendPose(ro);
                posedActive |= ro.Id == _activeId;
            }
        if (posedActive && !_animPlaying && _rigMode == RigMode.Pose) RebuildRigUi();
        string sel = GetSelectedEntityId();
        foreach (var id in _anim.AnimatedIds())
        {
            if (!_anim.IsAnimated(id)) continue;
            var t = _anim.Evaluate(id, frame, FallbackTransform(id));
            _lastTransforms[id] = t;
            _controller.SendMessage(JsonSerializer.Serialize(new
            {
                type = "ipc_set_transform", data = new { }, entity_id = id,
                px = t[0], py = t[1], pz = t[2], rx = t[3], ry = t[4], rz = t[5], sx = t[6], sy = t[7], sz = t[8],
            }));
            if (id == sel)
            {
                _isSyncingFromEngine = true;
                _transformViewModel.Position = new HzVec3 { X = t[0], Y = t[1], Z = t[2] };
                _transformViewModel.Rotation = new HzVec3 { X = t[3], Y = t[4], Z = t[5] };
                _transformViewModel.Scale = new HzVec3 { X = t[6], Y = t[7], Z = t[8] };
                _isSyncingFromEngine = false;
            }
        }
        ApplyShapesAndDriversAt(frame);   // shape key values, then drivers (after keyframes, like Blender)
        ApplyPhysicsAt(frame);   // the simulation cache overrides keyframes on simulated objects
        ApplyParticlesAt(frame);
        if (_gp.Layers.Count > 0) SendGp();   // grease pencil keys follow the timeline
    }

    // engine -> editor transform reports keep the fallback for unanimated channels current
    private void RecordTransform(JsonElement root)
    {
        if (!root.TryGetProperty("entity_id", out var idEl) || idEl.GetString() is not { Length: > 0 } id) return;
        float G(string k, float d) => root.TryGetProperty(k, out var v) ? v.GetSingle() : d;
        _lastTransforms[id] = new[] { G("px", 0), G("py", 0), G("pz", 0), G("rx", 0), G("ry", 0), G("rz", 0), G("sx", 1), G("sy", 1), G("sz", 1) };
        DriversAfterTransform(id);
    }

    // ── UI state ──
    private void UpdateAnimationUi(bool fitView = false)
    {
        _syncingAnimUi = true;
        try
        {
            if (NumFrameStart != null) NumFrameStart.Value = _anim.FrameStart;
            if (NumFrameEnd != null) NumFrameEnd.Value = _anim.FrameEnd;
            if (NumFrame != null) NumFrame.Value = (decimal)Math.Round(_anim.Frame);
            if (ComboFps != null) ComboFps.SelectedItem = ((int)Math.Round(_anim.Fps)).ToString();
            string id = GetSelectedEntityId();
            AnimTimeline?.SetState(_anim.FrameStart, _anim.FrameEnd, _anim.Frame, id.Length > 0 ? _anim.KeyFrames(id) : Enumerable.Empty<float>(), fitView);
        }
        finally { _syncingAnimUi = false; }
        _graphWindow?.Refresh();
    }

    // Called after any keyframe edit (timeline, graph editor): re-evaluate, redraw, one undo step.
    public void AnimationEdited(string label)
    {
        PruneEmptyCurves();
        ApplyAnimationAt(_anim.Frame);
        UpdateAnimationUi();
        _ = RecordDiscrete(label);
    }

    public void PruneEmptyCurves()
    {
        foreach (var id in _anim.Actions.Keys.ToList())
        {
            _anim.Actions[id].RemoveAll(c => c.Keys.Count == 0);
            if (_anim.Actions[id].Count == 0) _anim.Actions.Remove(id);
        }
    }

    private float[] SelectedTransform()
    {
        var p = _transformViewModel.Position; var r = _transformViewModel.Rotation; var s = _transformViewModel.Scale;
        return new[] { p.X, p.Y, p.Z, r.X, r.Y, r.Z, s.X, s.Y, s.Z };
    }

    public void InsertKeyframe(bool quiet = false)
    {
        if (InPoseMode) { if (!quiet) InsertPoseKeyframe(); return; }   // Pose mode: I keys the active bone
        string id = GetSelectedEntityId();
        if (id.Length == 0) { if (!quiet) AppendLog("[EDITOR] Select an object to keyframe"); return; }
        float f = MathF.Round(_anim.Frame);
        var t = SelectedTransform();
        _anim.InsertTransformKey(id, f, t);
        _lastTransforms[id] = t;
        UpdateAnimationUi();
        if (!quiet)
        {
            AppendLog($"[EDITOR] Inserted keyframe (Location, Rotation, Scale) on {SelectedAnimName} at frame {f}");
            _ = RecordDiscrete("Insert Keyframe");
        }
    }

    public void DeleteKeyframe()
    {
        string id = GetSelectedEntityId();
        if (id.Length == 0 || !_anim.DeleteKeysAt(id, MathF.Round(_anim.Frame))) return;
        AppendLog($"[EDITOR] Deleted keyframe on {SelectedAnimName} at frame {MathF.Round(_anim.Frame)}");
        AnimationEdited("Delete Keyframe");
    }

    // Auto keying: a transform edit on the selected object keys it at the current frame.
    private void AutoKeyTransform()
    {
        if (BtnAutoKey?.IsChecked != true || _animPlaying || _loadingProject || _applyingHistory) return;
        InsertKeyframe(quiet: true);
    }

    private void JumpKey(int dir)
    {
        string id = GetSelectedEntityId();
        var frames = (id.Length > 0 ? _anim.KeyFrames(id) : _anim.Actions.Keys.SelectMany(_anim.KeyFrames)).Distinct().OrderBy(f => f).ToList();
        float cur = _anim.Frame;
        float? target = dir > 0 ? frames.Where(f => f > cur + 0.01f).Cast<float?>().FirstOrDefault() : frames.Where(f => f < cur - 0.01f).Cast<float?>().LastOrDefault();
        if (target is float t) SetFrame(t);
    }

    // ── playback ──
    public void TogglePlayback()
    {
        if (_animPlaying) { StopPlayback(); return; }
        if (PlaybackNeedsBake) { BakeThenPlay(); return; }
        _animPlaying = true;
        Glyph.Set(TxtPlayPause, "⏸");
        if (_anim.Frame >= _anim.FrameEnd) SetFrame(_anim.FrameStart);
        _animClockStartFrame = _anim.Frame;
        _animPos = _anim.Frame; _animLastClock = 0; _animReal = 0;
        _animClock.Restart();
        _animTimer ??= new DispatcherTimer(DispatcherPriority.Render);
        _animTimer.Interval = TimeSpan.FromSeconds(1.0 / Math.Max(_anim.Fps, 1));
        _animTimer.Tick -= AnimTick;
        _animTimer.Tick += AnimTick;
        _animTimer.Start();
    }

    private void AnimTick(object? sender, EventArgs e)
    {
        // real-time playback: frames follow the clock (drops frames rather than slowing down), loops
        // the Time object scales that clock: slow motion, a pause, rewinding (negative speed runs the frames backwards)
        float span = Math.Max(1, _anim.FrameEnd - _anim.FrameStart + 1);
        double nowC = _animClock.Elapsed.TotalSeconds, dtC = Math.Min(nowC - _animLastClock, 0.25);
        _animLastClock = nowC;
        _animPos += dtC * _anim.Fps * TimeSpeedAt(_animReal);
        _animReal += dtC;
        float f = _anim.FrameStart + (float)((_animPos - _anim.FrameStart) % span + span) % span;
        f = MathF.Floor(f);
        if (Math.Abs(f - _anim.Frame) >= 1) SetFrame(f, fromPlayback: true);
    }

    private void StopPlayback()
    {
        _animPlaying = false;
        _animTimer?.Stop();
        Glyph.Set(TxtPlayPause, "▶");
        _graphWindow?.Refresh();
    }

    // ── toolbar handlers ──
    private void BtnPlayPause_Click(object? sender, RoutedEventArgs e) => TogglePlayback();
    private void BtnStop_Click(object? sender, RoutedEventArgs e) { StopPlayback(); SetFrame(_anim.FrameStart); }
    private void BtnJumpStart_Click(object? sender, RoutedEventArgs e) => SetFrame(_anim.FrameStart);
    private void BtnJumpEnd_Click(object? sender, RoutedEventArgs e) => SetFrame(_anim.FrameEnd);
    private void BtnPrevKey_Click(object? sender, RoutedEventArgs e) => JumpKey(-1);
    private void BtnNextKey_Click(object? sender, RoutedEventArgs e) => JumpKey(+1);
    private void BtnInsertKey_Click(object? sender, RoutedEventArgs e) => InsertKeyframe();
    private void BtnDeleteKey_Click(object? sender, RoutedEventArgs e) => DeleteKeyframe();

    private NlaWindow? _nlaWindow;
    private void BtnNla_Click(object? sender, RoutedEventArgs e)
    {
        if (_nlaWindow != null) { _nlaWindow.Activate(); return; }
        _nlaWindow = new NlaWindow(_anim, id => FindObject(id)?.Name ?? _lights.FirstOrDefault(l => l.Id == id)?.Name ?? id,
                                   () => GetSelectedEntityId(), label => { ApplyAnimationAt(_anim.Frame); UpdateAnimationUi(); MarkChanged(label); });
        _nlaWindow.Closed += (_, _) => _nlaWindow = null;
        _nlaWindow.Show(this);
    }

    private void BtnGraphEditor_Click(object? sender, RoutedEventArgs e)
    {
        if (_graphDocked) return;   // Animation mode already shows it in the panel
        if (_graphWindow != null) { _graphWindow.Activate(); return; }
        _graphWindow = new GraphEditorWindow(this);
        _graphWindow.Closed += (_, _) => _graphWindow = null;
        _graphWindow.Show(this);
    }

    private void NumFrame_ValueChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (_syncingAnimUi || e.NewValue is not decimal v) return;
        SetFrame((float)v);
    }

    private void NumRange_ValueChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (_syncingAnimUi || NumFrameStart?.Value is not decimal s || NumFrameEnd?.Value is not decimal en) return;
        _anim.FrameStart = (int)s;
        _anim.FrameEnd = Math.Max((int)s, (int)en);
        UpdateAnimationUi(fitView: true);
        MarkChanged("Frame range");
    }

    private void ComboFps_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingAnimUi || ComboFps?.SelectedItem is not string s || !float.TryParse(s, out var fps)) return;
        _anim.Fps = fps;
        if (_animPlaying) { StopPlayback(); TogglePlayback(); }
        MarkChanged("Frame rate");
    }

    // Keys shared by the editor window and the native viewport (Blender's animation keymap).
    private bool HandleAnimationKey(string key, bool shift, bool ctrl, bool alt)
    {
        if (_editMode || IsSculptMode || _isPlaying) return false;
        switch (key)
        {
            case "I" when alt && !ctrl: DeleteKeyframe(); return true;
            case "I" when !alt && !ctrl: InsertKeyframe(); return true;
            case "Space" when !ctrl && !alt: TogglePlayback(); return true;
            case "Left" when shift: SetFrame(_anim.FrameStart); return true;
            case "Right" when shift: SetFrame(_anim.FrameEnd); return true;
            case "Left": SetFrame(_anim.Frame - 1); return true;
            case "Right": SetFrame(_anim.Frame + 1); return true;
            case "Up": JumpKey(+1); return true;
            case "Down": JumpKey(-1); return true;
        }
        return false;
    }

    // ── Render Animation: every frame of the range through the path tracer, saved as PNGs ──
    private TaskCompletionSource<JsonElement>? _animFrameDone;
    private bool _renderingAnimation;

    public async Task RenderAnimation(int w, int h, int samples, int bounces, string folder, Action<string> status)
    {
        if (_renderingAnimation) return;
        _renderingAnimation = true;
        StopPlayback();
        try
        {
            Directory.CreateDirectory(folder);
            for (int f = _anim.FrameStart; f <= _anim.FrameEnd && _renderingAnimation; f++)
            {
                SetFrame(f);
                status($"Rendering frame {f} ({f - _anim.FrameStart + 1} / {_anim.FrameEnd - _anim.FrameStart + 1})...");
                _animFrameDone = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
                _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_render_image", data = new { width = w, height = h, samples, bounces, time_limit = EngineSettings.GetDouble(EngineSettings.RenderTimeLimit, 0) } }));
                var done = await _animFrameDone.Task;
                if (!(done.TryGetProperty("ok", out var ok) && ok.GetBoolean()) || done.GetProperty("path").GetString() is not string raw)
                {
                    status($"Stopped at frame {f}");
                    break;
                }
                SaveRawAsPng(raw, Path.Combine(folder, $"frame_{f:D4}.png"), _compositor, f);
            }
            if (_renderingAnimation) status($"Animation rendered to {folder}");
        }
        finally { _renderingAnimation = false; _animFrameDone = null; }
    }

    public void CancelRenderAnimation()
    {
        _renderingAnimation = false;
        _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_render_cancel" }));
    }

    // true when the render message belonged to an animation render
    private bool OnAnimationRenderDone(JsonElement root)
    {
        if (_animFrameDone == null) return false;
        _animFrameDone.TrySetResult(root.Clone());
        return true;
    }

    private static void SaveRawAsPng(string rawPath, string pngPath, CompositorSettings? comp = null, int frame = 0)
    {
        var file = File.ReadAllBytes(rawPath);
        int w = BitConverter.ToInt32(file, 0), h = BitConverter.ToInt32(file, 4);
        var raw = new byte[8 + w * h * 4];
        var px = file.AsSpan(8, w * h * 4).ToArray();
        if (comp != null) px = Compositor.Apply(px, w, h, comp, frame);   // the compositor applies to every frame
        px.CopyTo(raw, 8);
        using var bmp = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Opaque);
        using (var fb = bmp.Lock())
            for (int y = 0; y < h; y++) Marshal.Copy(raw, 8 + y * w * 4, fb.Address + y * fb.RowBytes, w * 4);
        bmp.Save(pngPath);
        try { File.Delete(rawPath); } catch { }
    }
}
