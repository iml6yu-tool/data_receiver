using iml6yu.Data.Core;
using iml6yu.Data.Core.Models;
using iml6yu.DataReceive.Core;
using iml6yu.DataReceive.Core.Configs;
using iml6yu.DataReceive.Core.Models;
using iml6yu.DataReceive.ModbusMaster;
using iml6yu.DataReceive.ModbusMasterRTU.Configs;
using iml6yu.Result;
using Microsoft.Extensions.Logging;
using NModbus;
using NModbus.Serial;
using System.IO.Ports;
using System.Xml.Linq;

namespace iml6yu.DataReceive.ModbusMasterRTU
{
    public class DataReceiverModbusRTU : DataReceiverModbus<DataReceiverModbusRTUOption>
    {
        private SerialPort serial;
        //AutoConnect 与 StartWork 重连循环可能并发连接，串行化连接/断开避免同一客户端重复连接
        private readonly SemaphoreSlim connectLock = new SemaphoreSlim(1, 1);
        public override bool IsConnected
        {
            get
            {
                var localSerial = serial;
                return localSerial != null && Client != null && localSerial.IsOpen;
            }
        }
        public DataReceiverModbusRTU(DataReceiverModbusRTUOption option, ILogger logger, bool isAutoLoadNodeConfig = false, List<NodeItem> nodes = null) : base(option, logger, isAutoLoadNodeConfig, nodes)
        {

        }
        public override async Task<MessageResult> ConnectAsync()
        {
            await connectLock.WaitAsync();
            try
            {
                if (IsConnected)
                    return MessageResult.Success();
                else
                {
                    try
                    {
                        //串口对象可能在 DisConnectAsync 中被释放，连接前先确保存在可用客户端
                        if (serial == null || Client == null)
                            CreateClient(Option);
                        if (!serial.IsOpen)
                            serial.Open();
                        OnConnectionEvent(this.Option, new ConnectArgs(true));
                        return MessageResult.Success();

                    }
                    catch (Exception ex)
                    {
                        OnConnectionEvent(this.Option, new ConnectArgs(false, ex.Message));
                        DisConnectCore();
                        CreateClient(Option);
                        return MessageResult.Failed(ResultType.Failed, ex.Message, ex);
                    }
                }
            }
            finally
            {
                connectLock.Release();
            }
        }

        public override async Task<MessageResult> DisConnectAsync()
        {
            await connectLock.WaitAsync();
            try
            {
                return await Task.Run(() => DisConnectCore());
            }
            finally
            {
                connectLock.Release();
            }
        }

        private MessageResult DisConnectCore()
        {
            try
            {
                var localSerial = serial;
                var localClient = Client;
                serial = null;
                Client = null;
                if (localSerial?.IsOpen ?? false)
                    localSerial?.Close();
                localSerial?.Dispose();
                localClient?.Dispose();

                return MessageResult.Success();
            }
            catch (Exception ex)
            {
                return MessageResult.Failed(ResultType.Failed, ex.Message, ex);
            }
        }

        protected override IModbusMaster CreateClient(DataReceiverModbusRTUOption option)
        {
            serial = new SerialPort(option.ComPort, option.BaudRate, option.Parity, option.DataBits, option.StopBit);
            serial.Open();
            if (factory == null)
                factory = new ModbusFactory();
            Client = factory.CreateRtuMaster(serial);
            return Client;
        }

        protected override Task WhileDoAsync(CancellationToken token)
        {
            //此方法中的两次释放CPU是必要的释放，避免方法执行时间过长导致CPU占用。
            return Task.Run(async() =>
            {
                int version = -1;
                int delayMilliseconds = 500;
                while (!token.IsCancellationRequested)
                {
                    var (currentVersion, configToken) = CaptureConfigVersion();
                    var snapshot = readNodes;
                    if (snapshot == null)
                    {
                        await Task.Delay(500);
                        continue;
                    }
                    if (currentVersion != version)
                    {
                        version = currentVersion;
                        //取时间间隔最小且不为0的间隔（串口通信无法按照每一组进行间隔等待，因为串口不能多线程并发读取）
                        delayMilliseconds = snapshot.Values.SelectMany(t => t.Keys).Where(t => t > 0).DefaultIfEmpty(500).Min(t => t);
                    }
                    try
                    {
                        if (VerifyConnect())
                        {
                            //按照分组循环
                            foreach (var readNode in snapshot)
                            {
                                //按照间隔进行循环
                                foreach (var item in readNode.Value)
                                {
                                    Dictionary<string, ReceiverTempDataValue> tempDatas = new Dictionary<string, ReceiverTempDataValue>();
                                    //按照slaveid循环
                                    foreach (var readConfig in item.Value)
                                    {
                                        //按照读取节点进行循环
                                        foreach (var node in readConfig.ReadItems)
                                        {
                                            tempDatas = ReadModbusNodeItem(readConfig, node, tempDatas);
                                        }
                                        await ReceiveDataToMessageChannelAsync(Option.ProductLineName, tempDatas);
                                    } 
                                } 
                            }
                        }
                        if (token.IsCancellationRequested)
                            return; 
                    }
                    catch (Exception ex)
                    {
                        Logger.LogError(ex, "Modbus RTU Data Receive WhileDoAsync Error:{0}", ex.Message);
                       
                    }
                    finally
                    {
                        //延迟等待，配置变更时提前结束
                        await DelayUntilNextReadAsync(delayMilliseconds, configToken);
                    }
                }
            }, token);
        }
    }
}
