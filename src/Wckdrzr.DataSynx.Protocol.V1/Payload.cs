using System;
namespace Wckdrzr.DataSynx.Protocol.V1
{
	public class Payload
	{
        public CommandList Command { get; set; }
        public string ClassName { get; set; }
        public object ClassObject { get; set; }
    }
}

