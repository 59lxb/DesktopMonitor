using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DesktopMonitor;

sealed class ForegroundFps
{
    // Windows 图形运行时的 Present_Start 事件，按调用进程和交换链统计提交帧。
    static readonly Guid Dxgi = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    static readonly Guid D3d9 = new("783ACA0A-790E-4D7F-8451-AA850511C6B9");
    readonly Dictionary<ulong, (double First, double Last, int Count)> chains = new();
    int target;
    long start;
    string fps = "--";

    public void Run(CancellationToken stop)
    {
        try
        {
            using var session = new TraceEventSession("DesktopMonitor-FPS-" + Environment.ProcessId);
            using var registration = stop.Register(() => session.Stop());
            if (stop.IsCancellationRequested) return;
            session.Source.AllEvents += OnEvent;
            session.EnableProvider(Dxgi, TraceEventLevel.Verbose, 2,
                new TraceEventProviderOptions { EventIDsToEnable = [42, 55] });
            session.EnableProvider(D3d9, TraceEventLevel.Verbose, 2,
                new TraceEventProviderOptions { EventIDsToEnable = [1] });
            session.Source.Process();
        }
        catch (Exception ex)
        {
            // 缺少 ETW 权限或会话资源时，其他硬件指标仍可正常采集。
            Trace.WriteLine(ex);
        }
    }

    void OnEvent(TraceEvent data)
    {
        if (data.ProcessID != Volatile.Read(ref target)) return;
        bool dxgi = data.ProviderGuid == Dxgi && (int)data.ID is 42 or 55;
        if (!dxgi && (data.ProviderGuid != D3d9 || (int)data.ID != 1)) return;
        int size = data.PointerSize;
        if (data.EventDataLength < size + sizeof(int)) return;
        var bytes = data.EventData();
        // 首字段为指针宽度的交换链地址，其后是呈现标志。DXGI_PRESENT_TEST 只测试状态。
        if (dxgi && (BitConverter.ToUInt32(bytes, size) & 1) != 0) return;
        ulong chain = size == 8 ? BitConverter.ToUInt64(bytes) : BitConverter.ToUInt32(bytes);
        lock (chains)
        {
            // ETW 回调可能延迟到达，使用与 Stopwatch 相同的 QPC 时钟排除旧帧。
#pragma warning disable CS0618
            if (data.ProcessID != target || data.TimeStampQPC < start) return;
#pragma warning restore CS0618
            // ETW 按缓冲区批量投递，帧间隔必须取自事件时间，不能用回调到达时间。
            double time = data.TimeStampRelativeMSec;
            if (chains.TryGetValue(chain, out var frames))
                chains[chain] = (frames.First, time, frames.Count + 1);
            else
                chains[chain] = (time, time, 1);
        }
    }

    public string Read()
    {
        GetWindowThreadProcessId(GetForegroundWindow(), out int pid);
        if (pid == Environment.ProcessId) pid = 0;
        lock (chains)
        {
            long now = Stopwatch.GetTimestamp();
            if (target != pid)
            {
                target = pid;
                fps = "--";
            }
            else
            {
                double seconds = Stopwatch.GetElapsedTime(start, now).TotalSeconds;
                if (seconds < 1) return fps;
                // 同一进程可能同时绘制游戏和辅助窗口，取最活跃的交换链避免重复计数。
                var frames = chains.Count == 0 ? default : chains.Values.MaxBy(value => value.Count);
                if (frames.Last <= frames.First && seconds < 2) return fps;
                fps = frames.Last <= frames.First ? "--" :
                    $"{(frames.Count - 1) * 1000 / (frames.Last - frames.First):0}";
            }
            start = now;
            chains.Clear();
            return fps;
        }
    }

    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);
}
