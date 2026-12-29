using iml6yu.Data.Core.Models;
using iml6yu.DataReceive.Core.Configs;
using iml6yu.DataReceive.Core.Models;
using iml6yu.DataReceive.PLCSiemens;
using iml6yu.DataReceive.PLCSiemens.Configs;
using Microsoft.Extensions.Logging.Abstractions;

namespace TestProject.DataReceive;

/// <summary>
/// 西门子 PLC S7 真实链路集成测试。
/// 默认目标为 192.168.100.1:102（S7-1200 / Rack 0 / Slot 0，与 examples/appsettings.json 配置一致）。
/// 当目标不可达时，前置快速探测会令用例标记为跳过，避免 S7 连接长时间阻塞测试进程。
/// 读取地址可通过 IML6YU_TEST_PLC_READ_ADDRESSES 覆盖，格式：地址:类型,地址:类型（如 MW0:UInt16,DB1.DBW0:UInt16）。
/// 写入测试默认关闭，需显式配置 IML6YU_TEST_PLC_WRITE_ADDRESS（格式：地址:类型，如 MW10:UInt16）后才会执行。
/// </summary>
[TestClass]
[DoNotParallelize] // 真实 PLC 连接数有限，串行执行避免多连接互相争抢
public class PlcS7IntegrationTests
{
    private static DataReceiverPlcS7 CreateReceiver() => new(new DataReceiverPlcS7Option
    {
        ReceiverName = "plc-s7-integration",
        ProductLineName = "it-line",
        OriginHost = ReceiverIntegrationTestEnvironment.PlcHost,
        OriginPort = ReceiverIntegrationTestEnvironment.PlcPort,
        CpuType = ReceiverIntegrationTestEnvironment.PlcCpuType,
        Rack = ReceiverIntegrationTestEnvironment.PlcRack,
        Slot = ReceiverIntegrationTestEnvironment.PlcSlot,
        ReConnectPeriod = 1000,
        AutoConnect = false
    }, NullLogger.Instance);

    /// <summary>
    /// 真实 PLC 不可达时跳过用例：先做 TCP 探测，避免直接调用 S7 连接造成长时间等待
    /// </summary>
    private static async Task EnsurePlcReachableAsync()
    {
        var host = ReceiverIntegrationTestEnvironment.PlcHost;
        var port = ReceiverIntegrationTestEnvironment.PlcPort;
        if (!await ReceiverIntegrationTestEnvironment.IsTcpReachableAsync(host, port))
            Assert.Inconclusive($"PLC {host}:{port} 不可达（请检查 PLC 供电、网络路由与 102 端口监听），跳过真实 PLC 用例。");
    }

    /// <summary>
    /// 读取点位列表。默认读取 M 存储区的字和输入字节，不依赖现场 DB 块是否存在
    /// </summary>
    private static List<DataReadItem> GetReadItems()
    {
        var raw = Environment.GetEnvironmentVariable("IML6YU_TEST_PLC_READ_ADDRESSES");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return new List<DataReadItem>
            {
                new() { Address = "MW0", ValueType = TypeCode.UInt16 },
                new() { Address = "IB0", ValueType = TypeCode.Byte }
            };
        }

