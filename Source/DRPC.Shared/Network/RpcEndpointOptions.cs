using System.Security.Cryptography.X509Certificates;
using Communication.Network.RUDP;
using Communication.Network.TCP;
using Communication.Shared.Reconnect;

namespace DRPC.Shared.Network;

/// <summary>
/// Bundle of transport options for a connect/listen endpoint — converted into transport-stack options via
/// <see cref="HubSessionFactory.CreateTransportOptions"/>. Unlike the per-call connect timeout and
/// connection cap, these values are shared per endpoint, hence the bundle type.
/// </summary>
public sealed class RpcEndpointOptions
{
    /// <summary>
    /// The default listen-side connection cap — finite by design. Set <see cref="MaxConnections"/> to 0 to restore
    /// the previous behavior (unlimited accepts).
    /// </summary>
    public const int DefaultMaxConnections = 1024;

    /// <summary>Connection key. null/empty uses the transport stack's default key.</summary>
    /// <remarks>RUDP only — TCP has no connection key, so a value set here is ignored (and documented as such) when
    /// <see cref="Transport"/> is <see cref="RpcTransport.Tcp"/>. A key is not authentication on either transport.</remarks>
    public string? ConnectionKey { get; set; }

    /// <summary>
    /// Transport to run this endpoint over. Default <see cref="RpcTransport.Rudp"/> — the wire, the behavior and every
    /// existing test are unchanged unless this is set to <see cref="RpcTransport.Tcp"/>. The generated
    /// <c>{Hub}.ConnectAsync</c>/<c>{Hub}.ListenAsync</c> stubs read it and pick the matching connector/listener, so a
    /// deployment switches transports by changing this one value.
    /// </summary>
    public RpcTransport Transport { get; set; }

    /// <summary>
    /// Failover candidates in preference order. When set (and non-empty) the client tries each endpoint in turn and the
    /// separate <c>host</c>/<c>port</c> arguments of the connect call are ignored. null (default) keeps the
    /// single-endpoint path exactly as it was.
    /// </summary>
    public IReadOnlyList<RpcEndpoint>? Endpoints { get; set; }

    /// <summary>
    /// Outbound receiver filter for one-way (fire-and-forget) calls: <c>(connection id, hub type name, method name) ->
    /// send?</c>. It lets a lower layer expose "who receives this push" to an upper layer that owns the interest test
    /// (UniNet uses it for area-of-interest state replication) without changing any call site: return false and the
    /// generated stub skips the send. null (default) sends everything, exactly as before. A filter that throws also
    /// skips the send — a broadcast must never take the whole frame down. This never applies to calls that await a
    /// response: dropping one would strand the caller.
    /// </summary>
    public Func<long, string, string, bool>? ReceiverFilter { get; set; }

    /// <summary>
    /// Backoff between full passes over <see cref="Endpoints"/> (or over the single endpoint). null (default) means
    /// one pass, then the documented <see cref="System.InvalidOperationException"/> — no retry and no waiting, which is
    /// the behavior every existing caller has. Set it to let the client ride out an unreachable host or a restarting
    /// server; <see cref="ReconnectPolicy.MaxAttempts"/> bounds consecutive failed connect attempts — each failed
    /// candidate try counts as one, not each full pass over the list (null retries until cancelled).
    /// </summary>
    public ReconnectPolicy? ReconnectPolicy { get; set; }

    /// <summary>
    /// Opt-in session resume: when set, a transport drop no longer ends the hub — the client reconnects with
    /// <see cref="RpcSessionResumeOptions.Policy"/> and rebinds the same <see cref="HubBase"/> to the new session, settling
    /// in-flight calls per <see cref="RpcSessionResumeOptions.Mode"/>. null (default) keeps the pre-resume behavior: a drop
    /// fails pending calls and raises <see cref="HubBase.Disconnected"/>. Client-side only and independent of
    /// <see cref="ReconnectPolicy"/>, which only covers the initial connect.
    /// </summary>
    public RpcSessionResumeOptions? SessionResume { get; set; }

