using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace HENGINE.Engine.App.Ui.Bridge
{
    public class UiBridgeColorPhotoViewModel
    {
        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void BridgeColor_OcioTransform(IntPtr cfg, string src, string dst, IntPtr rgba_buf, int pixel_count);

        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void BridgeColor_ApplyLut(string lut_path, IntPtr rgba_buf, int pixel_count);

        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern bool BridgeColor_LibRawDecode(string path, IntPtr out_rgb, out int out_w, out int out_h);
    }

    public class ColorGradeViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public ObservableCollection<string> ColorSpaces { get; set; } = new ObservableCollection<string>();
        public string? SrcSpace { get; set; }
        public string? DstSpace { get; set; }

        public float Exposure { get; set; }
        public float Contrast { get; set; }
        public float Saturation { get; set; }
        public float Lift { get; set; }
        public float Gamma { get; set; }
        public float Gain { get; set; }

        public void ExecuteApplyGrade()
        {
            Task.Run(() =>
            {
                if (SrcSpace != null && DstSpace != null)
                {
                    UiBridgeColorPhotoViewModel.BridgeColor_OcioTransform(IntPtr.Zero, SrcSpace, DstSpace, IntPtr.Zero, 0);
                }
            });
        }

        public void ExecuteApplyLut(string path)
        {
            Task.Run(() =>
            {
                UiBridgeColorPhotoViewModel.BridgeColor_ApplyLut(path, IntPtr.Zero, 0);
            });
        }
    }

    public class RawImportViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public string? FilePath { get; set; }
        public float Iso { get; set; }
        public float Shutter { get; set; }
        public float WbR { get; set; }
        public float WbB { get; set; }

        public void ExecuteLoadRaw()
        {
            Task.Run(() =>
            {
                int w, h;
                if (FilePath != null)
                {
                    UiBridgeColorPhotoViewModel.BridgeColor_LibRawDecode(FilePath, IntPtr.Zero, out w, out h);
                }
                Dispatcher.UIThread.Post(() =>
                {
                    // Draw to bitmap
                });
            });
        }
    }

    public class IccProfileViewModel
    {
        public ObservableCollection<string> Profiles { get; set; } = new ObservableCollection<string>();
        public string? SelectedProfile { get; set; }
    }

    public class ScopeViewModel
    {
        // Preview bitmaps (WPF WriteableBitmap removed — wire up Avalonia WriteableBitmap if needed)
    }
}
