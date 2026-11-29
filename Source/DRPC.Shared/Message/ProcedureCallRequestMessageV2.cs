using MessageProtocol;

namespace DRPC.Shared.Message;

/// <summary>
/// RPC request used once the peer has negotiated at least one optional feature. It carries the same payload as
/// <see cref="ProcedureCallRequestMessage"/> plus the fields the negotiated features need: a 64-bit call id the peer can
/// cancel, and the call's deadline. A peer that never negotiated keeps receiving the original message, so the old layout
/// is untouched.
/// </summary>
[MessageProtocol.Message(MessageProtocol.MessageKind.Standalone, 5, MessageProtocol.MessageCategory.Category1)]
public partial class ProcedureCallRequestMessageV2
{
    /// <summary>Call identifier. 0 means a one-way request: the peer expects no response and cannot cancel it.</summary>
    public long CallId { get; private set; }

    /// <summary>The <c>[RemoteProcedure]</c> MethodId.</summary>
    public int MethodId { get; private set; }

    /// <summary>Serialized parameter payload. Empty when the call has no parameters.</summary>
    public byte[] ParameterData { get; private set; } = System.Array.Empty<byte>();

    /// <summary>The deadline as Unix milliseconds (UTC). 0 means no deadline — the peer's own limits apply.</summary>
    public long DeadlineUnixMs { get; private set; }

    /// <summary>Creates an empty message (required by the wire deserializer).</summary>
    public ProcedureCallRequestMessageV2()
    {
    }

    /// <summary>Creates a request message for the given call.</summary>
    public ProcedureCallRequestMessageV2(long callId, int methodId, byte[] parameterData, long deadlineUnixMs)
    {
        CallId = callId;
        MethodId = methodId;
        ParameterData = parameterData ?? System.Array.Empty<byte>();
        DeadlineUnixMs = deadlineUnixMs;
    }
}
