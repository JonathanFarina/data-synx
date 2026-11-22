using DataSynx.Core.Crypto;

namespace DataSynx.Keys;

/// <summary>
/// What the server stores for an account's keys: public keys and wrapped (encrypted) private keys
/// only. None of it can be opened without the password, the recovery key or an approved device.
/// </summary>
public sealed record AccountKeyMaterial
{
    /// <summary>Account ID (client-generated UUIDv7 at sign-up; bound into every wrapping context).</summary>
    public required Guid AccountId { get; init; }

    /// <summary>Argon2id salt.</summary>
    public required byte[] KdfSalt { get; init; }

    /// <summary>Argon2id memory cost (KiB).</summary>
    public required int KdfMemoryKiB { get; init; }

    /// <summary>Argon2id passes.</summary>
    public required int KdfIterations { get; init; }

    /// <summary>AMK wrapped by the password KEK.</summary>
    public required byte[] WrappedAmkByPassword { get; init; }

    /// <summary>AMK wrapped by the recovery KEK.</summary>
    public required byte[] WrappedAmkByRecovery { get; init; }

    /// <summary>Identity X25519 public key (published for sharing).</summary>
    public required byte[] IdentityAgreementPublicKey { get; init; }

    /// <summary>Identity Ed25519 public key (published for verifying grants and versions).</summary>
    public required byte[] IdentitySigningPublicKey { get; init; }

    /// <summary>Identity X25519 private key wrapped by the AMK.</summary>
    public required byte[] WrappedIdentityAgreementKey { get; init; }

    /// <summary>Identity Ed25519 private key wrapped by the AMK.</summary>
    public required byte[] WrappedIdentitySigningKey { get; init; }

    /// <summary>The account's root folder node ID.</summary>
    public required Guid RootFolderId { get; init; }

    /// <summary>Root folder key generation.</summary>
    public required byte RootFolderGeneration { get; init; }

    /// <summary>Root folder key wrapped by the AMK.</summary>
    public required byte[] WrappedRootFolderKey { get; init; }

    /// <summary>The KDF parameters as a validated value (rejects downgraded parameters, D-34).</summary>
    public Argon2idParameters KdfParameters => new(KdfMemoryKiB, KdfIterations);
}

/// <summary>Result of creating an account on the device.</summary>
public sealed record NewAccount(AccountKeys Keys, AccountKeyMaterial Material, RecoveryKey RecoveryKey, PasswordKeys PasswordKeys);

/// <summary>Result of a password change: new material to upload and the new AuthKey.</summary>
public sealed record PasswordChange(AccountKeyMaterial Material, PasswordKeys PasswordKeys);

/// <summary>
/// An unlocked account's keys, held only on the device: AMK, identity key pairs and root folder key
/// (encryption.md §2 and §5). Dispose when signing out.
/// </summary>
public sealed class AccountKeys : IDisposable
{
    private readonly SecretBytes _amk;

    private AccountKeys(AccountKeyMaterial material, SecretBytes amk, X25519KeyPair agreement, Ed25519KeyPair signing, NodeKey root)
    {
        Material = material;
        _amk = amk;
        IdentityAgreement = agreement;
        IdentitySigning = signing;
        RootFolder = root;
    }

    /// <summary>The account ID.</summary>
    public Guid AccountId => Material.AccountId;

    /// <summary>The current key material (as stored on the server).</summary>
    public AccountKeyMaterial Material { get; private set; }

    /// <summary>Identity key agreement pair (receiving shares).</summary>
    public X25519KeyPair IdentityAgreement { get; }

    /// <summary>Identity signing pair (share grants, version authorship).</summary>
    public Ed25519KeyPair IdentitySigning { get; }

    /// <summary>Root folder key.</summary>
    public NodeKey RootFolder { get; private set; }

