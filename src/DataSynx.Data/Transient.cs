using Npgsql;

namespace DataSynx.Data;

/// <summary>
/// Retries a whole transaction that PostgreSQL aborted to break a deadlock (40P01) or a serialization conflict (40001).
/// Writers lock rows in one global order (versions, then chunks, then packs, then usage counters, each sorted by key), so
/// these are rare; but they can't be ruled out entirely (e.g. a multi-operation commit sharing a source version with a
/// retention sweep). An aborted transaction applied nothing, so running it again is always safe.
/// </summary>
public static class Transient
{
    private const int MaxAttempts = 4;

    /// <summary>Runs <paramref name="transaction"/>, again if it was aborted by a deadlock or serialization conflict.</summary>
    public static async Task<T> RetryAsync<T>(Func<Task<T>> transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await transaction().ConfigureAwait(false);
            }
            catch (PostgresException e) when (IsTransient(e) && attempt < MaxAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(5, 25) * attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Whether PostgreSQL aborted the transaction in a way a retry resolves.</summary>
    public static bool IsTransient(PostgresException exception) =>
        exception?.SqlState is PostgresErrorCodes.DeadlockDetected or PostgresErrorCodes.SerializationFailure;
}
