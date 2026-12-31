using iml6yu.DataService.Core.Configs;
using iml6yu.DataService.OpcUa;
using iml6yu.DataService.OpcUa.Configs;
using iml6yu.DataReceive.OPCUA;
using Microsoft.Extensions.Logging.Abstractions;
using Opc.Ua;
using Opc.Ua.Client;
using System.Net;
using System.Net.Sockets;

namespace TestProject.DataService;

/// <summary>
/// OPC UA 服务端认证配置与读写测试。
/// 说明：一个进程内 OPC UA StandardServer.CurrentInstance 为静态单例，
/// 因此该类中的集成测试串行执行，每个用例启动后立即在 finally 中停止服务。
/// </summary>
[TestClass]
[DoNotParallelize]
public class OpcUaServerTests
{
    [TestMethod]
    public void Option_ShouldHaveExpectedDefaults()
    {
        var option = new DataServiceOpcUaOption();

        Assert.AreEqual("localhost", option.IPAddress);
        Assert.AreEqual(4840, option.Port);
        Assert.IsTrue(option.AllowAnonymous);
        Assert.IsTrue(option.AllowClientWrite);
        Assert.IsNotNull(option.Users);
        Assert.AreEqual(0, option.Users.Count);
        Assert.IsTrue(option.EnableBasic256Sha256);
    }

    [TestMethod]
    public void Option_Validate_WithAnonymousDisabledAndNoUsers_ShouldThrow()
    {
        var option = new DataServiceOpcUaOption { AllowAnonymous = false };

        Assert.ThrowsException<InvalidOperationException>(() => option.Validate());
    }

    [TestMethod]
    public void Option_Validate_WithAnonymousDisabledAndUserConfigured_ShouldPass()
    {
        var option = new DataServiceOpcUaOption
        {
            AllowAnonymous = false,
            Users = new List<OpcUaUserOption>
            {
                new() { UserName = "opcuser", Password = "opc123456" }
            }
        };

        option.Validate();
    }

    [TestMethod]
    public void Option_Validate_WithEmptyPassword_ShouldThrow()
    {
        var option = new DataServiceOpcUaOption
        {
            Users = new List<OpcUaUserOption>
            {
                new() { UserName = "opcuser", Password = "" }
            }
        };

        Assert.ThrowsException<InvalidOperationException>(() => option.Validate());
    }

    [TestMethod]
    public void Option_ValidateUser_ShouldMatchOnlyConfiguredAccount()
    {
        var option = new DataServiceOpcUaOption
        {
            Users = new List<OpcUaUserOption>
            {
                new() { UserName = "opcuser", Password = "opc123456" },
                new() { UserName = "second", Password = "pwd" }
            }
        };

        Assert.IsTrue(option.ValidateUser("opcuser", "opc123456"));
        Assert.IsTrue(option.ValidateUser("second", "pwd"));
        Assert.IsFalse(option.ValidateUser("opcuser", "wrong"));
        Assert.IsFalse(option.ValidateUser("unknown", "opc123456"));
        Assert.IsFalse(option.ValidateUser(null, "opc123456"));
        Assert.IsFalse(option.ValidateUser("opcuser", null));
    }

    [TestMethod]
    public void NodeManagerFactory_ShouldKeepConfiguredNamespaces()
    {
        var factory = new DataServiceNodeManagerFactory(new Dictionary<string, List<DataServiceStorageDefaultObjectItem>>(), true, "custom-namespace", "custom-namespace");

        Assert.IsTrue(factory.NamespacesUris.Contains("http://iml6yu-dataservice-server"));
        Assert.IsTrue(factory.NamespacesUris.Contains("custom-namespace"));
        // 重复命名空间只注册一次
        Assert.AreEqual(2, factory.NamespacesUris.Count);
    }

