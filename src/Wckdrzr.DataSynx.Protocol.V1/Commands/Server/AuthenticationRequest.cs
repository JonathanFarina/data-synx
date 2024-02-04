using System;
namespace Wckdrzr.DataSynx.Protocol.V1.Commands.Server
{
	public class AuthenticationRequest
	{
		public string DeviceGUID { get; set; }
		public string AuthenticationToken { get; set; }
        public string Fact { get; set; }
    }
}

