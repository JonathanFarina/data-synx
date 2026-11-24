using System.Text;
using System.Text.Json;
using DataSynx.Core.Crypto;
using DataSynx.Keys;

namespace DataSynx.Sync.Secrets;

/// <summary>
/// The agent's sign-in, minus its secrets: which server and account, which device, and the account's key material
/// (public keys and wrapped private keys, already encrypted). Kept in <c>session.json</c>.
/// </summary>
/// <param name="Server">The DataSynx server.</param>
/// <param name="AccountId">The account.</param>
/// <param name="DeviceId">This device's ID on the server.</param>
/// <param name="Email">The account's email (shown in the UI).</param>
/// <param name="KeyMaterial">The account's key material, as the server returned it.</param>
/// <param name="SignedInAt">When this device signed in.</param>
public sealed record AgentSession(Uri Server, Guid AccountId, Guid DeviceId, string Email, AccountKeyMaterial KeyMaterial, DateTimeOffset SignedInAt);

/// <summary>
/// The sign-in's secrets, kept only in the OS secret store: the account master key (so the agent unlocks after a restart
/// without a password), the device's private keys (device proof and approvals) and the refresh token. Disposing it
/// clears them from memory.
/// </summary>
public sealed class SessionSecrets(SecretBytes amk, SecretBytes deviceAgreementKey, SecretBytes deviceSigningKey, SecretBytes refreshToken) : IDisposable
{
    /// <summary>The account master key.</summary>
    public SecretBytes Amk { get; } = amk ?? throw new ArgumentNullException(nameof(amk));

    /// <summary>The device's X25519 private key.</summary>
    public SecretBytes DeviceAgreementKey { get; } = deviceAgreementKey ?? throw new ArgumentNullException(nameof(deviceAgreementKey));

    /// <summary>The device's Ed25519 private key.</summary>
    public SecretBytes DeviceSigningKey { get; } = deviceSigningKey ?? throw new ArgumentNullException(nameof(deviceSigningKey));

    /// <summary>The refresh token (UTF-8).</summary>
    public SecretBytes RefreshToken { get; } = refreshToken ?? throw new ArgumentNullException(nameof(refreshToken));

    /// <summary>The secrets of a fresh sign-in.</summary>
    public static SessionSecrets From(AccountKeys account, DeviceKeys device, string refreshToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(device);
        ArgumentException.ThrowIfNullOrEmpty(refreshToken);
        return new SessionSecrets(account.ExportAmk(), device.Agreement.ExportPrivateKey(), device.Signing.ExportPrivateKey(), SecretBytes.CopyOf(Encoding.UTF8.GetBytes(refreshToken)));
    }

    /// <summary>Unlocks the account's keys (takes no ownership of these secrets).</summary>
    /// <exception cref="KeyUnwrapException">The master key doesn't open this key material.</exception>
    public AccountKeys UnlockAccount(AccountKeyMaterial material) => AccountKeys.UnlockWithAmk(material, SecretBytes.CopyOf(Amk.Span));

    /// <summary>The device's key pairs.</summary>
    public DeviceKeys Device() => DeviceKeys.FromPrivateKeys(DeviceAgreementKey, DeviceSigningKey);

    /// <summary>The refresh token as text (keep it no longer than needed).</summary>
    public string RefreshTokenText() => Encoding.UTF8.GetString(RefreshToken.Span);

    /// <inheritdoc />
    public void Dispose()
    {
        Amk.Dispose();
        DeviceAgreementKey.Dispose();
        DeviceSigningKey.Dispose();
        RefreshToken.Dispose();
    }
}

/// <summary>
/// Persists the agent's sign-in across restarts (F-5.2): <see cref="AgentSession"/> in <c>session.json</c> in the agent's
/// data folder, <see cref="SessionSecrets"/> in the OS secret store, never on disk in the clear. Saving writes the
/// secrets first and the session file last (atomically), so a crash part-way leaves either the old sign-in or none; a
/// session file whose secrets are missing or unreadable counts as signed out and is cleaned up.
/// </summary>
public sealed class SessionStore(string directory, ISecretStore secrets)
{
    private const string AmkName = "amk";
    private const string DeviceAgreementName = "device-agreement";
    private const string DeviceSigningName = "device-signing";
    private const string RefreshTokenName = "refresh-token";
    private const int Format = 1;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private string SessionPath => Path.Combine(directory, "session.json");

    // The IDs (not secrets) of the links whose secrets are in the store, so signing out can remove them all.
    private string LinksPath => Path.Combine(directory, "links.json");

    private static string LinkName(Guid linkId) => $"link-{linkId:N}";

