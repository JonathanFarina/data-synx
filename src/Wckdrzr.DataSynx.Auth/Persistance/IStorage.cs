using System;
using Wckdrzr.DataSynx.Common.Models.Account;
using Wckdrzr.DataSynx.Common.Models.Journal;
using Wckdrzr.DataSynx.Protocol.V1.Commands.Client;

namespace Wckdrzr.DataSynx.Auth.Persistance
{
	public interface IStorage
	{
		internal Account GetAccount(Account account);
		internal bool SaveAccount(Account account);
		internal bool AuthenticateUser(LoginRequest login);
		
	}
}

