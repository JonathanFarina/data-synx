using System;
using DataSynx.Protocol.V1.Commands;

namespace DataSynx.Protocol.V1.Commands
{
	public class Connect
	{   public ClientType ClientType { get; set; }
        public double ProtocolVersion { get; set; }
        public string DeviceGUID { get; set; }
    }
}

