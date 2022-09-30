using System;
using System.Text.Json;

namespace Wckdrzr.DataSynx.Protocol.V1
{
	public static class Serialiser
	{
		public static byte[] Serialise<T>(T obj)
		{
			return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(obj);
		}

        public static T Deserialise<T>(byte[] bytes)
		{
			return System.Text.Json.JsonSerializer.Deserialize<T>(bytes);
		}

    }
}

