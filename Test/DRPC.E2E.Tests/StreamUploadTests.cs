using System.Net;
using Communication.Shared.Streaming;
using DRPC.Client.Network;
using DRPC.Shared.Message;
using DRPC.Shared.Network;
using DRPC.Shared;
using Xunit;

namespace DRPC.E2E.Tests;

/// <summary>
/// F07b (3.11.0) — client→server upload streams over the DS_Communication 3.2.2 stream channel. A hub method takes
/// <c>IAsyncEnumerable&lt;T&gt;</c>, the caller's elements travel one frame each on the same transport stream as the
/// request, and the method's ordinary return payload is the answer. No new flow control: the channel's credit window
/// is what stalls a fast producer.
/// </summary>
public class StreamUploadTests
{
    const string Key = "e2e-key";

    static int NextPort()
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    static RpcEndpointOptions TcpOptions(StreamOptions? streams, bool negotiate = true) => new()
    {
        Transport = RpcTransport.Tcp,
        ConnectionKey = Key,
        EnableFeatureNegotiation = negotiate,
        Streams = streams,
    };

    static async Task<(StreamClientHub Client, RpcListenHandle Handle, StreamServerHub Server)> PairAsync(
        StreamOptions? streams,
        bool negotiate = true,
        bool clientStreams = true,
        bool serverStreams = true)
    {
        int port = NextPort();
        var accepted = new TaskCompletionSource<StreamServerHub>(TaskCreationOptions.RunContinuationsAsynchronously);

        RpcListenHandle handle = await StreamServerHub.ListenAsync(port, TcpOptions(serverStreams ? streams : null, negotiate), hub =>
        {
            accepted.TrySetResult(hub);
            return Task.CompletedTask;
        });

        try
        {
            StreamClientHub client = await StreamClientHub.ConnectAsync(
                "127.0.0.1", port, TcpOptions(clientStreams ? streams : null, negotiate));
            return (client, handle, await accepted.Task);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 30_000)
    {
        using var timeout = new CancellationTokenSource(timeoutMs);
        while (!condition())
        {
            if (timeout.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out waiting for {what}.");
            }

            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    static async IAsyncEnumerable<int> Numbers(
        int count,
        Action<int>? produced = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        for (int i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            produced?.Invoke(i);
            yield return i;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    static async IAsyncEnumerable<int> EndlessNumbers(
        Action<int> produced,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        for (int i = 0; ; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            produced(i);
            yield return i;
            await Task.Delay(5, cancellationToken).ConfigureAwait(false);
        }
    }

    static async IAsyncEnumerable<byte[]> Chunks(
        int count,
        int chunkSize,
        Action produced,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        byte[] chunk = new byte[chunkSize];
        for (int i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            chunk[0] = (byte)i;
            produced();
            yield return chunk;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    [Fact]
    public async Task Upload_stream_carries_every_element_and_answers()
    {
        var (client, handle, server) = await PairAsync(new StreamOptions());
        using (client)
        using (handle)
        {
            using var cancellation = new CancellationTokenSource(30_000);
            int last = -1;
            int sum = await client.SumAsync(Numbers(2_000, i => last = i, cancellation.Token), cancellation.Token);

            // Order is wire order, so the last element the caller produced is also the last one consumed.
            Assert.Equal(1_999, last);
            Assert.Equal(1_999 * 2_000 / 2, sum);
            Assert.Equal(2_000, server.Consumed);
            Assert.True(server.UploadEnded);
        }
    }

    [Fact]
    public async Task Upload_stream_backpressure_throttles_a_fast_producer()
    {
        // The caller declares 32KB elements against the handler's 64KB window, and the handler stalls after its first
        // element: without a window the producer would push all 64 elements into buffers.
        var (client, handle, server) = await PairAsync(new StreamOptions { InitialWindowBytes = 64 * 1024 });
        using (client)
        using (handle)
        {
            using var cancellation = new CancellationTokenSource(60_000);
            int produced = 0;
            Task<int> call = client.CountChunksAsync(
                Chunks(64, 32 * 1024, () => Interlocked.Increment(ref produced), cancellation.Token), cancellation.Token);

            await WaitUntilAsync(() => server.Consumed >= 1, "the handler to take its first element");
            await Task.Delay(100); // inside the handler's 150ms stall
            int producedWhileStalled = Volatile.Read(ref produced);

            Assert.True(
                producedWhileStalled <= 8,
                $"the producer ran {producedWhileStalled} elements into a stalled consumer on a 64KB window.");
            Assert.Equal(64 * 32 * 1024, await call);
            Assert.Equal(64, server.Consumed);
        }
    }

    [Fact]
    public async Task Upload_stream_cancellation_ends_the_handler_enumeration()
    {
        var (client, handle, server) = await PairAsync(new StreamOptions());
        using (client)
        using (handle)
        {
            using var cancellation = new CancellationTokenSource(30_000);
            int produced = 0;
            Task<int> call = client.SumAsync(
                EndlessNumbers(_ => Interlocked.Increment(ref produced), cancellation.Token), cancellation.Token);

            await WaitUntilAsync(() => server.Consumed >= 5, "the handler to consume a few elements");
            await cancellation.CancelAsync();

            // The caller sees its own cancellation, not the reset it caused.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

            // The reset reaches the handler as the end of its enumeration.
            await WaitUntilAsync(() => server.UploadEnded, "the handler's enumeration to end");
            int atCancel = Volatile.Read(ref produced);
            await Task.Delay(200);
            Assert.True(
                Volatile.Read(ref produced) - atCancel <= 2,
                "the producer kept running after the caller cancelled.");
        }
    }

    [Fact]
    public async Task Listener_drain_does_not_return_true_while_an_upload_stream_is_in_progress()
    {
        var (client, handle, server) = await PairAsync(new StreamOptions());
        using (client)
        using (handle)
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            Task<int> call = client.SumAsync(
                EndlessNumbers(_ => { }, cancellation.Token), cancellation.Token);

            await WaitUntilAsync(() => server.Consumed >= 5, "the handler to consume a few elements");

            // The upload is being served: a drain must not report success while its handler is still pulling elements.
            Assert.False(await handle.DrainAsync(TimeSpan.FromMilliseconds(300)));

            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

            // Ending the stream releases its in-flight count, so the same latch now drains to true (no leaked count).
            Assert.True(await handle.DrainAsync(TimeSpan.FromSeconds(15)));
        }
    }

    [Fact]
    public async Task Upload_stream_fault_reaches_the_caller()
    {
        var (client, handle, server) = await PairAsync(new StreamOptions());
        using (client)
        using (handle)
        {
            using var cancellation = new CancellationTokenSource(30_000);
            RpcFaultException fault = await Assert.ThrowsAsync<RpcFaultException>(
                () => client.FailIngestAfterAsync(Numbers(200), 5, cancellation.Token));

            Assert.Equal(RpcErrorCode.Unhandled, fault.ErrorCode);
            Assert.Contains("intentional upload failure", fault.Message, StringComparison.Ordinal);
            Assert.True(server.UploadEnded);
        }
    }

    [Fact]
    public async Task Upload_stream_handler_that_stops_early_fails_the_caller_write()
    {
        // The handler answers after one element and the caller is still producing: the runtime resets the stream, so the
        // next element write fails instead of the caller believing it uploaded everything.
        var (client, handle, server) = await PairAsync(new StreamOptions());
        using (client)
        using (handle)
        {
            using var cancellation = new CancellationTokenSource(30_000);
            RpcFaultException fault = await Assert.ThrowsAsync<RpcFaultException>(
                () => client.FirstOnlyAsync(EndlessNumbers(_ => { }, cancellation.Token), cancellation.Token));

            Assert.Equal(RpcErrorCode.SessionLost, fault.ErrorCode);
            Assert.Contains("reset", fault.Message, StringComparison.Ordinal);
            Assert.Equal(1, server.Consumed);
        }
    }

    [Fact]
    public async Task Upload_stream_is_refused_when_the_stream_channel_is_not_configured()
    {
        // Default endpoint options: no Streams, so the upload bit is absent and nothing on the wire changes.
        var (client, handle, server) = await PairAsync(streams: null);
        using (client)
        using (handle)
        {
            Assert.Equal(RpcPeerFeatures.None, client.PeerFeatures & RpcPeerFeatures.UploadStreams);
            Assert.Equal(43, await client.ScalarAsync(42));

            NotSupportedException error = await Assert.ThrowsAsync<NotSupportedException>(
                () => client.SumAsync(Numbers(1)));

            Assert.Contains("RpcEndpointOptions.Streams", error.Message, StringComparison.Ordinal);
            Assert.Equal(0, server.Consumed);
        }
    }

    [Fact]
    public async Task Upload_stream_advertises_the_feature_bit_only_when_configured()
    {
        var (client, handle, server) = await PairAsync(new StreamOptions());
        using (client)
        using (handle)
        {
            // PeerFeatures is 0 until the hello-ack lands: asserting it straight after connect is a race, not a check.
            await StreamTestWait.UntilAsync(
                () => (client.PeerFeatures & RpcPeerFeatures.UploadStreams) != 0, "the client's negotiated upload bit");
            await StreamTestWait.UntilAsync(
                () => (server.PeerFeatures & RpcPeerFeatures.UploadStreams) != 0, "the server's negotiated upload bit");
            Assert.Equal(3, await client.SumAsync(Numbers(3)));
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Upload_stream_answers_or_refuses_every_stream_capability_combination(bool clientStreams, bool serverStreams)
    {
        // F07c: same matrix as the download side — the intersection decides, and the call must not race the hello.
        var (client, handle, server) = await PairAsync(
            new StreamOptions(), clientStreams: clientStreams, serverStreams: serverStreams);
        using (client)
        using (handle)
        {
            if (clientStreams && serverStreams)
            {
                await StreamTestWait.UntilAsync(
                    () => (client.PeerFeatures & RpcPeerFeatures.UploadStreams) != 0, "the negotiated upload bit");
                Assert.Equal(3, await client.SumAsync(Numbers(3)));
            }
            else
            {
                await Assert.ThrowsAsync<NotSupportedException>(() => client.SumAsync(Numbers(1)));

                // The refusal is local, so no stream frame reached the peer and nothing was consumed.
                Assert.Equal(0, server.Consumed);
            }

            // Either way the connection itself is untouched: ordinary calls keep answering.
            Assert.Equal(43, await client.ScalarAsync(42));
        }
    }

    [Fact]
    public async Task Upload_stream_rollback_probe_peer_without_streams_fails_fast()
    {
        // Rolling ONE end back (server keeps Streams, client drops it) must not half-work: the negotiated bit is the
        // intersection, so the upload fails before any element is written while ordinary calls still answer.
        var (client, handle, server) = await PairAsync(new StreamOptions(), clientStreams: false);
        using (client)
        using (handle)
        {
            Assert.Equal(RpcPeerFeatures.None, client.PeerFeatures & RpcPeerFeatures.UploadStreams);
            Assert.Equal(43, await client.ScalarAsync(42));
            await Assert.ThrowsAsync<NotSupportedException>(() => client.SumAsync(Numbers(1)));
            Assert.Equal(0, server.Consumed);
        }
    }
}
