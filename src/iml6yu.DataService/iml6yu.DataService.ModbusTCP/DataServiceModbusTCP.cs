using iml6yu.DataService.Modbus;
using iml6yu.DataService.Modbus.Configs;
using iml6yu.DataService.ModbusTCP.Configs;
using Microsoft.Extensions.Logging;
using NModbus;
using System.Net;

namespace iml6yu.DataService.ModbusTCP
{
    public class DataServiceModbusTCP : DataServiceModbus<DataServiceModbusOptionTCP>
    {
        private ModbusTcpListener? listener;

        public override bool IsRuning
        {
            get
            {
                return Network != null && listener != null && listener.IsActive;
            }
        }
        //public DataServiceModbusTCP() : base(null, null)
        //{
        //}
        //public DataServiceModbusTCP(DataServiceModbusOptionTCP option) : base(option, null)
        //{
        //}

        public DataServiceModbusTCP(DataServiceModbusOptionTCP option, ILogger logger) : base(option, logger)
        {
            if (option.IsLogRecordData && logger != null)
            {
                ModbusFactory defaultFactory = new ModbusFactory();
                Factory = new ModbusFactory(defaultFactory.GetAllFunctionServices(), false, new NModbusLoggerAdapter(logger));
            }
        }

        protected override IModbusSlaveNetwork CreateNetWork(DataServiceModbusOptionTCP option)
        {
            IPAddress iPAddress = IPAddress.Any;
            if (!string.IsNullOrEmpty(option.IPAddress))
                iPAddress = IPAddress.Parse(option.IPAddress);
            int port = option.Port;
#if NET6_0 || NET7_0
            listener?.Server.Close();
#endif
#if NET8_0_OR_GREATER
            listener?.Server.Close();
            listener?.Dispose();
#endif
            listener = new ModbusTcpListener(iPAddress, port);
            IModbusSlaveNetwork network = Factory.CreateSlaveNetwork(listener);
            listener.Start();
            return network;
        }
    }
}
