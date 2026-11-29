using System.Diagnostics.Metrics;
using DRPC.Shared.Message;
using DRPC.Shared.Network;
using Xunit;

// The legacy RpcEndpointOptions.PeerFeatures is [Obsolete] on purpose: these tests pin it at None to prove source
// compatibility (ARCH-011), so they have to read it.
#pragma warning disable CS0618

namespace DRPC.Shared.Tests;

/// <summary>
/// F04 — peer contract/feature negotiation. A hello that never arrives (an older peer) must leave the wire path exactly as
/// it was, and a mismatch must be visible without becoming fatal.
/// <para>
/// In the metrics collection: the mismatch assertions read a process-wide <c>Meter("DRPC")</c> listener, so any test that
/// also drives a mismatch must not run at the same time (xUnit runs classes in parallel within an assembly).
/// </para>
/// </summary>
[Collection(MetricsCollection.Name)]
public class PeerContractNegotiationTests
{
    const string ContractA = "IServerProcedures:0=aaaabbbb;IClientProcedures:0=ccccdddd";

    /// <summary>Legacy-peer guard: a hub that publishes no contract sends no hello, so it interoperates like any pre-negotiation build.</summary>
    [Fact]
    public async Task Hub_without_a_published_contract_never_negotiates_and_still_serves_calls()
    {
        var serverSession = new FakeSession();
        var clientSession = new FakeSession();
        using var server = new TestHub(serverSession);
        using var client = new TestHub(clientSession);
        server.Register(1, _ => Task.FromResult(new byte[] { 9 }));

        Assert.DoesNotContain(clientSession.Sent, message => message is RpcPeerHelloMessage or RpcPeerHelloAckMessage);
        Assert.Equal(RpcPeerFeatures.None, client.PeerFeatures);
        Assert.Equal(RpcPeerFeatures.None, server.PeerFeatures);

        Task<byte[]> call = client.RequestRPC(1, Array.Empty<byte>(), RpcDeliveryMode.ReliableOrdered);
        var request = (ProcedureCallRequestMessage)clientSession.Sent[0];
        await server.DispatchForTest(request);

        var response = (ProcedureCallResponseMessage)serverSession.Sent[0];
        client.OnReceiveRPCResponseMessage(response);

        Assert.Equal(new byte[] { 9 }, await call);
    }

    /// <summary>Both ends support everything: the intersection is all of it and it is visible per hub. ARCH-011: it is never visible on the options object.</summary>
    [Fact]
    public void Hello_round_trip_enables_every_feature_both_ends_advertise()
    {
        // Only the initiating side opts in: receiving and acking is unconditional, which is what lets a peer left at the
        // 3.7.0-compatible default still finish a negotiation someone else started.
        var options = new RpcEndpointOptions { EnableFeatureNegotiation = true };
        var clientSession = new FakeSession();
        var serverSession = new FakeSession();
        using var client = new TestHub(clientSession);
        using var server = new TestHub(serverSession);
        client.AttachEndpointOptions(options);

        client.PublishContractForTest(ContractA);
        server.PublishContractForTest(ContractA);

        var hello = Assert.Single(clientSession.Sent.OfType<RpcPeerHelloMessage>());
        server.OnReceivePeerHelloMessage(hello);
        var ack = Assert.Single(serverSession.Sent.OfType<RpcPeerHelloAckMessage>());
        client.OnReceivePeerHelloAckMessage(ack);

        // F06 added PeerIdentity to the advertised set: the intersection of two current builds is all of LocalFeatures.
        const RpcPeerFeatures expected = RpcPeerFeatures.Cancellation | RpcPeerFeatures.DeadlineBudget | RpcPeerFeatures.PeerIdentity;
        Assert.Equal(expected, client.PeerFeatures);
        Assert.Equal(expected, server.PeerFeatures);
        Assert.Equal(RpcPeerFeatures.None, options.PeerFeatures);   // ARCH-011: hub state, not the shared options
        Assert.Equal(RpcContract.Version, hello.ContractVersion);
        Assert.Equal(RpcContract.LocalFeatures, (RpcPeerFeatures)hello.FeatureFlags);
    }

