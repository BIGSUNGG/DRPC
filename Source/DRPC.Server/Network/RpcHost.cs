using System.Collections.Concurrent;
using Communication.Network.RUDP;
using Communication.Network.TCP;
using Communication.Shared.Channels;
using DRPC.Shared.Network;

namespace DRPC.Server.Network;

/// <summary>
/// Owns the listener lifetime. The generated <c>{Hub}.ListenAsync</c> calls these methods — RUDP by default, TCP when
/// <see cref="RpcEndpointOptions.Transport"/> selects it. Creates one hub per peer and, on stop, disposes the listener
/// together with all peer hubs.
/// </summary>
public static class RpcHost
{
    /// <summary>
    /// Starts listening on <paramref name="port"/> and creates one hub per accepted peer.
    /// Accepts up to <see cref="RpcEndpointOptions.DefaultMaxConnections"/> concurrent connections (the transport
    /// stack defaults otherwise apply). Pass an explicit cap through the
    /// <see cref="ListenAsync{THub}(int, int, string?, Func{IMessageChannel, THub}, Func{THub, Task}?, CancellationToken)"/> overload
    /// or 0 through <see cref="RpcEndpointOptions.MaxConnections"/> to restore unlimited accepts (0 reaches the transport
    /// as <c>int.MaxValue</c>: Communication 2.8.0 resolves a null cap as its own 1000 default, so null would re-cap it).
    /// </summary>
    /// <param name="port">Port to bind.</param>
    /// <param name="connectionKey">Shared connection key, or null for the transport layer's default key
    /// (a public constant — not authentication). Both endpoints must agree.</param>
    /// <param name="hubFactory">Creates a hub for each accepted channel.</param>
    /// <param name="onConnected">Optional callback invoked per hub after acceptance.</param>
    /// <param name="cancellationToken">Cancels starting the listener.</param>
    /// <exception cref="InvalidOperationException">Bind failed or a listener is already running.</exception>
    public static Task<RpcListenHandle> ListenAsync<THub>(
        int port,
        string? connectionKey,
        Func<IMessageChannel, THub> hubFactory,
        Func<THub, Task>? onConnected = null,
        CancellationToken cancellationToken = default)
        where THub : Shared.Network.HubBase
        // Routed through the options bundle so the listen-side default (the finite connection cap) has ONE spelling.
        => ListenWithOptionsAsync(port, new RpcEndpointOptions { ConnectionKey = connectionKey }, hubFactory, onConnected, cancellationToken);

