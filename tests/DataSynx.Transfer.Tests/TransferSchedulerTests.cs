using System.Diagnostics;
using DataSynx.Transfer.Scheduling;

namespace DataSynx.Transfer.Tests;

/// <summary>The transfer scheduler's lanes, limits, pause and AIMD (F-5.7).</summary>
public sealed class TransferSchedulerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A scheduler whose timer never fires: the tests call <c>Adjust</c> themselves.</summary>
    private static TransferScheduler Manual(int initial = 4, int max = 16, int interactive = 2) =>
        new(new SchedulerOptions { InitialConcurrency = initial, MaxConcurrency = max, InteractiveSlots = interactive, Interval = TimeSpan.FromDays(1), ProbeAfterIntervals = 3 });

    [Fact]
    public async Task Bulk_transfers_wait_beyond_the_limit_and_start_as_slots_free()
    {
        using var s = Manual(initial: 2);
        var a = await s.AcquireAsync(TransferLane.Bulk, Ct);
        var b = await s.AcquireAsync(TransferLane.Bulk, Ct);
        var c = s.AcquireAsync(TransferLane.Bulk, Ct).AsTask();
        Assert.False(c.IsCompleted);
        Assert.Equal((0, 2), s.Active);

        a.Dispose();
        a.Dispose(); // twice is harmless
        (await c.WaitAsync(TimeSpan.FromSeconds(5), Ct)).Dispose();
        b.Dispose();
        Assert.Equal((0, 0), s.Active);
    }

    [Fact]
    public async Task Interactive_transfers_have_slots_bulk_can_never_take_and_go_first()
    {
        using var s = Manual(initial: 2, interactive: 2);
        var bulk = new List<TransferSlot> { await s.AcquireAsync(TransferLane.Bulk, Ct), await s.AcquireAsync(TransferLane.Bulk, Ct) };
        var queuedBulk = s.AcquireAsync(TransferLane.Bulk, Ct).AsTask();

        // Bulk is full, yet two interactive transfers start at once; a third waits.
        var i1 = Now(s, TransferLane.Interactive);
        var i2 = Now(s, TransferLane.Interactive);
        var i3 = s.AcquireAsync(TransferLane.Interactive, Ct).AsTask();
        Assert.False(i3.IsCompleted);
        Assert.Equal((2, 2), s.Active);

        // A freed bulk slot goes to the waiting interactive transfer before the waiting bulk one.
        bulk[0].Dispose();
        var borrowed = await i3.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.False(queuedBulk.IsCompleted);
        Assert.Equal((3, 1), s.Active);

        // When the borrowed slot comes back, bulk gets it.
        borrowed.Dispose();
        (await queuedBulk.WaitAsync(TimeSpan.FromSeconds(5), Ct)).Dispose();
        i1.Dispose();
        i2.Dispose();
        bulk[1].Dispose();
        Assert.Equal((0, 0), s.Active);
    }

    [Fact]
    public async Task Interactive_transfers_borrow_idle_bulk_slots()
    {
        using var s = Manual(initial: 3, interactive: 1);
        var slots = new List<TransferSlot>();
        for (var i = 0; i < 4; i++)
        {
            slots.Add(Now(s, TransferLane.Interactive)); // 1 reserved + 3 borrowed
        }

        Assert.Equal((4, 0), s.Active);
        Assert.False(s.AcquireAsync(TransferLane.Bulk, Ct).AsTask().IsCompleted);
        slots.ForEach(x => x.Dispose());
    }

    [Fact]
    public async Task Paused_transfers_dont_start_until_resumed_and_waiters_can_give_up()
    {
        using var s = Manual();
        s.Pause();
        Assert.True(s.IsPaused);
        var waiting = s.AcquireAsync(TransferLane.Interactive, Ct).AsTask();
        await Task.Delay(50, Ct);
        Assert.False(waiting.IsCompleted);
        s.Resume();
        (await waiting.WaitAsync(TimeSpan.FromSeconds(5), Ct)).Dispose();

        s.Pause();
        using var cts = new CancellationTokenSource();
        var cancelled = s.AcquireAsync(TransferLane.Bulk, cts.Token).AsTask();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        s.Resume();
        Assert.Equal((0, 0), s.Active);
    }

    /// <summary>A slot that must be free right now (no waiting).</summary>
    private static TransferSlot Now(TransferScheduler s, TransferLane lane)
    {
        var acquire = s.AcquireAsync(lane, Ct).AsTask();
        Assert.True(acquire.IsCompletedSuccessfully, $"A {lane} transfer had to wait.");
        return acquire.Result;
    }

    private static async Task<List<TransferSlot>> FillAsync(TransferScheduler s)
    {
        var slots = new List<TransferSlot>();
        for (var i = 0; i < s.Limit; i++)
        {
            slots.Add(await s.AcquireAsync(TransferLane.Bulk, Ct));
        }

        return slots;
    }

    [Fact]
    public async Task The_limit_steps_up_while_each_step_pays_and_steps_back_and_holds_when_it_doesnt()
    {
        using var s = Manual(initial: 4, max: 16);
        var slots = await FillAsync(s);
        var pending = Enumerable.Range(0, 20).Select(_ => s.AcquireAsync(TransferLane.Bulk, Ct).AsTask()).ToList(); // more demand than any limit

        void Interval(long bytes, TransferSlot slot)
        {
            slot.Moved(bytes);
            s.Adjust();
        }

        Interval(400, slots[0]);
        Assert.Equal(5, s.Limit);                 // first look: step up
        Interval(500, slots[0]);
        Assert.Equal(6, s.Limit);                 // +25%: keep going
        Interval(520, slots[0]);
        Assert.Equal(5, s.Limit);                 // +4% (under 5%): step back and hold
        for (var i = 0; i < 3; i++)
        {
            Interval(520, slots[0]);
            Assert.Equal(5, s.Limit);             // holding
        }

        Interval(520, slots[0]);
        Assert.Equal(6, s.Limit);                 // probe again after the hold

        // Congestion halves at once, once per interval.
        slots[0].Congested();
        slots[1].Congested();
        Assert.Equal(3, s.Limit);
        Interval(100, slots[0]);
        Assert.Equal(3, s.Limit);                 // the interval after a halving only measures
        slots.ForEach(x => x.Dispose());
        foreach (var p in pending.Where(t => t.IsCompletedSuccessfully))
        {
            (await p).Dispose();
        }
    }

    [Fact]
    public async Task Without_demand_the_limit_stays_and_it_never_passes_the_maximum()
    {
        using var s = Manual(initial: 4, max: 5);
        for (var i = 0; i < 3; i++)
        {
            s.Adjust();
            Assert.Equal(4, s.Limit); // nothing waiting, nothing running: nothing to learn
        }

        var slots = await FillAsync(s);
        var pending = Enumerable.Range(0, 10).Select(_ => s.AcquireAsync(TransferLane.Bulk, Ct).AsTask()).ToList();
        for (var i = 0; i < 10; i++)
        {
            slots[0].Moved(1000L * (i + 1) * (i + 1));
            s.Adjust();
        }

        Assert.Equal(5, s.Limit);
        slots.ForEach(x => x.Dispose());
        Assert.NotEmpty(pending);
    }

    [Fact]
    public async Task Grants_racing_cancellations_never_deadlock_or_leak_a_slot()
    {
        // A slot freed at the very moment its next waiter gives up, over and over, from two threads at once (dedicated
        // threads, so a busy thread pool can't slow it down).
        using var s = Manual(initial: 1, interactive: 0);
        using var go = new Barrier(2);
        var rounds = 1500;
        var waiters = new Task<TransferSlot>[rounds];
        var sources = new CancellationTokenSource[rounds];
        var held = new TransferSlot[rounds];
        var releaser = new Thread(() =>
        {
            for (var i = 0; i < rounds; i++)
            {
                go.SignalAndWait();
                held[i].Dispose();
                go.SignalAndWait();
            }
        });
        var canceller = new Thread(() =>
        {
            for (var i = 0; i < rounds; i++)
            {
                held[i] = s.AcquireAsync(TransferLane.Bulk, Ct).AsTask().GetAwaiter().GetResult();
                sources[i] = new CancellationTokenSource();
                waiters[i] = s.AcquireAsync(TransferLane.Bulk, sources[i].Token).AsTask();
                go.SignalAndWait();
                sources[i].Cancel();
                go.SignalAndWait();
                if (waiters[i].IsCompletedSuccessfully)
                {
                    waiters[i].Result.Dispose(); // granted first: give it back
                }
            }
        });
        releaser.Start();
        canceller.Start();
        var run = Task.Run(() =>
        {
            canceller.Join();
            releaser.Join();
        }, Ct);
        await run.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        Array.ForEach(sources, c => c.Dispose());
        Assert.Equal((0, 0), s.Active);
    }

    [Fact]
    public async Task A_bandwidth_cap_holds_transfers_to_its_rate()
    {
        var limiter = new BandwidthLimiter(4 * 1024 * 1024);
        var watch = Stopwatch.StartNew();
        await using (var throttled = new ThrottledStream(Stream.Null, limiter))
        {
            await throttled.WriteAsync(new byte[2 * 1024 * 1024], Ct);
        }

        // 2 MiB at 4 MiB/s: about half a second (less the 100 ms burst).
        Assert.InRange(watch.Elapsed.TotalSeconds, 0.3, 1.5);

        limiter.BytesPerSecond = 0; // lifted
        watch.Restart();
        long counted = 0;
        await using (var unthrottled = new ThrottledStream(new MemoryStream(new byte[8 * 1024 * 1024]), limiter, n => counted += n))
        {
            await unthrottled.CopyToAsync(Stream.Null, Ct);
        }

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1));
        Assert.Equal(8 * 1024 * 1024, counted);
    }
}
