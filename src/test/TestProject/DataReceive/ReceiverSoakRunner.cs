using iml6yu.Data.Core;
using iml6yu.Data.Core.Models;
using iml6yu.DataReceive.Core;
using iml6yu.DataReceive.Core.Configs;
using iml6yu.DataReceive.ModbusMasterTCP;
using iml6yu.DataReceive.ModbusMasterTCP.Configs;
using iml6yu.DataReceive.PLCSiemens;
using iml6yu.DataReceive.PLCSiemens.Configs;
using Microsoft.Extensions.Logging.Abstractions;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace TestProject.DataReceive;

internal sealed class SoakCheckResult
{
    public string Name { get; set; } = "";
    public bool Passed { get; set; }
    public string Detail { get; set; } = "";
}

internal sealed class SoakRunResult
{
    public bool Passed => Checks.Count > 0 && Checks.All(t => t.Passed);
    public List<SoakCheckResult> Checks { get; } = new();
    public string CsvPath { get; set; } = "";
    public string JsonPath { get; set; } = "";
    public List<string> Errors { get; } = new();

    public string BuildSummary()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Soak passed={Passed}, errors={Errors.Count}");
        foreach (var check in Checks)
            sb.AppendLine($" - [{(check.Passed ? "PASS" : "FAIL")}] {check.Name}: {check.Detail}");
        foreach (var error in Errors.Take(20))
            sb.AppendLine($" ! error: {error}");
        sb.AppendLine($" report: {JsonPath}");
        sb.AppendLine($" csv: {CsvPath}");
        return sb.ToString();
    }
}

/// <summary>
/// receiver 长时间稳定性压测执行器。
/// 同时包含：
/// 1. 可持续连接成功的 receiver（Modbus TCP 本地模拟器 + 真实 PLC）；
/// 2. 持续连接失败的 receiver（未监听端口 + 不可达 IP），验证失败重试与资源回收；
/// 3. 周期性的连接建立/读取/断开/Dispose 抖动（包括成功与预期失败两类）；
/// 4. 周期性采样内存、GC、句柄、线程、CPU、TCP 连接状态与业务事件计数，并输出 CSV/JSON 报告。
/// </summary>
internal sealed class ReceiverSoakRunner
{
    private sealed class ReceiverHandle
    {
        public required string Name { get; init; }
        public required string Kind { get; init; }
        public required IDataReceiver Receiver { get; init; }
        public required string PrimaryAddress { get; init; }
        public object? ExpectedValue { get; init; }
        public bool ExpectFailure { get; init; }
        public Task? SupervisorTask { get; set; }
        public string? LastError;
        public long DataIntervalEvents;
        public long DataChangedEvents;
        public long ConnectionSuccessEvents;
        public long ConnectionFailureEvents;
        public long InitialDataIntervalEvents;

        /// <summary>
        /// 绑定 receiver 事件计数。事件可能从采集线程回调，因此使用 Interlocked 保证计数线程安全
        /// </summary>
        public void AttachCounters()
        {
            Receiver.ConnectionEvent += (_, args) =>
            {
                if (args.IsConntion)
                    Interlocked.Increment(ref ConnectionSuccessEvents);
                else
                {
                    Interlocked.Increment(ref ConnectionFailureEvents);
                    LastError = args.Message;
                }
            };
            Receiver.DataIntervalEvent += (_, _) => Interlocked.Increment(ref DataIntervalEvents);
            Receiver.DataChangedEvent += (_, _) => Interlocked.Increment(ref DataChangedEvents);
        }
    }

    private readonly ReceiverSoakOptions options;
    private readonly SimulatedModbusTcpServer? modbusServer;
    private readonly List<ReceiverHandle> persistentHandles = new();
    private readonly List<ReceiverHandle> failingHandles = new();
    private readonly List<WeakReference> disposedReceivers = new();
    private readonly object weakRefLock = new();
    private readonly ConcurrentQueue<string> resultsErrors = new();
    private readonly List<SoakSample> samples = new();

    private readonly CancellationTokenSource workCts = new();
    private readonly CancellationTokenSource churnCts = new();
    private Task? churnTask;

    private long churnSuccess;
    private long churnExpectedFailures;
    private long churnUnexpectedFailures;
    private int totalDisposedReceivers;
    private int endReadFailures;
    // 采样序号由主线程递增，释放等待阶段也复用该序号写入同一份 CSV
    private int sampleIndex;

    // StopAndDisposeAllReceiversAsync 会清空 receiver 列表，以下字段用于在清理前保存判定所需快照
    private int persistentHandleCountForReport;
    private int failingHandleCountForReport;
    private long minPersistentIntervalEventDeltaForReport;
    private long minFailingFailureEventsForReport;
    private long failingFailureEventsTotalForReport;

    public ReceiverSoakRunner(ReceiverSoakOptions options)
    {
        this.options = options;
        // 只有目标为本机时才启动模拟器；远端地址由现场环境提供
        if (ReceiverIntegrationTestEnvironment.IsLocalHost(options.ModbusHost))
        {
            modbusServer = new SimulatedModbusTcpServer(options.ModbusPort, options.ModbusSlaveId);
        }
    }

