using System.Net;
using Communication.Shared.Streaming;
using DRPC.Client.Network;
using DRPC.Shared.Message;
using DRPC.Shared.Network;
using DRPC.Shared;
using Xunit;

namespace DRPC.E2E.Tests;

/// <summary>
/// F07a (3.11.0) — server→client download streams over the DS_Communication 3.2.2 stream channel. A hub procedure
/// returns <c>IAsyncEnumerable&lt;T&gt;</c>, the client enumerates it, and nothing new travels on the wire: the request
/// header and the elements share one transport stream, so the elements are MessageProtocol payloads and the flow
/// control is the channel's credit window.
/// </summary>
public class StreamDownloadTests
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

    static async Task<List<T>> CollectAsync<T>(IAsyncEnumerable<T> source, int timeoutMs = 30_000)
    {
        // A hung enumeration must fail the test instead of blocking the run.
        using var timeout = new CancellationTokenSource(timeoutMs);
        List<T> items = new();
        await foreach (T item in source.WithCancellation(timeout.Token))
        {
            items.Add(item);
        }

        return items;
    }

    [Fact]
    public async Task Download_stream_carries_every_element_in_order()
    {
        var (client, handle, server) = await PairAsync(new StreamOptions());
        using (client)
        using (handle)
        {
            List<int> received = await CollectAsync(client.CountAsync(2_000));

            Assert.Equal(2_000, received.Count);
            Assert.Equal(0, received[0]);
            Assert.Equal(1_999, received[^1]);
            Assert.Equal(2_000, server.Produced);
        }
    }

    [Fact]
    public async Task Download_stream_carries_one_large_element()
    {
        var (client, handle, _) = await PairAsync(new StreamOptions());
        using (client)
        using (handle)
        {
            // Above one socket buffer and above the channel's 64KB chunk size, below the 4MB element ceiling: the
            // element is one frame the transport splits and reassembles.
            const int size = 2 * 1024 * 1024;
            List<byte[]> chunks = await CollectAsync(client.ChunksAsync(1, size), timeoutMs: 60_000);

            Assert.Single(chunks);
            Assert.Equal(size, chunks[0].Length);
            Assert.Equal(0, chunks[0][0]);
            Assert.Equal(255, chunks[0][size - 1]);
        }
    }

    [Fact]
    public async Task Download_stream_carries_many_elements_across_one_window()
    {
        var (client, handle, server) = await PairAsync(new StreamOptions());
        using (client)
        using (handle)
        {
            // 200 × 32KB = 6.4MB, well past the 256KB receive window: the consumer's reads are what release credit.
            List<byte[]> chunks = await CollectAsync(client.ChunksAsync(200, 32 * 1024));

            Assert.Equal(200, chunks.Count);
            Assert.All(chunks, chunk => Assert.Equal(32 * 1024, chunk.Length));
            Assert.Equal(199, chunks[199][0]);
            Assert.Equal(200, server.Produced);
        }
    }

    [Fact]
    public async Task Download_stream_backpressure_throttles_a_fast_producer()
    {
        // A 64KB window against 64KB elements leaves the producer one element of room, so a slow consumer has to be
        // able to hold it at single digits out of 80.
        var (client, handle, server) = await PairAsync(new StreamOptions { InitialWindowBytes = 64 * 1024 });
        using (client)
        using (handle)
        {
            int read = 0;
            int producedWhileStalled = 0;
            await foreach (byte[] chunk in client.ChunksAsync(80, 64 * 1024))
            {
                Assert.Equal(64 * 1024, chunk.Length);
                if (++read == 4)
                {
                    // Stop reading: without flow control the producer would run all 80 elements into buffers.
                    await Task.Delay(300);
                    producedWhileStalled = server.Produced;
                }
            }

            Assert.Equal(80, read);
            Assert.True(producedWhileStalled < 80, $"the producer was not throttled: {producedWhileStalled}/80 elements produced while the consumer had read {read}.");
            Assert.True(producedWhileStalled <= 8, $"the producer ran {producedWhileStalled} elements ahead of a stalled consumer on a 64KB window.");
        }
    }

    [Fact]
    public async Task Listener_drain_waits_for_an_inflight_download_stream_to_finish()
    {
        // A 64KB window against 64KB elements stalls the producer as soon as the consumer stops, so the drain below
        // starts while the stream is still being served instead of racing a producer that already finished.
        var (client, handle, server) = await PairAsync(new StreamOptions { InitialWindowBytes = 64 * 1024 });
        using (client)
        using (handle)
        {
            int read = 0;
            Task<bool> drain = Task.FromResult(false);
            bool completedWhileStreaming = true;
            await foreach (byte[] chunk in client.ChunksAsync(80, 64 * 1024))
            {
                Assert.Equal(64 * 1024, chunk.Length);
                if (++read != 4)
                {
                    continue;
                }

                // Stop reading: the serving loop is blocked on the credit window, so it is in flight right now.
                drain = handle.DrainAsync(TimeSpan.FromSeconds(30));
                await Task.Delay(300);
                completedWhileStreaming = drain.IsCompleted;
            }

            Assert.False(completedWhileStreaming, "DrainAsync reported success while a download stream was still in flight.");
            Assert.True(await drain.WaitAsync(TimeSpan.FromSeconds(15)), "the drain did not complete after the stream finished.");
            Assert.Equal(80, read);
            Assert.Equal(80, server.Produced);
        }
    }

    [Fact]
    public async Task Download_stream_fault_reaches_the_consumer_after_the_delivered_elements()
    {
        var (client, handle, _) = await PairAsync(new StreamOptions());
        using (client)
        using (handle)
        {
            List<int> received = new();
            RpcFaultException fault = await Assert.ThrowsAsync<RpcFaultException>(async () =>
            {
                await foreach (int value in client.FailAfterAsync(5))
                {
                    received.Add(value);
                }
            });

            // Elements already delivered stay delivered: the fault ends the enumeration, it does not discard it.
            Assert.Equal(new[] { 0, 1, 2, 3, 4 }, received);
            Assert.Equal(RpcErrorCode.Unhandled, fault.ErrorCode);
            Assert.Contains("intentional stream failure", fault.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Download_stream_cancellation_stops_the_producer()
    {
        var (client, handle, server) = await PairAsync(new StreamOptions());
        using (client)
        using (handle)
        {
            using var cancellation = new CancellationTokenSource();
            int received = 0;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await foreach (int value in client.EndlessAsync(cancellation.Token))
                {
                    if (++received == 3)
                    {
                        await cancellation.CancelAsync();
                    }
                }
            });

            int atCancel = server.Produced;
            await Task.Delay(300);
            int afterCancel = server.Produced;

            Assert.Equal(3, received);
            // Endless yields every 5ms, so a producer that kept running would add ~60 elements in 300ms.
            Assert.True(afterCancel - atCancel <= 2, $"the producer kept running after the consumer cancelled: {atCancel} → {afterCancel} elements.");
        }
    }

    [Fact]
    public async Task Download_stream_is_refused_when_the_stream_channel_is_not_configured()
    {
        // Default endpoint options: no Streams, so no stream bit is advertised and nothing on the wire changes.
        var (client, handle, server) = await PairAsync(streams: null);
        using (client)
        using (handle)
        {
            Assert.Equal(RpcPeerFeatures.None, client.PeerFeatures & RpcPeerFeatures.DownloadStreams);
            Assert.Equal(3, await client.ScalarAsync(2));

            NotSupportedException error = await Assert.ThrowsAsync<NotSupportedException>(async () =>
            {
                await foreach (int _ in client.CountAsync(1))
                {
                }
            });

            Assert.Contains("RpcEndpointOptions.Streams", error.Message, StringComparison.Ordinal);
            Assert.Equal(0, server.Produced);
        }
    }

    [Fact]
    public async Task Download_stream_rollback_probe_peer_without_streams_fails_fast()
    {
        // Rolling ONE end back (server keeps Streams, client drops it) must not half-work: the negotiated bit is the
        // intersection, so the call fails before any frame is written while ordinary calls still answer.
        var (client, handle, server) = await PairAsync(new StreamOptions(), clientStreams: false);
        using (client)
        using (handle)
        {
            Assert.Equal(RpcPeerFeatures.None, client.PeerFeatures & RpcPeerFeatures.DownloadStreams);
            Assert.Equal(43, await client.ScalarAsync(42));
            await Assert.ThrowsAsync<NotSupportedException>(async () =>
            {
                await foreach (int _ in client.CountAsync(1))
                {
                }
            });

            Assert.Equal(0, server.Produced);
        }
    }

    [Fact]
    public async Task Download_stream_advertises_the_feature_bit_only_when_configured()
    {
        var (client, handle, server) = await PairAsync(new StreamOptions());
        using (client)
        using (handle)
        {
            // PeerFeatures is 0 until the hello-ack lands: asserting it straight after connect is a race, not a check.
            await StreamTestWait.UntilAsync(
                () => (client.PeerFeatures & RpcPeerFeatures.DownloadStreams) != 0, "the client's negotiated download bit");
            await StreamTestWait.UntilAsync(
                () => (server.PeerFeatures & RpcPeerFeatures.DownloadStreams) != 0, "the server's negotiated download bit");
            Assert.Equal(7, (await CollectAsync(client.CountAsync(7))).Count);
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Download_stream_answers_or_refuses_every_stream_capability_combination(bool clientStreams, bool serverStreams)
    {
        // F07c: the negotiated bit is the intersection, and a stream call made right after connect races the hello — the
        // combination that used to be missing (client only) is exactly the one that aborted a healthy connection.
        var (client, handle, server) = await PairAsync(
            new StreamOptions(), clientStreams: clientStreams, serverStreams: serverStreams);
        using (client)
        using (handle)
        {
            if (clientStreams && serverStreams)
            {
                await StreamTestWait.UntilAsync(
                    () => (client.PeerFeatures & RpcPeerFeatures.DownloadStreams) != 0, "the negotiated download bit");
                Assert.Equal(3, (await CollectAsync(client.CountAsync(3))).Count);
            }
            else
            {
                await Assert.ThrowsAsync<NotSupportedException>(async () =>
                {
                    await foreach (int _ in client.CountAsync(1))
                    {
                    }
                });

                // The refusal is local, so no stream frame reached the peer and no handler produced anything.
                Assert.Equal(0, server.Produced);
            }

            // Either way the connection itself is untouched: ordinary calls keep answering.
            Assert.Equal(43, await client.ScalarAsync(42));
        }
    }

    [Fact]
    public async Task Download_stream_cancellation_tells_the_handler_before_disposing_it()
    {
        var (client, handle, server) = await PairAsync(new StreamOptions());
        using (client)
        using (handle)
        {
            using var cancellation = new CancellationTokenSource();
            int received = 0;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await foreach (int value in client.EndlessAsync(cancellation.Token))
                {
                    if (++received == 3)
                    {
                        await cancellation.CancelAsync();
                    }
                }
            });

            await StreamTestWait.UntilAsync(() => server.HandlerEnded, "the producer's enumerator to be disposed");
            // Disposal without a cancelled token is the handler being abandoned mid-call: it cannot distinguish a hung
            // peer from a consumer that walked away.
            Assert.True(server.HandlerTokenCancelled, "the runtime disposed the producer without cancelling the call token.");
        }
    }

    [Fact]
    public async Task Streams_on_the_rudp_transport_are_refused()
    {
        // The stream channel needs a byte-stream transport: a download stream's request header and its elements share
        // one ordered stream, which a message-oriented channel cannot carry without changing every message's bytes.
        RpcEndpointOptions options = TcpOptions(new StreamOptions());
        options.Transport = RpcTransport.Rudp;

        NotSupportedException error = await Assert.ThrowsAsync<NotSupportedException>(
            () => StreamClientHub.ConnectAsync("127.0.0.1", 12345, options));

        Assert.Contains("TCP-only", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Streams_without_feature_negotiation_are_rejected()
    {
        // The stream is gated on a negotiated feature bit, so an endpoint that cannot negotiate cannot enable it.
        RpcEndpointOptions options = TcpOptions(new StreamOptions(), negotiate: false);

        await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => StreamServerHub.ListenAsync(NextPort(), options, _ => Task.CompletedTask));
    }
}
