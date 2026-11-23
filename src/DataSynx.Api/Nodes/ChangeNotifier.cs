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
    private readonly Dictionary<Guid, int> _streams = [];
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once the instance is listening (for tests).</summary>
    internal Task Listening => _listening.Task;

    /// <summary>How many watch streams are open on this instance for the account.</summary>
    public int SubscriberCount(Guid accountId)
    {
        lock (_gate)
        {
            return _streams.TryGetValue(accountId, out var n) ? n : 0;
        }
    }

    /// <summary>Starts receiving signals for an account's own namespace. Dispose the subscription to stop.</summary>
    public Subscription Subscribe(Guid accountId) => Subscribe(accountId, [accountId]);

    /// <summary>
    /// Starts receiving signals for several namespaces in one stream: the caller's own and those of shares it watches
    /// (F-6.3). The stream counts against <paramref name="caller"/>'s limit. Dispose the subscription to stop.
    /// </summary>
    public Subscription Subscribe(Guid caller, IReadOnlyCollection<Guid> namespaces)
    {
        ArgumentNullException.ThrowIfNull(namespaces);
        var subscription = new Subscription(this, caller, [.. namespaces.Distinct()]);
        lock (_gate)
        {
            _streams[caller] = (_streams.TryGetValue(caller, out var n) ? n : 0) + 1;
            foreach (var account in subscription.Namespaces)
            {
                if (!_subscribers.TryGetValue(account, out var set))
                {
                    _subscribers[account] = set = [];
                }

                set.Add(subscription);
            }
        }

        return subscription;
    }

    private void Unsubscribe(Subscription subscription)
    {
        lock (_gate)
        {
            foreach (var account in subscription.Namespaces)
            {
                if (_subscribers.TryGetValue(account, out var set) && set.Remove(subscription) && set.Count == 0)
                {
                    _subscribers.Remove(account);
                }
            }

            if (_streams.TryGetValue(subscription.Caller, out var n))
            {
                if (n <= 1)
                {
                    _streams.Remove(subscription.Caller);
                }
                else
                {
                    _streams[subscription.Caller] = n - 1;
                }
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
            s.Signal(accountId);
        }
    }

    private void SignalEveryone()
    {
        Subscription[] targets;
        lock (_gate)
        {
            targets = [.. _subscribers.Values.SelectMany(set => set).Distinct()];
        }

        foreach (var s in targets)
        {
            foreach (var account in s.Namespaces)
            {
                s.Signal(account);
            }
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

    /// <summary>One watch stream's interest: which namespaces changed since it last asked (coalesced).</summary>
    public sealed class Subscription : IDisposable
    {
        private readonly ChangeNotifier _owner;
        private readonly Channel<bool> _wake = System.Threading.Channels.Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        private readonly HashSet<Guid> _changed = [];
        private readonly Lock _gate = new();

        internal Subscription(ChangeNotifier owner, Guid caller, IReadOnlyList<Guid> namespaces)
        {
            _owner = owner;
            Caller = caller;
            Namespaces = namespaces;
        }

        /// <summary>The account whose stream this is.</summary>
        public Guid Caller { get; }

        /// <summary>The namespaces (owner accounts) watched.</summary>
        public IReadOnlyList<Guid> Namespaces { get; }

        /// <summary>Waits until something changed, or <paramref name="timeout"/> passes.</summary>
        /// <returns>The namespaces that changed (empty on timeout).</returns>
        public async Task<IReadOnlyCollection<Guid>> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            try
            {
                await _wake.Reader.ReadAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return [];
            }

            lock (_gate)
            {
                Guid[] changed = [.. _changed];
                _changed.Clear();
                return changed;
            }
        }

        internal void Signal(Guid account)
        {
            lock (_gate)
            {
                _changed.Add(account);
            }

            _wake.Writer.TryWrite(true);
        }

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
