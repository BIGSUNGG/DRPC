using Communication.Shared.Channels;
using Communication.Shared.Sessions;
using DRPC;
using DRPC.Client.Network;
using DRPC.Server.Network;
using DRPC.Shared;
using DRPC.Shared.Interface;
using DRPC.Shared.Message;
using DRPC.Shared.Network;
using Xunit;

// The legacy RpcEndpointOptions.PeerFeatures is [Obsolete] on purpose: these tests pin it at None to show that the
// negotiated result never lands on the shared options instance (ARCH-011), so they have to read it.
#pragma warning disable CS0618

namespace DRPC.E2E.Tests;

/// <summary>
/// Roundtrip verification over real RUDP (127.0.0.1). Exercises delivery modes, OneWay, callbacks, and error paths on the wire.
/// Each test uses a different port to keep parallel execution safe.
/// </summary>
public class RudpLoopbackTests
{
    const string Key = "e2e-key";

    static int NextPort()
    {
        // Use an OS-assigned ephemeral port — a fixed seed (9600…) collided with Windows reserved port ranges and leftover
        // listeners from earlier runs, causing "listener bind failed" flakes. The tiny race between probe-close and rebind is accepted.
        using var probe = new System.Net.Sockets.UdpClient(0);
        return ((System.Net.IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    [Fact]
    public async Task Generated_hubs_negotiate_the_contract_and_features_over_the_wire()
    {
        int port = NextPort();
        // Negotiation is opt-in on both ends (F04 default: no hello/ack on the wire for a mixed deployment).
        var serverOptions = new RpcEndpointOptions { ConnectionKey = Key, EnableFeatureNegotiation = true };
        var clientOptions = new RpcEndpointOptions { ConnectionKey = Key, EnableFeatureNegotiation = true };
        var accepted = new TaskCompletionSource<E2EServerHub>(TaskCreationOptions.RunContinuationsAsynchronously);

        RpcListenHandle handle = await E2EServerHub.ListenAsync(port, serverOptions, hub =>
        {
            accepted.TrySetResult(hub);
            return Task.CompletedTask;
        });
        await using var _ = handle;

        E2EClientHub client = await E2EClientHub.ConnectAsync("127.0.0.1", port, clientOptions);
        E2EServerHub server = await accepted.Task;

        // F06 extended the advertised set: two current builds negotiate all of LocalFeatures.
        const RpcPeerFeatures Expected = RpcPeerFeatures.Cancellation | RpcPeerFeatures.DeadlineBudget | RpcPeerFeatures.PeerIdentity;
        await WaitUntilAsync(() => client.PeerFeatures == Expected && server.PeerFeatures == Expected);
        // ARCH-011: the result lives on each hub, never on the (server-shared) options instance.
        Assert.Equal(RpcPeerFeatures.None, clientOptions.PeerFeatures);
        Assert.Equal(RpcPeerFeatures.None, serverOptions.PeerFeatures);

        // Negotiation never stands in the way of an ordinary call.
        Assert.Equal(5, await Within(client.AddAsync(2, 3)));

        client.Dispose();
        server.Dispose();
    }

    [Fact]
    public async Task Default_mode_is_reliable_ordered_and_roundtrips()
    {
        var (server, client, handle) = await PairAsync();
        await using var _ = handle;

        Assert.Equal(5, await Within(client.AddAsync(2, 3)));
        Assert.NotNull(server);
        client.Dispose();
    }

    [Fact]
    public async Task Sequenced_override_roundtrips()
    {
        var (_, client, handle) = await PairAsync();
        await using var _ = handle;

        Assert.Equal("echo:udp", await Within(client.EchoAsync("udp")));
        client.Dispose();
    }

    [Fact]
    public async Task Listening_endpoint_reports_active_connections_in_the_gauge()
    {
        int port = NextPort();
        string endpoint = "*:" + port;
        long[] active = { 0 };

        using var meter = new System.Diagnostics.Metrics.MeterListener();
        meter.InstrumentPublished = (instrument, target) =>
        {
            if (instrument.Meter.Name == "DRPC" && instrument.Name == "rpc.connections.active")
            {
                target.EnableMeasurementEvents(instrument);
            }
        };
        meter.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (tag.Key == "endpoint" && (string?)tag.Value == endpoint)
                {
                    Interlocked.Add(ref active[0], value);
                }
            }
        });
        meter.Start();

        await using RpcListenHandle handle = await E2EServerHub.ListenAsync(port, Key, _ => Task.CompletedTask);
        using E2EClientHub client = await E2EClientHub.ConnectAsync("127.0.0.1", port, Key);

        // The gauge increment lands on the accept path, one per hub the listener holds.
        await WaitUntilAsync(() => Interlocked.Read(ref active[0]) == 1);

        client.Dispose();

        await WaitUntilAsync(() => Interlocked.Read(ref active[0]) == 0);
        Assert.Equal(0, handle.ActiveConnectionCount);
    }

    [Fact]
    public async Task Unreliable_override_void_call_is_answered()
    {
        var (_, client, handle) = await PairAsync();
        await using var _ = handle;

        // void + non-OneWay, so it still roundtrips to an empty response. Unreliable frames are not lost on the loopback.
        await Within(client.PingAsync(11));
        client.Dispose();
    }

    [Fact]
    public async Task OneWay_call_reaches_peer_without_response()
    {
        string note = "note-" + Guid.NewGuid().ToString("N");
        var (_, client, handle) = await PairAsync();
        await using var _ = handle;

        await Within(client.NoteAsync(note));
        await WaitUntilAsync(() => E2EServerHub.ReceivedNotes.Contains(note));
        client.Dispose();
    }

    [Fact]
    public async Task Message_arguments_and_results_roundtrip()
    {
        var (_, client, handle) = await PairAsync();
        await using var _ = handle;

        OrderSummary summary = await Within(client.PlaceOrderAsync(new Order
        {
            Item = "cup",
            Quantity = 2,
            Tags = { 1, 2, 3 },
        }));

        Assert.Equal("cupx2", summary.Receipt);
        Assert.Equal(6m, summary.Total);
        client.Dispose();
    }

