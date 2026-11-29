namespace DataSynx.Secrets.Adapters.Gcp;

/// <summary>CRC32C (Castagnoli), which Cloud KMS uses to check requests and replies arrive intact.</summary>
internal static class Crc32C
{
    private static readonly uint[] Table = Build();

    public static long Of(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return ~crc;
    }

    private static uint[] Build()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0x82F63B78u ^ (c >> 1) : c >> 1;
            }

            table[i] = c;
        }

        return table;
    }
}
