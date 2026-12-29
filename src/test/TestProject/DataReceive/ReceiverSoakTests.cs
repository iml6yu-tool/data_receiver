namespace TestProject.DataReceive;

/// <summary>
/// receiver 长时间稳定性压测入口。
/// 默认跳过，避免普通 dotnet test 被 30 分钟长稳阻塞；需要设置环境变量 IML6YU_RUN_SOAK=1 开启。
/// 建议使用 Release 配置执行（dotnet test -c Release），避免 Debug 构建下 S7.Net 的调试输出干扰 CPU/内存观测。
/// 用法：
///   IML6YU_SOAK_MINUTES=30            # 或 IML6YU_SOAK_SECONDS=60 做短时冒烟
///   IML6YU_SOAK_SAMPLE_SECONDS=5
///   IML6YU_SOAK_CHURN_SECONDS=15
///   IML6YU_SOAK_MODBUS_CONNECTED=6
///   IML6YU_SOAK_FAILING_MODBUS=6
///   IML6YU_SOAK_PLC_ENABLED=1
/// </summary>
[TestClass]
[DoNotParallelize] // 压测独占本地 502 模拟器并统计整进程资源，不能与其它测试并行
[TestCategory("Soak")]
public class ReceiverSoakTests
{
    [TestMethod]
    public async Task ReceiverSoak_ShouldKeepConnectionMemoryAndCpuStable()
    {
        if (Environment.GetEnvironmentVariable("IML6YU_RUN_SOAK") != "1")
            Assert.Inconclusive("长时间稳定性压测默认跳过；设置 IML6YU_RUN_SOAK=1 后执行（IML6YU_SOAK_MINUTES 默认 30，也可用 IML6YU_SOAK_SECONDS 做短时冒烟）。");

        var options = ReceiverSoakOptions.FromEnvironment();
        var result = await new ReceiverSoakRunner(options).RunAsync();

        Assert.IsTrue(result.Passed, result.BuildSummary());
    }
}
