using S7.Net;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace TestProject.DataReceive;

/// <summary>
/// receiver 集成测试环境配置。
/// 默认连接现场验证可用的真实设备：PLC 为 192.168.100.1:102（S7-1200 / Rack 0 / Slot 0），Modbus TCP 为 localhost:502。
/// 所有参数都支持通过环境变量覆盖，便于在不同现场或 CI 环境复用同一套用例。
/// </summary>
internal static class ReceiverIntegrationTestEnvironment
{
    public const string DefaultPlcHost = "192.168.100.1";
    public const int DefaultPlcPort = 102;
    public const string DefaultModbusHost = "localhost";
    public const int DefaultModbusPort = 502;

    public static string PlcHost => GetString("IML6YU_TEST_PLC_HOST", DefaultPlcHost);
    public static int PlcPort => GetInt("IML6YU_TEST_PLC_PORT", DefaultPlcPort);

    /// <summary>
    /// PLC CPU 类型默认使用现场 S7-1200（与 examples/appsettings.json 中 192.168.100.1 的配置保持一致）
    /// </summary>
    public static CpuType PlcCpuType => Enum.TryParse<CpuType>(GetString("IML6YU_TEST_PLC_CPU", "S71200"), true, out var cpu)
        ? cpu
        : CpuType.S71200;

    public static int PlcRack => GetInt("IML6YU_TEST_PLC_RACK", 0);
    public static int PlcSlot => GetInt("IML6YU_TEST_PLC_SLOT", 0);

    public static string ModbusHost => GetString("IML6YU_TEST_MODBUS_HOST", DefaultModbusHost);
    public static int ModbusPort => GetInt("IML6YU_TEST_MODBUS_PORT", DefaultModbusPort);
    public static byte ModbusSlaveId => (byte)GetInt("IML6YU_TEST_MODBUS_SLAVE_ID", 1);

    /// <summary>
    /// 判断目标 host 是否为本机回环地址（用于决定是否启动本地 Modbus 从站模拟器）
    /// </summary>
    public static bool IsLocalHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return false;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) || host == ".")
            return true;
        return IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip);
    }

    /// <summary>
    /// 带短超时的 TCP 可达性探测。
    /// 真实 PLC 不可达时直接等待 S7 连接会阻塞较长时间，所以测试前置先快速探测，不可达用例标记为跳过。
    /// </summary>
    public static async Task<bool> IsTcpReachableAsync(string host, int port, int timeoutMilliseconds = 1500)
    {
        using var cts = new CancellationTokenSource(timeoutMilliseconds);
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    /// <summary>
    /// 轮询等待条件成立，用于验证异步采集链路（读取线程 -> 消息通道 -> 缓存）最终写入成功
    /// </summary>
    public static async Task<bool> WaitUntilAsync(Func<Task<bool>> condition, int timeoutMilliseconds = 3000, int intervalMilliseconds = 30)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMilliseconds)
        {
            if (await condition().ConfigureAwait(false))
                return true;
            await Task.Delay(intervalMilliseconds).ConfigureAwait(false);
        }
        return false;
    }

    private static string GetString(string key, string defaultValue)
    {
        var value = Environment.GetEnvironmentVariable(key);
        return string.IsNullOrWhiteSpace(value) ? defaultValue : value.Trim();
    }

    private static int GetInt(string key, int defaultValue)
        => int.TryParse(Environment.GetEnvironmentVariable(key), out var value) ? value : defaultValue;
}
