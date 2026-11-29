using System.Text;
using System.Text.Json;
using DataSynx.Core.Crypto;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DataSynx.Secrets.Tests;

public sealed class ServerSecretsTests
{
    private const string Purpose = "store-credentials:aws-euw2-primary";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Key() => Convert.ToBase64String(SecureRandom.GetBytes(32));

    private static string Ring(string active, params (string Id, string Key)[] keys) =>
        JsonSerializer.Serialize(new { active, keys = keys.ToDictionary(k => k.Id, k => k.Key) });

    // ---- Envelope ----

    [Fact]
    public async Task Round_trips_bytes_and_strings()
    {
        using var p = LocalKeyringProvider.FromJson(LocalKeyringProvider.NewKeyringJson("k1"));
        var protector = new ServerSecretProtector(p);
        var env = await protector.ProtectAsync(Purpose, "AKIA…/secret+value=", Ct);
        Assert.Equal("AKIA…/secret+value=", await protector.UnprotectStringAsync(Purpose, env, Ct));

        var bytes = SecureRandom.GetBytes(64 * 1024);
        using var opened = await protector.UnprotectAsync(SecretPurposes.AuthPepper, await protector.ProtectAsync(SecretPurposes.AuthPepper, bytes, Ct), Ct);
        Assert.Equal(bytes, opened.Span.ToArray());
        Assert.True(protector.IsCurrent(env));
        Assert.Equal("k1", ServerSecretProtector.KeyIdOf(env));
    }

