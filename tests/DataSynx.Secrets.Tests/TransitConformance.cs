using System.Net.Http.Json;
using DataSynx.Core.Crypto;

namespace DataSynx.Secrets.Tests;

/// <summary>
/// A Vault or OpenBao server (OpenBao's dev server in CI; HashiCorp Vault's nightly): DSX_TEST_VAULT_ADDR and a token
/// that can mount engines and manage keys, DSX_TEST_VAULT_TOKEN. Each test class gets fresh Transit keys.
/// </summary>
internal sealed class VaultUnderTest : IProviderUnderTest
{
    private readonly HttpClient _admin;
    private readonly List<IDisposable> _made = [];

    private VaultUnderTest(Uri address, string token, string key)
    {
        Address = address;
        Token = token;
        _admin = new HttpClient { BaseAddress = new Uri(address.ToString().TrimEnd('/') + "/v1/") };
        _admin.DefaultRequestHeaders.Add("X-Vault-Token", token);
        Key = key;
        Provider = Track(new TransitKeyProvider(new TransitKeyProviderOptions { Address = address, Key = key, Token = token }));
    }

    public Uri Address { get; }

    public string Token { get; }

    public string Key { get; }

    public HttpClient Admin => _admin;

    public IServerKeyProvider Provider { get; }

    public static async Task<VaultUnderTest?> CreateAsync(CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable("DSX_TEST_VAULT_ADDR") is not { Length: > 0 } address)
        {
            return null;
        }

        var token = Environment.GetEnvironmentVariable("DSX_TEST_VAULT_TOKEN") ?? throw new InvalidOperationException("DSX_TEST_VAULT_TOKEN is needed with DSX_TEST_VAULT_ADDR.");
        var key = "dsx-" + Guid.NewGuid().ToString("N")[..12];
        var v = new VaultUnderTest(new Uri(address), token, key);
        await v.MountAsync(ct);
        await v.NewKeyAsync(key, ct);
        return v;
    }

    public async Task NewKeyAsync(string name, CancellationToken ct) =>
        (await _admin.PostAsJsonAsync($"transit/keys/{name}", new { type = "aes256-gcm96" }, ct)).EnsureSuccessStatusCode();

    public async Task<IServerKeyProvider> OtherKeyAsync()
    {
        var other = "dsx-" + Guid.NewGuid().ToString("N")[..12];
        await NewKeyAsync(other, TestContext.Current.CancellationToken);
        return new TransitKeyProvider(new TransitKeyProviderOptions { Address = Address, Key = other, Token = Token });
    }

    public T Track<T>(T disposable) where T : IDisposable
    {
        _made.Add(disposable);
        return disposable;
    }

    public ValueTask DisposeAsync()
    {
        foreach (var d in _made)
        {
            d.Dispose();
        }

        _admin.Dispose();
        return ValueTask.CompletedTask;
    }

    // Test classes run at once: another may mount it first ("path is already in use"), which is as good.
    private async Task MountAsync(CancellationToken ct)
    {
        if (!await MountedAsync(ct) && !(await _admin.PostAsJsonAsync("sys/mounts/transit", new { type = "transit" }, ct)).IsSuccessStatusCode && !await MountedAsync(ct))
        {
            throw new InvalidOperationException("Couldn't mount the Transit engine.");
        }
    }

    private async Task<bool> MountedAsync(CancellationToken ct)
    {
        var mounts = await _admin.GetFromJsonAsync<Dictionary<string, System.Text.Json.JsonElement>>("sys/mounts", ct);
        var data = mounts!.TryGetValue("data", out var d) ? d : default;
        return data.ValueKind == System.Text.Json.JsonValueKind.Object ? data.TryGetProperty("transit/", out _) : mounts.ContainsKey("transit/");
    }
}

public sealed class TransitConformance : KeyProviderConformance
{
    protected override string Configuration => "DSX_TEST_VAULT_ADDR, DSX_TEST_VAULT_TOKEN";

    protected override async Task<IProviderUnderTest?> CreateAsync() => await VaultUnderTest.CreateAsync(Ct);
}

/// <summary>What only Vault and OpenBao do.</summary>
public sealed class TransitTests : IAsyncLifetime
{
    private VaultUnderTest? _v;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private VaultUnderTest V
    {
        get
        {
            Assert.SkipWhen(_v is null, "Not configured: DSX_TEST_VAULT_ADDR, DSX_TEST_VAULT_TOKEN.");
            return _v!;
        }
    }

    public async ValueTask InitializeAsync() => _v = await VaultUnderTest.CreateAsync(Ct);

    public async ValueTask DisposeAsync()
    {
        if (_v is not null)
        {
            await _v.DisposeAsync();
        }
    }

    [Fact]
    public async Task Rotating_the_transit_key_needs_nothing_here()
    {
        var p = V.Provider;
        using var key = SecretBytes.Random(32);
        var old = await p.WrapAsync(key, "auth-pepper", Ct);
        (await V.Admin.PostAsync($"transit/keys/{V.Key}/rotate", null, Ct)).EnsureSuccessStatusCode();
        var fresh = await p.WrapAsync(key, "auth-pepper", Ct);
        Assert.StartsWith("vault:v1:", System.Text.Encoding.ASCII.GetString(old.Ciphertext), StringComparison.Ordinal);
        Assert.StartsWith("vault:v2:", System.Text.Encoding.ASCII.GetString(fresh.Ciphertext), StringComparison.Ordinal);
        Assert.Equal(old.KeyId, fresh.KeyId);
        using var back = await p.UnwrapAsync(old, "auth-pepper", Ct);
        Assert.Equal(key.Span.ToArray(), back.Span.ToArray());
    }

