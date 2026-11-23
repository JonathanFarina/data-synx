using System.Text;
using DataSynx.Core.Crypto;
using DataSynx.Keys;
using DataSynx.Sync.Secrets;

namespace DataSynx.Sync.Tests;

/// <summary>The agent's sign-in across restarts (F-5.2), against an in-memory secret store.</summary>
public sealed class SessionStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dsx-session-" + Guid.NewGuid().ToString("N"));
    private readonly InMemorySecretStore _secrets = new();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    private static (NewAccount Account, DeviceKeys Device, AgentSession Session) SignIn()
    {
        var accountId = Guid.CreateVersion7();
        var account = AccountKeys.Create(accountId, "correct horse battery staple");
        var device = DeviceKeys.Generate();
        var session = new AgentSession(new Uri("https://sync.example.com/"), accountId, Guid.CreateVersion7(), "jon@example.com", account.Keys.Material, DateTimeOffset.UtcNow);
        return (account, device, session);
    }

    [Fact]
    public void A_sign_in_survives_a_restart_and_unlocks_without_the_password()
    {
        var (account, device, session) = SignIn();
        using (var secrets = SessionSecrets.From(account.Keys, device, "dsx_rt_secret-refresh-token"))
        {
            new SessionStore(_dir, _secrets).Save(session, secrets);
        }

        // A new store over the same folder and secret store, as after a restart.
        var loaded = new SessionStore(_dir, _secrets).Load();

        Assert.NotNull(loaded);
        var (s, sec) = loaded.Value;
        using (sec)
        {
            Assert.Equal((session.Server, session.AccountId, session.DeviceId, session.Email), (s.Server, s.AccountId, s.DeviceId, s.Email));
            Assert.Equal(session.KeyMaterial.WrappedRootFolderKey, s.KeyMaterial.WrappedRootFolderKey);
            Assert.Equal("dsx_rt_secret-refresh-token", sec.RefreshTokenText());
            using var unlocked = sec.UnlockAccount(s.KeyMaterial); // the AMK opens the saved key material
            Assert.Equal(account.Keys.IdentitySigning.PublicKey, unlocked.IdentitySigning.PublicKey);
            using var deviceAgain = sec.Device();
            Assert.Equal(device.Signing.PublicKey, deviceAgain.Signing.PublicKey);
            Assert.Equal(device.Agreement.PublicKey, deviceAgain.Agreement.PublicKey);
        }

        account.Keys.Dispose();
        device.Dispose();
    }

    [Fact]
    public void No_secret_is_ever_written_to_the_session_file()
    {
        var (account, device, session) = SignIn();
        using var secrets = SessionSecrets.From(account.Keys, device, "dsx_rt_never-on-disk");
        new SessionStore(_dir, _secrets).Save(session, secrets);

        var file = File.ReadAllBytes(Path.Combine(_dir, "session.json"));
        foreach (var secret in new[] { secrets.Amk, secrets.DeviceAgreementKey, secrets.DeviceSigningKey, secrets.RefreshToken })
        {
            var raw = secret.Span.ToArray();
            Assert.False(file.AsSpan().IndexOf(raw) >= 0, "A raw secret is in session.json.");
            Assert.DoesNotContain(Convert.ToBase64String(raw), Encoding.UTF8.GetString(file), StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToHexString(raw), Encoding.UTF8.GetString(file), StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(["amk", "device-agreement", "device-signing", "refresh-token"], _secrets.Names.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(Directory.GetFiles(_dir), f => f.EndsWith(".tmp", StringComparison.Ordinal)); // written atomically
        account.Keys.Dispose();
        device.Dispose();
    }

    [Fact]
    public void A_session_whose_secrets_are_missing_or_unreadable_counts_as_signed_out_and_is_cleaned_up()
    {
        var (account, device, session) = SignIn();
        using (var secrets = SessionSecrets.From(account.Keys, device, "dsx_rt_x"))
        {
            new SessionStore(_dir, _secrets).Save(session, secrets);
        }

        _secrets.Remove("device-signing"); // e.g. the user removed it from the Keychain
        Assert.Null(new SessionStore(_dir, _secrets).Load());
        Assert.False(File.Exists(Path.Combine(_dir, "session.json")));
        Assert.Empty(_secrets.Names);

        // A garbled session file: signed out, too.
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "session.json"), "{ not json");
        Assert.Null(new SessionStore(_dir, _secrets).Load());

        // Nothing saved at all.
        Assert.Null(new SessionStore(Path.Combine(_dir, "never"), _secrets).Load());
        account.Keys.Dispose();
        device.Dispose();
    }

    [Fact]
    public void The_refresh_token_is_replaced_after_each_refresh_and_signing_out_removes_everything()
    {
        var (account, device, session) = SignIn();
        var store = new SessionStore(_dir, _secrets);
        using (var secrets = SessionSecrets.From(account.Keys, device, "dsx_rt_first"))
        {
            store.Save(session, secrets);
        }

        store.UpdateRefreshToken("dsx_rt_second");
        var (_, loaded) = store.Load()!.Value;
        using (loaded)
        {
            Assert.Equal("dsx_rt_second", loaded.RefreshTokenText());
        }

        store.Clear();
        Assert.Null(store.Load());
        Assert.Empty(_secrets.Names);
        store.Clear(); // idempotent
        account.Keys.Dispose();
        device.Dispose();
    }

    [Fact]
    public void Secret_names_are_restricted_and_other_platforms_get_no_store()
    {
        Assert.Throws<ArgumentException>(() => _secrets.Store("Bad Name", SecretBytes.Random(4)));
        Assert.Throws<ArgumentException>(() => _secrets.Read("../escape"));
        Assert.Throws<ArgumentException>(() => _secrets.Read("a/../../escape")); // no path separators anywhere (DPAPI file names)
        Assert.Throws<ArgumentException>(() => _secrets.Remove(""));
        Assert.Throws<ArgumentException>(() => _secrets.Read(new string('a', 65)));

        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            Assert.Throws<PlatformNotSupportedException>(() => SecretStores.ForCurrentPlatform(_dir, "scope"));
        }
        else
        {
            Assert.NotNull(SecretStores.ForCurrentPlatform(_dir, "scope")); // created lazily: Linux needs a keyring only when used (D-53)
        }
    }
}
