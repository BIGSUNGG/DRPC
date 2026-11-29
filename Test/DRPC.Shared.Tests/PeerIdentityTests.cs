using DRPC.Shared.Message;
using DRPC.Shared.Network;
using Xunit;

namespace DRPC.Shared.Tests;

/// <summary>
/// F06 — peer identity. The identity is an application-level claim (peer id / role) checked against the listener's
/// allowlist; transport authentication stays in the communication layer. Every assertion here also covers the opt-in rule:
/// with no <see cref="RpcPeerIdentityOptions"/> and no negotiation, nothing about identity reaches the wire.
/// </summary>
public class PeerIdentityTests
{
    const string ContractA = "IServerProcedures:0=aaaabbbb";

    /// <summary>A peer that presents an identity is recorded and verified on the listener, and gets an accept back.</summary>
    [Fact]
    public async Task Presented_identity_is_verified_and_acknowledged()
    {
        var clientSession = new FakeSession();
        var serverSession = new FakeSession();
        using var client = new TestHub(clientSession);
        using var server = new TestHub(serverSession);

        client.AttachEndpointOptions(new RpcEndpointOptions
        {
            EnableFeatureNegotiation = true,
            PeerIdentity = new RpcPeerIdentityOptions { PeerId = "game-client-7", PeerRole = "player" },
        });

        RpcPeerIdentityMessage identity = await NegotiateAsync(client, clientSession, server, serverSession, expectIdentity: true);

        Assert.Equal("game-client-7", identity.PeerId);
        Assert.Equal("player", identity.PeerRole);
        Assert.Equal("game-client-7", server.PeerId);
        Assert.Equal("player", server.PeerRole);
        Assert.True(server.IsPeerIdentityVerified);
        Assert.Null(server.PeerIdentityRejectionReason);

        var ack = serverSession.Sent.OfType<RpcPeerIdentityAckMessage>().First();
        Assert.True(ack.Accepted);
        Assert.False(client.IsPeerIdentityVerified);
        Assert.Equal(0, serverSession.DisconnectCount);
    }

    /// <summary>An allowlisted identity passes; the listener records it as verified.</summary>
    [Fact]
    public async Task Allowlisted_identity_is_accepted()
    {
        var clientSession = new FakeSession();
        var serverSession = new FakeSession();
        using var client = new TestHub(clientSession);
        using var server = new TestHub(serverSession);

        AttachIdentityPair(client, server,
            new RpcPeerIdentityOptions { PeerId = "trusted", PeerRole = "operator" },
            new RpcPeerIdentityOptions { AllowedPeerIds = new[] { "trusted" } });

        await NegotiateAsync(client, clientSession, server, serverSession, expectIdentity: true);

        Assert.True(server.IsPeerIdentityVerified);
        Assert.Equal("trusted", server.PeerId);
        Assert.Null(server.PeerIdentityRejectionReason);
    }

    /// <summary>A forged/unknown identity is refused with a reason, flushed to the peer, and the session is closed.</summary>
    [Fact]
    public async Task Identity_outside_the_allowlist_is_refused_and_the_session_closed()
    {
        var clientSession = new FakeSession();
        var serverSession = new FakeSession();
        using var client = new TestHub(clientSession);
        using var server = new TestHub(serverSession);

        AttachIdentityPair(client, server,
            new RpcPeerIdentityOptions { PeerId = "intruder", PeerRole = "player" },
            new RpcPeerIdentityOptions { AllowedPeerIds = new[] { "trusted" } });

        await NegotiateAsync(client, clientSession, server, serverSession, expectIdentity: true);

        await WaitAsync(() => serverSession.DisconnectCount == 1);
        Assert.False(server.IsPeerIdentityVerified);
        Assert.Null(server.PeerId);
        Assert.Equal("peer id 'intruder' is not in the accepted list", server.PeerIdentityRejectionReason);

        var refusal = serverSession.Sent.OfType<RpcPeerIdentityAckMessage>().First();
        Assert.False(refusal.Accepted);
        Assert.Equal("peer id 'intruder' is not in the accepted list", refusal.Reason);

        // The peer learns why rather than seeing a silent close.
        client.OnReceivePeerIdentityAckMessage(refusal);
        Assert.Equal(refusal.Reason, client.PeerIdentityRejectionReason);
        Assert.Equal(1, clientSession.DisconnectCount);
    }

