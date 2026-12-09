using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace HENGINE.Engine.App.Ui.Bridge
{
    public enum ConnectionState { Disconnected, Connecting, Connected, Error }
    public enum JobStatus { Pending, Running, Done, Failed }

    public class UiBridgeNetworkViewModel
    {
        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int BridgeNet_GnsGetState(IntPtr conn);

        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern float BridgeNet_EnetGetRtt(IntPtr peer);

        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern float BridgeNet_EnetGetPacketLoss(IntPtr peer);

        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int BridgeNet_ZmqGetPendingMessages(IntPtr sock);

        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int BridgePipeline_OpenCueGetJobs(IntPtr out_names, IntPtr out_states, int max);

        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr BridgePipeline_UsdLiveLinkConnect(string host, int port);

        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int BridgeNet_Lz4Compress(IntPtr src, int src_size, IntPtr dst, int dst_max);

        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int BridgeNet_ZstdCompress(IntPtr src, int src_size, IntPtr dst, int dst_max, int level);
    }

    public class NetworkStatusViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public ConnectionState ConnectionState { get; set; }
        public float Rtt { get; set; }
        public float PacketLoss { get; set; }
        public int PendingMessages { get; set; }
        // Avalonia.Threading.DispatcherTimer replaces System.Windows.Threading.DispatcherTimer
        private DispatcherTimer PollingTimer;

        public NetworkStatusViewModel()
        {
            PollingTimer = new DispatcherTimer();
            PollingTimer.Interval = TimeSpan.FromMilliseconds(250);
            PollingTimer.Tick += OnTick;
            PollingTimer.Start();
        }

        private async void OnTick(object? sender, EventArgs e)
        {
            await Task.Run(() =>
            {
                Rtt = UiBridgeNetworkViewModel.BridgeNet_EnetGetRtt(IntPtr.Zero);
                PacketLoss = UiBridgeNetworkViewModel.BridgeNet_EnetGetPacketLoss(IntPtr.Zero);
                PendingMessages = UiBridgeNetworkViewModel.BridgeNet_ZmqGetPendingMessages(IntPtr.Zero);
            });
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Rtt)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PacketLoss)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PendingMessages)));
        }
    }

    public class RenderFarmViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public ObservableCollection<RenderJobViewModel> Jobs { get; set; } = new ObservableCollection<RenderJobViewModel>();

        public void ExecuteRefresh()
        {
            Task.Run(() =>
            {
                // Call BridgePipeline_OpenCueGetJobs
                Dispatcher.UIThread.Post(() =>
                {
                    // Update Jobs collection
                });
            });
        }
    }

    public class RenderJobViewModel
    {
        public string? Name { get; set; }
        public JobStatus Status { get; set; }
    }

    public class LiveLinkViewModel
    {
        public string? Host { get; set; }
        public int Port { get; set; }
        public bool IsConnected { get; set; }
        public int PrimCount { get; set; }

        public void ExecuteConnect()
        {
            Task.Run(() =>
            {
                if (Host != null)
                {
                    IntPtr stage = UiBridgeNetworkViewModel.BridgePipeline_UsdLiveLinkConnect(Host, Port);
                }
            });
        }
    }

    public class CompressionStatsViewModel
    {
        public float Lz4Ratio { get; set; }
        public float ZstdRatio { get; set; }
        public int ZstdLevel { get; set; }

        public void ExecuteBenchmark()
        {
            Task.Run(() =>
            {
                // Benchmark compression logic using BridgeNet_Lz4Compress and ZstdCompress
            });
        }
    }
}
