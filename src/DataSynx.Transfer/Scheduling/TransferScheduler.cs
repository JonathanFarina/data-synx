namespace DataSynx.Transfer.Scheduling;

/// <summary>Which lane a transfer runs in (sync-and-transfer.md §2.3).</summary>
public enum TransferLane
{
    /// <summary>Small files, files the user just touched, metadata: has slots bulk transfers can never take.</summary>
    Interactive = 1,

    /// <summary>Everything else: shares the adaptive limit.</summary>
    Bulk = 2,
}

/// <summary>Transfer scheduler settings.</summary>
public sealed record SchedulerOptions
{
    /// <summary>Bulk transfers at once to start with.</summary>
    public int InitialConcurrency { get; init; } = 4;

    /// <summary>The most bulk transfers at once.</summary>
    public int MaxConcurrency { get; init; } = 16;

    /// <summary>Slots only interactive transfers may use (on top of the bulk limit).</summary>
    public int InteractiveSlots { get; init; } = 2;

    /// <summary>How much throughput must rise after a step up to keep stepping up.</summary>
    public double IncreaseThreshold { get; init; } = 0.05;

    /// <summary>How often throughput is measured and the limit adjusted.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>After this many intervals holding steady, probe one step up again (the link may have got faster).</summary>
    public int ProbeAfterIntervals { get; init; } = 10;

    /// <summary>Clock (tests use a fake one).</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;
}

/// <summary>
/// The transfer scheduler (sync-and-transfer.md §2.2–2.3): how many transfers run at once, in which lane, and whether at
/// all (pause). Bulk concurrency adapts by AIMD: it starts at <see cref="SchedulerOptions.InitialConcurrency"/>, steps up
/// by one while each step raises aggregate throughput by more than 5%, holds when it doesn't (probing again now and then),
/// and halves on a sign of congestion (a timeout, a 5xx, a 503 SlowDown). The interactive lane has its own reserved slots,
/// so a document save never queues behind a 200 GB upload, and may also borrow idle bulk slots.
/// </summary>
public sealed class TransferScheduler : IDisposable
{
    private readonly SchedulerOptions _options;
    private readonly Lock _gate = new();
    private readonly LinkedList<Waiter> _interactiveWaiters = new();
    private readonly LinkedList<Waiter> _bulkWaiters = new();
    private readonly ITimer _timer;
    private int _limit;
    private int _bulkActive;      // bulk transfers, plus interactive ones on borrowed bulk slots
    private int _reservedActive;  // interactive transfers on reserved slots
    private int _borrowedActive;  // interactive transfers on borrowed bulk slots
    private bool _paused;

    // AIMD state.
    private long _bytes;
    private bool _congested;
    private bool _wanted;
    private bool _probing;
    private int _hold;
    private double _baseline;

