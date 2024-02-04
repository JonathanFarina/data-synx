using System;
using System.Drawing;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Wckdrzr.DataSynx.Common.Extensions;
using Wckdrzr.DataSynx.Common.Helper;
using Wckdrzr.DataSynx.Common.Models.Journal;
using Wckdrzr.DataSynx.Common.Objects;
using Wckdrzr.DataSynx.JournalServer.InboundConnection;
using Wckdrzr.DataSynx.Protocol.V1;
using Wckdrzr.DataSynx.Protocol.V1.Commands;
using Wckdrzr.DataSynx.Protocol.V1.Commands.Client;

namespace Wckdrzr.DataSynx.JournalServer.InboundConnection
{
    public class ClientConnectionHandler : ConnectionHandler
    {
        private int NextPacketNumber;
        private JournalEngine _engine;
        private int sequenceNumber = 0;

        public ClientConnectionHandler() : base()
        {
            _engine = new JournalEngine();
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

        private void SendPacket(CommandList command, byte[] bytes)
        {
            var packet = bytes.ToList<byte>();
            int payloadSize = packet.Count;

            packet.Insert(0, Convert.ToByte(command)); //which command we're sending
            packet.InsertRange(1, new byte[] { Convert.ToByte(payloadSize), 0x00, 0x00 }); //packet size & padding
            packet.Insert(4, Convert.ToByte(sequenceNumber));  //sequence number
            Console.WriteLine($"Sending Packet - Sequence:{sequenceNumber}");
            WriteSocket(packet.ToArray());
            sequenceNumber++;

        }

        private KeyValuePair<CommandList, byte[]> GetPacket()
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
                byte[] data = new byte[0];
                return KeyValuePair.Create(CommandList.ERROR, data);
            }

        }

        public override bool ConnectionPhase()
        {
            bool authorised = false;
            bool ConnectionComplete = false;

            while (!ConnectionComplete)
            {
                var result = GetPacket();

                switch (result.Key)
                {
                    case CommandList.Connect:
                        {
                            //we should get a Connect packet from the client
                            var clientDetails = Serialiser.Deserialise<Connect>(result.Value);

                            //send inital handshake to client
                            var handshake = Serialiser.Serialise<Handshake>(new Handshake { ServerVersion = JournalEngine.SERVER_VERSION, Timestamp = DateTimeOffset.Now.ToUnixTimeSeconds() });
                            SendPacket(CommandList.Connect, handshake);
                            break;
                        }
                    case CommandList.Login:
                        {
                            //we should get a Connect packet from the client
                            var loginRequest = Serialiser.Deserialise<LoginRequest>(result.Value);

                            //validate username & password
                            authorised = _engine.Authorise(loginRequest.Username, loginRequest.Password);

                            if (authorised)
                            {
                                SendPacket(CommandList.OK, Serialiser.Serialise<Command>(new Command { Value = CommandList.OK }));
                            }
                            else
                            {
                                SendPacket(CommandList.ERROR, Serialiser.Serialise<Command>(new Command { Value = CommandList.ERROR, Message = "Login Failed" }));
                            }

                            ConnectionComplete = true;
                            break;
                        }
                    case CommandList.ERROR:
                        {
                            SendPacket(CommandList.ERROR, Serialiser.Serialise<Command>(new Command { Value = CommandList.ERROR, Message = "Login Failed" }));
                            break;
                        }
                }
            }

            return authorised;
        }

        public override void CommandPhase()
        {
            bool CommandsComplete = false;

            while (!CommandsComplete)
            {
                var result = GetPacket();

                switch (result.Key)
                {
                    case CommandList.List:
                        {
                            Console.WriteLine($"Received a List message from client");
                            var listRequest = Serialiser.Deserialise<List>(result.Value);
                            var journal = _engine.List(listRequest.ClientGUID, listRequest.Timestamp);
                            Console.WriteLine($"List message sent back to client");

                            SendPacket(CommandList.List, Serialiser.Serialise<Journal>(journal));
                            break;
                        }
                    case CommandList.Commit:
                        {
                            Console.WriteLine($"Received a Commit message from client");
                            var commitRequest = Serialiser.Deserialise<JournalEntry>(result.Value);
                            var commitJournalResult = _engine.CommitJournal(commitRequest);
                            Console.WriteLine($"Commit message sent to client {commitJournalResult.State}");

                            SendPacket(CommandList.Commit, Serialiser.Serialise<JournalEntry>(commitJournalResult));
                            break;
                        }
                    case CommandList.Reset:
                        {
                            break;
                        }
                    case CommandList.Quit:
                        {
                            break;
                        }
                }
            }
        }
    }
}
