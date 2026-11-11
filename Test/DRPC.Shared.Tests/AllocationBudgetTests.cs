using DRPC.Shared.Message;
using Xunit;
using Xunit.Abstractions;

namespace DRPC.Shared.Tests;

/// <summary>
/// Allocation-budget gate for the outgoing hub hot paths: an added payload copy, a per-call options object, or a second
/// wait-table entry would pass every functional test yet regress throughput and GC on the send path every generated stub
/// call goes through. Bytes per call (not time) keeps the gate deterministic in CI — wall-clock benchmarks are not run there.
/// </summary>
public class AllocationBudgetTests
{
    // Budgets are the measured per-call figures (2026-11-10, net10.0, loopback fake session) plus 50% headroom, so a
    // regression that doubles a path fails while a runtime-side constant change does not. Measured: one-way 32 B,
    // roundtrip 424 B, roundtrip with a live token 488 B — each test also prints what it measured, so the number can be
    // re-derived instead of trusted. Bytes per call (not time) keeps the gate deterministic: CI does not run benchmarks.
    const long OneWayBudgetBytes = 48;

    const long RoundtripBudgetBytes = 640;

    // A live token adds the per-call registration to the roundtrip: the capturing closure plus the CTS callback node
    // and its bookkeeping (measured at 64 B over the plain roundtrip on 2026-11-10).
    const long CancellableRoundtripBudgetBytes = 736;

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
