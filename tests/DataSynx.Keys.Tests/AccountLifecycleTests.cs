using DataSynx.Core.Crypto;

namespace DataSynx.Keys.Tests;

/// <summary>Every row of docs/architecture/encryption.md §5 (account lifecycle).</summary>
public sealed class AccountLifecycleTests
{
    // Minimum production parameters keep the tests fast while exercising the real KDF.
    private static readonly Argon2idParameters Kdf = Argon2idParameters.Minimum;
    private const string Password = "correct horse battery staple";

    private static (NewAccount Account, NodeKey Child, byte[] WrappedChild) NewAccountWithData()
    {
        var account = AccountKeys.Create(Guid.CreateVersion7(), Password, Kdf);
        var (child, wrapped) = account.Keys.RootFolder.CreateChild(Guid.CreateVersion7(), NodeKind.Folder);
        return (account, child, wrapped);
    }

    private static void AssertCanReadChild(AccountKeys keys, NodeKey child, byte[] wrapped)
    {
        using var reopened = keys.RootFolder.UnwrapChild(child.NodeId, child.Kind, child.Generation, wrapped);
        Assert.True(reopened.Key.FixedTimeEquals(child.Key.Span));
    }

    [Fact]
    public void Sign_up_creates_keys_and_the_account_unlocks_with_the_password()
    {
        var (account, child, wrapped) = NewAccountWithData();
        using (account.Keys)
        using (account.RecoveryKey)
        using (account.PasswordKeys)
        using (child)
        {
            var m = account.Material;
            Assert.Equal(KeyWrap.WrappedSize, m.WrappedAmkByPassword.Length);
            Assert.Equal(KeyWrap.WrappedSize, m.WrappedAmkByRecovery.Length);
            Assert.Equal(32, m.IdentityAgreementPublicKey.Length);
            Assert.Equal(16, m.KdfSalt.Length);

            // A fresh device: derive from the password with the stored salt, then unlock.
            using var pk = PasswordKeys.Derive(Password, m.KdfSalt, m.KdfParameters);
            Assert.True(pk.AuthKey.FixedTimeEquals(account.PasswordKeys.AuthKey.Span));
            using var unlocked = AccountKeys.Unlock(m, pk);
            Assert.Equal(account.Keys.IdentityAgreement.PublicKey, unlocked.IdentityAgreement.PublicKey);
            Assert.Equal(account.Keys.IdentitySigning.PublicKey, unlocked.IdentitySigning.PublicKey);
            AssertCanReadChild(unlocked, child, wrapped);
        }
    }

    [Fact]
    public void New_device_is_approved_from_an_existing_device_without_the_password()
    {
        var (account, child, wrapped) = NewAccountWithData();
        using (account.Keys)
        using (account.RecoveryKey)
        using (account.PasswordKeys)
        using (child)
        using (var device = DeviceKeys.Generate())
        {
            var approval = account.Keys.ApproveDevice(device.Agreement.PublicKey);
            var amk = device.OpenApproval(account.Material.AccountId, approval);
            using var unlocked = AccountKeys.UnlockWithAmk(account.Material, amk);
            AssertCanReadChild(unlocked, child, wrapped);

            // Sealed to one device and account only.
            using var other = DeviceKeys.Generate();
            Assert.Throws<KeyUnwrapException>(() => other.OpenApproval(account.Material.AccountId, approval));
            Assert.Throws<KeyUnwrapException>(() => device.OpenApproval(Guid.CreateVersion7(), approval));
            approval[^1] ^= 1;
            Assert.Throws<KeyUnwrapException>(() => device.OpenApproval(account.Material.AccountId, approval));
        }
    }

    [Fact]
    public void Change_password_rewraps_without_touching_data()
    {
        var (account, child, wrapped) = NewAccountWithData();
        using (account.Keys)
        using (account.RecoveryKey)
        using (account.PasswordKeys)
        using (child)
        {
            var change = account.Keys.ChangePassword("a new, longer passphrase", Kdf);
            using (change.PasswordKeys)
            {
                Assert.False(change.PasswordKeys.AuthKey.FixedTimeEquals(account.PasswordKeys.AuthKey.Span));
                Assert.NotEqual(account.Material.KdfSalt, change.Material.KdfSalt);
                Assert.Equal(account.Material.WrappedRootFolderKey, change.Material.WrappedRootFolderKey); // data untouched

                using var oldPk = PasswordKeys.Derive(Password, change.Material.KdfSalt, Kdf);
                Assert.Throws<WrongPasswordException>(() => AccountKeys.Unlock(change.Material, oldPk));

                using var newPk = PasswordKeys.Derive("a new, longer passphrase", change.Material.KdfSalt, Kdf);
                using var unlocked = AccountKeys.Unlock(change.Material, newPk);
                AssertCanReadChild(unlocked, child, wrapped);

                // The recovery key still works after a password change.
                using var viaRecovery = AccountKeys.UnlockWithRecoveryKey(change.Material, account.RecoveryKey);
                AssertCanReadChild(viaRecovery, child, wrapped);
            }
        }
    }

