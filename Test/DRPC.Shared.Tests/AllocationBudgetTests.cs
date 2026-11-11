using DRPC.Shared.Message;
using Xunit;
using Xunit.Abstractions;

namespace DRPC.Shared.Tests;

/// <summary>
/// Allocation-budget gate for the hub hot paths — the outgoing send/wait path every generated stub call goes through, and
/// the incoming dispatch path every received request goes through. An added payload copy, a per-call options object, a
/// second wait-table entry or a per-request registration-table copy would pass every functional test yet regress throughput
/// and GC. Bytes per call (not time) keeps the gate deterministic in CI — wall-clock benchmarks are not run there.
/// </summary>
public class AllocationBudgetTests
{
    // Budgets are the measured per-call figures (2026-11-11, net10.0, loopback fake session) plus 50% headroom, so a
    // regression that doubles a path fails while a runtime-side constant change does not. Measured: one-way 32 B,
    // roundtrip 352 B, roundtrip with a live token 416 B — each test also prints what it measured, so the number can be
    // re-derived instead of trusted. Bytes per call (not time) keeps the gate deterministic: CI does not run benchmarks.
    const long OneWayBudgetBytes = 48;

    const long RoundtripBudgetBytes = 528;

    // The token path measured 416 B in the 2026-11-11 baseline (Document/03-Reference/Performance.md, commit 394f63c).
    const long CancellableRoundtripBudgetBytes = 624;

    // Both were measured on 2026-11-11 (net10.0, loopback fake session) and then given the same 50% headroom as the
    // send paths: the receive path measured 104 B (one response message plus the implementation's Task<byte[]>), and
    // the pending-cap roundtrip measured 352 B — identical to the plain roundtrip, because the cap check is an
    // Interlocked read and a comparison. Each test prints its own measurement, so the budgets can be re-derived.
    const long IncomingDispatchBudgetBytes = 160;

    const long PendingCappedRoundtripBudgetBytes = 528;

    // Suspending receive path, isolated: the implementation awaits Task.Yield so the dispatch really suspends, and the
    // request is one-way (CallId 0) so no response is built or sent. What is left in the window is the suspension itself —
    // the boxed dispatch state machine, the yield continuation and its bookkeeping.
    //
    // Measured basis (2026-11-11, retained logs artifacts/production-audit/suspending-dispatch-{before,after}.log, six
    // runs each, every run's loaded DLL symbol-checked): 667-720 B/call with the firewall and dispatch in one async
    // method, 811-829 B with the pre-merge two-method shape. That ~110 B is what this gate keeps out — one state machine
    // box (64 B by static size) plus the continuation record its await registered on the core's task. The budget sits
    // between the two shapes: 60 B above the worst merged run (720 B), 31 B below the cheapest two-method run (811 B).
    // BenchmarkDotNet reports the same delta on a two-way request as 438 -> 319 B; Document/03-Reference/Performance.md
    // carries both figures.
    //
    // Re-measuring this needs a FULL build of the test project: `dotnet build Source/DRPC.Shared` refreshes that project's
    // bin only, so a following `--no-build` run measures the previous tree from the test output directory's own copy of
    // the DLL. That mistake produced a false "ranges overlap" reading mid-investigation.
    //
    // What this catches: un-merging the firewall back into its own async method (the shape measured at 811 B and up), and
    // a per-request box or continuation regression of similar size.
    const long SuspendingDispatchBudgetBytes = 780;

    const int WarmupCalls = 100;
    const int MeasuredCalls = 100;

    static readonly byte[] Payload = { 1, 2, 3 };
    static readonly byte[] ResponsePayload = { 4, 5, 6 };

    readonly ITestOutputHelper _output;

