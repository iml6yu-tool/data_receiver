using iml6yu.DataService.Core.Configs;
using Opc.Ua;
using Opc.Ua.Server;
using System.Globalization;

namespace iml6yu.DataService.OpcUa
{
    public class DataServiceNodeManager : CustomNodeManager2
    {
        private readonly Dictionary<string, List<DataServiceStorageDefaultObjectItem>> defaultNodes;

        /// <summary>
        /// 是否允许 OPC UA 客户端直接写入点位
        /// </summary>
        private readonly bool allowClientWrite;

        /// <summary>
        /// 节点配置的数据类型缓存，key 为运行时的完整 NodeId 字符串。
        /// 写入值时按该类型做转换，避免写入值与节点声明类型不一致导致客户端读取失败。
        /// </summary>
        private readonly Dictionary<string, TypeCode?> nodeValueTypes = new Dictionary<string, TypeCode?>(StringComparer.Ordinal);

        public DataServiceNodeManager(IServerInternal server, Dictionary<string, List<DataServiceStorageDefaultObjectItem>> folderNodeNames, bool allowClientWrite, params string[] namespaceUris) : base(server, namespaceUris)
        {
            this.defaultNodes = folderNodeNames;
            this.allowClientWrite = allowClientWrite;
        }

        public DataServiceNodeManager(IServerInternal server, ApplicationConfiguration configuration, Dictionary<string, List<DataServiceStorageDefaultObjectItem>> folderNodeNames, bool allowClientWrite, params string[] namespaceUris) : base(server, configuration, namespaceUris)
        {
            this.defaultNodes = folderNodeNames;
            this.allowClientWrite = allowClientWrite;
        }

        public DataServiceNodeManager(IServerInternal server, ApplicationConfiguration configuration, bool useSamplingGroups, Dictionary<string, List<DataServiceStorageDefaultObjectItem>> folderNodeNames, bool allowClientWrite, params string[] namespaceUris) : base(server, configuration, useSamplingGroups, namespaceUris)
        {
            this.defaultNodes = folderNodeNames;
            this.allowClientWrite = allowClientWrite;
        }

        protected override NodeStateCollection LoadPredefinedNodes(ISystemContext context)
        {
            NodeStateCollection predefinedNodes = new NodeStateCollection();
            // 加载阶段节点尚未注册到 PredefinedNodes，Find 无法用于判重，这里用局部集合记录已创建的节点地址
            HashSet<string> existsNodeIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (var name in this.defaultNodes.Keys)
            {
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                // 文件夹节点地址形如 ns=2;s=<name>，同名文件夹只创建一次
                NodeId folderNodeId = new NodeId(name, NamespaceIndex);
                if (!existsNodeIds.Add(folderNodeId.ToString()))
                    continue;

                var node = AddBaseFolderNode(name);
                predefinedNodes.Add(node);
                if (this.defaultNodes[name] == null)
                    continue;

                foreach (var item in this.defaultNodes[name])
                {
                    if (item == null || string.IsNullOrWhiteSpace(item.Address))
                        continue;

                    BaseDataVariableState? dataNode = CreateBaseDataVariableState(item, node);
                    if (dataNode == null)
                        continue;

                    // 重复地址配置时跳过后续节点，避免重复 NodeId 导致服务端加载失败
                    if (!existsNodeIds.Add(dataNode.NodeId.ToString()))
                        continue;

                    // 缓存点位配置的数据类型，写入时作为类型转换依据
                    nodeValueTypes[dataNode.NodeId.ToString()] = item.ValueType;
                    node.AddChild(dataNode);
                    predefinedNodes.Add(dataNode);
                }
            }

            return predefinedNodes;
        }

        /// <summary>
        /// 按配置的类型将默认值转换为节点值；未配置类型时原样返回
        /// </summary>
        public object? GetDataValue(object? defaultValue, TypeCode? valueType)
        {
            if (!valueType.HasValue)
                return defaultValue;
            if (defaultValue == null)
                return GetTypeDefaultValue(valueType.Value);
            if (valueType.Value == TypeCode.DateTime && defaultValue is string dateTimeText)
                return DateTime.Parse(dateTimeText, CultureInfo.InvariantCulture);
            return Convert.ChangeType(defaultValue, valueType.Value, CultureInfo.InvariantCulture);
        }

