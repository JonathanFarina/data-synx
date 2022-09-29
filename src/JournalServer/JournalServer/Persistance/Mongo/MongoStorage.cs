using System;
using MongoDB.Driver;

namespace JournalServer.Persistance.Mongo
{
	public class MongoStorage : IStorage
	{
        string MongoConnectionString = "";

        public MongoStorage()
		{
            var client = new MongoClient(MongoConnectionString);
            var database = client.GetDatabase("Journals");
            //_catalogue = database.GetCollection<Catalogue>("Catalogue");
        }

        JournalRecord IStorage.GetJournalEntry(string FQFilename)
        {
            throw new NotImplementedException();
        }

        List<JournalRecord> IStorage.List(long epoc)
        {
            throw new NotImplementedException();
        }

        bool IStorage.CommitJournalEntry(JournalRecord journalRecord)
        {
            throw new NotImplementedException();
        }
    }
}

