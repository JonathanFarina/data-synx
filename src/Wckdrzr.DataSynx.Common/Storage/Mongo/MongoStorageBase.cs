using MongoDB.Driver;
using Wckdrzr.DataSynx.Common.Interfaces;
using Wckdrzr.DataSynx.Common.Models;

namespace Wckdrzr.DataSynx.Common.Storage.Mongo
{
	public class MongoStorageBase: IStorageBase
    {
        public string MongoConnectionString = "mongodb://myuser:mypassword@localhost:27018/?authSource=admin";
        public IMongoCollection<Fact> _facts;
        public MongoClient client;
        public IMongoDatabase database;

        public MongoStorageBase()
        {
            client = new MongoClient(MongoConnectionString);
            database = client.GetDatabase("DataSynx");
            _facts = database.GetCollection<Fact>("Facts");
        }

        public string GetFact()
        {
            FilterDefinition<Fact> filter = Builders<Fact>.Filter.Eq(x => x.IsActive, true);
            return _facts.Find(filter).FirstOrDefault().Identifier; 
        }

        public bool CheckFact(string fact)
        {
            FilterDefinition<Fact> filter = Builders<Fact>.Filter.Eq(x => x.Identifier, fact);
            Fact result = _facts.Find(filter).FirstOrDefault();

            if (result == null || result.IsActive == false)
            {
                return false;
            }

            if (result.IsActive == true)
            {
                return true;
            }

            return false;
        }
    }
}

