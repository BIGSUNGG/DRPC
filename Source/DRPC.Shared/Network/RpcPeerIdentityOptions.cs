namespace DRPC.Shared.Network;

/// <summary>
/// Application-level peer identity (F06): who this end claims to be, and which identities the receiving end accepts.
/// Opt-in — leave <see cref="RpcEndpointOptions.PeerIdentity"/> null and nothing identity-related reaches the wire.
/// </summary>
/// <remarks>
/// <para>
/// <b>Scope.</b> This is not transport authentication. Certificates, the handshake and rotation belong to the
/// communication layer (<c>RudpTlsOptions</c> / COM-F07); this type only names the application peer so a server can gate
/// calls by id/role, mirroring the "transport authenticates, RPC authorizes" split.
/// </para>
/// <para>
/// <b>One instance, per-connection answer.</b> A server shares one options instance across every accepted peer, so the
/// negotiated result lives on the hub (<see cref="HubBase.PeerId"/>, <see cref="HubBase.PeerRole"/>,
/// <see cref="HubBase.PeerIdentityRejectionReason"/>), never here.
/// </para>
/// <para>
/// <b>Negotiation.</b> Identity travels only when both ends advertised <see cref="RpcPeerFeatures.PeerIdentity"/>, which
/// requires <see cref="RpcEndpointOptions.EnableFeatureNegotiation"/> on the side that starts the hello. A peer that never
/// sends an identity is a pre-4.0 peer: when this end requires identity such a peer is refused instead of silently let in.
/// </para>
/// </remarks>
public sealed class RpcPeerIdentityOptions
{
    /// <summary>
    /// The id this end presents. null/empty presents no id (<see cref="PeerRole"/> may still be presented). Read once when
    /// the connection starts, so a change after connect has no effect on the current connection.
    /// </summary>
    public string? PeerId { get; set; }

    /// <summary>The role this end presents (for example <c>server</c>, <c>match-host</c>). null/empty presents no role.</summary>
    public string? PeerRole { get; set; }

    /// <summary>
    /// Accepted peer ids (ordinal, case-sensitive). Empty/null accepts any id. Setting this also requires the peer to
    /// present an identity (see <see cref="RequirePeerIdentity"/>).
    /// </summary>
    public IReadOnlyCollection<string>? AllowedPeerIds { get; set; }

    /// <summary>
    /// Accepted peer roles (ordinal, case-sensitive). Empty/null accepts any role. Setting this also requires the peer to
    /// present an identity (see <see cref="RequirePeerIdentity"/>).
    /// </summary>
    public IReadOnlyCollection<string>? AllowedPeerRoles { get; set; }

    /// <summary>
    /// When true, an unverified peer is refused: inbound calls answer <see cref="Message.RpcErrorCode.PermissionDenied"/>
    /// until the identity is verified, and a peer that cannot negotiate identity at all is disconnected at hello.
    /// Default <c>false</c> — identity is exchanged but nothing is enforced, so an existing deployment keeps working.
    /// An allowlist implies this: listing accepted identities is itself a requirement.
    /// </summary>
    public bool RequirePeerIdentity { get; set; }

    /// <summary>True when an unverified peer must be refused — <see cref="RequirePeerIdentity"/> or a configured allowlist.</summary>
    internal bool IsVerificationRequired
        => RequirePeerIdentity || AllowedPeerIds is { Count: > 0 } || AllowedPeerRoles is { Count: > 0 };

    /// <summary>
    /// Checks a presented identity against this policy. Returns null when accepted, otherwise the rejection reason that
    /// travels to the peer in <c>RpcPeerIdentityAckMessage.Reason</c> and closes the connection.
    /// </summary>
    internal string? ValidatePresented(string peerId, string peerRole)
    {
        if (string.IsNullOrEmpty(peerId) && string.IsNullOrEmpty(peerRole))
        {
            return "the peer presented no identity";
        }

        if (AllowedPeerIds is { Count: > 0 } ids && !Contains(ids, peerId))
        {
            return $"peer id '{peerId}' is not in the accepted list";
        }

        if (AllowedPeerRoles is { Count: > 0 } roles && !Contains(roles, peerRole))
        {
            return $"peer role '{peerRole}' is not in the accepted list";
        }

        return null;
    }

    private static bool Contains(IReadOnlyCollection<string> allowed, string value)
    {
        foreach (string entry in allowed)
        {
            if (string.Equals(entry, value, System.StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