    [Fact]
    public void Forgotten_password_is_recovered_with_the_recovery_key()
    {
        var (account, child, wrapped) = NewAccountWithData();
        using (account.Keys)
        using (account.PasswordKeys)
        using (child)
        {
            var words = account.RecoveryKey.ToWords();
            account.RecoveryKey.Dispose();

            using var typed = RecoveryKey.Parse(words);
            using var recovered = AccountKeys.UnlockWithRecoveryKey(account.Material, typed);
            AssertCanReadChild(recovered, child, wrapped);
            var reset = recovered.ChangePassword("brand new password", Kdf);
            using (reset.PasswordKeys)
            {
                using var pk = PasswordKeys.Derive("brand new password", reset.Material.KdfSalt, Kdf);
                using var unlocked = AccountKeys.Unlock(reset.Material, pk);
                AssertCanReadChild(unlocked, child, wrapped);
            }
        }
    }

    [Fact]
    public void Without_the_password_or_recovery_key_the_account_cannot_be_opened()
    {
        var (account, child, _) = NewAccountWithData();
        using (account.Keys)
        using (account.RecoveryKey)
        using (account.PasswordKeys)
        using (child)
        {
            using var wrongPk = PasswordKeys.Derive("wrong password", account.Material.KdfSalt, Kdf);
            Assert.Throws<WrongPasswordException>(() => AccountKeys.Unlock(account.Material, wrongPk));

            var other = AccountKeys.Create(Guid.CreateVersion7(), Password, Kdf);
            using (other.Keys)
            using (other.PasswordKeys)
            using (other.RecoveryKey)
            {
                Assert.Throws<WrongRecoveryKeyException>(() => AccountKeys.UnlockWithRecoveryKey(account.Material, other.RecoveryKey));
                // Same password on another account derives a different KEK (different salt).
                using var samePasswordOtherSalt = PasswordKeys.Derive(Password, other.Material.KdfSalt, Kdf);
                Assert.Throws<WrongPasswordException>(() => AccountKeys.Unlock(account.Material, samePasswordOtherSalt));
            }

            Assert.Throws<InvalidRecoveryKeyException>(() => RecoveryKey.Parse("not a recovery key"));
        }
    }

    [Fact]
    public void Regenerating_the_recovery_key_retires_the_old_one()
    {
        var (account, child, wrapped) = NewAccountWithData();
        using (account.Keys)
        using (account.RecoveryKey)
        using (account.PasswordKeys)
        using (child)
        {
            var (newKey, material) = account.Keys.RegenerateRecoveryKey();
            using (newKey)
            {
                Assert.Throws<WrongRecoveryKeyException>(() => AccountKeys.UnlockWithRecoveryKey(material, account.RecoveryKey));
                using var unlocked = AccountKeys.UnlockWithRecoveryKey(material, newKey);
                AssertCanReadChild(unlocked, child, wrapped);
            }
        }
    }

    [Fact]
    public void Revoking_a_device_rekeys_the_root_so_old_root_keys_are_useless()
    {
        var (account, child, wrapped) = NewAccountWithData();
        using (account.Keys)
        using (account.RecoveryKey)
        using (account.PasswordKeys)
        using (child)
        {
            // What a revoked device may have kept: the old root key.
            using var oldRoot = NodeKey.FromMaterial(account.Keys.RootFolder.NodeId, NodeKind.Folder, 0, SecretBytes.CopyOf(account.Keys.RootFolder.Key.Span));

            var material = account.Keys.RekeyRootFolder();
            Assert.Equal(1, material.RootFolderGeneration);
            var rewrapped = account.Keys.RootFolder.WrapChild(child);

            using var pk = PasswordKeys.Derive(Password, material.KdfSalt, Kdf);
            using var unlocked = AccountKeys.Unlock(material, pk);
            Assert.Equal(1, unlocked.RootFolder.Generation);
            AssertCanReadChild(unlocked, child, rewrapped);
            Assert.Throws<KeyUnwrapException>(() => oldRoot.UnwrapChild(child.NodeId, child.Kind, child.Generation, rewrapped));
        }
    }

    [Fact]
    public void Tampered_or_downgraded_material_is_rejected()
    {
        var (account, child, _) = NewAccountWithData();
        using (account.Keys)
        using (account.RecoveryKey)
        using (account.PasswordKeys)
        using (child)
        {
            var m = account.Material;
            using var pk = PasswordKeys.Derive(Password, m.KdfSalt, Kdf);

            // Swapping two wrapped keys fails: each is bound to its purpose.
            var swapped = m with { WrappedIdentityAgreementKey = m.WrappedIdentitySigningKey, WrappedIdentitySigningKey = m.WrappedIdentityAgreementKey };
            Assert.ThrowsAny<KeyUnwrapException>(() => AccountKeys.Unlock(swapped, pk));

            // Substituted public keys (e.g. by a malicious server) are detected.
            using var other = X25519KeyPair.Generate();
            Assert.ThrowsAny<KeyUnwrapException>(() => AccountKeys.Unlock(m with { IdentityAgreementPublicKey = other.PublicKey }, pk));

            // A server can't push weak KDF parameters (D-34).
            Assert.Throws<ArgumentOutOfRangeException>(() => (m with { KdfMemoryKiB = 1024 }).KdfParameters);
            Assert.Throws<ArgumentOutOfRangeException>(() => (m with { KdfIterations = 1 }).KdfParameters);
        }
    }
}
