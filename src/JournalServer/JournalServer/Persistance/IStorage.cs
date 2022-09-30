using System;
using Wckdrzr.DataSynx.Common.Models.Account;
using Wckdrzr.DataSynx.Common.Models.Journal;

namespace Wckdrzr.DataSynx.JournalServer.Persistance
{
	public interface IStorage
	{
		//connection commands
		internal Account GetAccount(Account account);
		internal bool SaveSave(Account account);

		//Journal commands
		internal JournalEntry GetJournalEntry(string guid, string fqFilename);
		internal bool CommitJournalEntry(JournalEntry journalRecord);
		internal Journal List(string guid, long timeStamp);
	}
}