    [TestMethod]
    public async Task SecureConnection_SignAndEncrypt_ClientCanRead()
    {
        int port = GetFreePort();
        var option = CreateOption(port, allowAnonymous: true);
        option.ServiceName = "TestOpcServerSecureConnect";
        option.EnableBasic256Sha256 = true;
        var service = new DataServiceOpcUa(option, NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        string certDir = Path.Combine(Path.GetTempPath(), "opc_test_client_" + Guid.NewGuid().ToString("N"));
        try
        {
            service.StartServicer(cts.Token);

            // 创建独立的客户端应用配置与自签名证书（存放于临时目录，避免污染证书存储）
            var appConfig = new Opc.Ua.ApplicationConfiguration
            {
                ApplicationName = "SecureTestClient",
                ApplicationUri = "urn:localhost:SecureTestClient",
                ApplicationType = Opc.Ua.ApplicationType.Client,
                SecurityConfiguration = new Opc.Ua.SecurityConfiguration
                {
                    ApplicationCertificate = new Opc.Ua.CertificateIdentifier { StoreType = "Directory", StorePath = Path.Combine(certDir, "own"), SubjectName = "CN=SecureTestClient" },
                    TrustedIssuerCertificates = new Opc.Ua.CertificateTrustList { StoreType = "Directory", StorePath = Path.Combine(certDir, "issuer") },
                    TrustedPeerCertificates = new Opc.Ua.CertificateTrustList { StoreType = "Directory", StorePath = Path.Combine(certDir, "peer") },
                    RejectedCertificateStore = new Opc.Ua.CertificateTrustList { StoreType = "Directory", StorePath = Path.Combine(certDir, "rejected") },
                    AutoAcceptUntrustedCertificates = true
                },
                TransportConfigurations = new Opc.Ua.TransportConfigurationCollection(),
                TransportQuotas = new Opc.Ua.TransportQuotas { OperationTimeout = 15000 },
                ClientConfiguration = new Opc.Ua.ClientConfiguration { DefaultSessionTimeout = 60000 },
                TraceConfiguration = new Opc.Ua.TraceConfiguration()
            };
            await appConfig.ValidateAsync(Opc.Ua.ApplicationType.Client);
            appConfig.CertificateValidator.CertificateValidation += (s, a) => a.Accept = true;
            var instance = new Opc.Ua.Configuration.ApplicationInstance { ApplicationConfiguration = appConfig };
            await instance.CheckApplicationInstanceCertificatesAsync(false, 0);

            // 选择安全端点，应命中选择 SignAndEncrypt + Basic256Sha256
            var endpointDescription = await CoreClientUtils.SelectEndpointAsync(appConfig, $"opc.tcp://127.0.0.1:{port}", true, 15000);
            Assert.AreEqual(MessageSecurityMode.SignAndEncrypt, endpointDescription.SecurityMode);
            Assert.AreEqual(SecurityPolicies.Basic256Sha256, endpointDescription.SecurityPolicyUri);

            // 建立加密会话并读取点位值
            var endpoint = new ConfiguredEndpoint(null, endpointDescription, EndpointConfiguration.Create(appConfig));
            using var session = await DefaultSessionFactory.Instance.CreateAsync(appConfig, endpoint, false, "SecureTestSession", 60000, new UserIdentity(new AnonymousIdentityToken()), null);
            var readResponse = await session.ReadAsync(null, 0, TimestampsToReturn.Both,
                new ReadValueIdCollection { new ReadValueId { NodeId = new NodeId("ns=2;s=TestInt1"), AttributeId = Attributes.Value } }, CancellationToken.None);
            Assert.AreEqual(1, Convert.ToInt32(readResponse.Results[0].Value));
        }
        finally
        {
            service.StopServicer();
            cts.Cancel();
            try { if (Directory.Exists(certDir)) Directory.Delete(certDir, true); } catch { /* 清理临时证书目录失败不影响测试结果 */ }
        }
    }

    [TestMethod]
    public async Task Discovery_ShouldExposeBasic256Sha256Endpoints_WhenEnabled()
    {
        int port = GetFreePort();
        var option = CreateOption(port, allowAnonymous: true);
        option.ServiceName = "TestOpcServerSecured";
        option.EnableBasic256Sha256 = true;
        var service = new DataServiceOpcUa(option, NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        using var client = new OpcUaClient { OpcUaName = "opc-secured-discovery-test" };
        try
        {
            service.StartServicer(cts.Token);

            using var discoveryClient = DiscoveryClient.Create(new Uri($"opc.tcp://127.0.0.1:{port}"), EndpointConfiguration.Create());
            var endpoints = discoveryClient.GetEndpoints(null);

            // None 端点保留，同时开放 SignAndEncrypt / Sign + Basic256Sha256 端点
            Assert.IsTrue(endpoints.Any(e => e.SecurityMode == MessageSecurityMode.None && e.SecurityPolicyUri == SecurityPolicies.None));
            Assert.IsTrue(endpoints.Any(e => e.SecurityMode == MessageSecurityMode.SignAndEncrypt && e.SecurityPolicyUri == SecurityPolicies.Basic256Sha256));
            Assert.IsTrue(endpoints.Any(e => e.SecurityMode == MessageSecurityMode.Sign && e.SecurityPolicyUri == SecurityPolicies.Basic256Sha256));

            // 开放安全策略后，None 连接仍可正常使用
            await client.ConnectServer($"opc.tcp://127.0.0.1:{port}");
            Assert.IsTrue(client.Connected);
        }
        finally
        {
            client.Dispose();
            service.StopServicer();
            cts.Cancel();
        }
    }

    [TestMethod]
    public async Task Discovery_GetEndpoints_WithWildcardBaseAddress_ShouldAdvertiseRequestedHost()
    {
        int port = GetFreePort();
        var option = CreateOption(port, allowAnonymous: true);
        // 0.0.0.0 监听所有网卡，客户端按实际访问地址发现时应返回对应主机的端点
        option.IPAddress = "0.0.0.0";
        option.ServiceName = "TestOpcServerAny";
        var service = new DataServiceOpcUa(option, NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        using var client = new OpcUaClient { OpcUaName = "opc-any-test" };
        try
        {
            service.StartServicer(cts.Token);

            var endpointConfiguration = EndpointConfiguration.Create();
            using var discoveryClient = DiscoveryClient.Create(new Uri($"opc.tcp://127.0.0.1:{port}"), endpointConfiguration);
            var endpoints = discoveryClient.GetEndpoints(null);

            Assert.IsTrue(endpoints.Count > 0, "GetEndpoints 应返回服务端端点");
            Assert.IsTrue(endpoints.Any(e => e.EndpointUrl.StartsWith($"opc.tcp://127.0.0.1:{port}/", StringComparison.OrdinalIgnoreCase)),
                "发现返回的端点地址应使用客户端访问的主机地址");
            Assert.IsTrue(endpoints.Any(e => e.Server.ApplicationName.Text == "TestOpcServerAny"));
            Assert.IsTrue(endpoints.Any(e => (e.Server.DiscoveryUrls ?? new StringCollection()).Any(u => u.StartsWith($"opc.tcp://127.0.0.1:{port}", StringComparison.OrdinalIgnoreCase))));

            await client.ConnectServer($"opc.tcp://127.0.0.1:{port}");
            Assert.IsTrue(client.Connected);
        }
        finally
        {
            client.Dispose();
            service.StopServicer();
            cts.Cancel();
        }
    }

    [TestMethod]
    public async Task Certificate_ShouldBeRegenerated_WhenAddressConfigChanged()
    {
        // 使用唯一服务名，避免受其他测试生成证书的影响
        string serviceName = $"CertRegen_{Guid.NewGuid():N}";
        int port = GetFreePort();
        var option = CreateOption(port, allowAnonymous: true);
        option.ServiceName = serviceName;
        option.IPAddress = "127.0.0.1";
        var service = new DataServiceOpcUa(option, NullLogger.Instance);
        using var cts = new CancellationTokenSource();

        // 第一次启动：按 127.0.0.1 生成自签名证书
        service.StartServicer(cts.Token);
        await Task.Delay(200);
        service.StopServicer();

        // 第二次启动：IPAddress 改为 localhost，原证书域名不匹配，应自动删除旧证书并重新生成后正常启动
        int port2 = GetFreePort();
        var option2 = CreateOption(port2, allowAnonymous: true);
        option2.ServiceName = serviceName;
        option2.IPAddress = "localhost";
        var service2 = new DataServiceOpcUa(option2, NullLogger.Instance);
        try
        {
            service2.StartServicer(cts.Token);
            Assert.IsTrue(service2.IsRuning, "修改地址配置后应能自动重新生成证书并启动服务");
        }
        finally
        {
            service2.StopServicer();
            cts.Cancel();
        }
    }

    [TestMethod]
    public async Task AnonymousServer_ClientCanReadAndServerWrite_WithTypeConversion()
    {
        int port = GetFreePort();
        var option = CreateOption(port, allowAnonymous: true);
        var service = new DataServiceOpcUa(option, NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        using var client = new OpcUaClient { OpcUaName = "opc-anonymous-test" };

        try
        {
            service.StartServicer(cts.Token);
            await client.ConnectServer($"opc.tcp://127.0.0.1:{port}");
            Assert.IsTrue(client.Connected);

            // 默认值读取
            var values = await client.ReadNodesAsync(new[] { new NodeId("ns=2;s=TestInt1"), new NodeId("ns=2;s=TestString") });
            Assert.AreEqual(1, Convert.ToInt32(values[0].Value));
            Assert.AreEqual("hello", Convert.ToString(values[1].Value));

            // 服务端写入后，客户端读取到新值；写入 int 到 String 节点应自动转换为字符串
            var writeResult = await service.WriteAsync("ns=2;s=TestInt1", 42);
            Assert.IsTrue(writeResult.State);
            writeResult = await service.WriteAsync("ns=2;s=TestString", 12345);
            Assert.IsTrue(writeResult.State);

            values = await client.ReadNodesAsync(new[] { new NodeId("ns=2;s=TestInt1"), new NodeId("ns=2;s=TestString") });
            Assert.AreEqual(42, Convert.ToInt32(values[0].Value));
            Assert.AreEqual("12345", Convert.ToString(values[1].Value));

            // 不存在的地址返回失败
            var failed = await service.WriteAsync("ns=2;s=NotExist", 1);
            Assert.IsFalse(failed.State);
        }
        finally
        {
            client.Dispose();
            service.StopServicer();
            cts.Cancel();
        }
    }

    [TestMethod]
    public async Task ReadOnlyServer_ClientWrite_ShouldBeRejected_ButServerWriteWorks()
    {
        int port = GetFreePort();
        var option = CreateOption(port, allowAnonymous: true);
        option.AllowClientWrite = false;
        var service = new DataServiceOpcUa(option, NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        using var client = new OpcUaClient { OpcUaName = "opc-readonly-test" };

        try
        {
            service.StartServicer(cts.Token);
            await client.ConnectServer($"opc.tcp://127.0.0.1:{port}");

            // 客户端直接写入只读点位应失败
            var clientWriteResult = await client.WriteNodeAsync("ns=2;s=TestInt1", 99);
            Assert.IsFalse(clientWriteResult);

            // 服务端内部写入仍然成功，客户端可读取到更新后的值
            var writeResult = await service.WriteAsync("ns=2;s=TestInt1", 77);
            Assert.IsTrue(writeResult.State);

            var values = await client.ReadNodesAsync(new[] { new NodeId("ns=2;s=TestInt1") });
            Assert.AreEqual(77, Convert.ToInt32(values[0].Value));
        }
        finally
        {
            client.Dispose();
            service.StopServicer();
            cts.Cancel();
        }
    }

    [TestMethod]
    public async Task UserPasswordServer_ShouldRequireValidCredentials()
    {
        int port = GetFreePort();
        var option = CreateOption(port, allowAnonymous: false, ("opcuser", "opc123456"));
        var service = new DataServiceOpcUa(option, NullLogger.Instance);
        using var cts = new CancellationTokenSource();
        string serverUrl = $"opc.tcp://127.0.0.1:{port}";

        try
        {
            service.StartServicer(cts.Token);

            // 匿名连接应被拒绝
            using (var anonymousClient = new OpcUaClient { OpcUaName = "opc-anonymous-reject" })
            {
                await AssertConnectFailsAsync(anonymousClient, serverUrl);
            }

            // 错误密码应被拒绝
            using (var wrongPasswordClient = new OpcUaClient
            {
                OpcUaName = "opc-wrong-password",
                UserIdentity = new UserIdentity("opcuser", "wrong-password")
            })
            {
                await AssertConnectFailsAsync(wrongPasswordClient, serverUrl);
            }

            // 正确账号密码可以连接并读取数据
            using var validClient = new OpcUaClient
            {
                OpcUaName = "opc-valid-user",
                UserIdentity = new UserIdentity("opcuser", "opc123456")
            };
            await validClient.ConnectServer(serverUrl);
            Assert.IsTrue(validClient.Connected);

            var values = await validClient.ReadNodesAsync(new[] { new NodeId("ns=2;s=TestInt1") });
            Assert.AreEqual(1, Convert.ToInt32(values[0].Value));
        }
        finally
        {
            service.StopServicer();
            cts.Cancel();
        }
    }

    /// <summary>
    /// 构造包含两个点位（Int32/String）的测试配置
    /// </summary>
    private static DataServiceOpcUaOption CreateOption(int port, bool allowAnonymous, params (string UserName, string Password)[] users)
    {
        return new DataServiceOpcUaOption
        {
            ServiceName = "TestOpcServer",
            IPAddress = "127.0.0.1",
            Port = port,
            Namespaces = "testns",
            AllowAnonymous = allowAnonymous,
            AllowClientWrite = true,
            Users = users.Select(u => new OpcUaUserOption { UserName = u.UserName, Password = u.Password }).ToList(),
            Storages = new List<DataServiceStorageOption>
            {
                new()
                {
                    Id = "Demo",
                    DefaultValues = new List<DataServiceStorageDefaultObjectItem>
                    {
                        new() { Address = "ns=2;s=TestInt1", DefaultValue = 1, ValueType = TypeCode.Int32 },
                        new() { Address = "ns=2;s=TestString", DefaultValue = "hello", ValueType = TypeCode.String }
                    }
                }
            }
        };
    }

    /// <summary>
    /// 断言客户端连接失败（认证被拒绝时会抛出 OPC UA 协议栈的 ServiceResultException 或其他异常）
    /// </summary>
    private static async Task AssertConnectFailsAsync(OpcUaClient client, string serverUrl)
    {
        bool failed = false;
        try
        {
            await client.ConnectServer(serverUrl);
        }
        catch (Exception)
        {
            failed = true;
        }
        Assert.IsTrue(failed, "预期连接被拒绝，但实际连接成功");
        Assert.IsFalse(client.Connected);
    }

    /// <summary>
    /// 申请一个未被占用的本地端口，避免集成测试之间端口冲突
    /// </summary>
    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
