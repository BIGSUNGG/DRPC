using System.Threading;

namespace DRPC.Shared.Network;

/// <summary>
/// The ambient call information a handler can receive: declare it as the last parameter of a contract method and the
/// dispatcher fills it in (the parameter is never serialized — the caller has nothing to send for it).
/// </summary>
/// <remarks>
/// The struct is read-only and carries no state beyond the three values, so a handler that ignores it pays nothing.
/// <see cref="CancellationToken"/> is cancelled when the caller cancels, when the deadline passes, or when the session
/// drops; <see cref="Deadline"/> is <c>null</c> when the caller sent no deadline. A one-way call (call id 0) is not
/// registered for cancellation — nothing can answer it and no peer cancel can name it — so its token is
/// <see cref="CancellationToken.None"/>; observe <c>HubBase.IsDisconnected</c> there instead.
/// </remarks>
public readonly struct RpcCallContext
{
    /// <summary>Creates a context for one inbound call.</summary>
    public RpcCallContext(long callId, CancellationToken cancellationToken, System.DateTimeOffset? deadline)
    {
        CallId = callId;
        CancellationToken = cancellationToken;
        Deadline = deadline;
    }

    /// <summary>The calling peer's call id (0 for a one-way call).</summary>
    public long CallId { get; }

    /// <summary>Cancelled when the call is abandoned — by the caller, by the deadline, or by a dropped connection.
    /// <see cref="CancellationToken.None"/> for a one-way call (id 0), which is not tracked.</summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>The caller's deadline, or <c>null</c> when the call carried none.</summary>
    public System.DateTimeOffset? Deadline { get; }

    /// <summary>
    /// Converts Unix milliseconds to a deadline; 0 (the wire value for "no deadline") becomes <c>null</c>.
    /// </summary>
    public static System.DateTimeOffset? DeadlineFromUnixMs(long deadlineUnixMs)
        => deadlineUnixMs > 0 ? System.DateTimeOffset.FromUnixTimeMilliseconds(deadlineUnixMs) : null;
}
