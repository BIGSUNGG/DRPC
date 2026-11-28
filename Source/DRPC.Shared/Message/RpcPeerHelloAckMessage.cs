using MessageProtocol;

namespace DRPC.Shared.Message;

/// <summary>
/// Answer to <see cref="RpcPeerHelloMessage"/>. Same payload; the separate message id keeps the exchange
/// unambiguous (a hello never acknowledges another hello, so neither end can ping-pong).
/// </summary>
[MessageProtocol.Message(MessageProtocol.MessageKind.Standalone, 4, MessageProtocol.MessageCategory.Category1)]
public partial class RpcPeerHelloAckMessage
{
    /// <summary>The sender's <see cref="Network.RpcContract.Version"/>.</summary>
    public int ContractVersion { get; private set; }

    /// <summary>The sender's supported feature bits (<see cref="Network.RpcPeerFeatures"/>).</summary>
    public uint FeatureFlags { get; private set; }

    /// <summary>16 hex characters aggregating the sender's registered MethodId→signature table. Empty = unhashed peer.</summary>
    public string ContractHash { get; private set; } = string.Empty;

    /// <summary>Creates an empty message (required by the wire deserializer).</summary>
    public RpcPeerHelloAckMessage()
    {
    }

    /// <summary>Creates a hello-ack message.</summary>
    public RpcPeerHelloAckMessage(int contractVersion, uint featureFlags, string contractHash)
    {
        ContractVersion = contractVersion;
        FeatureFlags = featureFlags;
        ContractHash = contractHash ?? string.Empty;
    }
}
