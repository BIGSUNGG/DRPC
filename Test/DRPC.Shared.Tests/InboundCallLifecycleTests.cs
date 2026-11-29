using System.Diagnostics;
using DRPC.Shared.Message;
using DRPC.Shared.Network;
using Xunit;

namespace DRPC.Shared.Tests;

/// <summary>
/// Round 3 — the inbound call lifecycle the audit found holes in: what a dropping session, a duplicated call id, a call
/// id that cannot be answered and a cancel that beats the handler all do to one in-flight call. Each test fails on the
/// pre-fix behaviour, so the wrong version cannot quietly come back.
/// </summary>
// In the metrics collection: the contract-mismatch stress test fires the process-wide DRPC counter, which
// PeerContractNegotiationTests counts globally.
[Collection(MetricsCollection.Name)]
public class InboundCallLifecycleTests
{
    static readonly byte[] Payload = { 1, 2, 3 };

    /// <summary>
    /// ARCH-010: RpcCallContext promises the handler token is cancelled when the session drops. Nothing cancelled it, so a
    /// handler that observes the token kept running on a dead connection and held its MaxConcurrentIncoming slot.
    /// </summary>
    [Fact]
    public async Task Session_drop_cancels_a_running_handler_and_answers_cancelled()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        hub.PublishWithCallContextForTest(
            new Dictionary<int, Func<byte[], Task<byte[]>>>
            {
                [7] = async _ =>
                {
                    started.TrySetResult(true);
                    try
                    {
                        // Long enough that only the session drop can end it.
                        await Task.Delay(TimeSpan.FromSeconds(30), hub.CurrentCallContextForTest.CancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        cancelled.TrySetResult(true);
                        throw;
                    }

                    return Array.Empty<byte>();
                },
            },
            new Dictionary<int, RpcDeliveryMode> { [7] = RpcDeliveryMode.ReliableOrdered });

        Task dispatch = hub.DispatchForTest(new HubBase.RequestEnvelope(42, 7, Payload, 0, cancellable: true));
        await started.Task;

        hub.NotifyDisconnected(new IOException("transport closed"));

        Task settled = await Task.WhenAny(dispatch, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(dispatch, settled);
        Assert.True(await cancelled.Task);
        ProcedureCallErrorMessage error = Assert.Single(session.Sent.OfType<ProcedureCallErrorMessage>());
        Assert.Equal(42u, error.CallId);
        Assert.Equal(RpcErrorCode.Cancelled, error.ErrorCode);
        Assert.Empty(session.Sent.OfType<ProcedureCallResponseMessage>());
    }

    /// <summary>
    /// ARCH-013: the request carries a 64-bit call id, every response a 32-bit one. An id that does not fit would have its
    /// answer truncated onto another call, so the frame is refused and the peer dropped.
    /// </summary>
    [Theory]
    [InlineData((long)uint.MaxValue + 1)]
    [InlineData(-1)]
    public void Call_id_outside_the_32_bit_response_range_drops_the_peer(long callId)
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        int runs = 0;
        hub.PublishForTest(
            new Dictionary<int, Func<byte[], Task<byte[]>>>
            {
                [3] = _ =>
                {
                    runs++;
                    return Task.FromResult(Array.Empty<byte>());
                },
            },
            new Dictionary<int, RpcDeliveryMode> { [3] = RpcDeliveryMode.ReliableOrdered });

        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessageV2(callId, 3, Payload, 0));