    /// <summary>
    /// Whether a plaintext listener may start with the transport stack's public default connection key
    /// (Communication 2.8.0 <c>RudpTransportOptions.AllowInsecurePlaintextDefaults</c>). Default <c>true</c> keeps
    /// DRPC's behavior before the 2.8.0 pin: a keyless, TLS-less <c>ListenAsync</c> still starts on loopback or a
    /// private network. Set <c>false</c> for the transport's fail-closed default — a listener with no TLS and the
    /// public default key then refuses to start; configure <see cref="ConnectionKey"/> or TLS instead.
    /// Server-side only (the client never starts a listener).
    /// </summary>
    public bool AllowInsecurePlaintextDefaults { get; set; } = true;

    /// <summary>
    /// Client-side connect attempt limit (ms). Bounds silent-host (blackhole) connection failures to this
    /// duration. 0 (default) uses the transport stack default (about 5s). Negative values are rejected.
    /// </summary>
    public int ConnectTimeoutMs { get; set; }

    /// <summary>
    /// Server-side cap on concurrently accepted connections. At the cap, connection attempts are rejected
    /// immediately while accepts continue (defends against connection-exhaustion attacks).
    /// Default 1024 (<see cref="DefaultMaxConnections" />); 0 means unlimited (the previous default), which is sent to the
    /// transport as <c>int.MaxValue</c> — Communication 2.8.0 reads a null cap as its own 1000 default, so null would cap
    /// an unlimited listener. Negative values are rejected.
    /// </summary>
    public int MaxConnections { get; set; } = DefaultMaxConnections;

    /// <summary>
    /// Disconnect-detection timeout (ms) — with no packets from the peer for this long, the peer is
    /// considered disconnected (Communication <c>RudpTransportOptions.DisconnectTimeout</c>; UDP has no
    /// end-of-stream, so this is the only half-open detection signal — separate from app-level heartbeats).
    /// 0 (default) keeps the transport stack default (5000 ms). Raise for lossy/mobile links
    /// (10000-15000 ms), lower for faster dead-peer detection. Negative values are rejected.
    /// </summary>
    public int DisconnectTimeoutMs { get; set; }

    /// <summary>
    /// Enables packet integrity checking (CRC32c) — every send appends a checksum (4 bytes) and the receiver
    /// discards violating packets before protocol processing
    /// (Communication <c>RudpTransportOptions.Crc32cEnabled</c>). <b>Both ends must use the same setting</b>
    /// (wire-incompatible otherwise). This detects, but does not prevent, tampering (keyless CRC — an active
    /// attacker can recompute it). No confidentiality or authentication. Default <c>false</c>.
    /// </summary>
    public bool EnableCrc32c { get; set; }

    /// <summary>
    /// Server-side DTLS certificate — when set, this endpoint's packets are DTLS 1.2 encrypted
    /// (Communication 2.5.0 <c>RudpTransportOptions.Tls</c>). Used only in the server role.
    /// <b>If any TLS field is set on either end, both ends must run in encrypted mode</b> (wire-incompatible
    /// otherwise — a plaintext end reaches the RUDP connection but no RPC ever completes).
    /// Default <c>null</c> = plaintext (existing behavior preserved).
    /// </summary>
    public X509Certificate2? ServerCertificate { get; set; }

    /// <summary>
    /// Client-side server certificate validation by target hostname (SAN/CN match). Set when connecting to a
    /// server with <see cref="ServerCertificate"/>. Because name-only matching can be passed by a
    /// man-in-the-middle with a self-signed certificate of the same name, it is opt-in since
    /// Communication 2.7.0 — <see cref="TlsAllowNameOnlyCertificateMatch"/> must also be set for it to be
    /// accepted (otherwise the handshake is rejected, fail-closed).
    /// When opted in, expired certificates (NotBefore/NotAfter) are also rejected.
    /// Production deployments should prefer <see cref="TlsCertificateValidation"/> pinning.
    /// </summary>
    public string? TlsTargetHost { get; set; }

