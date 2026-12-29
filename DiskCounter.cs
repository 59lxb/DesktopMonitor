using System.Runtime.InteropServices;

namespace DesktopMonitor;

sealed class DiskCounter : IDisposable
{
    IntPtr query;
    IntPtr counter;

    public DiskCounter()
    {
        // 英文计数器接口由 Windows 负责映射到本地化的名称。
        if (PdhOpenQueryW(null, 0, out query) == 0 &&
            PdhAddEnglishCounterW(query, @"\PhysicalDisk(_Total)\Disk Bytes/sec", 0, out counter) == 0)
            PdhCollectQueryData(query);
    }

    public float? Read()
    {
        if (counter == IntPtr.Zero || PdhCollectQueryData(query) != 0) return null;
        // PDH_FMT_DOUBLE 以双精度返回每秒读写字节数。首轮采样可能还没有有效差值。
        if (PdhGetFormattedCounterValue(counter, 0x200, IntPtr.Zero, out var result) != 0 ||
            result.Status > 1 || result.Value < 0 || !double.IsFinite(result.Value)) return null;
        return (float)result.Value;
    }

    public void Dispose()
    {
        if (query != IntPtr.Zero) PdhCloseQuery(query);
    }

    [StructLayout(LayoutKind.Explicit)]
    struct CounterValue
    {
        [FieldOffset(0)] public uint Status;
        [FieldOffset(8)] public double Value;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern uint PdhOpenQueryW(string? source, nint data, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern uint PdhAddEnglishCounterW(IntPtr query, string path, nint data, out IntPtr counter);

    [DllImport("pdh.dll")]
    static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll")]
    static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out CounterValue value);

    [DllImport("pdh.dll")]
    static extern uint PdhCloseQuery(IntPtr query);
}
