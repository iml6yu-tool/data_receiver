using Microsoft.Extensions.Logging;
using NModbus;
using NModbus.IO;

namespace iml6yu.DataService.ModbusRTU
{
    /// <summary>
    /// Modbus RTU 传输层包装，用于在不影响正常读写的前提下记录收发报文
    /// </summary>
    internal sealed class LoggingModbusRtuTransport : IModbusRtuTransport
    {
        private readonly IModbusRtuTransport _inner;
        private readonly ILogger _logger;

        public LoggingModbusRtuTransport(IModbusRtuTransport inner, ILogger logger)
        {
            _inner = inner;
            _logger = logger;
        }

        public IStreamResource StreamResource => _inner.StreamResource;

        public int Retries
        {
            get => _inner.Retries;
            set => _inner.Retries = value;
        }

        public uint RetryOnOldResponseThreshold
        {
            get => _inner.RetryOnOldResponseThreshold;
            set => _inner.RetryOnOldResponseThreshold = value;
        }

        public bool SlaveBusyUsesRetryCount
        {
            get => _inner.SlaveBusyUsesRetryCount;
            set => _inner.SlaveBusyUsesRetryCount = value;
        }

        public int WaitToRetryMilliseconds
        {
            get => _inner.WaitToRetryMilliseconds;
            set => _inner.WaitToRetryMilliseconds = value;
        }

        public int ReadTimeout
        {
            get => _inner.ReadTimeout;
            set => _inner.ReadTimeout = value;
        }

        public int WriteTimeout
        {
            get => _inner.WriteTimeout;
            set => _inner.WriteTimeout = value;
        }

        public bool CheckFrame
        {
            get => _inner.CheckFrame;
            set => _inner.CheckFrame = value;
        }

        public byte[] ReadRequest()
        {
            byte[] frame = _inner.ReadRequest();
            LogFrame("接收", frame);
            return frame;
        }

        public void Write(IModbusMessage message)
        {
            _inner.Write(message);
            LogFrame("发送", _inner.BuildMessageFrame(message));
        }

        public byte[] BuildMessageFrame(IModbusMessage message)
        {
            return _inner.BuildMessageFrame(message);
        }

        public T UnicastMessage<T>(IModbusMessage message) where T : IModbusMessage, new()
        {
            return _inner.UnicastMessage<T>(message);
        }

        public bool ChecksumsMatch(IModbusMessage message, byte[] messageFrame)
        {
            return _inner.ChecksumsMatch(message, messageFrame);
        }

        public void DiscardInBuffer()
        {
            _inner.DiscardInBuffer();
        }

        public void IgnoreResponse()
        {
            _inner.IgnoreResponse();
        }

        public void Dispose()
        {
            _inner.Dispose();
        }

        private void LogFrame(string direction, byte[] frame)
        {
            if (frame == null || frame.Length == 0)
                return;

            _logger.LogTrace("Modbus RTU {Direction}报文，长度:{Length}，报文:{Frame}",
                direction, frame.Length, BitConverter.ToString(frame).Replace("-", " "));
        }
    }
}
