using iml6yu.Data.Core.Models;
using iml6yu.DataService.Core;
using iml6yu.DataService.Core.Configs;
using iml6yu.DataService.OpcUa.Configs;
using iml6yu.Result;
using Microsoft.Extensions.Logging;
using Opc.Ua;
using Opc.Ua.Configuration;
using Opc.Ua.Server;

namespace iml6yu.DataService.OpcUa
{
    public class DataServiceOpcUa : IDataService
    {

        public string Name => Option.ServiceName;

        public bool IsRuning
        {
            get
            {
                try
                {
                    return OpcUaInstance != null
                   && StandardServer != null
                   && NodeManager != null
                   && StandardServer.CurrentInstance != null
                   && StandardServer.CurrentState == ServerState.Running;
                }
                catch (Exception ex)
                {
                    return false;
                }

            }
        }
        protected DataServiceOpcUaOption Option { get; }

        protected CancellationToken StopToken { get; set; }

        protected ILogger Logger { get; set; }

        protected ApplicationInstance? OpcUaInstance { get; private set; }
        protected DataServiceNodeManagerFactory NodeManagerFactory { get; private set; }
        protected DataServiceNodeManager? NodeManager => NodeManagerFactory?.NodeManager;
        protected StandardServer? StandardServer { get; private set; }
        /// <summary>
        /// 构造函数
        /// </summary>
        /// <param name="option">配置</param>
        public DataServiceOpcUa(DataServiceOpcUaOption option, ILogger logger)
        {
            Logger = logger;
            // 启动前校验认证配置，禁止在“关闭匿名且没有任何账号”的情况下启动服务端
            option.Validate();
            Option = option;

            var storages = option.Storages ?? new List<DataServiceStorageOption>();
            var nodeConfig = storages.ToDictionary(t => t.Id, t => (t.DefaultValues ?? new List<DataServiceStorageDefaultObjectItem>()).ToList());

            #region 处理心跳地址
            var allDefaultNodes = storages.SelectMany(t => (t.DefaultValues ?? new List<DataServiceStorageDefaultObjectItem>()).ToList()).ToList();
            var heartId = $"HeartByAutoCreate";
            foreach (var storage in storages)
            {
                //如果配置了心跳地址，则检查是否已经存在于默认节点中，如果不存在则自动创建一个心跳节点
                if (storage.Heart != null && !string.IsNullOrEmpty(storage.Heart.HeartAddress))
                {
                    //默认地址不包含心跳地址
                    if (!allDefaultNodes.Any(t => t.Address == storage.Heart.HeartAddress))
                    {
                        if (!nodeConfig.ContainsKey(heartId))
                            nodeConfig.Add(heartId, new List<DataServiceStorageDefaultObjectItem>());

                        if (!nodeConfig[heartId].Any(t => t.Address == storage.Heart.HeartAddress))
                        {
                            nodeConfig[heartId].Add(new DataServiceStorageDefaultObjectItem()
                            {
                                Address = storage.Heart.HeartAddress,
                                ValueType = storage.Heart.HeartType == HeartType.Time ? TypeCode.DateTime : TypeCode.Int32,
                                DefaultValue = storage.Heart.HeartType == HeartType.Time ? DateTime.Now : 0
                            });
                        }
                    }
                }
            }
            #endregion  
            // 传入 AllowClientWrite 决定点位是否允许客户端写入
            NodeManagerFactory = new DataServiceNodeManagerFactory(nodeConfig, option.AllowClientWrite, option.Namespaces);
        }
        public void StartServicer(CancellationToken token)
        {
            // 先设置停止令牌，避免心跳任务启动时读到的还是默认令牌
            StopToken = token;
            if (StandardServer == null)
            {
                StandardServer = CreateServer(Option);
            }

            if (OpcUaInstance == null)
                throw new InvalidOperationException("OPC UA 应用实例未初始化，无法启动服务。");
            OpcUaInstance.StartAsync(StandardServer).Wait(token);
            // 输出实际监听/广播的端点地址与安全策略，便于排查客户端无法发现/连接的问题
            Logger.LogInformation($"OPC UA 服务端已启动，端点地址：{GetBaseAddress(Option)}，" +
                $"安全策略：None{(Option.EnableBasic256Sha256 ? "、Basic256Sha256(SignAndEncrypt/Sign)" : string.Empty)}，" +
                $"用户认证：{(Option.AllowAnonymous ? "匿名" : "仅账号密码")}{(Option.Users?.Any(u => u != null && !string.IsNullOrWhiteSpace(u.UserName)) == true ? "+账号密码" : string.Empty)}");
            AsyncHeartBeat();
        }
        public void StopServicer()
        {
            try
            {
                StandardServer?.Stop();
                OpcUaInstance?.Stop();
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, ex.Message);
            }
            finally
            {
                OpcUaInstance = null;
                StandardServer = null;
            }

        }