        Assert.Equal(1, session.DisconnectCount);
        Assert.Equal(0, runs);
        Assert.Empty(session.Sent.OfType<ProcedureCallResponseMessage>());
    }

    /// <summary>The last id the 32-bit response field can carry is still served, so the guard cuts only what it must.</summary>
    [Fact]
    public async Task Highest_32_bit_call_id_is_still_served()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        hub.PublishForTest(
            new Dictionary<int, Func<byte[], Task<byte[]>>>
            {
                [3] = static _ => Task.FromResult(new byte[] { 9 }),
            },
            new Dictionary<int, RpcDeliveryMode> { [3] = RpcDeliveryMode.ReliableOrdered });

        await hub.DispatchForTest(new HubBase.RequestEnvelope(uint.MaxValue, 3, Payload, 0, cancellable: true));

        Assert.Equal(0, session.DisconnectCount);
        ProcedureCallResponseMessage response = Assert.Single(session.Sent.OfType<ProcedureCallResponseMessage>());
        Assert.Equal(uint.MaxValue, response.CallId);
    }

    /// <summary>
    /// ARCH-014: two calls with the same id. The indexer replaced the live call's state — leaking its token and handing the
    /// peer's cancel to the wrong handler — and the shared id then let one call's completion drop the other's state. The
    /// duplicate is refused instead, and the live call keeps both its state and its answer.
    /// </summary>
    [Fact]
    public async Task Duplicate_call_id_is_refused_and_keeps_the_live_call()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        hub.PublishForTest(
            new Dictionary<int, Func<byte[], Task<byte[]>>>
            {
                [5] = async _ =>
                {
                    started.TrySetResult(true);
                    await release.Task;
                    return new byte[] { 7 };
                },
            },
            new Dictionary<int, RpcDeliveryMode> { [5] = RpcDeliveryMode.ReliableOrdered });

        Task live = hub.DispatchForTest(new HubBase.RequestEnvelope(9, 5, Payload, 0, cancellable: true));
        await started.Task;

        // Bounded: the pre-fix version replaced the live state and left this dispatch waiting for the handler.
        Task duplicate = hub.DispatchForTest(new HubBase.RequestEnvelope(9, 5, Payload, 0, cancellable: true));
        Task refused = await Task.WhenAny(duplicate, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(duplicate, refused);
        await duplicate;

        ProcedureCallErrorMessage error = Assert.Single(session.Sent.OfType<ProcedureCallErrorMessage>());
        Assert.Equal(9u, error.CallId);
        Assert.Equal(RpcErrorCode.ValidationFailed, error.ErrorCode);
        Assert.Empty(session.Sent.OfType<ProcedureCallResponseMessage>());

        release.TrySetResult(true);
        await live;

        ProcedureCallResponseMessage response = Assert.Single(session.Sent.OfType<ProcedureCallResponseMessage>());
        Assert.Equal(9u, response.CallId);
        Assert.Equal(0, hub.InFlightRequestCount);
    }

    /// <summary>
    /// ARCH-017: the call state used to be registered only after the authorization hook answered, so a cancel arriving
    /// while the hook was deciding found nothing to cancel — the handler then ran with a fresh, uncancelled token and
    /// answered as if nothing had happened.
    /// </summary>
    [Fact]
    public async Task Cancel_that_arrives_during_authorization_reaches_the_handler()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        var authorizeEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAuthorize = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int completions = 0;

        hub.AuthorizeHandler = async _ =>
        {
            authorizeEntered.TrySetResult(true);
            await releaseAuthorize.Task;
            return true;
        };

        hub.PublishWithCallContextForTest(
            new Dictionary<int, Func<byte[], Task<byte[]>>>
            {
                [4] = async _ =>
                {
                    // Observes the token, as the documented contract tells a handler to.
                    await Task.Delay(TimeSpan.FromSeconds(30), hub.CurrentCallContextForTest.CancellationToken);
                    Interlocked.Increment(ref completions);
                    return new byte[] { 1 };
                },
            },
            new Dictionary<int, RpcDeliveryMode> { [4] = RpcDeliveryMode.ReliableOrdered });

        Task dispatch = hub.DispatchForTest(new HubBase.RequestEnvelope(11, 4, Payload, 0, cancellable: true));
        await authorizeEntered.Task;

        hub.OnReceiveProcedureCallCancelMessage(new ProcedureCallCancelMessage(11));
        releaseAuthorize.TrySetResult(true);

        Task settled = await Task.WhenAny(dispatch, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(dispatch, settled);
        await dispatch;

        Assert.Equal(0, Volatile.Read(ref completions));
        ProcedureCallErrorMessage error = Assert.Single(session.Sent.OfType<ProcedureCallErrorMessage>());
        Assert.Equal(11u, error.CallId);
        Assert.Equal(RpcErrorCode.Cancelled, error.ErrorCode);
        Assert.Empty(session.Sent.OfType<ProcedureCallResponseMessage>());
        Assert.Equal(0, hub.InFlightRequestCount);
    }

    /// <summary>
    /// ARCH-017 follow-up: registering before authorization is only safe when every exit path removes the entry again.
    /// The authorization refusal and the unknown-method return sit outside the handler's try, so their CallState (and the
    /// deadline timer it may carry) used to stay in the table for the hub's lifetime — a negotiated peer could grow
    /// server memory without bound by repeating either request, and the leaked id could never be reused.
    /// </summary>
    [Fact]
    public async Task Early_returns_leave_no_registration_behind()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);

        // Method 1 is refused by the hook; method 99 is authorized but not published, so it takes the unknown-method return.
        hub.AuthorizeHandler = methodId => Task.FromResult(methodId != 1);
        hub.PublishForTest(
            new Dictionary<int, Func<byte[], Task<byte[]>>>
            {
                [1] = static _ => Task.FromResult(Array.Empty<byte>()),
            },
            new Dictionary<int, RpcDeliveryMode> { [1] = RpcDeliveryMode.ReliableOrdered });

        // A wire deadline is what makes the leak a timer as well as a CTS, so it is part of the reproduction.
        long deadline = DateTimeOffset.UtcNow.AddSeconds(30).ToUnixTimeMilliseconds();
        for (int i = 1; i <= 5; i++)
        {
            await hub.DispatchForTest(new HubBase.RequestEnvelope(i, 1, Payload, deadline, cancellable: true));
            await hub.DispatchForTest(new HubBase.RequestEnvelope(100 + i, 99, Payload, deadline, cancellable: true));
        }

        Assert.Equal(0, InFlightCallCount(hub));
        Assert.Equal(0, hub.InFlightRequestCount);
        Assert.Equal(10, session.Sent.OfType<ProcedureCallErrorMessage>().Count());
    }

    /// <summary>
    /// The in-flight table has no public surface (deliberately), and the property under test is a hub-lifetime leak, so
    /// the test reads the field the way the existing HubBase tests read their internals.
    /// </summary>
    static int InFlightCallCount(HubBase hub)
    {
        var field = typeof(HubBase).GetField("_inFlightCalls",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return ((System.Collections.ICollection)field.GetValue(hub)!).Count;
    }

    /// <summary>
    /// ARCH-012: publishing the contract and receiving the peer's hello evaluate the same two fields. The evaluation used
    /// to be able to see the other side's half missing on both threads and lose the check entirely, leaving a mismatched
    /// peer connected under RejectContractMismatch. Both entry points now settle the evaluation under one gate.
    /// </summary>
    [Fact]
    public async Task Contract_mismatch_is_still_rejected_under_concurrent_publish_and_hello()
    {
        const string contractA = "IServerProcedures:0=aaaabbbb;IClientProcedures:0=ccccdddd";
        var mismatched = new RpcPeerHelloMessage(RpcContract.Version, (uint)RpcContract.LocalFeatures, RpcContract.ComputeHash("different"));

        for (int iteration = 0; iteration < 200; iteration++)
        {
            var options = new RpcEndpointOptions { RejectContractMismatch = true };
            var session = new FakeSession();
            using var hub = new TestHub(session);
            hub.AttachEndpointOptions(options);

            using var gate = new ManualResetEventSlim(false);
            Task publish = Task.Run(() =>
            {
                gate.Wait();
                hub.PublishContractForTest(contractA);
            });
            Task negotiate = Task.Run(() =>
            {
                gate.Wait();
                hub.OnReceivePeerHelloMessage(mismatched);
            });
            gate.Set();
            await Task.WhenAll(publish, negotiate);

            Assert.Equal(1, session.DisconnectCount);
        }
    }

    /// <summary>
    /// ARCH-012: the mismatch decision now runs under the evaluation gate but disconnects outside it, because Disconnect
    /// raises the user's Disconnected handler — which may re-enter the hub. A handler that does gets its call served
    /// instead of deadlocking the evaluation.
    /// </summary>
    [Fact]
    public async Task Disconnected_handler_may_re_enter_the_hub_during_a_mismatch()
    {
        const string contractA = "IServerProcedures:0=aaaabbbb;IClientProcedures:0=ccccdddd";
        var options = new RpcEndpointOptions { RejectContractMismatch = true };
        var session = new FakeSession();
        using var hub = new TestHub(session);
        hub.AttachEndpointOptions(options);
        hub.PublishContractForTest(contractA);
        int reentries = 0;
        hub.Disconnected += () =>
        {
            // Re-enters the same evaluation path from inside the disconnect.
            hub.PublishContractForTest(contractA);
            Interlocked.Increment(ref reentries);
        };

        Task negotiate = Task.Run(() => hub.OnReceivePeerHelloMessage(
            new RpcPeerHelloMessage(RpcContract.Version, (uint)RpcContract.LocalFeatures, RpcContract.ComputeHash("different"))));

        Task settled = await Task.WhenAny(negotiate, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(negotiate, settled);
        await negotiate;
        Assert.Equal(1, Volatile.Read(ref reentries));
        Assert.Equal(1, session.DisconnectCount);
    }

    /// <summary>
    /// PERF(3.8.1): the V2 boundary passed cancellable:true for every id, so a one-way request (id 0) paid for a CallState,
    /// its CancellationTokenSource and an _inFlightCalls insert that no reader could ever observe — id 0 has no answer
    /// channel and no peer cancel can name it. The handler must still run and hold its concurrency slot, while the
    /// in-flight table stays empty for the whole call, so the count is read while the handler is suspended (pre-fix: 1).
    /// </summary>
    [Fact]
    public async Task One_way_request_runs_its_handler_without_registering_an_in_flight_call()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int handled = 0;

        hub.PublishForTest(
            new Dictionary<int, Func<byte[], Task<byte[]>>>
            {
                [1] = async _ =>
                {
                    started.TrySetResult(true);
                    await release.Task;
                    Interlocked.Increment(ref handled);
                    // The returned bytes are discarded: a one-way call has nowhere to send them.
                    return new byte[] { 9 };
                },
            },
            new Dictionary<int, RpcDeliveryMode> { [1] = RpcDeliveryMode.ReliableOrdered });

        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessageV2(0, 1, Payload, 0));

        await WaitForAsync(() => started.Task.IsCompleted, "the one-way handler never started");
        Assert.Equal(0, InFlightCallCount(hub));
        Assert.Equal(1, hub.InFlightRequestCount);

        release.TrySetResult(true);
        await WaitForAsync(() => Volatile.Read(ref handled) == 1 && hub.InFlightRequestCount == 0,
            "the one-way handler never finished");

        Assert.Equal(0, InFlightCallCount(hub));
        Assert.Equal(0, hub.InFlightRequestCount);
        Assert.Empty(session.Sent);
    }

    /// <summary>
    /// The one-way skip is enforced at the registration point, not only at the V2 boundary: an envelope that claims
    /// cancellable:true for id 0 — what the pre-fix boundary produced — is refused the CallState as well. The count is read
    /// while the handler is suspended, because a wrongly tracked call is removed again by the time the dispatch returns.
    /// </summary>
    [Fact]
    public async Task Cancellable_envelope_for_call_id_zero_registers_nothing()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        hub.PublishForTest(
            new Dictionary<int, Func<byte[], Task<byte[]>>>
            {
                [1] = async _ =>
                {
                    started.TrySetResult(true);
                    await release.Task;
                    return new byte[] { 9 };
                },
            },
            new Dictionary<int, RpcDeliveryMode> { [1] = RpcDeliveryMode.ReliableOrdered });

        Task dispatch = hub.DispatchForTest(new HubBase.RequestEnvelope(0, 1, Payload, 0, cancellable: true));

        await WaitForAsync(() => started.Task.IsCompleted, "the one-way handler never started");
        Assert.Equal(0, InFlightCallCount(hub));

        release.TrySetResult(true);
        await dispatch;

        Assert.Equal(0, InFlightCallCount(hub));
        Assert.Empty(session.Sent);
    }

    /// <summary>
    /// A one-way request holds no CallState, so the spent-deadline drop has to be decided from the envelope — otherwise it
    /// would be the one path that ran a handler whose budget was already gone (the drop it used to get through
    /// <c>CallState.Expired</c>).
    /// </summary>
    [Fact]
    public async Task One_way_request_past_its_deadline_never_runs_the_handler()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        int handled = 0;

        hub.PublishForTest(
            new Dictionary<int, Func<byte[], Task<byte[]>>>
            {
                [1] = _ =>
                {
                    Interlocked.Increment(ref handled);
                    return Task.FromResult(new byte[] { 9 });
                },
            },
            new Dictionary<int, RpcDeliveryMode> { [1] = RpcDeliveryMode.ReliableOrdered });

        long spent = DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeMilliseconds();
        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessageV2(0, 1, Payload, spent));
        // Settle, so a handler started later by mistake is also caught.
        await Task.Delay(50);

        Assert.Equal(0, Volatile.Read(ref handled));
        Assert.Equal(0, InFlightCallCount(hub));
        Assert.Empty(session.Sent);
    }

    /// <summary>
    /// SEC-002: the wire deadline has no upper bound, but the remaining budget was fed straight into a CancelAfter timer.
    /// A deadline past <c>int.MaxValue</c> ms (~24.8 days) overflowed <c>TimeSpan.FromMilliseconds</c> or exceeded
    /// CancelAfter's own 49.7-day maximum, so an ordinary long call was answered <c>Unhandled</c> with a stack trace
    /// instead of running its handler. The budget saturates at <c>int.MaxValue</c>; saturation is not expiry, so the call
    /// still runs and is answered normally.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_budget_past_the_timer_maximum_still_runs_the_handler(bool unboundedDeadline)
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        int runs = 0;

        hub.PublishForTest(
            new Dictionary<int, Func<byte[], Task<byte[]>>>
            {
                [3] = _ =>
                {
                    Interlocked.Increment(ref runs);
                    return Task.FromResult(new byte[] { 9 });
                },
            },
            new Dictionary<int, RpcDeliveryMode> { [3] = RpcDeliveryMode.ReliableOrdered });

        // A hostile absolute deadline, and an ordinary 60-day one that already exceeds CancelAfter's maximum.
        long deadline = unboundedDeadline
            ? long.MaxValue
            : DateTimeOffset.UtcNow.AddDays(60).ToUnixTimeMilliseconds();
        await hub.DispatchForTest(new HubBase.RequestEnvelope(11, 3, Payload, deadline, cancellable: true));

        Assert.Equal(1, Volatile.Read(ref runs));
        Assert.IsType<ProcedureCallResponseMessage>(Assert.Single(session.Sent));
        Assert.Equal(0, InFlightCallCount(hub));
    }

    /// <summary>
    /// The receive boundary starts the dispatch itself, so its completion can only be observed by polling.</summary>
    static async Task WaitForAsync(Func<bool> condition, string failure)
    {
        for (int attempt = 0; attempt < 500; attempt++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.True(condition(), failure);
    }
}

