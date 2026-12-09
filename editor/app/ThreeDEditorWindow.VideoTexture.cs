using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using Avalonia.Threading;

namespace HENGINE;

// Video Texture: a material's Video Texture node plays its file into the node's texture slot. ffmpeg decodes it (looping, at
// the video's own speed) to 512x512 RGBA frames - texture sampling is by UV, so the square size does not distort anything -
// flipped bottom-up like every other texture, and each frame goes to the engine the same way an image does (ipc_set_texture
// with a raw file; three files in rotation so the engine never reads one that is being written).
public partial class ThreeDEditorWindow
{
    private readonly Dictionary<(string id, int slot), VideoTexturePlayer> _videoTextures = new();
    private bool _videoHooked, _videoWarned;

    // path = the video for that entity / slot, null = stop it
    private void SetVideoTexture(string id, int slot, string? path)
    {
        var key = (id, slot);
        if (_videoTextures.TryGetValue(key, out var cur))
        {
            if (path != null && string.Equals(cur.Path, path, StringComparison.OrdinalIgnoreCase)) return;   // already playing it
            cur.Dispose();
            _videoTextures.Remove(key);
        }
        if (path == null) return;
        if (!File.Exists(path)) { AppendLog($"[EDITOR] Video texture '{Path.GetFileName(path)}' not found"); return; }
        string? ffmpeg = VideoTexturePlayer.FindFfmpeg();
        if (ffmpeg == null)
        {
            if (!_videoWarned) AppendLog("[EDITOR] Video textures need ffmpeg: install it (on PATH) or put ffmpeg.exe in the editor's ffmpeg folder");
            _videoWarned = true;
            return;
        }
        if (!_videoHooked) { _videoHooked = true; Closed += (_, _) => StopAllVideoTextures(); }
        var player = new VideoTexturePlayer(ffmpeg, path, $"{id}_{slot}",
            raw => Dispatcher.UIThread.Post(() =>
            {
                if (!_isEngineLinked || !_videoTextures.ContainsKey(key)) return;
                _controller.SendMessage(JsonSerializer.Serialize(new { type = "ipc_set_texture", data = new { entity_id = id, slot, path = raw } }));
            }),
            err => Dispatcher.UIThread.Post(() => AppendLog($"[EDITOR] Video texture '{Path.GetFileName(path)}': {err}")));
        _videoTextures[key] = player;
        player.Start();
    }

    private void StopAllVideoTextures()
    {
        foreach (var p in _videoTextures.Values) p.Dispose();
        _videoTextures.Clear();
    }
}

public sealed class VideoTexturePlayer : IDisposable
{
    private const int Size = 512;
    private readonly string _ffmpeg, _tag;
    private readonly Action<string> _onFrame;
    private readonly Action<string> _onError;
    private Process? _proc;
    private Thread? _thread;
    private volatile bool _stop;
    public string Path { get; }

    public VideoTexturePlayer(string ffmpeg, string path, string tag, Action<string> onFrame, Action<string> onError)
    {
        _ffmpeg = ffmpeg; Path = path; _onFrame = onFrame; _onError = onError;
        _tag = string.Concat(tag.Split(System.IO.Path.GetInvalidFileNameChars()));
    }

    // ffmpeg on PATH, or next to the editor (ffmpeg\ffmpeg.exe / ffmpeg\bin\ffmpeg.exe / ffmpeg.exe)
    public static string? FindFfmpeg()
    {
        string exe = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        string baseDir = AppContext.BaseDirectory;
        foreach (var c in new[] { System.IO.Path.Combine(baseDir, "ffmpeg", exe), System.IO.Path.Combine(baseDir, "ffmpeg", "bin", exe), System.IO.Path.Combine(baseDir, exe) })
            if (File.Exists(c)) return c;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator))
        {
            try { var c = System.IO.Path.Combine(dir.Trim(), exe); if (File.Exists(c)) return c; } catch { }
        }
        return null;
    }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "VideoTexture " + _tag };
        _thread.Start();
    }

    private void Run()
    {
        try
        {
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "HENGINE", "video");
            Directory.CreateDirectory(dir);
            var psi = new ProcessStartInfo(_ffmpeg)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            };
            foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-stream_loop", "-1", "-re", "-i", Path, "-an",
                                      "-vf", $"scale={Size}:{Size},vflip", "-f", "rawvideo", "-pix_fmt", "rgba", "-" })
                psi.ArgumentList.Add(a);
            _proc = Process.Start(psi);
            if (_proc == null) { _onError("ffmpeg did not start"); return; }
            _proc.ErrorDataReceived += (_, e) => { if (!_stop && !string.IsNullOrWhiteSpace(e.Data)) _onError(e.Data!); };
            _proc.BeginErrorReadLine();
            var stdout = _proc.StandardOutput.BaseStream;
            int frameBytes = Size * Size * 4;
            var buf = new byte[8 + frameBytes];
            BitConverter.GetBytes(Size).CopyTo(buf, 0);
            BitConverter.GetBytes(Size).CopyTo(buf, 4);
            int n = 0;
            while (!_stop)
            {
                int got = 0;
                while (got < frameBytes)
                {
                    int r = stdout.Read(buf, 8 + got, frameBytes - got);
                    if (r <= 0) { if (!_stop) _onError("the video stream ended"); return; }
                    got += r;
                }
                string file = System.IO.Path.Combine(dir, $"{_tag}_{n++ % 3}.rgba");
                File.WriteAllBytes(file, buf);
                _onFrame(file);
            }
        }
        catch (Exception ex) { if (!_stop) _onError(ex.Message); }
    }

    public void Dispose()
    {
        _stop = true;
        try { if (_proc != null && !_proc.HasExited) _proc.Kill(true); } catch { }
        _proc?.Dispose();
    }
}
