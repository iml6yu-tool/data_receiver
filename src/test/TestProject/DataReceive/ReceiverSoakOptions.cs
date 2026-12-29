using S7.Net;

namespace TestProject.DataReceive;

/// <summary>
/// 长时间稳定性压测参数。
/// 默认运行 30 分钟，同时维持一批可连接 receiver（Modbus TCP 模拟器 + 真实 PLC）和一批必然失败的 receiver，
/// 并按周期反复建立/释放连接，用于观察连接、内存和 CPU 是否会持续增长。
/// 所有参数均支持通过环境变量覆盖，便于先跑短时冒烟再跑长稳。
/// </summary>
internal sealed class ReceiverSoakOptions
{
    public TimeSpan Duration { get; init; } = TimeSpan.FromMinutes(30);
    public TimeSpan Warmup { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan SampleInterval { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan ChurnInterval { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>持续保持连接并轮询的 Modbus TCP receiver 数量（指向本地模拟器 localhost:502）</summary>
    public int ModbusConnectedReceivers { get; init; } = 6;

    /// <summary>持续保持连接并轮询的真实 PLC receiver 数量</summary>
    public int PlcConnectedReceivers { get; init; } = 1;

    /// <summary>指向未监听本地端口的 Modbus TCP receiver 数量（验证失败连接的重试路径不泄漏资源）</summary>
    public int FailingModbusReceivers { get; init; } = 6;

    /// <summary>指向未监听本地端口的 PLC receiver 数量（快速连接失败场景）</summary>
    public int FailingPlcClosedPortReceivers { get; init; } = 2;

    /// <summary>指向不可达 IP 的 PLC receiver 数量（连接超时场景）</summary>
    public int FailingPlcUnreachableReceivers { get; init; } = 1;

    /// <summary>每轮链接抖动批量建立并释放的 Modbus TCP 连接数量</summary>
    public int ChurnModbusBatch { get; init; } = 4;

    /// <summary>每隔多少轮抖动执行一次真实 PLC 的连接/读取/释放</summary>
    public int ChurnPlcEveryNCycles { get; init; } = 2;

    /// <summary>是否启用真实 PLC 相关压测项；关闭后只压测 Modbus TCP 模拟器与失败连接</summary>
    public bool PlcEnabled { get; init; } = true;

    public string ModbusHost { get; init; } = ReceiverIntegrationTestEnvironment.ModbusHost;
    public int ModbusPort { get; init; } = ReceiverIntegrationTestEnvironment.ModbusPort;
    public byte ModbusSlaveId { get; init; } = ReceiverIntegrationTestEnvironment.ModbusSlaveId;

    public string PlcHost { get; init; } = ReceiverIntegrationTestEnvironment.PlcHost;
    public int PlcPort { get; init; } = ReceiverIntegrationTestEnvironment.PlcPort;
    public CpuType PlcCpuType { get; init; } = ReceiverIntegrationTestEnvironment.PlcCpuType;
    public int PlcRack { get; init; } = ReceiverIntegrationTestEnvironment.PlcRack;
    public int PlcSlot { get; init; } = ReceiverIntegrationTestEnvironment.PlcSlot;

    /// <summary>不可达 PLC 压测目标地址，默认使用同网段未分配的地址以触发连接超时</summary>
    public string UnreachablePlcHost { get; init; } = "192.168.100.254";

    /// <summary>报告输出目录，默认写入 TestProject/TestResults/soak（已被 .gitignore 忽略）</summary>
    public string ReportDirectory { get; init; } = Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "TestResults", "soak"));

    /// <summary>失败连接的 Modbus 端口列表，使用本机未监听的高位端口，失败快且不影响业务端口</summary>
    public IReadOnlyList<int> FailingModbusPorts { get; init; } = new[] { 1502, 1503, 1504, 1505, 1506, 1507 };

    /// <summary>失败 PLC receiver 使用的本机未监听端口列表</summary>
    public IReadOnlyList<int> FailingPlcPorts { get; init; } = new[] { 1102, 1103 };

    // 判定阈值：默认值偏宽松，只用于识别持续增长/明显泄漏，而不是拦截正常的运行时波动
    public double MaxManagedHeapGrowthMB { get; init; } = 20;
    public double MaxPrivateBytesGrowthMB { get; init; } = 120;
    public double MaxWorkingSetGrowthMB { get; init; } = 200;
    public int MaxHandleGrowth { get; init; } = 100;
    public int MaxThreadGrowth { get; init; } = 20;
    public double MaxAverageCoreCpuPercent { get; init; } = 80;
    public double MaxPeakCoreCpuPercent { get; init; } = 250;
    public int MaxUnexpectedChurnFailures { get; init; } = 0;

    /// <summary>所有需要统计的 TCP 远端端口（用于统计连接建立/关闭等待/释放情况）</summary>
    public IReadOnlySet<int> MonitoredPorts
    {
        get
        {
            var ports = new HashSet<int> { ModbusPort, PlcPort };
            if (PlcEnabled)
            {
                foreach (var p in FailingModbusPorts) ports.Add(p);
                foreach (var p in FailingPlcPorts) ports.Add(p);
            }
            else
            {
                foreach (var p in FailingModbusPorts) ports.Add(p);
            }
            return ports;
        }
    }

    public static ReceiverSoakOptions FromEnvironment()
    {
        var durationSeconds = ReadInt("IML6YU_SOAK_SECONDS", 0);
        if (durationSeconds <= 0)
            durationSeconds = ReadInt("IML6YU_SOAK_MINUTES", 30) * 60;
        durationSeconds = Math.Max(10, durationSeconds);

        var warmupSeconds = ReadInt("IML6YU_SOAK_WARMUP_SECONDS", 0);
        if (warmupSeconds <= 0)
            warmupSeconds = Math.Min(60, Math.Max(2, durationSeconds / 5));
        warmupSeconds = Math.Min(warmupSeconds, Math.Max(1, durationSeconds - 5));

        var sampleSeconds = Math.Max(1, ReadInt("IML6YU_SOAK_SAMPLE_SECONDS", 5));
        var churnSeconds = Math.Max(2, ReadInt("IML6YU_SOAK_CHURN_SECONDS", 15));

        var reportDir = Environment.GetEnvironmentVariable("IML6YU_SOAK_REPORT_DIR");
        if (string.IsNullOrWhiteSpace(reportDir))
            reportDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "TestResults", "soak"));

