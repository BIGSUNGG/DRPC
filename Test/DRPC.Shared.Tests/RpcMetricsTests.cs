using System.Diagnostics;
using DRPC.Shared.Message;
using DRPC.Shared.Network;
using DRPC.Shared.Observability;
using Xunit;

namespace DRPC.Shared.Tests;

/// <summary>Keeps the meter-capturing tests from running next to the allocation gate, which measures the same paths.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class MetricsCollection
{
    public const string Name = "RpcMetrics";
}

/// <summary>
/// Observability gate (F01). The fixed instrument names, their tags and the per-call activity are part of the public
/// surface a dashboard binds to, so they are asserted here instead of being trusted. The last test pins the guard that
/// keeps every instrumentation point free while nobody listens.
/// </summary>
[Collection(MetricsCollection.Name)]
public class RpcMetricsTests
{
    static TestHub HubWithNamedEcho(FakeSession session, out Func<byte[], Task<byte[]>>? handler)
    {
        var hub = new TestHub(session);
        handler = null;
        hub.PublishNamedForTest(
            new Dictionary<int, Func<byte[], Task<byte[]>>> { [3] = static data => Task.FromResult(data) },
            new Dictionary<int, RpcDeliveryMode> { [3] = RpcDeliveryMode.ReliableOrdered },
            new Dictionary<int, string> { [3] = "Echo" });
        return hub;
    }

    [Fact]
    public async Task Completed_call_records_started_completed_duration_and_returns_the_active_gauge()
    {
        var session = new FakeSession();
        TestHub hub = HubWithNamedEcho(session, out _);

        using var metrics = new MetricCapture();

        await hub.DispatchForTest(new ProcedureCallRequestMessage(11u, 3, new byte[] { 1, 2 }));

        Assert.Equal(1d, metrics.Sum("rpc.calls.started"));
        Assert.Equal(1d, metrics.Sum("rpc.calls.completed"));
        Assert.Equal("TestHub", metrics.Single("rpc.calls.started").Tag("hub"));
        Assert.Equal("ok", metrics.Single("rpc.calls.completed").Tag("status"));
        Assert.Equal(0d, metrics.Sum("rpc.calls.active")); // the +1/-1 pair cancels out
        Assert.Equal("TestHub", metrics.Single("rpc.call.duration").Tag("hub")); // Single also pins the count
        Assert.Equal("Echo", metrics.Single("rpc.call.duration").Tag("method"));
        Assert.True(metrics.Single("rpc.call.duration").Value >= 0);
        Assert.Equal(0d, metrics.Sum("rpc.calls.failed"));
    }

    [Fact]
    public async Task Failing_handler_records_the_wire_error_code()
    {
        var session = new FakeSession();
        var hub = new TestHub(session);
        hub.PublishNamedForTest(
            new Dictionary<int, Func<byte[], Task<byte[]>>> { [3] = static _ => throw new InvalidOperationException("boom") },
            new Dictionary<int, RpcDeliveryMode> { [3] = RpcDeliveryMode.ReliableOrdered },
            new Dictionary<int, string> { [3] = "Echo" });

        using var metrics = new MetricCapture();

        await hub.DispatchForTest(new ProcedureCallRequestMessage(11u, 3, Array.Empty<byte>()));

        Assert.Equal(1d, metrics.Sum("rpc.calls.started"));
        Assert.Equal("error", metrics.Single("rpc.calls.completed").Tag("status"));
        Assert.Equal(1d, metrics.Sum("rpc.calls.failed"));
        Assert.Equal("1", metrics.Single("rpc.calls.failed").Tag("code")); // RpcErrorCode.Unhandled
        Assert.Equal(0d, metrics.Sum("rpc.calls.active"));
        Assert.Equal(RpcErrorCode.Unhandled, session.Expect<ProcedureCallErrorMessage>(0).ErrorCode);
    }

    [Fact]
    public async Task Rejected_request_is_counted_as_dropped_and_never_starts_a_call()
    {
        var session = new FakeSession();
        var hub = new TestHub(session);
        hub.PublishNamedForTest(
            new Dictionary<int, Func<byte[], Task<byte[]>>> { [3] = static data => Task.FromResult(data) },
            new Dictionary<int, RpcDeliveryMode> { [3] = RpcDeliveryMode.ReliableOrdered },
            new Dictionary<int, string> { [3] = "Echo" });

        using var metrics = new MetricCapture();

        await hub.DispatchForTest(new ProcedureCallRequestMessage(12u, 99, Array.Empty<byte>()));

        Assert.Equal(1d, metrics.Sum("rpc.requests.dropped"));
        Assert.Equal("unknown_method", metrics.Single("rpc.requests.dropped").Tag("reason"));
        Assert.Equal(0d, metrics.Sum("rpc.calls.started"));
        Assert.Equal(0d, metrics.Sum("rpc.calls.completed"));
    }

    [Fact]
    public async Task Answer_delivery_failure_is_counted_and_does_not_escape_the_dispatch()
    {
        var session = new FakeSession();
        TestHub hub = HubWithNamedEcho(session, out _);
        // Every send throws: the dispatch must absorb it (the caller sees its own timeout) but still record the failure.
        session.OnSend = static _ => throw new IOException("transport is gone");

        using var metrics = new MetricCapture();

        await hub.DispatchForTest(new ProcedureCallRequestMessage(11u, 3, new byte[] { 1 }));

        Assert.Equal(1d, metrics.Sum("rpc.calls.failed"));
        Assert.Equal("send_failed", metrics.Single("rpc.calls.failed").Tag("code"));

        // F01(b): the two instruments must agree about the call. An answer the transport refused was not a success —
        // reporting status="ok" next to failed{send_failed} made the completion and failure counters contradict.
        Assert.Equal("error", metrics.Single("rpc.calls.completed").Tag("status"));
        Assert.Equal(0d, metrics.Sum("rpc.calls.active"));
    }

    [Fact]
    public async Task Each_call_produces_one_activity_with_the_handler_outcome()
    {
        var session = new FakeSession();
        TestHub hub = HubWithNamedEcho(session, out _);

        var stopped = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == "DRPC",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (stopped)
                {
                    stopped.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        await hub.DispatchForTest(new ProcedureCallRequestMessage(11u, 3, new byte[] { 1 }));

        Activity activity;
        lock (stopped)
        {
            activity = Assert.Single(stopped);
        }

        Assert.Equal("TestHub.Echo", activity.DisplayName);
        Assert.Equal(ActivityKind.Server, activity.Kind);
        Assert.Equal("TestHub", activity.GetTagItem("hub"));
        Assert.Equal("Echo", activity.GetTagItem("method"));
        Assert.Equal(ActivityStatusCode.Ok, activity.Status);
    }

    [Fact]
    public void No_listener_keeps_every_instrumentation_point_off()
    {
        Assert.False(RpcMetrics.Enabled);
    }
}