    /// <summary>
    /// Sign-up: creates the AMK, recovery key, identity keys and root folder key on this device.
    /// Upload <see cref="NewAccount.Material"/> and the AuthKey; show the recovery key to the user once.
    /// </summary>
    public static NewAccount Create(Guid accountId, string password, Argon2idParameters? kdf = null)
    {
        var parameters = kdf ?? Argon2idParameters.Default;
        var salt = PasswordKeys.NewSalt();
        var passwordKeys = PasswordKeys.Derive(password, salt, parameters);
        var recovery = RecoveryKey.Generate();
        var amk = SecretBytes.Random(32);
        var agreement = X25519KeyPair.Generate();
        var signing = Ed25519KeyPair.Generate();
        var root = NodeKey.Create(Guid.CreateVersion7(), NodeKind.Folder);

        using var recoveryKek = recovery.DeriveKek(accountId);
        using var agreementPrivate = agreement.ExportPrivateKey();
        using var signingPrivate = signing.ExportPrivateKey();
        var material = new AccountKeyMaterial
        {
            AccountId = accountId,
            KdfSalt = salt,
            KdfMemoryKiB = parameters.MemoryKiB,
            KdfIterations = parameters.Iterations,
            WrappedAmkByPassword = KeyWrap.Wrap(passwordKeys.Kek, amk, WrapPurpose.AmkByPassword, accountId, 0, accountId),
            WrappedAmkByRecovery = KeyWrap.Wrap(recoveryKek, amk, WrapPurpose.AmkByRecovery, accountId, 0, accountId),
            IdentityAgreementPublicKey = agreement.PublicKey,
            IdentitySigningPublicKey = signing.PublicKey,
            WrappedIdentityAgreementKey = KeyWrap.Wrap(amk, agreementPrivate, WrapPurpose.IdentityAgreementByAmk, accountId, 0, accountId),
            WrappedIdentitySigningKey = KeyWrap.Wrap(amk, signingPrivate, WrapPurpose.IdentitySigningByAmk, accountId, 0, accountId),
            RootFolderId = root.NodeId,
            RootFolderGeneration = root.Generation,
            WrappedRootFolderKey = KeyWrap.Wrap(amk, root.Key, WrapPurpose.RootFolderByAmk, root.NodeId, root.Generation, accountId),
        };
        return new NewAccount(new AccountKeys(material, amk, agreement, signing, root), material, recovery, passwordKeys);
    }

    /// <summary>Unlocks with keys derived from the password (login).</summary>
    /// <exception cref="WrongPasswordException">The password is wrong.</exception>
    public static AccountKeys Unlock(AccountKeyMaterial material, PasswordKeys passwordKeys)
    {
        ArgumentNullException.ThrowIfNull(material);
        ArgumentNullException.ThrowIfNull(passwordKeys);
        SecretBytes amk;
        try
        {
            amk = KeyWrap.Unwrap(passwordKeys.Kek, material.WrappedAmkByPassword, WrapPurpose.AmkByPassword, material.AccountId, 0, material.AccountId);
        }
        catch (KeyUnwrapException ex)
        {
            throw new WrongPasswordException("The password is incorrect.", ex);
        }

        return UnlockWithAmk(material, amk);
    }

    /// <summary>Unlocks with the recovery key (forgotten password).</summary>
    /// <exception cref="WrongRecoveryKeyException">The recovery key belongs to a different account or is out of date.</exception>
    public static AccountKeys UnlockWithRecoveryKey(AccountKeyMaterial material, RecoveryKey recoveryKey)
    {
        ArgumentNullException.ThrowIfNull(material);
        ArgumentNullException.ThrowIfNull(recoveryKey);
        using var kek = recoveryKey.DeriveKek(material.AccountId);
        SecretBytes amk;
        try
        {
            amk = KeyWrap.Unwrap(kek, material.WrappedAmkByRecovery, WrapPurpose.AmkByRecovery, material.AccountId, 0, material.AccountId);
        }
        catch (KeyUnwrapException ex)
        {
            throw new WrongRecoveryKeyException("The recovery key does not belong to this account.", ex);
        }

        return UnlockWithAmk(material, amk);
    }

