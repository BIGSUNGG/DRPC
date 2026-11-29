using DRPC.Shared.Message;
using DRPC.Shared.Network;
using Xunit;

namespace DRPC.Shared.Tests;

/// <summary>
/// F08 — session resume. A drop on a hub started with <see cref="RpcEndpointOptions.SessionResume"/> is not the end: the
/// pending calls wait for the new session, idempotent ones are replayed with their remaining budget, everything else fails
/// with <c>SessionLost</c>. Without the option every assertion in the other direction stays as it was (last test).
/// </summary>
public class SessionResumeTests
{
    /// <summary>An idempotent call survives the gap: the same call id is replayed on the new session and completes there.</summary>
    [Fact]
    public async Task Idempotent_call_is_resent_on_the_reestablished_session()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        int disconnected = 0;
        hub.Disconnected += () => Interlocked.Increment(ref disconnected);

        hub.AttachEndpointOptions(new RpcEndpointOptions
        {
            SessionResume = new RpcSessionResumeOptions
            {
                Mode = RpcSessionResumeMode.ResendIdempotent,
                IsIdempotent = (_, methodId) => methodId == 1,
            },
        });
        AttachForTest(hub);

        Task<byte[]> call = hub.RequestRPC(1, new byte[] { 4 }, RpcDeliveryMode.ReliableOrdered);
        uint callId = ((ProcedureCallRequestMessage)session.Sent[0]).CallId;

        // The transport reports the drop; with resume on, this is not the terminal path.
        DropSession(hub);
        await WaitAsync(() => !call.IsCompleted);
        Assert.Equal(0, Volatile.Read(ref disconnected));

        var next = new FakeSession();
        hub.ReattachSession(next);

        await WaitAsync(() => next.Sent.OfType<ProcedureCallRequestMessage>().Any());
        var resent = next.Sent.OfType<ProcedureCallRequestMessage>().Single();
        Assert.Equal(callId, resent.CallId);
        Assert.Equal(1, resent.MethodId);

        hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(callId, new byte[] { 8 }));

        Assert.Equal(new byte[] { 8 }, await call);
        Assert.Equal(0, Volatile.Read(ref disconnected));
    }

    /// <summary>Default policy: a non-idempotent call is never replayed — it ends with a SessionLost fault.</summary>
    [Fact]
    public async Task Non_idempotent_call_fails_with_session_lost()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        int disconnected = 0;
        hub.Disconnected += () => Interlocked.Increment(ref disconnected);

        hub.AttachEndpointOptions(new RpcEndpointOptions { SessionResume = new RpcSessionResumeOptions() });
        AttachForTest(hub);

        Task<byte[]> call = hub.RequestRPC(1, new byte[] { 4 }, RpcDeliveryMode.ReliableOrdered);
        DropSession(hub);

        var next = new FakeSession();
        hub.ReattachSession(next);

        var fault = await Assert.ThrowsAsync<RpcFaultException>(() => call);
        Assert.Equal(RpcErrorCode.SessionLost, fault.ErrorCode);
        Assert.DoesNotContain(next.Sent, message => message is ProcedureCallRequestMessage or ProcedureCallRequestMessageV2);
        Assert.Equal(0, Volatile.Read(ref disconnected));
    }

    /// <summary>The budget belongs to the call, not the session: time spent disconnected still expires it.</summary>
    [Fact]
    public async Task A_call_whose_deadline_passed_while_disconnected_times_out_instead_of_being_resent()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        hub.AttachEndpointOptions(new RpcEndpointOptions
        {
            SessionResume = new RpcSessionResumeOptions
            {
                Mode = RpcSessionResumeMode.ResendIdempotent,
                IsIdempotent = (_, _) => true,
            },
        });
        AttachForTest(hub);

        Task<byte[]> call = hub.RequestRPC(1, new byte[] { 4 }, RpcDeliveryMode.ReliableOrdered,
            TimeSpan.FromMilliseconds(50));

        DropSession(hub);
        await Task.Delay(150);

        var next = new FakeSession();
        hub.ReattachSession(next);

        await Assert.ThrowsAsync<TimeoutException>(() => call);
        Assert.DoesNotContain(next.Sent, message => message is ProcedureCallRequestMessage or ProcedureCallRequestMessageV2);
    }

    /// <summary>When the reconnect policy gives up, the hub ends exactly like an ordinary disconnect — once.</summary>
    [Fact]
    public async Task Giving_up_fails_pending_calls_and_raises_disconnected_once()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        int disconnected = 0;
        hub.Disconnected += () => Interlocked.Increment(ref disconnected);

        hub.AttachEndpointOptions(new RpcEndpointOptions { SessionResume = new RpcSessionResumeOptions() });
        AttachForTest(hub);

        Task<byte[]> call = hub.RequestRPC(1, new byte[] { 4 }, RpcDeliveryMode.ReliableOrdered);
        DropSession(hub);

        hub.AbandonSessionResume("the reconnect policy ran out of attempts");
        hub.AbandonSessionResume("called twice — the hub is already over");

        var fault = await Assert.ThrowsAsync<RpcFaultException>(() => call);
        Assert.Equal(RpcErrorCode.SessionLost, fault.ErrorCode);
        Assert.Equal(1, Volatile.Read(ref disconnected));

        // A hub that gave up no longer resumes anything.
        Assert.False(hub.IsSessionResumeEnabled);
        Assert.Throws<InvalidOperationException>(() => hub.ReattachSession(new FakeSession()));
    }

    /// <summary>Opt-in guard: without the option a drop keeps failing the pending call with the old exception, immediately.</summary>
    [Fact]
    public async Task Without_resume_a_drop_still_fails_pending_calls_immediately()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        int disconnected = 0;
        hub.Disconnected += () => Interlocked.Increment(ref disconnected);

        Task<byte[]> call = hub.RequestRPC(1, new byte[] { 4 }, RpcDeliveryMode.ReliableOrdered);
        DropSession(hub);

        await Assert.ThrowsAsync<InvalidOperationException>(() => call);
        Assert.Equal(1, Volatile.Read(ref disconnected));
        Assert.False(hub.IsSessionResumeEnabled);
    }

    /// <summary>The new session proves itself again: contract and identity are per connection, so nothing is inherited.</summary>
    [Fact]
    public void Reattaching_clears_the_previous_negotiation_and_starts_a_new_one()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        hub.AttachEndpointOptions(new RpcEndpointOptions
        {
            EnableFeatureNegotiation = true,
            PeerIdentity = new RpcPeerIdentityOptions { PeerId = "client-1" },
            SessionResume = new RpcSessionResumeOptions(),
        });

        hub.PublishContractForTest("IServerProcedures:0=aaaabbbb");
        hub.OnReceivePeerHelloAckMessage(new RpcPeerHelloAckMessage(
            RpcContract.Version, (uint)RpcContract.LocalFeatures, "IServerProcedures:0=aaaabbbb"));
        Assert.Equal(RpcContract.LocalFeatures, hub.PeerFeatures);
        Assert.True(hub.IsPeerIdentityVerified || hub.PeerFeatures.HasFlag(RpcPeerFeatures.PeerIdentity));

        var next = new FakeSession();
        hub.ReattachSession(next);

        Assert.Equal(RpcPeerFeatures.None, hub.PeerFeatures);
        Assert.False(hub.IsPeerIdentityVerified);
        Assert.Null(hub.PeerId);
        Assert.Contains(next.Sent, message => message is RpcPeerHelloMessage);
    }

    /// <summary>Without the option the hub is not resumable at all, which is what keeps 3.8.3 behavior bit-identical.</summary>
    [Fact]
    public void Attaching_resume_is_what_makes_a_hub_resumable()
    {
        using var plain = new TestHub(new FakeSession());
        Assert.False(plain.IsSessionResumeEnabled);
        Assert.Throws<InvalidOperationException>(() => plain.ReattachSession(new FakeSession()));

        using var resumable = new TestHub(new FakeSession());
        resumable.AttachEndpointOptions(new RpcEndpointOptions { SessionResume = new RpcSessionResumeOptions() });
        Assert.True(resumable.IsSessionResumeEnabled);
    }

    /// <summary>
    /// B1: identity and resume together. The replay waits for the new session's handshake, so the identity frame reaches
    /// the peer before the resent request. Resending from <see cref="HubBase.ReattachSession"/> put the request first and a
    /// listener that requires peer identity refused it with <c>PermissionDenied</c> — the last assertion of this test is
    /// that listener, fed exactly the frames the client produced.
    /// </summary>
    [Fact]
    public async Task A_resent_call_follows_the_renegotiated_identity_instead_of_racing_it()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        hub.AttachEndpointOptions(new RpcEndpointOptions
        {
            EnableFeatureNegotiation = true,
            PeerIdentity = new RpcPeerIdentityOptions { PeerId = "client-1" },
            SessionResume = new RpcSessionResumeOptions
            {
                Mode = RpcSessionResumeMode.ResendIdempotent,
                IsIdempotent = (_, methodId) => methodId == 1,
            },
        });
        hub.PublishContractForTest(ContractDescriptor);
        hub.OnReceivePeerHelloAckMessage(new RpcPeerHelloAckMessage(
            RpcContract.Version, (uint)RpcContract.LocalFeatures, ContractDescriptor));

        Task<byte[]> call = hub.RequestRPC(1, new byte[] { 4 }, RpcDeliveryMode.ReliableOrdered);

        DropSession(hub);
        await WaitAsync(() => !call.IsCompleted);

        // Nothing but the hello goes out on the new session: identity is not negotiated yet, so no request may precede it.
        var next = new FakeSession();
        hub.ReattachSession(next);
        Assert.Equal(new[] { "hello" }, NegotiationFrames(next.Sent));
        Assert.False(call.IsCompleted);

        hub.OnReceivePeerHelloAckMessage(new RpcPeerHelloAckMessage(
            RpcContract.Version, (uint)RpcContract.LocalFeatures, ContractDescriptor));

        // The resend is behind the handshake, not in front of it.
        Assert.Equal(new[] { "hello", "identity", "request" }, NegotiationFrames(next.Sent));

        var resent = next.Sent.OfType<ProcedureCallRequestMessageV2>().Single();

        // The listener sees the same order and accepts the call: identity verified, response back, no refusal.
        var listenerSession = new FakeSession();
        using var listener = new TestHub(listenerSession);
        listener.AttachEndpointOptions(new RpcEndpointOptions
        {
            EnableFeatureNegotiation = true,
            PeerIdentity = new RpcPeerIdentityOptions { RequirePeerIdentity = true },
        });
        listener.PublishContractForTest(ContractDescriptor);
        listener.Register(1, _ => Task.FromResult(new byte[] { 8 }));

        listener.OnReceivePeerHelloMessage(next.Sent.OfType<RpcPeerHelloMessage>().Single());
        listener.OnReceivePeerIdentityMessage(next.Sent.OfType<RpcPeerIdentityMessage>().Single());
        listener.OnReceiveRPCRequestMessage(resent);

        await WaitAsync(() => listenerSession.Sent.Any(message => message is ProcedureCallResponseMessage or ProcedureCallErrorMessage));
        Assert.DoesNotContain(listenerSession.Sent, message => message is ProcedureCallErrorMessage);

        hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage((uint)resent.CallId, new byte[] { 8 }));
        Assert.Equal(new byte[] { 8 }, await call);
    }

    /// <summary>
    /// B2: the resend keeps the wire deadline the first attempt carried. The descriptor records whether the request was
    /// sent with one, because the new session's own verdict may differ — here it comes back without the budget feature
    /// (a reconnect onto a node that does not advertise it), and the call's budget still travels with the call
    /// (ADR-0007 decision 10). Reading the feature bit again at resend time stamped <c>DeadlineUnixMs = 0</c>.
    /// </summary>
    [Fact]
    public async Task A_resent_call_keeps_its_remaining_wire_deadline()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);
        hub.AttachEndpointOptions(new RpcEndpointOptions
        {
            EnableFeatureNegotiation = true,
            SessionResume = new RpcSessionResumeOptions
            {
                Mode = RpcSessionResumeMode.ResendIdempotent,
                IsIdempotent = (_, _) => true,
            },
        });
        hub.PublishContractForTest(ContractDescriptor);
        hub.OnReceivePeerHelloAckMessage(new RpcPeerHelloAckMessage(
            RpcContract.Version, (uint)RpcContract.LocalFeatures, ContractDescriptor));

        Task<byte[]> call = hub.RequestRPC(1, new byte[] { 4 }, RpcDeliveryMode.ReliableOrdered, TimeSpan.FromSeconds(30));
        var original = session.Sent.OfType<ProcedureCallRequestMessageV2>().Single();
        Assert.True(original.DeadlineUnixMs > 0);

        DropSession(hub);
        var next = new FakeSession();
        hub.ReattachSession(next);

        // The new session negotiates its own features — without the budget one this time.
        hub.OnReceivePeerHelloAckMessage(new RpcPeerHelloAckMessage(
            RpcContract.Version, (uint)RpcPeerFeatures.Cancellation, ContractDescriptor));
        Assert.Equal(RpcPeerFeatures.Cancellation, hub.PeerFeatures);

        var resent = next.Sent.OfType<ProcedureCallRequestMessageV2>().Single();
        Assert.Equal(original.CallId, resent.CallId);
        Assert.True(resent.DeadlineUnixMs > 0, "the resend dropped the wire deadline the first attempt carried");
        // The same budget, less the time already spent — never extended, never reset.
        Assert.InRange(resent.DeadlineUnixMs, original.DeadlineUnixMs - 5000, original.DeadlineUnixMs);

        hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage((uint)resent.CallId, new byte[] { 8 }));
        Assert.Equal(new byte[] { 8 }, await call);
    }

    const string ContractDescriptor = "IServerProcedures:0=aaaabbbb";

    /// <summary>The negotiation frames a hub has sent, in wire order — the ordering B1 is about, nothing else.</summary>
    static IEnumerable<string> NegotiationFrames(IReadOnlyList<object> sent)
    {
        foreach (object message in sent)
        {
            switch (message)
            {
                case RpcPeerHelloMessage:
                    yield return "hello";
                    break;
                case RpcPeerIdentityMessage:
                    yield return "identity";
                    break;
                case ProcedureCallRequestMessage:
                case ProcedureCallRequestMessageV2:
                    yield return "request";
                    break;
            }
        }
    }

    static void AttachForTest(TestHub hub) => hub.Register(1, _ => Task.FromResult(new byte[] { 1 }));

    /// <summary>
    /// Reports the transport drop the way the session wiring does. <see cref="FakeSession"/> has no message handler bound,
    /// so raising its own event would leave the hub untouched and the test would prove nothing.
    /// </summary>
    static void DropSession(TestHub hub)
        => hub.NotifyDisconnected(new InvalidOperationException("The transport dropped the connection."));

    static async Task WaitAsync(Func<bool> condition)
    {
        for (int i = 0; i < 200; i++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail("The condition did not hold within 2 seconds.");
    }
}
