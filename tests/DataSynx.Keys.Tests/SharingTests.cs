using System.Text.Json;
using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;

namespace DataSynx.Keys.Tests;

public sealed class SharingTests
{
    private static readonly JsonElement G = Golden.Load("sharing-v1.json");
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeMilliseconds(1762424460000);

    private static ShareGrant GrantFromJson(JsonElement g) => new(
        Guid.Parse(g.Str("shareId")), Guid.Parse(g.Str("nodeId")), g.GetProperty("folder").GetBoolean(), (byte)g.GetProperty("generation").GetInt32(),
        (ShareRole)g.GetProperty("role").GetInt32(), g.GetProperty("canReshare").GetBoolean(), Guid.Parse(g.Str("granter")), Guid.Parse(g.Str("recipient")),
        G.Hex("recipientFingerprint"), DateTimeOffset.FromUnixTimeMilliseconds(g.GetProperty("createdAt").GetInt64()),
        g.GetProperty("expiresAt").ValueKind == JsonValueKind.Null ? null : DateTimeOffset.FromUnixTimeMilliseconds(g.GetProperty("expiresAt").GetInt64()));

    // ---- Golden vectors (independent Python reference) ----

    [Fact]
    public void Reference_grants_encode_sign_and_open()
    {
        using var granterPriv = SecretBytes.CopyOf(G.Hex("granterSigningPrivate"));
        using var granter = Ed25519KeyPair.FromPrivateKey(granterPriv);
        using var recipientPriv = SecretBytes.CopyOf(G.Hex("recipientAgreementPrivate"));
        using var recipient = X25519KeyPair.FromPrivateKey(recipientPriv);
        Assert.Equal(G.Hex("recipientFingerprint"), ShareGrant.IdentityFingerprint(G.Hex("recipientAgreementPublic"), G.Hex("recipientSigningPublic")));

        foreach (var g in G.GetProperty("grants").EnumerateArray())
        {
            var grant = GrantFromJson(g);
            Assert.Equal(g.Hex("grant"), grant.Encode());
            Assert.Equal(g.Hex("signature"), ShareGrant.Sign(granter, g.Hex("grant"))); // Ed25519 is deterministic
            Assert.Equal(grant, ShareGrant.Verify(G.Hex("granterSigningPublic"), g.Hex("grant"), g.Hex("signature")), new GrantComparer());
            Assert.Equal(g.Hex("grantHash"), ShareGrant.Hash(g.Hex("grant")).AsSpan().ToArray());
            using var nodeKey = ShareSeal.Open(recipient, ShareGrant.Hash(g.Hex("grant")), g.Hex("sealedNodeKey"));
            Assert.Equal(g.Hex("nodeKey"), nodeKey.Span.ToArray());
        }
    }

    [Fact]
    public void Reference_links_derive_and_open()
    {
        foreach (var l in G.GetProperty("links").EnumerateArray())
        {
            using var secret = LinkSecret.FromFragment("#" + l.Str("fragment"));
            Assert.Equal(l.Str("fragment"), secret.ToFragment());
            var hasPassword = l.GetProperty("password").ValueKind != JsonValueKind.Null;
            var record = new PublicLinkRecord(
                Guid.Parse(l.Str("linkId")), l.Hex("verifier"), l.Hex("wrappedNodeKey"),
                hasPassword ? l.Hex("salt") : null,
                hasPassword ? new Argon2idParameters(l.GetProperty("memoryKiB").GetInt32(), l.GetProperty("iterations").GetInt32()) : null);
            using var access = PublicLinks.Derive(secret, record, hasPassword ? l.Str("password") : null);
            Assert.Equal(l.Hex("linkAuth"), access.Auth);
            Assert.Equal(l.Hex("verifier"), PublicLinks.AuthVerifier(access.Auth));
            Assert.True(PublicLinks.CheckAuth(record.AuthVerifier, access.Auth));
            using var node = PublicLinks.OpenNodeKey(access, record, Guid.Parse(l.Str("nodeId")), NodeKind.Folder, 1);
            Assert.Equal(l.Hex("nodeKey"), node.Key.Span.ToArray());

            // Link metadata v1 (F-6.7): the reference's sealing opens here, and ours round-trips and is bound to its link and node.
            var (linkId, nodeId) = (Guid.Parse(l.Str("linkId")), Guid.Parse(l.Str("nodeId")));
            Assert.Equal((l.GetProperty("metadataKind").GetInt32() == 1, l.Str("metadataName")), PublicLinks.OpenMetadata(access, linkId, nodeId, l.Hex("sealedMetadata")));
            var ours = PublicLinks.SealMetadata(access, linkId, nodeId, folder: false, "Cafe\u0301.txt");
            Assert.Equal((false, "Caf\u00e9.txt"), PublicLinks.OpenMetadata(access, linkId, nodeId, ours));
            Assert.Equal(l.Hex("sealedMetadata").Length, PublicLinks.SealMetadata(access, linkId, nodeId, true, l.Str("metadataName")).Length);
            Assert.Throws<InvalidDataException>(() => PublicLinks.OpenMetadata(access, nodeId, linkId, ours));
            Assert.Throws<InvalidDataException>(() => PublicLinks.OpenMetadata(access, linkId, nodeId, ours.AsSpan(0, ours.Length - 1)));
        }
    }

