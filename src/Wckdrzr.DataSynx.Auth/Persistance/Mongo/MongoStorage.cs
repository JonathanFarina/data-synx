using System;
using MongoDB.Driver;
using Wckdrzr.DataSynx.Common.Models.Account;
using Wckdrzr.DataSynx.Common.Models.Journal;
using Wckdrzr.DataSynx.Protocol.V1.Commands.Client;

namespace Wckdrzr.DataSynx.Auth.Persistance.Mongo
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
            _accounts = database.GetCollection<Account>("Accounts");
        }

        bool IStorage.AuthenticateUser(LoginRequest login)
        {
            FilterDefinition<Account> filter = Builders<Account>.Filter.Eq(x => x.Username, login.Username);
            var result  = _accounts.Find(filter).FirstOrDefault();

            if (result!=null)
                return true;
            return false;
        }

        Account IStorage.GetAccount(Account account)
        {
            FilterDefinition<Account> filter = Builders<Account>.Filter.Eq(x => x.Username, account.Username);
            return _accounts.Find(filter).FirstOrDefault();
        }

        bool IStorage.SaveAccount(Account account)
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

