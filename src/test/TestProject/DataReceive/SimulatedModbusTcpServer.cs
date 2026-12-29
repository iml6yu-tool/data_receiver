using NModbus;
using NModbus.Data;
using System.Net.Sockets;

namespace TestProject.DataReceive;

/// <summary>
/// 集成测试使用的本地 Modbus TCP 从站模拟器（默认监听 502 端口）。
/// 当目标端口空闲时，在当前测试进程内启动 NModbus 从站并写入种子数据，便于校验真实链路读取结果；
/// 当端口已被外部 Modbus 服务占用时，不重复启动，测试退化为连接宿主机已有服务（仅执行写入/读取校验类用例）。
/// </summary>
internal sealed class SimulatedModbusTcpServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly IModbusTcpSlaveNetwork? _network;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task? _listenTask;
    private bool _disposed;

    /// <summary>
    /// 从站数据存储，仅当 <see cref="IsOwned"/> 为 true 时本进程持有并可安全修改
    /// </summary>
    public SlaveDataStore Store { get; }

    /// <summary>
    /// true 表示模拟器由当前测试进程启动并拥有；false 表示 502 端口已被外部服务占用
    /// </summary>
    public bool IsOwned { get; }

    public byte SlaveId { get; }
    public int Port { get; }

    public SimulatedModbusTcpServer(int port, byte slaveId)
    {
        Port = port;
        SlaveId = slaveId;
        Store = new SlaveDataStore();
        SeedStore(Store);

        // TcpListener.Create 默认使用双栈监听，保证 localhost 解析为 127.0.0.1 或 ::1 都能连接成功
        _listener = TcpListener.Create(port);
        try
        {
            _listener.Start();
        }
        catch (SocketException)
        {
            // 端口被占用或不可监听：释放监听句柄，由调用方决定是否连接已有外部服务
            _listener.Stop();
            IsOwned = false;
            return;
        }

        var factory = new ModbusFactory();
        _network = factory.CreateSlaveNetwork(_listener);
        _network.AddSlave(factory.CreateSlave(slaveId, Store));
        IsOwned = true;

        // ListenAsync 内部维护 Accept 循环并处理每个 master 连接的请求，不能阻塞构造函数
        _listenTask = _network.ListenAsync(_cts.Token);
    }

    /// <summary>
    /// 写入与测试断言一致的固定种子数据，避免依赖从站默认随机值或上一次运行残留
    /// </summary>
    private static void SeedStore(SlaveDataStore store)
    {
        store.HoldingRegisters.WritePoints(100, new ushort[] { 0x1234, 0x5678 });
        store.CoilDiscretes.WritePoints(0, new[] { true, false });
        store.CoilInputs.WritePoints(0, new[] { false, true });
        store.InputRegisters.WritePoints(10, new ushort[] { 0x0001, 0x0002 });
        store.InputRegisters.WritePoints(200, new ushort[] { 0x00FF, 0x00AA });
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        // 先取消监听循环，再停止 listener 唤醒 Accept，最后释放协议网络
        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        try { _network?.Dispose(); } catch { }
        try { _listenTask?.Wait(500); } catch { }
        _cts.Dispose();
    }
}
