using MessageProtocol;

namespace DRPC.Shared.Message;

/// <summary>
/// Application-level peer identity, sent once per connection after the hello/ack exchange when both ends advertised
/// <see cref="Network.RpcPeerFeatures.PeerIdentity"/>. Transport authentication (certificates, handshake, rotation) is
/// the communication layer's job — this message only carries who the peer says it is, which the receiving end checks
/// against its allowlist. A peer that never sends one is a pre-4.0 peer: identity stays unnegotiated and nothing about
/// the call path changes.
/// </summary>
[MessageProtocol.Message(MessageProtocol.MessageKind.Standalone, 7, MessageProtocol.MessageCategory.Category1)]
public partial class RpcPeerIdentityMessage
{
    /// <summary>The sender's application identity. Empty when the sender has no configured id.</summary>
    public string PeerId { get; private set; } = string.Empty;

    /// <summary>The sender's application role. Empty when the sender has no configured role.</summary>
    public string PeerRole { get; private set; } = string.Empty;

    /// <summary>Creates an empty message (required by the wire deserializer).</summary>
    public RpcPeerIdentityMessage()
    {
    }

    /// <summary>Creates an identity message.</summary>
    public RpcPeerIdentityMessage(string peerId, string peerRole)
    {
        PeerId = peerId ?? string.Empty;
        PeerRole = peerRole ?? string.Empty;
    }
}