    /// <summary>Unlocks with an AMK received through device approval. Takes ownership of <paramref name="amk"/>.</summary>
    public static AccountKeys UnlockWithAmk(AccountKeyMaterial material, SecretBytes amk)
    {
        ArgumentNullException.ThrowIfNull(material);
        ArgumentNullException.ThrowIfNull(amk);
        try
        {
            var id = material.AccountId;
            using var agreementPrivate = KeyWrap.Unwrap(amk, material.WrappedIdentityAgreementKey, WrapPurpose.IdentityAgreementByAmk, id, 0, id);
            using var signingPrivate = KeyWrap.Unwrap(amk, material.WrappedIdentitySigningKey, WrapPurpose.IdentitySigningByAmk, id, 0, id);
            var rootKey = KeyWrap.Unwrap(amk, material.WrappedRootFolderKey, WrapPurpose.RootFolderByAmk, material.RootFolderId, material.RootFolderGeneration, id);
            var agreement = X25519KeyPair.FromPrivateKey(agreementPrivate);
            var signing = Ed25519KeyPair.FromPrivateKey(signingPrivate);
            if (!agreement.PublicKey.AsSpan().SequenceEqual(material.IdentityAgreementPublicKey) ||
                !signing.PublicKey.AsSpan().SequenceEqual(material.IdentitySigningPublicKey))
            {
                agreement.Dispose();
                signing.Dispose();
                rootKey.Dispose();
                throw new KeyUnwrapException("Published identity keys don't match the account's private keys.");
            }

            var root = NodeKey.FromMaterial(material.RootFolderId, NodeKind.Folder, material.RootFolderGeneration, rootKey);
            return new AccountKeys(material, amk, agreement, signing, root);
        }
        catch
        {
            amk.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Changes the password: re-wraps the AMK under a new password KEK with a new salt. No data or
    /// shares are re-encrypted (encryption.md §5).
    /// </summary>
    public PasswordChange ChangePassword(string newPassword, Argon2idParameters? kdf = null)
    {
        var parameters = kdf ?? Argon2idParameters.Default;
        var salt = PasswordKeys.NewSalt();
        var passwordKeys = PasswordKeys.Derive(newPassword, salt, parameters);
        Material = Material with
        {
            KdfSalt = salt,
            KdfMemoryKiB = parameters.MemoryKiB,
            KdfIterations = parameters.Iterations,
            WrappedAmkByPassword = KeyWrap.Wrap(passwordKeys.Kek, _amk, WrapPurpose.AmkByPassword, AccountId, 0, AccountId),
        };
        return new PasswordChange(Material, passwordKeys);
    }

    /// <summary>Replaces the recovery key (the old one stops working once the new material is uploaded).</summary>
    public (RecoveryKey RecoveryKey, AccountKeyMaterial Material) RegenerateRecoveryKey()
    {
        var recovery = RecoveryKey.Generate();
        using var kek = recovery.DeriveKek(AccountId);
        Material = Material with { WrappedAmkByRecovery = KeyWrap.Wrap(kek, _amk, WrapPurpose.AmkByRecovery, AccountId, 0, AccountId) };
        return (recovery, Material);
    }

    /// <summary>
    /// A copy of the AMK, for the device's OS keychain only (so the agent can unlock with <see cref="UnlockWithAmk"/>
    /// after a restart without asking for the password). The caller disposes it.
    /// </summary>
    public SecretBytes ExportAmk() => SecretBytes.CopyOf(_amk.Span);

    /// <summary>Seals the AMK to a new device's X25519 public key (device approval without a password).</summary>
    public byte[] ApproveDevice(ReadOnlySpan<byte> devicePublicKey) => DeviceApproval.Seal(_amk, AccountId, devicePublicKey);

    /// <summary>Seals a device's name so only this account's devices can read it (<see cref="DeviceNames"/>).</summary>
    public byte[] SealDeviceName(Guid deviceId, string name) => DeviceNames.Seal(_amk, AccountId, deviceId, name);

    /// <summary>Opens a device's sealed name; null for a device that hasn't named itself yet (<see cref="DeviceNames.Pending"/>).</summary>
    /// <exception cref="InvalidDataException">Not sealed for this account and device, or tampered.</exception>
    public string? OpenDeviceName(Guid deviceId, ReadOnlySpan<byte> sealedName) => DeviceNames.Open(_amk, AccountId, deviceId, sealedName);

    /// <summary>
    /// Re-keys the root folder (e.g. after revoking a device): a new root key one generation later,
    /// wrapped by the AMK. The caller re-wraps the root's direct children with <see cref="NodeKey.WrapChild"/>.
    /// </summary>
    public AccountKeyMaterial RekeyRootFolder()
    {
        var newRoot = RootFolder.Rekey();
        Material = Material with
        {
            RootFolderGeneration = newRoot.Generation,
            WrappedRootFolderKey = KeyWrap.Wrap(_amk, newRoot.Key, WrapPurpose.RootFolderByAmk, newRoot.NodeId, newRoot.Generation, AccountId),
        };
        var old = RootFolder;
        RootFolder = newRoot;
        old.Dispose();
        return Material;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _amk.Dispose();
        IdentityAgreement.Dispose();
        IdentitySigning.Dispose();
        RootFolder.Dispose();
    }
}
