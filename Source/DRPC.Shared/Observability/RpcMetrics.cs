using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace DRPC.Shared.Observability;

/// <summary>
/// The RPC runtime's metric and trace surface: one <see cref="Meter"/> named <c>DRPC</c> and one
/// <see cref="System.Diagnostics.ActivitySource"/> named <c>DRPC</c>.
/// </summary>
/// <remarks>
/// <para>
/// With no listener attached every entry point returns immediately (each instrument's <c>Enabled</c> is false), so
/// instrumentation adds no measurable cost to the wire path. The runtime state that feeds the tags must therefore
/// stay allocation-free — tags are built only after the guard.
/// </para>
/// <para>
/// <b>Cardinality.</b> Tags carry only the hub's simple type name (<c>hub</c>) and the contract method name
/// (<c>method</c>) — never parameter values, call ids, endpoints or peer addresses. The upper bound is
/// (number of hub types) × (number of contract methods per hub); a project with 10 hubs of 20 methods each sees at
/// most 200 <c>method</c> values and 10 <c>hub</c> values. Dynamic strings passed as tags would break that bound, so
/// they are never allowed.
/// </para>
/// </remarks>
public static class RpcMetrics
{
    static readonly Meter RpcMeter = new("DRPC");

    /// <summary>The <see cref="Meter"/> behind every <c>rpc.*</c> instrument. Subscribe to <c>DRPC</c>.</summary>
    public static Meter Meter => RpcMeter;

    /// <summary>The call <see cref="System.Diagnostics.ActivitySource"/>. One <see cref="Activity"/> per inbound call.</summary>
    public static ActivitySource ActivitySource { get; } = new("DRPC");

    static readonly Counter<long> CallsStarted =
        RpcMeter.CreateCounter<long>("rpc.calls.started", "{call}", "Inbound RPC dispatches that began handler execution.");

    static readonly Counter<long> CallsCompleted =
        RpcMeter.CreateCounter<long>("rpc.calls.completed", "{call}", "Inbound RPC dispatches that finished and answered.");

    static readonly Counter<long> CallsFailed =
        RpcMeter.CreateCounter<long>("rpc.calls.failed", "{call}", "RPC calls that failed and were answered with an error, tagged with the decimal RpcErrorCode value — or with send_failed when the answer itself could not be written to the transport (a local delivery failure has no wire code).");

    static readonly Counter<long> RequestsDropped =
        RpcMeter.CreateCounter<long>("rpc.requests.dropped", "{request}", "Inbound requests rejected or suppressed before reaching a handler, tagged with the reason.");

    static readonly Counter<long> PeerContractMismatches =
        RpcMeter.CreateCounter<long>("rpc.peer.contract_mismatch", "{peer}", "Peer hellos whose contract version or hash disagreed with this endpoint's.");

    static readonly Histogram<double> CallDurationHistogram =
        RpcMeter.CreateHistogram<double>("rpc.call.duration", "ms", "Inbound handler execution time.");

    static readonly UpDownCounter<long> CallsActive =
        RpcMeter.CreateUpDownCounter<long>("rpc.calls.active", "{call}", "Inbound calls currently executing a handler.");

    static readonly UpDownCounter<long> ConnectionsActive =
        RpcMeter.CreateUpDownCounter<long>("rpc.connections.active", "{connection}", "Connections currently held by a listening endpoint.");

    /// <summary>True when something is listening to the <c>DRPC</c> meter — the guard every hot-path instrumentation point checks.</summary>
    public static bool Enabled => CallsStarted.Enabled;

    /// <summary>True when the active-gauge instrument has a collector; snapshotted by <see cref="InboundCallMetrics.TryBegin"/>.</summary>
    internal static bool ActiveGaugeEnabled => CallsActive.Enabled;