    /// <summary>
    /// When <paramref name="maxConnections"/> is positive, caps concurrently accepted
    /// connections (protection against connection-exhaustion attacks — once the cap is hit,
    /// new connection attempts are rejected immediately while accepting continues).
    /// 0 means unlimited (restores the previous behavior, sent to the transport as <c>int.MaxValue</c>).
    /// </summary>
    /// <param name="port">Port to bind.</param>
    /// <param name="maxConnections">Maximum concurrent accepted connections; 0 for unlimited.</param>
    /// <param name="connectionKey">Shared connection key, or null for the transport layer's default key
    /// (a public constant — not authentication). Both endpoints must agree.</param>
    /// <param name="hubFactory">Creates a hub for each accepted channel.</param>
    /// <param name="onConnected">Optional callback invoked per hub after acceptance.</param>
    /// <param name="cancellationToken">Cancels starting the listener.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxConnections"/> is negative.</exception>
    /// <exception cref="InvalidOperationException">Bind failed or a listener is already running.</exception>
    public static Task<RpcListenHandle> ListenAsync<THub>(
        int port,
        int maxConnections,
        string? connectionKey,
        Func<IMessageChannel, THub> hubFactory,
        Func<THub, Task>? onConnected = null,
        CancellationToken cancellationToken = default)
        where THub : Shared.Network.HubBase
    {
        if (maxConnections < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConnections));
        }

        RudpTransportOptions transportOptions = HubSessionFactory.CreateTransportOptions(connectionKey, 0, maxConnections);
        var listener = new RudpListener(System.Net.IPAddress.Any, port);

        return ListenCoreAsync<THub, IMessageChannel>(port,
            handler => listener.Accepted += handler,
            () => listener.Start(transportOptions),
            listener.Stop,
            hubFactory, onConnected, cancellationToken);
    }

    /// <summary>
    /// Specifies transport options (key, connection cap, CRC32c integrity, etc.) in bulk via
    /// <see cref="RpcEndpointOptions"/>. Both endpoints must use the same CRC32c setting
    /// (wire incompatibility otherwise). The connection cap defaults to the finite
    /// <see cref="RpcEndpointOptions.DefaultMaxConnections"/>; set <see cref="RpcEndpointOptions.MaxConnections"/> = 0
    /// to accept without limit (sent as the transport's <c>int.MaxValue</c> — 2.8.0 reads a null cap as 1000).
    /// A <see cref="RpcEndpointOptions.Transport"/> of <see cref="RpcTransport.Tcp"/> is rejected here — the generated
    /// stubs call <see cref="ListenTcpAsync{THub}"/> for that.
    /// </summary>
    /// <param name="port">Port to bind.</param>
    /// <param name="endpointOptions">Transport options to apply.</param>
    /// <param name="hubFactory">Creates a hub for each accepted channel.</param>
    /// <param name="onConnected">Optional callback invoked per hub after acceptance.</param>
    /// <param name="cancellationToken">Cancels starting the listener.</param>
    /// <exception cref="ArgumentNullException"><paramref name="endpointOptions"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Bind failed or a listener is already running.</exception>
    public static Task<RpcListenHandle> ListenWithOptionsAsync<THub>(
        int port,
        RpcEndpointOptions endpointOptions,
        Func<IMessageChannel, THub> hubFactory,
        Func<THub, Task>? onConnected = null,
        CancellationToken cancellationToken = default)
        where THub : Shared.Network.HubBase
    {
        if (endpointOptions is null)
        {
            throw new ArgumentNullException(nameof(endpointOptions));
        }

        RudpTransportOptions transportOptions = endpointOptions.ToTransportOptions();
        var listener = new RudpListener(System.Net.IPAddress.Any, port);

        return ListenCoreAsync<THub, IMessageChannel>(port,
            handler => listener.Accepted += handler,
            () => listener.Start(transportOptions),
            listener.Stop,
            hubFactory, onConnected, cancellationToken, endpointOptions);
    }

    /// <summary>
    /// Listens over TCP (<see cref="RpcTransport.Tcp"/>) and creates one hub per accepted peer. Same accept loop,
    /// connection cap, metrics and graceful-shutdown (drain) behavior as the RUDP path; the transport differences are
    /// TLS (<see cref="RpcEndpointOptions.TcpTls"/>) instead of DTLS, an always reliable-ordered stream, and no session
    /// resume. A peer counts as accepted only after the TCP (and, when configured, TLS) handshake completed, so a failed
    /// handshake never becomes a hub.
    /// The generated <c>{Hub}.ListenAsync(port, options, onConnected)</c> stub calls this when
    /// <see cref="RpcEndpointOptions.Transport"/> is <see cref="RpcTransport.Tcp"/>, so app code does not call it directly.
    /// </summary>
    /// <param name="port">Port to bind.</param>
    /// <param name="endpointOptions">Endpoint options — <see cref="RpcEndpointOptions.Transport"/> must be Tcp.</param>
    /// <param name="hubFactory">Creates a hub for each accepted TCP channel.</param>
    /// <param name="onConnected">Optional callback invoked per hub after acceptance.</param>
    /// <param name="cancellationToken">Cancels starting the listener.</param>
    /// <exception cref="ArgumentNullException"><paramref name="endpointOptions"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Not a TCP endpoint, bind failed, or a listener is already running.</exception>
    /// <exception cref="NotSupportedException">A RUDP-only setting is present (see <see cref="RpcEndpointOptions.ToTcpTransportOptions"/>).</exception>
    public static Task<RpcListenHandle> ListenTcpAsync<THub>(
        int port,
        RpcEndpointOptions endpointOptions,
        Func<IByteChannel, THub> hubFactory,
        Func<THub, Task>? onConnected = null,
        CancellationToken cancellationToken = default)
        where THub : Shared.Network.HubBase
    {
        if (endpointOptions is null)
        {
            throw new ArgumentNullException(nameof(endpointOptions));
        }

        TcpTransportOptions transportOptions = endpointOptions.ToTcpTransportOptions();
        var listener = new TcpListener(System.Net.IPAddress.Any, port);

        return ListenCoreAsync<THub, IByteChannel>(port,
            handler => listener.Accepted += handler,
            () => listener.Start(transportOptions),
            listener.Stop,
            hubFactory, onConnected, cancellationToken, endpointOptions);
    }

    /// <summary>
    /// The one accept loop. The transport only supplies three things — how to subscribe to accepted channels, how to
    /// start, and how to stop — so the connection cap, metrics, drain and shutdown behavior cannot drift between
    /// transports.
    /// </summary>
    static Task<RpcListenHandle> ListenCoreAsync<THub, TChannel>(
        int port,
        Action<Action<TChannel>> subscribeAccepted,
        Action startListening,
        Action stopListening,
        Func<TChannel, THub> hubFactory,
        Func<THub, Task>? onConnected,
        CancellationToken cancellationToken,
        RpcEndpointOptions? endpointOptions = null)
        where THub : Shared.Network.HubBase
        where TChannel : class, IDisposable
    {
        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var peers = new ConcurrentDictionary<THub, byte>();

        // rpc.connections.active tag: the listener knows its own port only ("*" stands for the bound address), while the
        // client side tags the host:port it actually reached.
        string serverEndpoint = "*:" + port;

        // Graceful-shutdown gate (DrainAsync). The transport exposes no "stop accepting but keep the peers" call —
        // Stop() disposes the listener and disconnects every peer — so the accept loop keeps running and
        // new channels are refused here instead (disposed unused, never turned into a hub).
        int accepting = 1;

        subscribeAccepted(channel =>
        {
            if (Volatile.Read(ref accepting) == 0)
            {
                channel.Dispose();
                return;
            }

            THub hub = hubFactory(channel);

            // Attached before the peer is published so the hub's very first hello response already carries the
            // options' contract policy (RejectContractMismatch).
            if (endpointOptions is not null)
            {
                hub.AttachEndpointOptions(endpointOptions);
            }

            if (peers.TryAdd(hub, 0))
            {
                Shared.Observability.RpcMetrics.ConnectionsActiveDelta(1, serverEndpoint);
            }

            hub.Disconnected += () =>
            {
                if (peers.TryRemove(hub, out _))
                {
                    Shared.Observability.RpcMetrics.ConnectionsActiveDelta(-1, serverEndpoint);
                }
            };

            // A peer that died in the accept→subscribe window (dropped mid session setup)
            // never gets a disconnect event (fires once per hub lifetime). If not evicted here
            // it lingers in peers until Stop, inflating ActiveConnectionCount.
            if (hub.IsDisconnected && peers.TryRemove(hub, out _))
            {
                Shared.Observability.RpcMetrics.ConnectionsActiveDelta(-1, serverEndpoint);
            }

            if (onConnected is null)
            {
                return;
            }

            _ = NotifyAsync(hub, onConnected);

            static async Task NotifyAsync(THub target, Func<THub, Task> callback)
            {
                try
                {
                    await callback(target).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    // A connect-callback exception must not kill the receive path
                    // (no console dependency — trace only).
                    System.Diagnostics.Trace.TraceError($"onConnected callback threw: {e}");
                }
            }
        });

        void Stop()
        {
            Volatile.Write(ref accepting, 0); // a stop is final: no channel accepted while the listener is being torn down
            stopListening();
            foreach (THub hub in peers.Keys.ToArray())
            {
                hub.Dispose();
            }

            // A hub that never raised Disconnected would keep its gauge increment alive after the peer table is
            // dropped, so the tail is released in one go instead of one decrement per hub.
            int remaining = peers.Count;
            peers.Clear();
            if (remaining > 0)
            {
                Shared.Observability.RpcMetrics.ConnectionsActiveDelta(-remaining, serverEndpoint);
            }

            stopped.TrySetResult(true);
        }

        try
        {
            startListening();
        }
        catch
        {
            Stop();
            linkedCts.Dispose();
            throw;
        }

        var handle = new RpcListenHandle(Stop, linkedCts, () => peers.Count)
        {
            ListenTask = stopped.Task,
            StopAccepting = () => Volatile.Write(ref accepting, 0),
            DrainHubsAsync = DrainPeerHubsAsync,
        };

        // One shared budget for every peer: the drains start together, so the wall-clock wait is the caller's
        // timeout, not timeout × peer count. Peers accepted after the snapshot are left to Dispose.
        async Task<bool> DrainPeerHubsAsync(TimeSpan timeout, CancellationToken drainToken)
        {
            THub[] hubs = peers.Keys.ToArray();
            if (hubs.Length == 0)
            {
                return true;
            }

            var drains = new Task<bool>[hubs.Length];
            for (int i = 0; i < hubs.Length; i++)
            {
                drains[i] = hubs[i].DrainAsync(timeout, drainToken);
            }

            bool[] drained = await Task.WhenAll(drains).ConfigureAwait(false);
            foreach (bool completed in drained)
            {
                if (!completed)
                {
                    return false;
                }
            }

            return true;
        }

        // Stop must also be observable through cancellation (so ListenTask never stays incomplete forever).
        linkedCts.Token.Register(static state => ((Action)state!).Invoke(), new Action(Stop), useSynchronizationContext: false);

        return Task.FromResult(handle);
    }
}
