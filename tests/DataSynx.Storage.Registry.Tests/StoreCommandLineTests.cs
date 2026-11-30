namespace DataSynx.Storage.Registry.Tests;

/// <summary>The server-side store commands (F-5.15): add a store from JSON files, make a default profile, audit both.</summary>
public sealed class StoreCommandLineTests : IAsyncLifetime
{
    private RegistryHarness _h = null!;

    public async ValueTask InitializeAsync()
    {
        _h = await RegistryHarness.CreateAsync();
        await _h.StartFileSystemHostAsync();
    }

    public async ValueTask DisposeAsync() => await _h.DisposeAsync();

    private async Task<(int Code, string Out, string Err)> Run(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await StoreCommandLine.RunAsync(args, _h.Admin, _h.Db.DataSource, output, error, RegistryHarness.Ct);
        return (code, output.ToString(), error.ToString());
    }

    private string Json(string content)
    {
        var path = Path.Combine(_h.NewDirectory(), "f.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public async Task A_store_is_probed_saved_and_made_the_default_with_secrets_kept_out_of_the_output_and_audit()
    {
        var key = RegistryHarness.NewSigningKey();
        var spec = _h.FileSystemSpec("fs-cli", key);
        var settings = Json(spec.Settings.ToJsonString());
        var credentials = Json(spec.Credentials!.ToJsonString());

        var (code, output, _) = await Run("add-store", "--id", "fs-cli", "--provider", "filesystem", "--name", "CLI store", "--settings", settings, "--credentials", credentials);
        Assert.Equal(0, code);
        Assert.Contains("ok   write", output, StringComparison.Ordinal);
        Assert.Contains("Store fs-cli saved.", output, StringComparison.Ordinal);
        Assert.DoesNotContain(key, output, StringComparison.Ordinal);
        Assert.Equal("CLI store", (await _h.Admin.ListAsync(RegistryHarness.Ct)).Single().DisplayName);

        Assert.Equal(0, (await Run("set-default-profile", "--id", "main", "--store", "fs-cli")).Code);
        var profile = Assert.Single(await _h.Admin.ListProfilesAsync(RegistryHarness.Ct));
        Assert.Equal(("main", "fs-cli", true), (profile.Id, profile.WriteStoreId, profile.IsDefault));

        Assert.Equal(2L, await _h.ScalarAsync<long>("SELECT count(*) FROM admin_audit WHERE admin_id IS NULL AND outcome = 1 AND action IN ('stores.add', 'profiles.upsert')"));
        Assert.Equal(0L, await _h.ScalarAsync<long>("SELECT count(*) FROM admin_audit WHERE details::text LIKE @k", ("k", "%" + key + "%")));
    }

    [Fact]
    public async Task Bad_input_and_failed_probes_save_nothing()
    {
        Assert.Equal(2, (await Run("add-store", "--id", "x")).Code);
        Assert.Equal(2, (await Run("set-default-profile", "--id", "p")).Code);
        Assert.Equal(2, (await Run("frobnicate")).Code);
        Assert.Equal(1, (await Run("add-store", "--id", "fs-x", "--provider", "filesystem", "--name", "X", "--settings", Json("[1, 2]"))).Code);
        Assert.Equal(1, (await Run("add-store", "--id", "fs-x", "--provider", "filesystem", "--name", "X", "--settings", Json("{ not json"))).Code);

        // A store that can't be opened: the failing step is shown, nothing is saved, the attempt is audited as failed.
        var file = Path.Combine(_h.NewDirectory(), "not-a-directory");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "x", RegistryHarness.Ct);
        var bad = _h.FileSystemSpec("fs-bad", root: file);
        var (code, output, error) = await Run("add-store", "--id", "fs-bad", "--provider", "filesystem", "--name", "Bad", "--settings", Json(bad.Settings.ToJsonString()),
            "--credentials", Json(bad.Credentials!.ToJsonString()));
        Assert.Equal(1, code);
        Assert.Contains("FAIL open", output, StringComparison.Ordinal);
        Assert.StartsWith("Not saved: open:", error, StringComparison.Ordinal);
        Assert.Empty(await _h.Admin.ListAsync(RegistryHarness.Ct));
        Assert.Equal(1L, await _h.ScalarAsync<long>("SELECT count(*) FROM admin_audit WHERE action = 'stores.add' AND outcome = 3"));

        // A profile pointing at a store that doesn't exist is refused.
        Assert.Equal(1, (await Run("set-default-profile", "--id", "main", "--store", "nope")).Code);
    }

    [Fact]
    public async Task Settings_can_be_given_inline_for_shell_less_containers_but_not_both_ways_at_once()
    {
        // F-9.1: kubectl exec into a chiseled image can't copy a file in; the settings aren't secret, the credentials stay a file.
        var key = RegistryHarness.NewSigningKey();
        var spec = _h.FileSystemSpec("fs-inline", key);
        var credentials = Json(spec.Credentials!.ToJsonString());
        Assert.Equal(2, (await Run("add-store", "--id", "fs-inline", "--provider", "filesystem", "--name", "Inline",
            "--settings", Json(spec.Settings.ToJsonString()), "--settings-json", spec.Settings.ToJsonString(), "--credentials", credentials)).Code);
        Assert.Equal(1, (await Run("add-store", "--id", "fs-inline", "--provider", "filesystem", "--name", "Inline", "--settings-json", "{ nope", "--credentials", credentials)).Code);
        Assert.Empty(await _h.Admin.ListAsync(RegistryHarness.Ct));

        var (code, output, _) = await Run("add-store", "--id", "fs-inline", "--provider", "filesystem", "--name", "Inline",
            "--settings-json", spec.Settings.ToJsonString(), "--credentials", credentials);
        Assert.Equal(0, code);
        Assert.Contains("Store fs-inline saved.", output, StringComparison.Ordinal);
        Assert.Equal("Inline", (await _h.Admin.ListAsync(RegistryHarness.Ct)).Single().DisplayName);
    }
}
