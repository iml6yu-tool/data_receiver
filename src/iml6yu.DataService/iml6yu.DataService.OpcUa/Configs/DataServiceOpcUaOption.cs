using System.Security.Cryptography;
using System.Text;

namespace iml6yu.DataService.OpcUa.Configs
{
    public class DataServiceOpcUaOption : Core.Configs.DataServiceOption
    {
        /// <summary>
        /// 服务端监听地址，默认 localhost（仅本机可访问）。
        /// 需要远程访问或被客户端发现时配置为本机网卡 IP；配置为 0.0.0.0 表示监听所有网卡。
        /// 与 Port 一起决定服务端基地址 opc.tcp://{IPAddress}:{Port}/ 以及服务身份 ApplicationUri。
        /// </summary>
        public string IPAddress { get; set; } = "localhost";
        /// <summary>
        /// 服务端监听端口，默认 4840
        /// </summary>
        public int Port { get; set; } = 4840;
        public string? Namespaces { get; set; }

        /// <summary>
        /// 是否允许匿名（不填写账号密码）连接，默认 true。
        /// 配置为 true 时任意客户端可以直接匿名连接读取数据；
        /// 配置为 false 时客户端必须使用 Users 中配置的账号密码，且 Users 不能为空。
        /// </summary>
        public bool AllowAnonymous { get; set; } = true;

        /// <summary>
        /// 允许连接的账号列表（用户名/密码）。
        /// 配置了账号后会开放用户名密码登录入口；可与 AllowAnonymous 同时开启，
        /// 也可以将 AllowAnonymous 置为 false 强制客户端必须登录。
        /// </summary>
        public List<OpcUaUserOption> Users { get; set; } = new List<OpcUaUserOption>();

        /// <summary>
        /// 是否在 None 之外额外开放 Basic256Sha256 安全策略端点（SignAndEncrypt / Sign），默认 true。
        /// 常见 OPC UA 客户端（如 OPC UA Technology Sample）默认使用 SignAndEncrypt + Basic256Sha256，
        /// 开启后可直接匹配该安全模式；关闭后仅开放 None 端点。
        /// </summary>
        public bool EnableBasic256Sha256 { get; set; } = true;

        /// <summary>
        /// 是否允许 OPC UA 客户端直接写入点位，默认 true（保持原有行为）。
        /// 仅需要向客户端提供只读数据时，可配置为 false，此时点位访问级别降为只读。
        /// </summary>
        public bool AllowClientWrite { get; set; } = true;

        /// <summary>
        /// 校验用户名密码是否与配置的账号匹配。
        /// 用于服务端收到客户端用户名令牌（UserNameIdentityToken）时的身份认证。
        /// </summary>
        /// <param name="userName">客户端提交的用户名</param>
        /// <param name="password">客户端提交的明文密码（协议栈已解密）</param>
        /// <returns>匹配返回 true，否则返回 false</returns>
        public bool ValidateUser(string? userName, string? password)
        {
            if (string.IsNullOrEmpty(userName) || Users == null || Users.Count == 0)
                return false;

            foreach (var user in Users)
            {
                if (user == null || string.IsNullOrEmpty(user.UserName))
                    continue;
                // 用户名不匹配直接跳过
                if (!string.Equals(user.UserName, userName, StringComparison.Ordinal))
                    continue;
                // 密码使用固定时间比较，避免通过响应耗时差异猜测密码
                return FixedTimeEquals(user.Password ?? string.Empty, password ?? string.Empty);
            }
            return false;
        }

        /// <summary>
        /// 启动前校验配置的合法性，避免在无任何认证保护的情况下启动服务端。
        /// </summary>
        public void Validate()
        {
            if (!AllowAnonymous && !(Users?.Any(u => u != null && !string.IsNullOrWhiteSpace(u.UserName)) ?? false))
                throw new InvalidOperationException("已关闭匿名访问(AllowAnonymous=false)，但未配置任何可用账号(Users)，请至少配置一个用户名和密码。");

            if (Users == null)
                return;

            foreach (var user in Users)
            {
                if (user == null)
                    continue;
                if (string.IsNullOrWhiteSpace(user.UserName))
                    throw new InvalidOperationException("Users 中存在用户名为空的账号配置，请检查配置。");
                if (string.IsNullOrEmpty(user.Password))
                    throw new InvalidOperationException($"用户 {user.UserName} 未配置密码(Password)，请检查配置。");
            }
        }

        /// <summary>
        /// 与长度无关的固定时间字符串比较。
        /// </summary>
        private static bool FixedTimeEquals(string expected, string actual)
        {
            byte[] expectedBytes = Encoding.UTF8.GetBytes(expected);
            byte[] actualBytes = Encoding.UTF8.GetBytes(actual);
            if (expectedBytes.Length != actualBytes.Length)
            {
                // 长度不同时也执行一次固定时间比较，避免长度差异暴露明显的时序特征
                _ = CryptographicOperations.FixedTimeEquals(expectedBytes, expectedBytes);
                return false;
            }
            return CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
        }
    }

    /// <summary>
    /// OPC UA 服务端允许登录的用户名密码账号
    /// </summary>
    public class OpcUaUserOption
    {
        /// <summary>
        /// 用户名
        /// </summary>
        public string UserName { get; set; } = string.Empty;

        /// <summary>
        /// 密码（配置文件中为明文，请注意配置文件访问权限）
        /// </summary>
        public string Password { get; set; } = string.Empty;
    }
}