    /// <summary>
    /// Opt-in for name-only certificate matching (<see cref="TlsTargetHost"/>) — forwarded to Communication
    /// 2.7.0 <c>RudpTlsOptions.AllowNameOnlyCertificateMatch</c>. Default <c>false</c> (fail-closed, same as
    /// the transport stack). Meaningless when pinning (<see cref="TlsCertificateValidation"/>) is used.
    /// </summary>
    public bool TlsAllowNameOnlyCertificateMatch { get; set; }

    /// <summary>
    /// Client-side server certificate validation — pinning callback (DER bytes → trusted?).
    /// Compare fingerprints via <see cref="RudpTlsOptions.GetSha256Fingerprint(byte[])"/> (the standard game
    /// path). Never install an accept-all callback.
    /// </summary>
    public RudpRemoteCertificateValidation? TlsCertificateValidation { get; set; }

    /// <summary>
    /// Opts this endpoint into feature negotiation (the RPC hello/ack pair — wire message ids 3 and 4). Default
    /// <c>false</c>: nothing is put on the wire that a 3.7.0 peer would not understand.
    /// <para>
    /// <b>Mixed deployment.</b> A 3.7.0 peer does not register ids 3/4 and drops the connection when one arrives, so turn
    /// this on only when <i>every</i> peer runs 3.8 or later. Only the side that starts negotiation must opt in: a peer
    /// that receives a hello always answers with an ack (receiving is safe: only a 3.8+ build sends one) and gains the
    /// negotiated features without opting in — so an older side may stay opted out and still end up with them.
    /// </para>
    /// Read at the moment the contract is published or these options are attached, so a change after connect has no effect.
    /// </summary>
    public bool EnableFeatureNegotiation { get; set; }

    /// <summary>
    /// Always <see cref="RpcPeerFeatures.None"/> — no hub populates it, and it is kept only so existing code compiles.
    /// </summary>
    /// <remarks>
    /// <b>Not the negotiation result.</b> One server options instance is shared by every accepted peer, so it has no single
    /// value: a write there would be "whichever peer negotiated last". The per-connection answer is
    /// <see cref="HubBase.PeerFeatures"/> (a hub owns one session), which is also what <c>ValidatePeerFeatures</c>-style
    /// code should read. For the client's single connection the two used to agree; they no longer do.
    /// </remarks>
    [System.Obsolete("Read HubBase.PeerFeatures instead — a server shares one options instance across its peers, so this value is always None.")]
    public RpcPeerFeatures PeerFeatures { get; internal set; }

    /// <summary>
    /// When true, a peer whose contract version or hash disagrees with this endpoint's is disconnected instead of merely
    /// counted (<c>rpc.peer.contract_mismatch</c>) and logged. Default <c>false</c> — calls are allowed through, so a mixed
    /// deployment keeps working while the mismatch stays visible. Applied the moment the peer's hello is processed.
    /// </summary>
    public bool RejectContractMismatch { get; set; }

    /// <summary>
    /// TCP TLS options (Communication 3.2.2 <c>TcpTlsOptions</c>, reused as-is). null (default) keeps the TCP stream
    /// plaintext. Server role: set <see cref="TcpTlsOptions.ServerCertificate"/>; client role: set
    /// <see cref="TcpTlsOptions.TargetHost"/> and/or <see cref="TcpTlsOptions.RemoteCertificateValidation"/>.
    /// Ignored when <see cref="Transport"/> is <see cref="RpcTransport.Rudp"/> — use <see cref="ServerCertificate"/> and
    /// <see cref="TlsCertificateValidation"/> for DTLS.
    /// </summary>
    public TcpTlsOptions? TcpTls { get; set; }

    /// <summary>
    /// Opt-in peer identity (F06 — wire messages 7/8, feature bit <see cref="RpcPeerFeatures.PeerIdentity"/>): what this
    /// end presents and which identities it accepts. null (default) puts no identity on the wire and enforces nothing, so
    /// an existing deployment is byte-for-byte unchanged. Requires <see cref="EnableFeatureNegotiation"/> on the side that
    /// starts the hello; a listener that requires identity refuses unverified peers (PermissionDenied) rather than
    /// admitting them.
    /// </summary>
    public RpcPeerIdentityOptions? PeerIdentity { get; set; }

