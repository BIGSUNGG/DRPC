using System.Collections.Generic;
using Communication.Shared.Channels;
using Communication.Shared.Connection;
using Communication.Shared.Sessions;
using DRPC.Client.Network;
using DRPC.Server.Network;
using DRPC.Shared.Message;
using DRPC.Shared.Network;
using Xunit;

// The legacy RpcEndpointOptions.PeerFeatures is [Obsolete] on purpose: these tests pin it at None to show that the
// negotiated result never lands on the shared options instance (ARCH-011), so they have to read it.
#pragma warning disable CS0618

namespace DRPC.E2E.Tests;

/// <summary>
/// F04 opt-in negotiation over real RUDP. With <see cref="RpcEndpointOptions.EnableFeatureNegotiation"/> left at its
/// default, no hello/ack may reach the transport in either direction: a 3.7.0 peer does not register message ids 3/4 and
/// drops the connection when one arrives, so "no negotiation frame" is the mixed-deployment guarantee. The opted-in case
/// is the control — the same recorder must see the hello — so a recorder that silently records nothing cannot pass this
/// suite by itself.
/// </summary>
public sealed class RpcNegotiationOptInTests
{
    const string Key = "e2e-key";

    [Fact]
    public async Task Default_options_put_no_negotiation_frame_on_the_wire_in_either_direction()
    {
        int port = NextPort();
        var clientOutbound = new RecordingSessionLog();
        var serverOutbound = new RecordingSessionLog();

        var serverOptions = new RpcEndpointOptions { ConnectionKey = Key };
        var clientOptions = new RpcEndpointOptions { ConnectionKey = Key };

        await using RpcListenHandle handle = await RpcHost.ListenWithOptionsAsync(port, serverOptions,
            channel => new E2EServerHub(hub => new RecordingSession(HubSessionFactory.CreateRudpSession(channel, hub), serverOutbound)));

        using E2EClientHub client = await RpcClient.ConnectWithOptionsAsync("127.0.0.1", port, clientOptions,
            channel => new E2EClientHub(hub => new RecordingSession(HubSessionFactory.CreateRudpSession(channel, hub), clientOutbound)));

        // A full round trip first: the guarantee is about a working connection, not an idle one.
        Assert.Equal(5, await Within(client.AddAsync(2, 3)));

        // Any negotiation frame would have been written when the contract was published (construction) or attached
        // (connect) — both happened before the call above returned.
        Assert.DoesNotContain(clientOutbound.Messages, static m => m is RpcPeerHelloMessage or RpcPeerHelloAckMessage);
        Assert.DoesNotContain(serverOutbound.Messages, static m => m is RpcPeerHelloMessage or RpcPeerHelloAckMessage);
        Assert.NotEmpty(clientOutbound.Messages);   // the call itself, so the recorder is proven live
        Assert.Equal(RpcPeerFeatures.None, client.PeerFeatures);
        Assert.Equal(RpcPeerFeatures.None, clientOptions.PeerFeatures);
        Assert.Equal(RpcPeerFeatures.None, serverOptions.PeerFeatures);
    }

    [Fact]
    public async Task Opted_in_endpoints_exchange_hello_and_ack_and_enable_the_shared_features()
    {
        int port = NextPort();
        var clientOutbound = new RecordingSessionLog();
        var serverOutbound = new RecordingSessionLog();

        var serverOptions = new RpcEndpointOptions { ConnectionKey = Key, EnableFeatureNegotiation = true };
        var clientOptions = new RpcEndpointOptions { ConnectionKey = Key, EnableFeatureNegotiation = true };
        E2EServerHub? server = null;

        await using RpcListenHandle handle = await RpcHost.ListenWithOptionsAsync(port, serverOptions,
            channel => server = new E2EServerHub(hub => new RecordingSession(HubSessionFactory.CreateRudpSession(channel, hub), serverOutbound)));

        using E2EClientHub client = await RpcClient.ConnectWithOptionsAsync("127.0.0.1", port, clientOptions,
            channel => new E2EClientHub(hub => new RecordingSession(HubSessionFactory.CreateRudpSession(channel, hub), clientOutbound)));

        // F06 extended the advertised set, so a pairing of current builds negotiates all of LocalFeatures.
        const RpcPeerFeatures Expected = RpcPeerFeatures.Cancellation | RpcPeerFeatures.DeadlineBudget | RpcPeerFeatures.PeerIdentity;
        await WaitUntilAsync(() => client.PeerFeatures == Expected && server?.PeerFeatures == Expected);

        Assert.Single(clientOutbound.Messages.FindAll(static m => m is RpcPeerHelloMessage));
        Assert.Single(serverOutbound.Messages.FindAll(static m => m is RpcPeerHelloAckMessage));
        Assert.Equal(Expected, client.PeerFeatures);
        Assert.Equal(Expected, server!.PeerFeatures);
        // ARCH-011: one options instance serves every accepted peer, so the value is per hub and never written back.
        Assert.Equal(RpcPeerFeatures.None, clientOptions.PeerFeatures);
        Assert.Equal(RpcPeerFeatures.None, serverOptions.PeerFeatures);
        Assert.Equal(5, await Within(client.AddAsync(2, 3)));
    }

