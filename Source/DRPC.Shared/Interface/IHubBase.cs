using DRPC.Shared.Message;

namespace DRPC.Shared.Interface;

/// <summary>
/// The contract the hub runtime exposes to the inbound path (<see cref="DRPCMessageHandler"/>).
/// </summary>
public interface IHubBase
{
    /// <summary>Handles an inbound RPC request message.</summary>
    void OnReceiveRPCRequestMessage(ProcedureCallRequestMessage message);

    /// <summary>Handles an inbound RPC response message.</summary>
    void OnReceiveRPCResponseMessage(ProcedureCallResponseMessage message);

    /// <summary>Handles an inbound RPC error message.</summary>
    void OnReceiveRPCErrorMessage(ProcedureCallErrorMessage message);

    /// <summary>Handles a request in the cancellable layout (default: ignored — only negotiating hubs see it).</summary>
    void OnReceiveRPCRequestMessage(ProcedureCallRequestMessageV2 message)
    {
    }

    /// <summary>Handles a cancel for an in-flight call (default: ignored).</summary>
    void OnReceiveProcedureCallCancelMessage(ProcedureCallCancelMessage message)
    {
    }

    /// <summary>Handles the peer's contract/feature hello (default: ignored, so an implementation without negotiation keeps working).</summary>
    void OnReceivePeerHelloMessage(RpcPeerHelloMessage message)
    {
    }

    /// <summary>Handles the peer's answer to our hello (default: ignored).</summary>
    void OnReceivePeerHelloAckMessage(RpcPeerHelloAckMessage message)
    {
    }

    /// <summary>Handles the peer's application identity (default: ignored — only identity-configured hubs act on it).</summary>
    void OnReceivePeerIdentityMessage(RpcPeerIdentityMessage message)
    {
    }

    /// <summary>Handles the answer to our identity (default: ignored).</summary>
    void OnReceivePeerIdentityAckMessage(RpcPeerIdentityAckMessage message)
    {
    }

    /// <summary>Fails all pending outgoing RPCs with <paramref name="reason"/>.</summary>
    void CancelPendingCalls(Exception reason);

    /// <summary>Notifies that the session has ended. Cancels pending calls, then raises the <c>Disconnected</c> event (once).</summary>
    void NotifyDisconnected(Exception? reason);

    /// <summary>
    /// Disconnection notification that carries the cause (sibling proposal P4 — e.g. a
    /// <c>FlowControl</c> backpressure signal). The default implementation delegates to the
    /// cause-less overload (compatible with existing implementations).
    /// </summary>
    void NotifyDisconnected(Exception? reason, Communication.Shared.Connection.DisconnectReason disconnectReason)
        => NotifyDisconnected(reason);

    /// <summary>
    /// Final settle of an opt-in session resume that gave up (reconnect attempts exhausted or disposed): fails pending
    /// calls with <c>SessionLost</c> and raises <c>Disconnected</c> once, so a resumed hub still ends like a normal one.
    /// </summary>
    void AbandonSessionResume(string reason)
    {
        NotifyDisconnected(new InvalidOperationException(reason));
    }
}
