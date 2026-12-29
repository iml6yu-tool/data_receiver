using iml6yu.Data.Core.Models;
using iml6yu.DataReceive.Core.Configs;
using iml6yu.DataReceive.Core.Models;
using iml6yu.DataReceive.ModbusMasterTCP;
using iml6yu.DataReceive.ModbusMasterTCP.Configs;
using Microsoft.Extensions.Logging.Abstractions;

namespace TestProject.DataReceive;

/// <summary>
/// Modbus TCP 真实链路集成测试。
/// 默认目标为 localhost:502：若端口空闲则由测试进程内启动的 NModbus 从站模拟器提供服务；
/// 若端口已被宿主机已有 Modbus TCP 服务占用，则直接复用该服务。
/// </summary>
[TestClass]
[DoNotParallelize] // 集成用例共享 localhost:502 模拟器和可写数据区，禁止与其他测试并行执行
public class ModbusTcpIntegrationTests
{
    private static SimulatedModbusTcpServer? server;

    [ClassInitialize]
    public static void ClassInitialize(TestContext context)
    {
        // 只有目标为本机地址时才开始监听，避免覆盖远端 Modbus 服务的测试目标
        if (ReceiverIntegrationTestEnvironment.IsLocalHost(ReceiverIntegrationTestEnvironment.ModbusHost))
        {
            server = new SimulatedModbusTcpServer(
                ReceiverIntegrationTestEnvironment.ModbusPort,
                ReceiverIntegrationTestEnvironment.ModbusSlaveId);
        }
    }

    [ClassCleanup]
    public static void ClassCleanup()
    {
        server?.Dispose();
        server = null;
    }

    private static DataReceiverModbusTCP CreateReceiver() => new(new DataReceiverModbusTCPOption
    {
        ReceiverName = "modbus-tcp-integration",
        ProductLineName = "it-line",
        OriginHost = ReceiverIntegrationTestEnvironment.ModbusHost,
        OriginPort = ReceiverIntegrationTestEnvironment.ModbusPort,
        ReConnectPeriod = 1000,
        AutoConnect = false
    }, NullLogger.Instance);

    private static string Address(string suffix) => $"{ReceiverIntegrationTestEnvironment.ModbusSlaveId}.{suffix}";

    [TestMethod]
    public async Task ConnectAsync_ShouldConnectAndDisconnect()
    {
        using var receiver = CreateReceiver();

        var connect = await receiver.ConnectAsync();

        Assert.IsTrue(connect.State, $"Modbus TCP 连接失败: {connect.Message}");
        Assert.IsTrue(receiver.IsConnected);
        Assert.IsTrue(receiver.VerifyConnect());

        var disconnect = await receiver.DisConnectAsync();

        Assert.IsTrue(disconnect.State, $"Modbus TCP 断开失败: {disconnect.Message}");
        Assert.IsFalse(receiver.IsConnected);
    }

    [TestMethod]
    public async Task DirectReadAsync_ShouldReadSeededValues()
    {
        if (server == null || !server.IsOwned)
            Assert.Inconclusive("localhost:502 未由测试进程持有模拟器（端口被外部服务占用或目标为远端），无法校验固定种子数据。");

        using var receiver = CreateReceiver();
        var connect = await receiver.ConnectAsync();
        Assert.IsTrue(connect.State, $"Modbus TCP 连接失败: {connect.Message}");

        var result = await receiver.DirectReadAsync(new[]
        {
            new DataReadItem { Address = Address("HoldingRegisters.100"), ValueType = TypeCode.UInt16 },
            new DataReadItem { Address = Address("Coils.0"), ValueType = TypeCode.Boolean },
            new DataReadItem { Address = Address("Coils.1"), ValueType = TypeCode.Boolean },
            new DataReadItem { Address = Address("ReadInputRegisters.200"), ValueType = TypeCode.UInt16 },
            new DataReadItem { Address = Address("ReadInputRegisters2.10"), ValueType = TypeCode.Int32 }
        });

        Assert.IsTrue(result.State, $"Modbus TCP 直读失败: {result.Message}");

        var datas = result.Data!.Datas.ToDictionary(t => t.Address);
        Assert.AreEqual((ushort)0x1234, datas[Address("HoldingRegisters.100")].Value);
        Assert.AreEqual(true, datas[Address("Coils.0")].Value);
        Assert.AreEqual(false, datas[Address("Coils.1")].Value);
        Assert.AreEqual((ushort)0x00FF, datas[Address("ReadInputRegisters.200")].Value);
        Assert.AreEqual(65538, datas[Address("ReadInputRegisters2.10")].Value);
    }

