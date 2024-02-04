using System;
using Wckdrzr.DataSynx.Protocol.V1.Commands;

namespace Wckdrzr.DataSynx.Protocol.V1.Commands
{
	public class Connect
	{   public ClientType ClientType { get; set; }
        public double ProtocolVersion { get; set; }
        public string DeviceGUID { get; set; }
    }
}

