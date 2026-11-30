using Npgsql;

namespace DataSynx.Data.Tests;

/// <summary>Connection defaults (F-9.1): no Kerberos probe unless the connection string asks for one.</summary>
public sealed class ConnectionDefaultsTests
{
    [Fact]
    public void Gss_encryption_is_off_unless_the_connection_string_sets_it()
    {
        var plain = new NpgsqlConnectionStringBuilder(DatabaseServiceCollectionExtensions.WithGssDefault("Host=db;Database=datasynx;Username=u;Password=p;SSL Mode=Require"));
        Assert.Equal(GssEncryptionMode.Disable, plain.GssEncryptionMode);
        Assert.Equal(SslMode.Require, plain.SslMode); // TLS untouched
        Assert.Equal(("db", "datasynx", "u", "p"), (plain.Host, plain.Database, plain.Username, plain.Password));

        foreach (var cs in new[] { "Host=db;GSS Encryption Mode=Require", "Host=db;GssEncryptionMode=Prefer", "Host=db;gssencmode=Require" })
        {
            Assert.Equal(cs, DatabaseServiceCollectionExtensions.WithGssDefault(cs)); // a Kerberos setup's own choice stands
        }
    }
}
