using MessageProtocol;

namespace DRPC.Shared.Message;

/// <summary>
/// Cancels an in-flight call. Sent only after the <see cref="Network.RpcPeerFeatures.Cancellation"/> feature was negotiated,
/// at most once per call; the peer answers the original request exactly once regardless (with
/// <see cref="RpcErrorCode.Cancelled"/> when the handler stopped on the cancellation).
/// </summary>
[MessageProtocol.Message(MessageProtocol.MessageKind.Standalone, 6, MessageProtocol.MessageCategory.Category1)]
public partial class ProcedureCallCancelMessage
{
    /// <summary>The <see cref="ProcedureCallRequestMessageV2.CallId"/> to cancel.</summary>
    public long CallId { get; private set; }

    /// <summary>Creates an empty message (required by the wire deserializer).</summary>
    public ProcedureCallCancelMessage()
    {
    }

    /// <summary>Creates a cancel message for the given call.</summary>
    public ProcedureCallCancelMessage(long callId)
    {
        CallId = callId;
    }
}
