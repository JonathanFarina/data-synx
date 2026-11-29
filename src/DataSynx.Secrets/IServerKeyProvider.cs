using DataSynx.Core.Crypto;

namespace DataSynx.Secrets;

/// <summary>A data key wrapped by a master key.</summary>
/// <param name="KeyId">Which master key (version) wrapped it.</param>
/// <param name="Ciphertext">The wrapped key (provider-specific format).</param>
public sealed record WrappedDataKey(string KeyId, byte[] Ciphertext);

/// <summary>
/// The server's master key(s). Only wraps and unwraps data keys: secrets themselves are encrypted with a
/// fresh data key each (<see cref="ServerSecretProtector"/>), so a KMS-backed provider never sees them and
/// rotation only re-wraps 32-byte keys. Implementations: the local keyring (file, environment or a Kubernetes
/// secret), <see cref="TransitKeyProvider"/> (Vault / OpenBao), and the cloud KMS adapters (F-2.10), each in its own
/// <c>DataSynx.Secrets.Adapters.*</c> assembly (GUARDRAILS G3.6): AWS KMS, Azure Key Vault and Google Cloud KMS.
/// </summary>
public interface IServerKeyProvider
{
    /// <summary>Provider name recorded in every envelope (e.g. <c>local</c>). Envelopes from another provider are refused.</summary>
    string Name { get; }

    /// <summary>The master key new data keys are wrapped with. KMS adapters know it after <see cref="InitializeAsync"/>.</summary>
    /// <exception cref="InvalidOperationException">A KMS adapter that hasn't been initialised.</exception>
    string ActiveKeyId { get; }

    /// <summary>
    /// Connects and resolves the active key (for example an AWS alias to its key ARN, or an Azure key to its current
    /// version). Called once at host start-up, before any wrap; a failure stops the host.
    /// </summary>
    ValueTask InitializeAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <summary>Whether a data key wrapped under <paramref name="keyId"/> is this provider's to unwrap.</summary>
    bool Owns(string keyId) => true;

    /// <summary>Wraps <paramref name="dataKey"/> with the active master key, bound to <paramref name="context"/>.</summary>
    ValueTask<WrappedDataKey> WrapAsync(SecretBytes dataKey, string context, CancellationToken cancellationToken);

    /// <summary>Unwraps a data key; <paramref name="context"/> must match the one used to wrap it.</summary>
    /// <exception cref="ServerSecretException">Unknown master key, wrong context or tampered.</exception>
    ValueTask<SecretBytes> UnwrapAsync(WrappedDataKey wrapped, string context, CancellationToken cancellationToken);
}

/// <summary>A server secret couldn't be opened. Messages never include secret material.</summary>
public sealed class ServerSecretException : Exception
{
    /// <summary>Creates the exception.</summary>
    public ServerSecretException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception.</summary>
    public ServerSecretException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Creates the exception.</summary>
    public ServerSecretException()
    {
    }
}
