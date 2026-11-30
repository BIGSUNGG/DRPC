using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Communication.Shared.Streaming;

namespace DRPC.Shared.Network;

/// <summary>
/// The one route DRPC opens for a server→client download stream (F07a). A listener that whitelists
/// <see cref="StreamOptions.AllowedRoutes"/> must include it, otherwise DS_Communication refuses the open with
/// <see cref="StreamAbortReason.RouteRejected"/> before the handler ever runs.
/// </summary>
public static class RpcDownloadStream
{
    /// <summary>The inbound route of an RPC download stream.</summary>
    public const string Route = "drpc/stream/1";
}

/// <summary>One frame of an RPC stream: its tag plus the bytes it carried.</summary>
internal readonly struct RpcStreamFrame
{
    public RpcStreamFrame(byte tag, byte[] payload)
    {
        Tag = tag;
        Payload = payload;
    }

    public byte Tag { get; }
    public byte[] Payload { get; }
}

/// <summary>
/// The envelope DRPC writes inside one DS_Communication stream. DS_Communication carries an ordered byte stream and
/// nothing else — it has no idea where one element ends — so this layer only adds the framing: one
/// <c>[tag][int32 length][payload]</c> frame per request, element or fault. Element payloads stay exactly the
/// MessageProtocol bytes the same method's return value would use on the ordinary response path, and flow control
/// stays entirely DS_Communication's (credit windows, chunking, reset).
/// </summary>
internal static class RpcStreamFrames
{
    /// <summary>Opener → acceptor: <c>[int32 methodId][int64 callId][parameter bytes]</c>. Sent once, first.</summary>
    internal const byte TagRequest = 1;

    /// <summary>One MessageProtocol-serialized element, in either direction.</summary>
    internal const byte TagElement = 2;

    /// <summary>Acceptor → opener: <c>[int32 errorCode][UTF8 message]</c> — the stream's own error response.</summary>
    internal const byte TagFault = 3;

    /// <summary>Acceptor → opener: the ordinary response payload of an upload stream's method (F07b).</summary>
    internal const byte TagResponse = 4;

    /// <summary>Frame prefix: one tag byte and a little-endian payload length.</summary>
    internal const int HeaderBytes = 5;

    /// <summary>
    /// Largest frame payload accepted from the peer. A peer controls the length prefix, so it is a memory bound before it
    /// is a protocol rule; the same 4MB DS_Communication's default <c>MaxFrameLength</c> uses for an ordinary message.
    /// </summary>
    internal const int MaxPayloadBytes = 4 * 1024 * 1024;

    internal static async ValueTask WriteAsync(IStreamHandle stream, byte tag, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        // One frame, one WriteAsync: the surrounding chunks are DS_Communication's business (credit + MaxChunkBytes), and
        // a single write keeps a tag from ever landing in a frame of its own.
        byte[] frame = new byte[HeaderBytes + payload.Length];
        frame[0] = tag;
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(1), payload.Length);
        payload.CopyTo(frame.AsMemory(HeaderBytes));
        await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads one frame, or null when the peer half-closed the stream cleanly.</summary>
    internal static async ValueTask<RpcStreamFrame?> ReadAsync(IStreamHandle stream, CancellationToken cancellationToken)
    {
        byte[] header = new byte[HeaderBytes];
        int filled = await ReadExactAsync(stream, header, cancellationToken).ConfigureAwait(false);
        if (filled == 0)
        {
            return null;
        }

        if (filled < HeaderBytes)
        {
            throw new InvalidDataException("The RPC download stream ended inside a frame header.");
        }

        int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
        if (length < 0 || length > MaxPayloadBytes)
        {
            throw new InvalidDataException($"The RPC download stream declared an invalid frame length ({length} bytes).");
        }

        byte[] payload = length == 0 ? Array.Empty<byte>() : new byte[length];
        if (length > 0 && await ReadExactAsync(stream, payload, cancellationToken).ConfigureAwait(false) < length)
        {
            throw new InvalidDataException("The RPC download stream ended inside a frame payload.");
        }

        return new RpcStreamFrame(header[0], payload);
    }

    static async ValueTask<int> ReadExactAsync(IStreamHandle stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.Slice(offset), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return offset;
            }

            offset += read;
        }

        return offset;
    }

    internal static byte[] EncodeRequest(int methodId, long callId, ReadOnlySpan<byte> parameters)
    {
        byte[] payload = new byte[12 + parameters.Length];
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(0), methodId);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(4), callId);
        parameters.CopyTo(payload.AsSpan(12));
        return payload;
    }

    internal static (int MethodId, long CallId, byte[] Parameters) DecodeRequest(byte[] payload)
    {
        if (payload.Length < 12)
        {
            throw new InvalidDataException("The RPC download-stream request frame is truncated.");
        }

        int methodId = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(0));
        long callId = BinaryPrimitives.ReadInt64LittleEndian(payload.AsSpan(4));
        byte[] parameters = payload.Length == 12 ? Array.Empty<byte>() : payload.AsSpan(12).ToArray();
        return (methodId, callId, parameters);
    }

    internal static byte[] EncodeFault(int errorCode, string message)
    {
        byte[] text = Encoding.UTF8.GetBytes(message ?? string.Empty);
        byte[] payload = new byte[4 + text.Length];
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(0), errorCode);
        text.CopyTo(payload.AsSpan(4));
        return payload;
    }

    internal static (int ErrorCode, string Message) DecodeFault(byte[] payload)
    {
        if (payload.Length < 4)
        {
            throw new InvalidDataException("The RPC download-stream fault frame is truncated.");
        }

        int errorCode = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(0));
        string message = payload.Length == 4 ? string.Empty : Encoding.UTF8.GetString(payload, 4, payload.Length - 4);
        return (errorCode, message);
    }
}
