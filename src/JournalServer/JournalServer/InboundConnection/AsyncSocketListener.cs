using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace Wckdrzr.DataSynxJournalServer.InboundConnection
{
    public class AsynchronousSocketListener
    {
        private const int portNumber = 5555;
        public static ManualResetEvent allDone = new ManualResetEvent(false);
        
        public AsynchronousSocketListener() { }

        public static void StartListening<Connection>() where Connection : ConnectionHandler, new()
        {
            //TODO: Add a catalogue check to make sure we have something to work against in the DW catalogue othetwise DNA should shut down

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

                    Console.WriteLine($"Data Synx Journal Server: Waiting for client connection on port {portNumber}...");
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
            connHandler.Init(handler);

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
