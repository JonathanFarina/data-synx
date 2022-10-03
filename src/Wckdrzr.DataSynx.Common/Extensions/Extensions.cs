using System;
namespace Wckdrzr.DataSynx.Common.Extensions
{
	public static class Time
	{
        public static long Epoc()
        {
			return DateTimeOffset.Now.ToUnixTimeSeconds();
        }
	}

	public static class SecurityKeys
	{
		public static string GetKey()
		{
			return "6e914e52eb1940f7b6e431532e4ccdb495332de6c28403f0512e906b976260e5";

        }
	}
}

