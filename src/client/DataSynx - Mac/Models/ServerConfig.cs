using System;
namespace DataSynx.Models
{
	public class ServerConfig
	{
        public string id { get; set; }
        public string username { get; set; }
        public string password { get; set; }
        public AccountType AccountType { get; set; }
        public AccountTier AccountTier { get; set; }
        public int SpaceUsed { get; set; }
        public int TotalSpace { get; set; }
    }
}

