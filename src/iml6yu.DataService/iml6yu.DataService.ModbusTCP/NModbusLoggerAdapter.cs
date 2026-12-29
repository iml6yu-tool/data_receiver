using Microsoft.Extensions.Logging;
using NModbus;

namespace iml6yu.DataService.ModbusTCP
{
    /// <summary>
    /// 将 NModbus 内部日志转发到 ILogger，并将 TCP 收发报文统一转换为十六进制记录
    /// </summary>
    internal sealed class NModbusLoggerAdapter : IModbusLogger
    {
        private readonly ILogger _logger;

        public NModbusLoggerAdapter(ILogger logger)
        {
            _logger = logger;
        }

        public bool ShouldLog(LoggingLevel level)
        {
            return _logger.IsEnabled(LogLevel.Trace);
        }

        public void Log(LoggingLevel level, string message)
        {
            if (string.IsNullOrEmpty(message))
                return;

            if (TryLogFrame(message))
                return;

            switch (level)
            {
                case LoggingLevel.Trace:
                    _logger.LogTrace("{Message}", message);
                    break;
                case LoggingLevel.Debug:
                    _logger.LogDebug("{Message}", message);
                    break;
                case LoggingLevel.Information:
                    _logger.LogInformation("{Message}", message);
                    break;
                case LoggingLevel.Warning:
                    _logger.LogWarning("{Message}", message);
                    break;
                case LoggingLevel.Error:
                case LoggingLevel.Critical:
                    _logger.LogError("{Message}", message);
                    break;
            }
        }

        private bool TryLogFrame(string message)
        {
            string prefix;
            string direction;
            if (message.StartsWith("RX from Master", StringComparison.Ordinal))
            {
                prefix = "RX from Master at ";
                direction = "接收";
            }
            else if (message.StartsWith("TX to Master", StringComparison.Ordinal))
            {
                prefix = "TX to Master at ";
                direction = "发送";
            }
            else
            {
                return false;
            }

            // 形如：RX from Master at 127.0.0.1:50273: 0, 1, 0, 0, 0, 6, 1, 3, ...
            int separatorIndex = message.LastIndexOf(": ", StringComparison.Ordinal);
            if (separatorIndex <= prefix.Length || !message.StartsWith(prefix, StringComparison.Ordinal))
            {
                _logger.LogTrace("{Message}", message);
                return true;
            }

            string remote = message.Substring(prefix.Length, separatorIndex - prefix.Length);
            string data = message.Substring(separatorIndex + 2);
            string[] parts = data.Split(", ", StringSplitOptions.RemoveEmptyEntries);
            byte[] frame = new byte[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                if (!byte.TryParse(parts[i], out frame[i]))
                {
                    _logger.LogTrace("{Message}", message);
                    return true;
                }
            }

            _logger.LogTrace("Modbus TCP {Direction}报文，远端:{Remote}，长度:{Length}，报文:{Frame}",
                direction, remote, frame.Length, BitConverter.ToString(frame).Replace("-", " "));
            return true;
        }
    }
}
