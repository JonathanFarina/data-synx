using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;

namespace DataSynx.Keys.Tests;

/// <summary>Names and versions through the real key tree: account → folders → file (F-1.9).</summary>
public sealed class NamesAndVersionsCompositionTests
{
    [Fact]
    public void Names_follow_their_folder_and_moves_re_encrypt_only_the_name()
    {
        using var root = NodeKey.Create(Guid.CreateVersion7(), NodeKind.Folder);
        var (docs, _) = root.CreateChild(Guid.CreateVersion7(), NodeKind.Folder);
        var (archive, _) = root.CreateChild(Guid.CreateVersion7(), NodeKind.Folder);
        var (file, _) = docs.CreateChild(Guid.CreateVersion7(), NodeKind.File);
        using (docs)
        using (archive)
        using (file)
        using (var docsKeys = docs.DeriveFolderKeys())
        using (var archiveKeys = archive.DeriveFolderKeys())
        {
            var inDocs = docsKeys.SealName(file.NodeId, docs.NodeId, "Q3 forecast.xlsx");
            Assert.Equal("Q3 forecast.xlsx", docsKeys.OpenName(file.NodeId, docs.NodeId, inDocs));

            // Another folder's keys can't read it, and the server can't relabel it as being in another folder.
            Assert.Throws<InvalidDataException>(() => archiveKeys.OpenName(file.NodeId, docs.NodeId, inDocs));
            Assert.Throws<InvalidDataException>(() => docsKeys.OpenName(file.NodeId, archive.NodeId, inDocs));

            // Move docs/file → archive/file: re-wrap the key and re-encrypt the name; nothing else changes.
            var rewrapped = archive.WrapChild(file);
            var inArchive = archiveKeys.SealName(file.NodeId, archive.NodeId, "Q3 forecast.xlsx");
            using var unwrapped = archive.UnwrapChild(file.NodeId, NodeKind.File, file.Generation, rewrapped);
            Assert.Equal("Q3 forecast.xlsx", archiveKeys.OpenName(file.NodeId, archive.NodeId, inArchive));

            // Uniqueness index is per folder (different keys) and case-insensitive within one.
            Assert.Equal(docsKeys.NameIndex("Q3 FORECAST.XLSX"), docsKeys.NameIndex("q3 forecast.xlsx"));
            Assert.NotEqual(docsKeys.NameIndex("q3 forecast.xlsx"), archiveKeys.NameIndex("q3 forecast.xlsx"));
        }
    }

    [Fact]
    public void Versions_are_signed_with_the_account_identity_key()
    {
        var created = AccountKeys.Create(Guid.CreateVersion7(), "correct horse battery staple", Argon2idParameters.Minimum);
        using var account = created.Keys;
        var (file, _) = account.RootFolder.CreateChild(Guid.CreateVersion7(), NodeKind.File);
        using (file)
        using (var keys = file.DeriveFileKeys())
        {
            var fields = new VersionFields(file.NodeId, Guid.CreateVersion7(), VersionIntegrity.ManifestHash([1, 2, 3]), null, account.AccountId);
            var seal = keys.SealVersion(account.IdentitySigning, fields);

            // Another device (or a share recipient with the file key) verifies against the published key.
            keys.VerifyVersion(created.Material.IdentitySigningPublicKey, fields, seal);

            // The server, without file keys, can still check authorship.
            VersionIntegrity.VerifySignature(created.Material.IdentitySigningPublicKey, fields, seal.Signature);

            // A copy shares the file key, but its versions are bound to the copy's node ID.
            using var copy = file.CopyAs(Guid.CreateVersion7());
            using var copyKeys = copy.DeriveFileKeys();
            Assert.Throws<InvalidDataException>(() => copyKeys.VerifyVersion(created.Material.IdentitySigningPublicKey, fields with { NodeId = copy.NodeId }, seal));
        }
    }
}