    /// <summary>
    /// One side opted out, the other initiated: receiving is always safe, so the opted-out end answers the hello and both
    /// ends activate the shared features. This is a 3.8-only pairing (a 3.7.0 end never sends a hello) still working.
    /// </summary>
    [Fact]
    public async Task An_opted_out_endpoint_still_answers_a_hello_from_a_negotiating_peer()
    {
        int port = NextPort();

        var serverOptions = new RpcEndpointOptions { ConnectionKey = Key };
        var clientOptions = new RpcEndpointOptions { ConnectionKey = Key, EnableFeatureNegotiation = true };

        await using RpcListenHandle handle = await E2EServerHub.ListenAsync(port, serverOptions, _ => Task.CompletedTask);

        using E2EClientHub client = await E2EClientHub.ConnectAsync("127.0.0.1", port, clientOptions);

        // F06 extended the advertised set, so a pairing of current builds negotiates all of LocalFeatures.
        const RpcPeerFeatures Expected = RpcPeerFeatures.Cancellation | RpcPeerFeatures.DeadlineBudget | RpcPeerFeatures.PeerIdentity;
        await WaitUntilAsync(() => client.PeerFeatures == Expected);
        // ARCH-011: an opted-out end answers and negotiates without its options object ever learning the result.
        Assert.Equal(RpcPeerFeatures.None, clientOptions.PeerFeatures);
        Assert.Equal(RpcPeerFeatures.None, serverOptions.PeerFeatures);
        Assert.Equal(5, await Within(client.AddAsync(2, 3)));
    }

    static int NextPort()
    {
        using var probe = new System.Net.Sockets.UdpClient(0);
        return ((System.Net.IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    static async Task<T> Within<T>(Task<T> task, int timeoutMs = 8000)
    {
        if (await Task.WhenAny(task, Task.Delay(timeoutMs)).ConfigureAwait(false) != task)
        {
            throw new TimeoutException($"The task did not complete within {timeoutMs}ms.");
        }

        return await task.ConfigureAwait(false);
    }

    static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 8000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(25).ConfigureAwait(false);
        }

        throw new TimeoutException("The condition was not met within the allotted time.");
    }

    /// <summary>Thread-safe outbound log shared by a hub's session wrapper.</summary>
    sealed class RecordingSessionLog
    {
        readonly object _gate = new();
        readonly List<object> _messages = new();

        public void Add(object message)
        {
            lock (_gate)
            {
                _messages.Add(message);
            }
        }

        /// <summary>Snapshot copy: sends and assertions run on different threads.</summary>
        public List<object> Messages
        {
            get { lock (_gate) { return new List<object>(_messages); } }
        }
    }

    /// <summary>
    /// The last DRPC-controlled point before serialization: everything the hub puts on the wire passes through here, so
    /// "no hello frame" is observed at the boundary the transport would receive rather than at either hub's public state.
    /// </summary>
    sealed class RecordingSession : ISession
    {
        readonly ISession _inner;
        readonly RecordingSessionLog _log;

        public RecordingSession(ISession inner, RecordingSessionLog log)
        {
            _inner = inner;
            _log = log;
        }

        public Task SendAsync(object message)
        {
            _log.Add(message);
            return _inner.SendAsync(message);
        }

        public Task SendAsync(object message, SendOptions? options)
        {
            _log.Add(message);
            return _inner.SendAsync(message, options);
        }

        public Task SendAndFlushAsync(object message, SendOptions? options = null, CancellationToken cancellationToken = default)
        {
            _log.Add(message);
            return _inner.SendAndFlushAsync(message, options, cancellationToken);
        }

        public void Disconnect() => _inner.Disconnect();

        public bool IsConnected() => _inner.IsConnected();

        public event EventHandler<DisconnectedEventArgs>? Disconnected
        {
            add => _inner.Disconnected += value;
            remove => _inner.Disconnected -= value;
        }

        public void Dispose() => _inner.Dispose();
    }
}

#pragma warning restore CS0618
