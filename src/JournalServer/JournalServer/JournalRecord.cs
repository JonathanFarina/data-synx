namespace JournalServer
{
    internal class JournalRecord
    {
        public string UserGUID;
        public string FullyQualifiedFilename;
        public Dictionary<string,HashRecord> BlockList;
        public JournalState State=JournalState.Ok;
        public long LastUpdated;
    }
}