using System.Net;
using System.Net.Sockets;
using Wckdrzr.DataSynx.Common.Extensions;
using Wckdrzr.DataSynx.Common.Models.Account;
using Wckdrzr.DataSynx.Common.Models.Journal;
using Wckdrzr.DataSynx.Protocol.V1;
using Wckdrzr.DataSynx.Protocol.V1.Commands;
using Wckdrzr.DataSynx.Protocol.V1.Commands.Client;

namespace TestClient
{
    public class Client
	{
        private byte[] bytes = new byte[500];
        private const int portNumber = 43210;
        private int sequenceNumber = 0;

        private Socket socket;

        public bool Login(string username, string password)
        {
            try
            {
                IPAddress ipAddress = IPAddress.Any;
                IPEndPoint localEndPoint = new IPEndPoint(ipAddress, portNumber);
                socket = new Socket(ipAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp);

                try
                {
                    // Connect to Remote EndPoint
                    socket.Connect(localEndPoint);

                    Console.WriteLine("Client connected to {0}", socket.RemoteEndPoint.ToString());

                    // Send Connection Packet
                    var connect = Serialiser.Serialise(new Connect { DeviceGUID = "abc-def-hij", ProtocolVersion = 1.0 });
                    SendPacket(CommandList.Connect,connect);

                    //Wait for Handshake
                    var result = GetPacket();
                    var ServerDetails = Serialiser.Deserialise<Handshake>(result.Value);

                    //send Login Packet
                    var login = Serialiser.Serialise(new LoginRequest { Username = username, Password = password.SHA256Hash() });
                    SendPacket(CommandList.Login,login);

                    //wait for response from server
                    result = GetPacket();
                    var commandMsg = Serialiser.Deserialise<Command>(result.Value);

                    if (commandMsg.Value == CommandList.OK)
                    {
                        return true;
                    }
                    else
                    {
                        // Release the socket.
                        socket.Shutdown(SocketShutdown.Both);
                        socket.Close();
                        return false;
                    }
                }
                catch (ArgumentNullException ane)
                {
                    Console.WriteLine("ArgumentNullException : {0}", ane.ToString());
                }
                catch (SocketException)
                {
                    Console.WriteLine("Journal Server is not running");
                    Environment.Exit(1);
                }
                catch (Exception e)
                {
                    Console.WriteLine("Unexpected exception : {0}", e.ToString());
                }
            }
            catch (Exception e)
            {
                Console.WriteLine(e.ToString());
            }
            return false;
        }

        private void SendPacket(CommandList command, byte[] bytes)
        {
            var packet = bytes.ToList<byte>();
            int payloadSize = packet.Count;

            packet.Insert(0, Convert.ToByte(command)); //which command we're sending
            packet.InsertRange(1, new byte[] { Convert.ToByte(payloadSize), 0x00, 0x00 }); //packet size & padding
            packet.Insert(4, Convert.ToByte(sequenceNumber));  //sequence number
            
            socket.Send(packet.ToArray());
            sequenceNumber++;
        }

        private KeyValuePair<CommandList, byte[]> GetPacket()
        {
            int bytesRecieved = socket.Receive(bytes);

            if (bytesRecieved > 0)
            {
                List<byte> packet = bytes.ToList<byte>();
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

        public Journal List()
        {
            //send command to tell server we're asking for a list
            var listRequest = Serialiser.Serialise(new List {Timestamp = DateTimeOffset.Now.ToUnixTimeSeconds() });
            SendPacket(CommandList.List,listRequest);

            var result = GetPacket();
            return Serialiser.Deserialise<Journal>(result.Value);
        }

        public JournalEntry Commit(JournalEntry journalEntry)
        {
            var data = Serialiser.Serialise(journalEntry);
            SendPacket(CommandList.Commit,data);

            var result = GetPacket();
            return Serialiser.Deserialise<JournalEntry>(result.Value);
        }
    }
}