        var items = new List<DataReadItem>();
        foreach (var part in raw.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var segs = part.Split(':', StringSplitOptions.TrimEntries);
            if (segs.Length != 2 || !Enum.TryParse<TypeCode>(segs[1], true, out var typeCode))
                throw new InvalidOperationException($"环境变量 IML6YU_TEST_PLC_READ_ADDRESSES 格式错误：'{part}'，应为 地址:类型（如 MW0:UInt16）。");

            items.Add(new DataReadItem { Address = segs[0], ValueType = typeCode });
        }
        return items;
    }

    /// <summary>
    /// 解析可选写入地址；未配置时返回 null，由用例标记跳过，防止误改真实设备数据
    /// </summary>
    private static (string Address, TypeCode ValueType)? GetWriteSpec()
    {
        var raw = Environment.GetEnvironmentVariable("IML6YU_TEST_PLC_WRITE_ADDRESS");
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var segs = raw.Split(':', StringSplitOptions.TrimEntries);
        if (segs.Length == 1)
            return (segs[0], TypeCode.UInt16);

        if (segs.Length != 2 || !Enum.TryParse<TypeCode>(segs[1], true, out var typeCode))
            throw new InvalidOperationException($"环境变量 IML6YU_TEST_PLC_WRITE_ADDRESS 格式错误：'{raw}'，应为 地址:类型（如 MW10:UInt16）。");

        return (segs[0], typeCode);
    }

    /// <summary>
    /// 根据原值生成一个不同的测试值；可通过 IML6YU_TEST_PLC_WRITE_VALUE 显式指定写入值
    /// </summary>
    private static object CreateWriteValue(TypeCode typeCode, object? original)
    {
        var configured = Environment.GetEnvironmentVariable("IML6YU_TEST_PLC_WRITE_VALUE");
        if (!string.IsNullOrWhiteSpace(configured))
            return Convert.ChangeType(configured, typeCode)!;

        return typeCode switch
        {
            TypeCode.Boolean => original is bool b ? !b : true,
            TypeCode.Byte => (byte)(Convert.ToByte(original ?? (byte)0) == 1 ? 2 : 1),
            TypeCode.Int16 => (short)(Convert.ToInt16(original ?? (short)0) == 1234 ? 4321 : 1234),
            TypeCode.UInt16 => (ushort)(Convert.ToUInt16(original ?? (ushort)0) == 1234 ? 4321 : 1234),
            TypeCode.Int32 => Convert.ToInt32(original ?? 0) == 1234 ? 4321 : 1234,
            TypeCode.UInt32 => (uint)(Convert.ToUInt32(original ?? 0u) == 1234u ? 4321u : 1234u),
            TypeCode.Single => Convert.ToSingle(original ?? 0f) == 12.5f ? 13.5f : 12.5f,
            TypeCode.Double => Convert.ToDouble(original ?? 0d) == 12.5d ? 13.5d : 12.5d,
            _ => throw new NotSupportedException($"PLC 写入测试暂不支持类型 {typeCode}")
        };
    }

    private static bool AreEqual(object? actual, object? expected, TypeCode typeCode)
    {
        if (actual == null || expected == null)
            return false;

        return typeCode switch
        {
            TypeCode.Boolean => Convert.ToBoolean(actual) == Convert.ToBoolean(expected),
            TypeCode.Single or TypeCode.Double => Math.Abs(Convert.ToDouble(actual) - Convert.ToDouble(expected)) < 1e-6,
            _ => Convert.ToDecimal(actual) == Convert.ToDecimal(expected)
        };
    }

    [TestMethod]
    public async Task ConnectAsync_ShouldConnectAndDisconnect()
    {
        await EnsurePlcReachableAsync();
        using var receiver = CreateReceiver();

        var connect = await receiver.ConnectAsync();

        Assert.IsTrue(connect.State, $"PLC 连接失败({ReceiverIntegrationTestEnvironment.PlcHost}:{ReceiverIntegrationTestEnvironment.PlcPort}): {connect.Message}");
        Assert.IsTrue(receiver.IsConnected);
        Assert.IsTrue(receiver.VerifyConnect());

        var disconnect = await receiver.DisConnectAsync();

        Assert.IsTrue(disconnect.State, $"PLC 断开失败: {disconnect.Message}");
        Assert.IsFalse(receiver.IsConnected);
    }

    [TestMethod]
    public async Task DirectReadAsync_ShouldReadConfiguredAddresses()
    {
        await EnsurePlcReachableAsync();
        using var receiver = CreateReceiver();
        var connect = await receiver.ConnectAsync();
        Assert.IsTrue(connect.State, $"PLC 连接失败: {connect.Message}");

        var readItems = GetReadItems();
        var result = await receiver.DirectReadAsync(readItems);

        Assert.IsTrue(result.State, $"PLC 直读失败: {result.Message}");
        Assert.AreEqual(readItems.Count, result.Data!.Datas.Count, "PLC 直读返回点位数量与请求数量不一致");

        foreach (var item in readItems)
        {
            var actual = result.Data.Datas.Single(t => t.Address == item.Address);
            Assert.IsNotNull(actual.Value, $"PLC 地址 {item.Address} 读取值为空");
            Assert.AreEqual((int)item.ValueType, actual.ValueType, $"PLC 地址 {item.Address} 返回类型编码与请求不一致");
        }
    }

    [TestMethod]
    public async Task WriteAsync_ShouldWriteVerifyAndRestoreOptionalAddress()
    {
        var writeSpec = GetWriteSpec();
        if (writeSpec == null)
            Assert.Inconclusive("未配置 IML6YU_TEST_PLC_WRITE_ADDRESS（格式 地址:类型，如 MW10:UInt16），跳过 PLC 写入测试以避免修改真实设备。");

        await EnsurePlcReachableAsync();
        var (address, typeCode) = writeSpec.Value;
        using var receiver = CreateReceiver();
        var connect = await receiver.ConnectAsync();
        Assert.IsTrue(connect.State, $"PLC 连接失败: {connect.Message}");

        // 先读取原始值，测试结束后无论成功与否都恢复原值，避免污染 PLC 现场状态
        var originalRead = await receiver.DirectReadAsync(new[] { new DataReadItem { Address = address, ValueType = typeCode } });
        Assert.IsTrue(originalRead.State, $"PLC 读取写入测试地址原值失败: {originalRead.Message}");
        var originalValue = originalRead.Data!.Datas.Single().Value;
        Assert.IsNotNull(originalValue, $"PLC 地址 {address} 原值为空，无法执行写入校验");

        var newValue = CreateWriteValue(typeCode, originalValue);
        try
        {
            var writeResult = await receiver.WriteAsync(new DataWriteContract
            {
                Key = "it-line",
                Datas = new List<DataWriteContractItem>
                {
                    new() { Address = address, Value = newValue, ValueType = typeCode }
                }
            });
            Assert.IsTrue(writeResult.State, $"PLC 写入失败: {writeResult.Message}");

            var readBack = await receiver.DirectReadAsync(new[] { new DataReadItem { Address = address, ValueType = typeCode } });
            Assert.IsTrue(readBack.State, $"PLC 写入后回读失败: {readBack.Message}");
            Assert.IsTrue(AreEqual(readBack.Data!.Datas.Single().Value, newValue, typeCode),
                $"PLC 地址 {address} 写入校验失败，期望 {newValue}，实际 {readBack.Data.Datas.Single().Value}");
        }
        finally
        {
            var restoreValue = Convert.ChangeType(originalValue, typeCode);
            var restore = await receiver.WriteAsync(new DataWriteContract
            {
                Key = "it-line",
                Datas = new List<DataWriteContractItem>
                {
                    new() { Address = address, Value = restoreValue, ValueType = typeCode }
                }
            });
            Assert.IsTrue(restore.State, $"PLC 地址 {address} 恢复原值失败: {restore.Message}");
        }
    }

    [TestMethod]
    public async Task StartWorkAsync_ShouldCollectCacheAndRaiseChangedEvent()
    {
        await EnsurePlcReachableAsync();
        var readItems = GetReadItems();
        var target = readItems[0];

        using var receiver = CreateReceiver();
        var loadResult = receiver.LoadConfig(new List<NodeItem>
        {
            new()
            {
                FullAddress = target.Address,
                Address = target.Address,
                ValueType = target.ValueType,
                GroupName = "plc-it",
                Interval = 200
            }
        });
        Assert.IsTrue(loadResult.State, $"加载 PLC 节点配置失败: {loadResult.Message}");

        // 先绑定事件再启动轮询，避免首轮采集变更提前触发导致漏收
        var changedTcs = new TaskCompletionSource<DataReceiveContract>(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.DataChangedEvent += (_, data) => changedTcs.TrySetResult(data);

        var connect = await receiver.ConnectAsync();
        Assert.IsTrue(connect.State, $"PLC 连接失败: {connect.Message}");

        using var cts = new CancellationTokenSource();
        try
        {
            // StartWorkAsync 返回常驻监督任务，不能 await；轮询线程在其内部启动
            _ = receiver.StartWorkAsync(cts.Token);

            var cached = await ReceiverIntegrationTestEnvironment.WaitUntilAsync(async () => (await receiver.ReadAsync(target.Address)).State);
            Assert.IsTrue(cached, $"等待 PLC 轮询采集写入缓存超时（地址 {target.Address}）");

            var read = await receiver.ReadAsync(target.Address);
            Assert.IsTrue(read.State, read.Message);
            Assert.IsNotNull(read.Data!.Value, $"PLC 地址 {target.Address} 采集值为空");

            var changedTask = await Task.WhenAny(changedTcs.Task, Task.Delay(3000));
            Assert.AreSame(changedTcs.Task, changedTask, "未在超时时间内收到 PLC 数据变更事件");
            Assert.IsTrue(changedTcs.Task.Result.Datas.Any(t => t.Address == target.Address));
        }
        finally
        {
            cts.Cancel();
            await receiver.StopWorkAsync();
        }
    }
}
