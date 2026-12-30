using LibreHardwareMonitor.Hardware;
using System.Diagnostics;
using System.Net.NetworkInformation;

namespace DesktopMonitor;

sealed record Reading(string Cpu = "--°C", string Memory = "--%", string Gpu = "--°C",
    string Disk = "--", string Upload = "--", string Download = "--",
    string CpuLoad = "--%", string GpuLoad = "--%");

static class Sensors
{
    public static void Run(IProgress<Reading> progress, CancellationToken stop)
    {
        var computer = new Computer
        {
            IsCpuEnabled = true,
            IsGpuEnabled = true,
            IsMemoryEnabled = true
        };
        using var disk = new DiskCounter();
        var network = new NetworkTraffic();
        try
        {
            try
            {
                computer.Open();
            }
            catch (Exception ex)
            {
                // 硬件库初始化失败时仍可使用 Windows 的磁盘和网卡统计。
                Trace.WriteLine(ex);
            }
            while (!stop.IsCancellationRequested)
            {
                progress.Report(Sample(computer, disk, network));
                stop.WaitHandle.WaitOne(1000);
            }
        }
        finally
        {
            try
            {
                computer.Close();
            }
            catch (Exception ex)
            {
                Trace.WriteLine(ex);
            }
        }
    }

    static Reading Sample(Computer computer, DiskCounter disk, NetworkTraffic network)
    {
        float? cpu = null, gpu = null, memory = null;
        float? cpuLoad = null, gpuLoad = null;
        foreach (var hardware in computer.Hardware)
        {
            try
            {
                hardware.Update();
            }
            catch (Exception ex)
            {
                // 设备休眠或断开时跳过本次读数，下一轮重新采集。
                Trace.WriteLine(ex);
                continue;
            }

            bool isGpu = hardware.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel;
            foreach (var sensor in hardware.Sensors)
            {
                if (sensor.Value is not float value || !float.IsFinite(value)) continue;
                if (sensor.SensorType == SensorType.Temperature)
                {
                    if (hardware.HardwareType == HardwareType.Cpu &&
                        sensor.Name is "CPU Package" or "Core (Tctl/Tdie)" or "Core (Tdie)" or "Core Max")
                        cpu = Math.Max(cpu ?? value, value);
                    if (isGpu && sensor.Name == "GPU Core")
                        gpu = Math.Max(gpu ?? value, value);
                }
                if (sensor.SensorType != SensorType.Load || value is < 0 or > 100) continue;
                if (hardware.HardwareType == HardwareType.Cpu && sensor.Name == "CPU Total")
                    cpuLoad = Math.Max(cpuLoad ?? value, value);
                // 多显卡取最高核心负载，避免把各引擎的占用率相加。
                if (isGpu && sensor.Name == "GPU Core")
                    gpuLoad = Math.Max(gpuLoad ?? value, value);
                if (hardware.HardwareType == HardwareType.Memory && sensor.Name == "Memory")
                    memory = value;
            }
        }

        var (upload, download) = network.Read();
        return new Reading(Temperature(cpu), Percent(memory), Temperature(gpu),
            Speed(disk.Read()), Speed(upload), Speed(download), Percent(cpuLoad), Percent(gpuLoad));
    }

    static string Percent(float? value) => value is null ? "--%" : $"{value:0}%";

    static string Temperature(float? value) => value is null ? "--°C" : $"{value:0}°C";

    static string Speed(float? bytes)
    {
        if (bytes is not float value) return "--";
        // 以 1024 字节为单位，限制显示长度以适应截图的窄列。
        float rate = value / 1024;
        foreach (char unit in "KMG")
        {
            if (rate < 999.5f || unit == 'G')
                return rate is >= 1 and < 10 ? $"{rate:0.0}{unit}/S" : $"{rate:0}{unit}/S";
            rate /= 1024;
        }
        return "--";
    }
}

sealed class NetworkTraffic
{
    Dictionary<string, (long Sent, long Received)> previous = new();
    long lastTick = Stopwatch.GetTimestamp();

    public (float?, float?) Read()
    {
        var current = new Dictionary<string, (long Sent, long Received)>();
        long sent = 0, received = 0;
        long now = Stopwatch.GetTimestamp();
        double seconds = Stopwatch.GetElapsedTime(lastTick, now).TotalSeconds;
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211))
                    continue;
                var stats = nic.GetIPStatistics();
                current[nic.Id] = (stats.BytesSent, stats.BytesReceived);
                // 新接入的网卡先建立基线，防止把历史流量计入瞬时速率。
                if (!previous.TryGetValue(nic.Id, out var old)) continue;
                sent += Math.Max(0, stats.BytesSent - old.Sent);
                received += Math.Max(0, stats.BytesReceived - old.Received);
            }
        }
        catch (NetworkInformationException)
        {
            return (null, null);
        }
        previous = current;
        lastTick = now;
        if (seconds <= 0) return (null, null);
        return ((float)(sent / seconds), (float)(received / seconds));
    }
}
