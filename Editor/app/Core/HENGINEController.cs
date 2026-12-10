using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace HENGINE.Core
{
    public class HENGINEController : IDisposable
    {
        private Process? _engineProcess;
        private static readonly Regex AnsiEscapePattern = new Regex(@"\x1B(?:\[[0-9;]*[a-zA-Z]|[^\[a-zA-Z])", RegexOptions.Compiled);

        public event EventHandler<string>? LogMessage;
        public event EventHandler<string>? MessageReceived;

        public HENGINEController() { }

        public async Task StartEngineAsync(string mode = "editor")
        {
            if (_engineProcess != null && !_engineProcess.HasExited)
                return;

            // HENGINE Core: the C++ engine process (HENGINECore.exe). It speaks one JSON message per line on stdin / stdout.
            string coreExe = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "HENGINECore.exe" : "HENGINECore");
            if (!File.Exists(coreExe))
            {
                Log($"[HENGINE] The engine is missing: {coreExe}");
                return;
            }
            await Task.Run(() => GpuPreference.Apply(coreExe));   // GPU Compute: the engine process on the High performance GPU
            StartProcess(new ProcessStartInfo
            {
                FileName = coreExe,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory,
                StandardOutputEncoding = System.Text.Encoding.UTF8, StandardInputEncoding = new System.Text.UTF8Encoding(false),
            }.WithDiscreteGpu(), "[Core] HENGINE Core (C++ engine) started.");
        }

        private void StartProcess(ProcessStartInfo psi, string startedMessage)
        {
            _engineProcess = new Process { StartInfo = psi, EnableRaisingEvents = true };

            _engineProcess.OutputDataReceived += (s, e) =>
            {
                if (string.IsNullOrWhiteSpace(e.Data)) return;
                var data = StripAnsi(e.Data);
                if (data.Trim().StartsWith("{") && data.Trim().EndsWith("}"))
                {
                    if (data.Contains("\"hello\"")) CheckHello(data);
                    MessageReceived?.Invoke(this, data);
                }
                else
                    Log($"[HENGINE] {data}");
            };

            _engineProcess.ErrorDataReceived += (s, e) =>
            {
                if (string.IsNullOrWhiteSpace(e.Data)) return;
                Log($"[HENGINE] ERR> {StripAnsi(e.Data)}");
            };

            _engineProcess.Exited += (s, e) =>
            {
                Log($"[HENGINE] Engine process exited with code {_engineProcess?.ExitCode}");
            };

            if (!_engineProcess.Start())
            {
                Log("[HENGINE] Failed to start engine process.");
                return;
            }

            EngineJob.Add(_engineProcess);
            _engineProcess.BeginOutputReadLine();
            _engineProcess.BeginErrorReadLine();

            Log(startedMessage);
            SendMessage($"{{\"type\": \"ipc_hello\", \"protocol\": {HipcProtocolVersion}}}");
        }

        // HIPC protocol version (ARCHITECTURE §26.5). Must equal HIPC_PROTOCOL_VERSION in intern/engine-host/hz_ipc.h
        // (tests/hipc_version.sh checks both sides, Rule 18).
        public const int HipcProtocolVersion = 1;

        // The engine's reply to ipc_hello: a mismatched engine is reported in the Console instead of failing silently.
        private void CheckHello(string json)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (!root.TryGetProperty("type", out var t) || t.GetString() != "hello") return;
                int theirs = root.TryGetProperty("protocol", out var p) && p.TryGetInt32(out int v) ? v : 0;
                Log(theirs == HipcProtocolVersion
                    ? $"[HENGINE] HIPC protocol {theirs} OK"
                    : $"[HENGINE] HIPC protocol mismatch: editor {HipcProtocolVersion}, engine {theirs} - update the Editor and HENGINECore together");
            }
            catch (System.Text.Json.JsonException) { }
        }

        // Raised for every outgoing message (whether or not an engine is running) - lets tests and tools
        // observe the editor -> engine traffic.
        public event Action<string>? MessageSent;

        public void SendMessage(string json)
        {
            MessageSent?.Invoke(json);
            if (_engineProcess != null && !_engineProcess.HasExited)
                _engineProcess.StandardInput.WriteLine(json);
        }

        public Task ExecuteCommandAsync(string args) => StartEngineAsync(args);

        private static string StripAnsi(string text) => AnsiEscapePattern.Replace(text, string.Empty);

        private void Log(string message) => LogMessage?.Invoke(this, message);

        public void Dispose()
        {
            if (_engineProcess != null && !_engineProcess.HasExited)
            {
                // stop the engine and anything it started
                try { _engineProcess.Kill(entireProcessTree: true); } catch { }
                _engineProcess.Dispose();
            }
            _engineProcess = null;
        }
    }

    static class StartInfoGpu
    {
        public static ProcessStartInfo WithDiscreteGpu(this ProcessStartInfo psi) { GpuEnvironment.Apply(psi); return psi; }
    }

    // A Windows job object that kills its processes when the editor's handle to it closes - i.e. when the
    // editor exits for any reason, including a crash or being killed from Task Manager - so an engine
    // process can never outlive the editor and keep the viewport DLL locked. The engine is added right after it starts.
    internal static class EngineJob
    {
        const int JobObjectExtendedLimitInformation = 9;
        const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

        [StructLayout(LayoutKind.Sequential)]
        struct BASIC_LIMIT
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct IO_COUNTERS { public ulong a, b, c, d, e, f; }
        [StructLayout(LayoutKind.Sequential)]
        struct EXTENDED_LIMIT
        {
            public BASIC_LIMIT Basic;
            public IO_COUNTERS Io;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr attrs, string? name);
        [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int cls, ref EXTENDED_LIMIT info, int size);
        [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        static readonly Lazy<IntPtr> Job = new(() =>
        {
            if (!OperatingSystem.IsWindows()) return IntPtr.Zero;
            IntPtr job = CreateJobObject(IntPtr.Zero, null);   // handle intentionally kept for the editor's lifetime
            if (job == IntPtr.Zero) return IntPtr.Zero;
            var info = new EXTENDED_LIMIT();
            info.Basic.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info, Marshal.SizeOf<EXTENDED_LIMIT>());
            return job;
        });

        public static void Add(Process p)
        {
            try { if (Job.Value != IntPtr.Zero) AssignProcessToJobObject(Job.Value, p.Handle); }
            catch { /* best effort: Dispose still stops the engine on a normal close */ }
        }
    }
}
