using Communication.Network.RUDP;
using Communication.Shared.Channels;
using Communication.Shared.Reconnect;
using Communication.Shared.Sessions;
using DRPC.Shared.Network;

namespace DRPC.Client.Network;

/// <summary>
/// Re-establishes a hub's session after a drop that was not the caller's decision (F08). The retry loop, its backoff and
/// its attempt cap are the communication layer's — this class only dials again, assembles a session for the same hub and
/// rebinds it, then keeps the connection gauge honest.
/// </summary>
/// <remarks>
/// Same hub object throughout: the caller holds the reference it got from <c>ConnectAsync</c>, so rebuilding the hub would
/// hand back an object nobody is looking at. Transport authentication is not repeated here either — the transport's own
/// handshake (including any DTLS/certificate work) runs inside the re-dial.
/// </remarks>
sealed class RpcSessionResumeDriver : IDisposable
{
    readonly HubBase _hub;
    readonly RpcEndpoint _endpoint;
    readonly RudpTransportOptions _transportOptions;
    readonly RpcSessionResumeOptions _options;
    readonly ReconnectingConnector<OwnedChannel> _connector;
    readonly CancellationTokenSource _stop = new();

    int _disposed;
    int _resuming;

    internal RpcSessionResumeDriver(
        HubBase hub,
        RpcEndpoint endpoint,
        RudpTransportOptions transportOptions,
        RpcSessionResumeOptions options)
    {
        _hub = hub;
        _endpoint = endpoint;
        _transportOptions = transportOptions;
        _options = options;
        _connector = new ReconnectingConnector<OwnedChannel>(options.Policy);
    }

    /// <summary>Raised after a re-dialed session was bound to the hub, so the caller can count the connection again.</summary>
    internal event Action? Resumed;

    /// <summary>Starts watching the hub. The first drop begins a resume; the hub ends normally if the policy gives up.</summary>
    internal void Start() => _hub.SessionLost += OnSessionLost;

    void OnSessionLost(Exception? reason)
    {
        // One resume at a time: a second drop cannot be reported while the first is still dialing, and the connector would
        // only join that same loop anyway.
        if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _resuming, 1) != 0)
        {
            return;
        }

        _ = ResumeAsync();
    }

    async Task ResumeAsync()
    {
        try
        {
            OwnedChannel? channel = await _connector.ConnectAsync(DialAsync, _stop.Token).ConfigureAwait(false);
            if (channel is null)
            {
                // Stopped by Dispose, or the policy exhausted its attempts / rejected its own configuration.
                if (Volatile.Read(ref _disposed) != 0 || _stop.IsCancellationRequested)
                {
                    return;
                }

                _hub.AbandonSessionResume("The RPC session could not be re-established within the reconnect policy.");
                return;
            }

            ISession session = (_options.SessionFactory ?? DefaultSessionFactory)(_hub, channel.Channel);

            // Rebinding re-runs the hello/identity exchange on the new session; pending calls are replayed or failed there.
            _hub.ReattachSession(session);
            Resumed?.Invoke();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning(
                $"RPC session resume to {_endpoint.Host}:{_endpoint.Port} failed: {ex.Message}");
            _hub.AbandonSessionResume($"The RPC session could not be re-established: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _resuming, 0);
        }
    }

    static ISession DefaultSessionFactory(DRPC.Shared.Interface.IHubBase hub, IMessageChannel channel)
        => HubSessionFactory.CreateRudpSession(channel, hub);

    /// <summary>One attempt for the connector: a plain re-dial to the candidate this hub originally reached.</summary>
    async Task<OwnedChannel> DialAsync(CancellationToken cancellationToken)
    {
        var connector = new RudpConnector();
        bool connected = await connector.ConnectAsync(_endpoint.Host, _endpoint.Port, _transportOptions, cancellationToken)
            .ConfigureAwait(false);

        if (!connected || connector.Channel is null)
        {
            // Both a false result and a thrown dial are one failed attempt, and the connector's policy decides the next one.
            throw new InvalidOperationException($"RPC resume could not reach {_endpoint.Host}:{_endpoint.Port}.");
        }

        return new OwnedChannel(connector.Channel);
    }

    /// <summary>Stops the attempts and leaves the hub alone — the terminal path (Dispose, Disconnect) already ran.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _hub.SessionLost -= OnSessionLost;

        // Cancel only: the connector awaits the loop itself, and disposing this token source while that wait is pending
        // would fault it with ObjectDisposedException instead of stopping it.
        _stop.Cancel();
        _ = _connector.DisposeAsync().AsTask();
    }

    /// <summary>
    /// The re-dialed channel as the connector owns it. Both the connector and the session dispose it (the session owns
    /// its channel by contract); RUDP's disposal is idempotent, so the second call is a no-op.
    /// </summary>
    sealed class OwnedChannel : IAsyncDisposable
    {
        internal OwnedChannel(IMessageChannel channel) => Channel = channel;

        internal IMessageChannel Channel { get; }

        public ValueTask DisposeAsync()
        {
            Channel.Dispose();
            return default;
        }
    }
}
