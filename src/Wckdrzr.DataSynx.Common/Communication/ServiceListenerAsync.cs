using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Wckdrzr.DataSynx.Protocol.V1.Commands;
using Wckdrzr.DataSynx.Protocol.V1.Commands.Server;

namespace Wckdrzr.DataSynx.Common.Communication
{
    public class ServiceListenerAsync
    {
        private static int _portNumber = 00000;
        public static ManualResetEvent allDone = new ManualResetEvent(false);
        
        public ServiceListenerAsync() { }

        public static void StartListening<Connection>(ClientType server, int portNumber) where Connection : ConnectionHandler, new()
        {
            _portNumber = portNumber;
            IPAddress ipAddress = IPAddress.Any;
            IPEndPoint localEndPoint = new IPEndPoint(ipAddress, portNumber);

            Socket listener = new Socket(ipAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                listener.Bind(localEndPoint);
                listener.Listen(100);
                while (true)
                {
                    allDone.Reset();

                    Console.WriteLine($"Data Synx {server} Server: Waiting for connection on port {portNumber}...");
                    listener.BeginAccept(new AsyncCallback(AcceptCallback<Connection>), listener);

                    allDone.WaitOne();
                }
            }
            catch (Exception e)
            {
                Console.WriteLine(e.ToString());
            }
        }

        /// <summary>
        /// Accept the incoming TCP connection
        /// </summary>
        /// <param name="ar"></param>
        public static void AcceptCallback<Connection>(IAsyncResult ar) where Connection : ConnectionHandler, new()
        {
            allDone.Set();

            Socket listener = (Socket)ar.AsyncState;
            Socket handler = listener.EndAccept(ar);
            
            Connection connHandler = new();
            //connHandler.Init(handler);

            connHandler.KeepAlive = true;
            bool connSuccess = false;
            try
            {
                connSuccess = connHandler.ConnectionPhase();
            }
            catch (Exception e)
            {
                Console.WriteLine(e.ToString());
            }
            if (!connSuccess)
            {
                Console.WriteLine("Client Connection failed");
                return;
            }
            connHandler.CommandPhase();
            Console.WriteLine("Command Phase finished; shutting down sockets.");
            connHandler.Sock.Shutdown(SocketShutdown.Both);
            connHandler.Sock.Close();
        }

    }
}