    /// <summary>Creates a scheduler.</summary>
    public TransferScheduler(SchedulerOptions? options = null)
    {
        _options = options ?? new SchedulerOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.MaxConcurrency, 1);
        _limit = Math.Clamp(_options.InitialConcurrency, 1, _options.MaxConcurrency);
        _timer = _options.Time.CreateTimer(_ => Adjust(), null, _options.Interval, _options.Interval);
    }

    /// <summary>The current bulk concurrency limit.</summary>
    public int Limit
    {
        get
        {
            lock (_gate)
            {
                return _limit;
            }
        }
    }

    /// <summary>Transfers running now, by lane.</summary>
    public (int Interactive, int Bulk) Active
    {
        get
        {
            lock (_gate)
            {
                return (_reservedActive + _borrowedActive, _bulkActive - _borrowedActive);
            }
        }
    }

    /// <summary>Whether transfers are paused (running ones finish; no new ones start).</summary>
    public bool IsPaused
    {
        get
        {
            lock (_gate)
            {
                return _paused;
            }
        }
    }

    /// <summary>Waits for a slot in <paramref name="lane"/>. Dispose the slot when the transfer ends.</summary>
    public ValueTask<TransferSlot> AcquireAsync(TransferLane lane, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Waiter waiter;
        lock (_gate)
        {
            if (!_paused && TryTake(lane, out var borrowed))
            {
                return ValueTask.FromResult(new TransferSlot(this, lane, borrowed));
            }

            _wanted |= lane == TransferLane.Bulk;
            waiter = new Waiter();
            waiter.Node = (lane == TransferLane.Interactive ? _interactiveWaiters : _bulkWaiters).AddLast(waiter);
        }

        if (cancellationToken.CanBeCanceled)
        {
            waiter.Registration = cancellationToken.Register(() => Cancel(waiter, cancellationToken));
        }

        return new ValueTask<TransferSlot>(waiter.Completion.Task);
    }

    /// <summary>Stops new transfers from starting (running ones finish).</summary>
    public void Pause()
    {
        lock (_gate)
        {
            _paused = true;
        }
    }

    /// <summary>Lets transfers start again.</summary>
    public void Resume()
    {
        lock (_gate)
        {
            _paused = false;
            Dispatch();
        }
    }

    /// <inheritdoc />
    public void Dispose() => _timer.Dispose();

    /// <summary>Counts bytes moved (for throughput measurement).</summary>
    internal void Moved(long bytes) => Interlocked.Add(ref _bytes, bytes);

    /// <summary>The most transfers at once this scheduler allows (bulk at its maximum plus the interactive slots).</summary>
    public int MaxConcurrency => _options.MaxConcurrency + _options.InteractiveSlots;

    /// <summary>A sign of congestion (a timeout, a 5xx, a 503 SlowDown): the limit halves at once (once per interval).</summary>
    public void ReportCongestion()
    {
        lock (_gate)
        {
            if (!_congested)
            {
                _congested = true;
                _limit = Math.Max(1, _limit / 2);
                _probing = false;
                _hold = _options.ProbeAfterIntervals;
            }
        }
    }

    internal void Release(bool reserved, bool borrowed)
    {
        lock (_gate)
        {
            if (reserved)
            {
                _reservedActive--;
            }
            else
            {
                _bulkActive--;
                if (borrowed)
                {
                    _borrowedActive--;
                }
            }

            Dispatch();
        }
    }

    /// <summary>Takes a slot if one's free; <paramref name="borrowed"/> says an interactive transfer took a bulk slot.</summary>
    private bool TryTake(TransferLane lane, out bool borrowed)
    {
        borrowed = false;
        if (lane == TransferLane.Interactive && _reservedActive < _options.InteractiveSlots)
        {
            _reservedActive++;
            return true;
        }

        if (_bulkActive < _limit)
        {
            _bulkActive++;
            if (lane == TransferLane.Interactive)
            {
                _borrowedActive++;
                borrowed = true;
            }

            return true;
        }

        return false;
    }

    /// <summary>Hands free slots to waiters, interactive first.</summary>
    private void Dispatch()
    {
        if (_paused)
        {
            return;
        }

        while (_interactiveWaiters.First is { } i && TryTake(TransferLane.Interactive, out var borrowed))
        {
            _interactiveWaiters.RemoveFirst();
            i.Value.Grant(new TransferSlot(this, TransferLane.Interactive, borrowed));
        }

        while (_bulkWaiters.First is { } b && TryTake(TransferLane.Bulk, out _))
        {
            _bulkWaiters.RemoveFirst();
            b.Value.Grant(new TransferSlot(this, TransferLane.Bulk, false));
        }
    }

    private void Cancel(Waiter waiter, CancellationToken token)
    {
        lock (_gate)
        {
            if (waiter.Node?.List is { } list)
            {
                list.Remove(waiter.Node);
                waiter.Completion.TrySetCanceled(token);
            }
        }
    }

    /// <summary>
    /// The AIMD step, once per interval: with demand for more, step up by one; if that step raised throughput by more
    /// than the threshold, keep stepping; if not, step back and hold for a while before probing again.
    /// </summary>
    internal void Adjust()
    {
        var throughput = Interlocked.Exchange(ref _bytes, 0) / _options.Interval.TotalSeconds;
        lock (_gate)
        {
            var busy = _bulkActive >= _limit || _wanted;
            _wanted = false;
            if (_congested || !busy)
            {
                _congested = false;
                _probing = false;
                _baseline = throughput;
                return;
            }

            if (_probing)
            {
                if (throughput > _baseline * (1 + _options.IncreaseThreshold))
                {
                    _baseline = throughput;
                    _probing = StepUp();
                }
                else
                {
                    _limit = Math.Max(1, _limit - 1); // that connection didn't help
                    _probing = false;
                    _hold = _options.ProbeAfterIntervals;
                }

                return;
            }

            if (_hold > 0)
            {
                _hold--;
                _baseline = throughput;
                return;
            }

            _baseline = throughput;
            _probing = StepUp();
        }
    }

    private bool StepUp()
    {
        if (_limit >= _options.MaxConcurrency)
        {
            return false;
        }

        _limit++;
        Dispatch();
        return true;
    }

    private sealed class Waiter
    {
        public TaskCompletionSource<TransferSlot> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public LinkedListNode<Waiter>? Node { get; set; }

        public CancellationTokenRegistration Registration { get; set; }

        public void Grant(TransferSlot slot)
        {
            // Called under the scheduler's lock: Unregister doesn't wait for a cancellation callback already running
            // (which would be waiting for that same lock); Dispose would, and deadlock.
            Registration.Unregister();
            if (!Completion.TrySetResult(slot))
            {
                slot.Dispose();
            }
        }
    }
}

/// <summary>A running transfer's place in the scheduler. Dispose it when the transfer ends.</summary>
public sealed class TransferSlot : IDisposable
{
    private readonly TransferScheduler _scheduler;
    private readonly bool _borrowed;
    private int _released;

    internal TransferSlot(TransferScheduler scheduler, TransferLane lane, bool borrowed)
    {
        _scheduler = scheduler;
        Lane = lane;
        _borrowed = borrowed;
    }

    /// <summary>The lane it runs in.</summary>
    public TransferLane Lane { get; }

    /// <summary>Counts bytes moved (for the throughput the limit adapts to).</summary>
    public void Moved(long bytes) => _scheduler.Moved(bytes);

    /// <summary>The transfer failed in a way that suggests congestion (timeout, 5xx, 503 SlowDown).</summary>
    public void Congested() => _scheduler.ReportCongestion();

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            _scheduler.Release(reserved: Lane == TransferLane.Interactive && !_borrowed, borrowed: _borrowed);
        }
    }
}
