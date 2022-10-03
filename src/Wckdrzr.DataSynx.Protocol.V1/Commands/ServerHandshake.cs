using System;
using Wckdrzr.DataSynx.Protocol.V1.Commands.Server;

namespace Wckdrzr.DataSynx.Protocol.V1.Commands
{
	public class Handshake
	{
		public ClientType ServerType { get; set; }
		public double ServerVersion { get; set; }
        public long Timestamp { get; set; }
    }
}

