using MessageProtocol;

namespace DRPC.Shared.Message;

/// <summary>
/// Contract/feature hello, sent once per connection right after the hub is created so both ends can agree on the
/// optional features (cancellation, deadline budget) and detect contract drift. A peer that never sends one is a
/// legacy peer: every negotiated feature stays off and calls keep the pre-negotiation wire path.
/// </summary>
[MessageProtocol.Message(MessageProtocol.MessageKind.Standalone, 3, MessageProtocol.MessageCategory.Category1)]
public partial class RpcPeerHelloMessage
{
    /// <summary>The sender's <see cref="Network.RpcContract.Version"/>.</summary>
    public int ContractVersion { get; private set; }

    /// <summary>The sender's supported feature bits (<see cref="Network.RpcPeerFeatures"/>).</summary>
    public uint FeatureFlags { get; private set; }

    /// <summary>16 hex characters aggregating the sender's registered MethodId→signature table. Empty = unhashed peer.</summary>
    public string ContractHash { get; private set; } = string.Empty;

    /// <summary>Creates an empty message (required by the wire deserializer).</summary>
    public RpcPeerHelloMessage()
    {
    }

    /// <summary>Creates a hello message.</summary>
    public RpcPeerHelloMessage(int contractVersion, uint featureFlags, string contractHash)
    {
        ContractVersion = contractVersion;
        FeatureFlags = featureFlags;
        ContractHash = contractHash ?? string.Empty;
    }
}
