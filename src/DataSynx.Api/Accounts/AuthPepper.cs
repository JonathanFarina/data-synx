using DataSynx.Core.Crypto;
using DataSynx.Secrets;

namespace DataSynx.Api.Accounts;

/// <summary>
/// The server-side pepper for AuthKey verifiers (encryption.md §2): <c>verifier = HMAC-SHA256(pepper, AuthKey)</c>.
/// A server secret (<see cref="ServerSecretStore"/>), so a database leak alone can't be used to test password guesses.
/// </summary>
public sealed class AuthPepper(ServerSecretStore secrets)
{
    /// <summary>Pepper version recorded with each verifier (rotation would add "2", and so on).</summary>
    public const string CurrentId = "1";

    /// <summary>The verifier for <paramref name="authKey"/>.</summary>
    public async Task<byte[]> VerifierAsync(ReadOnlyMemory<byte> authKey, CancellationToken cancellationToken)
    {
        var pepper = await secrets.GetOrCreateAsync(SecretPurposes.AuthPepper, 32, cancellationToken).ConfigureAwait(false);
        return HmacSha256.Compute(pepper, authKey.Span);
    }
}
