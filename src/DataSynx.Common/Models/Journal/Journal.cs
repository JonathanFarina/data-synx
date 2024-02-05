using System;
namespace DataSynx.Common.Models.Journal
{
	public class Journal
	{
        public string UserGUID { get; set; }
        public List<JournalEntry> Entries { get; set; }
        public long Timestamp { get; set; }
    }
}

