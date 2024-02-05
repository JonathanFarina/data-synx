using System.Collections;
using DataSynx.Common.Collections;

namespace DataSynx.Common.Models.Journal
{
    public class JournalEntry
    {
        public string UserGUID { get; set; }
        public string FullyQualifiedFilename { get; set; }
        public OrderedDictionary<long,HashRecord> BlockList { get; set; }
        public JournalState State { get; set; } = JournalState.NotSet;
        public long LastUpdated { get; set; }
    }
}