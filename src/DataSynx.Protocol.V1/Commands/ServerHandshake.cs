using System;
using DataSynx.Protocol.V1.Commands;

namespace DataSynx.Protocol.V1.Commands
{
	public class Handshake
	{
		public ClientType ServerType { get; set; }
		public double ServerVersion { get; set; }
		public string ServerSalt { get; set; }
        public long Timestamp { get; set; }
    }
}

