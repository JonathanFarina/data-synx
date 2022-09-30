using System;

namespace Wckdrzr.DataSynx.Common.Models.Account
{
	public class Account
	{
		public string Username { get; set; }
		public string Password { get; set; }
		public bool Exists { get; set; }
		public bool LoggedIn { get; set; }
		public AccountType AccountType { get; set; }
        public AccountTier AccountTier { get; set; }
		public int SpaceUsed { get; set; }
		public int TotalSpace { get; set; }
		public string SyncLocation { get; set; }

        public event EventHandler isDirty;

        public void IsDirty()
        {
            EventHandler handler = isDirty;
            if (null != handler) handler(this, EventArgs.Empty);
        }
    }
}

