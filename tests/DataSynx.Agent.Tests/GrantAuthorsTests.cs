using DataSynx.Agent.Sharing;
using DataSynx.Core.Crypto;
using DataSynx.Core.Formats;
using DataSynx.Protocol.Sharing.V1;
using DataSynx.Sync.Sharing;
using DataSynx.Sync.State;
using Google.Protobuf;
using Microsoft.Data.Sqlite;
using GrantRole = DataSynx.Core.Formats.ShareRole;

namespace DataSynx.Agent.Tests;

/// <summary>Who may have written a version (F-6.5): the owner, or an editor by a chain of verified grants from the owner.</summary>
public sealed class GrantAuthorsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dsx-authors-" + Guid.NewGuid().ToString("N"));
    private readonly SyncStateDb _state;
    private readonly Lock _gate = new();
    private readonly Clock _time = new();
    private readonly Directory_ _directory = new();
    private readonly List<(byte[] Grant, byte[] Signature)> _grants = [];
    private readonly Person _self, _owner, _b, _c, _d;
    private readonly Guid _root = Guid.CreateVersion7(), _folder = Guid.CreateVersion7(), _sub = Guid.CreateVersion7(), _file = Guid.CreateVersion7(), _sibling = Guid.CreateVersion7();
    private int _fetches;

    public GrantAuthorsTests()
    {
        Directory.CreateDirectory(_dir);
        _self = _directory.Add();
        _owner = _directory.Add();
        _b = _directory.Add();
        _c = _directory.Add();
        _d = _directory.Add();
        _state = SyncStateDb.Open(Path.Combine(_dir, "state.db"), _self.Id);
    }

    public void Dispose()
    {
        _state.Dispose();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
        foreach (var p in _directory.People)
        {
            p.Signing.Dispose();
        }
    }

    private sealed record Person(Guid Id, Ed25519KeyPair Signing, byte[] Agreement);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>The key directory: each person's published keys.</summary>
    private sealed class Directory_ : IShareDirectory
    {
        public List<Person> People { get; } = [];

        public Person Add()
        {
            var p = new Person(Guid.CreateVersion7(), Ed25519KeyPair.Generate(), Random.Shared.GetItems<byte>([.. Enumerable.Range(0, 256).Select(i => (byte)i)], 32));
            People.Add(p);
            return p;
        }

        public Task<GetPublicIdentityResponse> IdentityAsync(Guid accountId, CancellationToken cancellationToken)
        {
            var p = People.Single(x => x.Id == accountId);
            return Task.FromResult(new GetPublicIdentityResponse
            {
                Email = $"{p.Id:N}@example.com",
                Identity = new PublicIdentity
                {
                    AccountId = ByteString.CopyFrom(p.Id.ToByteArray(bigEndian: true)),
                    X25519Public = ByteString.CopyFrom(p.Agreement),
                    Ed25519Public = ByteString.CopyFrom(p.Signing.PublicKey),
                    Fingerprint = ByteString.CopyFrom(ShareGrant.IdentityFingerprint(p.Agreement, p.Signing.PublicKey)),
                },
            });
        }

        public Task<IReadOnlyList<Share>> ReceivedAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<Share>> OwnedAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task AcceptAsync(AcceptShareRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task DeclineAsync(Guid shareId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task CompletePendingAsync(Guid shareId, SealedGrant grant, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<(byte[] Grant, byte[] Signature)>> GrantsAsync(Guid shareId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<GetPublicIdentityResponse?> IdentityByEmailAsync(string email, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<Share>> CreateAsync(CreateSharesRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task RevokeAsync(Guid shareId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task UpdateGrantAsync(Guid shareId, SealedGrant grant, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<Link>> LinksAsync(Guid nodeId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A grant from <paramref name="granter"/> (signed by <paramref name="signer"/>, normally the granter).</summary>
    private void Grant(Person granter, Person to, Guid node, GrantRole role = GrantRole.Editor, bool reshare = false, DateTimeOffset? created = null,
        DateTimeOffset? expires = null, Person? signer = null)
    {
        var grant = new ShareGrant(Guid.CreateVersion7(), node, true, 0, role, reshare, granter.Id, to.Id, ShareGrant.IdentityFingerprint(to.Agreement, to.Signing.PublicKey),
            created ?? _time.Now.AddDays(-1), expires).Encode();
        _grants.Add((grant, ShareGrant.Sign((signer ?? granter).Signing, grant)));
    }

    private GrantAuthors Authors(Func<Guid, bool>? inTree = null, TimeSpan? refetch = null) =>
        new(_self.Id, _self.Signing.PublicKey, _owner.Id, _ =>
        {
            _fetches++;
            return Task.FromResult<IReadOnlyList<(byte[], byte[])>>([.. _grants]);
        }, _directory, new IdentityPins(_state, _gate, _time), inTree, _time) { RefetchAfter = refetch ?? TimeSpan.Zero };

    private Guid[] FullPath => [_file, _sub, _folder, _root];

    private Task<byte[]?> Ask(GrantAuthors authors, Person author, Guid[]? path = null, DateTimeOffset? at = null) =>
        authors.SigningKeyAsync(author.Id, path ?? FullPath, at ?? _time.Now, Ct);

    [Fact]
    public async Task The_owner_and_this_account_need_no_grant_and_editors_need_one_from_the_owner()
    {
        var authors = Authors();
        Assert.Equal(_self.Signing.PublicKey, await Ask(authors, _self));
        Assert.Equal(_owner.Signing.PublicKey, await Ask(authors, _owner));
        Assert.Equal(0, _fetches);
        Assert.Null(await Ask(authors, _b));

        Grant(_owner, _b, _folder, GrantRole.Viewer);
        Assert.Null(await Ask(authors, _b)); // a viewer
        Grant(_owner, _b, _sibling);
        Assert.Null(await Ask(authors, _b)); // an editor of somewhere else
        Grant(_owner, _b, _folder, created: _time.Now.AddMinutes(1));
        Assert.Null(await Ask(authors, _b)); // not yet an editor when the version was made
        Grant(_owner, _b, _folder, expires: _time.Now.AddMinutes(-1));
        Assert.Null(await Ask(authors, _b)); // no longer one
        Grant(_owner, _b, _folder, signer: _d);
        Assert.Null(await Ask(authors, _b)); // not signed by its granter: ignored
        Grant(_owner, _b, _folder);
        Assert.Equal(_b.Signing.PublicKey, await Ask(authors, _b));
    }

    [Fact]
    public async Task A_reshared_editor_needs_a_chain_with_the_reshare_right_back_to_the_owner()
    {
        var authors = Authors();
        Grant(_owner, _b, _folder);
        Grant(_b, _c, _sub);
        Assert.Null(await Ask(authors, _c)); // B couldn't share onward
        Grant(_owner, _b, _folder, reshare: true);
        Assert.Equal(_c.Signing.PublicKey, await Ask(authors, _c));
        Grant(_d, _c, _sub);
        Assert.Null(await Ask(authors, _d)); // a granter who is no editor is no author either
    }

    [Fact]
    public async Task Through_a_share_grants_above_the_subtree_count_as_one_level_and_siblings_inside_do_not_count()
    {
        // This device sees only the share of _sub: the file and _sub (and a sibling inside it).
        var inside = new HashSet<Guid> { _sub, _file, _sibling };
        var authors = Authors(inside.Contains);
        Grant(_owner, _b, _folder, reshare: true); // on a node above the share: order unknown, still above
        Grant(_b, _c, _root, reshare: true);       // even granted "higher" than B's own: same level, so it counts
        Assert.Equal(_c.Signing.PublicKey, await Ask(authors, _c, [_file, _sub]));
        Grant(_owner, _d, _sibling);
        Assert.Null(await Ask(authors, _d, [_file, _sub])); // a sibling's editor can't write here
        Assert.Equal(_d.Signing.PublicKey, await Ask(authors, _d, [_sibling, _sub]));
    }

    [Fact]
    public async Task Grants_are_fetched_again_for_an_unknown_author_at_most_once_per_interval()
    {
        var authors = Authors(refetch: TimeSpan.FromMinutes(1));
        Assert.Null(await Ask(authors, _b));
        Assert.Equal(1, _fetches);
        Grant(_owner, _b, _folder);
        Assert.Null(await Ask(authors, _b)); // too soon
        Assert.Equal(1, _fetches);
        _time.Now += TimeSpan.FromMinutes(1);
        Assert.Equal(_b.Signing.PublicKey, await Ask(authors, _b));
        Assert.Equal(2, _fetches);
        Assert.Equal(_b.Signing.PublicKey, await Ask(authors, _b));
        Assert.Equal(2, _fetches); // covered by what's held
    }

    [Fact]
    public async Task Keys_are_the_ones_this_device_pinned()
    {
        using var other = Ed25519KeyPair.Generate();
        var pins = new IdentityPins(_state, _gate, _time);
        lock (_gate)
        {
            using var tx = _state.Begin();
            tx.Pin(new IdentityPin(_b.Id, _b.Agreement, other.PublicKey, "b@example.com", _time.Now, false));
            tx.Commit();
        }

        Grant(_owner, _b, _folder, reshare: true);
        var authors = Authors();
        Assert.Equal(other.PublicKey, await Ask(authors, _b)); // its versions won't verify until the change is accepted
        Grant(_b, _c, _sub);
        Assert.Null(await Ask(authors, _c)); // B's grant to C doesn't verify under B's pinned key
        Assert.Equal(_owner.Signing.PublicKey, pins.Get(_owner.Id)!.SigningPublicKey); // granters are pinned on first sight
        Assert.Null(pins.Get(_c.Id)); // an author without the right isn't looked up at all
    }
}