    public async Task<SoakRunResult> RunAsync()
    {
        Directory.CreateDirectory(options.ReportDirectory);
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var result = new SoakRunResult
        {
            CsvPath = Path.Combine(options.ReportDirectory, $"soak-{stamp}.csv"),
            JsonPath = Path.Combine(options.ReportDirectory, $"soak-{stamp}.json")
        };

        var collector = new SoakMetricsCollector(options.MonitoredPorts);
        SoakSample? baseline = null;
        SoakSample? warmupSample = null;
        SoakSample? endSample = null;
        SoakSample? finalSample = null;
        double releaseWaitSeconds = 0;
        sampleIndex = 0;
        var runClock = Stopwatch.StartNew();

        using var csvWriter = new StreamWriter(result.CsvPath, false, new UTF8Encoding(false)) { AutoFlush = true };
        WriteCsvHeader(csvWriter);

        try
        {
            // 基线采样放在创建任何压测 receiver 之前，用于对比清理后的句柄/线程是否回到初始水平
            baseline = collector.Collect("baseline", 0, sampleIndex++);
            AppendSample(csvWriter, baseline);
            samples.Add(baseline);

            Console.WriteLine($"[SOAK] 开始压测：duration={options.Duration.TotalSeconds:F0}s warmup={options.Warmup.TotalSeconds:F0}s sample={options.SampleInterval.TotalSeconds:F0}s churn={options.ChurnInterval.TotalSeconds:F0}s");
            Console.WriteLine($"[SOAK] 目标：modbus={options.ModbusHost}:{options.ModbusPort} plc={(options.PlcEnabled ? $"{options.PlcHost}:{options.PlcPort}" : "disabled")}");
            Console.WriteLine($"[SOAK] 连接数：modbus-connected={options.ModbusConnectedReceivers} plc-connected={options.PlcConnectedReceivers} failing-modbus={options.FailingModbusReceivers} failing-plc-closed={options.FailingPlcClosedPortReceivers} failing-plc-timeout={options.FailingPlcUnreachableReceivers}");
            Console.WriteLine($"[SOAK] 报告目录：{options.ReportDirectory}");

            await InitializePersistentReceiversAsync();
            await InitializeFailingReceiversAsync();

            // 确认所有可连接 receiver 的首轮数据已经进入缓存，确保压测的是可用链路
            await VerifyPersistentReceiversReadyAsync();

            // 记录初始事件计数，后续末尾据此判断轮询事件是否持续产生
            foreach (var handle in persistentHandles)
                handle.InitialDataIntervalEvents = Interlocked.Read(ref handle.DataIntervalEvents);

            churnTask = Task.Run(() => RunChurnLoopAsync(churnCts.Token));
            runClock.Restart();

            bool warmupCheckpointDone = false;
            var lastProgressAt = 0d;
            var progressInterval = options.Duration.TotalSeconds <= 180 ? 10d : 30d;

            while (runClock.Elapsed < options.Duration)
            {
                var remaining = options.Duration - runClock.Elapsed;
                await Task.Delay(remaining < options.SampleInterval ? remaining : options.SampleInterval);
                var elapsed = runClock.Elapsed.TotalSeconds;

                SoakSample sample;
                if (!warmupCheckpointDone && runClock.Elapsed >= options.Warmup)
                {
                    // 预热结束检查点：触发完整 GC，获取稳定后的保留堆基线
                    sample = collector.Collect("warmup", elapsed, sampleIndex++, forceGc: true);
                    warmupSample = sample;
                    warmupCheckpointDone = true;
                    PruneWeakReferences();
                }
                else
                {
                    sample = collector.Collect("run", elapsed, sampleIndex++);
                }

                FillBusinessMetrics(sample);
                samples.Add(sample);
                AppendSample(csvWriter, sample);

                if (elapsed - lastProgressAt >= progressInterval || runClock.Elapsed >= options.Duration)
                {
                    lastProgressAt = elapsed;
                    Console.WriteLine(FormatProgress(sample));
                }

                if (runClock.Elapsed >= options.Duration)
                    break;
            }

            // 收尾前再采集一次运行态数据，并确认持久 receiver 仍可读到有效缓存
            endSample = collector.Collect("end", runClock.Elapsed.TotalSeconds, sampleIndex++);
            FillBusinessMetrics(endSample);
            samples.Add(endSample);
            AppendSample(csvWriter, endSample);
            await VerifyPersistentReadsAtEndAsync();
            CapturePreCleanupSnapshot();

            // 停止抖动任务，再统一停止/释放所有 receiver，观察连接和句柄回落
            churnCts.Cancel();
            if (churnTask != null)
            {
                try { await churnTask.WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (OperationCanceledException) { }
            }

            workCts.Cancel();
            await StopAndDisposeAllReceiversAsync();

            // 等待 TCP 连接从 ESTABLISHED / CLOSE_WAIT 释放回基线水平，最多等待 10 秒
            releaseWaitSeconds = await WaitForConnectionsReleasedAsync(collector, csvWriter, baseline);

            modbusServer?.Dispose();
            await Task.Delay(300);

            // 已 Dispose 的 receiver 通过 WeakReference 检查是否仍被后台任务/事件引用，触发 GC 后应可全部回收
            var aliveDisposed = await WaitForDisposedReceiversCollectAsync();

            finalSample = collector.Collect("final", runClock.Elapsed.TotalSeconds, sampleIndex++, forceGc: true);
            FillBusinessMetrics(finalSample);
            finalSample.DisposedReceiversAlive = aliveDisposed;
            samples.Add(finalSample);
            AppendSample(csvWriter, finalSample);

            if (warmupSample == null)
                warmupSample = endSample;

            EvaluateChecks(result, baseline, warmupSample, endSample, finalSample, releaseWaitSeconds, aliveDisposed);
            WriteJsonReport(result, baseline, warmupSample, endSample, finalSample, releaseWaitSeconds, aliveDisposed);
            Console.WriteLine("[SOAK] 压测完成：");
            Console.WriteLine(result.BuildSummary());
        }
        catch (Exception ex)
        {
            RecordError("fatal", ex.ToString());
            result.Errors.Add(ex.ToString());
            throw;
        }
        finally
        {
            churnCts.Cancel();
            workCts.Cancel();
            try { await StopAndDisposeAllReceiversAsync(); } catch { }
            try { modbusServer?.Dispose(); } catch { }
        }

        return result;
    }

    private async Task InitializePersistentReceiversAsync()
    {
        for (var i = 0; i < options.ModbusConnectedReceivers; i++)
        {
            var receiver = CreateModbusReceiver(options.ModbusHost, options.ModbusPort, $"modbus-ok-{i}", 300);
            var handle = new ReceiverHandle
            {
                Name = $"modbus-ok-{i}",
                Kind = "Modbus",
                Receiver = receiver,
                PrimaryAddress = "holding100",
                ExpectedValue = (ushort)0x1234
            };
            handle.AttachCounters();

            var load = receiver.LoadConfig(CreateModbusNodes());
            if (!load.State)
                throw new InvalidOperationException($"初始化 Modbus receiver({handle.Name}) 配置失败: {load.Message}");

            var connect = await receiver.ConnectAsync();
            if (!connect.State)
                throw new InvalidOperationException($"连接 Modbus receiver({handle.Name}) 失败: {connect.Message}");

            handle.SupervisorTask = receiver.StartWorkAsync(workCts.Token);
            persistentHandles.Add(handle);
        }

        if (options.PlcEnabled)
        {
            for (var i = 0; i < options.PlcConnectedReceivers; i++)
            {
                var receiver = CreatePlcReceiver(options.PlcHost, options.PlcPort, $"plc-ok-{i}", 500);
                var handle = new ReceiverHandle
                {
                    Name = $"plc-ok-{i}",
                    Kind = "PLC",
                    Receiver = receiver,
                    PrimaryAddress = "plc_mw0"
                };
                handle.AttachCounters();

                var load = receiver.LoadConfig(CreatePlcNodes());
                if (!load.State)
                    throw new InvalidOperationException($"初始化 PLC receiver({handle.Name}) 配置失败: {load.Message}");

                var connect = await receiver.ConnectAsync();
                if (!connect.State)
                    throw new InvalidOperationException($"连接 PLC receiver({handle.Name}) 失败: {connect.Message}");

                handle.SupervisorTask = receiver.StartWorkAsync(workCts.Token);
                persistentHandles.Add(handle);
            }
        }
    }

    private Task InitializeFailingReceiversAsync()
    {
        // Modbus 失败连接：指向本机未监听端口，反复触发连接失败与客户端重建
        for (var i = 0; i < options.FailingModbusReceivers; i++)
        {
            var port = options.FailingModbusPorts[i % options.FailingModbusPorts.Count];
            var receiver = CreateModbusReceiver("127.0.0.1", port, $"modbus-fail-{i}", 1000);
            var handle = new ReceiverHandle
            {
                Name = $"modbus-fail-{i}",
                Kind = "Modbus-Fail",
                Receiver = receiver,
                PrimaryAddress = "holding100",
                ExpectFailure = true
            };
            handle.AttachCounters();
            receiver.LoadConfig(new List<NodeItem>());
            handle.SupervisorTask = receiver.StartWorkAsync(workCts.Token);
            failingHandles.Add(handle);
        }

        if (!options.PlcEnabled)
            return Task.CompletedTask;

        // PLC 失败连接（本机未监听端口），触发快速连接失败分支
        for (var i = 0; i < options.FailingPlcClosedPortReceivers; i++)
        {
            var port = options.FailingPlcPorts[i % options.FailingPlcPorts.Count];
            var receiver = CreatePlcReceiver("127.0.0.1", port, $"plc-fail-port-{i}", 1500);
            var handle = new ReceiverHandle
            {
                Name = $"plc-fail-port-{i}",
                Kind = "PLC-FailPort",
                Receiver = receiver,
                PrimaryAddress = "plc_mw0",
                ExpectFailure = true
            };
            handle.AttachCounters();
            receiver.LoadConfig(new List<NodeItem>());
            handle.SupervisorTask = receiver.StartWorkAsync(workCts.Token);
            failingHandles.Add(handle);
        }

        // PLC 失败连接（不可达 IP），触发连接超时分支
        for (var i = 0; i < options.FailingPlcUnreachableReceivers; i++)
        {
            var receiver = CreatePlcReceiver(options.UnreachablePlcHost, options.PlcPort, $"plc-fail-timeout-{i}", 3000);
            var handle = new ReceiverHandle
            {
                Name = $"plc-fail-timeout-{i}",
                Kind = "PLC-FailTimeout",
                Receiver = receiver,
                PrimaryAddress = "plc_mw0",
                ExpectFailure = true
            };
            handle.AttachCounters();
            receiver.LoadConfig(new List<NodeItem>());
            handle.SupervisorTask = receiver.StartWorkAsync(workCts.Token);
            failingHandles.Add(handle);
        }

        return Task.CompletedTask;
    }

    private async Task VerifyPersistentReceiversReadyAsync()
    {
        foreach (var handle in persistentHandles)
        {
            var ready = await ReceiverIntegrationTestEnvironment.WaitUntilAsync(async () =>
            {
                var read = await handle.Receiver.ReadAsync(handle.PrimaryAddress);
                return read.State && read.Data?.Value != null;
            }, timeoutMilliseconds: 10000, intervalMilliseconds: 50);

            if (!ready)
                throw new InvalidOperationException($"receiver({handle.Name}) 在 10 秒内未采集到缓存数据，最后错误：{handle.LastError}");

            var current = await handle.Receiver.ReadAsync(handle.PrimaryAddress);
            if (handle.ExpectedValue != null && !Equals(current.Data!.Value, handle.ExpectedValue))
                throw new InvalidOperationException($"receiver({handle.Name}) 读取初始值不匹配，期望 {handle.ExpectedValue}，实际 {current.Data.Value}");
        }
    }

    private async Task VerifyPersistentReadsAtEndAsync()
    {
        foreach (var handle in persistentHandles)
        {
            var read = await handle.Receiver.ReadAsync(handle.PrimaryAddress);
            if (!read.State || read.Data?.Value == null)
            {
                Interlocked.Increment(ref endReadFailures);
                RecordError($"end-read-{handle.Name}", $"结束时无法读取缓存: {read.Message}");
                continue;
            }
            if (handle.ExpectedValue != null && !Equals(read.Data.Value, handle.ExpectedValue))
            {
                Interlocked.Increment(ref endReadFailures);
                RecordError($"end-read-{handle.Name}", $"结束时读取值变化: 期望 {handle.ExpectedValue}，实际 {read.Data.Value}");
            }
        }
    }

    /// <summary>
    /// 在释放 receiver 前保存功能与失败重试计数快照，避免清理阶段清空列表后判定数据丢失
    /// </summary>
    private void CapturePreCleanupSnapshot()
    {
        persistentHandleCountForReport = persistentHandles.Count;
        failingHandleCountForReport = failingHandles.Count;
        minPersistentIntervalEventDeltaForReport = persistentHandles.Count == 0
            ? 0
            : persistentHandles.Min(h => Interlocked.Read(ref h.DataIntervalEvents) - h.InitialDataIntervalEvents);
        minFailingFailureEventsForReport = failingHandles.Count == 0
            ? 0
            : failingHandles.Min(h => Interlocked.Read(ref h.ConnectionFailureEvents));
        failingFailureEventsTotalForReport = failingHandles.Sum(h => Interlocked.Read(ref h.ConnectionFailureEvents));
    }

    private async Task RunChurnLoopAsync(CancellationToken token)
    {
        var cycle = 0;
        while (!token.IsCancellationRequested)
        {
            try
            {
                await RunChurnCycleAsync(cycle, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref churnUnexpectedFailures);
                RecordError($"churn-cycle-{cycle}", ex.Message);
            }

            cycle++;
            try
            {
                await Task.Delay(options.ChurnInterval, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task RunChurnCycleAsync(int cycle, CancellationToken token)
    {
        // 1. 批量建立可连接的 Modbus TCP 连接，读取一次后立即断开并 Dispose，验证连接和对象可释放
        for (var i = 0; i < options.ChurnModbusBatch; i++)
        {
            if (token.IsCancellationRequested)
                return;

            DataReceiverModbusTCP? receiver = null;
            try
            {
                var name = $"churn-modbus-{cycle}-{i}";
                receiver = CreateModbusReceiver(options.ModbusHost, options.ModbusPort, name, 200);
                var load = receiver.LoadConfig(CreateModbusNodes());
                var connect = load.State ? await receiver.ConnectAsync() : null;
                var read = connect is { State: true }
                    ? await receiver.DirectReadAsync(new[]
                    {
                        new DataReadItem
                        {
                            Address = $"{options.ModbusSlaveId}.HoldingRegisters.100",
                            ValueType = TypeCode.UInt16
                        }
                    })
                    : null;

                if (connect is not { State: true })
                    RecordChurnResult(true, false, $"{name} 连接失败: {connect?.Message ?? load.Message}");
                else if (read is not { State: true })
                    RecordChurnResult(true, false, $"{name} 读取失败: {read.Message}");
                else
                    RecordChurnResult(true, true, null);

                var disconnect = await receiver.DisConnectAsync();
                if (!disconnect.State)
                    RecordError(name, $"断开失败: {disconnect.Message}");
            }
            catch (Exception ex)
            {
                RecordChurnResult(true, false, $"churn-modbus-{cycle}-{i} 异常: {ex.Message}");
            }
            finally
            {
                DisposeReceiver(receiver);
            }
        }

        // 2. 预期失败的 Modbus 连接：确认 ConnectAsync 返回失败且异常路径不会泄漏套接字
        if (token.IsCancellationRequested)
            return;

        DataReceiverModbusTCP? failedReceiver = null;
        try
        {
            var port = options.FailingModbusPorts[cycle % options.FailingModbusPorts.Count];
            failedReceiver = CreateModbusReceiver("127.0.0.1", port, $"churn-modbus-fail-{cycle}", 1000);
            failedReceiver.LoadConfig(new List<NodeItem>());
            var connect = await failedReceiver.ConnectAsync();
            RecordChurnResult(expectedSuccess: false, actualSuccess: connect.State, connect.State ? $"预期失败端口 {port} 竟然连接成功" : null);
        }
        catch (Exception ex)
        {
            RecordChurnResult(false, false, $"churn-modbus-fail-{cycle} 异常: {ex.Message}");
        }
        finally
        {
            DisposeReceiver(failedReceiver);
        }

        // 3. 真实 PLC 连接抖动：按周期间隔执行，降低对真实 PLC 连接资源的占用压力
        if (options.PlcEnabled && options.ChurnPlcEveryNCycles > 0 && cycle % options.ChurnPlcEveryNCycles == 0)
        {
            if (token.IsCancellationRequested)
                return;

            DataReceiverPlcS7? plcReceiver = null;
            try
            {
                var name = $"churn-plc-{cycle}";
                plcReceiver = CreatePlcReceiver(options.PlcHost, options.PlcPort, name, 500);
                var load = plcReceiver.LoadConfig(CreatePlcNodes());
                var connect = load.State ? await plcReceiver.ConnectAsync() : null;
                var read = connect is { State: true }
                    ? await plcReceiver.DirectReadAsync(new[] { new DataReadItem { Address = "MW0", ValueType = TypeCode.UInt16 } })
                    : null;

                if (connect is not { State: true })
                    RecordChurnResult(true, false, $"{name} 连接失败: {connect?.Message ?? load.Message}");
                else if (read is not { State: true })
                    RecordChurnResult(true, false, $"{name} 读取失败: {read.Message}");
                else
                    RecordChurnResult(true, true, null);

                if (connect is { State: true })
                {
                    var disconnect = await plcReceiver.DisConnectAsync();
                    if (!disconnect.State)
                        RecordError(name, $"断开失败: {disconnect.Message}");
                }
            }
            catch (Exception ex)
            {
                RecordChurnResult(true, false, $"churn-plc-{cycle} 异常: {ex.Message}");
            }
            finally
            {
                DisposeReceiver(plcReceiver);
            }
        }
    }

    private void RecordChurnResult(bool expectedSuccess, bool actualSuccess, string? message)
    {
        if (actualSuccess == expectedSuccess)
        {
            if (expectedSuccess)
                Interlocked.Increment(ref churnSuccess);
            else
                Interlocked.Increment(ref churnExpectedFailures);
            return;
        }

        Interlocked.Increment(ref churnUnexpectedFailures);
        RecordError("churn", message ?? (expectedSuccess ? "预期成功但失败" : "预期失败但成功"));
    }

    /// <summary>
    /// 释放单个抖动 receiver：先 Disconnect 已由调用方完成，这里兜底 Dispose，并用 WeakReference 跟踪回收情况
    /// </summary>
    private void DisposeReceiver(IDataReceiver? receiver)
    {
        if (receiver == null)
            return;

        try
        {
            receiver.Dispose();
        }
        catch (Exception ex)
        {
            RecordError("dispose", ex.Message);
        }

        lock (weakRefLock)
        {
            disposedReceivers.Add(new WeakReference(receiver));
            totalDisposedReceivers++;
        }
    }

    private async Task StopAndDisposeAllReceiversAsync()
    {
        var all = persistentHandles.Concat(failingHandles).ToList();
        foreach (var handle in all)
        {
            try { await handle.Receiver.StopWorkAsync(); }
            catch (Exception ex) { RecordError($"stop-{handle.Name}", ex.Message); }
        }
        foreach (var handle in all)
        {
            try { handle.Receiver.Dispose(); }
            catch (Exception ex) { RecordError($"dispose-{handle.Name}", ex.Message); }
        }

        // 等待 StartWorkAsync 的监督任务退出；不可达 PLC 的连接超时可能仍在进行，最多等待 20 秒
        var supervisorTasks = all
            .Where(t => t.SupervisorTask != null)
            .Select(t => t.SupervisorTask!.ContinueWith(_ => { }, TaskScheduler.Default))
            .ToArray();
        if (supervisorTasks.Length > 0)
        {
            try { await Task.WhenAll(supervisorTasks).WaitAsync(TimeSpan.FromSeconds(20)); }
            catch (TimeoutException)
            {
                RecordError("cleanup", "等待 receiver 监督任务退出超时(20s)");
            }
        }

        // 清理长引用，避免压测对象被列表意外保活
        persistentHandles.Clear();
        failingHandles.Clear();
        await Task.Delay(500);
    }

    private async Task<double> WaitForConnectionsReleasedAsync(SoakMetricsCollector collector, StreamWriter csvWriter, SoakSample baseline)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            var sample = collector.Collect("releasing", sw.Elapsed.TotalSeconds, sampleIndex++, forceGc: false);
            FillBusinessMetrics(sample);
            samples.Add(sample);
            AppendSample(csvWriter, sample);

            // 系统里可能存在其它进程占用 102/502 相关端口的连接，因此以基线为参照判断本轮压测连接是否释放
            if (sample.TcpEstablished <= baseline.TcpEstablished
                && sample.TcpCloseWait <= baseline.TcpCloseWait
                && sample.TcpOther <= baseline.TcpOther)
                return Math.Round(sw.Elapsed.TotalSeconds, 2);

            if (sw.Elapsed >= TimeSpan.FromSeconds(10))
                return Math.Round(sw.Elapsed.TotalSeconds, 2);

            await Task.Delay(500);
        }
    }

    private async Task<int> WaitForDisposedReceiversCollectAsync()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            var alive = CountAliveDisposedReceivers();
            if (alive == 0)
                return 0;
            await Task.Delay(500);
        }
        return CountAliveDisposedReceivers();
    }

    private void PruneWeakReferences()
    {
        lock (weakRefLock)
        {
            disposedReceivers.RemoveAll(t => !t.IsAlive);
        }
    }

    private int CountAliveDisposedReceivers()
    {
        lock (weakRefLock)
        {
            return disposedReceivers.Count(t => t.IsAlive);
        }
    }

    private void FillBusinessMetrics(SoakSample sample)
    {
        sample.PersistentDisconnected = persistentHandles.Count(h => !h.Receiver.IsConnected);

        long intervalEvents = 0, changedEvents = 0, successEvents = 0, failureEvents = 0;
        foreach (var handle in persistentHandles)
        {
            intervalEvents += Interlocked.Read(ref handle.DataIntervalEvents);
            changedEvents += Interlocked.Read(ref handle.DataChangedEvents);
            successEvents += Interlocked.Read(ref handle.ConnectionSuccessEvents);
            failureEvents += Interlocked.Read(ref handle.ConnectionFailureEvents);
        }
        foreach (var handle in failingHandles)
        {
            successEvents += Interlocked.Read(ref handle.ConnectionSuccessEvents);
            failureEvents += Interlocked.Read(ref handle.ConnectionFailureEvents);
        }

        sample.DataIntervalEvents = intervalEvents;
        sample.DataChangedEvents = changedEvents;
        sample.ConnectionSuccessEvents = successEvents;
        sample.ConnectionFailureEvents = failureEvents;
        sample.ChurnSuccess = Interlocked.Read(ref churnSuccess);
        sample.ChurnExpectedFailures = Interlocked.Read(ref churnExpectedFailures);
        sample.ChurnUnexpectedFailures = Interlocked.Read(ref churnUnexpectedFailures);
        sample.DisposedReceiversAlive = CountAliveDisposedReceivers();
    }

    private DataReceiverModbusTCP CreateModbusReceiver(string host, int port, string name, int reconnectPeriodMs)
        => new(new DataReceiverModbusTCPOption
        {
            ReceiverName = name,
            ProductLineName = "soak-line",
            OriginHost = host,
            OriginPort = port,
            ReConnectPeriod = reconnectPeriodMs,
            AutoConnect = false
        }, NullLogger.Instance);

    private DataReceiverPlcS7 CreatePlcReceiver(string host, int port, string name, int reconnectPeriodMs)
        => new(new DataReceiverPlcS7Option
        {
            ReceiverName = name,
            ProductLineName = "soak-line",
            OriginHost = host,
            OriginPort = port,
            CpuType = options.PlcCpuType,
            Rack = options.PlcRack,
            Slot = options.PlcSlot,
            ReConnectPeriod = reconnectPeriodMs,
            AutoConnect = false
        }, NullLogger.Instance);

    private List<NodeItem> CreateModbusNodes() => new()
    {
        new() { FullAddress = $"{options.ModbusSlaveId}.HoldingRegisters.100", Address = "holding100", ValueType = TypeCode.UInt16, GroupName = "soak", Interval = 300 },
        new() { FullAddress = $"{options.ModbusSlaveId}.Coils.0", Address = "coil0", ValueType = TypeCode.Boolean, GroupName = "soak", Interval = 300 },
        new() { FullAddress = $"{options.ModbusSlaveId}.ReadInputRegisters.200", Address = "input200", ValueType = TypeCode.UInt16, GroupName = "soak", Interval = 300 }
    };

    private List<NodeItem> CreatePlcNodes() => new()
    {
        new() { FullAddress = "MW0", Address = "plc_mw0", ValueType = TypeCode.UInt16, GroupName = "soak", Interval = 500 },
        new() { FullAddress = "IB0", Address = "plc_ib0", ValueType = TypeCode.Byte, GroupName = "soak", Interval = 500 }
    };

    private void RecordError(string source, string message)
    {
        resultsErrors.Enqueue($"{DateTime.Now:HH:mm:ss} [{source}] {message}");
        if (resultsErrors.Count > 200)
            resultsErrors.TryDequeue(out _);
    }

    private void EvaluateChecks(SoakRunResult result, SoakSample baseline, SoakSample warmup, SoakSample end, SoakSample final, double releaseWaitSeconds, int aliveDisposed)
    {
        var runSamples = samples.Where(t => t.Phase == "run").ToList();
        var maxDisconnected = samples.Max(t => t.PersistentDisconnected);

        // 1. 持久 receiver 功能可用性：持续在线、持续产生轮询事件、结束时仍能读到有效缓存
        var persistentOk = persistentHandleCountForReport > 0
            && minPersistentIntervalEventDeltaForReport > 0
            && endReadFailures == 0
            && maxDisconnected == 0;
        result.Checks.Add(new SoakCheckResult
        {
            Name = "持久连接可用性",
            Passed = persistentOk,
            Detail = $"persistent={persistentHandleCountForReport}, minIntervalEventDelta={minPersistentIntervalEventDeltaForReport}, maxDisconnected={maxDisconnected}, endReadFailures={endReadFailures}"
        });

        // 2. 失败连接重试路径持续被触发（确保“连不上”的场景确实在跑，而不是配置失效）
        var failingOk = failingHandleCountForReport == 0 || minFailingFailureEventsForReport > 0;
        result.Checks.Add(new SoakCheckResult
        {
            Name = "失败连接重试路径",
            Passed = failingOk,
            Detail = $"failingReceivers={failingHandleCountForReport}, failureEvents={failingFailureEventsTotalForReport}, minPerReceiver={minFailingFailureEventsForReport}"
        });

        // 3. 连接抖动：预期成功的连接必须全部成功，预期失败的连接必须全部失败
        var unexpectedChurn = Interlocked.Read(ref churnUnexpectedFailures);
        var churnOk = unexpectedChurn <= options.MaxUnexpectedChurnFailures;
        result.Checks.Add(new SoakCheckResult
        {
            Name = "连接抖动结果",
            Passed = churnOk,
            Detail = $"success={Interlocked.Read(ref churnSuccess)}, expectedFailures={Interlocked.Read(ref churnExpectedFailures)}, unexpectedFailures={unexpectedChurn}, tolerance={options.MaxUnexpectedChurnFailures}"
        });

        // 4. 连接释放：清理后 ESTABLISHED/CLOSE_WAIT 应回落到基线（排除宿主机其它进程已有连接），运行期间连接数不能持续抬升
        var baselineEstablished = baseline.TcpEstablished;
        var expectedMaxEstablished = baselineEstablished
            + options.ModbusConnectedReceivers
            + (options.PlcEnabled ? options.PlcConnectedReceivers : 0)
            + 5; // 留出抖动连接与统计瞬时误差
        var maxEstablished = runSamples.Count == 0 ? 0 : runSamples.Max(t => t.TcpEstablished);
        var maxCloseWait = samples.Max(t => t.TcpCloseWait);
        var finalReleased = final.TcpEstablished <= baselineEstablished
            && final.TcpCloseWait <= baseline.TcpCloseWait
            && final.TcpOther <= baseline.TcpOther;
        var releaseOk = finalReleased && maxEstablished <= expectedMaxEstablished;
        result.Checks.Add(new SoakCheckResult
        {
            Name = "TCP连接释放",
            Passed = releaseOk,
            Detail = $"baseline[est={baselineEstablished},cw={baseline.TcpCloseWait},other={baseline.TcpOther},tw={baseline.TcpTimeWait}] final[est={final.TcpEstablished},cw={final.TcpCloseWait},other={final.TcpOther},tw={final.TcpTimeWait}] releaseWait={releaseWaitSeconds:F2}s, maxEstablished={maxEstablished}, maxCloseWait={maxCloseWait}, allowedMaxEstablished={expectedMaxEstablished}"
        });

        // 5. 内存稳定性：使用预热检查点与最终强制 GC 后的差值判断是否存在持续保留增长
        var heapDelta = final.ManagedHeapMB - warmup.ManagedHeapMB;
        var gcHeapDelta = final.GcHeapSizeMB - warmup.GcHeapSizeMB;
        var privateDelta = final.PrivateMB - warmup.PrivateMB;
        var workingSetDelta = final.WorkingSetMB - warmup.WorkingSetMB;
        var memoryOk = heapDelta <= options.MaxManagedHeapGrowthMB
            && gcHeapDelta <= options.MaxManagedHeapGrowthMB
            && privateDelta <= options.MaxPrivateBytesGrowthMB
            && workingSetDelta <= options.MaxWorkingSetGrowthMB;
        result.Checks.Add(new SoakCheckResult
        {
            Name = "内存释放与稳定",
            Passed = memoryOk,
            Detail = $"retainedHeap {warmup.ManagedHeapMB:F2}->{final.ManagedHeapMB:F2}MB (delta={heapDelta:F2}, max={options.MaxManagedHeapGrowthMB}), gcHeap {warmup.GcHeapSizeMB:F2}->{final.GcHeapSizeMB:F2}MB (delta={gcHeapDelta:F2}), private {warmup.PrivateMB:F2}->{final.PrivateMB:F2}MB (delta={privateDelta:F2}, max={options.MaxPrivateBytesGrowthMB}), workingSet {warmup.WorkingSetMB:F2}->{final.WorkingSetMB:F2}MB (delta={workingSetDelta:F2}, max={options.MaxWorkingSetGrowthMB}), peakWorkingSet={final.PeakWorkingSetMB:F2}MB"
        });

        // 6. 句柄与线程释放：以预热后的稳态为基准判断清理后是否回落，基线仅作为冷启动参考
        var handleDeltaWarmup = final.Handles - warmup.Handles;
        var threadDeltaWarmup = final.Threads - warmup.Threads;
        var handleDeltaBaseline = final.Handles - baseline.Handles;
        var threadDeltaBaseline = final.Threads - baseline.Threads;
        var maxRunHandles = samples.Max(t => t.Handles);
        var maxRunThreads = samples.Max(t => t.Threads);
        var resourceOk = handleDeltaWarmup <= options.MaxHandleGrowth
            && threadDeltaWarmup <= options.MaxThreadGrowth
            && (maxRunHandles - warmup.Handles) <= options.MaxHandleGrowth * 2 + 50;
        result.Checks.Add(new SoakCheckResult
        {
            Name = "句柄与线程释放",
            Passed = resourceOk,
            Detail = $"warmup->final handles {warmup.Handles}->{final.Handles} (delta={handleDeltaWarmup}, maxDelta={options.MaxHandleGrowth}, runMax={maxRunHandles}), threads {warmup.Threads}->{final.Threads} (delta={threadDeltaWarmup}, maxDelta={options.MaxThreadGrowth}, runMax={maxRunThreads}); baseline->final handles delta={handleDeltaBaseline}, threads delta={threadDeltaBaseline}"
        });

        // 7. CPU 占用：CPU 统计只取运行阶段样本，避免启动/清理阶段瞬时值影响判断
        var cpuSamples = runSamples.Count > 1 ? runSamples.Skip(1).ToList() : runSamples;
        var avgCoreCpu = cpuSamples.Count == 0 ? 0 : cpuSamples.Average(t => t.CpuCorePercent);
        var peakCoreCpu = cpuSamples.Count == 0 ? 0 : cpuSamples.Max(t => t.CpuCorePercent);
        var avgTotalCpu = cpuSamples.Count == 0 ? 0 : cpuSamples.Average(t => t.CpuTotalPercent);
        var cpuOk = avgCoreCpu <= options.MaxAverageCoreCpuPercent && peakCoreCpu <= options.MaxPeakCoreCpuPercent;
        result.Checks.Add(new SoakCheckResult
        {
            Name = "CPU占用",
            Passed = cpuOk,
            Detail = $"avgCore={avgCoreCpu:F2}% (max={options.MaxAverageCoreCpuPercent}), peakCore={peakCoreCpu:F2}% (max={options.MaxPeakCoreCpuPercent}), avgTotalMachine={avgTotalCpu:F2}%, processorCount={Environment.ProcessorCount}"
        });

        // 8. 已释放 receiver 回收：Dispose 后不应再被后台任务或事件强引用
        var weakRefOk = aliveDisposed == 0;
        result.Checks.Add(new SoakCheckResult
        {
            Name = "Dispose对象回收",
            Passed = weakRefOk,
            Detail = $"totalDisposed={totalDisposedReceivers}, aliveAfterGc={aliveDisposed}"
        });

        // 9. 压测/清理过程中不应产生未预期异常（连接失败预期路径只计数不记错）
        var recordedErrors = resultsErrors.ToArray();
        result.Checks.Add(new SoakCheckResult
        {
            Name = "未预期异常",
            Passed = recordedErrors.Length == 0,
            Detail = $"errorCount={recordedErrors.Length}"
        });
        result.Errors.AddRange(recordedErrors);
    }

    private void WriteJsonReport(SoakRunResult result, SoakSample baseline, SoakSample warmup, SoakSample end, SoakSample final, double releaseWaitSeconds, int aliveDisposed)
    {
        var runSamples = samples.Where(t => t.Phase == "run").ToList();
        var cpuSamples = runSamples.Count > 1 ? runSamples.Skip(1).ToList() : runSamples;

        var report = new
        {
            generatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            passed = result.Passed,
            durationSeconds = options.Duration.TotalSeconds,
            warmupSeconds = options.Warmup.TotalSeconds,
            sampleIntervalSeconds = options.SampleInterval.TotalSeconds,
            churnIntervalSeconds = options.ChurnInterval.TotalSeconds,
            targets = new
            {
                modbus = $"{options.ModbusHost}:{options.ModbusPort}",
                plc = options.PlcEnabled ? $"{options.PlcHost}:{options.PlcPort} ({options.PlcCpuType}, rack={options.PlcRack}, slot={options.PlcSlot})" : "disabled",
                failingModbusPorts = options.FailingModbusPorts,
                failingPlcPorts = options.FailingPlcPorts,
                unreachablePlc = options.PlcEnabled ? $"{options.UnreachablePlcHost}:{options.PlcPort}" : "disabled"
            },
            connections = new
            {
                modbusPersistent = options.ModbusConnectedReceivers,
                plcPersistent = options.PlcEnabled ? options.PlcConnectedReceivers : 0,
                failingModbus = options.FailingModbusReceivers,
                failingPlcClosedPort = options.PlcEnabled ? options.FailingPlcClosedPortReceivers : 0,
                failingPlcTimeout = options.PlcEnabled ? options.FailingPlcUnreachableReceivers : 0,
                churnModbusBatch = options.ChurnModbusBatch,
                churnPlcEveryNCycles = options.ChurnPlcEveryNCycles,
                totalDisposedReceivers,
                aliveDisposedReceiversAfterGc = aliveDisposed,
                releaseWaitSeconds
            },
            baseline,
            warmup,
            end,
            final,
            runSummary = new
            {
                sampleCount = runSamples.Count,
                workingSetMB = Summarize(runSamples.Select(t => t.WorkingSetMB)),
                privateMB = Summarize(runSamples.Select(t => t.PrivateMB)),
                managedHeapMB = Summarize(runSamples.Select(t => t.ManagedHeapMB)),
                handles = Summarize(runSamples.Select(t => (double)t.Handles)),
                threads = Summarize(runSamples.Select(t => (double)t.Threads)),
                cpuCorePercent = Summarize(cpuSamples.Select(t => t.CpuCorePercent)),
                cpuTotalPercent = Summarize(cpuSamples.Select(t => t.CpuTotalPercent)),
                tcpEstablished = Summarize(runSamples.Select(t => (double)t.TcpEstablished)),
                tcpCloseWait = Summarize(runSamples.Select(t => (double)t.TcpCloseWait)),
                tcpTimeWait = Summarize(runSamples.Select(t => (double)t.TcpTimeWait)),
                maxDisconnectedPersistent = runSamples.Count == 0 ? 0 : runSamples.Max(t => t.PersistentDisconnected),
                dataIntervalEvents = end.DataIntervalEvents,
                dataChangedEvents = end.DataChangedEvents,
                connectionFailureEvents = end.ConnectionFailureEvents,
                churn = new
                {
                    success = Interlocked.Read(ref churnSuccess),
                    expectedFailures = Interlocked.Read(ref churnExpectedFailures),
                    unexpectedFailures = Interlocked.Read(ref churnUnexpectedFailures)
                }
            },
            checks = result.Checks,
            errors = result.Errors
        };

        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        File.WriteAllText(result.JsonPath, json, new UTF8Encoding(false));
    }

    private static object Summarize(IEnumerable<double> values)
    {
        var list = values.ToList();
        if (list.Count == 0)
            return new { count = 0, min = 0d, avg = 0d, max = 0d };
        return new
        {
            count = list.Count,
            min = Math.Round(list.Min(), 2),
            avg = Math.Round(list.Average(), 2),
            max = Math.Round(list.Max(), 2)
        };
    }

    private static string FormatProgress(SoakSample s)
        => $"[SOAK] {s.Phase} elapsed={s.ElapsedSeconds:F0}s ws={s.WorkingSetMB:F1}MB priv={s.PrivateMB:F1}MB heap={s.ManagedHeapMB:F1}MB handles={s.Handles} threads={s.Threads} cpu={s.CpuCorePercent:F1}%({s.CpuTotalPercent:F1}% machine) tcp[est={s.TcpEstablished},cw={s.TcpCloseWait},tw={s.TcpTimeWait}] disconnected={s.PersistentDisconnected} intervalEvents={s.DataIntervalEvents} connFailEvents={s.ConnectionFailureEvents} churn[ok={s.ChurnSuccess},expFail={s.ChurnExpectedFailures},unexpected={s.ChurnUnexpectedFailures}] aliveDisposed={s.DisposedReceiversAlive}";

    private static void WriteCsvHeader(StreamWriter writer)
    {
        writer.WriteLine("index,phase,elapsedSeconds,workingSetMB,peakWorkingSetMB,privateMB,managedHeapMB,gcHeapSizeMB,gen0,gen1,gen2,handles,threads,cpuCorePercent,cpuTotalPercent,tcpEstablished,tcpCloseWait,tcpTimeWait,tcpOther,tcpTotal,persistentDisconnected,dataIntervalEvents,dataChangedEvents,connectionSuccessEvents,connectionFailureEvents,churnSuccess,churnExpectedFailures,churnUnexpectedFailures,disposedReceiversAlive");
    }

    private static void AppendSample(StreamWriter writer, SoakSample s)
    {
        var inv = CultureInfo.InvariantCulture;
        writer.WriteLine(string.Join(",",
            s.Index.ToString(inv), s.Phase,
            s.ElapsedSeconds.ToString("F2", inv), s.WorkingSetMB.ToString("F2", inv), s.PeakWorkingSetMB.ToString("F2", inv),
            s.PrivateMB.ToString("F2", inv), s.ManagedHeapMB.ToString("F2", inv), s.GcHeapSizeMB.ToString("F2", inv),
            s.Gen0.ToString(inv), s.Gen1.ToString(inv), s.Gen2.ToString(inv), s.Handles.ToString(inv), s.Threads.ToString(inv),
            s.CpuCorePercent.ToString("F2", inv), s.CpuTotalPercent.ToString("F2", inv),
            s.TcpEstablished.ToString(inv), s.TcpCloseWait.ToString(inv), s.TcpTimeWait.ToString(inv), s.TcpOther.ToString(inv), s.TcpTotal.ToString(inv),
            s.PersistentDisconnected.ToString(inv), s.DataIntervalEvents.ToString(inv), s.DataChangedEvents.ToString(inv),
            s.ConnectionSuccessEvents.ToString(inv), s.ConnectionFailureEvents.ToString(inv),
            s.ChurnSuccess.ToString(inv), s.ChurnExpectedFailures.ToString(inv), s.ChurnUnexpectedFailures.ToString(inv),
            s.DisposedReceiversAlive.ToString(inv)));
    }
}
