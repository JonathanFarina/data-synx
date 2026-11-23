using Google.Protobuf;
using Grpc.Core;

namespace DataSynx.Api.Sharing;

/// <summary>16-byte IDs on the wire (big-endian GUIDs).</summary>
internal static class Ids
{
    /// <summary>A required, non-empty ID; INVALID_ARGUMENT otherwise.</summary>
    public static Guid Parse(ByteString bytes, string field) =>
        bytes is { Length: 16 } && new Guid(bytes.Span, bigEndian: true) is var g && g != Guid.Empty
            ? g
            : throw new RpcException(new Status(StatusCode.InvalidArgument, $"{field} must be a 16-byte ID."));

    /// <summary>An optional ID: empty is null.</summary>
    public static Guid? Optional(ByteString bytes, string field) => bytes.Length == 0 ? null : Parse(bytes, field);

    /// <summary>An ID for the wire.</summary>
    public static ByteString Of(Guid id) => ByteString.CopyFrom(id.ToByteArray(bigEndian: true));

    /// <summary>An optional ID for the wire (empty for null).</summary>
    public static ByteString Of(Guid? id) => id is { } g ? Of(g) : ByteString.Empty;
}
