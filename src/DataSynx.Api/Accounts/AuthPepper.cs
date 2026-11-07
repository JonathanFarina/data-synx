using DataSynx.Core.Crypto;
using DataSynx.Secrets;
using Npgsql;

namespace DataSynx.Api.Accounts;

/// <summary>
/// The server-side pepper for AuthKey verifiers (encryption.md §2): <c>verifier = HMAC-SHA256(pepper, AuthKey)</c>.
/// Generated once and stored envelope-encrypted under the master key (F-2.6), never in plain form. A database
/// leak alone can't be used to test password guesses.
/// </summary>
public sealed class AuthPepper(NpgsqlDataSource db, ServerSecretProtector protector) : IDisposable
{
    /// <summary>Pepper version recorded with each verifier (rotation would add "2", and so on).</summary>
    public const string CurrentId = "1";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private SecretBytes? _pepper;

    /// <summary>The verifier for <paramref name="authKey"/>.</summary>
    public async Task<byte[]> VerifierAsync(ReadOnlyMemory<byte> authKey, CancellationToken cancellationToken)
    {
        var pepper = await GetAsync(cancellationToken).ConfigureAwait(false);
        return HmacSha256.Compute(pepper, authKey.Span);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _pepper?.Dispose();
        _gate.Dispose();
    }

    private async Task<SecretBytes> GetAsync(CancellationToken ct)
    {
        if (_pepper is { } cached)
        {
            return cached;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_pepper is { } again)
            {
                return again;
            }

            // Create it if this is the first instance ever to need it. Concurrent instances race safely: one insert
            // wins and everyone reads the winner.
            using (var fresh = SecretBytes.Random(32))
            {
                var envelope = await protector.ProtectAsync(SecretPurposes.AuthPepper, fresh.Span.ToArray(), ct).ConfigureAwait(false);
                await using var insert = db.CreateCommand("INSERT INTO server_secrets (purpose, envelope) VALUES (@p, @e) ON CONFLICT (purpose) DO NOTHING");
                insert.Parameters.AddWithValue("p", SecretPurposes.AuthPepper);
                insert.Parameters.AddWithValue("e", envelope);
                await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using var select = db.CreateCommand("SELECT envelope FROM server_secrets WHERE purpose = @p");
            select.Parameters.AddWithValue("p", SecretPurposes.AuthPepper);
            var stored = (byte[])(await select.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
            _pepper = await protector.UnprotectAsync(SecretPurposes.AuthPepper, stored, ct).ConfigureAwait(false);
            return _pepper;
        }
        finally
        {
            _gate.Release();
        }
    }
}
