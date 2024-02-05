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
        AuthService _service;
        private string _sessionSalt="";

        public AuthConnectionHandler()
		{
            _service = new AuthService();
            _sessionSalt = _service.GenerateRandomSalt();
        }

        public override bool ConnectionPhase()
        {
            
            var message = ReceiveMessage<Connect>();
            var connect = new Handshake { ServerType = ClientType.Auth, ServerVersion = 1.0,  ServerSalt = _sessionSalt, Timestamp =  Time.Epoc()};
            SendMessage(CommandList.Connect,connect);

            bool authenticated = false;

            if (message.Value.ClientType == ClientType.UserClient)
            {
                var loginRequest = ReceiveMessage<LoginRequest>();
                authenticated = _service.AuthenticateUser(loginRequest.Value);
            }
            else
            {
                var auth = ReceiveMessage<AuthenticationRequest>();
                authenticated = _service.AuthenticateServer(auth.Value);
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
                var messageType = result.Key;

                switch (messageType)
                {
                    case CommandList.Authenticate:
                        {
                            Console.WriteLine($"Received a Authentication request from a client");
                            var authCommandRequest = Serialiser.Deserialise<Command>(result.Value);
                            
                            Console.WriteLine($"List message sent back to client");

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

