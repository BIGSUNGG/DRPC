using System.Buffers;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Communication.Shared.Channels;
using Communication.Shared.Connection;
using Communication.Shared.Sessions;
using DRPC.Shared.Message;
using DRPC.Shared.Network;
using MessageProtocol.Serialize;

namespace DRPC.Benchmarks;

/// <summary>
/// HubBase hot-path benchmarks — a loopback memory session measures the runtime only (dispatch and pending-call
/// completion, excluding serialization).
/// Baseline: Document/03-Reference/Performance.md.
/// </summary>
[MemoryDiagnoser]
public class HubBenchmarks
{
    readonly byte[] _payload = { 1, 2, 3 };
    readonly byte[] _response = { 1, 2, 3 };
    BenchSession _session = null!;
    BenchHub _hub = null!;
    BenchHub _cappedHub = null!;
    BenchSession _dispatchSession = null!;
    BenchHub _dispatchHub = null!;
    ProcedureCallRequestMessage _inboundRequest = null!;
    TaskCompletionSource _responseArrived = null!;
    Action<object> _captureResponse = null!;

    [GlobalSetup]
    public void Setup()
    {
        _session = new BenchSession();
        _hub = CreateLoopbackHub(_session, maxPendingCalls: 0);

        // Second hub with the production pending cap armed (Document/04-Guides/Production-Hardening.md recommends 256) —
        // the send path then runs the pending-cap check on every call, which used to scan the whole wait table.
        _cappedHub = CreateLoopbackHub(new BenchSession(), maxPendingCalls: 256);

        // Incoming-dispatch harness, built once. The request message, the response-capture route and its completion
        // signal used to be created per operation inside the measured region; a dedicated session also keeps the
        // loopback wiring of the other benchmarks untouched (no route swapping in the measured region).
        _responseArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _captureResponse = m =>
        {
            if (m is ProcedureCallResponseMessage)
            {
                _responseArrived.TrySetResult();
            }
        };
        _inboundRequest = new ProcedureCallRequestMessage(1u, 1, _payload);
        _dispatchSession = new BenchSession();
        _dispatchHub = CreateLoopbackHub(_dispatchSession, maxPendingCalls: 0);
        _dispatchSession.Route = _captureResponse;
    }

    /// <summary>
    /// Builds a hub wired to a loopback session: a sent request is bounced straight back as its response
    /// (excludes transport-stack cost). Built once in setup so construction is not part of the measurement.
    /// </summary>
    BenchHub CreateLoopbackHub(BenchSession session, int maxPendingCalls)
    {
        var hub = new BenchHub(_ => session) { MaxPendingCalls = maxPendingCalls };
        session.Route = m =>
        {
            if (m is ProcedureCallRequestMessage { CallId: not 0 } request)
            {
                hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(request.CallId, _response));
            }
        };
        hub.RegisterAction(1, _ => Task.FromResult(_response));
        return hub;
    }

    [Benchmark(Description = "Outgoing roundtrip (loopback session)")]
    public async Task<byte[]> OutgoingRoundtrip()
        => await _hub.Roundtrip(1, _payload);

    [Benchmark(Description = "Outgoing roundtrip (pending cap 256)")]
    public async Task<byte[]> OutgoingRoundtripAtPendingCap()
        => await _cappedHub.Roundtrip(1, _payload);

    /// <summary>
    /// Incoming dispatch — request → registered implementation → response send, all synchronous on this thread with the
    /// loopback session.
    /// </summary>
    /// <remarks>
    /// 하네스 할당 제거(측정 대상만 남김): the request message, the response-capture route and its signal are setup fields, so the
    /// measured operation holds only the dispatch path.
    /// </remarks>
    [Benchmark(Description = "Incoming dispatch (request→impl→response)")]
    public Task IncomingDispatch()
    {
        _dispatchHub.OnReceiveRPCRequestMessage(_inboundRequest);

        // The loopback session sends the response inside the dispatch call, so the capture has already run when the
        // dispatch returns; the signal is handed to the runner as the awaited task shape (a completed task — no wait).
        return _responseArrived.Task;
    }

    [Benchmark(Description = "One-way send (CallId 0)")]
    public Task OneWaySend()
        => _hub.OneWay(2, _payload);

    [Benchmark(Description = "Converter serialize (RPC request)")]
    public long ConverterSerialize()
    {
        var writer = new ArrayBufferWriter<byte>();
        HubSessionFactory.Converter.Serialize(new ProcedureCallRequestMessage(1u, 1, _payload), writer);
        return writer.WrittenCount;
    }
}

/// <summary>Exposes HubBase's protected surface (benchmark-only).</summary>
sealed class BenchHub : HubBase
{
    public BenchHub(Func<HubBase, ISession> sessionFactory)
        : base(sessionFactory)
    {
    }

    /// <summary>Roundtrip call entry point — the loopback session completes the response immediately.</summary>
    public Task<byte[]> Roundtrip(int methodId, byte[] payload)
        => RequestRPC(methodId, payload, RpcDeliveryMode.ReliableOrdered);

