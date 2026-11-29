using System.Diagnostics;

namespace DRPC.Shared.Observability;

/// <summary>
/// One inbound call's instrumentation state: the start timestamp, the activity, and the outcome the dispatch reports at
/// its single exit point.
/// </summary>
/// <remarks>
/// <para>
/// This state lives on the heap, in one object allocated only when a collector is attached, and deliberately not in the
/// dispatch state machine. Those locals were seven fields of the state machine's box — <c>string hub</c>, <c>string
/// method</c>, <c>long started</c>, <c>bool on</c>, <c>Activity?</c>, <c>string? status</c>, <c>string? code</c> — so a
/// suspending dispatch paid for them on every request even with no listener attached; the box is allocated per call, the
/// listeners are not. Here the same state costs the box a single reference that stays null in the common case.
/// </para>
/// <para>
/// <see cref="TryBegin"/> is the only way to get an instance and returns <c>null</c> when no collector is attached, so a
/// call site never has to distinguish "instrumentation is disabled" from "the call has no instrumentation yet". It also
/// snapshots which metric instruments had a collector: <see cref="Report"/> gates on that snapshot, so a collector that
/// attaches mid-call never sees the tail of a call whose head it missed.
/// </para>
/// </remarks>
internal sealed class InboundCallMetrics
{
    readonly string hub;
    readonly string method;
    readonly long started;
    readonly Activity? activity;
    readonly bool counters;
    readonly bool activeGauge;
    string? status;
    string? code;

    InboundCallMetrics(string hub, string method, long started, Activity? activity, bool counters, bool activeGauge)
    {
        this.hub = hub;
        this.method = method;
        this.started = started;
        this.activity = activity;
        this.counters = counters;
        this.activeGauge = activeGauge;
    }

    /// <summary>The hub name every report of this call is tagged with.</summary>
    public string Hub => hub;

    /// <summary>
    /// Starts instrumentation for one inbound call, or returns <c>null</c> when neither a metric collector nor a trace
    /// collector is attached — the state the wire path runs in by default, and the one that must allocate nothing.
    /// </summary>
    public static InboundCallMetrics? TryBegin(string hub, string method)
    {
        // Both listeners are checked: a trace collector alone must still get the per-call activity, a metric collector
        // alone the counters. Each RpcMetrics entry point then no-ops for the one it does not own.
        if (!RpcMetrics.AnyListener)
        {
            return null;
        }

        // The metric flags are snapshotted here, not read again in Report: a collector attached while the call is
        // suspended would otherwise record a completion, an uptime-sized duration or an active-gauge decrement whose
        // start it never saw. Report is gated on the same snapshot so a partially attached collector sees no half-call.
        var metrics = new InboundCallMetrics(hub, method, Stopwatch.GetTimestamp(),
            RpcMetrics.StartCall(hub, method, Activity.Current?.Context ?? default),
            RpcMetrics.Enabled, RpcMetrics.ActiveGaugeEnabled);
        RpcMetrics.CallStarted(hub);
        RpcMetrics.CallActiveDelta(1, hub);
        return metrics;
    }

    /// <summary>
    /// Records how the dispatch ended. <paramref name="status"/> is <c>ok</c>, <c>error</c> or <c>cancelled</c>;
    /// <paramref name="failureCode"/> is the decimal <c>RpcErrorCode</c> or <c>send_failed</c>, and stays <c>null</c> for
    /// a call that succeeded.
    /// </summary>
    public void Ended(string status, string? failureCode = null)
    {
        this.status = status;
        code = failureCode;
    }

    /// <summary>
    /// Reports the call once, from the dispatch's single exit point. A call that never recorded an outcome is not
    /// reported, and a metric that had no collector when the call began is not reported either: a listener attached after
    /// the call started would otherwise record an uptime-sized duration and an active-gauge decrement the matching
    /// increment never made.
    /// </summary>
    public void Report()
    {
        if (status is null)
        {
            return;
        }

        if (counters)
        {
            double elapsedMs = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
            RpcMetrics.CallDuration(elapsedMs, hub, method);
            RpcMetrics.CallCompleted(hub, status);

            if (code is not null)
            {
                RpcMetrics.CallFailed(hub, code);
            }
        }

        if (activeGauge)
        {
            RpcMetrics.CallActiveDelta(-1, hub);
        }

        if (activity is not null)
        {
            if (status == "ok")
            {
                activity.SetStatus(ActivityStatusCode.Ok);
            }
            else
            {
                activity.SetStatus(ActivityStatusCode.Error, code);
            }

            activity.Dispose();
        }
    }
}