/// <summary>
/// ARCH-015: the per-call metric block reports completed/duration/active only when it also reported started. A collector
/// that listens to some other instrument (a dashboard graph per instrument, or a listener attached mid-call) used to get a
/// completed call with no started one, an uptime-sized duration and an active gauge that went below zero.
/// </summary>
[Collection(MetricsCollection.Name)]
public class InboundCallMetricsGuardTests
{
    [Fact]
    public async Task A_partial_collector_never_sees_a_completion_without_a_start()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        hub.PublishNamedForTest(
            new Dictionary<int, Func<byte[], Task<byte[]>>> { [3] = static data => Task.FromResult(data) },
            new Dictionary<int, RpcDeliveryMode> { [3] = RpcDeliveryMode.ReliableOrdered },
            new Dictionary<int, string> { [3] = "Echo" });

        // Only the tail of the call is collected: the started counter is not listened to, so nothing reported started.
        using var partial = new MetricCapture("rpc.calls.completed", "rpc.calls.active", "rpc.calls.duration");

        await hub.DispatchForTest(new ProcedureCallRequestMessage(11u, 3, new byte[] { 1, 2 }));

        Assert.Equal(0d, partial.Sum("rpc.calls.completed"));
        Assert.Equal(0d, partial.Sum("rpc.calls.active"));
        Assert.Equal(0d, partial.Sum("rpc.calls.duration"));
    }

    /// <summary>
    /// ARCH-022: the collector flags were read in <c>Report</c>, not at the start, so a trace-only listener let TryBegin
    /// allocate the per-call state and a metric collector attached while the handler was suspended then recorded a
    /// completed call with no started one, an uptime-sized duration and a negative active gauge. The flags are snapshotted
    /// at start now, so the mid-call collector sees no half-call — and the trace side is untouched by that gate.
    /// </summary>
    [Fact]
    public async Task A_metric_collector_attached_mid_call_sees_no_completion_without_a_start()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        hub.PublishNamedForTest(
            new Dictionary<int, Func<byte[], Task<byte[]>>>
            {
                [3] = async data =>
                {
                    started.TrySetResult(true);
                    await release.Task;
                    return data;
                },
            },
            new Dictionary<int, RpcDeliveryMode> { [3] = RpcDeliveryMode.ReliableOrdered },
            new Dictionary<int, string> { [3] = "Echo" });

        // Trace only at first: enough for TryBegin to run, not enough for any metric.
        var stopped = new List<Activity>();
        using var trace = new ActivityListener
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
        ActivitySource.AddActivityListener(trace);

        Task dispatch = hub.DispatchForTest(new ProcedureCallRequestMessage(11u, 3, new byte[] { 1, 2 }));
        await started.Task;

        // The metric collector attaches only now, while the call is already mid-flight.
        using var midCall = new MetricCapture("rpc.calls.started", "rpc.calls.completed", "rpc.calls.active",
            "rpc.calls.duration");
        release.TrySetResult(true);
        await dispatch;

        Assert.Equal(0d, midCall.Sum("rpc.calls.completed"));
        Assert.Equal(0d, midCall.Sum("rpc.calls.duration"));
        Assert.Equal(0d, midCall.Sum("rpc.calls.active"));
        Assert.Single(session.Sent);
        lock (stopped)
        {
            Assert.Single(stopped);
        }
    }
}
