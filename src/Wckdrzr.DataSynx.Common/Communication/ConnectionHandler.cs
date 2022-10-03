using System.Collections.Generic;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using Wckdrzr.DataSynx.Common.Extensions;
using Wckdrzr.DataSynx.Common.Helper;
using Wckdrzr.DataSynx.Common.Objects;
using Wckdrzr.DataSynx.Protocol.V1.Commands.Client;
using Wckdrzr.DataSynx.Protocol.V1.Commands.Server;

namespace Wckdrzr.DataSynx.Common.Communication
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
        protected int sequenceNumber = 0;

        public int ConnectionId { get; set; }
        public byte[] Buffer { get; set; }
        public IPEndPoint RemoteEndpoint { get; private set; }

        public readonly int BufferSize = 1024;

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
        //public abstract void Init(Socket sock);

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

        private int ReadSocket()
        {
            int bytesRecieved;
            if (UsingSsl)
            {
                bytesRecieved = SslStream.Read(Buffer);
            }
            else
            {
                bytesRecieved = Sock.Receive(Buffer);
            }

            return bytesRecieved;
        }

        private void WriteSocket(byte[] payload)
        {
            Logging.Log($"Socket send: {this.RemoteEndpoint.Address}:{this.RemoteEndpoint.Port}", LogLevel.Verbose);
            if (UsingSsl)
            {
                SslStream.Write(payload);
            }
            else
            {
                Sock.Send(payload);
            }
        }

        private KeyValuePair<CommandList, byte[]> ReadMessage ()
        {
            int bytesRecieved = ReadSocket();

            if (bytesRecieved > 0)
            {
                List<byte> packet = Buffer.ToList<byte>();
                CommandList command = (CommandList)Convert.ToInt16(packet[0]);

                if (!Enum.IsDefined(typeof(CommandList), command))
                {
                    var message = $"Command byte hasn't been recieved correctly!";
                    Console.WriteLine(message);
                    throw new Exception(message);
                }

                int incomingPacketSize = Convert.ToInt16(packet[1]);
                int recievedSequenceNumber = Convert.ToInt16(packet[4]);

                packet.RemoveRange(0, 5); //remove headers so we're left with just the bytes that make up the class
                packet.Resize(incomingPacketSize);

                if (incomingPacketSize != packet.Count)
                {
                    var message = $"Packet isn't the right length. Packet length expected {bytesRecieved} and actual size is {incomingPacketSize}";
                    Console.WriteLine(message);
                    throw new Exception(message);
                }

                if (recievedSequenceNumber != sequenceNumber)
                {
                    var message = $"Packet not in the correct sequence. Packet Number {recievedSequenceNumber} recieved, expected {sequenceNumber}";
                    Console.WriteLine(message);
                    throw new Exception(message);
                }
                sequenceNumber++;
                return KeyValuePair.Create(command, packet.ToArray());
            }
            else
            {                
                return KeyValuePair.Create(CommandList.ERROR, new byte[0]); ;
            }
        }

        public KeyValuePair<CommandList, T> ReceiveMessage<T>()
        {
            var result = ReadMessage();

            if (result.Key != CommandList.ERROR)
            {
                return KeyValuePair.Create(result.Key, System.Text.Json.JsonSerializer.Deserialize<T>(result.Value));
            }
            else
            {
                byte[] data = new byte[0];
                return KeyValuePair.Create(CommandList.ERROR, System.Text.Json.JsonSerializer.Deserialize<T>(data));
            }

        }

        public KeyValuePair<CommandList, byte[]> ReceiveMessage()
        {
            var result = ReadMessage();

            if (result.Key != CommandList.ERROR)
            {
                return result;
            }
            else
            {
                byte[] data = new byte[0];
                return KeyValuePair.Create(CommandList.ERROR, data);
            }

        }

        public void SendMessage<T>(CommandList command, T message)
        {
            var payload = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(message);

            var packet = payload.ToList<byte>();
            int payloadSize = packet.Count;

            packet.Insert(0, Convert.ToByte(command)); //which command we're sending
            packet.InsertRange(1, new byte[] { Convert.ToByte(payloadSize), 0x00, 0x00 }); //packet size & padding
            packet.Insert(4, Convert.ToByte(sequenceNumber));  //sequence number

            WriteSocket(packet.ToArray());
            sequenceNumber++;
        }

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