    [Fact]
    public async Task Server_can_call_back_into_client_contract()
    {
        int port = NextPort();
        var observed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var handle = await E2EServerHub.ListenAsync(port, Key, async hub =>
        {
            observed.TrySetResult(await hub.ClientValueAsync());
        });
        using var client = await E2EClientHub.ConnectAsync("127.0.0.1", port, Key);

        Assert.Equal(4242, await Within(observed.Task));
    }

    [Fact]
    public async Task Group_message_keeps_runtime_type_over_the_wire()
    {
        int port = NextPort();
        string text = "shout-" + Guid.NewGuid().ToString("N");

        await using var handle = await E2EServerHub.ListenAsync(port, Key, async hub =>
        {
            await hub.ReceiveLineAsync(new ShoutChatLine { Text = text });
        });
        using var client = await E2EClientHub.ConnectAsync("127.0.0.1", port, Key);

        await WaitUntilAsync(() => E2EClientHub.ReceivedLines.Any(line => line.EndsWith(":" + text, StringComparison.Ordinal)
            && line.StartsWith("ShoutChatLine:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Connect_timeout_bounds_silent_host_failure()
    {
        // A port nobody listens on (black hole): grab an ephemeral port, then close it.
        int silentPort;
        using (var probe = new System.Net.Sockets.UdpClient(0))
        {
            silentPort = ((System.Net.IPEndPoint)probe.Client.LocalEndPoint!).Port;
        }

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        // 300ms bound: the failure must be confirmed within it — not at the LiteNetLib default (~5s).
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RpcClient.ConnectAsync("127.0.0.1", silentPort, Key, 300,
                channel => new RogueClientHub(hub => HubSessionFactory.CreateRudpSession(channel, hub))));

        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3),
            $"connect failure took {stopwatch.Elapsed} — timeout did not bound the silent host.");
    }

    [Fact]
    public async Task Hub_factory_failure_disposes_client_channel_and_leaves_server_healthy()
    {
        int port = NextPort();
        await using var handle = await E2EServerHub.ListenAsync(port, Key, _ => Task.CompletedTask);

        // The transport connects, then the factory throws. The connected client channel owns the RUDP host
        // (polling thread + socket), so without the dispose in ConnectCoreAsync every failed reconnect attempt
        // leaks one host for the rest of the process lifetime.
        IMessageChannel? captured = null;
        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RpcClient.ConnectAsync<E2EClientHub>("127.0.0.1", port, Key, 2000, channel =>
            {
                captured = channel;
                throw new InvalidOperationException("factory failure");
            }));

        Assert.Equal("factory failure", failure.Message); // the factory's exception propagates unchanged
        Assert.NotNull(captured);
        Assert.False(captured!.IsConnected); // the channel itself was disposed (a leak would leave it connected)

        // No phantom peer holds the accepted slot, and the server still serves a fresh client.
        await WaitUntilAsync(() => handle.ActiveConnectionCount == 0);
        using var client = await E2EClientHub.ConnectAsync("127.0.0.1", port, Key);
        Assert.Equal(5, await Within(client.AddAsync(2, 3)));
    }

