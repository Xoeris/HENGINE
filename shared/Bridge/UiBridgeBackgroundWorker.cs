using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace HENGINE.Engine.App.Ui.Bridge
{
    public delegate void ProgressCallback(float progress);
    public delegate void TokenCallback(string token);

    public class UiBridgeBackgroundWorker
    {
        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void BridgeSim_PhysXBake(IntPtr scene, int frames, ProgressCallback on_progress);

        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int BridgeAudio_SoLoudPlay(IntPtr soloud, string path, bool loop);

        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void BridgeAudio_SoLoudStop(IntPtr soloud, int handle);

        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void BridgeAI_OnnxInfer(IntPtr session, float[] input, int in_size, float[] output, int out_size);

        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void BridgeAI_LlamaGenerate(IntPtr ctx, string prompt, TokenCallback on_token);

        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void BridgeAI_CvProcessFrame(IntPtr in_bgra, int w, int h, string op, IntPtr out_bgra);
    }

    public class PhysicsWorkerViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public bool IsSimulating { get; set; }
        public float SimProgress { get; set; }
        public int BodyCount { get; set; }

        public void ExecuteBake()
        {
            Task.Run(() =>
            {
                UiBridgeBackgroundWorker.BridgeSim_PhysXBake(IntPtr.Zero, 100, progress =>
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        SimProgress = progress;
                        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SimProgress)));
                    });
                });
            });
        }
    }

    public class AudioMixerViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public ObservableCollection<AudioSourceViewModel> Sources { get; set; } = new ObservableCollection<AudioSourceViewModel>();
        public ObservableCollection<string> OutputDevices { get; set; } = new ObservableCollection<string>();
    }

    public class AudioSourceViewModel
    {
        public string? Name { get; set; }
        public float Volume { get; set; }
        public float Pan { get; set; }
        public bool IsPlaying { get; set; }
    }

    public class AiInferenceViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public string? ModelPath { get; set; }
        public bool IsRunning { get; set; }
        public float[]? InputTensor { get; set; }
        public float[]? OutputTensor { get; set; }
        public ObservableCollection<string> LlamaTokens { get; set; } = new ObservableCollection<string>();

        public void ExecuteLlamaGenerate(string prompt)
        {
            Task.Run(() =>
            {
                UiBridgeBackgroundWorker.BridgeAI_LlamaGenerate(IntPtr.Zero, prompt, token =>
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        LlamaTokens.Add(token);
                    });
                });
            });
        }
    }

    public class CvPreviewViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        public void ProcessFrame()
        {
            Task.Run(() =>
            {
                // BridgeAI_CvProcessFrame
                Dispatcher.UIThread.Post(() =>
                {
                    // Update OutputFrame
                });
            });
        }
    }
}
