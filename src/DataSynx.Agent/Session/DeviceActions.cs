using DataSynx.Keys;
using DataSynx.Protocol.Account.V1;
using DataSynx.Protocol.Agent.V1;
using Google.Protobuf;
using Grpc.Core;

namespace DataSynx.Agent.Session;

/// <summary>
/// The account's devices for the app's preferences (F-8.4): listed with their names opened here (the server only has
/// them sealed, D-50), renamed (sealed here), and another device revoked. This device leaves by signing out.
/// </summary>
/// <param name="devices">The server's device service.</param>
/// <param name="account">The unlocked account keys (to open and seal names).</param>
/// <param name="auth">The current access token as call headers.</param>
public sealed class DeviceActions(DeviceService.DeviceServiceClient devices, AccountKeys account, Func<Metadata> auth)
{
    /// <summary>The live devices, this one first, then by name.</summary>
    public async Task<IReadOnlyList<AccountDevice>> ListAsync(CancellationToken cancellationToken)
    {
        var response = await devices.ListDevicesAsync(new ListDevicesRequest(), auth(), cancellationToken: cancellationToken).ConfigureAwait(false);
        return [.. response.Devices.Where(d => d.RevokedUnixSeconds == 0)
            .Select(d =>
            {
                var id = new Guid(d.DeviceId.Span, bigEndian: true);
                return new AccountDevice
                {
                    DeviceId = d.DeviceId,
                    Name = NameOf(id, d.EncName),
                    CreatedUnixSeconds = d.CreatedUnixSeconds,
                    LastSeenUnixSeconds = d.LastSeenUnixSeconds,
                    Current = d.Current,
                };
            })
            .OrderByDescending(d => d.Current).ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>A device's name, or a placeholder when it has none yet or it doesn't open (tampered, or sealed by mistake).</summary>
    private string NameOf(Guid id, ByteString sealedName)
    {
        try
        {
            return account.OpenDeviceName(id, sealedName.Span) ?? "(no name yet)";
        }
        catch (InvalidDataException)
        {
            return "(name can't be read)";
        }
    }

    /// <summary>Renames a device (its name sealed here).</summary>
    public async Task RenameAsync(Guid deviceId, string name, CancellationToken cancellationToken)
    {
        var trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length is 0 or > 100)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "A device's name is 1–100 characters."));
        }

        await devices.RenameDeviceAsync(new RenameDeviceRequest { DeviceId = Id(deviceId), EncName = ByteString.CopyFrom(account.SealDeviceName(deviceId, trimmed)) },
            auth(), cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Revokes another device: its sessions end and it can't sign in again without approval.</summary>
    public async Task RevokeAsync(Guid deviceId, CancellationToken cancellationToken)
    {
        var current = (await devices.ListDevicesAsync(new ListDevicesRequest(), auth(), cancellationToken: cancellationToken).ConfigureAwait(false))
            .Devices.FirstOrDefault(d => d.Current);
        if (current is not null && new Guid(current.DeviceId.Span, bigEndian: true) == deviceId)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "That's this device. Sign out instead."));
        }

        await devices.RevokeDeviceAsync(new RevokeDeviceRequest { DeviceId = Id(deviceId) }, auth(), cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static ByteString Id(Guid id) => ByteString.CopyFrom(id.ToByteArray(bigEndian: true));
}
