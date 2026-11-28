using DRPC.Shared;
using DRPC.Shared.Interface;
using DRPC.Shared.Message;
using DRPC.Shared.Network;
using Xunit;

namespace DRPC.Shared.Tests;

/// <summary>
/// Cancellation and deadline-budget propagation (F02). Exercised over <see cref="FakeSession"/>, so the assertions are
/// about the hub runtime — which layout goes on the wire, what the handler observes, and how many answers come back.
/// </summary>
public class CallCancellationTests
{
    static readonly byte[] Payload = { 1, 2, 3 };

    [Fact]
    public async Task Peer_cancel_cancels_the_running_handler_and_answers_once_with_cancelled()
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
                        // Long enough that only the cancel can end it.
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
        hub.OnReceiveProcedureCallCancelMessage(new ProcedureCallCancelMessage(42));
        await dispatch;

        Assert.True(await cancelled.Task);
        ProcedureCallErrorMessage error = Assert.Single(session.Sent.OfType<ProcedureCallErrorMessage>());
        Assert.Equal(42u, error.CallId);
        Assert.Equal(RpcErrorCode.Cancelled, error.ErrorCode);
        Assert.Empty(session.Sent.OfType<ProcedureCallResponseMessage>());
    }

    [Fact]
    public async Task Expired_budget_never_runs_the_handler_and_answers_timeout_once()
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

        long past = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 1000;
        await hub.DispatchForTest(new HubBase.RequestEnvelope(9, 3, Payload, past, cancellable: true));

        Assert.Equal(0, runs);
        ProcedureCallErrorMessage error = Assert.Single(session.Sent.OfType<ProcedureCallErrorMessage>());
        Assert.Equal(RpcErrorCode.Timeout, error.ErrorCode);
    }

    [Fact]
    public async Task Call_context_carries_the_call_id_and_deadline()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        RpcCallContext observed = default;
        hub.PublishWithCallContextForTest(
            new Dictionary<int, Func<byte[], Task<byte[]>>>
            {
                [4] = _ =>
                {
                    observed = hub.CurrentCallContextForTest;
                    return Task.FromResult(Array.Empty<byte>());
                },
            },
            new Dictionary<int, RpcDeliveryMode> { [4] = RpcDeliveryMode.ReliableOrdered });

        long deadline = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 5000;
        await hub.DispatchForTest(new HubBase.RequestEnvelope(43, 4, Payload, deadline, cancellable: true));

        Assert.Equal(43, observed.CallId);
        Assert.NotNull(observed.Deadline);
        Assert.InRange(observed.Deadline!.Value.ToUnixTimeMilliseconds(), deadline - 1000, deadline + 1000);
        Assert.True(observed.CancellationToken.CanBeCanceled);
        Assert.False(observed.CancellationToken.IsCancellationRequested);
        Assert.Single(session.Sent.OfType<ProcedureCallResponseMessage>());
    }

    [Fact]
    public async Task Legacy_request_keeps_the_original_layout_and_has_no_context_cancellation()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        RpcCallContext observed = default;
        bool captured = false;
        hub.PublishWithCallContextForTest(
            new Dictionary<int, Func<byte[], Task<byte[]>>>
            {
                [5] = _ =>
                {
                    observed = hub.CurrentCallContextForTest;
                    captured = true;
                    return Task.FromResult(Array.Empty<byte>());
                },
            },
            new Dictionary<int, RpcDeliveryMode> { [5] = RpcDeliveryMode.ReliableOrdered });

        // No negotiation happened, so this hub keeps sending and receiving the original layout.
        await hub.DispatchForTest(new ProcedureCallRequestMessage(11, 5, Payload));

        Assert.True(captured);
        // The wire call id is still visible; only the cancellable parts stay empty without negotiation.
        Assert.Equal(11, observed.CallId);
        Assert.Null(observed.Deadline);
        Assert.False(observed.CancellationToken.CanBeCanceled);
        Assert.Single(session.Sent.OfType<ProcedureCallResponseMessage>());

        using var cts = new CancellationTokenSource();
        session.OnSend = message => message is ProcedureCallRequestMessage;
        Task<byte[]> call = hub.RequestRPC(5, Payload, RpcDeliveryMode.ReliableOrdered, TimeSpan.FromSeconds(30), cts.Token);
        await WaitUntilAsync(() => session.Sent.OfType<ProcedureCallRequestMessage>().Any());
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

        Assert.Empty(session.Sent.OfType<ProcedureCallRequestMessageV2>());
        Assert.Empty(session.Sent.OfType<ProcedureCallCancelMessage>());
    }

    [Fact]
    public async Task Negotiated_peer_receives_v2_and_exactly_one_cancel_message()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        hub.AttachEndpointOptions(new RpcEndpointOptions());
        hub.OnReceivePeerHelloMessage(new RpcPeerHelloMessage(RpcContract.Version,
            (uint)(RpcPeerFeatures.Cancellation | RpcPeerFeatures.DeadlineBudget), "0123456789abcdef"));
        Assert.Equal(RpcPeerFeatures.Cancellation | RpcPeerFeatures.DeadlineBudget, hub.PeerFeatures);

        using var cts = new CancellationTokenSource();
        Task<byte[]> call = hub.RequestRPC(5, Payload, RpcDeliveryMode.ReliableOrdered, TimeSpan.FromSeconds(30), cts.Token);
        await WaitUntilAsync(() => session.Sent.OfType<ProcedureCallRequestMessageV2>().Any());
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

        ProcedureCallRequestMessageV2 request = Assert.Single(session.Sent.OfType<ProcedureCallRequestMessageV2>());
        ProcedureCallCancelMessage cancel = Assert.Single(session.Sent.OfType<ProcedureCallCancelMessage>());
        Assert.Equal(request.CallId, cancel.CallId);
        Assert.InRange(request.DeadlineUnixMs,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            DateTimeOffset.UtcNow.AddSeconds(60).ToUnixTimeMilliseconds());
        Assert.Equal(0, hub.PendingCallCount);
    }

    [Fact]
    public async Task Wire_deadline_stays_zero_without_an_explicit_per_call_timeout()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        hub.AttachEndpointOptions(new RpcEndpointOptions());
        hub.OnReceivePeerHelloMessage(new RpcPeerHelloMessage(RpcContract.Version,
            (uint)RpcPeerFeatures.DeadlineBudget, "0123456789abcdef"));

        using var cts = new CancellationTokenSource();
        // The hub default (RpcTimeout) is a local limit only — it must not travel as a peer deadline.
        Task<byte[]> call = hub.RequestRPC(5, Payload, RpcDeliveryMode.ReliableOrdered, null, cts.Token);
        await WaitUntilAsync(() => session.Sent.OfType<ProcedureCallRequestMessageV2>().Any());
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

        Assert.Equal(0, Assert.Single(session.Sent.OfType<ProcedureCallRequestMessageV2>()).DeadlineUnixMs);
    }

    [Fact]
    public async Task Cancelled_inbound_call_releases_its_slot()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.PublishWithCallContextForTest(
            new Dictionary<int, Func<byte[], Task<byte[]>>>
            {
                [8] = async _ =>
                {
                    started.TrySetResult(true);
                    await Task.Delay(TimeSpan.FromSeconds(30), hub.CurrentCallContextForTest.CancellationToken);
                    return Array.Empty<byte>();
                },
            },
            new Dictionary<int, RpcDeliveryMode> { [8] = RpcDeliveryMode.ReliableOrdered });

        Task dispatch = hub.DispatchForTest(new HubBase.RequestEnvelope(77, 8, Payload,
            DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds(), cancellable: true));
        await started.Task;
        Assert.Equal(1, hub.InFlightRequestCount);

        hub.OnReceiveProcedureCallCancelMessage(new ProcedureCallCancelMessage(77));
        await dispatch;

        Assert.Equal(0, hub.InFlightRequestCount);
        Assert.True(await hub.DrainAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task V2_request_arriving_through_the_interface_entry_point_is_dispatched()
    {
        // The transport calls IHubBase, so a hub member that only *looks* like the interface (a differently named
        // method) silently leaves the interface default in place and the request is dropped with no error at all.
        var session = new FakeSession();
        using var hub = new TestHub(session);
        hub.Register(4, _ => Task.FromResult(new byte[] { 9 }));

        IHubBase entryPoint = hub;
        entryPoint.OnReceiveRPCRequestMessage(new ProcedureCallRequestMessageV2(7, 4, Array.Empty<byte>(), 0));

        await WaitUntilAsync(() => session.Sent.Count == 1);
        var response = session.Expect<ProcedureCallResponseMessage>(0);
        Assert.Equal(7u, response.CallId);
        Assert.Equal(new byte[] { 9 }, response.ReturnData);
    }

    static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 500; i++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.True(condition(), "condition was not observed within 5s");
    }
}