    /// <summary>
    /// Mixed-deployment guard (F04 default): an endpoint that did not opt in publishes its contract and still puts no
    /// hello on the wire — a 3.7.0 peer would drop the connection on message id 3.
    /// </summary>
    [Fact]
    public void Default_options_never_send_a_hello_even_after_the_contract_is_published()
    {
        var options = new RpcEndpointOptions();
        var session = new FakeSession();
        using var hub = new TestHub(session);
        hub.AttachEndpointOptions(options);

        hub.PublishContractForTest(ContractA);

        Assert.DoesNotContain(session.Sent, static message => message is RpcPeerHelloMessage or RpcPeerHelloAckMessage);
        Assert.Equal(RpcPeerFeatures.None, hub.PeerFeatures);
        Assert.Equal(RpcPeerFeatures.None, options.PeerFeatures);
    }

    /// <summary>
    /// ARCH-011: the server hands one options instance to every accepted peer. A negotiation result written there would be
    /// "the peer that negotiated last", so each hub must keep its own answer and leave the shared object alone.
    /// </summary>
    [Fact]
    public void Two_peers_sharing_one_options_instance_each_keep_their_own_negotiated_features()
    {
        var options = new RpcEndpointOptions();
        var firstSession = new FakeSession();
        var secondSession = new FakeSession();
        using var first = new TestHub(firstSession);
        using var second = new TestHub(secondSession);
        first.AttachEndpointOptions(options);
        second.AttachEndpointOptions(options);
        first.PublishContractForTest(ContractA);
        second.PublishContractForTest(ContractA);

        first.OnReceivePeerHelloMessage(
            new RpcPeerHelloMessage(RpcContract.Version, (uint)RpcContract.LocalFeatures, RpcContract.ComputeHash(ContractA)));
        second.OnReceivePeerHelloMessage(
            new RpcPeerHelloMessage(RpcContract.Version, (uint)RpcPeerFeatures.Cancellation, RpcContract.ComputeHash(ContractA)));

        Assert.Equal(RpcContract.LocalFeatures, first.PeerFeatures);
        Assert.Equal(RpcPeerFeatures.Cancellation, second.PeerFeatures);
        Assert.Equal(RpcPeerFeatures.None, options.PeerFeatures);
    }

    /// <summary>Receiving is always safe: a hello is answered and its features are enabled even though this end never initiates.</summary>
    [Fact]
    public void Default_options_still_answer_a_received_hello_and_activate_its_features()
    {
        var options = new RpcEndpointOptions();
        var serverSession = new FakeSession();
        using var server = new TestHub(serverSession);
        server.AttachEndpointOptions(options);
        server.PublishContractForTest(ContractA);

        server.OnReceivePeerHelloMessage(
            new RpcPeerHelloMessage(RpcContract.Version, (uint)RpcContract.LocalFeatures, RpcContract.ComputeHash(ContractA)));

        Assert.Single(serverSession.Sent.OfType<RpcPeerHelloAckMessage>());
        Assert.Equal(RpcContract.LocalFeatures, server.PeerFeatures);
        Assert.Equal(RpcPeerFeatures.None, options.PeerFeatures);   // ARCH-011: never written back
    }

    /// <summary>
    /// The real connect/listen order: the generated constructor publishes the contract before the endpoint options are
    /// attached. The withheld hello must still go out once the opt-in arrives — otherwise enabling the option would do
    /// nothing at all.
    /// </summary>
    [Fact]
    public void Opting_in_after_the_contract_was_published_sends_the_held_back_hello()
    {
        var session = new FakeSession();
        using var hub = new TestHub(session);

        hub.PublishContractForTest(ContractA);
        Assert.DoesNotContain(session.Sent, static message => message is RpcPeerHelloMessage);

        hub.AttachEndpointOptions(new RpcEndpointOptions { EnableFeatureNegotiation = true });

        Assert.Single(session.Sent.OfType<RpcPeerHelloMessage>());
    }

    /// <summary>A feature one end does not advertise is silently off — never an error.</summary>
    [Fact]
    public void Only_the_intersection_of_advertised_features_is_enabled()
    {
        var options = new RpcEndpointOptions();
        var serverSession = new FakeSession();
        using var server = new TestHub(serverSession);
        server.AttachEndpointOptions(options);
        server.PublishContractForTest(ContractA);

        server.OnReceivePeerHelloMessage(
            new RpcPeerHelloMessage(RpcContract.Version, (uint)RpcPeerFeatures.Cancellation, RpcContract.ComputeHash(ContractA)));

        Assert.Equal(RpcPeerFeatures.Cancellation, server.PeerFeatures);
        Assert.Equal(RpcPeerFeatures.None, options.PeerFeatures);   // ARCH-011: never written back
        Assert.Equal(RpcContract.LocalFeatures, (RpcPeerFeatures)Assert.Single(serverSession.Sent.OfType<RpcPeerHelloAckMessage>()).FeatureFlags);
    }