    /// <summary>A listener that requires an identity refuses a peer that cannot negotiate one, at the hello.</summary>
    [Fact]
    public async Task Required_identity_refuses_a_peer_that_does_not_advertise_the_feature()
    {
        var serverSession = new FakeSession();
        using var server = new TestHub(serverSession);

        server.AttachEndpointOptions(new RpcEndpointOptions
        {
            EnableFeatureNegotiation = true,
            PeerIdentity = new RpcPeerIdentityOptions { RequirePeerIdentity = true },
        });

        // A 3.9 peer without identity support: it never advertises the bit.
        server.OnReceivePeerHelloMessage(new RpcPeerHelloMessage(RpcContract.Version, (uint)RpcPeerFeatures.Cancellation, ContractA));

        await WaitAsync(() => serverSession.DisconnectCount == 1);
        Assert.False(server.IsPeerIdentityVerified);
        Assert.Contains("peer-identity", server.PeerIdentityRejectionReason, StringComparison.Ordinal);
        Assert.False(serverSession.Sent.OfType<RpcPeerIdentityAckMessage>().First().Accepted);
    }

    /// <summary>A peer that negotiates identity but presents none is refused every call, not just some.</summary>
    [Fact]
    public async Task Calls_are_refused_while_the_required_identity_is_missing()
    {
        var clientSession = new FakeSession();
        var serverSession = new FakeSession();
        using var client = new TestHub(clientSession);
        using var server = new TestHub(serverSession);

        server.AttachEndpointOptions(new RpcEndpointOptions
        {
            EnableFeatureNegotiation = true,
            PeerIdentity = new RpcPeerIdentityOptions { RequirePeerIdentity = true },
        });
        server.Register(1, _ => Task.FromResult(new byte[] { 1 }));

        // The peer advertises the feature (so the hello is fine) but never sends an identity.
        client.AttachEndpointOptions(new RpcEndpointOptions { EnableFeatureNegotiation = true });

        await NegotiateAsync(client, clientSession, server, serverSession, expectIdentity: false);
        Assert.False(server.IsPeerIdentityVerified);
        Assert.Equal(0, serverSession.DisconnectCount);

        await server.DispatchForTest(new ProcedureCallRequestMessage(5, 1, Array.Empty<byte>()));

        var error = serverSession.Sent.OfType<ProcedureCallErrorMessage>().First();
        Assert.Equal(RpcErrorCode.PermissionDenied, error.ErrorCode);
        Assert.Contains("identity", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>An identity frame that was never negotiated is refused: a pre-3.9 peer cannot be told to check one.</summary>
    [Fact]
    public async Task Identity_outside_the_negotiated_feature_set_is_refused()
    {
        var serverSession = new FakeSession();
        using var server = new TestHub(serverSession);

        server.OnReceivePeerIdentityMessage(new RpcPeerIdentityMessage("forged", "admin"));

        await WaitAsync(() => serverSession.DisconnectCount == 1);
        Assert.False(server.IsPeerIdentityVerified);
        Assert.Contains("negotiated", server.PeerIdentityRejectionReason, StringComparison.Ordinal);
    }

    /// <summary>A second identity cannot replace a verified one — the swap would land after authorization already ran.</summary>
    [Fact]
    public async Task A_second_identity_in_the_same_session_is_refused()
    {
        var serverSession = new FakeSession();
        using var server = new TestHub(serverSession);

        server.AttachEndpointOptions(new RpcEndpointOptions
        {
            EnableFeatureNegotiation = true,
            PeerIdentity = new RpcPeerIdentityOptions(),
        });
        server.OnReceivePeerHelloMessage(new RpcPeerHelloMessage(
            RpcContract.Version, (uint)RpcContract.LocalFeatures, ContractA));

        server.OnReceivePeerIdentityMessage(new RpcPeerIdentityMessage("first", "player"));
        Assert.True(server.IsPeerIdentityVerified);
        Assert.Equal("first", server.PeerId);

        server.OnReceivePeerIdentityMessage(new RpcPeerIdentityMessage("second", "admin"));

        await WaitAsync(() => serverSession.DisconnectCount == 1);
        Assert.Equal("first", server.PeerId);
        Assert.Contains("second peer identity", server.PeerIdentityRejectionReason, StringComparison.Ordinal);
    }

    /// <summary>Opt-in guard: a peer that never advertises the feature receives no identity frame, so the 3.8.3 wire stays as it was.</summary>
    [Fact]
    public void A_peer_that_does_not_advertise_identity_never_receives_one()
    {
        var clientSession = new FakeSession();
        using var client = new TestHub(clientSession);

        client.AttachEndpointOptions(new RpcEndpointOptions
        {
            EnableFeatureNegotiation = true,
            PeerIdentity = new RpcPeerIdentityOptions { PeerId = "unused", PeerRole = "none" },
        });
        client.PublishContractForTest(ContractA);

        // A 3.9 peer: hello understood, but it advertises no features of its own.
        client.OnReceivePeerHelloAckMessage(new RpcPeerHelloAckMessage(RpcContract.Version, 0, ContractA));

        Assert.DoesNotContain(clientSession.Sent, message => message is RpcPeerIdentityMessage);
        Assert.Equal(RpcPeerFeatures.None, client.PeerFeatures);
    }

    /// <summary>An identity without the negotiation feature cannot be enforced, so the option pair is rejected up front.</summary>
    [Fact]
    public void Identity_requires_feature_negotiation()
    {
        using var hub = new TestHub(new FakeSession());

        Assert.Throws<InvalidOperationException>(() => hub.AttachEndpointOptions(new RpcEndpointOptions
        {
            PeerIdentity = new RpcPeerIdentityOptions { RequirePeerIdentity = true },
        }));
    }

    static void AttachIdentityPair(TestHub client, TestHub server,
        RpcPeerIdentityOptions clientIdentity, RpcPeerIdentityOptions serverIdentity)
    {
        client.AttachEndpointOptions(new RpcEndpointOptions
        {
            EnableFeatureNegotiation = true,
            PeerIdentity = clientIdentity,
        });
        server.AttachEndpointOptions(new RpcEndpointOptions
        {
            EnableFeatureNegotiation = true,
            PeerIdentity = serverIdentity,
        });
    }

    /// <summary>Runs one hello round trip and, when the client sends one, delivers its identity to the listener.</summary>
    static async Task<RpcPeerIdentityMessage> NegotiateAsync(
        TestHub client, FakeSession clientSession, TestHub server, FakeSession serverSession, bool expectIdentity)
    {
        client.PublishContractForTest(ContractA);

        var hello = clientSession.Sent.OfType<RpcPeerHelloMessage>().First();
        server.OnReceivePeerHelloMessage(hello);

        var ack = serverSession.Sent.OfType<RpcPeerHelloAckMessage>().First();
        client.OnReceivePeerHelloAckMessage(ack);

        if (!expectIdentity)
        {
            Assert.DoesNotContain(clientSession.Sent, message => message is RpcPeerIdentityMessage);
            return new RpcPeerIdentityMessage(string.Empty, string.Empty);
        }

        await WaitAsync(() => clientSession.Sent.OfType<RpcPeerIdentityMessage>().Any());
        var identity = clientSession.Sent.OfType<RpcPeerIdentityMessage>().First();
        server.OnReceivePeerIdentityMessage(identity);
        return identity;
    }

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
