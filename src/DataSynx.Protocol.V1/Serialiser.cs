using System.Text.Json;

namespace DataSynx.Protocol.V1
{
	public static class Serialiser
	{
		public static byte[] Serialise<T>(T obj)
		{
			return JsonSerializer.SerializeToUtf8Bytes(obj);
		}

        public static T Deserialise<T>(byte[] bytes)
		{
			return JsonSerializer.Deserialize<T>(bytes);
		}

    }
}

