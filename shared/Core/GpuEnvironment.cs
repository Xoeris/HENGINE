using System;
using System.Diagnostics;
using System.IO;

namespace HENGINE.Core;

/// <summary>
/// Linux hybrid-GPU laptops: start a child process on the discrete GPU (PRIME render offload, the same variables
/// prime-run sets). They must be in the child's environment at start: libGL / libEGL / the Vulkan loader read them
/// when they load, and Environment.SetEnvironmentVariable does not change the native environment of a running process.
/// HENGINE_GPU=integrated keeps children on the integrated GPU. Windows uses GpuPreference instead.
/// </summary>
public static class GpuEnvironment
{
    public static bool PreferDiscrete =>
        OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("HENGINE_GPU") != "integrated";

    public static void Apply(ProcessStartInfo psi)
    {
        if (!PreferDiscrete) return;
        if (File.Exists("/proc/driver/nvidia/version"))
        {
            psi.Environment["__NV_PRIME_RENDER_OFFLOAD"] = "1";
            psi.Environment["__GLX_VENDOR_LIBRARY_NAME"] = "nvidia";
            psi.Environment["__VK_LAYER_NV_optimus"] = "NVIDIA_only";
            psi.Environment["__EGL_VENDOR_LIBRARY_FILENAMES"] = "/usr/share/glvnd/egl_vendor.d/10_nvidia.json";
        }
        else
        {
            psi.Environment["DRI_PRIME"] = "1";   // Mesa: the other (discrete AMD / Intel Arc) GPU
        }
    }
}
