using System.Buffers;
using Communication.Network.RUDP;
using Communication.Network.TCP;
using Communication.Shared.Channels;
using Communication.Shared.Messages;
using Communication.Shared.Sessions;
using DRPC.Shared.Interface;
using MessageProtocol.Serialize;

namespace DRPC.Shared.Network;

/// <summary>
/// Factory that gathers the hub/session assembly boilerplate. Generated code calls only these helpers.
/// </summary>
public static class HubSessionFactory
{
    /// <summary>MessageProtocol-based message converter (single instance).</summary>
    public static IMessageConverter Converter { get; } = new MessageProtocolConverter();

    /// <summary>
    /// Creates an RPC session over an RUDP channel. The session owns the channel, so disposing the
    /// session also disposes the channel.
    /// </summary>
    public static ISession CreateRudpSession(IMessageChannel channel, IHubBase hub)
        => CreateRudpSession(channel, hub, null);

    /// <summary>
    /// Queue/dispatch options variant — the app manages session-level policies in one place via
    /// <see cref="Communication.Shared.Messages.MessageQueueOptions"/>: <c>FrameTimeout</c>
    /// (slowloris defense, default 30s — deadline to complete a frame after its first byte arrives),
    /// <c>MaxFrameLength</c> (default 4MB), etc. (sibling proposal P3).
    /// To use custom options, compose them through a custom hub factory
    /// (<c>channel => new GameHub(h => HubSessionFactory.CreateRudpSession(channel, h, opts))</c>).
    /// </summary>
    public static ISession CreateRudpSession(IMessageChannel channel, IHubBase hub,
        Communication.Shared.Messages.MessageQueueOptions? queueOptions)
        => new RudpSession(channel, Converter, session => new DRPCMessageHandler(session, hub), queueOptions);

    /// <summary>
    /// Creates an RPC session over a TCP channel (<see cref="RpcTransport.Tcp"/>). The session owns the channel, so
    /// disposing the session also disposes the channel. Framing is the transport's length-prefixed one, so the RPC wire
    /// on top is identical to the RUDP path.
    /// </summary>
    public static ISession CreateTcpSession(IByteChannel channel, IHubBase hub)
        => CreateTcpSession(channel, hub, null);

    /// <summary>
    /// Queue/dispatch options variant of <see cref="CreateTcpSession(IByteChannel, IHubBase)"/> — the same
    /// <see cref="Communication.Shared.Messages.MessageQueueOptions"/> policies apply to a TCP session, so a custom hub
    /// factory can tune both transports identically.
    /// </summary>
    public static ISession CreateTcpSession(IByteChannel channel, IHubBase hub,
        Communication.Shared.Messages.MessageQueueOptions? queueOptions)
        => new TcpSession(channel, Converter, session => new DRPCMessageHandler(session, hub), queueOptions);

    /// <summary>
    /// Session queue options for one endpoint, or <c>null</c> when the endpoint configured nothing — the default path stays
    /// exactly as it was (<c>null</c> queue options, no stream channel). F07a carries
    /// <see cref="RpcEndpointOptions.Streams"/> into <see cref="Communication.Shared.Messages.MessageQueueOptions.Streams"/>,
    /// which is the only switch that enables DS_Communication's stream channel; generated stubs pass the result into
    /// <see cref="CreateTcpSession(IByteChannel, IHubBase, Communication.Shared.Messages.MessageQueueOptions?)"/>.
    /// </summary>
    public static Communication.Shared.Messages.MessageQueueOptions? CreateQueueOptions(
        Communication.Shared.Streaming.StreamOptions? streams)
        => streams is null
            ? null
            : new Communication.Shared.Messages.MessageQueueOptions { Streams = streams };