    [TestMethod]
    public async Task WriteAsync_ShouldWriteAndReadBack()
    {
        using var receiver = CreateReceiver();
        var connect = await receiver.ConnectAsync();
        Assert.IsTrue(connect.State, $"Modbus TCP 连接失败: {connect.Message}");

        // 写入地址避开 DirectRead 用例的种子区域，避免测试顺序影响断言结果
        var writeRegister = await receiver.WriteAsync(Address("HoldingRegisters.300"), (ushort)4321);
        Assert.IsTrue(writeRegister.State, $"写保持寄存器失败: {writeRegister.Message}");

        var writeCoil = await receiver.WriteAsync(Address("Coils.10"), true);
        Assert.IsTrue(writeCoil.State, $"写线圈失败: {writeCoil.Message}");

        var writeFloat = await receiver.WriteAsync(Address("HoldingRegistersFloat.320"), 12.5f);
        Assert.IsTrue(writeFloat.State, $"写浮点寄存器失败: {writeFloat.Message}");

        var read = await receiver.DirectReadAsync(new[]
        {
            new DataReadItem { Address = Address("HoldingRegisters.300"), ValueType = TypeCode.UInt16 },
            new DataReadItem { Address = Address("Coils.10"), ValueType = TypeCode.Boolean },
            new DataReadItem { Address = Address("HoldingRegistersFloat.320"), ValueType = TypeCode.Single }
        });

        Assert.IsTrue(read.State, $"写入后回读失败: {read.Message}");

        var datas = read.Data!.Datas.ToDictionary(t => t.Address);
        Assert.AreEqual((ushort)4321, datas[Address("HoldingRegisters.300")].Value);
        Assert.AreEqual(true, datas[Address("Coils.10")].Value);
        Assert.AreEqual(12.5f, datas[Address("HoldingRegistersFloat.320")].Value);
    }

    [TestMethod]
    public async Task WriteWithVerifyAsync_ShouldPassReadbackVerification()
    {
        using var receiver = CreateReceiver();
        var connect = await receiver.ConnectAsync();
        Assert.IsTrue(connect.State, $"Modbus TCP 连接失败: {connect.Message}");

        var result = await receiver.WriteWithVerifyAsync(new DataWriteContract
        {
            Key = "it-line",
            Datas = new List<DataWriteContractItem>
            {
                new() { Address = Address("HoldingRegisters.301"), Value = (ushort)1234, ValueType = TypeCode.UInt16 },
                new() { Address = Address("HoldingRegisters.302"), Value = (ushort)5678, ValueType = TypeCode.UInt16 },
                // 标志位在普通点位校验通过后再写入，并再次回读校验
                new() { Address = Address("Coils.11"), Value = true, ValueType = TypeCode.Boolean, IsFlag = true }
            }
        });

        Assert.IsTrue(result.State, $"写入并校验失败: {result.Message}");
    }

    [TestMethod]
    public async Task StartWorkAsync_ShouldCollectCacheAndRaiseEvents()
    {
        if (server == null || !server.IsOwned)
            Assert.Inconclusive("localhost:502 未由测试进程持有模拟器（端口被外部服务占用或目标为远端），无法校验固定种子数据。");

        using var receiver = CreateReceiver();

        var loadResult = receiver.LoadConfig(new List<NodeItem>
        {
            new() { FullAddress = Address("HoldingRegisters.100"), Address = "holding100", ValueType = TypeCode.UInt16, GroupName = "it", Interval = 50 },
            new() { FullAddress = Address("Coils.0"), Address = "coil0", ValueType = TypeCode.Boolean, GroupName = "it", Interval = 50 }
        });
        Assert.IsTrue(loadResult.State, $"加载节点配置失败: {loadResult.Message}");
        Assert.IsTrue(receiver.Subscribe("sub1", new[] { "holding100", "coil0" }).State);

        // 先订阅事件再启动采集，避免首轮数据变更事件提前触发导致漏收
        var changedTcs = new TaskCompletionSource<DataReceiveContract>(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscribeTcs = new TaskCompletionSource<DataReceiveContract>(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.DataChangedEvent += (_, data) => changedTcs.TrySetResult(data);
        receiver.DataSubscribeEvent += (_, data) => subscribeTcs.TrySetResult(data);

        var connect = await receiver.ConnectAsync();
        Assert.IsTrue(connect.State, $"Modbus TCP 连接失败: {connect.Message}");

        using var cts = new CancellationTokenSource();
        try
        {
            // StartWorkAsync 返回的是常驻监督任务，不能 await；采集循环通过内部 CTS 控制生命周期
            _ = receiver.StartWorkAsync(cts.Token);

            var cached = await ReceiverIntegrationTestEnvironment.WaitUntilAsync(async () => (await receiver.ReadAsync("holding100")).State);
            Assert.IsTrue(cached, "等待轮询采集写入缓存超时");

            var read = await receiver.ReadAsync("holding100");
            Assert.IsTrue(read.State, read.Message);
            Assert.AreEqual((ushort)0x1234, read.Data!.Value);

            var changedTask = await Task.WhenAny(changedTcs.Task, Task.Delay(3000));
            Assert.AreSame(changedTcs.Task, changedTask, "未在超时时间内收到 DataChangedEvent");
            Assert.IsTrue(changedTcs.Task.Result.Datas.Any(t => t.Address == "holding100"));

            var subscribeTask = await Task.WhenAny(subscribeTcs.Task, Task.Delay(3000));
            Assert.AreSame(subscribeTcs.Task, subscribeTask, "未在超时时间内收到 DataSubscribeEvent");
            Assert.IsTrue(subscribeTcs.Task.Result.Datas.Any(t => t.Address == "holding100"));
        }
        finally
        {
            cts.Cancel();
            await receiver.StopWorkAsync();
        }
    }
}
