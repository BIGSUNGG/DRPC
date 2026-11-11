namespace DRPC.Shared.Network;

/// <summary>
/// Server listening lifetime handle. On <see cref="Dispose"/>, stops the listener and cleans up the
/// registered peer hubs.
/// </summary>
public sealed class RpcListenHandle : IAsyncDisposable, IDisposable
{
    readonly Action? _stop;
    readonly CancellationTokenSource? _linkedCts;
    readonly Func<int>? _activeConnectionCount;
    int _disposed;

    /// <summary>Creates a handle from an optional stop action, cancellation source, and connection-count probe.</summary>
    public RpcListenHandle(Action? stop, CancellationTokenSource? linkedCts = null,
        Func<int>? activeConnectionCount = null)
    {
        _stop = stop;
        _linkedCts = linkedCts;
        _activeConnectionCount = activeConnectionCount;
    }

    /// <summary>
    /// The number of currently accepted peer hubs (sibling proposal P4 operational signal). Increases on
    /// accept and decreases on disconnect; a rough indicator of server saturation against the connection
    /// cap (<c>MaxConnections</c>).
    /// </summary>
    public int ActiveConnectionCount => _activeConnectionCount?.Invoke() ?? 0;

    /// <summary>
    /// The Task corresponding to the listening loop. Awaitable independently of <see cref="Dispose"/>;
    /// it always completes on stop or cancellation.
    /// </summary>
    public Task? ListenTask { get; init; }

    /// <summary>
    /// Stops accepting new connections without touching the peers already accepted — the first step of
    /// <see cref="DrainAsync"/>. <c>null</c> on a hand-built handle (no accept loop to stop).
    /// </summary>
    public Action? StopAccepting { get; init; }

    /// <summary>
    /// Drains every peer hub this listener still holds — supplied by the server-side listen path,
    /// <c>null</c> on a hand-built handle. Receives the caller's timeout and token.
    /// </summary>
    public Func<TimeSpan, CancellationToken, Task<bool>>? DrainHubsAsync { get; init; }

    /// <summary>
    /// Opt-in graceful shutdown step: stops accepting new connections, then drains the peer hubs the listener still
    /// holds (each hub refuses new requests and waits for the ones already running). Nothing is disposed here — call
    /// <see cref="Dispose"/> (or <see cref="DisposeAsync"/>) afterwards to release the listener and the peers.
    /// Returns <c>true</c> when every in-flight request completed, <c>false</c> when <paramref name="timeout"/>
    /// elapsed first. <see cref="Dispose"/> on its own keeps its immediate behavior: it does not wait.
    /// </summary>
    /// <param name="timeout">Maximum wait for the in-flight requests of every held peer (one shared budget).</param>
    /// <param name="cancellationToken">Cancels the wait (the hubs stay closed to new requests).</param>
    public async Task<bool> DrainAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        try
        {
            StopAccepting?.Invoke();
        }
        catch
        {
            // A failing accept-loop stop must not abort the drain of the peers already accepted.
        }

        Func<TimeSpan, CancellationToken, Task<bool>>? drainHubs = DrainHubsAsync;
        if (drainHubs is null)
        {
            return true;
        }

        return await drainHubs(timeout, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stops the listener and releases the linked cancellation source.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _linkedCts?.Cancel();
        }
        catch
        {
            // A failed cancel request must not block cleanup.
        }

        try
        {
            _stop?.Invoke();
        }
        catch
        {
            // Exceptions during cleanup must not propagate to the caller.
        }

        _linkedCts?.Dispose();
    }

    /// <summary>Async counterpart of <see cref="Dispose"/>; completes synchronously.</summary>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return default;
    }
}
