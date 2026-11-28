using System.Collections.Concurrent;
using Communication.Network.RUDP;
using DRPC.Shared;
using DRPC.Shared.Interface;
using DRPC.Shared.Message;
using DRPC.Shared.Network;
using Xunit;

namespace DRPC.Shared.Tests;

/// <summary>
/// HubBase unit tests: CallId, timeouts, concurrency, error paths, and delivery-mode wiring. Observed via FakeSession with no network.
/// </summary>
public class HubBaseTests
{
    static readonly byte[] Payload = { 1, 2, 3 };

    [Fact]
    public async Task SendRPC_OneWay_UsesCallIdZero()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);

        await hub.SendRPC(7, Payload, RpcDeliveryMode.ReliableOrdered);

        var request = First<ProcedureCallRequestMessage>(session);
        Assert.Equal(0u, request.CallId);
        Assert.Equal(7, request.MethodId);
        Assert.Equal(Payload, request.ParameterData);
    }

    [Fact]
    public async Task SendRPC_AppliesRequestedDeliveryMode()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);

        await hub.SendRPC(1, Payload, RpcDeliveryMode.Unreliable);
        await hub.SendRPC(2, Payload, RpcDeliveryMode.ReliableSequenced);

        Assert.Equal(RudpDeliveryMethod.Unreliable, Assert.IsType<RudpSendOptions>(session.SentOptions[0]).DeliveryMethod);
        Assert.Equal(RudpDeliveryMethod.ReliableSequenced, Assert.IsType<RudpSendOptions>(session.SentOptions[1]).DeliveryMethod);
    }

    [Fact]
    public async Task RequestRPC_AllocatesNonZeroMonotonicCallIds()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);

        Task<byte[]> first = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered);
        Task<byte[]> second = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered);

        var sent = session.Sent.OfType<ProcedureCallRequestMessage>().ToArray();
        Assert.Equal(2, sent.Length);
        Assert.Equal(1u, sent[0].CallId);
        Assert.Equal(2u, sent[1].CallId);

        hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(1u, Payload));
        hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(2u, Payload));
        Assert.Equal(Payload, await first);
        Assert.Equal(Payload, await second);
    }

    [Fact]
    public async Task RequestRPC_PerCallTimeout_MessageReportsPerCallBudget()
    {
        // Diagnostic accuracy — if the call expired on its per-call budget (50ms) but the message reported the hub default (30s), operators would suspect the wrong knob.
        var session = new FakeSession();
        using var hub = new TestHub(session) { RpcTimeout = TimeSpan.FromSeconds(30) };

        TimeoutException ex = await Assert.ThrowsAsync<TimeoutException>(() =>
            hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered, TimeSpan.FromMilliseconds(50)));

        Assert.Contains("00:00:00.05", ex.Message);
        Assert.DoesNotContain("00:00:30", ex.Message);
    }

    [Fact]
    public async Task TimeoutTimer_ParksWhenPendingTableIsEmpty()
    {
        // Idle parking — when the pending table empties, the 1Hz timer is returned and re-created on the next timed call
        // (avoids idle-server cost that grows with the number of peers).
        var session = new FakeSession();
        using var hub = new TestHub(session) { RpcTimeout = TimeSpan.FromMilliseconds(50) };

        var timerField = typeof(HubBase).GetField("_timeoutTimer",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        // The timer is protecting the call from the moment it starts (EnsureTimeoutTimer runs synchronously before the send await).
        Task<byte[]> pending = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered);
        Assert.NotNull(timerField.GetValue(hub));
        await Assert.ThrowsAsync<TimeoutException>(() => pending);

        // The tick that handled the expiry parks the timer after finishing its scan — we wait by polling instead of sleeping (faster, narrower flake window).
        await WaitUntilAsync(() => timerField.GetValue(hub) is null);

        // Re-creation — the next timed call is protected by a fresh timer immediately (the expiry tick parks again on the same tick, so only the start is observable).
        Task<byte[]> second = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered);
        Assert.NotNull(timerField.GetValue(hub));
        await Assert.ThrowsAsync<TimeoutException>(() => second);
    }

    [Fact]
    public async Task TimeoutTimer_ParksWhenOnlyInfiniteBudgetCallsRemain()
    {
        // Peers with only unlimited-budget (long-poll) calls left also park — deadline 0 is not scanned, so the tick would do nothing.
        // Before the fix (park only when the table was empty), a single unlimited call kept the 1Hz tick alive for the hub's whole lifetime.
        var session = new FakeSession();
        using var hub = new TestHub(session) { RpcTimeout = TimeSpan.FromMilliseconds(50) };

        var timerField = typeof(HubBase).GetField("_timeoutTimer",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        Task<byte[]> timed = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered); // timer starts protecting
        Task<byte[]> infinite = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered, Timeout.InfiniteTimeSpan);
        await Assert.ThrowsAsync<TimeoutException>(() => timed); // the timed wait dies — only the unlimited call remains

        await WaitUntilAsync(() => timerField.GetValue(hub) is null); // parks — before the fix the table never emptied, keeping the tick forever

        hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(2u, Payload)); // the unlimited call accepts its response
        Assert.Equal(Payload, await infinite);
    }

    [Fact]
    public async Task TimeoutTimer_IsReusedAcrossSendsAndReArmsAfterIdleParking()
    {
        // The send path no longer takes the timer lock when a timer is already alive (double-checked fast path), so
        // the steady state must keep reusing one Timer instance. After idle parking a new timed call has to get a
        // fresh timer and that timer still has to fire — a park that swallowed the wake-up would silently disable
        // timeouts for every later call.
        var session = new FakeSession();
        using var hub = new TestHub(session) { RpcTimeout = TimeSpan.FromMinutes(1) };

        var timerField = typeof(HubBase).GetField("_timeoutTimer",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;

        // One long-lived timed call keeps a deadline-bounded wait registered for the whole reuse phase (with none
        // left, the tick would legitimately park the timer between two sends).
        Task<byte[]> keeper = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered);
        object timer = timerField.GetValue(hub)!;
        Assert.NotNull(timer);

        // Many sends while the timer is alive — the instance is reused instead of re-created per send.
        for (uint callId = 2; callId <= 9; callId++)
        {
            Task<byte[]> call = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered);
            hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(callId, Payload));
            Assert.Equal(Payload, await call);
            Assert.Same(timer, timerField.GetValue(hub));
        }

        hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(1u, Payload));
        Assert.Equal(Payload, await keeper);

        // Idle parking (polled, no fixed sleep) — then re-activation by the next timed call.
        await WaitUntilAsync(() => timerField.GetValue(hub) is null);

        Task<byte[]> rearmed = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered, TimeSpan.FromMilliseconds(50));
        object freshTimer = timerField.GetValue(hub)!;
        Assert.NotNull(freshTimer);
        Assert.NotSame(timer, freshTimer); // a new timer, not the parked one

        // The re-armed timer still scans: the 50ms per-call budget expires on the next 1s tick.
        await Assert.ThrowsAsync<TimeoutException>(() => rearmed);
    }

    [Fact]
    public void IsDisconnected_LatchesAfterDisconnectNotification()
    {
        // A hub disconnected before subscription can never raise the Disconnected event — an observation signal is needed for listener reclaim (RpcHost immediate reclaim).
        var session = new FakeSession();
        using var hub = new TestHub(session);

        Assert.False(hub.IsDisconnected);
        hub.NotifyDisconnected(new InvalidOperationException("test disconnect"));
        Assert.True(hub.IsDisconnected);
    }

    [Fact]
    public async Task Dispose_WhileRequestInFlight_DoesNotLeakUnobservedException()
    {
        // Normal server-stop path — even with a request in flight, Dispose (semaphore release) must not leave an unobserved exception.
        var session = new FakeSession();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var hub = new TestHub(session) { MaxConcurrentIncoming = 1 };
        hub.Register(1, async _ =>
        {
            started.TrySetResult();
            await release.Task;
            return Payload;
        });

        // The test double (TestHub) observes the dispatch task — without the firewall (pre-fix), the ObjectDisposedException from the release race would surface here.
        Task processing = hub.DispatchForTest(new ProcedureCallRequestMessage(1u, 1, Payload));
        await started.Task;
        hub.Dispose(); // releasing the gate while a slot is held — the exact moment finally's Release can throw
        release.TrySetResult();

        await processing; // the firewall absorbs the normal-shutdown race — the dispatch task must complete intact
    }

    [Fact]
    public async Task RequestRPC_Timeout_ThrowsTimeoutException()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session) { RpcTimeout = TimeSpan.FromMilliseconds(50) };

        await Assert.ThrowsAsync<TimeoutException>(() => hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered));
    }

    [Fact]
    public async Task RequestRPC_PerCallTimeout_OverridesHubDefault()
    {
        // Even with the hub default at 30s, a 50ms per-call budget throws TimeoutException — cuts this call short without sacrificing the global cap.
        var session = new FakeSession();
        using var hub = new TestHub(session) { RpcTimeout = TimeSpan.FromSeconds(30) };

        await Assert.ThrowsAsync<TimeoutException>(() =>
            hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered, TimeSpan.FromMilliseconds(50)));
    }

    [Fact]
    public async Task RequestRPC_PerCallInfinite_OverridesFiniteHubDefault()
    {
        // The other direction: even with the hub default at 50ms (≈1s scan tick), choosing unlimited for this call keeps the wait alive — a late response is accepted.
        var session = new FakeSession();
        using var hub = new TestHub(session) { RpcTimeout = TimeSpan.FromMilliseconds(50) };

        Task<byte[]> pending = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered, Timeout.InfiniteTimeSpan);
        await Task.Delay(1500);
        Assert.False(pending.IsCompleted);

        hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(1u, Payload));
        Assert.Equal(Payload, await pending);
    }

    [Fact]
    public async Task RequestRPC_ZeroTimeout_WaitsIndefinitely()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session) { RpcTimeout = TimeSpan.Zero };

        Task<byte[]> pending = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered);
        await Task.Delay(150);
        Assert.False(pending.IsCompleted);

        hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(1u, Payload));
        Assert.Equal(Payload, await pending);
    }

    [Fact]
    public async Task RequestRPC_ErrorResponse_ThrowsRpcFaultException()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);

        Task<byte[]> pending = hub.RequestRPC(4, Payload, RpcDeliveryMode.ReliableOrdered);
        uint callId = First<ProcedureCallRequestMessage>(session).CallId;

        hub.OnReceiveRPCErrorMessage(new ProcedureCallErrorMessage(callId, RpcErrorCode.Overloaded, "busy"));

        RpcFaultException fault = await Assert.ThrowsAsync<RpcFaultException>(() => pending);
        Assert.Equal(RpcErrorCode.Overloaded, fault.ErrorCode);
        Assert.Equal(callId, fault.CallId);
        Assert.Equal("busy", fault.Message);
    }

    [Fact]
    public async Task UnexpectedResponseOrError_IsIgnoredWithoutFaultingOthers()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);

        Task<byte[]> pending = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered);

        // Late or duplicate responses for a CallId with no pending entry must not complete other calls with wrong values.
        hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(999u, new byte[] { 7 }));
        hub.OnReceiveRPCErrorMessage(new ProcedureCallErrorMessage(999u, RpcErrorCode.Unhandled, "late"));
        Assert.False(pending.IsCompleted);

        hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(1u, Payload));
        Assert.Equal(Payload, await pending);
    }

    [Fact]
    public async Task CancelPendingCalls_FailsWaitingRequest()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);

        Task<byte[]> pending = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered);
        hub.CancelPendingCalls(new InvalidOperationException("gone"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
    }

    [Fact]
    public async Task Incoming_UnknownMethod_SendsUnknownMethodError()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        // A registered handler is what marks the table as published (hand-built hubs register directly, not through
        // SetMethodTable) — without it the request is answered Overloaded and the lookup never runs.
        hub.Register(1, _ => Task.FromResult(Payload));

        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(5u, 4242, Payload));

        await WaitUntilAsync(() => session.Sent.Count > 0);
        var error = First<ProcedureCallErrorMessage>(session);
        Assert.Equal(5u, error.CallId);
        Assert.Equal(RpcErrorCode.UnknownMethod, error.ErrorCode);
    }

    [Fact]
    public async Task Incoming_Success_SendsResponse_WithRequestDeliveryMode()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        hub.Register(3, data => Task.FromResult(new byte[] { 9 }), RpcDeliveryMode.ReliableUnordered);

        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(1u, 3, Payload));

        await WaitUntilAsync(() => session.Sent.Count > 0);
        Assert.Equal(new byte[] { 9 }, First<ProcedureCallResponseMessage>(session).ReturnData);
        Assert.Equal(RudpDeliveryMethod.ReliableUnordered,
            Assert.IsType<RudpSendOptions>(session.SentOptions[0]).DeliveryMethod);
    }

    [Fact]
    public async Task Incoming_ImplementationThrows_SendsUnhandledError()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        hub.Register(3, _ => Task.FromException<byte[]>(new InvalidOperationException("boom")));

        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(1u, 3, Payload));

        await WaitUntilAsync(() => session.Sent.Count > 0);
        var error = First<ProcedureCallErrorMessage>(session);
        Assert.Equal(RpcErrorCode.Unhandled, error.ErrorCode);
        Assert.Contains("boom", error.Message);
    }

    /// <summary>
    /// A suspending implementation that faults after it resumes. The dispatch and its firewall are one async method, so
    /// this exercises the inner catch from a thread-pool continuation (the earlier faulted-task test throws inline) and
    /// proves the hub keeps serving afterwards — an escaped exception would surface as an unobserved task exception and
    /// leave the MaxConcurrentIncoming slot held.
    /// </summary>
    [Fact]
    public async Task Incoming_SuspendingImplementationThrows_SendsUnhandledError_AndHubKeepsServing()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        hub.Register(3, async _ =>
        {
            await Task.Yield();
            throw new InvalidOperationException("boom after resume");
        });

        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(1u, 3, Payload));

        await WaitUntilAsync(() => session.Sent.Count > 0);
        var error = First<ProcedureCallErrorMessage>(session);
        Assert.Equal(RpcErrorCode.Unhandled, error.ErrorCode);
        Assert.Contains("boom after resume", error.Message);

        // The slot came back: a healthy handler on the same hub still answers.
        session.Clear();
        hub.Register(4, _ => Task.FromResult(new byte[] { 9 }));
        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(2u, 4, Payload));
        await WaitUntilAsync(() => session.Sent.Count > 0);
        Assert.Equal(new byte[] { 9 }, First<ProcedureCallResponseMessage>(session).ReturnData);
    }

    [Fact]
    public async Task Incoming_OneWay_IsNotAnswered()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.Register(3, _ =>
        {
            called.TrySetResult();
            return Task.FromResult(Payload);
        });

        // One-way signals use CallId 0 (not in the receiver's pending table)
        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(0u, 3, Payload));

        await called.Task;
        Assert.Empty(session.Sent);
    }

    /// <summary>
    /// The generated constructor registers handlers in its body, while the base constructor has already opened the session
    /// (the receive loop starts there). A request arriving inside that window must be told to retry (Overloaded): the method
    /// exists a moment later, so UnknownMethod would make the caller give up on a call that would have succeeded.
    /// </summary>
    [Fact]
    public async Task Incoming_BeforeHandlersAreRegistered_AnswersOverloaded()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session); // the constructor window: session live, no handler table yet

        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(5u, 4242, Payload));

        await WaitUntilAsync(() => session.Sent.Count > 0);
        var error = First<ProcedureCallErrorMessage>(session);
        Assert.Equal(5u, error.CallId);
        Assert.Equal(RpcErrorCode.Overloaded, error.ErrorCode);
        Assert.Contains("registering", error.Message);
    }

    /// <summary>Publishing an empty table (a contract with no procedures) is still a publication — the answer is UnknownMethod again.</summary>
    [Fact]
    public async Task Incoming_AfterEmptyTableIsPublished_AnswersUnknownMethod()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        hub.PublishForTest(new Dictionary<int, Func<byte[], Task<byte[]>>>(), new Dictionary<int, RpcDeliveryMode>());

        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(5u, 4242, Payload));

        await WaitUntilAsync(() => session.Sent.Count > 0);
        Assert.Equal(RpcErrorCode.UnknownMethod, First<ProcedureCallErrorMessage>(session).ErrorCode);
    }

    [Fact]
    public async Task Incoming_UnknownMethod_OneWay_IsNotAnswered()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        hub.Register(1, _ => Task.FromResult(Payload)); // published table, so the request reaches the method lookup

        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(0u, 4242, Payload));
        await Task.Delay(100);

        Assert.Empty(session.Sent);
    }

    [Fact]
    public async Task MaxConcurrentIncoming_RejectsWhenFull()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session) { MaxConcurrentIncoming = 1 };

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.Register(1, _ =>
        {
            started.TrySetResult();
            return gate.Task;
        });

        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(1u, 1, Payload));
        await started.Task;

        // An over-limit request receives Overloaded without waiting for processing.
        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(2u, 1, Payload));
        await WaitUntilAsync(() => session.Sent.OfType<ProcedureCallErrorMessage>().Any());

        ProcedureCallErrorMessage error = Assert.Single(session.Sent.OfType<ProcedureCallErrorMessage>());
        Assert.Equal(2u, error.CallId);
        Assert.Equal(RpcErrorCode.Overloaded, error.ErrorCode);

        gate.SetResult(Payload);
    }

    [Fact]
    public void MaxConcurrentIncoming_RejectsNegative()
    {
        using var hub = new TestHub(new FakeSession());
        Assert.Throws<ArgumentOutOfRangeException>(() => hub.MaxConcurrentIncoming = -1);
    }

    [Fact]
    public void Resource_caps_default_to_finite_values()
    {
        // Approved hardening: all three caps used to default to 0 (unlimited). 0 stays the explicit opt-out, so these
        // numbers are the contract — an accidental return to unlimited has to fail here.
        var session = new FakeSession();
        using var hub = new TestHub(session);

        Assert.Equal(32, hub.MaxConcurrentIncoming);
        Assert.Equal(256, hub.MaxPendingCalls);
        Assert.Equal(1024, new RpcEndpointOptions().MaxConnections);
    }

    [Fact]
    public async Task MaxConcurrentIncoming_DefaultCapRejectsExcessRequests()
    {
        // The finite default keeps the established over-limit meaning: non-one-way gets Overloaded (no queuing).
        // The cap is set to 1 here on purpose: the DEFAULT value is pinned by Resource_caps_default_to_finite_values,
        // and driving 32 concurrent fire-and-forget dispatches just to occupy 32 slots made this test race with its
        // own harness (one run missed the rejection and waited out the deadline). One blocked handler plus one extra
        // request exercises exactly the same branch with no concurrency in the way.
        const int cap = 1;
        var session = new FakeSession();
        using var hub = new TestHub(session) { MaxConcurrentIncoming = cap };

        var release = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        int started = 0;
        hub.Register(1, _ =>
        {
            Interlocked.Increment(ref started);
            return release.Task;
        });

        for (uint callId = 1; callId <= cap; callId++)
        {
            hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(callId, 1, Payload));
        }

        await WaitUntilAsync(() => Volatile.Read(ref started) == cap);

        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(cap + 1u, 1, Payload));
        await WaitUntilAsync(() => session.Sent.OfType<ProcedureCallErrorMessage>().Any());

        ProcedureCallErrorMessage error = Assert.Single(session.Sent.OfType<ProcedureCallErrorMessage>());
        Assert.Equal(cap + 1u, error.CallId);
        Assert.Equal(RpcErrorCode.Overloaded, error.ErrorCode);

        release.SetResult(Payload);
        await WaitUntilAsync(() => session.Sent.OfType<ProcedureCallResponseMessage>().Count() == cap);
    }

    [Fact]
    public async Task MaxConcurrentIncoming_ZeroStillMeansUnlimited()
    {
        // The unlimited path is not dropped by the finite default: 0 disposes the gate, so nothing is ever refused.
        const int requests = 48; // above the finite default
        var session = new FakeSession();
        using var hub = new TestHub(session) { MaxConcurrentIncoming = 0 };

        var release = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        int started = 0;
        hub.Register(1, _ =>
        {
            Interlocked.Increment(ref started);
            return release.Task;
        });

        for (uint callId = 1; callId <= requests; callId++)
        {
            hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(callId, 1, Payload));
        }

        // Nothing may be refused, and every request must still complete. Both are asserted on the session, not on a
        // counter the fire-and-forget dispatches increment: under load those tasks can be scheduled late, and waiting
        // for them to start made this test fail on a busy machine without any product defect.
        Assert.Empty(session.Sent.OfType<ProcedureCallErrorMessage>());

        release.SetResult(Payload);
        await WaitUntilAsync(() => session.Sent.OfType<ProcedureCallResponseMessage>().Count() == requests, 30000);
        Assert.Empty(session.Sent.OfType<ProcedureCallErrorMessage>());
    }

    [Fact]
    public async Task DrainAsync_WaitsForInFlightHandlerAndDeliversItsResponse()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.Register(1, _ =>
        {
            started.TrySetResult();
            return release.Task;
        });

        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(1u, 1, Payload));
        await started.Task;

        Task<bool> drain = hub.DrainAsync(TimeSpan.FromSeconds(10));
        Assert.False(drain.IsCompleted); // the handler is still running

        release.SetResult(Payload);
        Assert.True(await drain);

        // The response was sent before the drain reported completion (the handler finishes, then the count reaches zero).
        ProcedureCallResponseMessage response = Assert.Single(session.Sent.OfType<ProcedureCallResponseMessage>());
        Assert.Equal(1u, response.CallId);
    }

    [Fact]
    public async Task DrainAsync_TimesOutWithFalseAndLeavesTheHandlerRunning()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.Register(1, _ =>
        {
            started.TrySetResult();
            return release.Task;
        });

        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(1u, 1, Payload));
        await started.Task;

        Assert.False(await hub.DrainAsync(TimeSpan.FromMilliseconds(50)));

        // The timeout does not cancel the handler: it finishes and its response still goes out, and a later drain sees it.
        release.SetResult(Payload);
        await WaitUntilAsync(() => session.Sent.OfType<ProcedureCallResponseMessage>().Any());
        Assert.Equal(1u, Assert.Single(session.Sent.OfType<ProcedureCallResponseMessage>()).CallId);
        Assert.True(await hub.DrainAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task DrainAsync_RejectsNewRequestsWhileInFlightWorkCompletes()
    {
        // Draining refuses new work: a non-one-way request gets an Overloaded error, a one-way request is dropped.
        var session = new FakeSession();
        using var hub = new TestHub(session);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        int invoked = 0;
        hub.Register(1, _ =>
        {
            started.TrySetResult();
            return release.Task;
        });
        hub.Register(2, _ =>
        {
            Volatile.Write(ref invoked, 1);
            return Task.FromResult(Payload);
        });

        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(1u, 1, Payload)); // admitted before the drain
        await started.Task;

        Task<bool> drain = hub.DrainAsync(TimeSpan.FromSeconds(10)); // the latch is set before the first await
        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(2u, 2, Payload)); // new roundtrip
        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(0u, 2, Payload)); // new one-way

        await WaitUntilAsync(() => session.Sent.OfType<ProcedureCallErrorMessage>().Any());
        ProcedureCallErrorMessage error = Assert.Single(session.Sent.OfType<ProcedureCallErrorMessage>());
        Assert.Equal(2u, error.CallId);
        Assert.Equal(RpcErrorCode.Overloaded, error.ErrorCode);
        Assert.Contains("draining", error.Message);
        Assert.Equal(0, Volatile.Read(ref invoked)); // neither rejected request ran its handler

        release.SetResult(Payload);
        Assert.True(await drain);
    }

    [Fact]
    public async Task DrainAsync_RejectsNegativeTimeout()
    {
        using var hub = new TestHub(new FakeSession());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => hub.DrainAsync(TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public async Task MaxConcurrentIncoming_ResetWhileReceiving_AnswersEveryRequest()
    {
        // Regression (reset/dispose race): the setter disposed the semaphore while a receive that had already
        // captured it was about to WaitAsync(0). The ObjectDisposedException was swallowed by the dispatch
        // firewall, so the caller got no response and waited for its own timeout (a one-way request vanished
        // silently). Every request must end with a response or an explicit error.
        const int requestCount = 300;
        var session = new FakeSession();
        using var hub = new TestHub(session) { MaxConcurrentIncoming = 1 };
        hub.Register(1, _ => Task.FromResult(Payload));

        // One answer (response or error) per request, collected off the send hook so the assertion does not depend
        // on the order the fake session records them in.
        var answered = new ConcurrentDictionary<uint, byte>();
        session.OnSend = message =>
        {
            switch (message)
            {
                case ProcedureCallResponseMessage response:
                    answered.TryAdd(response.CallId, 0);
                    break;
                case ProcedureCallErrorMessage error:
                    answered.TryAdd(error.CallId, 0);
                    break;
            }

            return true;
        };

        using var stop = new CancellationTokenSource();
        Task resetter = Task.Run(() =>
        {
            int next = 1;
            while (!stop.IsCancellationRequested)
            {
                hub.MaxConcurrentIncoming = next; // every set disposes the previous gate
                next = next == 1 ? 4 : 1;
            }
        });

        try
        {
            for (uint callId = 1; callId <= requestCount; callId++)
            {
                hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(callId, 1, Payload));
            }

            // 300 requests in, 300 answers out — a dropped request never completes this condition.
            await WaitUntilAsync(() => answered.Count == requestCount);
        }
        finally
        {
            stop.Cancel();
            await resetter;
        }
    }

    [Fact]
    public async Task MaxConcurrentIncoming_GateDisposedAfterCapture_StillAnswersTheRequest()
    {
        // Deterministic reproduction of the same window: the receive path has already captured the gate reference
        // when the setter disposes it (exactly "captured, then disposed"). Before the fix the disposal exception
        // escaped into the dispatch firewall, so the request was dropped without a response.
        var session = new FakeSession();
        using var hub = new TestHub(session) { MaxConcurrentIncoming = 1 };

        int invoked = 0;
        hub.Register(1, _ =>
        {
            Volatile.Write(ref invoked, 1);
            return Task.FromResult(Payload);
        });

        var gateField = typeof(HubBase).GetField("_incomingGate",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        ((SemaphoreSlim)gateField.GetValue(hub)!).Dispose(); // the captured reference is now disposed

        // One-way request — dropped silently before the fix (no response channel to notice the loss on).
        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(0u, 1, Payload));
        await WaitUntilAsync(() => Volatile.Read(ref invoked) != 0);

        // Reliable request — must still receive its response instead of hanging until the caller's timeout.
        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(1u, 1, Payload));
        await WaitUntilAsync(() => session.Sent.OfType<ProcedureCallResponseMessage>().Any());

        ProcedureCallResponseMessage response = Assert.Single(session.Sent.OfType<ProcedureCallResponseMessage>());
        Assert.Equal(1u, response.CallId);
    }

    [Fact]
    public async Task MaxPendingCalls_FailsFastWhenWaitTableIsFull()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session) { MaxPendingCalls = 2 };

        Task<byte[]> first = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered);
        Task<byte[]> second = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered);

        // Once the limit is reached, a new call fails immediately instead of queueing (fail-fast).
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered));

        // Once a slot frees up (a response arrives), a retry is accepted.
        hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(1u, Payload));
        Assert.Equal(Payload, await first);

        Task<byte[]> third = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered);
        hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(3u, Payload));
        Assert.Equal(Payload, await third);

        hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(2u, Payload));
        Assert.Equal(Payload, await second);
    }

    [Fact]
    public async Task MaxPendingCalls_CounterRewindsWhenSlotIsReleased()
    {
        // The cap is judged from an approximate Interlocked counter — a leaked increment rejects the next send
        // too early, a double decrement lets one call beyond the cap through. Both directions are pinned at the cap.
        var session = new FakeSession();
        using var hub = new TestHub(session) { MaxPendingCalls = 4 };

        Task<byte[]>[] firstFour = new Task<byte[]>[4];
        for (int i = 0; i < firstFour.Length; i++)
        {
            firstFour[i] = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered);
        }

        Assert.All(firstFour, call => Assert.False(call.IsCompleted));

        // At the cap — rejected before a CallId is allocated, so the next accepted call still gets CallId 5.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered));

        // One completion frees exactly one slot.
        hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(1u, Payload));
        Assert.Equal(Payload, await firstFour[0]);

        Task<byte[]> fifth = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered);
        Assert.False(fifth.IsCompleted);

        // Back at the cap with calls 2–5 pending — a double decrement on the completion above would have
        // dropped the counter to 2 and let this one through.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered));

        for (uint callId = 2; callId <= 5; callId++)
        {
            hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(callId, Payload));
        }

        Assert.Equal(Payload, await firstFour[1]);
        Assert.Equal(Payload, await firstFour[2]);
        Assert.Equal(Payload, await firstFour[3]);
        Assert.Equal(Payload, await fifth);

        // Every slot returned — the full cap is usable again (a leaked decrement shortfall would reject one of these).
        Task<byte[]>[] nextFour = new Task<byte[]>[4];
        for (int i = 0; i < nextFour.Length; i++)
        {
            nextFour[i] = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered));

        for (uint callId = 6; callId <= 9; callId++)
        {
            hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(callId, Payload));
        }

        foreach (Task<byte[]> call in nextFour)
        {
            Assert.Equal(Payload, await call);
        }
    }

    [Fact]
    public async Task MaxPendingCalls_CounterRewindsOnTimeout()
    {
        // The expiry scan removes the entry through its own TryRemove (not the caller's finally) — the counter must
        // come back with it, otherwise a cap of 1 keeps refusing every later call after the first timeout.
        var session = new FakeSession();
        using var hub = new TestHub(session) { MaxPendingCalls = 1, RpcTimeout = TimeSpan.FromMilliseconds(50) };

        await Assert.ThrowsAsync<TimeoutException>(() => hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered));

        Task<byte[]> next = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered, Timeout.InfiniteTimeSpan);
        hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(2u, Payload));
        Assert.Equal(Payload, await next);
    }

    [Fact]
    public async Task MaxPendingCalls_ZeroStillMeansUnlimited()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session) { MaxPendingCalls = 0 };

        // 0 is the opt-out from the finite default — it accepts calls regardless of the wait-table size.
        Task<byte[]>[] calls = Enumerable.Range(0, 8)
            .Select(_ => hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered))
            .ToArray();

        for (uint callId = 1; callId <= 8; callId++)
        {
            hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(callId, Payload));
        }

        foreach (Task<byte[]> call in calls)
        {
            Assert.Equal(Payload, await call);
        }
    }

    [Fact]
    public void Disconnect_reason_is_observable_and_defaults_null()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        Communication.Shared.Connection.DisconnectReason? observedInHandler = null;
        hub.Disconnected += () => observedInHandler = hub.LastDisconnectReason;

        Assert.Null(hub.LastDisconnectReason); // null before disconnection

        // The receive path (DRPCMessageHandler) invokes this from the session event — it records the reason and then raises the event.
        hub.NotifyDisconnected(new InvalidOperationException("flow"),
            Communication.Shared.Connection.DisconnectReason.FlowControl);

        // The disconnect reason is readable inside the Disconnected handler (sibling proposal P4 — identifies FlowControl backpressure).
        Assert.Equal(Communication.Shared.Connection.DisconnectReason.FlowControl, observedInHandler);
        Assert.Equal(Communication.Shared.Connection.DisconnectReason.FlowControl, hub.LastDisconnectReason);
    }

    [Fact]
    public void Hubs_registering_directly_do_not_share_one_table()
    {
        // Regression: the empty inbound table was a process-wide static, so two hubs that register through the
        // protected surfaces (the documented path for hand-built hubs) ended up writing into ONE dictionary — hub A's
        // handler then served hub B's requests. Every hub must start from its own empty pair.
        var sessionA = new FakeSession();
        var sessionB = new FakeSession();
        var hubA = new TestHub(sessionA);
        var hubB = new TestHub(sessionB);

        hubA.Register(1, static _ => Task.FromResult(Array.Empty<byte>()));

        Assert.Equal(1, hubA.RegisteredHandlerCount);
        Assert.Equal(0, hubB.RegisteredHandlerCount);

        hubA.Dispose();
        hubB.Dispose();
    }

    [Fact]
    public void NotifyDisconnected_through_IHubBase_records_the_reason()
    {
        // DRPCMessageHandler holds the hub as IHubBase, so HubBase must implement the interface's non-nullable
        // DisconnectReason overload. A nullable-only class member does not implement it: the call would fall through to
        // the interface's default implementation (which drops the cause), leaving LastDisconnectReason null in the real
        // disconnection path while a concrete-typed unit test still passes.
        var session = new FakeSession();
        using var hub = new TestHub(session);
        IHubBase hubContract = hub;

        hubContract.NotifyDisconnected(new InvalidOperationException("flow"),
            Communication.Shared.Connection.DisconnectReason.FlowControl);

        Assert.Equal(Communication.Shared.Connection.DisconnectReason.FlowControl, hub.LastDisconnectReason);
    }

    [Fact]
    public async Task Unhandled_error_sends_exception_detail_by_default()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        hub.Register(5, _ => throw new InvalidOperationException("boom-42"));

        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(1u, 5, Payload));
        await WaitUntilAsync(() => session.Sent.OfType<ProcedureCallErrorMessage>().Any());

        ProcedureCallErrorMessage error = Assert.Single(session.Sent.OfType<ProcedureCallErrorMessage>());
        Assert.Equal(RpcErrorCode.Unhandled, error.ErrorCode);
        Assert.Contains("boom-42", error.Message); // default behavior — details are sent (developer convenience)
    }

    [Fact]
    public async Task SendErrorDetails_false_suppresses_remote_detail()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session) { SendErrorDetails = false };
        hub.Register(5, _ => throw new InvalidOperationException("boom-42"));

        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(1u, 5, Payload));
        await WaitUntilAsync(() => session.Sent.OfType<ProcedureCallErrorMessage>().Any());

        ProcedureCallErrorMessage error = Assert.Single(session.Sent.OfType<ProcedureCallErrorMessage>());
        Assert.Equal(RpcErrorCode.Unhandled, error.ErrorCode);
        Assert.DoesNotContain("boom-42", error.Message); // internal details must not leak to the remote side
        Assert.NotEmpty(error.Message);
    }

    [Fact]
    public void MaxPendingCalls_RejectsNegative()
    {
        using var hub = new TestHub(new FakeSession());
        Assert.Throws<ArgumentOutOfRangeException>(() => hub.MaxPendingCalls = -1);
    }

    [Fact]
    public async Task Authorization_default_allows_requests()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        hub.Register(7, _ => Task.FromResult(Payload));

        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(1u, 7, Payload));
        await WaitUntilAsync(() => session.Sent.OfType<ProcedureCallResponseMessage>().Any());

        ProcedureCallResponseMessage response = Assert.Single(session.Sent.OfType<ProcedureCallResponseMessage>());
        Assert.Equal(1u, response.CallId);
    }

    [Fact]
    public async Task Authorization_denial_returns_permission_denied_and_skips_invocation()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session) { AuthorizeHandler = _ => Task.FromResult(false) };
        bool invoked = false;
        hub.Register(7, _ => { invoked = true; return Task.FromResult(Payload); });

        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(1u, 7, Payload));
        await WaitUntilAsync(() => session.Sent.OfType<ProcedureCallErrorMessage>().Any());

        ProcedureCallErrorMessage error = Assert.Single(session.Sent.OfType<ProcedureCallErrorMessage>());
        Assert.Equal(1u, error.CallId);
        Assert.Equal(RpcErrorCode.PermissionDenied, error.ErrorCode);
        Assert.False(invoked); // a denied call never executes the implementation
    }

    [Fact]
    public async Task Authorization_denial_drops_one_way_silently()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session) { AuthorizeHandler = _ => Task.FromResult(false) };
        bool invoked = false;
        hub.Register(7, _ => { invoked = true; return Task.FromResult(Payload); });

        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(0u, 7, Payload)); // one-way(CallId 0)
        await Task.Delay(100);

        Assert.Empty(session.Sent);
        Assert.False(invoked);
    }

    [Fact]
    public async Task Authorization_hook_receives_requested_method_id()
    {
        int? observed = null;
        var session = new FakeSession();
        using var hub = new TestHub(session)
        {
            AuthorizeHandler = id => { observed = id; return Task.FromResult(true); },
        };
        hub.Register(7, _ => Task.FromResult(Payload));

        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(1u, 7, Payload));
        await WaitUntilAsync(() => session.Sent.OfType<ProcedureCallResponseMessage>().Any());

        Assert.Equal(7, observed);
    }

    [Fact]
    public async Task RequestRPC_precanceled_token_never_sends()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered, cts.Token));

        Assert.Empty(session.Sent);
    }

    [Fact]
    public async Task RequestRPC_cancellation_frees_slot_and_ignores_late_response()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session) { MaxPendingCalls = 1 };
        using var cts = new CancellationTokenSource();

        Task<byte[]> pending = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered, cts.Token);
        Assert.False(pending.IsCompleted);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        // A late response for a canceled CallId must not complete anything.
        hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(1u, Payload));

        // Slot release check — a new call is accepted even with the limit of 1.
        Task<byte[]> next = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered);
        hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(2u, Payload));
        Assert.Equal(Payload, await next);
    }

    [Fact]
    public async Task Disconnect_CancelsPending_RaisesOnce_AndDisconnectsSession()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        int raised = 0;
        hub.Disconnected += () => raised++;

        Task<byte[]> pending = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered);
        hub.Disconnect();
        hub.Disconnect();

        await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
        Assert.Equal(1, raised);
        Assert.Equal(2, session.DisconnectCount);
    }

    [Fact]
    public async Task SessionDisconnectedEvent_CancelsPendingThroughHandler()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        var handler = new DRPCMessageHandler(session, hub);
        int raised = 0;
        hub.Disconnected += () => raised++;

        Task<byte[]> pending = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered);
        session.RaiseDisconnected();

        await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
        Assert.Equal(1, raised);
        GC.KeepAlive(handler);
    }

    [Fact]
    public async Task Handler_RoutesEachMessageTypeToHub()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        var handler = new DRPCMessageHandler(session, hub);
        hub.Register(3, data => Task.FromResult(data), RpcDeliveryMode.ReliableOrdered);

        handler.HandleMessage(new ProcedureCallRequestMessage(1u, 3, Payload));
        await WaitUntilAsync(() => session.Sent.Count > 0);
        Assert.IsType<ProcedureCallResponseMessage>(session.Sent[0]);

        // Unregistered types are only ignored (they must not kill the receive path).
        handler.HandleMessage("not an rpc message");
        Assert.Single(session.Sent);
        GC.KeepAlive(handler);
    }

    [Fact]
    public void RpcDeliveryMap_CoversEveryMode()
    {
        // This test catches any drift between the DRPC contract enum and the RUDP enum.
        Assert.Equal(RudpDeliveryMethod.ReliableOrdered, RpcDeliveryMode.ReliableOrdered.ToSendOptions().DeliveryMethod);
        Assert.Equal(RudpDeliveryMethod.ReliableUnordered, RpcDeliveryMode.ReliableUnordered.ToSendOptions().DeliveryMethod);
        Assert.Equal(RudpDeliveryMethod.Sequenced, RpcDeliveryMode.Sequenced.ToSendOptions().DeliveryMethod);
        Assert.Equal(RudpDeliveryMethod.ReliableSequenced, RpcDeliveryMode.ReliableSequenced.ToSendOptions().DeliveryMethod);
        Assert.Equal(RudpDeliveryMethod.Unreliable, RpcDeliveryMode.Unreliable.ToSendOptions().DeliveryMethod);
        Assert.Equal(Enum.GetValues<RpcDeliveryMode>().Length, Enum.GetValues<RudpDeliveryMethod>().Length);
    }

    static T First<T>(FakeSession session) => (T)session.Sent.OfType<T>().First();

    /// <summary>
    /// The deadline is a monotonic (Stopwatch) timestamp, not a wall-clock one: a clock step (NTP correction, VM resume)
    /// must not stretch or cut a pending call's timeout. DateTime.UtcNow.Ticks is ~6.3e17, a machine's Stopwatch count is
    /// its uptime in ticks — so a wall-clock deadline cannot hide behind the tolerance below.
    /// </summary>
    [Fact]
    public async Task Timeout_Deadline_IsMonotonic_NotWallClock()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session) { RpcTimeout = TimeSpan.FromSeconds(10) };

        Task<byte[]> pending = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered);

        long stored = PendingDeadlineTimestamp(hub);
        long budget = (long)(TimeSpan.FromSeconds(10).TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
        long expected = System.Diagnostics.Stopwatch.GetTimestamp() + budget;
        Assert.InRange(stored, expected - System.Diagnostics.Stopwatch.Frequency, expected + System.Diagnostics.Stopwatch.Frequency);

        hub.CancelPendingCalls(new InvalidOperationException("done"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
    }

    /// <summary>
    /// RPC-ARCH-007 boundary, pinned so the documentation cannot drift from the behavior: the MaxConcurrentIncoming slot is
    /// held for the whole handler, including every await inside it. Two peers that both fill their slots with handlers
    /// waiting on a call into the other hub therefore stall until RpcTimeout (documented in Known-Issues; the alternatives
    /// all change the documented cap semantics).
    /// </summary>
    [Fact]
    public async Task Incoming_SlotIsHeldAcrossTheHandlerAwait()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session) { MaxConcurrentIncoming = 1 };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.Register(1, async _ =>
        {
            started.TrySetResult();
            await release.Task;
            return Payload;
        });

        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(1u, 1, Payload));
        await started.Task;

        // The first handler is suspended mid-body and still holds the only slot.
        hub.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessage(2u, 1, Payload));
        await WaitUntilAsync(() => session.Sent.Count > 0);
        Assert.Equal(RpcErrorCode.Overloaded, First<ProcedureCallErrorMessage>(session).ErrorCode);

        release.TrySetResult();

        // Let the released handler finish and send its response before the using block disposes the hub: ending the test
        // with that send still in flight races the dispose (harmless today, a flaky failure the moment dispose gets stricter).
        await WaitUntilAsync(() => session.Sent.Count > 1);
    }

    /// <summary>
    /// Dispose is claimed atomically. The old check-then-set let several shutdown paths through the guard — the shape a
    /// server stop produces (listener dispose plus the app's using block) — and each pass disconnected the session again.
    /// The window is a few instructions wide, so the test runs many rounds of simultaneous callers: at 8 threads a
    /// non-atomic guard lets a second caller through in nearly every round.
    /// </summary>
    [Fact]
    public void Dispose_ConcurrentCalls_DisconnectOnce()
    {
        const int callers = 8;
        for (int round = 0; round < 200; round++)
        {
            var session = new FakeSession();
            var hub = new TestHub(session);
            using var start = new Barrier(callers);
            var threads = new Thread[callers];
            for (int i = 0; i < threads.Length; i++)
            {
                threads[i] = new Thread(() =>
                {
                    start.SignalAndWait();
                    hub.Dispose();
                });
            }

            foreach (Thread thread in threads)
            {
                thread.Start();
            }

            foreach (Thread thread in threads)
            {
                thread.Join();
            }

            Assert.Equal(1, session.DisconnectCount);
        }
    }

    /// <summary>Reads the single wait entry's deadline through the private table — the deadline is not on the public surface.</summary>
    static long PendingDeadlineTimestamp(HubBase hub)
    {
        var calls = (System.Collections.IEnumerable)typeof(HubBase)
            .GetField("_pendingCalls", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(hub)!;

        object? entry = null;
        foreach (object item in calls)
        {
            entry = item.GetType().GetProperty("Value")!.GetValue(item);
        }

        object pendingCall = entry ?? throw new InvalidOperationException("no pending call was registered");
        var deadline = pendingCall.GetType().GetProperty("DeadlineTimestamp")
            ?? throw new InvalidOperationException("PendingCall.DeadlineTimestamp is missing");
        return (long)deadline.GetValue(pendingCall)!;
    }

    // 15 s, matching the other suites: the condition is a fire-and-forget dispatch completing, so under a loaded
    // machine (solution-wide test runs execute three test assemblies at once) a 2 s deadline failed without any
    // product defect. The assertions themselves are unchanged — only the deadline moved.
    static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 15000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("The condition was not met within the expected time.");
    }
}
