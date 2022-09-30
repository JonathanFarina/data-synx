using System;
namespace Wckdrzr.DataSynx.Protocol.V1.Commands
{
	public class Connect
	{
        public decimal ProtocolVersion { get; set; }
		public string Username { get; set; }
		public string Password { get; set; }
        public string ClientDeviceGUID { get; set; }
    }
}

