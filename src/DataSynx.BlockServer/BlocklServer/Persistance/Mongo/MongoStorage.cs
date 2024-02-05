using System;
using MongoDB.Driver;
using DataSynx.Common.Models.Account;
using DataSynx.Common.Models.Journal;
using DataSynx.Common.Models.Block;

namespace DataSynx.BlockServer.Persistance.Mongo
{
	public class MongoStorage : IStorage
	{
        string MongoConnectionString = "mongodb://myuser:mypassword@localhost:27018/?authSource=admin";
        private IMongoCollection<Block> _journals;
        private IMongoCollection<Block> _journalsEntries;
        private IMongoCollection<Account> _accounts;

        public MongoStorage()
		{
            var client = new MongoClient(MongoConnectionString);
            var database = client.GetDatabase("DataSynx");
            _journals = database.GetCollection<Block>("Blocks");
            _journalsEntries = database.GetCollection<Block>("JournalEntries");
            _accounts = database.GetCollection<Account>("Accounts");
        }

        Block IStorage.GetBlock(string GUID, string FQFilename)
        {

            FilterDefinition<Block> filter = Builders<Block>.Filter.Eq(x => x.UserGUID, GUID)
                & Builders<Block>.Filter.Eq(x => x.FullyQualifiedFilename, FQFilename);

            return _journalsEntries.Find(filter).FirstOrDefault();
        }

        bool IStorage.CommitBlock(Block journalEntry)
        {
            FilterDefinition<Block> filter = Builders<Block>.Filter.Eq(x => x.UserGUID, journalEntry.UserGUID)
                & Builders<Block>.Filter.Eq(x => x.FullyQualifiedFilename, journalEntry.FullyQualifiedFilename);

            var record = _journalsEntries.Find(filter).FirstOrDefault();

            dynamic result;

            try
            {
                if (record == null)
                {
                    result = _journalsEntries.InsertOneAsync(journalEntry);
                }
                else
                {
                    result = _journalsEntries.ReplaceOneAsync(
                        ent => ent.UserGUID == journalEntry.UserGUID && ent.FullyQualifiedFilename == journalEntry.FullyQualifiedFilename, journalEntry,
                        new ReplaceOptions { IsUpsert = true });
                }
                return true;
            }
            catch
            {
                return false;
            }

        }

        Account IStorage.GetAccount(Account account)
        {
            FilterDefinition<Account> filter = Builders<Account>.Filter.Eq(x => x.Username, account.Username);
            return _accounts.Find(filter).FirstOrDefault();
        }

        bool IStorage.SaveSave(Account account)
        {
            FilterDefinition<Account> filter = Builders<Account>.Filter.Eq(x => x.Username, account.Username);

            var record = _accounts.Find(filter).FirstOrDefault();

            dynamic result;

            try
            {
                if (record == null)
                {
                    result = _accounts.InsertOneAsync(account);
                }
                else
                {
                    result = _accounts.ReplaceOneAsync(acc => acc.Username == account.Username, account,new ReplaceOptions { IsUpsert = true });
                }
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}

