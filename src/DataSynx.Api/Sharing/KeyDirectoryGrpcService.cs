using DataSynx.Api.Accounts;
using DataSynx.Core.Accounts;
using DataSynx.Core.Formats;
using DataSynx.Protocol.Sharing.V1;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Npgsql;

namespace DataSynx.Api.Sharing;

/// <summary>
/// gRPC <c>KeyDirectoryService</c> (F-6.1): accounts' public identity keys, by account ID or email, and their history, so
/// a client can share with someone and explain a key change. Read-only (keys are published at registration and replaced
/// by recovery); rate-limited per caller, so the directory can't be used to sweep for addresses. The fingerprint is
/// computed here from the keys, never stored separately, and clients recompute it anyway.
/// </summary>
[Authorize(AuthenticationSchemes = AccessTokenAuthenticationHandler.SchemeName)]
public sealed class KeyDirectoryGrpcService(NpgsqlDataSource db, RateLimiter limits) : KeyDirectoryService.KeyDirectoryServiceBase
{
    /// <inheritdoc />
    public override async Task<GetPublicIdentityResponse> GetPublicIdentity(GetPublicIdentityRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var caller = AccessTokenAuthenticationHandler.Claims(context).AccountId;
        await limits.HitAsync("key-lookup.account", caller.ToString("N"), context.CancellationToken).ConfigureAwait(false);
        NpgsqlCommand cmd;
        switch (request.WhoCase)
        {
            case GetPublicIdentityRequest.WhoOneofCase.AccountId:
                cmd = db.CreateCommand(Select + " a.id = @who");
                cmd.Parameters.AddWithValue("who", Ids.Parse(request.AccountId, "account_id"));
                break;
            case GetPublicIdentityRequest.WhoOneofCase.Email:
                cmd = db.CreateCommand(Select + " a.email_normalized = @who");
                cmd.Parameters.AddWithValue("who", EmailAddresses.Normalize(request.Email) ?? throw new RpcException(new Status(StatusCode.InvalidArgument, "Not an email address.")));
                break;
            default:
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Give an account ID or an email address."));
        }

        await using (cmd)
        {
            await using var r = await cmd.ExecuteReaderAsync(context.CancellationToken).ConfigureAwait(false);
            if (!await r.ReadAsync(context.CancellationToken).ConfigureAwait(false))
            {
                throw new RpcException(new Status(StatusCode.NotFound, "No account with that address."));
            }

            return new GetPublicIdentityResponse { Identity = Identity(r.GetGuid(0), (byte[])r[2], (byte[])r[3], r.GetFieldValue<DateTimeOffset>(4)), Email = r.GetString(1) };
        }
    }

    /// <inheritdoc />
    public override async Task<GetIdentityHistoryResponse> GetIdentityHistory(GetIdentityHistoryRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var caller = AccessTokenAuthenticationHandler.Claims(context).AccountId;
        await limits.HitAsync("key-lookup.account", caller.ToString("N"), context.CancellationToken).ConfigureAwait(false);
        var account = Ids.Parse(request.AccountId, "account_id");
        var response = new GetIdentityHistoryResponse();
        await using var cmd = db.CreateCommand("""
            SELECT h.x25519_pub, h.ed25519_pub, h.valid_from FROM identity_key_history h JOIN accounts a ON a.id = h.account_id
            WHERE h.account_id = @a AND a.deletion_requested_at IS NULL ORDER BY h.valid_from
            """);
        cmd.Parameters.AddWithValue("a", account);
        await using var r = await cmd.ExecuteReaderAsync(context.CancellationToken).ConfigureAwait(false);
        while (await r.ReadAsync(context.CancellationToken).ConfigureAwait(false))
        {
            response.Identities.Add(Identity(account, (byte[])r[0], (byte[])r[1], r.GetFieldValue<DateTimeOffset>(2)));
        }

        return response.Identities.Count > 0 ? response : throw new RpcException(new Status(StatusCode.NotFound, "No such account."));
    }

    private const string Select = """
        SELECT a.id, a.email_normalized, h.x25519_pub, h.ed25519_pub, h.valid_from
        FROM accounts a JOIN identity_key_history h ON h.account_id = a.id AND h.valid_to IS NULL
        WHERE a.deletion_requested_at IS NULL AND
        """;

    private static PublicIdentity Identity(Guid account, byte[] x25519, byte[] ed25519, DateTimeOffset validFrom) => new()
    {
        AccountId = ByteString.CopyFrom(account.ToByteArray(bigEndian: true)),
        X25519Public = ByteString.CopyFrom(x25519),
        Ed25519Public = ByteString.CopyFrom(ed25519),
        Fingerprint = ByteString.CopyFrom(ShareGrant.IdentityFingerprint(x25519, ed25519)),
        ValidFromUnixSeconds = validFrom.ToUnixTimeSeconds(),
    };
}
