using MessageProtocol;

namespace DRPC.Shared.Message;

/// <summary>
/// Answer to <see cref="RpcPeerIdentityMessage"/>. A rejection carries the reason the receiving end used, is sent before
/// the connection is closed, and tells the presenting peer why it was refused (allowlist miss, malformed identity, …).
/// </summary>
[MessageProtocol.Message(MessageProtocol.MessageKind.Standalone, 8, MessageProtocol.MessageCategory.Category1)]
public partial class RpcPeerIdentityAckMessage
{
    /// <summary>True when the presented identity was accepted (or when this end does not check identities).</summary>
    public bool Accepted { get; private set; }

    /// <summary>Rejection reason; empty when <see cref="Accepted"/> is true.</summary>
    public string Reason { get; private set; } = string.Empty;

    /// <summary>Creates an empty message (required by the wire deserializer).</summary>
    public RpcPeerIdentityAckMessage()
    {
    }

    /// <summary>Creates an identity-ack message.</summary>
    public RpcPeerIdentityAckMessage(bool accepted, string reason)
    {
        Accepted = accepted;
        Reason = reason ?? string.Empty;
    }
}