        public NodeId GetDataTypeId(TypeCode? valueType)
        {
            if (!valueType.HasValue)
                throw new ArgumentException("未配置ValueType,无法初始化。ValueType is required!");

            switch (valueType.Value)
            {
                case TypeCode.Boolean:
                    return DataTypeIds.Boolean;
                case TypeCode.Byte:
                    return DataTypeIds.Byte;
                case TypeCode.SByte:
                    return DataTypeIds.SByte;
                case TypeCode.String:
                    return DataTypeIds.String;
                case TypeCode.Char:
                    return DataTypeIds.String;
                case TypeCode.DateTime:
                    return DataTypeIds.DateTime;
                case TypeCode.Decimal:
                    return DataTypeIds.Decimal;
                case TypeCode.Double:
                    return DataTypeIds.Double;
                case TypeCode.Int16:
                    return DataTypeIds.Int16;
                case TypeCode.Int32:
                    return DataTypeIds.Int32;
                case TypeCode.Int64:
                    return DataTypeIds.Int64;
                case TypeCode.Single:
                    return DataTypeIds.Float;
                case TypeCode.UInt16:
                    return DataTypeIds.UInt16;
                case TypeCode.UInt32:
                    return DataTypeIds.UInt32;
                case TypeCode.UInt64:
                    return DataTypeIds.UInt64;

                default:
                    throw new ArgumentException($"ValueType的值 {valueType} 不支持！The {valueType} is not NotImplemented");
            }
        }

        public FolderState AddBaseFolderNode(string name)
        {
            // 1. 检查并创建 BaseNodeFolder（根文件夹）
            NodeId baseFolderNodeId = new NodeId(name, NamespaceIndex);

            // 关键步骤：尝试查找节点是否已存在
            var BaseNodeFolder = Find(baseFolderNodeId) as FolderState;

            if (BaseNodeFolder == null)
            {
                // 在Objects文件夹下创建一个名为配置Id的文件夹
                BaseNodeFolder = new FolderState(null)
                {
                    NodeId = baseFolderNodeId, // 节点ID：ns=2;s=DemoData
                    BrowseName = new QualifiedName(name, NamespaceIndex),
                    DisplayName = new LocalizedText(name),
                    TypeDefinitionId = ObjectTypeIds.FolderType
                };
            }
            // 将该文件夹链接到OPC UA地址空间的"Objects"根文件夹下
            BaseNodeFolder.AddReference(ReferenceTypes.Organizes, true, ObjectIds.ObjectsFolder);
            return BaseNodeFolder;
        }

        public BaseDataVariableState? CreateBaseDataVariableState(DataServiceStorageDefaultObjectItem item, FolderState node)
        {
            NodeId nodeId = ParseNodeId(item.Address);
            // 关键步骤：尝试查找节点是否已存在
            BaseDataVariableState? dataNode = Find(nodeId) as BaseDataVariableState;
            //当前节点已经存在，直接返回null,避免重复添加
            if (dataNode != null) return null;

            // 客户端是否可写由 allowClientWrite 决定；仅提供读取时访问级别为只读
            byte accessLevel = allowClientWrite
                ? (byte)(AccessLevels.CurrentRead | AccessLevels.CurrentWrite)
                : AccessLevels.CurrentRead;

            // 浏览名/显示名使用节点标识符而不是完整地址串（例如 ns=2;s=TestInt1 显示为 TestInt1）
            string displayName = nodeId.Identifier?.ToString() ?? item.Address;

            dataNode = new BaseDataVariableState(node)
            {
                NodeId = nodeId,
                BrowseName = new QualifiedName(displayName, NamespaceIndex),
                DisplayName = new LocalizedText(displayName),
                DataType = GetDataTypeId(item.ValueType),
                ValueRank = ValueRanks.Scalar,
                AccessLevel = accessLevel,
                UserAccessLevel = accessLevel,
                Value = GetDataValue(item.DefaultValue, item.ValueType),
                StatusCode = StatusCodes.Good,
                Timestamp = DateTime.UtcNow
            };
            return dataNode;
        }

