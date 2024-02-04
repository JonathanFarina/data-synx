using System;
using Microsoft.Extensions.Caching.Memory;
using Wckdrzr.DataSynx.Auth.Persistance;
using Wckdrzr.DataSynx.Auth.Persistance.Mongo;
using Wckdrzr.DataSynx.Common.Cryptography;
using Wckdrzr.DataSynx.Common.Extensions;
using Wckdrzr.DataSynx.Common.Models;
using Wckdrzr.DataSynx.Common.Objects;
using Wckdrzr.DataSynx.Protocol.V1.Commands.Client;
using Wckdrzr.DataSynx.Protocol.V1.Commands.Server;

namespace Wckdrzr.DataSynx.Auth
{
	public class AuthService : DataSynxService
    {
		private IStorage storage;
        private static MemoryCache? TokenCache;
        private readonly MemoryCacheEntryOptions CachePolicy = new MemoryCacheEntryOptions() { SlidingExpiration = TimeSpan.FromMinutes(10) };

        public AuthService()
		{
			storage = new MongoStorage();
			MemoryCacheEntryOptions coptions = new()
			{
				AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10)
			};
			TokenCache = new MemoryCache(new MemoryCacheOptions ());
            
            
        }

		/// <summary>
		/// Authenticates a client directly using user credentials
		/// </summary>
		/// <param name="loginRequest"></param>
		/// <returns></returns>
		public bool AuthenticateUser(LoginRequest loginRequest)
		{
			//string seed = SecurityKeys.GetKey();
			string seed = storage.GetFact();
            string salt = Crypto.EncryptText(loginRequest.Username, seed);
			
			loginRequest.Password = Crypto.DecryptText(loginRequest.Password, salt);

            var account =  storage.GetUser(loginRequest.Username);
			
		}

		/// <summary>
		/// Authenticates a data synx server
		/// </summary>
		/// <param name="auth"></param>
		/// <returns></returns>
		public bool AuthenticateServer (AuthenticationRequest auth)
		{
			//If we have been given a fact
			if (!auth.Fact.IsNullOrEmpty())
			{
				storage.
			}
			else
			{
				//check if we have a token
				return storage.AuthenticateUserToken(auth.DeviceGUID, auth.AuthenticationToken);
			}
        }

		/// <summary>
		/// Authenticates a client token passed by a service by client
		/// </summary>
		/// <param name="auth"></param>
		/// <returns></returns>
        public bool AuthenticateClient(AuthenticationRequest auth)
        {
            return true;
        }

		public string GenerateRandomSalt()
		{
			return Crypto.GetSalt();
		}

		public string GetFact()
		{
			return storage.GetFact();
		}

		public bool InvalidateFact()
		{
			return storage.InvalidateFact();
		}

		internal bool GenerateFacts(int numberOfFacts)
		{
			List<Fact> factTable = new();

			for (int i = 0; i< numberOfFacts; i++)
			{
				factTable.Add(new Fact { Identifier = Crypto.EncryptText(Crypto.RandomString(256), "wckdrzr*&^%$"), HasBeenIssued = false,IsActive = false });
			}

			return storage.CreateFacts(factTable);
		}
    }
}

