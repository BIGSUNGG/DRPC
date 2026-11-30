using System.Reflection;
using Communication.Shared.Streaming;
using DRPC.Shared.Network;
using Xunit;

namespace DRPC.Shared.Tests;

/// <summary>
/// F07c — the two serving gates in <see cref="HubBase"/>, tested directly.
/// </summary>
/// <remarks>
/// No generated stub can reach these gates with the feature bit absent: both ends take their local stream bit from the
/// same <c>RpcEndpointOptions.Streams</c> switch that gives them the channel, so a stub that can open a stream always
/// advertises it, and a stub that cannot is refused by the opening side first. The gate's real input is a peer that never
/// negotiated at all — an unnegotiated third-party implementation — which the public client API cannot imitate. Hence the
/// reflection call: it is the only seam that reaches the gate without adding production API for a test.
/// </remarks>
public class StreamServingGateTests
{
    const string DownloadRoute = "drpc/stream/1";
    const string UploadRoute = "drpc/stream/2";

    [Fact]
    public async Task Download_stream_open_without_negotiation_is_reset_without_reading_the_request()
    {
        var hub = new TestHub(new FakeSession());
        hub.AttachEndpointOptions(new RpcEndpointOptions()); // negotiation off: no bit can ever arrive

        var stream = new RecordingStreamHandle(DownloadRoute, RequestFrame(methodId: 0, callId: 1));

        await InvokeServingAsync(hub, "ServeDownloadStreamAsync", stream);

        Assert.True(stream.Aborted, "the unnegotiated download stream was not reset.");
        // The gate decides before the stream is read at all: a frame read here would mean the request reached a handler
        // the peer never agreed to reach.
        Assert.Equal(0, stream.Reads);
        Assert.Equal(0, stream.WriteCount);
    }

    [Fact]
    public async Task Upload_stream_open_without_negotiation_is_reset_without_reading_the_request()
    {
        var hub = new TestHub(new FakeSession());
        hub.AttachEndpointOptions(new RpcEndpointOptions());

        var stream = new RecordingStreamHandle(UploadRoute, RequestFrame(methodId: 5, callId: 2));

        await InvokeServingAsync(hub, "ServeUploadStreamAsync", stream);

        Assert.True(stream.Aborted, "the unnegotiated upload stream was not reset.");
        Assert.Equal(0, stream.Reads);
        Assert.Equal(0, stream.WriteCount);
    }

    [Fact]
    public async Task Download_stream_open_while_the_peer_hello_is_pending_waits_instead_of_aborting()
    {
        // The F1 shape without a network: negotiation is enabled but no hello has been processed, so the bit is unknown.
        // The wait is bounded by RpcTimeout, so the gate must give up and reset — never serve and never hang.
        var hub = new TestHub(new FakeSession());
        hub.AttachEndpointOptions(new RpcEndpointOptions { EnableFeatureNegotiation = true });
        // The bound the gate uses is the endpoint timeout, so the test sets it instead of waiting the 30s default.
        hub.RpcTimeout = TimeSpan.FromMilliseconds(150);
        hub.PublishContractForTest("A");

        var stream = new RecordingStreamHandle(DownloadRoute, RequestFrame(methodId: 0, callId: 3));
        Task serving = InvokeServingAsync(hub, "ServeDownloadStreamAsync", stream);

        // Not decided immediately: a gate that refuses at once is the F1 bug (it aborts a peer whose hello is queued).
        await Task.Delay(50);
        Assert.False(stream.Aborted);
        Assert.Equal(0, stream.Reads);

        await serving.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(stream.Aborted, "the gate never gave up on a peer that did not answer its hello.");
        Assert.Equal(0, stream.Reads);
        Assert.Equal(0, stream.WriteCount);
    }

    static Task InvokeServingAsync(HubBase hub, string method, IStreamHandle stream)
    {
        MethodInfo serving = typeof(HubBase).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"{method} not found on {nameof(HubBase)}: the serving gate moved.");
        return (Task)serving.Invoke(hub, new object[] { stream })!;
    }

    /// <summary>The 5-byte header plus payload of an RPC stream request frame: opening a stream starts with one of these.</summary>
    static byte[] RequestFrame(int methodId, long callId)
    {
        byte[] payload = new byte[12];
        BitConverter.TryWriteBytes(payload.AsSpan(0, 4), methodId);
        BitConverter.TryWriteBytes(payload.AsSpan(4, 8), callId);

        byte[] frame = new byte[5 + payload.Length];
        frame[0] = 1; // TagRequest
        BitConverter.TryWriteBytes(frame.AsSpan(1, 4), payload.Length);
        payload.CopyTo(frame.AsSpan(5));
        return frame;
    }

    /// <summary>A stream the serving code can read but that answers instead of a real peer: it records what was done.</summary>
    sealed class RecordingStreamHandle : IStreamHandle
    {
        readonly byte[] _request;
        int _offset;
        int _aborted;

        public RecordingStreamHandle(string route, byte[] request)
        {
            Route = route;
            _request = request;
        }

        public int StreamId => 1;

        public string Route { get; }

        public bool IsOpen => Volatile.Read(ref _aborted) == 0;

        public bool Aborted => Volatile.Read(ref _aborted) != 0;

        public int Reads { get; private set; }

        public int WriteCount { get; private set; }

        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reads++;
            int copied = Math.Min(buffer.Length, _request.Length - _offset);
            _request.AsSpan(_offset, copied).CopyTo(buffer.Span);
            _offset += copied;
            // 0 after the request: the peer completed its send direction, so the serving code must stop reading.
            return new ValueTask<int>(copied);
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteCount++;
            return default;
        }

        public Task CompleteAsync() => Task.CompletedTask;

        public void Abort() => Volatile.Write(ref _aborted, 1);

        public void Dispose() => Volatile.Write(ref _aborted, 1);
    }
}
