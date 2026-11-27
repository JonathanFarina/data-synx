using DataSynx.Core.Crypto;
using DataSynx.Sync.Secrets;

namespace DataSynx.Sync.Tests;

/// <summary>
/// One secret scope per agent data folder (Session 48 fix). The Keychain and the Secret Service are shared by every process
/// of the user: a scratch agent with another data folder (a test run on a developer's Mac) overwrote the real agent's
/// secrets, which then couldn't unwrap its account key ("The key could not be unwrapped").
/// </summary>
public sealed class SecretScopeTests
{
    private static readonly string Home = OperatingSystem.IsWindows() ? @"C:\Users\me\AppData\Local\DataSynx" : "/Users/me/Library/Application Support/DataSynx";

    [Fact]
    public void The_default_folder_keeps_its_scope_so_existing_installs_find_their_secrets()
    {
        Assert.Equal("agent", SecretStores.ScopeFor("agent", Home, Home));
        Assert.Equal("agent", SecretStores.ScopeFor("agent", Home + Path.DirectorySeparatorChar, Home)); // a trailing separator is the same folder
        Assert.Equal("agent", SecretStores.ScopeFor("agent", Path.Combine(Home, "sub", ".."), Home));
    }

    [Fact]
    public void Other_folders_get_their_own_stable_scope()
    {
        var scratch = OperatingSystem.IsWindows() ? @"C:\Temp\dsx-ui\agent" : "/tmp/dsx-ui/agent";
        var other = OperatingSystem.IsWindows() ? @"C:\Temp\dsx-e2e\agent" : "/tmp/dsx-e2e/agent";
        var a = SecretStores.ScopeFor("agent", scratch, Home);
        var b = SecretStores.ScopeFor("agent", other, Home);
        Assert.Matches("^agent-[0-9a-f]{16}$", a);
        Assert.NotEqual(a, b);
        Assert.NotEqual("agent", a);
        Assert.Equal(a, SecretStores.ScopeFor("agent", scratch, Home)); // the same folder finds its secrets again
    }

    [Fact]
    public void Agents_in_two_folders_dont_see_each_others_secrets_in_the_real_store()
    {
        // The real platform store, with a unique base scope so a developer's own agent ("agent") is never touched.
        var base_ = "test-" + Guid.NewGuid().ToString("N")[..12];
        var root = Path.Combine(Path.GetTempPath(), "dsx-scope-" + Guid.NewGuid().ToString("N")[..8]);
        var one = Path.Combine(root, "one");
        var two = Path.Combine(root, "two");
        ISecretStore first, second;
        try
        {
            first = SecretStores.ForCurrentPlatform(one, SecretStores.ScopeFor(base_, one, Home));
            second = SecretStores.ForCurrentPlatform(two, SecretStores.ScopeFor(base_, two, Home));
        }
        catch (PlatformNotSupportedException)
        {
            Assert.Skip("No platform secret store here.");
            return;
        }

        using var secret = SecretBytes.Random(32);
        try
        {
            try
            {
                first.Store("refresh-token", secret);
            }
            catch (Exception e) when (OperatingSystem.IsLinux() && e is not Xunit.Sdk.XunitException)
            {
                Assert.Skip("No usable Secret Service here: " + e.Message);
                return;
            }

            Assert.Null(second.Read("refresh-token")); // before the fix both were "<base>/refresh-token"
            using var back = first.Read("refresh-token");
            Assert.NotNull(back);
        }
        finally
        {
            first.Remove("refresh-token");
            second.Remove("refresh-token");
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
