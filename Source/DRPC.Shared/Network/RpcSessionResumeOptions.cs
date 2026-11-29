using Communication.Shared.Channels;
using Communication.Shared.Reconnect;
using Communication.Shared.Sessions;
using DRPC.Shared.Interface;

namespace DRPC.Shared.Network;

/// <summary>How a call that was in flight when the transport dropped is settled after the client reconnects (F08).</summary>
public enum RpcSessionResumeMode
{
    /// <summary>
    /// Every in-flight call fails with <see cref="Message.RpcErrorCode.SessionLost"/>. The default: a caller never has a
    /// call silently executed twice.
    /// </summary>
    FailNonIdempotent = 0,

    /// <summary>
    /// Calls this end declared idempotent are resent on the new connection (same call id, remaining deadline); every
    /// other call still fails with <see cref="Message.RpcErrorCode.SessionLost"/>.
    /// </summary>
    ResendIdempotent = 1,
}

/// <summary>
/// Opt-in session resume (F08): keep the hub alive across a transport drop by reconnecting and rebinding the same session,
/// instead of failing the hub the way <see cref="RpcEndpointOptions.ReconnectPolicy"/> does for the initial connect.
/// Leave <see cref="RpcEndpointOptions.SessionResume"/> null and a drop keeps today's behavior exactly.
/// </summary>
/// <remarks>
/// <para>
/// <b>Scope.</b> Resume is client-side only, because the server cannot tell a resumed connection from a fresh one. The
/// hub object stays the same (<see cref="HubBase"/> rebinds its session), so callers holding the hub reference — and any
/// state the hub keeps — survive the gap. Per-connection state the application keeps outside the hub does not, and a call
/// that already reached the peer before the drop may still be executed once more if it declared itself idempotent.
/// </para>
/// <para>
/// <b>Budget.</b> The reconnect itself is bounded by <see cref="Policy"/> plus the endpoint candidates. Calls that are
/// waiting keep their original deadline across the gap, so a resumed call can never outlive its timeout.
/// </para>
/// </remarks>
public sealed class RpcSessionResumeOptions
{
    /// <summary>
    /// Policy for in-flight calls during the gap. Default <see cref="RpcSessionResumeMode.FailNonIdempotent"/>: a
    /// non-idempotent mutation is never replayed on the application's behalf unless it explicitly opted in.
    /// </summary>
    public RpcSessionResumeMode Mode { get; set; } = RpcSessionResumeMode.FailNonIdempotent;

    /// <summary>
    /// Idempotency test for outgoing calls: <c>(hub type name, method id) -> may be resent after a reconnect?</c>. Only
    /// consulted when <see cref="Mode"/> is <see cref="RpcSessionResumeMode.ResendIdempotent"/>; null means no call is
    /// resendable, which makes that mode behave like <see cref="RpcSessionResumeMode.FailNonIdempotent"/>.
    /// </summary>
    public Func<string, int, bool>? IsIdempotent { get; set; }

    /// <summary>
    /// Backoff for the reconnect attempts (Communication <c>ReconnectingConnector</c> / <c>ReconnectPolicy</c>). Default
    /// <see cref="ReconnectPolicy.Default"/>: 250 ms doubling to 30 s with jitter, retrying until cancelled. Set
    /// <see cref="ReconnectPolicy.MaxAttempts"/> to give up; the hub then fails its pending calls and raises
    /// <see cref="HubBase.Disconnected"/> as before.
    /// </summary>
    public ReconnectPolicy Policy { get; set; } = ReconnectPolicy.Default;

    /// <summary>
    /// Builds the session for the same hub over a re-dialed channel: <c>(hub, channel) -> session</c>. Null uses
    /// <see cref="HubSessionFactory.CreateRudpSession(Communication.Shared.Channels.IMessageChannel, Interface.IHubBase)"/>
    /// with the default queue options — the same assembly the generated <c>ConnectAsync</c> uses. Supply one only when the
    /// hub was assembled with custom session/queue options, so a resumed session matches the original.
    /// </summary>
    public Func<IHubBase, IMessageChannel, ISession>? SessionFactory { get; set; }

    /// <summary>True when a call identified by <paramref name="methodId"/> may be resent on the new connection.</summary>
    internal bool IsIdempotentCall(string hubTypeName, int methodId)
    {
        if (Mode != RpcSessionResumeMode.ResendIdempotent || IsIdempotent is null)
        {
            return false;
        }

        try
        {
            return IsIdempotent(hubTypeName, methodId);
        }
        catch (Exception)
        {
            // A throwing predicate must not resurrect a mutation we cannot prove safe: treat it as non-idempotent.
            return false;
        }
    }
}
