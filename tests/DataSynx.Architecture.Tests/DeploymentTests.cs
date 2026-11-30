using System.Diagnostics;
using System.Text.Json;

namespace DataSynx.Architecture.Tests;

/// <summary>
/// The deployment artifacts (F-9.1, D-73) keep their safety properties. deploy/test/compose-e2e.sh and k3s-e2e.sh run
/// the installs for real; these catch a change that would weaken them before that.
/// </summary>
public sealed class DeploymentTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dsx-deploy-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static string Repo()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            if (File.Exists(Path.Combine(d.FullName, "DataSynx.slnx")))
            {
                return d.FullName;
            }
        }

        throw new InvalidOperationException("The repository wasn't found above " + AppContext.BaseDirectory);
    }

    private static string Read(params string[] path) => File.ReadAllText(Path.Combine([Repo(), .. path]));

    [Fact]
    public void The_images_run_as_a_non_root_user_on_the_chiseled_runtime_without_debug_symbols()
    {
        var docker = Read("deploy", "docker", "Dockerfile");
        Assert.Contains("FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION}-noble-chiseled-extra AS runtime", docker, StringComparison.Ordinal);
        Assert.Contains("USER $APP_UID", docker, StringComparison.Ordinal);
        Assert.Contains("--locked-mode", docker, StringComparison.Ordinal);
        Assert.Contains("-p:DebugType=none", docker, StringComparison.Ordinal);
        foreach (var target in new[] { "api", "workers", "web" })
        {
            Assert.Contains($"FROM runtime AS {target}\n", docker, StringComparison.Ordinal); // every image on the hardened base
        }

        // Only the HTTP/2 port takes traffic; HTTP/1.1 is for probes. No TLS in the container (the proxy ends it).
        Assert.Contains("Kestrel__Endpoints__H2__Protocols=Http2", docker, StringComparison.Ordinal);
        Assert.DoesNotContain("https://", docker[docker.IndexOf("FROM runtime AS api", StringComparison.Ordinal)..], StringComparison.Ordinal);
        var ignore = Read(".dockerignore");
        foreach (var excluded in new[] { "**/bin/", "**/obj/", ".git/", "artifacts/" })
        {
            Assert.Contains(excluded, ignore, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_published_web_host_serves_only_the_files_its_manifest_lists()
    {
        // Publish compression added .br/.gz copies the start-up integrity check refused (F-7.4), so no web host started.
        Assert.Contains("<CompressionEnabled>false</CompressionEnabled>", Read("src", "DataSynx.Web", "DataSynx.Web.csproj"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_compose_install_keeps_secrets_out_of_git_and_trusts_only_its_proxy()
    {
        var gitignore = Read(".gitignore");
        Assert.Contains("deploy/compose/secrets.env", gitignore, StringComparison.Ordinal);
        Assert.Contains("deploy/compose/storage/", gitignore, StringComparison.Ordinal);
        var compose = Read("deploy", "compose", "compose.yaml");
        Assert.Contains("env_file: [secrets.env]", compose, StringComparison.Ordinal);
        Assert.Contains("Network__TrustedProxies__0: ${DSX_PROXY_IP:-10.153.0.10}", compose, StringComparison.Ordinal);
        Assert.Contains("ipv4_address: \"${DSX_PROXY_IP:-10.153.0.10}\"", compose, StringComparison.Ordinal);
        Assert.DoesNotContain("Password=", compose, StringComparison.Ordinal);
        Assert.Contains("reverse_proxy h2c://api:8080", Read("deploy", "compose", "caddy", "Caddyfile"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_chart_runs_locked_down_and_takes_secrets_from_a_secret()
    {
        var values = Read("deploy", "helm", "datasynx", "values.yaml");
        Assert.Contains("runAsNonRoot: true", values, StringComparison.Ordinal);
        Assert.Contains("readOnlyRootFilesystem: true", values, StringComparison.Ordinal);
        Assert.Contains("allowPrivilegeEscalation: false", values, StringComparison.Ordinal);
        Assert.Contains("capabilities: { drop: [ALL] }", values, StringComparison.Ordinal);
        var helpers = Read("deploy", "helm", "datasynx", "templates", "_helpers.tpl");
        Assert.Contains("automountServiceAccountToken: false", helpers, StringComparison.Ordinal);
        Assert.Contains("secretKeyRef: { name: {{ include \"datasynx.secretName\" . }}, key: database-connection-string }", helpers, StringComparison.Ordinal);
        Assert.Contains("secretKeyRef: { name: {{ include \"datasynx.secretName\" . }}, key: keyring-json", helpers, StringComparison.Ordinal);
        var api = Read("deploy", "helm", "datasynx", "templates", "api.yaml");
        Assert.Contains("httpGet: { path: /healthz, port: http }", api, StringComparison.Ordinal); // probes on HTTP/1.1
        Assert.Contains("appProtocol: kubernetes.io/h2c", api, StringComparison.Ordinal);
    }

    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task Init_writes_owner_only_secrets_with_a_fresh_keyring_and_never_overwrites_them()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "A bash script.");
        Directory.CreateDirectory(_dir);
        File.Copy(Path.Combine(Repo(), "deploy", "compose", "init.sh"), Path.Combine(_dir, "init.sh"));
        File.SetUnixFileMode(Path.Combine(_dir, "init.sh"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        async Task<int> Init(params string[] hosts)
        {
            var start = new ProcessStartInfo(Path.Combine(_dir, "init.sh")) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var h in hosts)
            {
                start.ArgumentList.Add(h);
            }

            using var p = Process.Start(start)!;
            await p.WaitForExitAsync(TestContext.Current.CancellationToken);
            return p.ExitCode;
        }

        Assert.Equal(2, await Init("api.example.com", "web example.com"));       // not a host name
        Assert.Equal(2, await Init("api.example.com", "web.example.com;rm -rf"));
        Assert.Equal(0, await Init("api.example.com", "web.example.com", "s3.example.com"));

        var secrets = Path.Combine(_dir, "secrets.env");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(secrets));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_dir, "storage", "credentials.json")));
        var lines = File.ReadAllLines(secrets).Where(l => l.Contains('=', StringComparison.Ordinal) && !l.StartsWith('#')).ToDictionary(l => l[..l.IndexOf('=', StringComparison.Ordinal)], l => l[(l.IndexOf('=', StringComparison.Ordinal) + 1)..]);
        using var keyring = JsonDocument.Parse(lines["ServerKeys__KeyringJson"]);
        var active = keyring.RootElement.GetProperty("active").GetString()!;
        Assert.Equal(32, Convert.FromBase64String(keyring.RootElement.GetProperty("keys").GetProperty(active).GetString()!).Length);
        Assert.Equal(48, lines["POSTGRES_PASSWORD"].Length);
        Assert.Contains("Password=" + lines["POSTGRES_PASSWORD"], lines["Database__ConnectionString"], StringComparison.Ordinal);
        Assert.Contains("DSX_STORAGE_ORIGIN=https://s3.example.com", await File.ReadAllTextAsync(Path.Combine(_dir, ".env"), TestContext.Current.CancellationToken), StringComparison.Ordinal);

        var before = await File.ReadAllTextAsync(secrets, TestContext.Current.CancellationToken);
        Assert.Equal(1, await Init("api.example.com", "web.example.com"));         // the master key is never replaced
        Assert.Equal(before, await File.ReadAllTextAsync(secrets, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Backups_dump_the_database_before_copying_the_store_and_restores_check_the_key_and_spare_the_store()
    {
        // F-9.6: a store copy made after the dump holds every object the dump refers to (objects outlive their last
        // reference by the pack grace period). Restoring the store unasked would throw away files saved since.
        var backup = Read("deploy", "compose", "backup.sh");
        Assert.True(backup.IndexOf("pg_dump", StringComparison.Ordinal) < backup.IndexOf("storage.tgz", StringComparison.Ordinal));
        Assert.Contains("umask 077", backup, StringComparison.Ordinal);
        Assert.Contains("cp .env secrets.env", backup, StringComparison.Ordinal);
        Assert.Contains("SHA256SUMS", backup, StringComparison.Ordinal);

        var restore = Read("deploy", "compose", "restore.sh");
        Assert.Contains("sha256sum --quiet -c SHA256SUMS", restore, StringComparison.Ordinal);
        Assert.Contains("master keyring differs", restore, StringComparison.Ordinal);
        Assert.True(restore.IndexOf("master keyring differs", StringComparison.Ordinal) < restore.IndexOf("DROP DATABASE", StringComparison.Ordinal)); // checked before anything is dropped
        Assert.Contains("if [[ \"$with_storage\" == --with-storage ]]", restore, StringComparison.Ordinal);
        Assert.Contains("deploy/compose/backups/", Read(".gitignore"), StringComparison.Ordinal);
    }
}
