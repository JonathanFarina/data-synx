using Wckdrzr.DataSynx.Common.Communication;
using Wckdrzr.DataSynx.Common.Extensions;
using Wckdrzr.DataSynx.Common.Models.Journal;
using Wckdrzr.DataSynx.Protocol.V1;
using Wckdrzr.DataSynx.Protocol.V1.Commands;
using Wckdrzr.DataSynx.Protocol.V1.Commands.Client;
using Wckdrzr.DataSynx.Protocol.V1.Commands.Server;

namespace Wckdrzr.DataSynx.Auth
{
    public class AuthConnectionHandler : ConnectionHandler
	{
		public AuthConnectionHandler()
		{
		}


        public override bool ConnectionPhase()
        {

            var message = ReceiveMessage<Connect>();
            // Send Connection Packet
            var connect = new Handshake { ServerType = ClientType.Auth, ServerVersion = 1.0, Timestamp =  Time.Epoc()};
            SendMessage(CommandList.Connect,connect);

            bool authenticated = false;

            if (message.Value.ClientType == ClientType.UserClient)
            {
                var auth = ReceiveMessage<LoginRequest>();
                
                return true;
            }
            else
            {
                var auth = ReceiveMessage<Authentication>();
                if (auth.Value.AuthenticationToken == SecurityKeys.GetKey())
                authenticated = true;
            }

            
            if (authenticated)
            {
                SendMessage(CommandList.Authenticate, new Command { Value = CommandList.OK});
            }
            else
            {
                SendMessage(CommandList.Authenticate, new Command { Value = CommandList.ERROR });
            }

            return authenticated;
        }

        public override void CommandPhase()
        {
            bool CommandsComplete = false;

            while (!CommandsComplete)
            {
                var result = ReceiveMessage();

                switch (result.Key)
                {
                    case CommandList.Authenticate:
                        {
                            Console.WriteLine($"Received a Authentication message from a client");
                            var authCommandRequest = Serialiser.Deserialise<Command>(result.Value);
                            authCommandRequest.Value = CommandList.
                            Console.WriteLine($"List message sent back to client");

                            SendPacket(CommandList.List, Serialiser.Serialise<Journal>(journal));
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

        private bool AuthenticateClient(ClientType server)
        {

            if (server == ClientType.UserClient)
            {
                //check with account service to make sure account is valid
                //and that the credentials are correct
                return true;
            }
            else
            {
                if (authValue.AuthenticationToken == SecurityKeys.GetKey())
                    return true;
            }

            return false;
        }
    }
}

