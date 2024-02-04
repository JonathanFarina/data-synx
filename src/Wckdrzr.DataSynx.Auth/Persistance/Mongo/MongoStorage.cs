
using MongoDB.Driver;
using Wckdrzr.DataSynx.Common.Models;
using Wckdrzr.DataSynx.Common.Models.Account;
using Wckdrzr.DataSynx.Common.Objects;
using Wckdrzr.DataSynx.Common.Storage.Mongo;
using Wckdrzr.DataSynx.Protocol.V1.Commands.Client;
using Wckdrzr.DataSynx.Protocol.V1.Commands.Server;

namespace Wckdrzr.DataSynx.Auth.Persistance.Mongo
{
	public class MongoStorage : MongoStorageBase, IStorage
	{
        private IMongoCollection<Account> _accounts;
        private IMongoCollection<Token> _tokens;

        public MongoStorage():base()
		{            
            _accounts = database.GetCollection<Account>("Accounts");
            _tokens = database.GetCollection<Token>("Tokens");
        }

        Account? IStorage.GetUser(string user)
        {
            FilterDefinition<Account> filter = Builders<Account>.Filter.Eq(x => x.Username, user);

            var result  = _accounts.Find(filter).FirstOrDefault();

            if (result != null)
            {
                return result;
            }

            return null;
        }

        Token? IStorage.GetUserToken(Token token)
        {
            FilterDefinition<Token> filter = Builders<Token>.Filter.Eq(x => x.Id, token.Id);

            var result = _tokens.Find(filter).FirstOrDefault();

            if (result != null)
            {
                return result;
            }

            return null;
        }

        bool IStorage.DeleteSessionUserToken(Token token)
        {
            FilterDefinition<Token> filter = Builders<Token>.Filter.Eq(x => x.Id, token.Id);

            var result = _tokens.DeleteOne(filter);

            if (result != null && result.DeletedCount == 1)
            {
                return true;
            }

            return false;
        }

        Account IStorage.GetAccount(Account account)
        {
            FilterDefinition<Account> filter = Builders<Account>.Filter.Eq(x => x.Username, account.Username);
            return _accounts.Find(filter).FirstOrDefault();
        }

        bool IStorage.CreateFacts(List<Fact> facts)
        {
            try
            {
                _facts.InsertMany(facts);
            }
            catch
            {
                throw;
            }

            return true;
        }

        bool IStorage.InvalidateFact()
        {
            //Remove current fact from use
            FilterDefinition<Fact> filter = Builders<Fact>.Filter.Eq(x => x.IsActive, true);
            var currentFact = _facts.Find(filter).FirstOrDefault();

            if (currentFact == null)
            {
                throw new AuthorisationException("There are no active facts. Please check!");
            }

            currentFact.IsActive = false;
            currentFact.HasBeenIssued = true;
            var result = _facts.ReplaceOneAsync(fac => fac.Identifier == currentFact.Identifier, currentFact, new ReplaceOptions { IsUpsert = true });

            //Assign a new fact from the list
            FilterDefinition<Fact> newFactfilter = Builders<Fact>.Filter.Eq(x => x.IsActive, false) &
                Builders<Fact>.Filter.Eq(x => x.HasBeenIssued, false);

            var newFactList = _facts.Find(filter).ToList();
            if (newFactList.Count <= 3)
            {
                Console.WriteLine("WARNING - Only a few facts remain! If all facts are exausted, no service will start!.  Think about updating the fact table");
            }

            var newFact = _facts.Find(filter).FirstOrDefault();
            if (newFact != null)
            {
                currentFact.IsActive = true;
                var newFactresult = _facts.ReplaceOneAsync(fac => fac.Identifier == currentFact.Identifier, currentFact, new ReplaceOptions { IsUpsert = true });
            }
            else
            {
                throw new AuthorisationException("All facts have been used. None remain, please update the fact table");
            }
            return true;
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

        bool IStorage.SaveSessionUserToken(Token token)
        {
            try
            {
                var result = _tokens.InsertOneAsync(token);
            }
            catch
            {
                throw;
            }
            

            return true;
        }
    }
}