    /// <summary>
    /// Enables the DS_Communication stream channel on this endpoint and sets its limits (receive window, concurrent
    /// stream count, byte ceilings, inbound route whitelist). Required on BOTH ends of a server→client download stream
    /// (F07a): the caller opens the stream with these limits, the listener accepts it with them.
    /// </summary>
    /// <remarks>
    /// <c>null</c> (default) keeps the pre-F07 wire: no stream frame ever leaves or is accepted, the hello advertises no
    /// download-stream bit, and a stream method throws <see cref="NotSupportedException"/>. Requires
    /// <see cref="EnableFeatureNegotiation"/> — the download-stream bit travels in the hello — and the TCP transport;
    /// a RUDP endpoint refuses this setting because a message-oriented channel has no length-prefixed frame to carry a
    /// stream header. A listener that fills <see cref="Communication.Shared.Streaming.StreamOptions.AllowedRoutes"/> must
    /// include <see cref="RpcDownloadStream.Route"/> (a <c>null</c> whitelist accepts every route).
    /// </remarks>
    public Communication.Shared.Streaming.StreamOptions? Streams { get; set; }

    /// <summary>
    /// Converts to transport-stack options — per-field contracts (negative rejected, 0 = unset) match the
    /// parameterized version of <see cref="HubSessionFactory.CreateTransportOptions"/> except
    /// <see cref="MaxConnections"/>, whose default is the finite <see cref="DefaultMaxConnections"/> and whose
    /// 0 restores unlimited accepts.
    /// </summary>
    /// <exception cref="InvalidOperationException"><see cref="Transport"/> is <see cref="RpcTransport.Tcp"/> — use
    /// <see cref="ToTcpTransportOptions"/> (the generated stubs dispatch automatically).</exception>
    public RudpTransportOptions ToTransportOptions()
    {
        if (Transport == RpcTransport.Tcp)
        {
            throw new InvalidOperationException(
                "Transport is Tcp — the RUDP options bundle cannot describe it. Call RpcClient.ConnectTcpAsync / " +
                "RpcHost.ListenTcpAsync, or use the generated ConnectAsync/ListenAsync stubs, which dispatch on Transport.");
        }

        if (Streams is not null)
        {
            throw new NotSupportedException(
                "Streams is TCP-only — a download stream needs a byte-stream transport, because its request header and its " +
                "elements share one ordered stream. Set Transport = RpcTransport.Tcp or drop Streams.");
        }

        return HubSessionFactory.CreateTransportOptions(
            ConnectionKey, ConnectTimeoutMs, MaxConnections, EnableCrc32c, TlsOptions, DisconnectTimeoutMs,
            AllowInsecurePlaintextDefaults);
    }
    /// <summary>
    /// Converts to TCP transport options (Communication 3.2.2 <c>TcpTransportOptions</c>): <see cref="ConnectTimeoutMs"/>
    /// (0 = OS default) and <see cref="MaxConnections"/> (0 = unlimited, mapped to the transport's only unlimited value
    /// <c>null</c>) are carried over and <see cref="TcpTls"/> is passed through. Everything else keeps the transport
    /// default — socket keep-alive (enabled, 60s idle, 15s interval, 4 retries) and <c>NoDelay</c> are DS_Communication's
    /// settings, not DRPC's.
    /// </summary>
    /// <remarks>
    /// RUDP-only settings fail loudly instead of being silently dropped: <see cref="EnableCrc32c"/>
    /// (the stream already has TCP checksums), <see cref="DisconnectTimeoutMs"/> (a dead peer shows up as EOF/reset or
    /// through socket keep-alive), <see cref="SessionResume"/> (no TCP resume), the DTLS cluster
    /// (<see cref="ServerCertificate"/>/<see cref="TlsTargetHost"/>/<see cref="TlsAllowNameOnlyCertificateMatch"/>
    /// <see cref="TlsCertificateValidation"/> — use <see cref="TcpTls"/> instead) and
    /// <see cref="AllowInsecurePlaintextDefaults"/> (the TCP listener has no such guard).
    /// <see cref="ConnectionKey"/> is the one exception: it is ignored, so a copy-pasted RUDP configuration keeps
    /// working when only the transport changes.
    /// </remarks>
    /// <exception cref="InvalidOperationException"><see cref="Transport"/> is not <see cref="RpcTransport.Tcp"/>.</exception>
    /// <exception cref="NotSupportedException">A RUDP-only setting is set (see remarks).</exception>
    public TcpTransportOptions ToTcpTransportOptions()
    {
        if (Transport != RpcTransport.Tcp)
        {
            throw new InvalidOperationException(
                "Transport is Rudp — the TCP options bundle cannot describe it. Set Transport = RpcTransport.Tcp first.");
        }

        RejectRudpOnlySettings();

        // F07a: the download-stream bit is negotiated on the hello, so an endpoint that opted out of negotiation cannot
        // enable the stream channel at all. Checked here — the one place both ConnectAsync and ListenAsync must pass
        // through — instead of at hub attach, which runs per accepted peer and would fail mid-connection.
        if (Streams is not null && !EnableFeatureNegotiation)
        {
            throw new InvalidOperationException(
                "Streams requires EnableFeatureNegotiation = true — a download stream is gated on a feature bit negotiated " +
                "on the hello, so an endpoint that cannot negotiate cannot use the stream channel.");
        }

        return HubSessionFactory.CreateTcpTransportOptions(ConnectTimeoutMs, MaxConnections, TcpTls);
    }

