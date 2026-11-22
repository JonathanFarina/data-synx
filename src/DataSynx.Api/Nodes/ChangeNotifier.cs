using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace DataSynx.Api.Nodes;

/// <summary>
/// Fans namespace changes out to watching devices (F-4.5). Each API instance keeps one connection listening on
/// <see cref="Channel"/>; every commit that moves an account's journal head notifies it (migration 0014), on whichever
/// instance it ran. Subscribers get a coalesced "something changed" signal, never data: they call ListChanges. If the
/// listening connection drops, every subscriber is signalled once it's back, since notifications may have been missed.
/// </summary>
public sealed partial class ChangeNotifier(NpgsqlDataSource db, ILogger<ChangeNotifier> logger)
{
    /// <summary>The PostgreSQL channel (see migration 0014).</summary>
    public const string Channel = "dsx_namespace_changed";

    private readonly Dictionary<Guid, HashSet<Subscription>> _subscribers = [];
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the instance is listening (for tests).</summary>
    internal Task Listening => _listening.Task;

    /// <summary>How many watch streams are open on this instance for the account.</summary>
    public int SubscriberCount(Guid accountId)
    {
        lock (_gate)
        {
            return _subscribers.TryGetValue(accountId, out var set) ? set.Count : 0;
        }
    }

    /// <summary>Starts receiving signals for an account. Dispose the subscription to stop.</summary>
    public Subscription Subscribe(Guid accountId)
    {
        var subscription = new Subscription(this, accountId);
        lock (_gate)
        {
            if (!_subscribers.TryGetValue(accountId, out var set))
            {
                _subscribers[accountId] = set = [];
            }

            set.Add(subscription);
        }

        return subscription;
    }

    private void Unsubscribe(Subscription subscription)
    {
        lock (_gate)
        {
            if (_subscribers.TryGetValue(subscription.AccountId, out var set) && set.Remove(subscription) && set.Count == 0)
            {
                _subscribers.Remove(subscription.AccountId);
            }
        }
    }

    private void Signal(Guid accountId)
    {
        Subscription[] targets;
        lock (_gate)
        {
            targets = _subscribers.TryGetValue(accountId, out var set) ? [.. set] : [];
        }

        foreach (var s in targets)
        {
            s.Signal();
        }
    }

    private void SignalEveryone()
    {
        Subscription[] targets;
        lock (_gate)
        {
            targets = [.. _subscribers.Values.SelectMany(set => set)];
        }

        foreach (var s in targets)
        {
            s.Signal();
        }
    }

    /// <summary>Listens until stopped, reconnecting as needed (run by <see cref="ChangeListener"/>).</summary>
    internal async Task RunAsync(CancellationToken stoppingToken)
    {
        var connectedBefore = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var connection = await db.OpenConnectionAsync(stoppingToken).ConfigureAwait(false);
                connection.Notification += (_, e) =>
                {
                    if (Guid.TryParse(e.Payload, out var account))
                    {
                        Signal(account);
                    }
                };
                await using (var listen = new NpgsqlCommand("LISTEN " + Channel, connection))
                {
                    await listen.ExecuteNonQueryAsync(stoppingToken).ConfigureAwait(false);
                }

                if (connectedBefore)
                {
                    SignalEveryone(); // changes may have been missed while disconnected
                }

                connectedBefore = true;
                _listening.TrySetResult();
                while (!stoppingToken.IsCancellationRequested)
                {
                    await connection.WaitAsync(stoppingToken).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                LogListenerFailed(logger, e);
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
            }
        }
    }

    [LoggerMessage(EventId = 4101, Level = LogLevel.Warning, Message = "Change notification listener lost its connection; reconnecting.")]
    private static partial void LogListenerFailed(ILogger logger, Exception exception);

    /// <summary>One watcher's signals. Repeated signals before it reads collapse into one.</summary>
    public sealed class Subscription : IDisposable
    {
        private readonly ChangeNotifier _owner;
        private readonly Channel<bool> _signals = System.Threading.Channels.Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

        internal Subscription(ChangeNotifier owner, Guid accountId)
        {
            _owner = owner;
            AccountId = accountId;
        }

        /// <summary>The account watched.</summary>
        public Guid AccountId { get; }

        /// <summary>Waits until something changed, or <paramref name="timeout"/> passes.</summary>
        /// <returns>Whether something changed.</returns>
        public async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            try
            {
                await _signals.Reader.ReadAsync(cts.Token).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return false;
            }
        }

        internal void Signal() => _signals.Writer.TryWrite(true);

        /// <inheritdoc />
        public void Dispose() => _owner.Unsubscribe(this);
    }
}

/// <summary>Runs the instance's <see cref="ChangeNotifier"/> connection for the life of the host.</summary>
public sealed class ChangeListener(ChangeNotifier notifier) : BackgroundService
{
    /// <inheritdoc />
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => notifier.RunAsync(stoppingToken);
}
