using System;
namespace Wckdrzr.DataSynx.Common.Objects
{
	public class Token
	{
		public string Id { get; set; }
		public string DeviceGUID { get; set; }
		public int TTL { get; set; }
		public int Refresh { get; set; }
		public List<Cliam> Claims { get; set; }
	}
}

