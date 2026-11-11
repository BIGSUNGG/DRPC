using BenchmarkDotNet.Attributes;
using DRPC.Shared.Message;

namespace DRPC.Benchmarks;

/// <summary>
/// Cost of the receive firewall wrapper when the registered implementation is async. <c>HubBase.ProcessRequestAsync</c>
/// awaits <c>ProcessRequestCoreAsync</c>, so every inbound request pays the wrapper's state machine; an implementation
/// that awaits adds its own on top. The measured operation is one inbound dispatch through the full gate path
/// (default <c>MaxConcurrentIncoming</c>), with the response captured by a route installed in setup.
///
/// The async implementation awaits an <em>already completed</em> task on purpose: the state machine is built and the
/// await is real, but nothing hops threads, so the allocation lands inside the measured operation instead of a
/// thread-pool continuation that the operation may never observe.
/// </summary>
[MemoryDiagnoser]
public class FirewallWrapperBenchmarks
{
    readonly byte[] _payload = { 1, 2, 3 };
    readonly byte[] _response = { 1, 2, 3 };
    BenchSession _session = null!;
    BenchHub _hub = null!;
    ProcedureCallRequestMessage _request = null!;

    /// <summary>false: <c>Task.FromResult</c> implementation. true: async implementation that awaits once.</summary>
    [Params(false, true)]
    public bool AsyncImplementation { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _request = new ProcedureCallRequestMessage(1u, 1, _payload);
        _session = new BenchSession();
        _hub = new BenchHub(_ => _session);

        // Both routes only record that a response left the hub; nothing per-operation is allocated here.
        _session.Route = _ => { };

        if (AsyncImplementation)
        {
            _hub.RegisterAction(1, async _ =>
            {
                await Task.CompletedTask.ConfigureAwait(false);
                return _response;
            });
        }
        else
        {
            _hub.RegisterAction(1, _ => Task.FromResult(_response));
        }
    }

    [GlobalCleanup]
    public void Cleanup() => _hub.Dispose();

    [Benchmark(Description = "Inbound dispatch — implementation sync vs async (await once)")]
    public void Dispatch() => _hub.OnReceiveRPCRequestMessage(_request);
}
