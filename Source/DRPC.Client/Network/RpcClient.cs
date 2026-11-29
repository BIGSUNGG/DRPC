using Communication.Network.RUDP;
using Communication.Shared.Channels;
using Communication.Shared.Reconnect;
using DRPC.Shared.Network;

namespace DRPC.Client.Network;

/// <summary>
/// Assembles hubs after an RUDP connection is established. The generated
/// <c>{Hub}.ConnectAsync</c> calls these methods.
/// </summary>
public static class RpcClient
{
    /// <summary>
    /// Connects to the server and assembles a hub of <typeparamref name="THub"/> over the
    /// resulting channel. Uses the transport stack's default connect timeout (about 5 seconds).
    /// </summary>
    /// <param name="host">Server host name or address.</param>
    /// <param name="port">Server port.</param>
    /// <param name="connectionKey">Shared connection key, or null for the transport layer's default key
    /// (a public constant — not authentication). Both endpoints must agree.</param>
    /// <param name="hubFactory">Creates the hub from the connected channel.</param>
    /// <param name="cancellationToken">Cancels the connect attempt.</param>
    /// <exception cref="InvalidOperationException">Connection refused, host resolution failed, or retries exhausted.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public static Task<THub> ConnectAsync<THub>(
        string host,
        int port,
        string? connectionKey,
        Func<IMessageChannel, THub> hubFactory,
        CancellationToken cancellationToken = default)
        where THub : Shared.Network.HubBase
        => ConnectAsync(host, port, connectionKey, 0, hubFactory, cancellationToken);

    /// <summary>
    /// When <paramref name="connectTimeoutMs"/> is set, connection failure against a silent host
    /// (packet black hole) is confirmed within that time. Zero or less keeps the transport stack
    /// default (about 5 seconds).
    /// </summary>
    /// <param name="host">Server host name or address.</param>
    /// <param name="port">Server port.</param>
    /// <param name="connectionKey">Shared connection key, or null for the transport layer's default key
    /// (a public constant — not authentication). Both endpoints must agree.</param>
    /// <param name="connectTimeoutMs">Connect timeout in milliseconds; 0 or less for the transport default.</param>
    /// <param name="hubFactory">Creates the hub from the connected channel.</param>
    /// <param name="cancellationToken">Cancels the connect attempt.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="connectTimeoutMs"/> is negative.</exception>
    /// <exception cref="InvalidOperationException">Connection refused, host resolution failed, or retries exhausted.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public static async Task<THub> ConnectAsync<THub>(
        string host,
        int port,
        string? connectionKey,
        int connectTimeoutMs,
        Func<IMessageChannel, THub> hubFactory,
        CancellationToken cancellationToken = default)
        where THub : Shared.Network.HubBase
    {
        if (connectTimeoutMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(connectTimeoutMs));
        }

        return await ConnectCoreAsync<THub>(host, port,
            HubSessionFactory.CreateTransportOptions(connectionKey, connectTimeoutMs),
            hubFactory, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Specifies transport options (key, connect timeout, CRC32c integrity, etc.) in bulk via
    /// <see cref="RpcEndpointOptions"/>.
    /// </summary>
    /// <param name="host">Server host name or address.</param>
    /// <param name="port">Server port.</param>
    /// <param name="endpointOptions">Transport options to apply.</param>
    /// <param name="hubFactory">Creates the hub from the connected channel.</param>
    /// <param name="cancellationToken">Cancels the connect attempt.</param>
    /// <exception cref="ArgumentNullException"><paramref name="endpointOptions"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Connection refused, host resolution failed, or retries exhausted.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public static Task<THub> ConnectWithOptionsAsync<THub>(
        string host,
        int port,
        RpcEndpointOptions endpointOptions,
        Func<IMessageChannel, THub> hubFactory,
        CancellationToken cancellationToken = default)
        where THub : Shared.Network.HubBase
    {
        if (endpointOptions is null)
        {
            throw new ArgumentNullException(nameof(endpointOptions));
        }

        return ConnectCoreAsync<THub>(host, port, endpointOptions.ToTransportOptions(),
            hubFactory, cancellationToken, endpointOptions);
    }

    /// <summary>Single path from transport-option assembly through connect and hub assembly (deduplication — structure review finding).</summary>
    /// <summary>
    /// Serializes connect loops per destination: two concurrent connects that both carry a
    /// <see cref="ReconnectPolicy"/> must not run two overlapping retry passes over the same candidates. Keyed by the
    /// candidate set rather than process-wide, so an unrelated client (another server, another endpoint list) never waits
    /// behind this one's retry loop. The legacy single-attempt path never takes it.
    /// </summary>
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> ConnectGates = new(StringComparer.Ordinal);

    static readonly object CurrentEndpointGate = new();

    static RpcEndpoint? currentEndpoint;

    /// <summary>
    /// The candidate the last successful connect reached, or null before the first one. Static because the connect
    /// surface is: it answers "which server is this client on" for the failover case, and a second connect overwrites
    /// it rather than keeping history.
    /// </summary>
    public static RpcEndpoint? CurrentEndpoint
    {
        get
        {
            lock (CurrentEndpointGate)
            {
                return currentEndpoint;
            }
        }
    }

    static async Task<THub> ConnectCoreAsync<THub>(
        string host,
        int port,
        RudpTransportOptions transportOptions,
        Func<IMessageChannel, THub> hubFactory,
        CancellationToken cancellationToken,
        RpcEndpointOptions? endpointOptions = null)
        where THub : Shared.Network.HubBase
    {
        RpcEndpoint[] candidates = CandidatesOf(host, port, endpointOptions);
        ReconnectPolicy? policy = endpointOptions?.ReconnectPolicy;

        // No policy = the original one-shot behavior, including which exception escapes.
        if (policy is null)
        {
            THub? direct = await TryConnectAsync(candidates[0], transportOptions, hubFactory, cancellationToken, endpointOptions)
                .ConfigureAwait(false);

            return direct ?? throw new InvalidOperationException("Failed to connect to server.");
        }

        // One gate per candidate set: same-destination connects serialize, everything else proceeds immediately.
        SemaphoreSlim gate = ConnectGates.GetOrAdd(
            string.Join(",", System.Linq.Enumerable.Select(candidates, static c => c.Host + ":" + c.Port)),
            static _ => new SemaphoreSlim(1, 1));

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // One Random per loop: the jitter sequence is then reproducible across a session rather than reseeded.
            var jitter = new Random();
            int consecutiveFailures = 0;

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                for (int i = 0; i < candidates.Length; i++)
                {
                    if (await TryConnectAsync(candidates[i], transportOptions, hubFactory, cancellationToken, endpointOptions)
                            .ConfigureAwait(false) is { } hub)
                    {
                        return hub;
                    }

                    // MaxAttempts counts consecutive failed attempts, one per candidate try — the meaning
                    // Communication.Shared.Reconnect.ReconnectPolicy documents (not whole passes over the list).
                    consecutiveFailures++;

                    if (policy.MaxAttempts is int maxAttempts && consecutiveFailures >= maxAttempts)
                    {
                        throw new InvalidOperationException(
                            $"Failed to connect to server after {consecutiveFailures} attempt(s) over {candidates.Length} endpoint(s).");
                    }
                }

                // NextDelay(0) is the wait before the first retry (after one failed attempt); the delay must stay
                // cancellable so a cancelled or disposed client leaves no waiter behind.
                await Task.Delay(policy.NextDelay(consecutiveFailures - 1, jitter), cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>One attempt against one candidate. Returns null for a transport refusal; throws what must not be retried.</summary>
    static async Task<THub?> TryConnectAsync<THub>(
        RpcEndpoint candidate,
        RudpTransportOptions transportOptions,
        Func<IMessageChannel, THub> hubFactory,
        CancellationToken cancellationToken,
        RpcEndpointOptions? endpointOptions)
        where THub : Shared.Network.HubBase
    {
        var connector = new RudpConnector();

        bool connected;
        try
        {
            // The transport signals a refused, unreachable or timed-out host in both ways: a false result and a
            // thrown socket/timeout exception. Both are failover events, so both end this candidate.
            connected = await connector.ConnectAsync(candidate.Host, candidate.Port, transportOptions, cancellationToken)
                    .ConfigureAwait(false)
                && connector.Channel is not null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning(
                $"RPC connect to {candidate.Host}:{candidate.Port} failed: {ex.Message}");
            return null;
        }

        if (!connected || connector.Channel is null)
        {
            return null;
        }

        IMessageChannel channel = connector.Channel;
        THub hub;
        try
        {
            hub = hubFactory(channel);

            // The hub never constructs options itself: the surface that accepted them attaches them here. Negotiated
            // features are readable per hub (hub.PeerFeatures); they are not written back to the shared options.
            if (endpointOptions is not null)
            {
                hub.AttachEndpointOptions(endpointOptions);
            }
        }
        catch
        {
            // The client channel owns the RUDP host (polling thread + NetManager), so a factory that throws
            // during hub assembly would leak the socket and thread on every failed reconnect. The server path
            // is safe as-is: Communication disposes the accepted channel there.
            try
            {
                channel.Dispose();
            }
            catch
            {
                // A cleanup failure must not mask the factory's exception.
            }

            throw;
        }

        lock (CurrentEndpointGate)
        {
            currentEndpoint = candidate;
        }

        // The connection gauge is tagged with the endpoint this client actually reached, so a failover is visible.
        // With resume enabled a hub outlives its socket, so the gauge tracks the state, not the event: one increment on
        // every transition to connected and one decrement on every transition away (a resumable drop is a "connected"
        // hub that is momentarily dialing, and a give-up drops through the same path as an ordinary disconnect).
        string endpointTag = candidate.Host + ":" + candidate.Port;
        int connectionActive = 1;
        Shared.Observability.RpcMetrics.ConnectionsActiveDelta(1, endpointTag);

        void SetConnectionActive(bool active)
        {
            int previous = Interlocked.Exchange(ref connectionActive, active ? 1 : 0);
            if (previous != (active ? 1 : 0))
            {
                Shared.Observability.RpcMetrics.ConnectionsActiveDelta(active ? 1 : -1, endpointTag);
            }
        }

        hub.Disconnected += () => SetConnectionActive(false);
        if (hub.IsDisconnected)
        {
            SetConnectionActive(false);
        }

        // F08: started after the options are attached (it reads the hub's resume state) and before the hub is returned,
        // so a drop between connect and the caller's first call still resumes.
        if (hub.IsSessionResumeEnabled && endpointOptions?.SessionResume is { } resumeOptions)
        {
            var driver = new RpcSessionResumeDriver(hub, candidate, transportOptions, resumeOptions);
            hub.SessionLost += _ => SetConnectionActive(false);
            driver.Resumed += () => SetConnectionActive(true);
            hub.AttachSessionResumeDriver(driver);
            driver.Start();
        }

        return hub;
    }

    /// <summary>The configured candidates, or the single host/port the caller passed (validated once, before connecting).</summary>
    static RpcEndpoint[] CandidatesOf(string host, int port, RpcEndpointOptions? endpointOptions)
    {
        IReadOnlyList<RpcEndpoint>? configured = endpointOptions?.Endpoints;
        if (configured is null || configured.Count == 0)
        {
            return new[] { new RpcEndpoint(host, port) };
        }

        var candidates = new RpcEndpoint[configured.Count];
        for (int i = 0; i < candidates.Length; i++)
        {
            RpcEndpoint candidate = configured[i];
            if (string.IsNullOrWhiteSpace(candidate.Host))
            {
                throw new ArgumentException($"Endpoints[{i}].Host is empty.", nameof(endpointOptions));
            }

            if (candidate.Port is < 1 or > 65535)
            {
                throw new ArgumentException($"Endpoints[{i}].Port must be 1-65535.", nameof(endpointOptions));
            }

            candidates[i] = candidate;
        }

        return candidates;
    }
}
