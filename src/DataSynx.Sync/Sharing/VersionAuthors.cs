namespace DataSynx.Sync.Sharing;

/// <summary>
/// Who may have written versions in a tree other than by this account (F-6.4, F-6.5): the owner of a shared tree, or an
/// editor of the owner's own tree. The fetcher asks for the key to check a version's signature with; a version whose author
/// had no right to write it, or whose key this device can't trust, is refused.
/// </summary>
public interface IVersionAuthors
{
    /// <summary>
    /// The identity signing key to check a version by <paramref name="author"/> with, if the author may have written the
    /// node at <paramref name="path"/>[0] at time <paramref name="at"/>; null if not.
    /// </summary>
    /// <param name="author">The version's stated author.</param>
    /// <param name="path">The version's node, then each ancestor as far up as this tree goes.</param>
    /// <param name="at">When the server says the version was made.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    Task<byte[]?> SigningKeyAsync(Guid author, IReadOnlyList<Guid> path, DateTimeOffset at, CancellationToken cancellationToken);
}

/// <summary>A version by an account that didn't have the right to write it (or whose keys can't be trusted).</summary>
public sealed class UnauthorizedVersionException(string message) : Exception(message);