        public async Task<List<MessageResult>> WriteAsync(DataWriteContract data)
        {
            var results = new List<MessageResult>();
            foreach (var item in data.Datas)
                results.Add(await WriteAsync(item));
            return results;
        }

        public async Task<MessageResult> WriteAsync(DataWriteContractItem data)
        {
            return await WriteAsync(data.Address, data.Value);
        }

        public Task<MessageResult> WriteAsync<T>(string address, T data)
        {
            if (NodeManager == null)
                return Task.FromResult(MessageResult.Failed(ResultType.Failed, "还未初始化完成！Init is not Compated!"));
            try
            {
                // 走节点管理器的统一写入入口：类型转换 + 加锁 + 触发订阅变更通知
                if (!NodeManager.TrySetValue(address, data, null, out var error))
                    return Task.FromResult(MessageResult.Failed(ResultType.Failed, error ?? $"当前地址（{address}）不存在！The Address({address}) is not found!"));
                return Task.FromResult(MessageResult.Success());
            }
            catch (Exception ex)
            {
                return Task.FromResult(MessageResult.Failed(ResultType.DeviceReadError, ex.Message, ex));
            }
        }

        private StandardServer CreateServer(DataServiceOpcUaOption option)
        {
            if (option.IsLogRecordData && Logger != null)
            {
                Utils.SetLogger(Logger);
                Utils.SetLogLevel(LogLevel.Trace);
            }
            OpcUaInstance = new ApplicationInstance();
            // 创建基础配置（替代加载外部XML文件）
            Opc.Ua.ApplicationConfiguration config = new Opc.Ua.ApplicationConfiguration
            {
                ApplicationName = option.ServiceName,
                ApplicationUri = Utils.Format("urn:{0}:{1}", option.IPAddress, option.ServiceName),
                ProductUri = $"urn:iml6yu:{option.ServiceName}",
                // 显式声明为服务端类型，避免使用枚举默认值（Client）
                ApplicationType = ApplicationType.Server,
                SecurityConfiguration = new SecurityConfiguration
                {
                    // 自动接受所有客户端证书（仅为演示方便，生产环境慎用）
                    AutoAcceptUntrustedCertificates = true,
                    // 设置证书存储路径
                    ApplicationCertificate = new CertificateIdentifier
                    {
                        StoreType = "Directory",
                        StorePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".ua_certs/own"),
                        // 指定证书主题，保证证书查找/自签生成稳定；用户名密码令牌依赖服务端证书完成握手
                        SubjectName = string.IsNullOrWhiteSpace(option.ServiceName) ? "CN=iml6yu.DataService.OpcUa" : $"CN={option.ServiceName}"
                    },
                    TrustedIssuerCertificates = new CertificateTrustList()
                    {
                        StoreType = "Directory",
                        StorePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".ua_certs/issuer"),
                    },
                    TrustedPeerCertificates = new CertificateTrustList()
                    {
                        StoreType = "Directory",
                        StorePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".ua_certs/peer"),
                    },
                    TrustedUserCertificates = new CertificateTrustList()
                    {
                        StoreType = "Directory",
                        StorePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".ua_certs/user")
                    },
                    UserIssuerCertificates = new CertificateTrustList()
                    {
                        StoreType = "Directory",
                        StorePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".ua_certs/userIssuer")
                    },
                },
                ServerConfiguration = new ServerConfiguration
                {
                    // 服务器基地址统一由 IPAddress + Port 生成
                    BaseAddresses = new StringCollection(new[] { GetBaseAddress(option) }),
                    // 安全策略：None 兼容匿名/账号密码客户端；可同时开放 Basic256Sha256 加密端点
                    SecurityPolicies = BuildSecurityPolicies(option),
                    // 用户令牌策略：根据配置生成 匿名 / 用户名密码 入口
                    UserTokenPolicies = BuildUserTokenPolicies(option)
                },
                // 传输配额等设置使用默认值
                TransportQuotas = new TransportQuotas { OperationTimeout = 15000 }
            };
            config.ValidateAsync(ApplicationType.Server).Wait();
            OpcUaInstance.ApplicationConfiguration = config;

            EnsureApplicationCertificate(config);

            // 3. 创建服务器实例并启动（使用自定义 StandardServer 以挂载用户身份校验事件）
            StandardServer server = new DataServiceStandardServer(option, Logger);
            server.AddNodeManager(NodeManagerFactory);
            return server;
        }

        /// <summary>
        /// 生成服务端基地址 opc.tcp://{IPAddress}:{Port}/
        /// （IPAddress 支持 localhost、本机网卡 IP 或 0.0.0.0 监听所有网卡）
        /// </summary>
        private static string GetBaseAddress(DataServiceOpcUaOption option)
        {
            return $"opc.tcp://{option.IPAddress}:{option.Port}/";
        }

        /// <summary>
        /// 构造安全策略集合：始终开放 None；开启 EnableBasic256Sha256 时额外开放
        /// Basic256Sha256 的 SignAndEncrypt 与 Sign 端点，兼容默认使用加密连接的客户端
        /// </summary>
        private static ServerSecurityPolicyCollection BuildSecurityPolicies(DataServiceOpcUaOption option)
        {
            var policies = new ServerSecurityPolicyCollection
            {
                new ServerSecurityPolicy
                {
                    SecurityMode = MessageSecurityMode.None,
                    SecurityPolicyUri = SecurityPolicies.None
                }
            };

            if (option.EnableBasic256Sha256)
            {
                policies.Add(new ServerSecurityPolicy
                {
                    SecurityMode = MessageSecurityMode.SignAndEncrypt,
                    SecurityPolicyUri = SecurityPolicies.Basic256Sha256
                });
                policies.Add(new ServerSecurityPolicy
                {
                    SecurityMode = MessageSecurityMode.Sign,
                    SecurityPolicyUri = SecurityPolicies.Basic256Sha256
                });
            }
            return policies;
        }

        /// <summary>
        /// 校验收应用实例证书。
        /// 若本地已存在旧的自签名证书（例如修改了 IPAddress / ServiceName 后域名与应用配置不匹配导致校验失败），
        /// 则删除自有证书存储中的旧证书并重新生成，避免服务端启动失败。
        /// </summary>
        private void EnsureApplicationCertificate(Opc.Ua.ApplicationConfiguration config)
        {
            if (OpcUaInstance == null)
                throw new InvalidOperationException("OPC UA 应用实例未初始化。");

            try
            {
                OpcUaInstance.CheckApplicationInstanceCertificatesAsync(false, 0).AsTask().Wait();
            }
            catch (Exception ex) when (ex is ServiceResultException || ex.InnerException is ServiceResultException)
            {
                Logger.LogWarning(ex, "应用实例证书校验失败（可能与当前 IPAddress/ServiceName 配置不匹配），正在删除旧的自签名证书并重新生成。");
                DeleteOwnCertificates(config);
                OpcUaInstance.CheckApplicationInstanceCertificatesAsync(false, 0).AsTask().Wait();
            }
        }

        /// <summary>
        /// 删除当前应用自有证书存储（SecurityConfiguration.ApplicationCertificate 指定的 own 目录）中的证书，
        /// 仅影响本服务自己生成的证书，不触碰受信任/其他证书存储。
        /// </summary>
        private static void DeleteOwnCertificates(Opc.Ua.ApplicationConfiguration config)
        {
            var store = config.SecurityConfiguration.ApplicationCertificate.OpenStore();
            try
            {
                var certificates = store.EnumerateAsync().GetAwaiter().GetResult();
                foreach (var certificate in certificates)
                {
                    store.DeleteAsync(certificate.Thumbprint).GetAwaiter().GetResult();
                }
            }
            finally
            {
                store.Close();
            }
        }

        /// <summary>
        /// 根据配置生成用户令牌策略：
        /// AllowAnonymous=true 时开放匿名入口；配置了 Users 时开放用户名密码入口
        /// </summary>
        private static UserTokenPolicyCollection BuildUserTokenPolicies(DataServiceOpcUaOption option)
        {
            var policies = new UserTokenPolicyCollection();
            if (option.AllowAnonymous)
                policies.Add(new UserTokenPolicy(UserTokenType.Anonymous));
            if (option.Users != null && option.Users.Any(u => u != null && !string.IsNullOrWhiteSpace(u.UserName)))
                policies.Add(new UserTokenPolicy(UserTokenType.UserName));
            return policies;
        }

        protected void AsyncHeartBeat()
        {
            foreach (var slave in Option.Storages ?? new List<DataServiceStorageOption>())
            {
                if (slave.Heart == null || string.IsNullOrEmpty(slave.Heart.HeartAddress))
                    continue;
                var heartNode = NodeManager?.Find(slave.Heart.HeartAddress) as BaseDataVariableState;
                if (heartNode == null)
                {
                    Logger.LogError($"未配置心跳节点，心跳地址({slave.Heart.HeartAddress})不存在,The hear address({slave.Heart.HeartAddress}) not exist.");
                    continue;
                }
                var ts = TimeSpan.FromMilliseconds(slave.Heart.HeartInterval);
                switch (slave.Heart.HeartType)
                {
                    case Core.Configs.HeartType.OddOrEven:
                        Task.Run(async () => { await WriteHeartDataAsync(heartNode, 0, ts, v => ((v++) % 2)); });
                        break;
                    case Core.Configs.HeartType.Number:
                        Task.Run(async () => { await WriteHeartDataAsync(heartNode, 0, ts, v => { if (v > int.MaxValue) v = 0; return ++v; }); });
                        break;
                    case Core.Configs.HeartType.Time:
                        Task.Run(async () => { await WriteHeartDataAsync(heartNode, DateTime.Now, ts, v => DateTime.Now); });
                        break;
                }
            }
        }

        protected virtual async Task WriteHeartDataAsync<T>(BaseDataVariableState heartNode, T value, TimeSpan interval, Func<T, T> funcValue) where T : struct
        {
            var token = StopToken;
            if (token.IsCancellationRequested)
                return;
            try
            {
                // 走统一写入入口，保证心跳变化能够推送给订阅中的客户端
                NodeManager?.TrySetValue(heartNode, value, null, out _);
                if (token.IsCancellationRequested)
                    return;
                await Task.Delay(interval, token);
            }
            catch (OperationCanceledException)
            {
                // 服务停止时取消心跳等待，退出循环
                return;
            }
            value = funcValue(value);
            await WriteHeartDataAsync(heartNode, value, interval, funcValue);
        }

        /// <summary>
        /// 自定义 StandardServer：服务启动后挂载用户身份校验事件，
        /// 支持“匿名可连接”和“必须填写用户名密码”两种认证方式。
        /// </summary>
        private sealed class DataServiceStandardServer : StandardServer
        {
            private readonly DataServiceOpcUaOption option;
            private readonly ILogger? logger;

            public DataServiceStandardServer(DataServiceOpcUaOption option, ILogger? logger)
            {
                this.option = option;
                this.logger = logger;
            }

            protected override void OnServerStarted(IServerInternal server)
            {
                base.OnServerStarted(server);
                // 客户端 ActivateSession 时触发 ImpersonateUser，用于校验客户端提交的用户身份令牌
                server.SessionManager.ImpersonateUser += OnImpersonateUser;
            }

            /// <summary>
            /// 用户身份校验回调：根据配置决定放行匿名或校验账号密码
            /// </summary>
            private void OnImpersonateUser(ISession session, ImpersonateEventArgs args)
            {
                try
                {
                    switch (args.NewIdentity)
                    {
                        case AnonymousIdentityToken:
                            if (option.AllowAnonymous)
                            {
                                args.Identity = new UserIdentity(new AnonymousIdentityToken());
                            }
                            else
                            {
                                logger?.LogWarning("拒绝匿名连接：服务端已关闭匿名访问(AllowAnonymous=false)。");
                                args.IdentityValidationError = StatusCodes.BadUserAccessDenied;
                            }
                            break;

                        case UserNameIdentityToken userNameToken:
                            // DecryptedPassword 由 OPC UA 协议栈在解析令牌时解密并回填
                            if (option.ValidateUser(userNameToken.UserName, userNameToken.DecryptedPassword))
                            {
                                args.Identity = new UserIdentity(userNameToken);
                            }
                            else
                            {
                                logger?.LogWarning($"用户（{userNameToken.UserName}）身份校验失败：用户名或密码错误。");
                                args.IdentityValidationError = StatusCodes.BadUserAccessDenied;
                            }
                            break;

                        default:
                            logger?.LogWarning($"不支持的用户令牌类型：{args.NewIdentity?.GetType().Name}");
                            args.IdentityValidationError = StatusCodes.BadUserAccessDenied;
                            break;
                    }
                }
                catch (Exception ex)
                {
                    logger?.LogError(ex, $"用户身份校验异常：{ex.Message}");
                    args.IdentityValidationError = StatusCodes.BadUserAccessDenied;
                }
            }
        }
    }
}
