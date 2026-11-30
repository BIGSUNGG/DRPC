namespace DRPC.Shared.Network;

/// <summary>
/// The RPC contract's version and feature-flag vocabulary. Both ends exchange these in the peer hello; only the
/// intersection of <see cref="RpcPeerFeatures"/> is enabled, so an end that does not advertise a feature keeps the
/// pre-negotiation path for it.
/// </summary>
/// <remarks>
/// <see cref="Version"/> is a code constant, not a package version: bump it when the meaning of an existing message
/// changes (new messages are additive and need no bump). A mismatch never blocks calls by default — it only raises
/// <c>rpc.peer.contract_mismatch</c> and a one-time diagnostic log.
/// </remarks>
public static class RpcContract
{
    /// <summary>The contract layout version this runtime speaks.</summary>
    public const int Version = 2;

    /// <summary>The features this runtime supports. Peers intersect this with their own flags.</summary>
    public const RpcPeerFeatures LocalFeatures =
        RpcPeerFeatures.Cancellation | RpcPeerFeatures.DeadlineBudget | RpcPeerFeatures.PeerIdentity;

    /// <summary>Placeholder hash for a hub that never published a contract (hand-built hubs, tests).</summary>
    public const string UnhashedContract = "";

    /// <summary>
    /// Aggregates a generated contract descriptor (sorted <c>MethodId=signature-hash</c> entries) into the 16
    /// hex-character value carried by the hello. FNV-1a 64: stable across processes and runtimes, unlike
    /// <see cref="string.GetHashCode()"/>.
    /// </summary>
    public static string ComputeHash(string contractDescriptor)
    {
        if (string.IsNullOrEmpty(contractDescriptor))
        {
            return UnhashedContract;
        }

        unchecked
        {
            ulong hash = 14695981039346656037UL;
            foreach (char c in contractDescriptor)
            {
                hash ^= c;
                hash *= 1099511628211UL;
            }

            return hash.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}

/// <summary>
/// Optional wire features negotiated through the peer hello. Only bits both ends advertise are enabled; an
/// unsupported feature is silently inactive (never an error).
/// </summary>
[System.Flags]
public enum RpcPeerFeatures : uint
{
    /// <summary>No optional feature is active — the pre-negotiation wire path, unchanged.</summary>
    None = 0,

    /// <summary>Outgoing cancellation tokens are propagated as a cancel message (and V2 requests carry a call id the peer can cancel).</summary>
    Cancellation = 0x1,

    /// <summary>Per-call deadlines travel in the request's <c>DeadlineUnixMs</c>.</summary>
    DeadlineBudget = 0x2,

    /// <summary>
    /// The peer id/role exchange (<c>RpcPeerIdentityMessage</c> / <c>RpcPeerIdentityAckMessage</c>) is allowed. The bit is
    /// advertised unconditionally; the messages only travel when identity options are configured, so a peer with no
    /// configured identity exchanges nothing and an old peer never sees an id it does not understand.
    /// </summary>
    PeerIdentity = 0x4,

    /// <summary>
    /// Server→client download streams (F07a) are allowed: the caller may open a stream to enumerate an
    /// <c>IAsyncEnumerable&lt;T&gt;</c> contract method. Advertised only when <c>RpcEndpointOptions.Streams</c> is configured,
    /// so an endpoint that never enabled the stream channel keeps the pre-F07 hello bits.
    /// </summary>
    DownloadStreams = 0x8,

    /// <summary>
    /// Client→server upload streams (F07b) are allowed: an <c>IAsyncEnumerable&lt;T&gt;</c> parameter of a contract method
    /// becomes a stream the caller writes and the handler consumes. Advertised under the same rule as
    /// <see cref="DownloadStreams"/>, and the intersection decides, so a peer without the bit never receives an upload stream.
    /// </summary>
    UploadStreams = 0x10,
}
