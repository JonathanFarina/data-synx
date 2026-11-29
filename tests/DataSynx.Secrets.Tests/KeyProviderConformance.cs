using DataSynx.Core.Crypto;

namespace DataSynx.Secrets.Tests;

/// <summary>A key provider under test, and what the suite needs to know about it.</summary>
public interface IProviderUnderTest : IAsyncDisposable
{
    /// <summary>The provider, not yet initialised.</summary>
    IServerKeyProvider Provider { get; }

    /// <summary>The same kind of provider with a different key (to prove each refuses the other's data keys).</summary>
    Task<IServerKeyProvider> OtherKeyAsync();

    /// <summary>
    /// Declared emulator gap (D-36): the emulator leaves part of its ciphertext's header unauthenticated (local-kms
    /// doesn't check the key ARN it writes there; real KMS does), so only the body is changed in the tamper check.
    /// </summary>
    bool UnauthenticatedHeader => false;
}

/// <summary>
/// What every master-key provider must do (F-2.6, F-2.10), run against the local keyring and against each KMS adapter
/// with its emulator in CI or the real service nightly. Each subclass says where its provider comes from; with nothing
/// configured its tests skip, unless <c>DSX_REQUIRE_KMS=1</c> (set in CI), which makes that a failure.
/// </summary>
public abstract class KeyProviderConformance : IAsyncLifetime
{
    private IProviderUnderTest? _under;

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IServerKeyProvider P => (_under ?? throw new InvalidOperationException("Not set up.")).Provider;

    /// <summary>Creates the provider under test, or null when it isn't configured here.</summary>
    protected abstract Task<IProviderUnderTest?> CreateAsync();

    /// <summary>The environment variables that configure it (for the skip message).</summary>
    protected abstract string Configuration { get; }

    /// <summary>The variable that, set to 1, makes a missing configuration a failure.</summary>
    protected virtual string RequiredBy => "DSX_REQUIRE_KMS";

    public async ValueTask InitializeAsync()
    {
        _under = await CreateAsync();
        if (_under is null && Environment.GetEnvironmentVariable(RequiredBy) == "1")
        {
            throw new InvalidOperationException($"{RequiredBy}=1 but {GetType().Name} isn't configured ({Configuration}).");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_under is not null)
        {
            await _under.DisposeAsync();
        }

        GC.SuppressFinalize(this);
    }

    private void SkipIfMissing() => Assert.SkipWhen(_under is null, $"Not configured: {Configuration}.");

    private async Task<IServerKeyProvider> ReadyAsync()
    {
        SkipIfMissing();
        await P.InitializeAsync(Ct);
        return P;
    }

    [Fact]
    public async Task Wraps_and_unwraps_a_data_key_for_its_purpose()
    {
        var p = await ReadyAsync();
        using var key = SecretBytes.Random(32);
        var wrapped = await p.WrapAsync(key, "store-credentials:primary", Ct);
        Assert.Equal(p.ActiveKeyId, wrapped.KeyId);
        Assert.True(p.Owns(wrapped.KeyId));
        Assert.False(wrapped.Ciphertext.AsSpan().IndexOf(key.Span) >= 0, "The data key appears in the wrapped form.");
        using var back = await p.UnwrapAsync(wrapped, "store-credentials:primary", Ct);
        Assert.Equal(key.Span.ToArray(), back.Span.ToArray());
    }

    [Fact]
    public async Task The_same_key_wraps_differently_each_time()
    {
        var p = await ReadyAsync();
        using var key = SecretBytes.Random(32);
        var a = await p.WrapAsync(key, "auth-pepper", Ct);
        var b = await p.WrapAsync(key, "auth-pepper", Ct);
        Assert.NotEqual(a.Ciphertext, b.Ciphertext);
    }

