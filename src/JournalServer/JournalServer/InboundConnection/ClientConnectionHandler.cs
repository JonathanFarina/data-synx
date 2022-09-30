using System;
using System.Net.Sockets;
using Wckdrzr.DataSynx.Common.Helper;
using Wckdrzr.DataSynx.Common.Objects;
using Wckdrzr.DataSynxJournalServer.InboundConnection;

namespace Wckdrzr.DataSynx.JournalServer.InboundConnection
{
	public class ClientConnectionHandler: ConnectionHandler
	{
        private int NextPacketNumber;

        public ClientConnectionHandler() : base() 
		{
		}

        public override void Init(Socket sock)
        {
            BaseInit(sock);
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

            NextPacketNumber++; // TODO: might return multiple packets from the buffer?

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
            NextPacketNumber++; // TODO: assumes we're writing a single packet to the socket.
        }

        public override void CommandPhase()
        {
            throw new NotImplementedException();
        }

        public override bool ConnectionPhase()
        {
            
        }


    }
}

