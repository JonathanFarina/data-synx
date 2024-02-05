using System;
using DataSynx.Common.Collections;
using DataSynx.Common.Models.Journal;

namespace DataSynx.Common.Models.Block
{
	public class Block
	{
        public string UserGUID { get; set; }
        public string FullyQualifiedFilename { get; set; }
        public OrderedDictionary<long, HashRecord> BlockList { get; set; }
        public long LastUpdated { get; set; }
    }
}

