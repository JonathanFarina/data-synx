using System;
namespace JournalServer.Persistance
{
	public interface IStorage
	{
		internal JournalRecord GetJournalEntry(string FQFilename);
		internal bool CommitJournalEntry(JournalRecord journalRecord);
		internal List<JournalRecord> List(long epoc);
	}
}

