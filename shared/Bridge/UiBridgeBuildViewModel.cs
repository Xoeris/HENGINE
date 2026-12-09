using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace HENGINE.Engine.App.Ui.Bridge
{
    public class UiBridgeBuildViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void BridgeBuild_InitPlatform(string target_os, string arch);

        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int BridgeBuild_PackageEngineFiles(string dest_path);

        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern bool BridgeBuild_DeployToDevice(string device_ip);

        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int BridgeBuild_RunCMake(string source_dir, string build_dir);

        public string TargetOS { get; set; } = "Windows";
        public string Architecture { get; set; } = "x64";
        public int BuildProgress { get; set; }

        public void ExecuteRunBuild()
        {
            Task.Run(() =>
            {
                BridgeBuild_InitPlatform(TargetOS, Architecture);
                BridgeBuild_RunCMake("source", "build");
                BridgeBuild_PackageEngineFiles("dist");
            });
        }

        public void ExecuteDeploy(string ipAddress)
        {
            Task.Run(() =>
            {
                BridgeBuild_DeployToDevice(ipAddress);
            });
        }
    }
}
