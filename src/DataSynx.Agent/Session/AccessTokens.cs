using DataSynx.Core.Accounts;
using DataSynx.Keys;
using DataSynx.Protocol.Account.V1;
using DataSynx.Sync.Secrets;
using Google.Protobuf;
using Grpc.Core;

namespace DataSynx.Agent.Session;

/// <summary>The session can't be refreshed any more (signed out elsewhere, device revoked, or the refresh token expired).</summary>
public sealed class SessionEndedException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// The agent's bearer token, kept fresh: refreshed with the device-signed refresh proof before it expires, with the new
/// single-use refresh token saved to the secret store at once (sync-and-transfer.md §1.11). Calls read the current token
/// through <see cref="Header"/>; <see cref="RunAsync"/> refreshes in the background, and a refused refresh ends it with
/// <see cref="SessionEndedException"/>.
/// </summary>
public sealed class AccessTokens(AccountService.AccountServiceClient account, SessionStore store, Guid deviceId, DeviceKeys device, string refreshToken, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private string _refreshToken = refreshToken;
    private string? _accessToken;
    private DateTimeOffset _expires = DateTimeOffset.MinValue;

    /// <summary>How long before expiry the token is refreshed.</summary>
    public TimeSpan Margin { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>The current access token (null before the first refresh).</summary>
    public string? Current
    {
        get
        {
            lock (_gate)
            {
                return _accessToken;
            }
        }
    }

    /// <summary>The <c>authorization</c> header with the current token.</summary>
    public Metadata Header() => new() { { "authorization", "Bearer " + (Current ?? string.Empty) } };

    /// <summary>Starts with a token the caller already has (just signed in).</summary>
    public void Seed(string accessToken, DateTimeOffset expires)
    {
        lock (_gate)
        {
            _accessToken = accessToken;
            _expires = expires;
        }
    }

    /// <summary>Gets a new access token now (and a new refresh token, which is saved before anything else).</summary>
    /// <exception cref="SessionEndedException">The server refused the refresh.</exception>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        string token;
        lock (_gate)
        {
            token = _refreshToken;
        }

        var now = _time.GetUtcNow().ToUnixTimeSeconds();
        RefreshResponse response;
        try
        {
            response = await account.RefreshAsync(new RefreshRequest
            {
                RefreshToken = token,
                DeviceId = ByteString.CopyFrom(deviceId.ToByteArray(bigEndian: true)),
                ProofUnixSeconds = now,
                ProofSignature = ByteString.CopyFrom(DeviceProof.SignRefresh(device.Signing, token, deviceId, now)),
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (RpcException e) when (e.StatusCode is StatusCode.Unauthenticated or StatusCode.PermissionDenied)
        {
            throw new SessionEndedException("This device's session has ended; sign in again.", e);
        }

        store.UpdateRefreshToken(response.Session.RefreshToken); // single use: the old one is spent
        lock (_gate)
        {
            _refreshToken = response.Session.RefreshToken;
            _accessToken = response.Session.AccessToken;
            _expires = DateTimeOffset.FromUnixTimeSeconds(response.Session.AccessExpiresUnixSeconds);
        }
    }

    /// <summary>Refreshes ahead of each expiry until cancelled; transient failures are retried with backoff.</summary>
    /// <exception cref="SessionEndedException">The server refused a refresh.</exception>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var retry = TimeSpan.FromSeconds(1);
        while (!cancellationToken.IsCancellationRequested)
        {
            DateTimeOffset expires;
            lock (_gate)
            {
                expires = _expires;
            }

            var wait = expires - Margin - _time.GetUtcNow();
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, _time, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                await RefreshAsync(cancellationToken).ConfigureAwait(false);
                retry = TimeSpan.FromSeconds(1);
            }
            catch (RpcException e) when (e.StatusCode is StatusCode.Unavailable or StatusCode.DeadlineExceeded or StatusCode.Internal && !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(retry, _time, cancellationToken).ConfigureAwait(false);
                retry = TimeSpan.FromTicks(Math.Min(retry.Ticks * 2, TimeSpan.FromMinutes(1).Ticks));
            }
        }
    }
}
