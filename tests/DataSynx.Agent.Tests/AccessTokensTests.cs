using DataSynx.Agent.Session;
using DataSynx.Keys;
using DataSynx.Protocol.Account.V1;
using DataSynx.Sync.Secrets;
using Grpc.Core;

namespace DataSynx.Agent.Tests;

/// <summary>
/// The access-token refresh loop (Session 48): it survives server errors, and it refreshes promptly after the computer
/// sleeps. Found when the new macOS app showed "401 Bad gRPC response": the agent had kept an expired token.
/// </summary>
public sealed class AccessTokensTests : IDisposable
{
    /// <summary>Only "now" moves (as across a sleep); timers and delays run in real time, as macOS's do.</summary>
    private sealed class WallClock : TimeProvider
    {
        private long _offsetTicks;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks));

        public void Jump(TimeSpan by) => Interlocked.Add(ref _offsetTicks, by.Ticks);
    }

    /// <summary>The account service's Refresh: each call takes the next scripted answer (an exception, or tokens).</summary>
    private sealed class FakeAccount(WallClock time) : CallInvoker
    {
        private readonly Lock _gate = new();
        private readonly Queue<Exception> _failures = new();
        private int _calls;

        public int Calls
        {
            get
            {
                lock (_gate)
                {
                    return _calls;
                }
            }
        }

        public void FailNext(Exception e)
        {
            lock (_gate)
            {
                _failures.Enqueue(e);
            }
        }

        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
        {
            Assert.Equal("Refresh", method.Name);
            Task<TResponse> answer;
            lock (_gate)
            {
                _calls++;
                answer = _failures.TryDequeue(out var failure)
                    ? Task.FromException<TResponse>(failure)
                    : Task.FromResult((TResponse)(object)new RefreshResponse
                    {
                        Session = new Protocol.Account.V1.Session
                        {
                            AccessToken = $"access-{_calls}",
                            RefreshToken = $"refresh-{_calls}",
                            AccessExpiresUnixSeconds = time.GetUtcNow().AddMinutes(15).ToUnixTimeSeconds(),
                        },
                    });
            }

            return new AsyncUnaryCall<TResponse>(answer, Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => [], () => { });
        }

        public override TResponse BlockingUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) => throw new NotSupportedException();

        public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) => throw new NotSupportedException();

        public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options) => throw new NotSupportedException();

        public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options) => throw new NotSupportedException();
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dsx-tokens-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly DeviceKeys _device = DeviceKeys.Generate();

    public void Dispose()
    {
        _device.Dispose();
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private (AccessTokens Tokens, FakeAccount Account, WallClock Time) Make()
    {
        var time = new WallClock();
        var account = new FakeAccount(time);
        var tokens = new AccessTokens(new AccountService.AccountServiceClient(account), new SessionStore(_dir, new InMemorySecretStore()), Guid.NewGuid(), _device, "refresh-0", time)
        {
            Recheck = TimeSpan.FromMilliseconds(50),
        };
        return (tokens, account, time);
    }

    private static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; !condition(); i++)
        {
            Assert.True(i < 300, $"Timed out waiting for {what}.");
            await Task.Delay(10, Ct);
        }
    }

    [Fact]
    public async Task A_server_error_is_retried_instead_of_ending_the_loop()
    {
        var (tokens, account, _) = Make();
        // What the server sends when its handler throws (its database timing out): Unknown, which the loop used to let
        // escape, so nothing refreshed again and the token ran out.
        account.FailNext(new RpcException(new Status(StatusCode.Unknown, "Exception was thrown by handler.")));
        account.FailNext(new RpcException(new Status(StatusCode.ResourceExhausted, "busy")));
        account.FailNext(new HttpRequestException("connection reset"));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = tokens.RunAsync(stop.Token); // no token yet: refreshes at once
        await Until(() => tokens.Current == "access-4", "a token after the failures");
        Assert.Equal(4, account.Calls);
        Assert.Equal("access-4", tokens.Current);
        Assert.False(running.IsCompleted);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public async Task After_a_sleep_the_token_is_refreshed_promptly()
    {
        var (tokens, account, time) = Make();
        tokens.Seed("fresh", time.GetUtcNow().AddMinutes(15));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = tokens.RunAsync(stop.Token);
        await Task.Delay(200, Ct);
        Assert.Equal(0, account.Calls); // 13 minutes to go: nothing to do

        time.Jump(TimeSpan.FromHours(1)); // asleep for an hour: the timers didn't count it
        // The new token itself, not the call count: the fake counts the call before the loop stores what it returned.
        await Until(() => tokens.Current == "access-1", "a refresh soon after waking");
        Assert.Equal(1, account.Calls);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public async Task A_refused_refresh_still_ends_the_session()
    {
        var (tokens, account, _) = Make();
        account.FailNext(new RpcException(new Status(StatusCode.Unauthenticated, "refresh token spent")));
        await Assert.ThrowsAsync<SessionEndedException>(() => tokens.RunAsync(Ct));
        Assert.Equal(1, account.Calls);
    }
}