    [Fact]
    public async Task A_token_file_is_read_again_when_the_token_is_refused()
    {
        var file = Path.Combine(Path.GetTempPath(), "dsx-vault-token-" + Guid.NewGuid().ToString("N"));
        try
        {
            await File.WriteAllTextAsync(file, "not-a-valid-token", Ct);
            using var p = new TransitKeyProvider(new TransitKeyProviderOptions { Address = V.Address, Key = V.Key, TokenFile = file });
            using var key = SecretBytes.Random(32);
            var e = await Assert.ThrowsAsync<ServerSecretException>(async () => await p.WrapAsync(key, "auth-pepper", Ct));
            Assert.Contains("HTTP 403", e.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("not-a-valid-token", e.Message, StringComparison.Ordinal);

            // The agent renews the file: the next call reads it.
            await File.WriteAllTextAsync(file, V.Token + "\n", Ct);
            using var back = await p.UnwrapAsync(await p.WrapAsync(key, "auth-pepper", Ct), "auth-pepper", Ct);
            Assert.Equal(key.Span.ToArray(), back.Span.ToArray());
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task A_token_that_may_only_encrypt_and_decrypt_is_enough()
    {
        var policy = $"path \"transit/encrypt/{V.Key}\" {{ capabilities = [\"update\"] }}\npath \"transit/decrypt/{V.Key}\" {{ capabilities = [\"update\"] }}\n";
        (await V.Admin.PutAsJsonAsync($"sys/policies/acl/{V.Key}", new { policy }, Ct)).EnsureSuccessStatusCode();
        var made = await (await V.Admin.PostAsJsonAsync("auth/token/create", new { policies = new[] { V.Key }, no_default_policy = true, ttl = "10m" }, Ct)).Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Ct);
        var token = made.GetProperty("auth").GetProperty("client_token").GetString()!;
        using var p = new TransitKeyProvider(new TransitKeyProviderOptions { Address = V.Address, Key = V.Key, Token = token });
        await ServerSecretsServiceCollectionExtensions.CheckAsync(new ServerSecretProtector(p), Ct);

        // And it can't use any other key.
        var other = "dsx-" + Guid.NewGuid().ToString("N")[..12];
        await V.NewKeyAsync(other, Ct);
        using var elsewhere = new TransitKeyProvider(new TransitKeyProviderOptions { Address = V.Address, Key = other, Token = token });
        using var key = SecretBytes.Random(32);
        var e = await Assert.ThrowsAsync<ServerSecretException>(async () => await elsewhere.WrapAsync(key, "auth-pepper", Ct));
        Assert.Contains("permission denied", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(token, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_key_that_cant_bind_the_purpose_or_an_unreachable_server_stops_the_start_up_check()
    {
        // An RSA Transit key can't take associated data; nor can a missing key that a narrow token isn't allowed to create.
        var rsa = "dsx-rsa-" + Guid.NewGuid().ToString("N")[..8];
        (await V.Admin.PostAsJsonAsync($"transit/keys/{rsa}", new { type = "rsa-2048" }, Ct)).EnsureSuccessStatusCode();
        using var wrongType = new TransitKeyProvider(new TransitKeyProviderOptions { Address = V.Address, Key = rsa, Token = V.Token });
        var a = await Assert.ThrowsAsync<ServerSecretException>(() => ServerSecretsServiceCollectionExtensions.CheckAsync(new ServerSecretProtector(wrongType), Ct));
        Assert.Contains("Vault refused to encrypt", a.Message, StringComparison.Ordinal);

        using var away = new TransitKeyProvider(new TransitKeyProviderOptions { Address = new Uri("http://127.0.0.1:1"), Key = V.Key, Token = V.Token });
        var b = await Assert.ThrowsAsync<ServerSecretException>(() => ServerSecretsServiceCollectionExtensions.CheckAsync(new ServerSecretProtector(away), Ct));
        Assert.Contains("Can't reach Vault", b.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_least_privilege_token_cant_create_a_key_by_encrypting_with_a_new_name()
    {
        // Transit creates a missing key on encrypt when the token may "create" there: the runbook's policy grants only "update".
        var name = "dsx-new-" + Guid.NewGuid().ToString("N")[..8];
        var policy = $"path \"transit/encrypt/{name}\" {{ capabilities = [\"update\"] }}\n";
        (await V.Admin.PutAsJsonAsync($"sys/policies/acl/{name}", new { policy }, Ct)).EnsureSuccessStatusCode();
        var made = await (await V.Admin.PostAsJsonAsync("auth/token/create", new { policies = new[] { name }, no_default_policy = true, ttl = "10m" }, Ct)).Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(Ct);
        using var p = new TransitKeyProvider(new TransitKeyProviderOptions { Address = V.Address, Key = name, Token = made.GetProperty("auth").GetProperty("client_token").GetString()! });
        using var key = SecretBytes.Random(32);
        await Assert.ThrowsAsync<ServerSecretException>(async () => await p.WrapAsync(key, "auth-pepper", Ct));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await V.Admin.GetAsync($"transit/keys/{name}", Ct)).StatusCode);
    }
}