        /// <summary>
        /// 写入点位值并触发变更通知（订阅该点位的客户端会收到数据变化通知）。
        /// </summary>
        /// <param name="address">点位地址（完整 NodeId 字符串，或不带命名空间的标识符）</param>
        /// <param name="value">待写入的值</param>
        /// <param name="valueType">写入值类型；传 null 时使用节点配置的 ValueType 做转换</param>
        /// <param name="error">失败原因，成功时为 null</param>
        /// <returns>写入成功返回 true</returns>
        public bool TrySetValue(string address, object? value, TypeCode? valueType, out string? error)
        {
            if (string.IsNullOrWhiteSpace(address))
            {
                error = "地址不能为空！The address is empty!";
                return false;
            }

            NodeState? state;
            try
            {
                state = Find(ParseNodeId(address));
            }
            catch (Exception ex)
            {
                error = $"地址格式错误（{address}）：{ex.Message}";
                return false;
            }

            if (state is not BaseDataVariableState node)
            {
                error = $"当前地址（{address}）不存在！The Address({address}) is not found!";
                return false;
            }

            return TrySetValue(node, value, valueType, out error);
        }

        /// <summary>
        /// 写入节点值并触发变更通知（供心跳等已持有节点对象的场景直接调用）。
        /// </summary>
        public bool TrySetValue(BaseDataVariableState node, object? value, TypeCode? valueType, out string? error)
        {
            error = null;
            if (node == null)
            {
                error = "节点不能为空！The node is null!";
                return false;
            }

            // 节点值的读写统一加锁，防止心跳线程与业务写入线程并发修改同一节点
            lock (Lock)
            {
                // 未显式指定类型时，使用节点配置的 ValueType，避免写入值与节点数据类型不一致
                TypeCode? targetType = valueType;
                if (!targetType.HasValue && nodeValueTypes.TryGetValue(node.NodeId.ToString(), out var configuredType))
                    targetType = configuredType;

                if (!TryConvertValue(value, targetType, out var convertedValue))
                {
                    error = $"值（{value}）无法转换为地址（{node.NodeId}）所需类型 {targetType}！";
                    return false;
                }

                node.Value = convertedValue;
                node.StatusCode = StatusCodes.Good;
                node.Timestamp = DateTime.UtcNow;
                // 关键：清空变更掩码会通知监控项/订阅，客户端才能收到 DataChange 推送
                node.ClearChangeMasks(SystemContext, false);
                return true;
            }
        }

        /// <summary>
        /// 解析点位地址：完整 NodeId 字符串（ns=2;s=XXX）按 NodeId.Parse 解析，
        /// 仅标识符则归属当前节点管理器命名空间
        /// </summary>
        private NodeId ParseNodeId(string address)
        {
            if (address.StartsWith("ns=", StringComparison.OrdinalIgnoreCase))
                return NodeId.Parse(address);
            return new NodeId(address, NamespaceIndex);
        }

        /// <summary>
        /// 按目标类型转换写入值
        /// </summary>
        private static bool TryConvertValue(object? value, TypeCode? valueType, out object? convertedValue)
        {
            convertedValue = value;
            if (!valueType.HasValue || value == null)
                return true;
            try
            {
                if (valueType.Value == TypeCode.DateTime && value is string dateTimeText)
                {
                    convertedValue = DateTime.Parse(dateTimeText, CultureInfo.InvariantCulture);
                    return true;
                }
                convertedValue = Convert.ChangeType(value, valueType.Value, CultureInfo.InvariantCulture);
                return true;
            }
            catch
            {
                convertedValue = null;
                return false;
            }
        }

        /// <summary>
        /// 获取指定类型码的默认值（默认值为 null 时使用）
        /// </summary>
        private static object GetTypeDefaultValue(TypeCode valueType)
        {
            switch (valueType)
            {
                case TypeCode.Boolean: return false;
                case TypeCode.Byte: return (byte)0;
                case TypeCode.SByte: return (sbyte)0;
                case TypeCode.Int16: return (short)0;
                case TypeCode.UInt16: return (ushort)0;
                case TypeCode.Int32: return 0;
                case TypeCode.UInt32: return 0u;
                case TypeCode.Int64: return 0L;
                case TypeCode.UInt64: return 0UL;
                case TypeCode.Single: return 0f;
                case TypeCode.Double: return 0d;
                case TypeCode.Decimal: return 0m;
                case TypeCode.Char: return '\0';
                case TypeCode.DateTime: return DateTime.MinValue;
                case TypeCode.String: return string.Empty;
                default: return null!;
            }
        }
    }
}
