using iml6yu.DataService.Core.Configs;
using Opc.Ua;
using Opc.Ua.Server;

namespace iml6yu.DataService.OpcUa
{
    public class DataServiceNodeManagerFactory : INodeManagerFactory
    {
        private Dictionary<string, List<DataServiceStorageDefaultObjectItem>> defaultNodes;
        private object nodeManagerLock = new object();
        public StringCollection NamespacesUris => new string[] { "http://iml6yu-dataservice-server" };
        public DataServiceNodeManager NodeManager { get; private set; }
        public DataServiceNodeManagerFactory(Dictionary<string, List<DataServiceStorageDefaultObjectItem>> baseNodes, params string?[] namespacesUris)
        {
            this.defaultNodes = baseNodes;
            foreach (var ns in namespacesUris)
            {
                if(string.IsNullOrEmpty(ns)) continue;
                if (!NamespacesUris.Contains(ns))
                    NamespacesUris.Add(ns);
            }
        }
        public INodeManager Create(IServerInternal server, ApplicationConfiguration configuration)
        {
            lock (nodeManagerLock)
            {
                if (NodeManager == null)
                    NodeManager = new DataServiceNodeManager(server, configuration, defaultNodes, NamespacesUris.ToArray());
            }
            return NodeManager;
        }
    }
}