    [Fact]
    public async Task Cancellation_ends_wait_quickly_and_session_stays_usable()
    {
        int port = NextPort();
        await using var handle = await E2EServerHub.ListenAsync(port, Key, _ => Task.CompletedTask);

        using var client = await E2EClientHub.ConnectAsync("127.0.0.1", port, Key);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        // The server implementation delays 2s (Slow) — the token budget (300ms) must cut the wait first (cancellation verified on the wire).
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Within(client.SlowAsync(2000, cts.Token), 5000));
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2),
            $"cancellation took {stopwatch.Elapsed} — token budget did not bound the wait");

        // Cancellation must not poison the session — a follow-up call over the same connection roundtrips normally.
        Assert.Equal(5, await Within(client.AddAsync(2, 3)));
    }

    [Fact]
    public async Task Per_call_timeout_ends_wait_and_session_stays_usable()
    {
        int port = NextPort();
        await using var handle = await E2EServerHub.ListenAsync(port, Key, _ => Task.CompletedTask);

        using var client = await E2EClientHub.ConnectAsync("127.0.0.1", port, Key);

        // The server implementation delays 3s — the per-call budget of 400ms (including the 1s timeout scan tick, ≲2s) cuts the wait instead of the hub default (30s).
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutException>(
            () => Within(client.SlowWithPerCallTimeoutAsync(3000), 5000));
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2),
            $"per-call timeout took {stopwatch.Elapsed} — budget did not bound the wait");

        // Expiry must not poison the session — a follow-up call over the same connection roundtrips normally (the late response is discarded).
        Assert.Equal(5, await Within(client.AddAsync(2, 3)));
    }

    [Fact]
    public async Task Listener_max_connections_rejects_excess_peer()
    {
        int port = NextPort();

        // Limit of 1: defends against connection-exhaustion attacks — excess peers are rejected immediately while acceptance continues.
        await using var handle = await RpcHost.ListenAsync(port, 1, Key,
            channel => new E2EServerHub(hub => HubSessionFactory.CreateRudpSession(channel, hub)),
            _ => Task.CompletedTask);

        using var first = await E2EClientHub.ConnectAsync("127.0.0.1", port, Key);
        Assert.Equal(5, await Within(first.AddAsync(2, 3))); // a client within the limit works normally

        // Over the limit — ConnectAsync fails via an immediate rejection notice, not by exhausting retries.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RpcClient.ConnectAsync("127.0.0.1", port, Key,
                channel => new RogueClientHub(hub => HubSessionFactory.CreateRudpSession(channel, hub))));
    }

    [Fact]
    public async Task Listener_negative_max_connections_is_rejected()
    {
        int port = NextPort();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => RpcHost.ListenAsync(port, -1, Key,
            channel => new E2EServerHub(hub => HubSessionFactory.CreateRudpSession(channel, hub))));
    }

    [Fact]
    public async Task Listener_drain_waits_for_the_inflight_handler_and_its_response_is_delivered()
    {
        // Opt-in graceful shutdown: the handler started before the drain runs to completion and its response reaches
        // the caller, so nothing is cut off (Dispose alone keeps its immediate, non-waiting behavior).
        int port = NextPort();
        int slowDelayMs = 700 + port % 200; // unique to this test (SlowStarted/SlowFinished are process-wide)

        await using var handle = await E2EServerHub.ListenAsync(port, Key, _ => Task.CompletedTask);
        using var client = await E2EClientHub.ConnectAsync("127.0.0.1", port, Key);

        Task<int> inFlight = client.SlowAsync(slowDelayMs);
        await WaitUntilAsync(() => E2EServerHub.SlowStarted.Contains(slowDelayMs)); // serving, not merely sent

        Assert.True(await Within(handle.DrainAsync(TimeSpan.FromSeconds(15))));

        // The drain returned only after the implementation finished, and the response is on its way to the caller.
        Assert.Contains(slowDelayMs, E2EServerHub.SlowFinished);
        Assert.Equal(slowDelayMs, await Within(inFlight));
    }

    [Fact]
    public async Task Listener_drain_reports_false_on_timeout_and_does_not_cancel_the_handler()
    {
        int port = NextPort();
        int slowDelayMs = 900 + port % 100; // slower than the drain budget, still finishes on its own

        await using var handle = await E2EServerHub.ListenAsync(port, Key, _ => Task.CompletedTask);
        using var client = await E2EClientHub.ConnectAsync("127.0.0.1", port, Key);

        Task<int> inFlight = client.SlowAsync(slowDelayMs);
        await WaitUntilAsync(() => E2EServerHub.SlowStarted.Contains(slowDelayMs));

        Assert.False(await Within(handle.DrainAsync(TimeSpan.FromMilliseconds(100))));

        // The timeout is not a cancellation: the in-flight call still completes with its real answer.
        Assert.Equal(slowDelayMs, await Within(inFlight, 15000));
    }

    [Fact]
    public async Task Listener_drain_refuses_new_requests_with_overloaded()
    {
        int port = NextPort();
        // The drain latch is only observable through its effect, so the in-flight call must hold it open long
        // enough for the follow-up request to arrive even on a loaded two-core CI runner. With a 700-900 ms call
        // the request occasionally landed after the drain had already completed and the session closed, and the
        // client observed "session disconnected (Remote)" instead of an Overloaded reply.
        int slowDelayMs = 3000 + port % 500;

        await using var handle = await E2EServerHub.ListenAsync(port, Key, _ => Task.CompletedTask);
        using var client = await E2EClientHub.ConnectAsync("127.0.0.1", port, Key);

        Task<int> inFlight = client.SlowAsync(slowDelayMs);
        await WaitUntilAsync(() => E2EServerHub.SlowStarted.Contains(slowDelayMs));

        Task<bool> drain = handle.DrainAsync(TimeSpan.FromSeconds(15));

        // A request arriving while draining is answered Overloaded instead of being served (the peer stays connected).
        RpcFaultException fault = await Assert.ThrowsAsync<RpcFaultException>(() => Within(client.AddAsync(2, 3)));
        Assert.Equal(RpcErrorCode.Overloaded, fault.ErrorCode);

        Assert.True(await Within(drain));
        Assert.Equal(slowDelayMs, await Within(inFlight));
    }

    [Fact]
    public async Task Default_plaintext_listener_starts_and_serves_without_a_key_or_tls()
    {
        // The documented simple path: no connection key, no TLS. It must keep working after the transport pin bump
        // (Communication 2.8.0 refuses a plaintext listener on the public default key unless explicitly allowed).
        int port = NextPort();

        await using var handle = await E2EServerHub.ListenAsync(port, _ => Task.CompletedTask);
        using var client = await E2EClientHub.ConnectAsync("127.0.0.1", port);

        Assert.Equal(5, await Within(client.AddAsync(2, 3)));
    }

    [Fact]
    public async Task Plaintext_fail_closed_listener_refuses_the_public_default_key()
    {
        // AllowInsecurePlaintextDefaults = false surfaces the 2.8.0 fail-closed default as an opt-out: with no key and no
        // TLS the listener must refuse to start instead of serving on the published default key.
        int port = NextPort();
        var options = new RpcEndpointOptions { AllowInsecurePlaintextDefaults = false };

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => RpcHost.ListenWithOptionsAsync(port, options,
            channel => new E2EServerHub(hub => HubSessionFactory.CreateRudpSession(channel, hub)),
            _ => Task.CompletedTask));

        // The message has to point at the actual fault: the public default key, not a generic start failure.
        Assert.Contains("Refusing to start a plaintext RUDP listener with the public default connection key", failure.Message);
        Assert.Contains("AllowInsecurePlaintextDefaults = true", failure.Message);
    }

    [Fact]
    public async Task Crc32c_both_endpoints_roundtrip_and_mismatch_cannot_connect()
    {
        int port = NextPort();

        // CRC32c enabled on both server and client — normal roundtrips over the integrity layer.
        var serverOptions = new RpcEndpointOptions { ConnectionKey = Key, EnableCrc32c = true };
        await using var handle = await RpcHost.ListenWithOptionsAsync(port, serverOptions,
            channel => new E2EServerHub(hub => HubSessionFactory.CreateRudpSession(channel, hub)),
            _ => Task.CompletedTask);

        var clientOptions = new RpcEndpointOptions { ConnectionKey = Key, EnableCrc32c = true, ConnectTimeoutMs = 3000 };
        using var client = await RpcClient.ConnectWithOptionsAsync("127.0.0.1", port, clientOptions,
            channel => new E2EClientHub(hub => HubSessionFactory.CreateRudpSession(channel, hub)));

        Assert.Equal(5, await Within(client.AddAsync(2, 3)));
        client.Dispose();

        // Wire-incompatibility check — a client with CRC off is treated as a checksum-violating peer and cannot connect (fails fast with the 300ms bound).
        var plainOptions = new RpcEndpointOptions { ConnectionKey = Key, ConnectTimeoutMs = 300 };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RpcClient.ConnectWithOptionsAsync("127.0.0.1", port, plainOptions,
                channel => new E2EClientHub(hub => HubSessionFactory.CreateRudpSession(channel, hub))));
    }

    [Fact]
    public async Task ListenHandle_exposes_active_connection_count()
    {
        int port = NextPort();
        await using var handle = await E2EServerHub.ListenAsync(port, Key, _ => Task.CompletedTask);

        Assert.Equal(0, handle.ActiveConnectionCount); // before acceptance

        using var client = await E2EClientHub.ConnectAsync("127.0.0.1", port, Key);
        await Within(client.AddAsync(2, 3));
        await WaitUntilAsync(() => handle.ActiveConnectionCount == 1);

        client.Dispose();
        await WaitUntilAsync(() => handle.ActiveConnectionCount == 0); // disconnect reclaim (sibling proposal P4 operational signal)
    }

    [Fact]
    public async Task Peer_dead_before_subscription_is_swept_from_active_count()
    {
        int port = NextPort();

        // A hub already dead in the accept→subscribe window — its disconnect event (once per lifetime) fired without any subscriber.
        // Without the sweep (pre-fix), this peer would keep ActiveConnectionCount at 1 until Stop.
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var handle = await RpcHost.ListenAsync(port, Key, channel =>
        {
            var hub = new E2EServerHub(hub => HubSessionFactory.CreateRudpSession(channel, hub));
            hub.NotifyDisconnected(new InvalidOperationException("dead on arrival"));
            return hub;
        }, _ => { accepted.TrySetResult(); return Task.CompletedTask; });

        using var client = await E2EClientHub.ConnectAsync("127.0.0.1", port, Key);

        await accepted.Task; // observes acceptance (→ sweep) completion — the counter must be 0 at this point
        await WaitUntilAsync(() => handle.ActiveConnectionCount == 0); // reclaimed immediately, without waiting
    }

    [Fact]
    public async Task Queue_options_flow_through_session_factory()
    {
        int port = NextPort();
        await using var handle = await E2EServerHub.ListenAsync(port, Key, _ => Task.CompletedTask);

        // Queue options flow through the session factory — narrow the send frame limit to 64 bytes (sibling proposal P3: unified FrameTimeout·MaxFrameLength management).
        var queueOptions = new Communication.Shared.Messages.MessageQueueOptions { MaxFrameLength = 64 };
        using var client = await RpcClient.ConnectAsync("127.0.0.1", port, Key,
            channel => new E2EClientHub(hub => HubSessionFactory.CreateRudpSession(channel, hub, queueOptions)));
        client.RpcTimeout = TimeSpan.FromSeconds(2);

        // Frames within the limit roundtrip normally.
        Assert.Equal(5, await Within(client.AddAsync(2, 3)));

        // Over-limit payloads are quarantined on send with no response — fails within 2s via timeout (or the quarantine exception).
        string big = new string('x', 200);
        await Assert.ThrowsAnyAsync<Exception>(() => Within(client.EchoAsync(big)));
    }

    [Fact]
    public async Task Unknown_method_id_yields_unknown_method_fault()
    {
        int port = NextPort();
        await using var handle = await E2EServerHub.ListenAsync(port, Key, _ => Task.CompletedTask);

        // Plants a MethodId the server does not know (a raw request bypassing the generated stubs).
        using var rogue = await RpcClient.ConnectAsync("127.0.0.1", port, Key,
            channel => new RogueClientHub(hub => HubSessionFactory.CreateRudpSession(channel, hub)));

        RpcFaultException fault = await Assert.ThrowsAsync<RpcFaultException>(() => Within(rogue.ProbeAsync(4242)));
        Assert.Equal(RpcErrorCode.UnknownMethod, fault.ErrorCode);
    }

    [Fact]
    public async Task Implementation_exception_surfaces_as_unhandled_fault()
    {
        var (_, client, handle) = await PairAsync();
        await using var _ = handle;

        RpcFaultException fault = await Assert.ThrowsAsync<RpcFaultException>(() => Within(client.AlwaysFailsAsync()));
        Assert.Equal(RpcErrorCode.Unhandled, fault.ErrorCode);
        Assert.Contains("intentional failure", fault.Message);
        client.Dispose();
    }

    [Fact]
    public async Task Slow_response_triggers_client_timeout()
    {
        var (_, client, handle) = await PairAsync();
        await using var _ = handle;
        client.RpcTimeout = TimeSpan.FromMilliseconds(200);

        await Assert.ThrowsAsync<TimeoutException>(() => Within(client.SlowAsync(3000), 8000));
        client.Dispose();
    }

    [Fact]
    public async Task ListenTask_completes_and_peer_notices_when_handle_is_disposed()
    {
        int port = NextPort();
        RpcListenHandle handle = await E2EServerHub.ListenAsync(port, Key, _ => Task.CompletedTask);
        var client = await E2EClientHub.ConnectAsync("127.0.0.1", port, Key);
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Disconnected += () => dropped.TrySetResult();

        handle.Dispose();

        await Within(handle.ListenTask!, 5000);
        await Within(dropped.Task);
        client.Dispose();
    }

    [Fact]
    public async Task Concurrent_calls_keep_their_own_results()
    {
        var (_, client, handle) = await PairAsync();
        await using var _ = handle;

        Task<int>[] calls = Enumerable.Range(1, 20).Select(i => client.AddAsync(i, i)).ToArray();
        int[] results = await Within(Task.WhenAll(calls));

        Assert.Equal(Enumerable.Range(1, 20).Select(i => i * 2), results);
        client.Dispose();
    }

    [Fact]
    public async Task Return_only_generic_roundtrips_declared_types()
    {
        var (_, client, handle) = await PairAsync();
        await using var _ = handle;

        Assert.Equal(0, await Within(client.GetDefaultAsync<int>()));
        // SEC-001 return path: a non-nullable `string` return is normalized, so the peer's null arrives as empty.
        Assert.Equal(string.Empty, await Within(client.GetDefaultAsync<string>()));
        client.Dispose();
    }

    [Fact]
    public async Task Parameter_generic_infers_type_from_argument()
    {
        var (_, client, handle) = await PairAsync();
        await using var _ = handle;

        // Called like a normal method, without type arguments — T is inferred from the arguments.
        Assert.Equal("System.Int32:42", await Within(client.DescribeAsync(42)));
        Assert.Equal("System.String:hi", await Within(client.DescribeAsync("hi")));
        client.Dispose();
    }

    [Fact]
    public async Task Complex_multi_slot_generic_roundtrips()
    {
        var (_, client, handle) = await PairAsync();
        await using var _ = handle;

        Assert.Equal(0, await Within(client.BlendAsync<int, float, Order>(1.5f, new Order { Item = "x" })));
        // T1 closes to a non-nullable `string`: normalized like any other return (SEC-001 return path).
        Assert.Equal(string.Empty, await Within(client.BlendAsync<string, double, ChatLine>(2.5, new ShoutChatLine { Text = "y" })));

        await WaitUntilAsync(() => E2EServerHub.ReceivedGeneric.Contains("Blend:Single:Single:Order:Order"));
        // The derived type sent as T3=ChatLine arrives intact (group polymorphism preserved).
        await WaitUntilAsync(() => E2EServerHub.ReceivedGeneric.Contains("Blend:Double:Double:ChatLine:ShoutChatLine"));
        client.Dispose();
    }

    [Fact]
    public async Task GenericMessage_parameter_roundtrips()
    {
        var (_, client, handle) = await PairAsync();
        await using var _ = handle;

        await Within(client.DeliverAsync(new Package<ChatLine> { Value = new ShoutChatLine { Text = "shout" } }));
        await Within(client.DeliverAsync(new Package<Receipt> { Value = new Receipt { Tag = "cup" } }));

        await WaitUntilAsync(() => E2EServerHub.ReceivedGeneric.Contains("Deliver:ChatLine:shout"));
        await WaitUntilAsync(() => E2EServerHub.ReceivedGeneric.Contains("Deliver:Receipt:cup"));
        client.Dispose();
    }

    [Fact]
    public async Task Unknown_construction_index_yields_unhandled_fault()
    {
        int port = NextPort();
        await using var handle = await E2EServerHub.ListenAsync(port, Key, _ => Task.CompletedTask);

        // Bypasses the generated stubs to send a construction index outside the declarations (runtime backstop check).
        using var rogue = await RpcClient.ConnectAsync("127.0.0.1", port, Key,
            channel => new RogueClientHub(hub => HubSessionFactory.CreateRudpSession(channel, hub)));

        // The payload of GetDefault (methodId 7) = a single construction-index int32.
        byte[] payload = BitConverter.GetBytes(int.MaxValue);
        RpcFaultException fault = await Assert.ThrowsAsync<RpcFaultException>(() => Within(rogue.ProbeAsync(7, payload)));
        Assert.Equal(RpcErrorCode.Unhandled, fault.ErrorCode);
        Assert.Contains("unknown generic construction index", fault.Message);
    }

    [Fact]
    public async Task Collection_length_prefix_beyond_payload_yields_unhandled_fault_and_server_survives()
    {
        int port = NextPort();
        await using var handle = await E2EServerHub.ListenAsync(port, Key, _ => Task.CompletedTask);

        // methodId 15 = SumList(List<int>), 16 = SumArray(int[]). Both read a 4-byte length prefix before
        // allocating, so a prefix-only frame (int.MaxValue) must be rejected instead of triggering a huge allocation.
        foreach (int methodId in new[] { 15, 16 })
        {
            using var rogue = await RpcClient.ConnectAsync("127.0.0.1", port, Key,
                channel => new RogueClientHub(hub => HubSessionFactory.CreateRudpSession(channel, hub)));

            RpcFaultException fault = await Assert.ThrowsAsync<RpcFaultException>(
                () => Within(rogue.ProbeAsync(methodId, BitConverter.GetBytes(int.MaxValue))));
            Assert.Equal(RpcErrorCode.Unhandled, fault.ErrorCode);
            Assert.Contains("Collection length prefix", fault.Message);
        }

        // methodId 17 = CountPings(List<EmptyPing>). The count 10 is far below the absolute cap, so only the
        // byte bound can reject it: ten message elements need at least ten header bytes while the payload
        // carries none. This pins the message path at runtime, not just in the emitted source.
        using (var rogue = await RpcClient.ConnectAsync("127.0.0.1", port, Key,
            channel => new RogueClientHub(hub => HubSessionFactory.CreateRudpSession(channel, hub))))
        {
            RpcFaultException fault = await Assert.ThrowsAsync<RpcFaultException>(
                () => Within(rogue.ProbeAsync(17, BitConverter.GetBytes(10))));
            Assert.Equal(RpcErrorCode.Unhandled, fault.ErrorCode);
            Assert.Contains("Collection length prefix", fault.Message);
        }

        // The server survived every hostile frame: it still accepts and serves a normal call.
        E2EClientHub client = await E2EClientHub.ConnectAsync("127.0.0.1", port, Key);
        Assert.Equal(3, await Within(client.AddAsync(1, 2)));
        client.Dispose();
    }

    [Fact]
    public async Task Collection_negative_length_prefix_yields_unhandled_fault_and_server_survives()
    {
        int port = NextPort();
        await using var handle = await E2EServerHub.ListenAsync(port, Key, _ => Task.CompletedTask);

        // methodId 15 = SumList(List<int>). `int` is a value type, so no count cap is emitted for it — the
        // negative check must reject the prefix on its own, before the byte bound or the allocation runs.
        using (var rogue = await RpcClient.ConnectAsync("127.0.0.1", port, Key,
            channel => new RogueClientHub(hub => HubSessionFactory.CreateRudpSession(channel, hub))))
        {
            RpcFaultException fault = await Assert.ThrowsAsync<RpcFaultException>(
                () => Within(rogue.ProbeAsync(15, BitConverter.GetBytes(-1))));
            Assert.Equal(RpcErrorCode.Unhandled, fault.ErrorCode);
            Assert.Contains("negative", fault.Message);
        }

        // The server survived the hostile frame: it still accepts and serves a normal call.
        E2EClientHub client = await E2EClientHub.ConnectAsync("127.0.0.1", port, Key);
        Assert.Equal(3, await Within(client.AddAsync(1, 2)));
        client.Dispose();
    }

    [Fact]
    public async Task Collection_parameters_roundtrip_within_the_length_guard()
    {
        var (_, client, handle) = await PairAsync();
        await using var _ = handle;

        // The guard must not reject legal frames.
        Assert.Equal(6, await Within(client.SumListAsync(new List<int> { 1, 2, 3 })));
        Assert.Equal(9, await Within(client.SumArrayAsync(new[] { 4, 5 })));
        client.Dispose();
    }

    [Fact]
    public async Task Collection_of_message_elements_roundtrips()
    {
        var (_, client, handle) = await PairAsync();
        await using var _ = handle;

        // A collection of message elements round-trips normally (the length guard does not misfire).
        Assert.Equal(3, await Within(client.CountPingsAsync(new List<EmptyPing> { new(), new(), new() })));
        Assert.Equal(0, await Within(client.CountPingsAsync(new List<EmptyPing>())));
        client.Dispose();
    }

    [Fact]
    public async Task Collection_of_nullable_elements_caps_the_count_before_the_byte_bound()
    {
        int port = NextPort();
        await using var handle = await E2EServerHub.ListenAsync(port, Key, _ => Task.CompletedTask);

        // methodId 18 = CountPresent(List<decimal?>). A null Nullable<decimal> element costs one wire byte (the presence
        // flag) but still occupies a 20-byte struct slot, so a prefix-only frame of 2,000,000 (2,000,000 × 20 bytes
        // = 40 MB) would pass the remaining-byte bound and force that allocation. The absolute count cap must reject it
        // first — the byte bound alone cannot.
        using (var rogue = await RpcClient.ConnectAsync("127.0.0.1", port, Key,
            channel => new RogueClientHub(hub => HubSessionFactory.CreateRudpSession(channel, hub))))
        {
            RpcFaultException fault = await Assert.ThrowsAsync<RpcFaultException>(
                () => Within(rogue.ProbeAsync(18, BitConverter.GetBytes(2_000_000))));
            Assert.Equal(RpcErrorCode.Unhandled, fault.ErrorCode);
            Assert.Contains("element count limit", fault.Message);
        }

        // The cap did not break the legal contract, and the server survived the hostile frame.
        E2EClientHub client = await E2EClientHub.ConnectAsync("127.0.0.1", port, Key);
        Assert.Equal(2, await Within(client.CountPresentAsync(new List<decimal?> { 1m, null, 3m })));
        Assert.Equal(3, await Within(client.AddAsync(1, 2)));
        client.Dispose();
    }

    [Fact]
    public async Task Peer_null_string_reaches_the_implementation_as_empty()
    {
        var (_, client, handle) = await PairAsync();
        await using var _ = handle;

        // methodId 19 = TextLength(string). `null!` is what the wire carries as the -1 length prefix, and MessageProtocol
        // reads that as null. The parameter is non-nullable, so the generated reader must supply string.Empty — otherwise
        // the implementation's text.Length NREs and the caller only sees Unhandled.
        Assert.Equal(0, await Within(client.TextLengthAsync(null!)));
        Assert.Equal(5, await Within(client.TextLengthAsync("hello")));
        client.Dispose();
    }

    [Fact]
    public async Task Peer_null_string_return_reaches_the_caller_as_empty()
    {
        var (_, client, handle) = await PairAsync();
        await using var _ = handle;

        // methodId 20 = NullText(). __ReadReturn_* decodes the PEER's response payload on the caller, so a non-nullable
        // `string` return takes the same rule as a parameter: the peer's null arrives as string.Empty instead of putting
        // null into a non-nullable slot (which the caller could only have discovered as an NRE later).
        Assert.Equal(string.Empty, await Within(client.NullTextAsync()));

        // methodId 22 = MaybeText(): `string?` keeps null — its contract already tells the caller to expect it.
        Assert.Null(await Within(client.MaybeTextAsync()));
        client.Dispose();
    }

    [Fact]
    public async Task Peer_null_string_return_elements_reach_the_caller_as_empty()
    {
        var (_, client, handle) = await PairAsync();
        await using var _ = handle;

        // methodId 21 = NullTexts(): the array/list/nullable branches inherit the peer-value rule, so an element read out
        // of a decoded collection is normalized too (the asymmetry this test pins was the review finding).
        Assert.Equal(new[] { string.Empty, "x" }, await Within(client.NullTextsAsync()));
        client.Dispose();
    }

    [Fact]
    public async Task Validation_pass_runs_implementation()
    {
        var (_, client, handle) = await PairAsync();
        await using var _ = handle;

        Assert.Equal(30, await Within(client.GuardedAddAsync(10, 20)));
        client.Dispose();
    }

    [Fact]
    public async Task Validation_failure_returns_error_code_7_without_calling_implementation()
    {
        var (_, client, handle) = await PairAsync();
        await using var _ = handle;

        // GuardedReject_Implementation throws if ever invoked, so receiving code 7 is itself proof of non-invocation.
        RpcFaultException fault = await Assert.ThrowsAsync<RpcFaultException>(() => Within(client.GuardedRejectAsync(1)));
        Assert.Equal(RpcErrorCode.ValidationFailed, fault.ErrorCode);
        client.Dispose();
    }

    [Fact]
    public async Task Generic_validation_gates_implementation()
    {
        var (_, client, handle) = await PairAsync();
        await using var _ = handle;

        // T=int passes (default 0 roundtrips); T=string hits _Validate false → ValidationFailed(7).
        Assert.Equal(0, await Within(client.GuardedDefaultAsync<int>()));
        RpcFaultException fault = await Assert.ThrowsAsync<RpcFaultException>(() => Within(client.GuardedDefaultAsync<string>()));
        Assert.Equal(RpcErrorCode.ValidationFailed, fault.ErrorCode);
        client.Dispose();
    }

    [Fact]
    public async Task Concurrent_peers_on_one_listener_each_get_only_their_own_results()
    {
        // Regression: request/response state shared across peers (or a single-peer assumption in the listener)
        // crosses answers between clients, so a peer receives another peer's result. Three peers call at the
        // same time and every answer must match its own operands; the listener must track all three.
        const int peerCount = 3;
        const int callsPerPeer = 10;
        var group = await PeerGroupAsync(peerCount);
        await using var _ = group.Handle;
        try
        {
            await WaitUntilAsync(() => group.Handle.ActiveConnectionCount == peerCount);

            int[][] results = await Within(Task.WhenAll(
                group.Clients.Select((client, peerIndex) => AddRepeatedlyAsync(client, peerIndex, callsPerPeer))));

            for (int peerIndex = 0; peerIndex < peerCount; peerIndex++)
            {
                Assert.Equal(ExpectedAdds(peerIndex, callsPerPeer), results[peerIndex]);
            }
        }
        finally
        {
            foreach (E2EClientHub client in group.Clients)
            {
                client.Dispose();
            }

            await WaitUntilAsync(() => group.Handle.ActiveConnectionCount == 0);
        }
    }

    [Fact]
    public async Task Repeated_connect_disconnect_churn_reclaims_every_session()
    {
        // Regression: each churned session leaves a half-dead peer behind (socket, poll thread, journal), so the
        // active count never returns to zero. Every iteration must roundtrip for real — a session that is only
        // half connected answers nothing — and the count must be back at 0 after the churn.
        const int iterations = 100;
        int port = NextPort();
        await using var handle = await E2EServerHub.ListenAsync(port, Key, _ => Task.CompletedTask);

        // A handshake can miss while the rest of the solution's test assemblies compete for the CPU; that is a
        // transport property, not the leak under test. Retries are bounded and counted, so a systemic connect
        // regression still fails here instead of being absorbed.
        int retried = 0;
        for (int i = 0; i < iterations; i++)
        {
            E2EClientHub? client = null;
            for (int attempt = 0; attempt < 3 && client is null; attempt++)
            {
                if (attempt > 0) retried++;
                client = await ConnectOrNullAsync(port);
            }

            Assert.NotNull(client);
            try
            {
                Assert.Equal(i + i, await Within(client!.AddAsync(i, i)));
            }
            finally
            {
                client.Dispose();
            }
        }

        Assert.True(retried <= 10, $"{retried} of {iterations} churn connections needed a retry — the handshake is failing systematically, not transiently.");
        await WaitUntilAsync(() => handle.ActiveConnectionCount == 0, 20000);
    }

    [Fact]
    public async Task Disposing_listener_during_inflight_call_leaks_no_unobserved_exception_and_port_is_reusable()
    {
        // Regression: disposing the listener while a request is being served abandons the dispatch task and the
        // pending caller — the failure then surfaces as an unobserved task exception (or a dead poll thread) — and
        // the listening port is not released. Nothing may escape, and the same port must serve a fresh session.
        int port = NextPort();
        int slowDelayMs = 1000 + port % 200; // long enough that the teardown lands mid-serve; no other test uses Slow here
        int unobserved = 0;

        void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs args)
            => Interlocked.Increment(ref unobserved);

        // The counter is process-wide, so drain whatever an earlier test left behind before this test starts
        // counting — otherwise its abandoned task would be charged to this one. The E2E assembly also runs its
        // collections sequentially (xunit.runner.json) so no other test can throw into this window.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        try
        {
            await using var handle = await E2EServerHub.ListenAsync(port, Key, _ => Task.CompletedTask);
            E2EClientHub client = await E2EClientHub.ConnectAsync("127.0.0.1", port, Key);
            try
            {
                Task<int> inFlight = client.SlowAsync(slowDelayMs);
                await WaitUntilAsync(() => E2EServerHub.SlowStarted.Contains(slowDelayMs)); // serving, not merely sent

                handle.Dispose(); // torn down mid-serve (idempotent: the using above disposes it again on scope exit)
                await Within(handle.ListenTask!, 5000);

                Exception? ended = await Record.ExceptionAsync(() => Within(inFlight, 15000));
                Assert.NotNull(ended); // the pending call ends instead of hanging when its peer disappears
                Assert.False(ended is TimeoutException, $"the pending call did not end on the disconnect: {ended}");

                // The abandoned server-side dispatch runs to completion and answers into a dead session — the
                // exact path whose escaped exception would surface as unobserved (dispatch firewall regression).
                // SlowFinished is enqueued by the implementation, i.e. BEFORE the response send, so it proves the
                // handler ran but not that the send path finished: give the send a bounded window and recheck.
                await WaitUntilAsync(() => E2EServerHub.SlowFinished.Contains(slowDelayMs));
                await WaitUntilAsync(() => Volatile.Read(ref unobserved) == 0);
            }
            finally
            {
                client.Dispose();
            }

            // The port is free again: a fresh listener and client on the same port still serve RPC.
            await using (RpcListenHandle revived = await E2EServerHub.ListenAsync(port, Key, _ => Task.CompletedTask))
            {
                using var fresh = await E2EClientHub.ConnectAsync("127.0.0.1", port, Key);
                Assert.Equal(5, await Within(fresh.AddAsync(2, 3)));
            }

            // Force finalization of every abandoned task: a leaked exception is counted right here.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.Equal(0, Volatile.Read(ref unobserved));
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
        }
    }

    [Fact]
    public async Task Reconnecting_with_a_fresh_client_and_hub_on_the_same_port_serves_rpc()
    {
        // Regression: a released session is not reclaimed, so a fresh connect on the same port either fails
        // (stale peer state on the listener) or pushes the active count to 2. The reconnect must serve RPC and
        // leave exactly one active connection.
        int port = NextPort();
        await using var handle = await E2EServerHub.ListenAsync(port, Key, _ => Task.CompletedTask);

        using (var first = await E2EClientHub.ConnectAsync("127.0.0.1", port, Key))
        {
            Assert.Equal(5, await Within(first.AddAsync(2, 3)));
            await WaitUntilAsync(() => handle.ActiveConnectionCount == 1);
        }

        await WaitUntilAsync(() => handle.ActiveConnectionCount == 0); // the released session is reclaimed first

        using var second = await E2EClientHub.ConnectAsync("127.0.0.1", port, Key); // new connector, new hub
        Assert.Equal(7, await Within(second.AddAsync(3, 4)));
        await WaitUntilAsync(() => handle.ActiveConnectionCount == 1); // exactly one — not the old session plus the new one
    }

    /// <summary>
    /// Connects and returns null instead of throwing when the handshake is refused — used where a transient miss
    /// (CPU-contended CI) must not be confused with the defect under test. Callers bound their own retries.
    /// </summary>
    async Task<E2EClientHub?> ConnectOrNullAsync(int port)
    {
        try
        {
            return await Within(E2EClientHub.ConnectAsync("127.0.0.1", port, Key), 15000);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            return null;
        }
    }

    /// <summary>
    /// One listener with <paramref name="peerCount"/> concurrently connected clients — the multi-peer counterpart of
    /// <see cref="PairAsync"/>. Clients are connected one at a time (each must be live before the next) and then act together.
    /// </summary>
    static async Task<(E2EClientHub[] Clients, RpcListenHandle Handle)> PeerGroupAsync(int peerCount)
    {
        int port = NextPort();
        RpcListenHandle handle = await E2EServerHub.ListenAsync(port, Key, _ => Task.CompletedTask);
        var clients = new List<E2EClientHub>(peerCount);
        try
        {
            for (int i = 0; i < peerCount; i++)
            {
                clients.Add(await Within(E2EClientHub.ConnectAsync("127.0.0.1", port, Key)));
            }
        }
        catch
        {
            // A half-connected group must not leak a listener or client sockets into the rest of the suite.
            foreach (E2EClientHub client in clients)
            {
                client.Dispose();
            }

            handle.Dispose();
            throw;
        }

        return (clients.ToArray(), handle);
    }

    // The peer index is folded into the operands, so a crossed response can never match the expectation.
    static async Task<int[]> AddRepeatedlyAsync(E2EClientHub client, int peerIndex, int calls)
    {
        var results = new int[calls];
        for (int i = 0; i < calls; i++)
        {
            results[i] = await client.AddAsync(peerIndex * 1000 + i, i);
        }

        return results;
    }

    static int[] ExpectedAdds(int peerIndex, int calls)
        => Enumerable.Range(0, calls).Select(i => peerIndex * 1000 + i + i).ToArray();

    [Fact]
    public async Task Cancelling_a_call_over_the_wire_cancels_the_server_handler_and_answers_once()
    {
        (E2EServerHub server, E2EClientHub client, RpcListenHandle handle) = await PairAsync();
        using (server)
        using (client)
        using (handle)
        {
            await WaitUntilAsync(() => client.PeerFeatures.HasFlag(RpcPeerFeatures.Cancellation));

            using var cts = new CancellationTokenSource();
            Task<int> call = client.WaitForCancelAsync(30_000, cts.Token);
            await WaitUntilAsync(() => E2EServerHub.CancelStarted.Contains(30_000));
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

            // The handler observed its token firing — the cancel reached the far end, it is not just a local wait abort.
            await WaitUntilAsync(() => E2EServerHub.CancelObserved.Contains(30_000));
            await WaitUntilAsync(() => client.PendingCallCount == 0 && server.InFlightRequestCount == 0);
            Assert.False(E2EServerHub.CancelStarted.Count(x => x == 30_000) > 1);
        }
    }

    static async Task<(E2EServerHub Server, E2EClientHub Client, RpcListenHandle Handle)> PairAsync()
    {
        int port = NextPort();
        var accepted = new TaskCompletionSource<E2EServerHub>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Negotiation is opt-in (F04): the feature-dependent tests below (wire cancellation, deadline budget) only get V2
        // frames from a negotiated peer, so this pair asks for it on both ends. Tests that do not need a feature connect
        // with the key overload and exercise the default V1 path instead.
        var serverOptions = new RpcEndpointOptions { ConnectionKey = Key, EnableFeatureNegotiation = true };
        var clientOptions = new RpcEndpointOptions { ConnectionKey = Key, EnableFeatureNegotiation = true };

        RpcListenHandle handle = await E2EServerHub.ListenAsync(port, serverOptions, hub =>
        {
            accepted.TrySetResult(hub);
            return Task.CompletedTask;
        });

        E2EClientHub client = await E2EClientHub.ConnectAsync("127.0.0.1", port, clientOptions);
        E2EServerHub server = await accepted.Task;
        return (server, client, handle);
    }

    static async Task<T> Within<T>(Task<T> task, int timeoutMs = 8000)
    {
        if (await Task.WhenAny(task, Task.Delay(timeoutMs)).ConfigureAwait(false) != task)
        {
            throw new TimeoutException($"The task did not complete within {timeoutMs}ms.");
        }

        return await task.ConfigureAwait(false);
    }

    static async Task Within(Task task, int timeoutMs = 8000)
    {
        if (await Task.WhenAny(task, Task.Delay(timeoutMs)).ConfigureAwait(false) != task)
        {
            throw new TimeoutException($"The task did not complete within {timeoutMs}ms.");
        }

        await task.ConfigureAwait(false);
    }

    static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 8000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(25).ConfigureAwait(false);
        }

        throw new TimeoutException("The condition was not met within the allotted time.");
    }
}

/// <summary>
/// A client that sends raw requests without generated stubs (used to exercise unregistered MethodId paths).
/// The contracts are left empty to suppress stub generation, and the hub itself must be partial to avoid DRPCGEN001.
/// </summary>
public interface IRogueServerProcedures : IServerProcedureDeclarations
{
}

public interface IRogueClientProcedures : IClientProcedureDeclarations
{
}

public partial class RogueClientHub : ClientHub<IRogueServerProcedures, IRogueClientProcedures>
{
    public RogueClientHub(Func<HubBase, ISession> sessionFactory)
        : base(sessionFactory)
    {
    }

    public Task<byte[]> ProbeAsync(int methodId)
        => RequestRPC(methodId, Array.Empty<byte>(), RpcDeliveryMode.ReliableOrdered);

    public Task<byte[]> ProbeAsync(int methodId, byte[] parameterData)
        => RequestRPC(methodId, parameterData, RpcDeliveryMode.ReliableOrdered);
}

#pragma warning restore CS0618