    [Fact]
    public async Task A_data_key_is_bound_to_its_purpose()
    {
        var p = await ReadyAsync();
        using var key = SecretBytes.Random(32);
        var wrapped = await p.WrapAsync(key, "mfa-totp:00000000-0000-0000-0000-000000000001", Ct);
        var e = await Assert.ThrowsAsync<ServerSecretException>(async () => (await p.UnwrapAsync(wrapped, "mfa-totp:00000000-0000-0000-0000-000000000002", Ct)).Dispose());
        Assert.Contains("failed authentication", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_changed_wrapped_key_is_refused()
    {
        var p = await ReadyAsync();
        using var key = SecretBytes.Random(32);
        var wrapped = await p.WrapAsync(key, "auth-pepper", Ct);
        var positions = _under!.UnauthenticatedHeader
            ? new[] { wrapped.Ciphertext.Length - 20, wrapped.Ciphertext.Length - 1 }
            : [wrapped.Ciphertext.Length / 2, wrapped.Ciphertext.Length - 20, wrapped.Ciphertext.Length - 1, 0];
        foreach (var at in positions)
        {
            var changed = wrapped.Ciphertext.ToArray();
            changed[at] = changed[at] == (byte)'A' ? (byte)'B' : (byte)'A'; // stays printable for text ciphertexts (Vault's)
            await Assert.ThrowsAsync<ServerSecretException>(async () => (await p.UnwrapAsync(wrapped with { Ciphertext = changed }, "auth-pepper", Ct)).Dispose());
        }

        await Assert.ThrowsAsync<ServerSecretException>(async () => (await p.UnwrapAsync(wrapped with { Ciphertext = wrapped.Ciphertext[..^4] }, "auth-pepper", Ct)).Dispose());
    }

    [Fact]
    public async Task Another_key_of_the_same_kind_refuses_its_data_keys()
    {
        var p = await ReadyAsync();
        var other = await _under!.OtherKeyAsync();
        try
        {
            await other.InitializeAsync(Ct);
            Assert.NotEqual(p.ActiveKeyId, other.ActiveKeyId);
            Assert.False(other.Owns(p.ActiveKeyId));
            using var key = SecretBytes.Random(32);
            var wrapped = await p.WrapAsync(key, "auth-pepper", Ct);
            await Assert.ThrowsAsync<ServerSecretException>(async () => (await other.UnwrapAsync(wrapped, "auth-pepper", Ct)).Dispose());

            // Even when told it's the other key's: the key service itself refuses it.
            var claimed = wrapped with { KeyId = other.ActiveKeyId };
            await Assert.ThrowsAsync<ServerSecretException>(async () => (await other.UnwrapAsync(claimed, "auth-pepper", Ct)).Dispose());
        }
        finally
        {
            (other as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public async Task Envelopes_made_with_it_open_and_are_current()
    {
        var p = await ReadyAsync();
        var protector = new ServerSecretProtector(p);
        var env = await protector.ProtectAsync("store-credentials:primary", "{\"secret\":\"value\"}", Ct);
        Assert.Equal("{\"secret\":\"value\"}", await protector.UnprotectStringAsync("store-credentials:primary", env, Ct));
        Assert.True(protector.IsCurrent(env));
        Assert.Equal(protector.CurrentPrefix(), env[..protector.CurrentPrefix().Length]);
        Assert.Equal(p.Name, ServerSecretProtector.ProviderOf(env));
        await ServerSecretsServiceCollectionExtensions.CheckAsync(protector, Ct);
    }

    [Fact]
    public async Task Moving_from_the_local_keyring_rewraps_without_decrypting_and_the_keyring_can_then_go()
    {
        var p = await ReadyAsync();
        using var local = LocalKeyringProvider.FromJson(LocalKeyringProvider.NewKeyringJson("2026-01"));
        var before = new ServerSecretProtector(local);
        var env = await before.ProtectAsync("auth-pepper", "pepper", Ct);

        // During the move: old envelopes open, new ones use the KMS, and re-wrapping moves the old ones.
        var moving = new ServerSecretProtector(p, previous: local);
        Assert.Equal("pepper", await moving.UnprotectStringAsync("auth-pepper", env, Ct));
        Assert.False(moving.IsCurrent(env));
        Assert.Equal(p.Name, ServerSecretProtector.ProviderOf(await moving.ProtectAsync("auth-pepper", "new", Ct)));
        var moved = await moving.RewrapAsync("auth-pepper", env, Ct);
        Assert.True(moving.IsCurrent(moved));
        Assert.Equal(env[^(Aes256Gcm.Overhead + 6)..], moved[^(Aes256Gcm.Overhead + 6)..]); // the sealed secret is untouched

        // After: the KMS alone opens it, and the keyring can't.
        Assert.Equal("pepper", await new ServerSecretProtector(p).UnprotectStringAsync("auth-pepper", moved, Ct));
        var e = await Assert.ThrowsAsync<ServerSecretException>(async () => await before.UnprotectStringAsync("auth-pepper", moved, Ct));
        Assert.Contains(p.Name == "local" ? $"Master key '{p.ActiveKeyId}' is not in the keyring" : $"protected by key provider '{p.Name}'", e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Moving_back_to_the_local_keyring_works_the_same_way()
    {
        var p = await ReadyAsync();
        var env = await new ServerSecretProtector(p).ProtectAsync("auth-pepper", "pepper", Ct);
        using var local = LocalKeyringProvider.FromJson(LocalKeyringProvider.NewKeyringJson("2026-02"));
        var moving = new ServerSecretProtector(local, previous: p);
        var moved = await moving.RewrapAsync("auth-pepper", env, Ct);
        Assert.Equal("pepper", await new ServerSecretProtector(local).UnprotectStringAsync("auth-pepper", moved, Ct));
    }

    [Fact]
    public async Task Concurrent_wraps_and_unwraps_all_succeed()
    {
        var p = await ReadyAsync();
        await Parallel.ForEachAsync(Enumerable.Range(0, 24), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = Ct }, async (i, ct) =>
        {
            using var key = SecretBytes.Random(32);
            var purpose = $"token-signing-key:k{i}";
            using var back = await p.UnwrapAsync(await p.WrapAsync(key, purpose, ct), purpose, ct);
            Assert.Equal(key.Span.ToArray(), back.Span.ToArray());
        });
    }
}

/// <summary>The local keyring passes the same suite.</summary>
public sealed class LocalKeyringConformance : KeyProviderConformance
{
    protected override string Configuration => "always";

    protected override Task<IProviderUnderTest?> CreateAsync() => Task.FromResult<IProviderUnderTest?>(new Local());

    private sealed class Local : IProviderUnderTest
    {
        private readonly LocalKeyringProvider _p = LocalKeyringProvider.FromJson(LocalKeyringProvider.NewKeyringJson("conformance"));

        public IServerKeyProvider Provider => _p;

        public Task<IServerKeyProvider> OtherKeyAsync() => Task.FromResult<IServerKeyProvider>(LocalKeyringProvider.FromJson(LocalKeyringProvider.NewKeyringJson("other")));

        public ValueTask DisposeAsync()
        {
            _p.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
