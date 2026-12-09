using System;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Avalonia.Interactivity;
using HENGINE.Engine.App.Ui.Bridge;

namespace HENGINE;

// Motion tracking (Bridge/Tracking.cs, MotionTrackingWindow): the clip + tracks live here so they're saved
// with the project; results become ordinary keyframes (camera rotation from the tripod solve, object motion
// from a track).
public partial class ThreeDEditorWindow
{
    private TrackingData _tracking = new();
    private MotionTrackingWindow? _trackingWindow;

    public TrackingData Tracking => _tracking;

    private void BtnTracking_Click(object? sender, RoutedEventArgs e)
    {
        if (_trackingWindow != null) { _trackingWindow.Activate(); return; }
        _trackingWindow = new MotionTrackingWindow(this);
        _trackingWindow.Closed += (_, _) => _trackingWindow = null;
        _trackingWindow.Show(this);
    }

    public void TrackingEdited() => MarkChanged("Motion tracking");

    public void Log(string msg) => AppendLog(msg);

    private async Task<float[]> CurrentTransform(string id)
    {
        var all = await RequestSceneTransforms();
        return all != null && all.TryGetValue(id, out var t) && t.Length >= 9 ? t : FallbackTransform(id);
    }

    // Keys the Camera object's rotation for every solved clip frame (its first frame keeps today's rotation).
    public async Task<int> ApplyCameraSolve(Quaternion?[] orient)
    {
        if (!_isEngineLinked) return 0;
        StopPlayback();
        var baseT = await CurrentTransform("CameraNode");
        var q0 = PhysicsMath.FromEuler(baseT[3], baseT[4], baseT[5]);
        int n = 0;
        for (int f = 0; f < orient.Length; f++)
        {
            if (orient[f] is not Quaternion q) continue;
            var e = PhysicsMath.ToEuler(q0 * q);
            var t = (float[])baseT.Clone();
            t[3] = e.X; t[4] = e.Y; t[5] = e.Z;
            _anim.InsertTransformKey("CameraNode", _tracking.SceneStartFrame + f, t, loc: false, rot: true, scale: false);
            n++;
        }
        if (n > 0) AnimationEdited("Solve camera motion");
        return n;
    }

    // Moves the selected object with a track: image motion (relative to the track's first marker) mapped onto
    // the world X/Y plane, `worldWidth` units across the clip's width.
    public async Task<int> LinkTrackToObject(Track track, int imageWidth, float worldWidth)
    {
        string id = GetSelectedEntityId();
        if (id.Length == 0 || track.Markers.Count == 0) return 0;
        StopPlayback();
        var baseT = await CurrentTransform(id);
        int f0 = track.Markers.Keys.Min();
        var m0 = track.Markers[f0];
        float k = worldWidth / Math.Max(1, imageWidth);
        int n = 0;
        foreach (var (f, m) in track.Markers.OrderBy(kv => kv.Key))
        {
            var t = (float[])baseT.Clone();
            t[0] += (m[0] - m0[0]) * k;
            t[1] -= (m[1] - m0[1]) * k;
            _anim.InsertTransformKey(id, _tracking.SceneStartFrame + f, t, loc: true, rot: false, scale: false);
            n++;
        }
        AnimationEdited($"Link track {track.Name}");
        return n;
    }

    public int SceneFrame => (int)MathF.Round(_anim.Frame);
    public void GoToSceneFrame(int f) => SetFrame(f);
}
