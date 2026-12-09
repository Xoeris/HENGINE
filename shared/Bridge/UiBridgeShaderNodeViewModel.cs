using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace HENGINE.Engine.App.Ui.Bridge
{
    public class UiBridgeShaderNodeViewModel
    {
        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr BridgeShader_MaterialXLoad(string path);

        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern bool BridgeShader_GlslangCompile(string glsl_src, int stage, IntPtr out_spirv, ref int out_size);
    }

    public class ShaderGraphViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public ObservableCollection<ShaderNodeViewModel> Nodes { get; set; } = new ObservableCollection<ShaderNodeViewModel>();
        public ObservableCollection<ShaderEdgeViewModel> Edges { get; set; } = new ObservableCollection<ShaderEdgeViewModel>();

        private string? _compileOutput;
        public string? CompileOutput
        {
            get => _compileOutput;
            set
            {
                _compileOutput = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CompileOutput)));
            }
        }
        public string? TargetLanguage { get; set; }

        public void ExecuteCompileGlsl(string src, int stage)
        {
            Task.Run(() =>
            {
                int size = 512 * 1024;
                IntPtr pinnedSpirv = Marshal.AllocHGlobal(size);
                bool success = UiBridgeShaderNodeViewModel.BridgeShader_GlslangCompile(src, stage, pinnedSpirv, ref size);
                Marshal.FreeHGlobal(pinnedSpirv);
                Dispatcher.UIThread.Post(() =>
                {
                    CompileOutput = success ? "OK" : "Errors";
                });
            });
        }
    }

    public class ShaderNodeViewModel
    {
        public string? Id { get; set; }
        public string? NodeType { get; set; }
        public HzVec2 Position { get; set; }
        public ObservableCollection<ShaderPortViewModel> Ports { get; set; } = new ObservableCollection<ShaderPortViewModel>();
    }

    public class ShaderEdgeViewModel
    {
        public string? FromNodeId { get; set; }
        public string? ToNodeId { get; set; }
    }

    public class ShaderPortViewModel
    {
        public string? Name { get; set; }
        public bool IsOutput { get; set; }
    }

    public class MaterialXViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public string? FilePath { get; set; }
        public ObservableCollection<string> NodeNames { get; set; } = new ObservableCollection<string>();

        public void ExecuteLoad()
        {
            Task.Run(() =>
            {
                if (FilePath != null)
                {
                    UiBridgeShaderNodeViewModel.BridgeShader_MaterialXLoad(FilePath);
                }
            });
        }
    }
}