    public AllocationBudgetTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task OneWaySend_StaysWithinAllocationBudget()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);

        Task send = null!;
        long perCall = MeasurePerCall("one-way SendRPC (CallId 0)", OneWayBudgetBytes, () =>
        {
            // The recording lists are reset per iteration: their capacity growth is an array allocation on this
            // thread that would otherwise be charged to the call.
            session.Clear();
            send = hub.SendRPC(7, Payload, RpcDeliveryMode.ReliableOrdered);
        });

        Assert.True(send.IsCompletedSuccessfully, "SendRPC must complete synchronously — otherwise the measured thread does not own the call.");
        await send;
        Assert.Equal(0u, Assert.IsType<ProcedureCallRequestMessage>(Assert.Single(session.Sent)).CallId); // the loop did real work
        Assert.True(perCall <= OneWayBudgetBytes,
            $"One-way SendRPC allocated {perCall} B/call, over the {OneWayBudgetBytes} B budget — a per-call allocation regression on the one-way path.");
    }

    [Fact]
    public async Task Roundtrip_StaysWithinAllocationBudget()
    {
        var session = new FakeSession();
        // Unlimited timeout: the 1 Hz scan timer would otherwise be created on the measured thread (and re-created
        // whenever it parks), charging a one-off allocation to whichever call happens to follow the parking tick.
        // The deadline branch itself allocates nothing.
        using var hub = new TestHub(session) { RpcTimeout = TimeSpan.Zero };
        session.OnSend = message =>
        {
            // The response is delivered inside the send call, so RequestRPC never suspends: send and wait both finish
            // synchronously on this thread (TaskCreationOptions.RunContinuationsAsynchronously only matters for
            // continuations registered before completion). This keeps the whole call on one thread — an await that
            // resumed on another thread would make the per-thread counter meaningless.
            if (message is ProcedureCallRequestMessage { CallId: not 0 } request)
            {
                hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(request.CallId, ResponsePayload));
            }

            return true;
        };

        Task<byte[]> answer = null!;
        long perCall = MeasurePerCall("roundtrip RequestRPC + response", RoundtripBudgetBytes, () =>
        {
            session.Clear(); // request message + send options recorded per iteration (see the one-way test)
            answer = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered);
        });

        Assert.True(answer.IsCompletedSuccessfully, "The loopback response must complete the wait synchronously — otherwise the call spans threads and the measurement is invalid.");
        Assert.Equal(ResponsePayload, await answer);
        Assert.True(perCall <= RoundtripBudgetBytes,
            $"Roundtrip RequestRPC allocated {perCall} B/call, over the {RoundtripBudgetBytes} B budget — a per-call allocation regression on the send/wait path.");
    }

    [Fact]
    public async Task RoundtripWithCancellationToken_StaysWithinAllocationBudget()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session) { RpcTimeout = TimeSpan.Zero }; // see the roundtrip test
        // Reused source: the first registration's bookkeeping is absorbed by the warm-up, so the measurement sees the
        // steady-state per-call cost of registering and disposing one callback. It is never cancelled — cancelling
        // would complete the wait outside the measured iteration.
        using var cancellation = new CancellationTokenSource();
        session.OnSend = message =>
        {
            if (message is ProcedureCallRequestMessage { CallId: not 0 } request)
            {
                hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(request.CallId, ResponsePayload));
            }

            return true;
        };

        Task<byte[]> answer = null!;
        long perCall = MeasurePerCall("roundtrip with cancel token", CancellableRoundtripBudgetBytes, () =>
        {
            session.Clear();
            answer = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered, cancellation.Token);
        });

        Assert.True(answer.IsCompletedSuccessfully, "The loopback response must complete the wait synchronously — otherwise the call spans threads and the measurement is invalid.");
        Assert.Equal(ResponsePayload, await answer);
        Assert.True(perCall <= CancellableRoundtripBudgetBytes,
            $"Roundtrip with a cancellation token allocated {perCall} B/call, over the {CancellableRoundtripBudgetBytes} B budget — a per-call registration/dispose regression.");
    }

    /// <summary>
    /// Receive path: inbound request → registered implementation → response send. Every await on this route completes
    /// synchronously (authorization, implementation and the fake session all return completed tasks), so the whole
    /// dispatch runs on the calling thread — the condition <see cref="MeasurePerCall"/> needs.
    /// </summary>
    [Fact]
    public void IncomingDispatch_StaysWithinAllocationBudget()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        hub.Register(1, _ => Task.FromResult(ResponsePayload));

        // Reused inbound message: in production the transport deserializes it, so building one per iteration would be
        // harness cost charged to the runtime.
        var request = new ProcedureCallRequestMessage(7u, 1, Payload);

        // Synchronous-completion proof: the response is already recorded when the dispatch call returns (it is appended
        // inside SendAsync, before any continuation could run elsewhere).
        hub.OnReceiveRPCRequestMessage(request);
        Assert.Equal(7u, Assert.IsType<ProcedureCallResponseMessage>(Assert.Single(session.Sent)).CallId);

        long perCall = MeasurePerCall("incoming dispatch (request→impl→response)", IncomingDispatchBudgetBytes, () =>
        {
            session.Clear(); // the recorded response and its options entry (capacity is kept by the warm-up)
            hub.OnReceiveRPCRequestMessage(request);
        });

        // The last iteration really dispatched and answered (a swallowed dispatch failure would leave Sent empty).
        Assert.Equal(7u, Assert.IsType<ProcedureCallResponseMessage>(Assert.Single(session.Sent)).CallId);
        Assert.True(perCall <= IncomingDispatchBudgetBytes,
            $"Incoming dispatch allocated {perCall} B/call, over the {IncomingDispatchBudgetBytes} B budget — a per-request allocation regression on the receive path.");
    }

    /// <summary>
    /// The pending-cap branch of <c>RequestRPC</c> (<c>MaxPendingCalls = 256</c>, the production recommendation) with every
    /// call completing synchronously — the measured calls take the under-cap path, which reads the Interlocked counter
    /// instead of scanning the wait table.
    /// </summary>
    [Fact]
    public async Task RoundtripAtPendingCap_StaysWithinAllocationBudget()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session) { RpcTimeout = TimeSpan.Zero }; // see the roundtrip test

        // Proof that the cap branch is live on this hub (nothing is measured here): with the cap armed at 1, an in-flight
        // call makes the next one fail fast before it sends. The in-flight call is answered right after, so the wait
        // table and the counter are clean when the measurement starts.
        hub.MaxPendingCalls = 1;
        session.OnSend = _ => true; // response withheld — the call stays pending
        Task<byte[]> inFlight = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered);
        Assert.False(inFlight.IsCompleted, "The withheld response must leave the call pending — otherwise the cap has nothing to count.");
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered));
        var heldRequest = Assert.IsType<ProcedureCallRequestMessage>(Assert.Single(session.Sent)); // the rejected call never sent
        hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(heldRequest.CallId, ResponsePayload));
        Assert.Equal(ResponsePayload, await inFlight);

        // The measured configuration: the recommended cap armed, every call left under it and completing in-loopback.
        hub.MaxPendingCalls = 256;
        session.OnSend = message =>
        {
            if (message is ProcedureCallRequestMessage { CallId: not 0 } request)
            {
                hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(request.CallId, ResponsePayload));
            }

            return true;
        };

        Task<byte[]> answer = null!;
        long perCall = MeasurePerCall("roundtrip at pending cap 256", PendingCappedRoundtripBudgetBytes, () =>
        {
            session.Clear();
            answer = hub.RequestRPC(1, Payload, RpcDeliveryMode.ReliableOrdered);
        });

        Assert.True(answer.IsCompletedSuccessfully, "The loopback response must complete the wait synchronously — otherwise the call spans threads and the measurement is invalid.");
        Assert.Equal(ResponsePayload, await answer);
        Assert.True(perCall <= PendingCappedRoundtripBudgetBytes,
            $"Roundtrip at the pending cap allocated {perCall} B/call, over the {PendingCappedRoundtripBudgetBytes} B budget — the cap check must stay allocation-free.");
    }

    /// <summary>
    /// The suspending receive path, isolated from the response. The implementation awaits <see cref="Task.Yield"/>, so the
    /// dispatch suspends; the request is <em>one-way</em> (<c>CallId 0</c>), so no response message is built or sent and
    /// nothing off this thread can land in the measurement.
    /// <para>
    /// The budget comment above carries the numbers and the measurement protocol. In short: one async method measures
    /// 667-720 B, the pre-merge two-method shape 811-829 B, and the 780 B budget sits between them, so re-extracting the
    /// firewall into its own method fails this test. The size of the state machine itself is additionally pinned by the
    /// benchmark and by static size in Document/03-Reference/Performance.md.
    /// </para>
    /// </summary>
    [Fact]
    public void IncomingDispatchOfSuspendingImplementation_StaysWithinAllocationBudget()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        int resumed = 0;
        hub.Register(1, async _ =>
        {
            await Task.Yield();
            Volatile.Write(ref resumed, 1);
            return ResponsePayload;
        });

        var request = new ProcedureCallRequestMessage(0u, 1, Payload);

        long perCall = MeasurePerCall("incoming one-way dispatch with a suspending implementation", SuspendingDispatchBudgetBytes, () =>
        {
            Volatile.Write(ref resumed, 0);
            hub.OnReceiveRPCRequestMessage(request);

            long started = Environment.TickCount64;
            SpinWait spin = default;
            while (Volatile.Read(ref resumed) == 0)
            {
                spin.SpinOnce();
                Assert.True(Environment.TickCount64 - started < 10_000,
                    "The suspended dispatch never resumed — the receive path is stuck, not merely allocating.");
            }
        });

        // The dispatch really suspended and really stopped: the implementation resumed, and one-way sent nothing.
        Assert.Equal(1, Volatile.Read(ref resumed));
        Assert.Empty(session.Sent);
        Assert.True(perCall <= SuspendingDispatchBudgetBytes,
            $"Suspending dispatch allocated {perCall} B/call, over the {SuspendingDispatchBudgetBytes} B budget — a per-request box or continuation regression on the receive path.");
    }

    /// <summary>
    /// Runs <paramref name="call"/> <see cref="WarmupCalls"/> times (JIT, first-use caches, recording-list growth) and
    /// then divides the bytes allocated on this thread by <see cref="MeasuredCalls"/>. The measured loop must be
    /// synchronous — a continuation on another thread would allocate on a counter this method cannot see.
    /// </summary>
    long MeasurePerCall(string path, long budget, Action call)
    {
        for (int i = 0; i < WarmupCalls; i++)
        {
            call();
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < MeasuredCalls; i++)
        {
            call();
        }

        long after = GC.GetAllocatedBytesForCurrentThread();
        long perCall = (after - before) / MeasuredCalls;

        _output.WriteLine($"{path}: {perCall} B/call (budget {budget} B)");
        return perCall;
    }
}
