using System.Runtime.Versioning;
using DataSynx.Core.Crypto;
using DataSynx.Sync.Secrets;

namespace DataSynx.Sync.Tests;

/// <summary>
/// The real OS secret stores (F-5.2, F-5.16): the macOS Keychain, Windows DPAPI and the Linux Secret Service, each tested
/// on its own platform and skipped elsewhere. A store that can't be used on its own platform fails.
/// </summary>
public sealed class PlatformSecretStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dsx-secrets-" + Guid.NewGuid().ToString("N"));
    private readonly string _scope = "test-" + Guid.NewGuid().ToString("N")[..12];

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

    private static void SkipUnless(bool platform, string name)
    {
        if (!platform)
        {
            Assert.Skip($"The {name} secret store is tested on {name} only.");
        }
    }

    private static void ExerciseStore(ISecretStore store)
    {
        using var first = SecretBytes.Random(32);
        using var second = SecretBytes.Random(48);
        try
        {
            Assert.Null(store.Read("amk"));
            store.Store("amk", first);
            using (var read = store.Read("amk"))
            {
                Assert.True(read!.FixedTimeEquals(first.Span));
            }

            store.Store("amk", second); // replaces
            using (var read = store.Read("amk"))
            {
                Assert.True(read!.FixedTimeEquals(second.Span));
            }

            store.Store("refresh-token", first);
            using (var token = store.Read("refresh-token"))
            {
                Assert.True(token!.FixedTimeEquals(first.Span));
            }

            Assert.True(store.Remove("amk"));
            Assert.False(store.Remove("amk"));
            Assert.Null(store.Read("amk"));
            Assert.NotNull(store.Read("refresh-token"));
        }
        finally
        {
            store.Remove("amk");
            store.Remove("refresh-token");
        }
    }

    [Fact]
    public void The_macOS_Keychain_stores_replaces_reads_and_removes_secrets_per_account()
    {
        SkipUnless(OperatingSystem.IsMacOS(), "macOS");
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        ExerciseStore(new KeychainSecretStore(SecretStores.Service, _scope));

        // Accounts are kept apart.
        var a = new KeychainSecretStore(SecretStores.Service, _scope);
        var b = new KeychainSecretStore(SecretStores.Service, _scope + "-other");
        using var secret = SecretBytes.Random(16);
        try
        {
            a.Store("amk", secret);
            Assert.Null(b.Read("amk"));
        }
        finally
        {
            a.Remove("amk");
        }

        Assert.IsType<KeychainSecretStore>(SecretStores.ForCurrentPlatform(_dir, _scope));
    }

    [Fact]
    public void A_Linux_Secret_Service_keyring_stores_replaces_reads_and_removes_secrets_per_account()
    {
        SkipUnless(OperatingSystem.IsLinux(), "Linux");
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        // CI runs this inside a D-Bus session with an unlocked GNOME Keyring (DSX_REQUIRE_SECRET_SERVICE=1); elsewhere a
        // machine without a Secret Service skips it.
        var store = new LibSecretSecretStore(_scope);
        try
        {
            store.Read("probe");
        }
        catch (SecretStoreException e) when (Environment.GetEnvironmentVariable("DSX_REQUIRE_SECRET_SERVICE") != "1")
        {
            Assert.Skip("No Secret Service on this machine: " + e.Message);
        }

        ExerciseStore(store);

        var other = new LibSecretSecretStore(_scope + "-other");
        using var secret = SecretBytes.Random(16);
        try
        {
            store.Store("amk", secret);
            Assert.Null(other.Read("amk")); // accounts are kept apart
        }
        finally
        {
            store.Remove("amk");
        }

        Assert.IsType<LibSecretSecretStore>(SecretStores.ForCurrentPlatform(_dir, _scope));
    }

    [Fact]
    public void Windows_DPAPI_stores_replaces_reads_and_removes_secrets_bound_to_their_name_and_account()
    {
        SkipUnless(OperatingSystem.IsWindows(), "Windows");
        if (OperatingSystem.IsWindows())
        {
            ExerciseDpapi();
        }
    }

    [SupportedOSPlatform("windows")]
    private void ExerciseDpapi()
    {
        var store = new DpapiSecretStore(Path.Combine(_dir, _scope), _scope);
        ExerciseStore(store);

        // On disk: no plaintext, and a file moved to another name or account doesn't open.
        using var secret = SecretBytes.Random(32);
        store.Store("amk", secret);
        var file = File.ReadAllBytes(Path.Combine(_dir, _scope, "amk.dsxs"));
        Assert.False(file.AsSpan().IndexOf(secret.Span) >= 0);
        File.Copy(Path.Combine(_dir, _scope, "amk.dsxs"), Path.Combine(_dir, _scope, "refresh-token.dsxs"), overwrite: true);
        Assert.Throws<SecretStoreException>(() => store.Read("refresh-token"));
        var other = new DpapiSecretStore(Path.Combine(_dir, "other"), "other");
        File.Copy(Path.Combine(_dir, _scope, "amk.dsxs"), Path.Combine(_dir, "other", "amk.dsxs"));
        Assert.Throws<SecretStoreException>(() => other.Read("amk"));

        // A damaged file is an error, not a different secret.
        File.WriteAllBytes(Path.Combine(_dir, _scope, "amk.dsxs"), [1, 2, 3]);
        Assert.Throws<SecretStoreException>(() => store.Read("amk"));

        Assert.IsType<DpapiSecretStore>(SecretStores.ForCurrentPlatform(_dir, _scope));
    }
}