    public Task OneWay(int methodId, byte[] payload)
        => SendRPC(methodId, payload, RpcDeliveryMode.ReliableOrdered);

    /// <summary>Roundtrip variant that carries a cancellation token (the registration path of the send).</summary>
    public Task<byte[]> Roundtrip(int methodId, byte[] payload, CancellationToken cancellationToken)
        => RequestRPC(methodId, payload, RpcDeliveryMode.ReliableOrdered, cancellationToken);

    public void RegisterAction(int methodId, Func<byte[], Task<byte[]>> action)
        => MethodCallActions[methodId] = action;
}

/// <summary>Memory session that forwards sends to a routing callback (zero transport-stack cost).</summary>
sealed class BenchSession : ISession
{
    public Action<object>? Route { get; set; }

    public Task SendAsync(object message) => SendAsync(message, null);

    public Task SendAsync(object message, SendOptions? options)
    {
        Route?.Invoke(message);
        return Task.CompletedTask;
    }

    public Task SendAndFlushAsync(object message, SendOptions? options = null,
        System.Threading.CancellationToken cancellationToken = default)
        => SendAsync(message, options);

    public void Disconnect()
        => Disconnected?.Invoke(this, new DisconnectedEventArgs(DisconnectReason.Local));

    public bool IsConnected() => true;

    public event EventHandler<DisconnectedEventArgs>? Disconnected;

    public void Dispose() { }
}

/// <summary>Wires a loopback route on a memory session: a sent request is bounced straight back as its own response.</summary>
static class BenchLoopback
{
    public static void RouteRequestsBack(BenchSession session, BenchHub hub, byte[] response)
        => session.Route = message =>
        {
            if (message is ProcedureCallRequestMessage { CallId: not 0 } request)
            {
                hub.OnReceiveRPCResponseMessage(new ProcedureCallResponseMessage(request.CallId, response));
            }
        };
}

/// <summary>
/// Generated-stub payload path — every call builds its payload the way a generated stub does (one
/// <see cref="MessageBufferWriter"/> per call plus a single <c>ToArray</c> copy) and then sends it, so the payload
/// construction, the send, and the wait are all in the measurement. The three sizes cover the pooled boundary:
/// 3 B (tiny), 1 KB (small object heap), 100 KB (above the 85 KB LOH threshold — the buffer and its copy land on the
/// large object heap).
/// </summary>
[MemoryDiagnoser]
public class GeneratedStubPayloadBenchmarks
{
    readonly byte[] _response = { 1, 2, 3 };
    byte[] _source = null!;
    BenchSession _session = null!;
    BenchHub _hub = null!;

    [Params(3, 1024, 102_400)]
    public int PayloadSize { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _source = new byte[PayloadSize];
        _session = new BenchSession();
        _hub = new BenchHub(_ => _session);
        BenchLoopback.RouteRequestsBack(_session, _hub, _response);
    }

    [Benchmark(Description = "Generated stub payload → roundtrip")]
    public Task<byte[]> Roundtrip() => _hub.Roundtrip(1, CreateStubPayload(_source));

    [Benchmark(Description = "Generated stub payload → one-way send")]
    public Task OneWay() => _hub.OneWay(2, CreateStubPayload(_source));

    /// <summary>Same shape as the generated stub payload helper: <c>MessageBufferWriter.Create(64)</c>, write, <c>ToArray</c>, dispose.</summary>
    static byte[] CreateStubPayload(byte[] source)
    {
        var buffer = MessageBufferWriter.Create(64);
        try
        {
            buffer.WriteBytes(source);
            return buffer.ToArray();
        }
        finally
        {
            buffer.Dispose();
        }
    }
}

/// <summary>
/// Cancel-token roundtrip — the same loopback roundtrip with <see cref="CancellationToken.None"/> and with a live
/// token from a reused source, isolating the per-call registration/dispose cost that a cancellable wait adds
/// (the source is never cancelled, so the call still completes through the response).
/// </summary>
[MemoryDiagnoser]
public class CancelTokenRoundtripBenchmarks
{
    readonly byte[] _payload = { 1, 2, 3 };
    readonly byte[] _response = { 1, 2, 3 };
    BenchSession _session = null!;
    BenchHub _hub = null!;
    CancellationTokenSource _cancellation = null!;

    [Params(false, true)]
    public bool WithCancellation { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _cancellation = new CancellationTokenSource();
        _session = new BenchSession();
        _hub = new BenchHub(_ => _session);
        BenchLoopback.RouteRequestsBack(_session, _hub, _response);
    }

    [GlobalCleanup]
    public void Cleanup() => _cancellation.Dispose();

    [Benchmark(Description = "Roundtrip (cancel token: none / live)")]
    public Task<byte[]> Roundtrip()
        => _hub.Roundtrip(1, _payload, WithCancellation ? _cancellation.Token : CancellationToken.None);
}