    // ---- Share grants ----

    private static (NewAccount Owner, NewAccount Recipient) Accounts() =>
        (AccountKeys.Create(Guid.CreateVersion7(), "owner password 1", Argon2idParameters.Minimum),
         AccountKeys.Create(Guid.CreateVersion7(), "recipient password 2", Argon2idParameters.Minimum));

    private static ShareGrant GrantFor(NodeKey node, AccountKeys owner, AccountKeys recipient, ShareRole role = ShareRole.Editor, DateTimeOffset? expires = null) => new(
        Guid.CreateVersion7(), node.NodeId, node.Kind == NodeKind.Folder, node.Generation, role, CanReshare: false, owner.AccountId, recipient.AccountId,
        ShareGrant.IdentityFingerprint(recipient.IdentityAgreement.PublicKey, recipient.IdentitySigning.PublicKey),
        DateTimeOffset.FromUnixTimeMilliseconds(Now.ToUnixTimeMilliseconds() - 1000), expires);

    private static SealedShare Share(AccountKeys owner, AccountKeys recipient, NodeKey node, ShareGrant grant) =>
        ShareSeal.Create(owner.IdentitySigning, node, grant, recipient.IdentityAgreement.PublicKey, recipient.IdentitySigning.PublicKey);

    [Fact]
    public void Recipient_opens_a_shared_folder_and_reaches_its_children_only()
    {
        var (o, r) = Accounts();
        using var owner = o.Keys;
        using var recipient = r.Keys;
        var (shared, sharedWrapped) = owner.RootFolder.CreateChild(Guid.CreateVersion7(), NodeKind.Folder);
        var (sibling, _) = owner.RootFolder.CreateChild(Guid.CreateVersion7(), NodeKind.Folder);
        var (child, childWrapped) = shared.CreateChild(Guid.CreateVersion7(), NodeKind.File);
        using (shared)
        using (sibling)
        using (child)
        {
            var share = Share(owner, recipient, shared, GrantFor(shared, owner, recipient));
            var (grant, opened) = ShareSeal.Accept(recipient, share, owner.Material.IdentitySigningPublicKey, Now);
            using (opened)
            {
                Assert.Equal(ShareRole.Editor, grant.Role);
                Assert.Equal(shared.NodeId, opened.NodeId);
                Assert.Equal(NodeKind.Folder, opened.Kind);
                using var openedChild = opened.UnwrapChild(child.NodeId, NodeKind.File, child.Generation, childWrapped);
                Assert.Equal(child.Key.Span.ToArray(), openedChild.Key.Span.ToArray());

                // Nothing above or beside the share: the shared key can't open its own wrap (made by root) or a sibling.
                Assert.Throws<KeyUnwrapException>(() => opened.UnwrapChild(shared.NodeId, NodeKind.Folder, 0, sharedWrapped));
            }
        }
    }

