using System.Text;
using NSec.Cryptography;

namespace DataSynx.Core.Crypto;

/// <summary>
/// Argon2id cost parameters. Parallelism is fixed at 1 (libsodium). Costs below
/// <see cref="Minimum"/> are refused, so a malicious server can't push a weak setting to clients
/// at login (docs/architecture/encryption.md §2).
/// </summary>
public sealed record Argon2idParameters
{
    /// <summary>DataSynx v1 default: 128 MiB, 3 passes.</summary>
    public static Argon2idParameters Default { get; } = new(128 * 1024, 3);

    /// <summary>Lowest accepted cost: 64 MiB, 2 passes (above OWASP's 19 MiB / 2 for parallelism 1).</summary>
    public static Argon2idParameters Minimum { get; } = new(64 * 1024, 2);

    /// <summary>Creates validated parameters.</summary>
    /// <param name="memoryKiB">Memory in KiB: 64 MiB to 1 GiB.</param>
    /// <param name="iterations">Passes: 2 to 10.</param>
    public Argon2idParameters(int memoryKiB, int iterations)
        : this(memoryKiB, iterations, enforceLimits: true)
    {
    }

    private Argon2idParameters(int memoryKiB, int iterations, bool enforceLimits)
    {
        if (enforceLimits)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(memoryKiB, 64 * 1024);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(memoryKiB, 1024 * 1024);
            ArgumentOutOfRangeException.ThrowIfLessThan(iterations, 2);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(iterations, 10);
        }

        MemoryKiB = memoryKiB;
        Iterations = iterations;
    }

    /// <summary>Memory cost in KiB.</summary>
    public int MemoryKiB { get; }

    /// <summary>Number of passes.</summary>
    public int Iterations { get; }

    /// <summary>Parallelism: always 1 (libsodium's Argon2id).</summary>
    public const int Parallelism = 1;

    /// <summary>Unvalidated parameters: known-answer tests only.</summary>
    internal static Argon2idParameters ForTesting(int memoryKiB, int iterations) => new(memoryKiB, iterations, enforceLimits: false);
}

/// <summary>Argon2id password stretching (RFC 9106) via libsodium.</summary>
public static class Argon2id
{
    /// <summary>Salt size in bytes.</summary>
    public const int SaltSize = 16;

    /// <summary>Stretches a password into <paramref name="length"/> bytes of key material.</summary>
    /// <param name="password">The password; normalised to Unicode NFC, then UTF-8 encoded.</param>
    /// <param name="salt">16-byte per-account random salt.</param>
    /// <param name="parameters">Cost parameters.</param>
    /// <param name="length">Output length (default 64: split by HKDF into AuthKey and KEK).</param>
    public static SecretBytes DeriveKey(string password, ReadOnlySpan<byte> salt, Argon2idParameters parameters, int length = 64)
    {
        ArgumentNullException.ThrowIfNull(password);
        var bytes = Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormC));
        using var secretPassword = SecretBytes.CopyOf(bytes);
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
        return DeriveKey(secretPassword.Span, salt, parameters, length);
    }

    /// <summary>Stretches raw password bytes (already normalised) into key material.</summary>
    internal static SecretBytes DeriveKey(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, Argon2idParameters parameters, int length)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        if (salt.Length != SaltSize)
        {
            throw new ArgumentException($"Argon2id salt must be {SaltSize} bytes.", nameof(salt));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(length, 16);
        var algorithm = PasswordBasedKeyDerivationAlgorithm.Argon2id(new Argon2Parameters
        {
            DegreeOfParallelism = Argon2idParameters.Parallelism,
            MemorySize = parameters.MemoryKiB,
            NumberOfPasses = parameters.Iterations,
        });
        var output = new SecretBytes(length);
        algorithm.DeriveBytes(password, salt, output.WritableSpan);
        return output;
    }
}