    /// <summary>
    /// Connection options. When <paramref name="connectionKey"/> is null/empty, the transport stack's
    /// default key is used.
    /// A positive <paramref name="connectTimeoutMs"/> bounds silent-host (blackhole) connection failures
    /// to that duration (Communication 2.0.1 <c>RudpTransportOptions.ConnectTimeout</c>); 0 (default) keeps
    /// the transport stack default, negative values are rejected.
    /// A positive <paramref name="maxConnections"/> caps concurrently accepted connections (at the cap,
    /// new connection attempts are rejected immediately while accepts continue;
    /// Communication 2.0.1 <c>RudpTransportOptions.MaxConnections</c> — server side only);
    /// 0 (default) means unlimited, negative values are rejected. (Communication 2.8.0 resolves a null cap as its own
    /// 1000 default, so 0 is applied as <c>int.MaxValue</c> — the only bound the transport treats as unlimited.)
    /// A positive <paramref name="disconnectTimeoutMs"/> sets the disconnect-detection window
    /// (Communication <c>RudpTransportOptions.DisconnectTimeout</c>); 0 (default) keeps the transport
    /// stack default (5000 ms), negative values are rejected.
    /// When <paramref name="tls"/> is set, the channel is delivered only after a DTLS 1.2 handshake
    /// completes (Communication 2.5.0 <c>RudpTransportOptions.Tls</c> — server: <c>ServerCertificate</c>,
    /// client: <c>TargetHost</c>/<c>RemoteCertificateValidation</c> required). null (default) means plaintext.
    /// <paramref name="allowInsecurePlaintextDefaults"/> keeps Communication 2.8.0's fail-closed listener guard
    /// satisfied when the key is still the public default and TLS is unset. <c>true</c> (default) preserves
    /// DRPC's pre-2.8.0 behavior (keyless loopback/private-network listeners start); <c>false</c> opts into the
    /// transport default and makes such a listener refuse to start.
    /// </summary>
    public static RudpTransportOptions CreateTransportOptions(
        string? connectionKey,
        int connectTimeoutMs = 0,
        int maxConnections = 0,
        bool enableCrc32c = false,
        RudpTlsOptions? tls = null,
        int disconnectTimeoutMs = 0,
        bool allowInsecurePlaintextDefaults = true)
    {
        if (connectTimeoutMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(connectTimeoutMs));
        }

        if (disconnectTimeoutMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(disconnectTimeoutMs));
        }

        if (maxConnections < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConnections));
        }

        var options = new RudpTransportOptions();
        if (!string.IsNullOrEmpty(connectionKey))
        {
            options.ConnectionKey = connectionKey;
        }

        if (connectTimeoutMs > 0)
        {
            options.ConnectTimeout = connectTimeoutMs;
        }

        // Communication 2.8.0 reads RudpTransportOptions.MaxConnections as `options?.MaxConnections ?? DefaultMaxConnections`,
        // so null (and the transport's rejected 0) means 1000, not unlimited — int.MaxValue is the only unlimited bound.
        options.MaxConnections = maxConnections > 0 ? maxConnections : int.MaxValue;

        if (disconnectTimeoutMs > 0)
        {
            options.DisconnectTimeout = disconnectTimeoutMs;
        }

        if (enableCrc32c)
        {
            options.Crc32cEnabled = true;
        }

        if (tls is not null)
        {
            options.Tls = tls;
        }

        // Explicit either way: the option is pinned to DRPC's documented behavior, not to the package default.
        options.AllowInsecurePlaintextDefaults = allowInsecurePlaintextDefaults;

        return options;
    }

    /// <summary>
    /// TCP connection options (Communication 3.2.2 <c>TcpTransportOptions</c>). A positive
    /// <paramref name="connectTimeoutMs"/> bounds an unresponsive host to that duration; 0 (default) keeps the OS
    /// default, negative values are rejected. A positive <paramref name="maxConnections"/> caps concurrently accepted
    /// connections (server side only); 0 (default) means unlimited, which the transport spells <c>null</c> — its setter
    /// rejects 0 itself. Negative values are rejected. Keep-alive and <c>NoDelay</c> stay at the transport defaults
    /// (keep-alive enabled, 60s idle / 15s interval / 4 retries; Nagle off).
    /// When <paramref name="tls"/> is set, the connection is delivered only after a TLS 1.2/1.3 handshake completes;
    /// null (default) means plaintext.
    /// </summary>
    public static TcpTransportOptions CreateTcpTransportOptions(
        int connectTimeoutMs = 0,
        int maxConnections = 0,
        TcpTlsOptions? tls = null)
    {
        if (connectTimeoutMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(connectTimeoutMs));
        }

        if (maxConnections < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConnections));
        }

        var options = new TcpTransportOptions();

        if (connectTimeoutMs > 0)
        {
            options.ConnectTimeout = connectTimeoutMs;
        }

        // DRPC's 0 means "no cap"; null is the transport's only unlimited value (its setter rejects 0).
        options.MaxConnections = maxConnections > 0 ? maxConnections : null;

        if (tls is not null)
        {
            options.Tls = tls;
        }

        return options;
    }

    sealed class MessageProtocolConverter : IMessageConverter    {
        public void Serialize(object message, IBufferWriter<byte> writer)
        {
            var buffer = MessageBufferWriter.Create();
            try
            {
                MessageSerializer.SerializeToWriter(message, ref buffer);
                // Hot path — single copy of WrittenSpan with no intermediate array (IBufferWriter.Write extension).
                writer.Write(buffer.WrittenSpan);
            }
            finally
            {
                buffer.Dispose();
            }
        }

        public object Deserialize(ReadOnlySpan<byte> message) => MessageSerializer.Deserialize(message);
    }
}
