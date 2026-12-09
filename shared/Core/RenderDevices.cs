using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace HENGINE.Core;

/// <summary>
/// The machine's render devices for the Aetheris Render Devices preference (Blender's "Cycles Render Devices"):
/// the CPU plus every GPU. Read from the registry on Windows, /proc and /sys on Linux, sysctl on macOS.
/// Backends: None (CPU) and GPU Compute (Aetheris' OpenGL 4.3 compute kernel, any vendor) work today; CUDA /
/// OptiX / HIP / oneAPI are listed like Blender's but have no native kernels yet, so they can't be chosen.
/// </summary>
public static class RenderDevices
{
    public enum Vendor { Cpu, Nvidia, Amd, Intel, Apple, Other }
    public sealed record Device(string Name, Vendor Vendor);

    public static readonly (string Id, string Label)[] Backends =
        { ("none", "None"), ("gpu", "GPU Compute"), ("cuda", "CUDA"), ("optix", "OptiX"), ("hip", "HIP"), ("oneapi", "oneAPI") };

    /// Backends Aetheris can render with today.
    public static bool Implemented(string backend) => backend is "none" or "gpu";

    /// The device the engine reported rendering on ("CPU", "GPU: <renderer>", or why the GPU fell back).
    public static string ActiveInfo
    {
        get => _active;
        set { _active = value; ActiveChanged?.Invoke(); }
    }
    private static string _active = "";
    public static event Action? ActiveChanged;

    private static List<Device>? _cache;

    public static IReadOnlyList<Device> All => _cache ??= Detect();

    /// Devices a backend can use: GPUs of its vendor plus the CPU (Blender lists the CPU under every backend).
    public static IEnumerable<Device> For(string backend) => backend switch
    {
        "none" => All.Where(d => d.Vendor == Vendor.Cpu),
        "gpu" => All.Where(d => d.Vendor != Vendor.Cpu),
        "cuda" => All.Where(d => d.Vendor is Vendor.Nvidia or Vendor.Cpu),
        "optix" => All.Where(d => (d.Vendor == Vendor.Nvidia && IsRtx(d.Name)) || d.Vendor == Vendor.Cpu),
        "hip" => All.Where(d => d.Vendor is Vendor.Amd or Vendor.Cpu),
        "oneapi" => All.Where(d => (d.Vendor == Vendor.Intel && d.Name.Contains("Arc", StringComparison.OrdinalIgnoreCase)) || d.Vendor == Vendor.Cpu),
        _ => Enumerable.Empty<Device>(),
    };

    /// A backend is offered when this machine has a GPU it could drive.
    public static bool HasGpuFor(string backend) => backend != "none" && For(backend).Any(d => d.Vendor != Vendor.Cpu);

    private static bool IsRtx(string name) => name.Contains("RTX", StringComparison.OrdinalIgnoreCase) || name.Contains("Quadro", StringComparison.OrdinalIgnoreCase);

    public static Vendor VendorOf(string name)
    {
        string n = name.ToLowerInvariant();
        if (n.Contains("nvidia") || n.Contains("geforce") || n.Contains("quadro") || n.Contains("rtx")) return Vendor.Nvidia;
        if (n.Contains("amd") || n.Contains("radeon")) return Vendor.Amd;
        if (n.Contains("intel")) return Vendor.Intel;
        if (n.Contains("apple")) return Vendor.Apple;
        return Vendor.Other;
    }

    private static List<Device> Detect()
    {
        var list = new List<Device>();
        try
        {
            foreach (var g in Gpus().Distinct(StringComparer.OrdinalIgnoreCase)) list.Add(new Device(g, VendorOf(g)));
        }
        catch { }
        string cpu = "CPU";
        try { cpu = CpuName() ?? cpu; } catch { }
        list.Add(new Device(cpu, Vendor.Cpu));
        return list;
    }

    private static IEnumerable<string> Gpus()
    {
        if (OperatingSystem.IsWindows())
        {
            const string cls = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
            using var root = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(cls);
            if (root == null) yield break;
            foreach (var sub in root.GetSubKeyNames().Where(k => k.Length == 4 && k.All(char.IsDigit)))
            {
                using var k = root.OpenSubKey(sub);
                if (k?.GetValue("DriverDesc") is string d && d.Length > 0 && !d.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase)
                    && !d.Contains("Remote Display", StringComparison.OrdinalIgnoreCase))
                    yield return d.Trim();
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            // /sys/bus/pci/devices/*/class 0x03xxxx = display controller; vendor id gives the maker
            const string pci = "/sys/bus/pci/devices";
            if (!Directory.Exists(pci)) yield break;
            foreach (var dev in Directory.GetDirectories(pci))
            {
                string cls = TryRead(Path.Combine(dev, "class"));
                if (!cls.StartsWith("0x03")) continue;
                string v = TryRead(Path.Combine(dev, "vendor"));
                yield return v switch { "0x10de" => "NVIDIA GPU", "0x1002" => "AMD Radeon GPU", "0x8086" => "Intel GPU", _ => "GPU" };
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            string brand = Sysctl("machdep.cpu.brand_string");
            if (brand.StartsWith("Apple", StringComparison.OrdinalIgnoreCase)) yield return brand + " GPU";
        }
    }

    private static string? CpuName()
    {
        if (OperatingSystem.IsWindows())
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return (k?.GetValue("ProcessorNameString") as string)?.Trim();
        }
        if (OperatingSystem.IsLinux())
            return File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name"))?.Split(':', 2)[1].Trim();
        if (OperatingSystem.IsMacOS()) return Sysctl("machdep.cpu.brand_string");
        return null;
    }

    private static string TryRead(string path) { try { return File.ReadAllText(path).Trim(); } catch { return ""; } }

    private static string Sysctl(string key)
    {
        try
        {
            var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("sysctl", "-n " + key) { RedirectStandardOutput = true, UseShellExecute = false });
            string s = p!.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(2000);
            return s;
        }
        catch { return ""; }
    }

    // ── setting: the chosen backend ──
    public static string Backend
    {
        get => EngineSettings.GetString(EngineSettings.AetherisBackend, "none");
        set => EngineSettings.Set(EngineSettings.AetherisBackend, value);
    }
}
