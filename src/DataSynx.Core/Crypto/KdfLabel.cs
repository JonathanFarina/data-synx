using System.Text;
using System.Text.RegularExpressions;

namespace DataSynx.Core.Crypto;

/// <summary>
/// A versioned, single-purpose key-derivation label (HKDF <c>info</c>), e.g. <c>dsx/kek/v1</c>.
/// Every label used anywhere is declared in <see cref="KdfLabels"/> and must be unique (GUARDRAILS G1.5).
/// </summary>
public readonly partial record struct KdfLabel
{
    /// <summary>Creates a label; it must match <c>dsx/&lt;segment&gt;[/&lt;segment&gt;…]/v&lt;n&gt;</c>.</summary>
    public KdfLabel(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!Format().IsMatch(value))
        {
            throw new ArgumentException($"KDF label '{value}' must look like 'dsx/purpose/v1'.", nameof(value));
        }

        Value = value;
    }

    /// <summary>The label text.</summary>
    public string Value { get; }

    /// <summary>
    /// HKDF info bytes: <c>UTF-8(label)</c>, or <c>UTF-8(label) ‖ 0x00 ‖ context</c> when a context
    /// (e.g. a chunk ID) is supplied. The 0x00 separator can't occur in a label, so encodings are unambiguous.
    /// </summary>
    public byte[] ToInfo(ReadOnlySpan<byte> context = default)
    {
        var label = Encoding.UTF8.GetBytes(Value);
        if (context.IsEmpty)
        {
            return label;
        }

        var info = new byte[label.Length + 1 + context.Length];
        label.CopyTo(info, 0);
        context.CopyTo(info.AsSpan(label.Length + 1));
        return info;
    }

    /// <inheritdoc />
    public override string ToString() => Value;

    [GeneratedRegex(@"^dsx(/[a-z0-9]+(-[a-z0-9]+)*)+/v[1-9][0-9]*$")]
    private static partial Regex Format();
}

/// <summary>
/// The registry of every KDF label (docs/architecture/encryption.md). Adding a purpose means adding a
/// label here; a test enforces that labels are unique.
/// </summary>
public static class KdfLabels
{
    /// <summary>AuthKey sent to the server at login (from the Argon2id-stretched password).</summary>
    public static readonly KdfLabel Auth = new("dsx/auth/v1");

    /// <summary>Password KEK that wraps the AMK; never leaves the device.</summary>
    public static readonly KdfLabel PasswordKek = new("dsx/kek/v1");

    /// <summary>Recovery-key KEK that wraps the AMK.</summary>
    public static readonly KdfLabel RecoveryKek = new("dsx/rkek/v1");

    /// <summary>Per-file content key root (from a file key).</summary>
    public static readonly KdfLabel FileContent = new("dsx/file/content/v1");

    /// <summary>Per-file keyed-BLAKE3 chunk-ID key (from a file key).</summary>
    public static readonly KdfLabel FileChunkId = new("dsx/file/chunk-id/v1");

    /// <summary>Per-file manifest encryption key (from a file key).</summary>
    public static readonly KdfLabel FileManifest = new("dsx/file/manifest/v1");

    /// <summary>Per-file version MAC key (from a file key).</summary>
    public static readonly KdfLabel FileVersionMac = new("dsx/file/version-mac/v1");

    /// <summary>Per-chunk key: info is this label ‖ 0x00 ‖ chunk ID (from the file content key).</summary>
    public static readonly KdfLabel Chunk = new("dsx/chunk/v1");

    /// <summary>Key encrypting a folder's children's names (from the folder key).</summary>
    public static readonly KdfLabel FolderName = new("dsx/folder/name/v1");

    /// <summary>Key for the name-uniqueness HMAC of a folder's children (from the folder key).</summary>
    public static readonly KdfLabel FolderNameIndex = new("dsx/folder/name-index/v1");

    /// <summary>Key sealing a share grant to a recipient (from X25519).</summary>
    public static readonly KdfLabel ShareSeal = new("dsx/share/seal/v1");

    /// <summary>Key approving a new device (AMK sealed to the device's X25519 key).</summary>
    public static readonly KdfLabel DeviceApproval = new("dsx/device/approval/v1");

    /// <summary>Device-name sealing key (from the account master key).</summary>
    public static readonly KdfLabel DeviceName = new("dsx/device/name/v1");

    /// <summary>Public-link key-encryption key (from the link secret).</summary>
    public static readonly KdfLabel LinkKek = new("dsx/link/kek/v1");

    /// <summary>Public-link authenticator presented to the server (from the link secret).</summary>
    public static readonly KdfLabel LinkAuth = new("dsx/link/auth/v1");

    /// <summary>Combines a link secret with a link password's Argon2id output.</summary>
    public static readonly KdfLabel LinkPassword = new("dsx/link/password/v1");

    /// <summary>Key sealing a public link's metadata: the linked item's kind and name (F-6.7).</summary>
    public static readonly KdfLabel LinkMeta = new("dsx/link/meta/v1");

    /// <summary>Server-side: envelope key for admin-entered store credentials (from the server master key).</summary>
    public static readonly KdfLabel ServerStoreCredentials = new("dsx/server/store-credentials/v1");

    /// <summary>All registered labels.</summary>
    public static IReadOnlyList<KdfLabel> All { get; } =
    [
        Auth, PasswordKek, RecoveryKek, FileContent, FileChunkId, FileManifest, FileVersionMac, Chunk,
        FolderName, FolderNameIndex, ShareSeal, DeviceApproval, DeviceName, LinkKek, LinkAuth, LinkPassword, LinkMeta, ServerStoreCredentials,
    ];
}
