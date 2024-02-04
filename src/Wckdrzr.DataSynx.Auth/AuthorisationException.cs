
using System.Runtime.Serialization;

namespace Wckdrzr.DataSynx.Auth
{
	public class AuthorisationException : Exception
	{
		public AuthorisationException()
		{
		}

        public AuthorisationException(string? message) : base(message)
        {
        }

        public AuthorisationException(string? message, Exception? innerException) : base(message, innerException)
        {
        }

        protected AuthorisationException(SerializationInfo info, StreamingContext context) : base(info, context)
        {
        }
    }
}