    [Fact]
    public void Only_the_named_recipient_can_accept()
    {
        var (o, r) = Accounts();
        var m = AccountKeys.Create(Guid.CreateVersion7(), "mallory password 3", Argon2idParameters.Minimum);
        using var owner = o.Keys;
        using var recipient = r.Keys;
        using var mallory = m.Keys;
        using var node = NodeKey.Create(Guid.CreateVersion7(), NodeKind.File);
        var share = Share(owner, recipient, node, GrantFor(node, owner, recipient));

        // Mallory gets the relayed share: names someone else.
        Assert.Throws<InvalidDataException>(() => ShareSeal.Accept(mallory, share, owner.Material.IdentitySigningPublicKey, Now));

        // Even with the check bypassed, the sealed key only opens with the recipient's private key.
        Assert.Throws<KeyUnwrapException>(() => ShareSeal.Open(mallory.IdentityAgreement, ShareGrant.Hash(share.Grant), share.SealedNodeKey));

        // Server re-labels a grant for Mallory but can't re-sign it as the owner.
        var relabeled = GrantFor(node, owner, mallory).Encode();
        Assert.Throws<InvalidDataException>(() => ShareSeal.Accept(mallory, share with { Grant = relabeled }, owner.Material.IdentitySigningPublicKey, Now));
    }

    [Fact]
    public void Tampered_or_spliced_shares_are_rejected()
    {
        var (o, r) = Accounts();
        using var owner = o.Keys;
        using var recipient = r.Keys;
        using var a = NodeKey.Create(Guid.CreateVersion7(), NodeKind.Folder);
        using var b = NodeKey.Create(Guid.CreateVersion7(), NodeKind.Folder);
        var viewer = Share(owner, recipient, a, GrantFor(a, owner, recipient, ShareRole.Viewer));
        var other = Share(owner, recipient, b, GrantFor(b, owner, recipient, ShareRole.Editor));
        var ownerPub = owner.Material.IdentitySigningPublicKey;

        // Every byte of the grant is signed.
        for (var i = 0; i < viewer.Grant.Length; i++)
        {
            var t = (byte[])viewer.Grant.Clone();
            t[i] ^= 1;
            Assert.Throws<InvalidDataException>(() => ShareSeal.Accept(recipient, viewer with { Grant = t }, ownerPub, Now));
        }

        // Upgrading Viewer → Editor by pairing the sealed key with another (signed) grant fails: AAD binds the grant hash.
        Assert.Throws<KeyUnwrapException>(() => ShareSeal.Accept(recipient, other with { SealedNodeKey = viewer.SealedNodeKey }, ownerPub, Now));

        // Signature from someone other than the claimed owner.
        Assert.Throws<InvalidDataException>(() => ShareSeal.Accept(recipient, viewer, recipient.Material.IdentitySigningPublicKey, Now));

        // Tampered sealed key.
        var sk = (byte[])viewer.SealedNodeKey.Clone();
        sk[^1] ^= 1;
        Assert.Throws<KeyUnwrapException>(() => ShareSeal.Accept(recipient, viewer with { SealedNodeKey = sk }, ownerPub, Now));
        Assert.Throws<KeyUnwrapException>(() => ShareSeal.Accept(recipient, viewer with { SealedNodeKey = sk.AsSpan(0, sk.Length - 1).ToArray() }, ownerPub, Now));
    }

    [Fact]
    public void Expired_grants_are_refused()
    {
        var (o, r) = Accounts();
        using var owner = o.Keys;
        using var recipient = r.Keys;
        using var node = NodeKey.Create(Guid.CreateVersion7(), NodeKind.File);
        var share = Share(owner, recipient, node, GrantFor(node, owner, recipient, expires: Now.AddDays(1)));
        ShareSeal.Accept(recipient, share, owner.Material.IdentitySigningPublicKey, Now).NodeKey.Dispose();
        Assert.Throws<InvalidDataException>(() => ShareSeal.Accept(recipient, share, owner.Material.IdentitySigningPublicKey, Now.AddDays(1)));
    }

