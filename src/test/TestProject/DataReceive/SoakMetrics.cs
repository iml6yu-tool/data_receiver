using System.Diagnostics;
using System.Net.NetworkInformation;

namespace TestProject.DataReceive;

/// <summary>
/// 单次采样快照：记录进程内存、GC、句柄/线程、CPU、TCP 连接状态以及压测业务计数。
/// </summary>
internal sealed class SoakSample
{
    public int Index { get; set; }
    public string Phase { get; set; } = "";
    public double ElapsedSeconds { get; set; }
    public double WorkingSetMB { get; set; }
    public double PeakWorkingSetMB { get; set; }
    public double PrivateMB { get; set; }
    public double ManagedHeapMB { get; set; }
    public double GcHeapSizeMB { get; set; }
    public int Gen0 { get; set; }
    public int Gen1 { get; set; }
    public int Gen2 { get; set; }
    public int Handles { get; set; }
    public int Threads { get; set; }
    public double CpuCorePercent { get; set; }
    public double CpuTotalPercent { get; set; }
    public int TcpEstablished { get; set; }
    public int TcpCloseWait { get; set; }
    public int TcpTimeWait { get; set; }
    public int TcpOther { get; set; }
    public int TcpTotal { get; set; }
    public int PersistentDisconnected { get; set; }
    public long DataIntervalEvents { get; set; }
    public long DataChangedEvents { get; set; }
    public long ConnectionSuccessEvents { get; set; }
    public long ConnectionFailureEvents { get; set; }
    public long ChurnSuccess { get; set; }
    public long ChurnExpectedFailures { get; set; }
    public long ChurnUnexpectedFailures { get; set; }
    public int DisposedReceiversAlive { get; set; }
}

/// <summary>
/// 进程级采样器。CPU 百分比通过前后两次采样进程 CPU 时间差 / 墙钟时间差计算：
/// CpuCorePercent 表示按单核折算的占用率（100% 表示等价占满 1 个核心），
/// CpuTotalPercent 表示折算到整机多核后的占用率（0~100）。
/// TCP 连接统计通过远端端口过滤，只统计当前压测使用的端口，区分 ESTABLISHED / CLOSE_WAIT / TIME_WAIT。
/// </summary>
internal sealed class SoakMetricsCollector
{
    private const double Mb = 1024d * 1024d;

    private readonly Process process;
    private readonly HashSet<int> monitoredPorts;
    private readonly Stopwatch cpuClock = Stopwatch.StartNew();
    private TimeSpan lastCpuTime;
    private TimeSpan lastClock;

    public SoakMetricsCollector(IEnumerable<int> monitoredPorts)
    {
        this.monitoredPorts = new HashSet<int>(monitoredPorts);
        process = Process.GetCurrentProcess();
        process.Refresh();
        lastCpuTime = process.TotalProcessorTime;
        lastClock = cpuClock.Elapsed;
    }

    public SoakSample Collect(string phase, double elapsedSeconds, int index, bool forceGc = false)
    {
        if (forceGc)
        {
            // 仅在检查点触发完整 GC，用于观察“可回收内存”与是否存在真实保留增长，避免每次采样强制 GC 干扰 CPU
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, true, true);
        }

        process.Refresh();

        var nowClock = cpuClock.Elapsed;
        var nowCpu = process.TotalProcessorTime;
        var wallDeltaMs = (nowClock - lastClock).TotalMilliseconds;
        var cpuDeltaMs = (nowCpu - lastCpuTime).TotalMilliseconds;
        lastClock = nowClock;
        lastCpuTime = nowCpu;

        // 第一次采样或者时间差极小时 CPU 记为 0，避免除零产生异常尖峰
        var cpuCorePercent = wallDeltaMs > 1 ? cpuDeltaMs / wallDeltaMs * 100d : 0d;
        var cpuTotalPercent = cpuCorePercent / Math.Max(1, Environment.ProcessorCount);

        var (established, closeWait, timeWait, other) = CountTcpConnections();
        var gcInfo = GC.GetGCMemoryInfo();

        return new SoakSample
        {
            Index = index,
            Phase = phase,
            ElapsedSeconds = Math.Round(elapsedSeconds, 2),
            WorkingSetMB = Math.Round(process.WorkingSet64 / Mb, 2),
            PeakWorkingSetMB = Math.Round(process.PeakWorkingSet64 / Mb, 2),
            PrivateMB = Math.Round(process.PrivateMemorySize64 / Mb, 2),
            // forceGc 后调用 GetTotalMemory(true) 得到精确的保留堆大小；普通采样用 false，减少 GC 干扰。
            // 某些运行时状态下 GetTotalMemory(false) 可能返回负值，这里做下限保护，避免报告出现负内存值
            ManagedHeapMB = Math.Round(Math.Max(0L, GC.GetTotalMemory(forceGc)) / Mb, 2),
            GcHeapSizeMB = Math.Round(gcInfo.HeapSizeBytes / Mb, 2),
            Gen0 = GC.CollectionCount(0),
            Gen1 = GC.CollectionCount(1),
            Gen2 = GC.CollectionCount(2),
            Handles = process.HandleCount,
            Threads = process.Threads.Count,
            CpuCorePercent = Math.Round(cpuCorePercent, 2),
            CpuTotalPercent = Math.Round(cpuTotalPercent, 2),
            TcpEstablished = established,
            TcpCloseWait = closeWait,
            TcpTimeWait = timeWait,
            TcpOther = other,
            TcpTotal = established + closeWait + timeWait + other
        };
    }

    /// <summary>
    /// 统计压测相关端口的 TCP 连接状态；IPGlobalProperties 在极少数平台/时刻可能抛异常，失败时返回 0 并继续采样
    /// </summary>
    private (int established, int closeWait, int timeWait, int other) CountTcpConnections()
    {
        int established = 0, closeWait = 0, timeWait = 0, other = 0;
        try
        {
            foreach (var connection in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections())
            {
                if (!monitoredPorts.Contains(connection.RemoteEndPoint.Port))
                    continue;

                switch (connection.State)
                {
                    case TcpState.Established:
                        established++;
                        break;
                    case TcpState.CloseWait:
                        closeWait++;
                        break;
                    case TcpState.TimeWait:
                        timeWait++;
                        break;
                    default:
                        other++;
                        break;
                }
            }
        }
        catch
        {
            // 采样失败不应中断压测
        }
        return (established, closeWait, timeWait, other);
    }
}
