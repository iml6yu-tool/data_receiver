using iml6yu.DataService.Core.Configs;
using Opc.Ua;
using Opc.Ua.Server;

namespace iml6yu.DataService.OpcUa
{
    public class DataServiceNodeManagerFactory : INodeManagerFactory
    {
        private readonly Dictionary<string, List<DataServiceStorageDefaultObjectItem>> defaultNodes;
        private readonly bool allowClientWrite;
        private readonly object nodeManagerLock = new object();

        /// <summary>
        /// 实际保存命名空间的集合（修复原实现每次访问属性都新建空集合、导致配置的自定义命名空间丢失的问题）
        /// </summary>
        private readonly StringCollection namespacesUris = new StringCollection { "http://iml6yu-dataservice-server" };

        public StringCollection NamespacesUris => namespacesUris;
        public DataServiceNodeManager? NodeManager { get; private set; }

        /// <summary>
        /// 构造函数
        /// </summary>
        /// <param name="baseNodes">按文件夹分组的点位默认值配置</param>
        /// <param name="allowClientWrite">是否允许客户端写入点位（决定节点访问级别）</param>
        /// <param name="namespacesUris">额外注册的命名空间</param>
        public DataServiceNodeManagerFactory(Dictionary<string, List<DataServiceStorageDefaultObjectItem>> baseNodes, bool allowClientWrite = true, params string?[] namespacesUris)
        {
            this.defaultNodes = baseNodes;
            this.allowClientWrite = allowClientWrite;
            foreach (var ns in namespacesUris)
            {
                if (string.IsNullOrEmpty(ns)) continue;
                // 写入后备字段 namespacesUris 并去重，保证配置的命名空间真正生效
                if (!this.namespacesUris.Contains(ns))
                    this.namespacesUris.Add(ns);
            }
        }

        public INodeManager Create(IServerInternal server, ApplicationConfiguration configuration)
        {
            lock (nodeManagerLock)
            {
                if (NodeManager == null)
                    NodeManager = new DataServiceNodeManager(server, configuration, defaultNodes, allowClientWrite, NamespacesUris.ToArray());
            }
            return NodeManager;
        }
    }
}