    /// <summary>A hash disagreement counts and logs, but calls keep flowing (the default policy).</summary>
    [Fact]
    public async Task Contract_hash_mismatch_is_counted_and_calls_still_pass()
    {
        var options = new RpcEndpointOptions();
        var serverSession = new FakeSession();
        var clientSession = new FakeSession();
        using var server = new TestHub(serverSession);
        using var client = new TestHub(clientSession);
        server.AttachEndpointOptions(options);
        server.Register(1, _ => Task.FromResult(new byte[] { 7 }));

        using var listener = new ContractMismatchListener();
        server.PublishContractForTest(ContractA);

        server.OnReceivePeerHelloMessage(
            new RpcPeerHelloMessage(RpcContract.Version, (uint)RpcPeerFeatures.Cancellation, RpcContract.ComputeHash("different")));

        Assert.Equal(1, listener.Count);

        // The mismatch did not disconnect or poison the hub: a full round trip still completes.
        Task<byte[]> call = client.RequestRPC(1, Array.Empty<byte>(), RpcDeliveryMode.ReliableOrdered);
        await server.DispatchForTest((ProcedureCallRequestMessage)clientSession.Sent[0]);
        client.OnReceiveRPCResponseMessage((ProcedureCallResponseMessage)serverSession.Sent[^1]);
        Assert.Equal(new byte[] { 7 }, await call);
        Assert.Equal(0, serverSession.DisconnectCount);
    }

    /// <summary>A version disagreement is a mismatch too — the hash alone does not decide.</summary>
    [Fact]
    public void Contract_version_mismatch_is_counted()
    {
        var serverSession = new FakeSession();
        using var server = new TestHub(serverSession);
        server.PublishContractForTest(ContractA);

        using var listener = new ContractMismatchListener();
        server.OnReceivePeerHelloMessage(
            new RpcPeerHelloMessage(RpcContract.Version + 1, (uint)RpcContract.LocalFeatures, RpcContract.ComputeHash(ContractA)));

        Assert.Equal(1, listener.Count);
    }

    /// <summary>Opt-in strictness: the mismatching peer is disconnected instead of tolerated.</summary>
    [Fact]
    public void RejectContractMismatch_disconnects_the_peer()
    {
        var options = new RpcEndpointOptions { RejectContractMismatch = true };
        var serverSession = new FakeSession();
        using var server = new TestHub(serverSession);
        server.AttachEndpointOptions(options);
        server.PublishContractForTest(ContractA);

        server.OnReceivePeerHelloMessage(
            new RpcPeerHelloMessage(RpcContract.Version, (uint)RpcContract.LocalFeatures, RpcContract.ComputeHash("different")));

        Assert.Equal(1, serverSession.DisconnectCount);
        // The ack must not follow the disconnect: it would be a send onto a dead session and would report success.
        Assert.Empty(serverSession.Sent.OfType<RpcPeerHelloAckMessage>());
    }

    /// <summary>A matching contract must not count and must not disconnect, even under the strict policy.</summary>
    [Fact]
    public void Matching_contract_is_clean_even_when_rejection_is_enabled()
    {
        var options = new RpcEndpointOptions { RejectContractMismatch = true };
        var serverSession = new FakeSession();
        using var server = new TestHub(serverSession);
        server.AttachEndpointOptions(options);
        server.PublishContractForTest(ContractA);

        using var listener = new ContractMismatchListener();
        server.OnReceivePeerHelloMessage(
            new RpcPeerHelloMessage(RpcContract.Version, (uint)RpcContract.LocalFeatures, RpcContract.ComputeHash(ContractA)));

        Assert.Equal(0, listener.Count);
        Assert.Equal(0, serverSession.DisconnectCount);
    }