    /// <summary>
    /// Rejects the settings a TCP endpoint cannot honor. ConnectionKey is deliberately not rejected — it is ignored
    /// (documented), because copying a RUDP configuration and swapping only the transport is the expected path.
    /// </summary>
    void RejectRudpOnlySettings()
    {
        if (EnableCrc32c)
        {
            throw new NotSupportedException(
                "EnableCrc32c is RUDP-only — a TCP stream already carries a per-segment checksum.");
        }

        if (DisconnectTimeoutMs != 0)
        {
            throw new NotSupportedException(
                "DisconnectTimeoutMs is RUDP-only — TCP reports a dead peer as EOF/reset, or through the socket keep-alive " +
                "the transport layer configures (enabled, 60s idle by default).");
        }

        if (SessionResume is not null)
        {
            throw new NotSupportedException(
                "SessionResume is RUDP-only — a TCP connection has no session resume. Drop SessionResume or keep " +
                "Transport = RpcTransport.Rudp.");
        }

        if (ServerCertificate is not null || TlsTargetHost is not null || TlsCertificateValidation is not null ||
            TlsAllowNameOnlyCertificateMatch)
        {
            throw new NotSupportedException(
                "ServerCertificate/TlsTargetHost/TlsCertificateValidation/TlsAllowNameOnlyCertificateMatch are DTLS " +
                "(RUDP) settings — configure TCP TLS through TcpTls instead.");
        }

        if (!AllowInsecurePlaintextDefaults)
        {
            throw new NotSupportedException(
                "AllowInsecurePlaintextDefaults is RUDP-only — the TCP listener has no plaintext-default guard. Protect the " +
                "stream with TcpTls instead.");
        }
    }

    /// <summary>Assembles an <see cref="RudpTlsOptions"/> from the set TLS fields. <c>null</c> (plaintext) when nothing is set.</summary>
    private RudpTlsOptions? TlsOptions
        => ServerCertificate is null && TlsTargetHost is null && TlsCertificateValidation is null
            ? null
            : new RudpTlsOptions
            {
                ServerCertificate = ServerCertificate,
                TargetHost = TlsTargetHost,
                RemoteCertificateValidation = TlsCertificateValidation,
                AllowNameOnlyCertificateMatch = TlsAllowNameOnlyCertificateMatch,
            };
}