    [Fact]
    public void Create_refuses_inconsistent_grants()
    {
        var (o, r) = Accounts();
        using var owner = o.Keys;
        using var recipient = r.Keys;
        using var node = NodeKey.Create(Guid.CreateVersion7(), NodeKind.File);
        var good = GrantFor(node, owner, recipient);
        var rp = recipient.IdentityAgreement.PublicKey;
        var rs = recipient.IdentitySigning.PublicKey;
        Assert.Throws<ArgumentException>(() => ShareSeal.Create(owner.IdentitySigning, node, good with { NodeId = Guid.NewGuid() }, rp, rs));
        Assert.Throws<ArgumentException>(() => ShareSeal.Create(owner.IdentitySigning, node, good with { NodeIsFolder = true }, rp, rs));
        Assert.Throws<ArgumentException>(() => ShareSeal.Create(owner.IdentitySigning, node, good with { NodeKeyGeneration = 1 }, rp, rs));
        Assert.Throws<ArgumentException>(() => ShareSeal.Create(owner.IdentitySigning, node, good, owner.IdentityAgreement.PublicKey, rs)); // fingerprint mismatch
        Assert.Throws<InvalidOperationException>(() => (good with { ExpiresAt = good.CreatedAt }).Encode());
        Assert.Throws<InvalidOperationException>(() => (good with { Role = (ShareRole)9 }).Encode());
    }

    [Fact]
    public void Grant_decoding_rejects_malformed_input()
    {
        var (o, r) = Accounts();
        using var owner = o.Keys;
        using var recipient = r.Keys;
        using var node = NodeKey.Create(Guid.CreateVersion7(), NodeKind.File);
        var enc = GrantFor(node, owner, recipient).Encode();
        Assert.Equal(GrantFor(node, owner, recipient) with { ShareId = ShareGrant.Decode(enc).ShareId }, ShareGrant.Decode(enc), new GrantComparer());
        byte[] With(int i, byte v)
        {
            var c = (byte[])enc.Clone();
            c[i] = v;
            return c;
        }

        Assert.Throws<InvalidDataException>(() => ShareGrant.Decode(enc.AsSpan(0, enc.Length - 1)));
        Assert.Throws<InvalidDataException>(() => ShareGrant.Decode(With(0, (byte)'X')));
        Assert.Throws<InvalidDataException>(() => ShareGrant.Decode(With(4, 2)));
        Assert.Throws<InvalidDataException>(() => ShareGrant.Decode(With(37, 3)));
        Assert.Throws<InvalidDataException>(() => ShareGrant.Decode(With(39, 0)));
        Assert.Throws<InvalidDataException>(() => ShareGrant.Decode(With(40, 2)));
    }

    // ---- Public links ----

    [Theory]
    [InlineData(null)]
    [InlineData("hunter2 but longer")]
    public void Links_open_with_the_secret_and_password_only(string? password)
    {
        using var node = NodeKey.Create(Guid.CreateVersion7(), NodeKind.Folder);
        var linkId = Guid.CreateVersion7();
        var (record, secret) = PublicLinks.Create(node, linkId, password);
        using (secret)
        {
            Assert.Equal(password is not null, record.HasPassword);
            var url = $"https://example.invalid/l/{linkId}#{secret.ToFragment()}";
            using var fromUrl = LinkSecret.FromFragment(url[url.IndexOf('#', StringComparison.Ordinal)..]);
            using var access = PublicLinks.Derive(fromUrl, record, password);
            Assert.True(PublicLinks.CheckAuth(record.AuthVerifier, access.Auth));
            using var opened = PublicLinks.OpenNodeKey(access, record, node.NodeId, node.Kind, node.Generation);
            Assert.Equal(node.Key.Span.ToArray(), opened.Key.Span.ToArray());

            // A different secret: server refuses LinkAuth, and the wrapped key doesn't open.
            using var wrong = LinkSecret.Create();
            using var wrongAccess = PublicLinks.Derive(wrong, record, password);
            Assert.False(PublicLinks.CheckAuth(record.AuthVerifier, wrongAccess.Auth));
            Assert.Throws<KeyUnwrapException>(() => PublicLinks.OpenNodeKey(wrongAccess, record, node.NodeId, node.Kind, node.Generation));

            // This secret can't open another link's record (link ID is bound).
            var otherRecord = record with { LinkId = Guid.CreateVersion7() };
            using var crossed = PublicLinks.Derive(fromUrl, otherRecord, password);
            Assert.False(PublicLinks.CheckAuth(record.AuthVerifier, crossed.Auth));
            Assert.Throws<KeyUnwrapException>(() => PublicLinks.OpenNodeKey(crossed, otherRecord, node.NodeId, node.Kind, node.Generation));

            // The record only opens for the node it was made for.
            Assert.Throws<KeyUnwrapException>(() => PublicLinks.OpenNodeKey(access, record, Guid.CreateVersion7(), node.Kind, node.Generation));
        }
    }