    /// <summary>
    /// The receive pump starts in the base constructor, so a peer hello can be dispatched before the hub publishes its
    /// contract. That first evaluation must not settle the comparison with the hash half skipped — the publish completes
    /// it (the method promises either event can be the one that finishes the comparison).
    /// </summary>
    [Fact]
    public void Hello_before_the_contract_is_published_is_compared_once_the_contract_is_published()
    {
        var serverSession = new FakeSession();
        using var server = new TestHub(serverSession);
        using var listener = new ContractMismatchListener();

        server.OnReceivePeerHelloMessage(
            new RpcPeerHelloMessage(RpcContract.Version, (uint)RpcPeerFeatures.Cancellation, RpcContract.ComputeHash("different")));

        // No local hash yet, so nothing can be decided or counted.
        Assert.Equal(0, listener.Count);

        server.PublishContractForTest(ContractA);

        Assert.Equal(1, listener.Count);
    }

    /// <summary>
    /// A rejection that only becomes decidable when the contract is published must not be followed by the hello that
    /// publish would otherwise send — same rule as the ack in <c>Negotiate</c>: never send onto a session we just killed.
    /// </summary>
    [Fact]
    public void A_rejection_completed_by_the_publish_sends_no_hello()
    {
        var options = new RpcEndpointOptions { EnableFeatureNegotiation = true, RejectContractMismatch = true };
        var serverSession = new FakeSession();
        using var server = new TestHub(serverSession);
        server.AttachEndpointOptions(options);

        server.OnReceivePeerHelloMessage(
            new RpcPeerHelloMessage(RpcContract.Version, (uint)RpcContract.LocalFeatures, RpcContract.ComputeHash("different")));
        Assert.Equal(0, serverSession.DisconnectCount);

        server.PublishContractForTest(ContractA);

        Assert.Equal(1, serverSession.DisconnectCount);
        Assert.Empty(serverSession.Sent.OfType<RpcPeerHelloMessage>());
    }

    /// <summary>The wire hash is the specified 16 hex characters, stable, and sensitive to the descriptor.</summary>
    [Fact]
    public void Contract_hash_is_16_lowercase_hex_characters_and_descriptor_sensitive()
    {
        string hash = RpcContract.ComputeHash(ContractA);

        Assert.Equal(16, hash.Length);
        Assert.All(hash, static c => Assert.True(char.IsAsciiHexDigitLower(c)));
        Assert.Equal(hash, RpcContract.ComputeHash(ContractA));
        Assert.NotEqual(hash, RpcContract.ComputeHash(ContractA + ";IServerProcedures:1=eeeeffff"));
        Assert.Equal(RpcContract.UnhashedContract, RpcContract.ComputeHash(""));
    }

    /// <summary>Both hellos are announced once, no matter how often the contract is published or the peer answers.</summary>
    [Fact]
    public void Hello_and_ack_are_sent_exactly_once()
    {
        var clientSession = new FakeSession();
        var serverSession = new FakeSession();
        using var client = new TestHub(clientSession);
        using var server = new TestHub(serverSession);
        client.AttachEndpointOptions(new RpcEndpointOptions { EnableFeatureNegotiation = true });

        client.PublishContractForTest(ContractA);
        client.PublishContractForTest(ContractA);
        var hello = Assert.Single(clientSession.Sent.OfType<RpcPeerHelloMessage>());

        server.PublishContractForTest(ContractA);
        server.OnReceivePeerHelloMessage(hello);
        server.OnReceivePeerHelloMessage(hello);

        Assert.Single(serverSession.Sent.OfType<RpcPeerHelloAckMessage>());
    }

    /// <summary>Collects the contract-mismatch counter without depending on any exporter.</summary>
    sealed class ContractMismatchListener : IDisposable
    {
        readonly MeterListener _listener;
        int _count;

        public ContractMismatchListener()
        {
            _listener = new MeterListener
            {
                InstrumentPublished = static (instrument, listener) =>
                {
                    if (instrument.Meter.Name == "DRPC" && instrument.Name == "rpc.peer.contract_mismatch")
                    {
                        listener.EnableMeasurementEvents(instrument);
                    }
                },
            };
            _listener.SetMeasurementEventCallback<long>(OnMeasurement);
            _listener.Start();
        }

        public int Count => Volatile.Read(ref _count);

        void OnMeasurement(Instrument instrument, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
        {
            if (instrument.Name == "rpc.peer.contract_mismatch")
            {
                Interlocked.Add(ref _count, (int)value);
            }
        }

        public void Dispose() => _listener.Dispose();
    }
}

#pragma warning restore CS0618