    [Fact]
    public async Task Same_secret_encrypts_differently_each_time_and_never_appears_in_the_envelope()
    {
        using var p = LocalKeyringProvider.FromJson(LocalKeyringProvider.NewKeyringJson("k1"));
        var protector = new ServerSecretProtector(p);
        var a = await protector.ProtectAsync(Purpose, "the-secret-value", Ct);
        var b = await protector.ProtectAsync(Purpose, "the-secret-value", Ct);
        Assert.NotEqual(a, b);
        Assert.DoesNotContain("the-secret-value", Encoding.UTF8.GetString(a), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_byte_is_authenticated()
    {
        using var p = LocalKeyringProvider.FromJson(LocalKeyringProvider.NewKeyringJson("k1"));
        var protector = new ServerSecretProtector(p);
        var env = await protector.ProtectAsync(Purpose, "value", Ct);
        for (var i = 0; i < env.Length; i++)
        {
            var t = (byte[])env.Clone();
            t[i] ^= 0x01;
            await Assert.ThrowsAnyAsync<Exception>(async () => (await protector.UnprotectAsync(Purpose, t, Ct)).Dispose());
        }

        await Assert.ThrowsAsync<ServerSecretException>(async () => (await protector.UnprotectAsync(Purpose, env.AsMemory(0, env.Length - 1), Ct)).Dispose());
        await Assert.ThrowsAsync<ServerSecretException>(async () => (await protector.UnprotectAsync(Purpose, env.AsMemory(0, 8), Ct)).Dispose());
        await Assert.ThrowsAsync<ServerSecretException>(async () => (await protector.UnprotectAsync(Purpose, Array.Empty<byte>(), Ct)).Dispose());
    }

    [Fact]
    public async Task Envelopes_are_bound_to_their_purpose()
    {
        using var p = LocalKeyringProvider.FromJson(LocalKeyringProvider.NewKeyringJson("k1"));
        var protector = new ServerSecretProtector(p);
        var a = await protector.ProtectAsync("store-credentials:a", "secret-a", Ct);
        var b = await protector.ProtectAsync("store-credentials:b", "secret-b", Ct);

        // Moved to another row/purpose as a whole.
        await Assert.ThrowsAsync<ServerSecretException>(async () => await protector.UnprotectStringAsync("store-credentials:b", a, Ct));

        // Spliced: A's wrapped data key with B's payload (and vice versa). Both the data-key wrap and the payload AAD bind the purpose.
        var headerLen = HeaderLength(a);
        var spliced = a[..headerLen].Concat(b[HeaderLength(b)..]).ToArray();
        await Assert.ThrowsAsync<ServerSecretException>(async () => await protector.UnprotectStringAsync("store-credentials:a", spliced, Ct));
        await Assert.ThrowsAsync<ServerSecretException>(async () => await protector.UnprotectStringAsync("store-credentials:b", spliced, Ct));
    }

    [Fact]
    public async Task Envelopes_from_another_keyring_or_provider_are_refused()
    {
        using var mine = LocalKeyringProvider.FromJson(Ring("k1", ("k1", Key())));
        using var theirs = LocalKeyringProvider.FromJson(Ring("k1", ("k1", Key()))); // same ID, different key
        var env = await new ServerSecretProtector(theirs).ProtectAsync(Purpose, "x", Ct);
        await Assert.ThrowsAsync<ServerSecretException>(async () => await new ServerSecretProtector(mine).UnprotectStringAsync(Purpose, env, Ct));

        var other = new ServerSecretProtector(new RenamedProvider(mine));
        var fromOther = await other.ProtectAsync(Purpose, "x", Ct);
        var e = await Assert.ThrowsAsync<ServerSecretException>(async () => await new ServerSecretProtector(mine).UnprotectStringAsync(Purpose, fromOther, Ct));
        Assert.Contains("vault-transit", e.Message, StringComparison.Ordinal);
    }

    // ---- Rotation ----

    [Fact]
    public async Task Rotation_add_activate_rewrap_then_retire()
    {
        var k1 = Key();
        var k2 = Key();
        using var before = LocalKeyringProvider.FromJson(Ring("k1", ("k1", k1)));
        var old = await new ServerSecretProtector(before).ProtectAsync(Purpose, "rotate-me", Ct);

        // 1. Add k2 and make it active: old envelopes still open; new ones use k2.
        using var during = LocalKeyringProvider.FromJson(Ring("k2", ("k1", k1), ("k2", k2)));
        var protector = new ServerSecretProtector(during);
        Assert.Equal("rotate-me", await protector.UnprotectStringAsync(Purpose, old, Ct));
        Assert.False(protector.IsCurrent(old));
        Assert.Equal("k2", ServerSecretProtector.KeyIdOf(await protector.ProtectAsync(Purpose, "new", Ct)));

        // 2. Re-wrap: only the data key changes; the sealed payload is byte-identical (never decrypted).
        var rewrapped = await protector.RewrapAsync(Purpose, old, Ct);
        Assert.True(protector.IsCurrent(rewrapped));
        Assert.Equal(old[HeaderLength(old)..], rewrapped[HeaderLength(rewrapped)..]);
        Assert.NotEqual(old[..HeaderLength(old)], rewrapped[..HeaderLength(rewrapped)]);
        Assert.Equal("rotate-me", await protector.UnprotectStringAsync(Purpose, rewrapped, Ct));

        // 3. Retire k1: re-wrapped secrets open; any missed one fails with a clear message.
        using var after = LocalKeyringProvider.FromJson(Ring("k2", ("k2", k2)));
        var retired = new ServerSecretProtector(after);
        Assert.Equal("rotate-me", await retired.UnprotectStringAsync(Purpose, rewrapped, Ct));
        var e = await Assert.ThrowsAsync<ServerSecretException>(async () => await retired.UnprotectStringAsync(Purpose, old, Ct));
        Assert.Contains("'k1' is not in the keyring", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rewrap_keeps_the_purpose_binding()
    {
        using var p = LocalKeyringProvider.FromJson(LocalKeyringProvider.NewKeyringJson("k1"));
        var protector = new ServerSecretProtector(p);
        var env = await protector.ProtectAsync("store-credentials:a", "x", Ct);
        await Assert.ThrowsAsync<ServerSecretException>(async () => await protector.RewrapAsync("store-credentials:b", env, Ct));
    }

    // ---- Keyring validation ----

    public static TheoryData<string, string> BadKeyrings()
    {
        var k = Convert.ToBase64String(new byte[32].Select((_, i) => (byte)(i + 1)).ToArray());
        return new()
        {
            { "not json {", "not valid JSON" },
            { "{}", "needs \"active\"" },
            { Ring("k1"), "needs \"active\"" },
            { Ring("k2", ("k1", k)), "'k2' is not in the keyring" },
            { Ring("K1", ("K1", k)), "IDs are" },
            { Ring("k1", ("k1", "!!not-base64!!")), "not base64" },
            { Ring("k1", ("k1", Convert.ToBase64String(new byte[16]))), "must be 32 bytes" },
            { Ring("k1", ("k1", k), ("k2", k)), "identical" },
        };
    }

    [Theory]
    [MemberData(nameof(BadKeyrings))]
    public void Invalid_keyrings_are_refused_without_echoing_key_material(string json, string expected)
    {
        var e = Assert.Throws<ArgumentException>(() => LocalKeyringProvider.FromJson(json));
        Assert.Contains(expected, e.Message, StringComparison.Ordinal);
        for (Exception? x = e; x is not null; x = x.InnerException)
        {
            Assert.DoesNotContain("AQIDBAUG", x.Message, StringComparison.Ordinal); // start of the test key's base64
        }
    }

    [Fact]
    public void Provider_never_reveals_keys()
    {
        var k = Key();
        using var p = LocalKeyringProvider.FromJson(Ring("k1", ("k1", k)));
        Assert.DoesNotContain(k, p.ToString(), StringComparison.Ordinal);
        Assert.Equal(["k1"], p.KeyIds);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Upper")]
    [InlineData("has space")]
    public async Task Purposes_are_validated(string purpose)
    {
        using var p = LocalKeyringProvider.FromJson(LocalKeyringProvider.NewKeyringJson("k1"));
        await Assert.ThrowsAsync<ArgumentException>(async () => await new ServerSecretProtector(p).ProtectAsync(purpose, "x", Ct));
    }

    [Fact]
    public async Task Secrets_over_64_KiB_are_refused()
    {
        using var p = LocalKeyringProvider.FromJson(LocalKeyringProvider.NewKeyringJson("k1"));
        await Assert.ThrowsAsync<ArgumentException>(async () => await new ServerSecretProtector(p).ProtectAsync(Purpose, new byte[(64 * 1024) + 1], Ct));
    }

    // ---- Configuration (file / environment / Kubernetes secret) ----

    [Fact]
    public async Task Keyring_from_a_file_such_as_a_mounted_kubernetes_secret()
    {
        var dir = Directory.CreateTempSubdirectory("dsx-keyring-");
        try
        {
            var path = Path.Combine(dir.FullName, "keyring.json");
            await File.WriteAllTextAsync(path, LocalKeyringProvider.NewKeyringJson("2026-11"), Ct);
            using var host = Host(new() { ["ServerKeys:KeyringFile"] = path });
            await host.StartAsync(Ct);
            var protector = host.Services.GetRequiredService<ServerSecretProtector>();
            Assert.Equal("2026-11", protector.Provider.ActiveKeyId);
            Assert.Equal("v", await protector.UnprotectStringAsync(Purpose, await protector.ProtectAsync(Purpose, "v", Ct), Ct));
            await host.StopAsync(Ct);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Keyring_inline_from_configuration_or_environment()
    {
        using var host = Host(new() { ["ServerKeys:KeyringJson"] = LocalKeyringProvider.NewKeyringJson("env-key") });
        await host.StartAsync(Ct);
        Assert.Equal("env-key", host.Services.GetRequiredService<IServerKeyProvider>().ActiveKeyId);
        await host.StopAsync(Ct);
    }

    public static TheoryData<string?, string?, string?, string> BadConfigurations() => new()
    {
        { null, null, null, "No master keyring configured" },
        { "/nonexistent/keyring.json", "{}", null, "only one of" },
        { "/nonexistent/keyring.json", null, null, "Can't read the master keyring" },
        { null, "{}", null, "needs \"active\"" },
        { null, null, "nonesuch", "Unknown server key provider" },
    };

    [Theory]
    [MemberData(nameof(BadConfigurations))]
    public async Task Missing_or_invalid_keyring_stops_the_host(string? file, string? json, string? provider, string expected)
    {
        var settings = new Dictionary<string, string?>();
        if (file is not null)
        {
            settings["ServerKeys:KeyringFile"] = file;
        }

        if (json is not null)
        {
            settings["ServerKeys:KeyringJson"] = json;
        }

        if (provider is not null)
        {
            settings["ServerKeys:Provider"] = provider;
            settings["ServerKeys:KeyringJson"] = LocalKeyringProvider.NewKeyringJson("k1");
        }

        using var host = Host(settings);
        var e = await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync(Ct));
        Assert.Contains(expected, e.Message, StringComparison.Ordinal);
    }

    private static IHost Host(Dictionary<string, string?> settings)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddServerSecrets(builder.Configuration.GetSection("ServerKeys"));
        return builder.Build();
    }

    private static int HeaderLength(byte[] env)
    {
        var at = 5;
        at += 1 + env[at];
        at += 1 + env[at];
        return at + 2 + BitConverter.ToUInt16(env, at);
    }

    /// <summary>The same keys under another provider name (stands in for an envelope from a different provider).</summary>
    private sealed class RenamedProvider(IServerKeyProvider inner) : IServerKeyProvider
    {
        public string Name => "vault-transit";

        public string ActiveKeyId => inner.ActiveKeyId;

        public ValueTask<WrappedDataKey> WrapAsync(SecretBytes dataKey, string context, CancellationToken cancellationToken) => inner.WrapAsync(dataKey, context, cancellationToken);

        public ValueTask<SecretBytes> UnwrapAsync(WrappedDataKey wrapped, string context, CancellationToken cancellationToken) => inner.UnwrapAsync(wrapped, context, cancellationToken);
    }
}