    [Fact]
    public void Password_links_need_the_right_password()
    {
        using var node = NodeKey.Create(Guid.CreateVersion7(), NodeKind.File);
        var (record, secret) = PublicLinks.Create(node, Guid.CreateVersion7(), "right password");
        using (secret)
        {
            Assert.Equal(Argon2idParameters.Minimum, record.PasswordKdf);
            Assert.Throws<ArgumentException>(() => PublicLinks.Derive(secret, record, null));
            using var wrong = PublicLinks.Derive(secret, record, "wrong password");
            Assert.False(PublicLinks.CheckAuth(record.AuthVerifier, wrong.Auth));
            Assert.Throws<KeyUnwrapException>(() => PublicLinks.OpenNodeKey(wrong, record, node.NodeId, node.Kind, node.Generation));

            // Without a password the derivation differs entirely (password isn't optional for this link).
            var (plain, plainSecret) = PublicLinks.Create(node, Guid.CreateVersion7());
            using (plainSecret)
            {
                Assert.Throws<ArgumentException>(() => PublicLinks.Derive(plainSecret, plain, "unexpected"));
            }
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("#")]
    [InlineData("gI2ap7TBztvo9QIPHCk2Q1BdaneEkZ6ruMXS3-z5Bh")] // 42 chars
    [InlineData("gI2ap7TBztvo9QIPHCk2Q1BdaneEkZ6ruMXS3-z5BhMA")] // 44 chars
    [InlineData("gI2ap7TBztvo9QIPHCk2Q1BdaneEkZ6ruMXS3+z5BhM")] // standard base64 '+'
    [InlineData("gI2ap7TBztvo9QIPHCk2Q1BdaneEkZ6ruMXS3-z5BhN")] // non-canonical: spare low bits set
    [InlineData("gI2ap7TBztvo9QIPHCk2Q1BdaneEkZ6ruMXS3-z5Bh=")]
    public void Malformed_fragments_are_rejected(string fragment) => Assert.Throws<FormatException>(() => LinkSecret.FromFragment(fragment));

    [Fact]
    public void Server_auth_check_is_strict()
    {
        var auth = new byte[32];
        var verifier = PublicLinks.AuthVerifier(auth);
        Assert.True(PublicLinks.CheckAuth(verifier, auth));
        Assert.False(PublicLinks.CheckAuth(verifier, auth.AsSpan(0, 31)));
        Assert.False(PublicLinks.CheckAuth(verifier, verifier)); // presenting the stored verifier itself doesn't work
    }

    private sealed class GrantComparer : IEqualityComparer<ShareGrant>
    {
        public bool Equals(ShareGrant? x, ShareGrant? y) => x is not null && y is not null && x.Encode().AsSpan().SequenceEqual(y.Encode());

        public int GetHashCode(ShareGrant obj) => 0;
    }

    [Fact]
    public void Safety_numbers_match_the_reference_and_read_the_same_from_both_sides()
    {
        var v = G.GetProperty("safetyNumber");
        var (a, fa) = (Guid.Parse(v.Str("accountA")), v.Hex("fingerprintA"));
        var (b, fb) = (Guid.Parse(v.Str("accountB")), v.Hex("fingerprintB"));
        var number = Core.Formats.SafetyNumber.Compute(a, fa, b, fb);
        Assert.Equal(v.Str("number"), number);
        Assert.Equal(number, Core.Formats.SafetyNumber.Compute(b, fb, a, fa)); // both people see the same digits
        Assert.Matches("^([0-9]{5} ){11}[0-9]{5}$", number);

        var other = (byte[])fb.Clone();
        other[0] ^= 1;
        Assert.NotEqual(number, Core.Formats.SafetyNumber.Compute(a, fa, b, other)); // a different key, a different number
        Assert.Throws<ArgumentException>(() => Core.Formats.SafetyNumber.Compute(a, fa, b, new byte[31]));
    }
}
