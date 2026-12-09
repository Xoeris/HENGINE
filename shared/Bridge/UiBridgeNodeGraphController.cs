using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace HENGINE.Engine.App.Ui.Bridge
{
    public class UiBridgeNodeGraphController : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern bool BridgeVfx_DecodeFrame(IntPtr ffmpeg_ctx, IntPtr out_bgra, int width, int height);

        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern bool BridgeVfx_ReadImage(string path, IntPtr out_rgba, out int out_w, out int out_h, out int out_channels);

        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void BridgeVfx_ApplyOcio(IntPtr ocio_cfg, string src_space, string dst_space, IntPtr buf, int pixel_count);

        public ObservableCollection<NodeViewModel> Nodes { get; set; } = new ObservableCollection<NodeViewModel>();
        public ObservableCollection<ConnectionViewModel> Connections { get; set; } = new ObservableCollection<ConnectionViewModel>();
    }

    public class NodeViewModel
    {
        public string? Id { get; set; }
        public string? NodeType { get; set; }
        public HzVec2 Position { get; set; }
        public ObservableCollection<PortViewModel> Ports { get; set; } = new ObservableCollection<PortViewModel>();
        public ObservableCollection<PropertyViewModel> Properties { get; set; } = new ObservableCollection<PropertyViewModel>();
    }

    public class PortViewModel
    {
        public string? Name { get; set; }
        public string? DataType { get; set; }
        public bool IsOutput { get; set; }
    }

    public class ConnectionViewModel
    {
        public string? FromNodeId { get; set; }
        public string? ToNodeId { get; set; }
    }

    public class PropertyViewModel
    {
        public string? Name { get; set; }
        public string? Value { get; set; }
    }

    public struct HzVec2 { public float X, Y; }

    public class MediaPreviewViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        public void UpdateFromFFmpeg()
        {
            Task.Run(() =>
            {
                // Call BridgeVfx_DecodeFrame
                Dispatcher.UIThread.Post(() =>
                {
                    // Update preview bitmap
                });
            });
        }

        public void UpdateFromOiio()
        {
            Task.Run(() =>
            {
                // Call BridgeVfx_ReadImage
                Dispatcher.UIThread.Post(() =>
                {
                    // Update preview bitmap
                });
            });
        }
    }

    public class OcioViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public ObservableCollection<string> ColorSpaces { get; set; } = new ObservableCollection<string>();
        public string? SelectedSrcSpace { get; set; }
        public string? SelectedDstSpace { get; set; }

        public void ApplyGrade()
        {
            Task.Run(() =>
            {
                // BridgeVfx_ApplyOcio(...)
            });
        }
    }
}
