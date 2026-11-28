using System.Globalization;
using DataSynx.Protocol.Account.V1;
using Grpc.Core;
using Grpc.Core.Interceptors;

namespace DataSynx.Api.Accounts;

/// <summary>
/// Applies the rate limits (F-3.7) to every unauthenticated account call, by request type, before the call runs, and
/// turns <see cref="RateLimitedException"/> (from a limit or a login lockout) into <c>RESOURCE_EXHAUSTED</c> with a
/// <c>retry-after</c> trailer (seconds).
/// </summary>
public sealed class AbuseInterceptor(RateLimiter limits) : Interceptor
{
    /// <inheritdoc />
    public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(continuation);
        try
        {
            await ApplyLimitsAsync(request, context).ConfigureAwait(false);
            return await continuation(request, context).ConfigureAwait(false);
        }
        catch (RateLimitedException e)
        {
            var seconds = Math.Max(1, (int)Math.Ceiling(e.RetryAfter.TotalSeconds));
            throw new RpcException(new Status(StatusCode.ResourceExhausted, e.Message), new Metadata { { "retry-after", seconds.ToString(CultureInfo.InvariantCulture) } });
        }
    }

    private async Task ApplyLimitsAsync(object? request, ServerCallContext context)
    {
        var ip = ClientNetwork.LimitKey(ClientNetwork.Address(context.GetHttpContext()));
        var ct = context.CancellationToken;
        switch (request)
        {
            case RegisterRequest:
                await limits.HitAsync("register.ip", ip, ct).ConfigureAwait(false);
                break;
            case VerifyEmailRequest:
                await limits.HitAsync("verify-email.ip", ip, ct).ConfigureAwait(false);
                break;
            case ResendVerificationRequest:
                await limits.HitAsync("resend.ip", ip, ct).ConfigureAwait(false);
                break;
            case PreLoginRequest p:
                await limits.HitAsync("prelogin.ip", ip, ct).ConfigureAwait(false);
                await limits.HitAsync("prelogin.email", RateLimiter.EmailKey(p.Email), ct).ConfigureAwait(false);
                break;
            case LoginRequest:
                await limits.HitAsync("login.ip", ip, ct).ConfigureAwait(false); // per address: the lockout
                break;
            case CompleteMfaRequest or KeepAccountRequest: // both follow a correct password, with a token from it
                await limits.HitAsync("complete-mfa.ip", ip, ct).ConfigureAwait(false);
                break;
            case RefreshRequest:
                await limits.HitAsync("refresh.ip", ip, ct).ConfigureAwait(false);
                break;
            case StartRecoveryRequest r:
                await limits.HitAsync("start-recovery.ip", ip, ct).ConfigureAwait(false);
                await limits.HitAsync("start-recovery.email", RateLimiter.EmailKey(r.Email), ct).ConfigureAwait(false);
                if (r.SendEmailCode)
                {
                    await limits.HitAsync("recovery-email-code.email", RateLimiter.EmailKey(r.Email), ct).ConfigureAwait(false);
                }

                break;
            case CompleteRecoveryRequest:
                await limits.HitAsync("complete-recovery.ip", ip, ct).ConfigureAwait(false);
                break;
            case RequestDeviceApprovalRequest d:
                await limits.HitAsync("approval-request.ip", ip, ct).ConfigureAwait(false);
                await limits.HitAsync("approval-request.email", RateLimiter.EmailKey(d.Email), ct).ConfigureAwait(false);
                break;
            case GetDeviceApprovalRequest:
                await limits.HitAsync("approval-poll.ip", ip, ct).ConfigureAwait(false);
                break;
            case Protocol.Admin.V1.LoginRequest:
                await limits.HitAsync("admin-login.ip", ip, ct).ConfigureAwait(false); // per address: the lockout
                break;
            case Protocol.Admin.V1.SetupRequest or Protocol.Admin.V1.ConfirmSetupRequest:
                await limits.HitAsync("admin-setup.ip", ip, ct).ConfigureAwait(false);
                break;
        }
    }
}
