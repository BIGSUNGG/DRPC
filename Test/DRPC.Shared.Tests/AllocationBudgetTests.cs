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

    // Suspending receive path (implementation awaits Task.Yield, so the dispatch suspends and the response is sent from
    // the continuation). Measured basis in this harness on 2026-11-11: 686-708 B per call over six runs (three before and
    // three after the wrapper/dispatch merge), so the budget sits ~27% above the worst run. It is larger than the 319 B
    // BenchmarkDotNet reports for the same path because the continuation lands on the measured thread here, charging the
    // response message, its send options and the fake session's recording to this counter too. That part is constant,
    // which is what makes the budget usable as a ceiling.
    // What this catches: a doubled dispatch, an extra payload copy or a per-request options allocation (300 B and up).
    // What it does NOT catch: the wrapper/dispatch merge that motivated this path. That merge removes one state machine
    // and its continuation record — 119 B in BenchmarkDotNet, ~64 B of boxes by static size — which is BELOW this
    // harness's resolution: measured 686-699 B before and 695-708 B after, the ranges overlap and even invert. That axis
    // is pinned by the committed benchmark instead; Document/03-Reference/Performance.md carries both figures.
    const long SuspendingDispatchBudgetBytes = 900;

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
    /// Receive path where the implementation genuinely suspends: the dispatch boxes its state machine and the response
    /// is sent from a thread-pool continuation. The measured thread therefore has to wait for that continuation, which
    /// is what the spin does — it allocates nothing, so the budget still measures hub allocation only.
    /// </summary>
    [Fact]
    public void IncomingDispatchOfSuspendingImplementation_StaysWithinAllocationBudget()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        hub.Register(1, async _ =>
        {
            await Task.Yield();
            return ResponsePayload;
        });

        int answered = 0;
        session.OnSend = message =>
        {
            if (message is ProcedureCallResponseMessage)
            {
                Volatile.Write(ref answered, 1);
            }

            return true;
        };

        var request = new ProcedureCallRequestMessage(7u, 1, Payload);

        long perCall = MeasurePerCall("incoming dispatch with a suspending implementation", SuspendingDispatchBudgetBytes, () =>
        {
            Volatile.Write(ref answered, 0);
            hub.OnReceiveRPCRequestMessage(request);

            long started = Environment.TickCount64;
            SpinWait spin = default;
            while (Volatile.Read(ref answered) == 0)
            {
                spin.SpinOnce();
                Assert.True(Environment.TickCount64 - started < 10_000,
                    "The suspended dispatch never answered — the receive path is stuck, not merely allocating.");
            }
        });

        Assert.Equal(7u, FirstResponseCallId(session));
        Assert.True(perCall <= SuspendingDispatchBudgetBytes,
            $"Suspending dispatch allocated {perCall} B/call, over the {SuspendingDispatchBudgetBytes} B budget — a per-request box or continuation regression on the receive path.");
    }

    static uint FirstResponseCallId(FakeSession session)
    {
        foreach (object message in session.Sent)
        {
            if (message is ProcedureCallResponseMessage response)
            {
                return response.CallId;
            }
        }

        return 0;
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