        return new ReceiverSoakOptions
        {
            Duration = TimeSpan.FromSeconds(durationSeconds),
            Warmup = TimeSpan.FromSeconds(warmupSeconds),
            SampleInterval = TimeSpan.FromSeconds(sampleSeconds),
            ChurnInterval = TimeSpan.FromSeconds(churnSeconds),
            ModbusConnectedReceivers = Math.Max(1, ReadInt("IML6YU_SOAK_MODBUS_CONNECTED", 6)),
            PlcConnectedReceivers = Math.Max(0, ReadInt("IML6YU_SOAK_PLC_CONNECTED", 1)),
            FailingModbusReceivers = Math.Max(0, ReadInt("IML6YU_SOAK_FAILING_MODBUS", 6)),
            FailingPlcClosedPortReceivers = Math.Max(0, ReadInt("IML6YU_SOAK_FAILING_PLC_CLOSED", 2)),
            FailingPlcUnreachableReceivers = Math.Max(0, ReadInt("IML6YU_SOAK_FAILING_PLC_TIMEOUT", 1)),
            ChurnModbusBatch = Math.Max(1, ReadInt("IML6YU_SOAK_CHURN_MODBUS_BATCH", 4)),
            ChurnPlcEveryNCycles = Math.Max(1, ReadInt("IML6YU_SOAK_CHURN_PLC_EVERY_N", 2)),
            PlcEnabled = ReadBool("IML6YU_SOAK_PLC_ENABLED", true),
            UnreachablePlcHost = ReadString("IML6YU_SOAK_UNREACHABLE_PLC_HOST", "192.168.100.254"),
            ReportDirectory = reportDir,
            MaxManagedHeapGrowthMB = ReadDouble("IML6YU_SOAK_MAX_HEAP_GROWTH_MB", 20),
            MaxPrivateBytesGrowthMB = ReadDouble("IML6YU_SOAK_MAX_PRIVATE_GROWTH_MB", 120),
            MaxWorkingSetGrowthMB = ReadDouble("IML6YU_SOAK_MAX_WORKINGSET_GROWTH_MB", 200),
            MaxHandleGrowth = ReadInt("IML6YU_SOAK_MAX_HANDLE_GROWTH", 100),
            MaxThreadGrowth = ReadInt("IML6YU_SOAK_MAX_THREAD_GROWTH", 20),
            MaxAverageCoreCpuPercent = ReadDouble("IML6YU_SOAK_MAX_AVG_CPU_CORE_PERCENT", 80),
            MaxPeakCoreCpuPercent = ReadDouble("IML6YU_SOAK_MAX_PEAK_CPU_CORE_PERCENT", 250),
            MaxUnexpectedChurnFailures = Math.Max(0, ReadInt("IML6YU_SOAK_MAX_CHURN_FAILURES", 0))
        };
    }

    private static string ReadString(string key, string defaultValue)
    {
        var value = Environment.GetEnvironmentVariable(key);
        return string.IsNullOrWhiteSpace(value) ? defaultValue : value.Trim();
    }

    private static int ReadInt(string key, int defaultValue)
        => int.TryParse(Environment.GetEnvironmentVariable(key), out var value) ? value : defaultValue;

    private static double ReadDouble(string key, double defaultValue)
        => double.TryParse(Environment.GetEnvironmentVariable(key), out var value) ? value : defaultValue;

    private static bool ReadBool(string key, bool defaultValue)
    {
        var value = Environment.GetEnvironmentVariable(key);
        if (string.IsNullOrWhiteSpace(value)) return defaultValue;
        return value.Equals("1", StringComparison.OrdinalIgnoreCase)
            || value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }
}
