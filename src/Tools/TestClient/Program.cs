using System.Net;
using System.Net.Sockets;
using System.Linq;

using Wckdrzr.DataSynx.Protocol.V1;
using Wckdrzr.DataSynx.Protocol.V1.Commands;
using System.Reflection;
using Wckdrzr.DataSynx.Common.Extensions;
using TestClient;

internal class Program
{

    private static void Main(string[] args)
    {

        Client c = new();
        c.Login("jon","farina");

    }
    
}