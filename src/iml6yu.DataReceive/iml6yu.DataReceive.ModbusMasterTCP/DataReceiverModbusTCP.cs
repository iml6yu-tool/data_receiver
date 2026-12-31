using iml6yu.Data.Core;
using iml6yu.Data.Core.Models;
using iml6yu.DataReceive.Core;
using iml6yu.DataReceive.Core.Configs;
using iml6yu.DataReceive.Core.Models;
using iml6yu.DataReceive.ModbusMaster;
using iml6yu.DataReceive.ModbusMasterTCP.Configs;
using iml6yu.Result;
using Microsoft.Extensions.Logging;
using NModbus;
using System.Net.Sockets;

namespace iml6yu.DataReceive.ModbusMasterTCP
{
    public class DataReceiverModbusTCP : DataReceiverModbus<DataReceiverModbusTCPOption>
    {
        private TcpClient tcp;
        //AutoConnect 与 StartWork 重连循环可能并发连接，串行化连接/断开避免同一客户端重复连接
        private readonly SemaphoreSlim connectLock = new SemaphoreSlim(1, 1);
        public override bool IsConnected
        {
            get
            {
                var localTcp = tcp;
                return localTcp != null && Client != null && localTcp.Connected;
            }
        }

        public DataReceiverModbusTCP(DataReceiverModbusTCPOption option, ILogger logger, bool isAutoLoadNodeConfig = false, List<NodeItem> nodes = null) : base(option, logger, isAutoLoadNodeConfig, nodes)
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
                        //连接客户端可能在 DisConnectAsync 中被释放，连接前先确保存在可用客户端
                        if (tcp == null || Client == null)
                            CreateClient(Option);
                        if (!tcp.Connected)
                            await tcp.ConnectAsync(Option.OriginHost ?? "127.0.0.1", Option.OriginPort ?? 502);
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
                var localTcp = tcp;
                var localClient = Client;
                tcp = null;
                Client = null;
                if (localTcp?.Connected ?? false)
                    localTcp?.Close();
                localTcp?.Dispose();
                localClient?.Dispose();

                return MessageResult.Success();
            }
            catch (Exception ex)
            {
                return MessageResult.Failed(ResultType.Failed, ex.Message, ex);
            }
        }

        protected override IModbusMaster CreateClient(DataReceiverModbusTCPOption option)
        {
            tcp = new TcpClient();//option.OriginHost, option.OriginPort ?? 502 
            if (factory == null)
                factory = new ModbusFactory();
            Client = factory.CreateMaster(tcp);
            return Client;
        }

        protected override Task WhileDoAsync(CancellationToken token)
        {

            return Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    var (version, configToken) = CaptureConfigVersion();
                    var snapshot = readNodes;
                    if (snapshot == null)
                    {
                        await Task.Delay(500);
                        continue;
                    }
                    try
                    {
                        //按照分组进行多线程并行
                        await Parallel.ForEachAsync(snapshot, async (readNode, groupToken) =>
                          {
                              await Parallel.ForEachAsync(readNode.Value, async (item, intervalToken) =>
                                   {
                                       while (!token.IsCancellationRequested && version == ConfigVersion)
                                       {
                                           try
                                           {
                                               if (VerifyConnect())
                                               {
                                                   Dictionary<string, ReceiverTempDataValue> tempDatas = new Dictionary<string, ReceiverTempDataValue>();

                                                   foreach (var readConfig in item.Value)
                                                   {
                                                       foreach (var node in readConfig.ReadItems)
                                                       {
                                                           tempDatas = ReadModbusNodeItem(readConfig, node, tempDatas);
                                                       }
                                                   }
                                                   await ReceiveDataToMessageChannelAsync(Option.ProductLineName, tempDatas);
                                               }
                                               await DelayUntilNextReadAsync(item.Key == 0 ? 500 : item.Key, configToken);
                                           }
                                           catch (Exception ex)
                                           {
                                               Logger.LogError(ex, "ModbusTCP Read Error:{0}", ex.Message);
                                               await DelayUntilNextReadAsync(item.Key == 0 ? 500 : item.Key, configToken);
                                           }
                                       }
                                   });

                          });
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        return;
                    }
                    //无有效采集点位时避免空转；配置变更时会被提前唤醒
                    if (!token.IsCancellationRequested && version == ConfigVersion)
                        await DelayUntilNextReadAsync(500, configToken);
                }
            }, token);
        }
    }
}
