using System;
using MongoDB.Driver;
using Wckdrzr.DataSynx.Common.Models.Account;
using Wckdrzr.DataSynx.Common.Models.Journal;

namespace Wckdrzr.DataSynx.JournalServer.Persistance.Mongo
{
	public class MongoStorage : IStorage
	{
        string MongoConnectionString = "mongodb://myuser:mypassword@localhost:27018/?authSource=admin";
        private IMongoCollection<Journal> _journals;
        private IMongoCollection<JournalEntry> _journalsEntries;
        private IMongoCollection<Account> _accounts;

        public MongoStorage()
		{
            var client = new MongoClient(MongoConnectionString);
            var database = client.GetDatabase("DataSynx");
            _journals = database.GetCollection<Journal>("Journals");
            _journalsEntries = database.GetCollection<JournalEntry>("JournalEntries");
            _accounts = database.GetCollection<Account>("Accounts");
        }

        JournalEntry IStorage.GetJournalEntry(string GUID, string FQFilename)
        {

            FilterDefinition<JournalEntry> filter = Builders<JournalEntry>.Filter.Eq(x => x.UserGUID, GUID)
                & Builders<JournalEntry>.Filter.Eq(x => x.FullyQualifiedFilename, FQFilename);

            return _journalsEntries.Find(filter).FirstOrDefault();
        }

        Journal IStorage.List(string guid,long timestamp)
        {
            throw new NotImplementedException();
        }

        bool IStorage.CommitJournalEntry(JournalEntry journalEntry)
        {
            FilterDefinition<JournalEntry> filter = Builders<JournalEntry>.Filter.Eq(x => x.UserGUID, journalEntry.UserGUID)
                & Builders<JournalEntry>.Filter.Eq(x => x.FullyQualifiedFilename, journalEntry.FullyQualifiedFilename);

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

