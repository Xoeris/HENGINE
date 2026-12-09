using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace HENGINE.Engine.App.Ui.Bridge
{
    public class UiBridgeTimelineViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void BridgeAnim_SampleOzz(IntPtr anim_handle, float time, IntPtr out_matrices, int joint_count);

        public ObservableCollection<TrackViewModel> Tracks { get; set; } = new ObservableCollection<TrackViewModel>();

        private double _currentTime;
        public double CurrentTime
        {
            get => _currentTime;
            set
            {
                _currentTime = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentTime)));
                Task.Run(() => SampleAnimation((float)value));
            }
        }

        public int TotalFrames { get; } = 100;

        private void SampleAnimation(float time)
        {
            IntPtr handle = IntPtr.Zero;
            IntPtr matrices = IntPtr.Zero;
            BridgeAnim_SampleOzz(handle, time, matrices, 1);
            Dispatcher.UIThread.Post(() =>
            {
                // Update UI after native call
            });
        }
    }

    public class PlayheadViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        private bool _isPlaying;
        public bool IsPlaying
        {
            get => _isPlaying;
            set
            {
                _isPlaying = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPlaying)));
            }
        }

        private double _currentTime;
        public double CurrentTime
        {
            get => _currentTime;
            set
            {
                _currentTime = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentTime)));
            }
        }

        private double _maxTime = 10.0;
        public double MaxTime
        {
            get => _maxTime;
            set
            {
                _maxTime = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MaxTime)));
            }
        }

        public async Task LoadUSDStageAsync(string path)
        {
            await Task.Delay(100);
        }

        public async Task ExportGLTFAsync(string path)
        {
            await Task.Delay(100);
        }
    }

    public class TrackViewModel
    {
        public string? Name { get; set; }
        public string? Color { get; set; }
        public ObservableCollection<ClipViewModel> Clips { get; set; } = new ObservableCollection<ClipViewModel>();
    }

    public class ClipViewModel
    {
        public int StartFrame { get; set; }
        public int EndFrame { get; set; }
        public string? Label { get; set; }
        public string? LibrarySource { get; set; }
    }

    public class BoneViewModel
    {
        public string? Name { get; set; }
        public HzMat4 LocalTransform { get; set; }
    }
}
