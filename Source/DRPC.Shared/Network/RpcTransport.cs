namespace DRPC.Shared.Network;

/// <summary>
/// Transport an endpoint runs over. Selected through <see cref="RpcEndpointOptions.Transport"/>; both transports carry
/// the same RPC wire (call/return/error messages serialized by DS_MessageProtocol) and differ only in what the
/// transport layer underneath guarantees.
/// <para>
/// <b>Rudp</b> (default) is DS_Communication's reliable UDP: per-call delivery modes (<see cref="RpcDeliveryMode"/>)
/// map onto real transport priorities, DTLS 1.2 encrypts packets, and session resume (<see cref="RpcEndpointOptions.SessionResume"/>)
/// is available. <b>Tcp</b> is DS_Communication's stream transport: delivery is always reliable and ordered, the
/// configured delivery mode no longer changes anything, TLS 1.2/1.3 protects the stream, and there is no resume.
/// </para>
/// </summary>
public enum RpcTransport
{
    /// <summary>
    /// Reliable UDP (default — the behavior every 3.9.0 deployment already has: RUDP wire, DTLS 1.2 pinning,
    /// per-call delivery modes, session resume).
    /// </summary>
    Rudp = 0,

    /// <summary>
    /// TCP: one stream per connection, reliable-ordered delivery only, optional TLS 1.2/1.3
    /// (<see cref="RpcEndpointOptions.TcpTls"/>). Connection keys, CRC32c, DTLS fields, disconnect timeout and session
    /// resume have no TCP counterpart — see <see cref="RpcEndpointOptions.ToTcpTransportOptions"/> for what is rejected.
    /// </summary>
    Tcp = 1,
}
