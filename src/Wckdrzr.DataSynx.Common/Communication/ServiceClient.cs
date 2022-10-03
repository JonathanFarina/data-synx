using System.Net;
using System.Net.Sockets;
using Wckdrzr.DataSynx.Common.Extensions;
using Wckdrzr.DataSynx.Protocol.V1.Commands.Server;

namespace Wckdrzr.DataSynx.Common.Communication
{
    public class ServiceClient
    {
        private byte[] bytes = new byte[1024];
        private int sequenceNumber = 0;

        private Socket socket;

        public bool Connect(ClientType server, int portnumber)
        {
            try
            {
                IPAddress ipAddress = IPAddress.Any;
                IPEndPoint localEndPoint = new IPEndPoint(ipAddress, portnumber);
                socket = new Socket(ipAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp);

                try
                {
                    // Connect to Remote EndPoint
                    socket.Connect(localEndPoint);
                    Console.WriteLine($"Connected to server {server} at {socket.RemoteEndPoint.ToString()}");

                }
                catch (ArgumentNullException ane)
                {
                    Console.WriteLine("ArgumentNullException : {0}", ane.ToString());
                }
                catch (SocketException)
                {
                    Console.WriteLine($"{server} Server is not running or accepting connections");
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

        public void SendPacket(CommandList command, byte[] bytes)
        {
            var packet = bytes.ToList<byte>();
            int payloadSize = packet.Count;

            packet.Insert(0, Convert.ToByte(command)); //which command we're sending
            packet.InsertRange(1, new byte[] { Convert.ToByte(payloadSize), 0x00, 0x00 }); //packet size & padding
            packet.Insert(4, Convert.ToByte(sequenceNumber));  //sequence number

            socket.Send(packet.ToArray());
            sequenceNumber++;
        }

        public KeyValuePair<CommandList, byte[]> GetPacket()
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

        public void Disconnect()
        {
            SendPacket(CommandList.Quit, new byte[0]);

            // Release the socket.
            socket.Shutdown(SocketShutdown.Both);
            socket.Close();
        }
    }
}