    /// <summary>Keeps a public link's URL fragment (its secret) in the secret store, until the link ends or this device signs out.</summary>
    public void SaveLinkFragment(Guid linkId, string fragment)
    {
        ArgumentException.ThrowIfNullOrEmpty(fragment);
        var bytes = Encoding.UTF8.GetBytes(fragment);
        try
        {
            using var secret = SecretBytes.CopyOf(bytes);
            secrets.Store(LinkName(linkId), secret);
        }
        finally
        {
            Array.Clear(bytes);
        }

        var ids = LinkIds();
        if (ids.Add(linkId))
        {
            WriteLinkIds(ids);
        }
    }

    /// <summary>A link's URL fragment, or null if this device doesn't have it.</summary>
    public string? LinkFragment(Guid linkId)
    {
        try
        {
            using var secret = secrets.Read(LinkName(linkId));
            return secret is null ? null : Encoding.UTF8.GetString(secret.Span);
        }
        catch (SecretStoreException)
        {
            return null;
        }
    }

    /// <summary>Forgets a link's secret (it was revoked or taken down).</summary>
    public void RemoveLink(Guid linkId)
    {
        secrets.Remove(LinkName(linkId));
        var ids = LinkIds();
        if (ids.Remove(linkId))
        {
            WriteLinkIds(ids);
        }
    }

    private HashSet<Guid> LinkIds()
    {
        try
        {
            return JsonSerializer.Deserialize<HashSet<Guid>>(File.ReadAllBytes(LinksPath), Json) ?? [];
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return [];
        }
    }

    private void WriteLinkIds(HashSet<Guid> ids)
    {
        Directory.CreateDirectory(directory);
        var temp = LinksPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(ids, Json));
        File.Move(temp, LinksPath, overwrite: true);
    }

    /// <summary>Saves a sign-in, replacing any earlier one.</summary>
    public void Save(AgentSession session, SessionSecrets sessionSecrets)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(sessionSecrets);
        secrets.Store(AmkName, sessionSecrets.Amk);
        secrets.Store(DeviceAgreementName, sessionSecrets.DeviceAgreementKey);
        secrets.Store(DeviceSigningName, sessionSecrets.DeviceSigningKey);
        secrets.Store(RefreshTokenName, sessionSecrets.RefreshToken);
        Directory.CreateDirectory(directory);
        var temp = SessionPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(new SessionFile(Format, session), Json));
        File.Move(temp, SessionPath, overwrite: true);
    }

    /// <summary>The saved sign-in and its secrets, or null if signed out (or the saved sign-in is incomplete).</summary>
    public (AgentSession Session, SessionSecrets Secrets)? Load()
    {
        AgentSession session;
        try
        {
            var file = JsonSerializer.Deserialize<SessionFile>(File.ReadAllBytes(SessionPath), Json);
            if (file is not { Format: Format, Session: not null })
            {
                Clear();
                return null;
            }

            session = file.Session;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (JsonException)
        {
            Clear();
            return null;
        }

        SecretBytes? amk = null, agreement = null, signing = null, token = null;
        try
        {
            amk = secrets.Read(AmkName);
            agreement = secrets.Read(DeviceAgreementName);
            signing = secrets.Read(DeviceSigningName);
            token = secrets.Read(RefreshTokenName);
        }
        catch (SecretStoreException)
        {
            // Damaged, or not openable by this user: as good as missing.
        }

        if (amk is null || agreement is null || signing is null || token is null)
        {
            amk?.Dispose();
            agreement?.Dispose();
            signing?.Dispose();
            token?.Dispose();
            Clear();
            return null;
        }

        return (session, new SessionSecrets(amk, agreement, signing, token));
    }

    /// <summary>Replaces the refresh token after a refresh (refresh tokens are single use).</summary>
    public void UpdateRefreshToken(string refreshToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(refreshToken);
        using var token = SecretBytes.CopyOf(Encoding.UTF8.GetBytes(refreshToken));
        secrets.Store(RefreshTokenName, token);
    }

    /// <summary>Signs out on this device: removes the session file and every secret.</summary>
    public void Clear()
    {
        try
        {
            File.Delete(SessionPath);
        }
        catch (DirectoryNotFoundException)
        {
        }

        secrets.Remove(RefreshTokenName);
        secrets.Remove(AmkName);
        secrets.Remove(DeviceAgreementName);
        secrets.Remove(DeviceSigningName);
        foreach (var id in LinkIds())
        {
            secrets.Remove(LinkName(id));
        }

        try
        {
            File.Delete(LinksPath);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    private sealed record SessionFile(int Format, AgentSession Session);
}
