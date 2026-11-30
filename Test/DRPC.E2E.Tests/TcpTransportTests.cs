using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Communication.Network.TCP;
using Communication.Shared.Reconnect;
using DRPC.Client.Network;
using DRPC.Shared;
using DRPC.Shared.Message;
using DRPC.Shared.Network;
using Xunit;

namespace DRPC.E2E.Tests;

/// <summary>
/// F09 (3.10.0) — the TCP transport over DS_Communication 3.2.2 <c>TcpConnector</c>/<c>TcpListener</c>. The RUDP suite
/// already covers the RPC protocol itself, so these tests pin what the TRANSPORT choice changes: that a TCP pair
/// carries the same calls, that the options surface refuses RUDP-only settings instead of silently dropping them, that
/// TLS replaces DTLS through <see cref="TcpTlsOptions"/>, and that the default (no <c>Transport</c>) is still RUDP.
/// </summary>
public class TcpTransportTests
{
    const string Key = "e2e-key";

    static int NextPort()
    {
        // TCP needs a free TCP port: probing with a UDP socket can hand back a port another TCP listener holds.
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    static int NextUdpPort()
    {
        // The RUDP side of the mismatch test binds UDP, so it must be probed with a UDP socket.
        using var probe = new System.Net.Sockets.UdpClient(0);
        return ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    // An ephemeral port released by the probe can be handed to a parallel test in between, so the bind is retried:
    // the subject here is the transport mismatch, not port allocation.
    static async Task<(RpcListenHandle Listener, int Port)> ListenRudpAsync(string connectionKey)
    {
        for (int attempt = 1; ; attempt++)
        {
            int port = NextUdpPort();
            try
            {
                return (await E2EServerHub.ListenAsync(port, connectionKey, _ => Task.CompletedTask), port);
            }
            catch (InvalidOperationException) when (attempt < 5)
            {
            }
        }
    }

    static X509Certificate2 CreateTestCertificate(string commonName = "localhost")
    {
        using RSA rsa = RSA.Create(2048);
        CertificateRequest request = new($"CN={commonName}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, critical: false));
        using X509Certificate2 ephemeral = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(30));
        // Re-import as PFX so the private key works regardless of the platform key store (same as the DTLS tests).
        return X509CertificateLoader.LoadPkcs12(
            ephemeral.Export(X509ContentType.Pfx),
            password: null,
            X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.Exportable);
    }

    static async Task<(E2EClientHub Client, RpcListenHandle Handle, E2EServerHub Server)> PairAsync(
        RpcEndpointOptions? serverTls = null)
    {
        int port = NextPort();
        var accepted = new TaskCompletionSource<E2EServerHub>(TaskCreationOptions.RunContinuationsAsynchronously);

        // ConnectionKey is set on BOTH ends although TCP ignores it — it must be accepted, not rejected, so a config
        // shared with an RUDP deployment keeps working after flipping Transport.
        var serverOptions = new RpcEndpointOptions
        {
            Transport = RpcTransport.Tcp,
            ConnectionKey = Key,
            TcpTls = serverTls?.TcpTls,
        };

        RpcListenHandle handle = await E2EServerHub.ListenAsync(port, serverOptions, hub =>
        {
            accepted.TrySetResult(hub);
            return Task.CompletedTask;
        });

        var clientOptions = new RpcEndpointOptions
        {
            Transport = RpcTransport.Tcp,
            ConnectionKey = Key,
            TcpTls = serverTls?.TcpTls is null ? null : new TcpTlsOptions
            {
                RemoteCertificateValidation = serverTls.TcpTls.RemoteCertificateValidation,
            },
        };

        E2EClientHub client = await E2EClientHub.ConnectAsync("127.0.0.1", port, clientOptions);
        E2EServerHub server = await accepted.Task;
        return (client, handle, server);
    }

    [Fact]
    public async Task Tcp_transport_carries_a_roundtrip()
    {
        var (client, handle, _) = await PairAsync();
        using (client)
        using (handle)
        {
            Assert.Equal(5, await Within(client.AddAsync(2, 3)));
            Assert.Equal("echo:hello", await Within(client.EchoAsync("hello")));
            Assert.Equal("cupx2", (await Within(client.PlaceOrderAsync(new Order { Item = "cup", Quantity = 2 }))).Receipt);
        }
    }

    [Fact]
    public async Task Tcp_carries_a_large_payload()
    {
        var (client, handle, _) = await PairAsync();
        using (client)
        using (handle)
        {
            // Far above one socket buffer, below the 4MB frame ceiling: the length-prefixed stream must reassemble it.
            string big = new('x', 1_000_000);
            string echoed = await Within(client.EchoAsync(big), timeoutMs: 20_000);

            Assert.Equal(big.Length + "echo:".Length, echoed.Length);
            Assert.EndsWith("xxxxxxxxxx", echoed, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Tcp_carries_concurrent_calls_on_one_connection()
    {
        var (client, handle, _) = await PairAsync();
        using (client)
        using (handle)
        {
            Task<int>[] calls = Enumerable.Range(0, 24).Select(i => client.AddAsync(i, i)).ToArray();
            int[] results = await Within(Task.WhenAll(calls));

            Assert.Equal(Enumerable.Range(0, 24).Select(i => i * 2), results);
        }
    }

    [Fact]
    public async Task Tcp_carries_oneway_calls_and_server_initiated_callbacks()
    {
        int port = NextPort();
        string note = "tcp-note-" + Guid.NewGuid().ToString("N");
        var callback = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var serverOptions = new RpcEndpointOptions { Transport = RpcTransport.Tcp };
        await using RpcListenHandle handle = await E2EServerHub.ListenAsync(port, serverOptions, async hub =>
            callback.TrySetResult(await hub.ClientValueAsync()));

        using E2EClientHub client = await E2EClientHub.ConnectAsync("127.0.0.1", port,
            new RpcEndpointOptions { Transport = RpcTransport.Tcp });

        // Both directions over the same stream: client→server OneWay, and the server→client request it answers.
        await Within(client.NoteAsync(note));
        Assert.Equal(4242, await Within(callback.Task));
    }

    [Fact]
    public async Task Tcp_surfaces_a_handler_fault_as_a_rpc_fault()
    {
        var (client, handle, _) = await PairAsync();
        using (client)
        using (handle)
        {
            RpcFaultException fault = await Assert.ThrowsAsync<RpcFaultException>(() => Within(client.AlwaysFailsAsync()));

            Assert.Equal(RpcErrorCode.Unhandled, fault.ErrorCode);
            Assert.Contains("intentional failure", fault.Message);

            // The connection survives the fault: a failed call is not a transport failure.
            Assert.Equal(7, await Within(client.AddAsync(3, 4)));
        }
    }

    [Fact]
    public async Task Tcp_tls_roundtrip_pins_the_server_certificate()
    {
        using X509Certificate2 certificate = CreateTestCertificate();
        byte[] expected = certificate.Export(X509ContentType.Cert);

        var serverTls = new RpcEndpointOptions
        {
            TcpTls = new TcpTlsOptions { ServerCertificate = certificate },
        };
        serverTls.TcpTls!.RemoteCertificateValidation = (_, presented, _, _) =>
            presented is not null && expected.AsSpan().SequenceEqual(presented.GetRawCertData());

        var (client, handle, _) = await PairAsync(serverTls);
        using (client)
        using (handle)
        {
            Assert.Equal(9, await Within(client.AddAsync(4, 5)));
        }
    }

    [Fact]
    public async Task Tcp_tls_rejects_a_certificate_the_caller_refuses()
    {
        int port = NextPort();
        using X509Certificate2 certificate = CreateTestCertificate();

        var serverOptions = new RpcEndpointOptions
        {
            Transport = RpcTransport.Tcp,
            TcpTls = new TcpTlsOptions { ServerCertificate = certificate },
        };
        await using RpcListenHandle handle = await E2EServerHub.ListenAsync(port, serverOptions, _ => Task.CompletedTask);

        var clientOptions = new RpcEndpointOptions
        {
            Transport = RpcTransport.Tcp,
            TcpTls = new TcpTlsOptions { RemoteCertificateValidation = (_, _, _, _) => false },
            ReconnectPolicy = new ReconnectPolicy { InitialDelay = TimeSpan.FromMilliseconds(50), MaxAttempts = 2 },
        };

        // Fail-closed: a refused certificate never yields a hub (the listener only publishes post-handshake channels).
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => E2EClientHub.ConnectAsync("127.0.0.1", port, clientOptions));

        // The client dropped the connection after refusing the certificate, so the listener releases it again.
        await WaitUntilAsync(() => handle.ActiveConnectionCount == 0);
    }

    [Fact]
    public async Task Tcp_client_times_out_and_reports_a_failure_when_nothing_listens()
    {
        int silentPort = NextPort();

        var options = new RpcEndpointOptions
        {
            Transport = RpcTransport.Tcp,
            ConnectTimeoutMs = 300,
            ReconnectPolicy = new ReconnectPolicy { InitialDelay = TimeSpan.FromMilliseconds(50), MaxAttempts = 1 },
        };

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => E2EClientHub.ConnectAsync("127.0.0.1", silentPort, options));
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5),
            $"connect failure took {stopwatch.Elapsed} — ConnectTimeoutMs did not bound it.");
    }

    [Fact]
    public async Task Tcp_cancels_an_in_flight_call()
    {
        int port = NextPort();
        var serverOptions = new RpcEndpointOptions { Transport = RpcTransport.Tcp, EnableFeatureNegotiation = true };
        var clientOptions = new RpcEndpointOptions { Transport = RpcTransport.Tcp, EnableFeatureNegotiation = true };

        await using RpcListenHandle handle = await E2EServerHub.ListenAsync(port, serverOptions, _ => Task.CompletedTask);
        using E2EClientHub client = await E2EClientHub.ConnectAsync("127.0.0.1", port, clientOptions);

        // Wire cancellation needs the negotiated V2 frame; cancel is a call-level feature, not a transport one.
        await WaitUntilAsync(() => client.PeerFeatures.HasFlag(RpcPeerFeatures.Cancellation));

        using var cts = new CancellationTokenSource();
        Task<int> call = client.WaitForCancelAsync(30_000, cts.Token);
        await WaitUntilAsync(() => E2EServerHub.CancelStarted.Contains(30_000));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        await WaitUntilAsync(() => E2EServerHub.CancelObserved.Contains(30_000));
    }

    [Fact]
    public void Transport_defaults_to_rudp_and_the_option_surface_refuses_mixed_settings()
    {
        // (1) Default = today's behavior, and the RUDP bundle still describes it.
        var defaults = new RpcEndpointOptions();
        Assert.Equal(RpcTransport.Rudp, defaults.Transport);
        Assert.NotNull(defaults.ToTransportOptions());
        Assert.Equal(RpcEndpointOptions.DefaultMaxConnections, defaults.ToTransportOptions().MaxConnections);

        // (2) The RUDP bundle is not a TCP bundle, and vice versa — no silent reinterpretation of either.
        Assert.Throws<InvalidOperationException>(() => new RpcEndpointOptions { Transport = RpcTransport.Tcp }.ToTransportOptions());
        Assert.Throws<InvalidOperationException>(() => defaults.ToTcpTransportOptions());

        // (3) A TCP endpoint refuses every RUDP-only setting rather than dropping it silently.
        Assert.Throws<NotSupportedException>(() => new RpcEndpointOptions { Transport = RpcTransport.Tcp, EnableCrc32c = true }.ToTcpTransportOptions());
        Assert.Throws<NotSupportedException>(() => new RpcEndpointOptions { Transport = RpcTransport.Tcp, DisconnectTimeoutMs = 5_000 }.ToTcpTransportOptions());
        Assert.Throws<NotSupportedException>(() => new RpcEndpointOptions { Transport = RpcTransport.Tcp, SessionResume = new RpcSessionResumeOptions() }.ToTcpTransportOptions());
        Assert.Throws<NotSupportedException>(() => new RpcEndpointOptions { Transport = RpcTransport.Tcp, AllowInsecurePlaintextDefaults = false }.ToTcpTransportOptions());
        using (X509Certificate2 certificate = CreateTestCertificate())
        {
            Assert.Throws<NotSupportedException>(() => new RpcEndpointOptions
            {
                Transport = RpcTransport.Tcp,
                ServerCertificate = certificate,
            }.ToTcpTransportOptions());
        }

        // (4) ConnectionKey is the one RUDP setting that is accepted and ignored (documented) — TCP has no datagram key.
        TcpTransportOptions tcp = new RpcEndpointOptions { Transport = RpcTransport.Tcp, ConnectionKey = Key }.ToTcpTransportOptions();
        Assert.NotNull(tcp);
        Assert.True(tcp.NoDelay);
        Assert.Equal(RpcEndpointOptions.DefaultMaxConnections, tcp.MaxConnections); // the DRPC cap is carried over as-is
        // 0 means unlimited in DRPC terms; the transport rejects a 0 cap, so it must arrive as null there.
        Assert.Null(new RpcEndpointOptions { Transport = RpcTransport.Tcp, MaxConnections = 0 }.ToTcpTransportOptions().MaxConnections);
    }

    [Fact]
    public async Task A_tcp_client_cannot_reach_a_rudp_listener()
    {
        (RpcListenHandle listener, int port) = await ListenRudpAsync(Key);
        await using RpcListenHandle handle = listener;

        var tcpOptions = new RpcEndpointOptions
        {
            Transport = RpcTransport.Tcp,
            ReconnectPolicy = new ReconnectPolicy { InitialDelay = TimeSpan.FromMilliseconds(50), MaxAttempts = 1 },
        };

        // Mismatched transports fail closed instead of hanging: the RPC handshake never runs on the wrong wire.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => E2EClientHub.ConnectAsync("127.0.0.1", port, tcpOptions));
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
