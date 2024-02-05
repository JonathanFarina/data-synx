using System;
using Microsoft.Extensions.Caching.Memory;
using Wckdrzr.DataSynx.Auth;
using Wckdrzr.DataSynx.Common.Communication;
using Wckdrzr.DataSynx.Protocol.V1.Commands;
using Wckdrzr.DataSynx.Protocol.V1.Commands.Server;

internal class Program
{
    private static void Main(string[] args)
    {
  
        ServiceListenerAsync.StartListening<AuthConnectionHandler>(ClientType.Auth, 43211);
    }
}