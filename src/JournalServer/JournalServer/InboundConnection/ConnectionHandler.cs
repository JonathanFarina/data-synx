using System;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading;
using Wckdrzr.DataSynx.Common.Helper;
using Wckdrzr.DataSynx.Common.Objects;
using Wckdrzr.DataSynxJournalServer.InboundConnection;

namespace Wckdrzr.DataSynxJournalServer.InboundConnection
{
    public delegate void StateChangedDelegate(ConnectionState state, int connectionId);

    /// <summary>
    /// Base class that provides the common interface for connection handlers
    /// </summary>
    public abstract class ConnectionHandler
    {
        /// <summary>
        /// Instance Configuration
        /// </summary>
        /// <value></value>
        public Socket Sock { get; set; }
        protected SslStream SslStream { get; set; }
        protected bool UsingSsl = false;

        public int ConnectionId { get; set; }
        public byte[] Buffer { get; set; }
        public IPEndPoint RemoteEndpoint { get; private set; }

        public readonly int BufferSize = 16384;

        /// <summary>
        /// Handler that provides events for state changes to the connection
        /// </summary>
        /// <value></value>
        public StateChangedDelegate ConnectionStateChanged { get; set; }

        public ConnectionHandler() { }

        public void BaseInit(Socket sock)
        {
            Sock = sock;
            ConnectionId = Thread.CurrentThread.ManagedThreadId;
            Buffer = new Byte[BufferSize];
            RemoteEndpoint = sock.RemoteEndPoint as IPEndPoint;
        }

        public void Open(Socket sock)
        {
            Sock = sock;
            ConnectionId = Thread.CurrentThread.ManagedThreadId;
            Buffer = new Byte[BufferSize];
        }

        /// <summary>
        /// Used to keep checking for incoming packets
        /// </summary>
        /// <value></value>
        public bool KeepAlive { get; set; }

        /// <summary>
        /// Incoming User Id
        /// </summary>
        /// <value></value>
        public string UserId { get; set; }

        /// <summary>
        /// Target Schema
        /// </summary>
        /// <value></value>
        public string Schema { get; set; }

        /// <summary>
        /// Returns true if the client is still connected
        /// </summary>
        /// <value></value>
        public bool IsConnected
        {
            get
            {
                return (Sock != null && Sock.Connected);
            }
        }

        /// <summary>
        /// Initalise Method
        /// </summary>
        public abstract void Init(Socket sock);

        /// <summary>
        /// Core method that performs the recieve/send actions for the desired protocol
        /// </summary>
        public void Communicate()
        {
            try
            {
                if (ConnectionStateChanged != null)
                    ConnectionStateChanged(ConnectionState.Opening, ConnectionId);

                // Perform initial handshake
                Logging.Log($"Starting Client Connection Phase", LogLevel.Debug);
                var connSuccess = ConnectionPhase();

                if (!connSuccess && ConnectionStateChanged != null)
                {
                    ConnectionStateChanged(ConnectionState.Closed, ConnectionId);
                    return;
                }

                if (ConnectionStateChanged != null)
                    ConnectionStateChanged(ConnectionState.Open, ConnectionId);

                // Proceed to command phase
                Logging.Log($"Entering Command Phase", LogLevel.Debug);
                KeepAlive = true;
                CommandPhase();
                Logging.Log("Connection Closed", LogLevel.Debug);

                if (ConnectionStateChanged != null)
                {
                    ConnectionStateChanged(ConnectionState.Closed, ConnectionId);
                }
            }
            catch (Exception e)
            {
                KeepAlive = false;
                if (ConnectionStateChanged != null)
                {
                    ConnectionStateChanged(ConnectionState.Faulted, ConnectionId);
                    Sock.Disconnect(true);
                }
                Logging.Log($"Error: {e.Message}", LogLevel.Error);

                return;
            }
        }

        /// <summary>
        /// Performs the connection phase of the MySQL protocol
        /// </summary>
        /// <returns></returns>
        public abstract bool ConnectionPhase();

        /// <summary>
        /// Performs the command phase of the MySQL protocol
        /// </summary>
        public abstract void CommandPhase();


        /// <summary>
        /// Clears any data buffers being used to receive incoming data packets
        /// </summary>
        public void ResetBuffer()
        {
            Array.Clear(Buffer, 0, Buffer.Length);
        }
       
        /// <summary>
        /// Executes query on a DNA outbound client for a pre-parsed query
        /// </summary>
        //protected DNAResult ExecuteOutbound(ParseQueryResponse parseQueryResponse, ComplyQueryResponse complyQueryResponse)
        //{
        //    if (factory == null)
        //    {
        //        factory = new OutboundFactory();
        //        factory.CurrentUser = UserId;
        //    }

        //    factory.Assign(parseQueryResponse.Tables.ToList());
        //    return factory.ExecutePreAssignedQuery(parseQueryResponse, complyQueryResponse);
        //}

        /// <summary>
        /// Closes any connections which no longer have an active client
        /// </summary>
        protected void CleanupStaleConnections(object state)
        {
            Logging.Log($"Cleanup Stale Connections", LogLevel.Debug);
            while (true)
            {
                bool sockPoll = Sock.Poll(1000, SelectMode.SelectRead);
                bool sockAval = (Sock.Available == 0);
                if (sockPoll && sockAval)
                    CloseConnection();

                Thread.Sleep(1000);
            }
        }

        /// <summary>
        /// Clean up and remove any held resources
        /// </summary>
        public void CloseConnection()
        {
            Logging.Log($"Closing Socket", LogLevel.Debug);
            try
            {
                KeepAlive = false;
                Sock.Shutdown(SocketShutdown.Both);
            }
            catch
            { }
        }
    }

}