    /// <summary>
    /// True when either collector is attached: a trace collector alone must still get the per-call activity, a metric
    /// collector alone the counters. Hot paths read this before they resolve a tag value — naming a method allocates for a
    /// hand-built registration table, and no collector means no tag is ever built.
    /// </summary>
    internal static bool AnyListener => Enabled || ActivitySource.HasListeners();

    /// <summary>Records an inbound dispatch that started a handler.</summary>
    public static void CallStarted(string hub)
    {
        if (!CallsStarted.Enabled)
        {
            return;
        }

        CallsStarted.Add(1, new KeyValuePair<string, object?>("hub", hub));
    }

    /// <summary>Records an inbound dispatch that completed. <paramref name="status"/> is <c>ok</c>, <c>error</c>, or <c>cancelled</c>.</summary>
    public static void CallCompleted(string hub, string status)
    {
        if (!CallsCompleted.Enabled)
        {
            return;
        }

        CallsCompleted.Add(1, new KeyValuePair<string, object?>[]
        {
            new("hub", hub),
            new("status", status),
        });
    }

    /// <summary>Records a call that ended in an error response. <paramref name="code"/> is the decimal <c>RpcErrorCode</c> value, or <c>send_failed</c> for an answer the transport refused.</summary>
    public static void CallFailed(string hub, string code)
    {
        if (!CallsFailed.Enabled)
        {
            return;
        }

        CallsFailed.Add(1, new KeyValuePair<string, object?>[]
        {
            new("hub", hub),
            new("code", code),
        });
    }

    /// <summary>Records an inbound request that never reached a handler (draining, overload, unknown method, filter rejection, …).</summary>
    public static void RequestDropped(string reason)
    {
        if (!RequestsDropped.Enabled)
        {
            return;
        }

        RequestsDropped.Add(1, new KeyValuePair<string, object?>("reason", reason));
    }

    /// <summary>Records a peer contract version/hash disagreement (calls still proceed unless the endpoint rejects them).</summary>
    public static void PeerContractMismatch()
    {
        if (!PeerContractMismatches.Enabled)
        {
            return;
        }

        PeerContractMismatches.Add(1);
    }

    /// <summary>Records inbound handler execution time in milliseconds.</summary>
    public static void CallDuration(double milliseconds, string hub, string method)
    {
        if (!CallDurationHistogram.Enabled)
        {
            return;
        }

        CallDurationHistogram.Record(milliseconds, new KeyValuePair<string, object?>[]
        {
            new("hub", hub),
            new("method", method),
        });
    }

    /// <summary>Tracks how many inbound calls are executing a handler right now.</summary>
    public static void CallActiveDelta(long delta, string hub)
    {
        if (!CallsActive.Enabled)
        {
            return;
        }

        CallsActive.Add(delta, new KeyValuePair<string, object?>("hub", hub));
    }

    /// <summary>Tracks live connections held by a listening endpoint (<paramref name="endpoint"/> is <c>host:port</c> when known).</summary>
    public static void ConnectionsActiveDelta(long delta, string? endpoint)
    {
        if (!ConnectionsActive.Enabled)
        {
            return;
        }

        if (endpoint is null)
        {
            ConnectionsActive.Add(delta);
            return;
        }

        ConnectionsActive.Add(delta, new KeyValuePair<string, object?>("endpoint", endpoint));
    }

    /// <summary>Starts the per-call <see cref="Activity"/>, linking the caller's trace context when one arrived.</summary>
    public static Activity? StartCall(string hub, string method, ActivityContext parentContext)
    {
        if (!ActivitySource.HasListeners())
        {
            return null;
        }

        var tags = new ActivityTagsCollection
        {
            { "hub", hub },
            { "method", method },
        };

        Activity? activity = parentContext == default
            ? ActivitySource.StartActivity($"{hub}.{method}", ActivityKind.Server)
            : ActivitySource.StartActivity($"{hub}.{method}", ActivityKind.Server, parentContext, tags);

        if (activity is not null && parentContext == default)
        {
            activity.SetTag("hub", hub);
            activity.SetTag("method", method);
        }

        return activity;
    }
}
