using System;
using DataSynx.Common.Models.Account;
using DataSynx.Common.Models.Block;
using DataSynx.Common.Models.Journal;

namespace DataSynx.BlockServer.Persistance
{
	public interface IStorage
	{
		//connection commands
		internal Account GetAccount(Account account);
		internal bool SaveSave(Account account);

		//Journal commands
		internal Block GetBlock(string guid, string fqFilename);
		internal bool CommitBlock(Block block);
	}
}

