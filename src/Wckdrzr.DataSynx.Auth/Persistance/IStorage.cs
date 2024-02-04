using System;
using Wckdrzr.DataSynx.Common.Models;
using Wckdrzr.DataSynx.Common.Models.Account;
using Wckdrzr.DataSynx.Common.Models.Journal;
using Wckdrzr.DataSynx.Common.Objects;
using Wckdrzr.DataSynx.Protocol.V1.Commands.Client;

namespace Wckdrzr.DataSynx.Auth.Persistance
{
	public interface IStorage
	{
        internal bool CreateFacts(List<Fact> facts);
		internal bool InvalidateFact();
		public string GetFact();

		internal Account GetAccount(Account account);
		internal bool SaveAccount(Account account);

		internal bool SaveSessionUserToken(Token token);
        internal bool DeleteSessionUserToken(Token token);

        internal Account? GetUser(string username);
		internal Token? GetUserToken(Token token);
		
	}
}

