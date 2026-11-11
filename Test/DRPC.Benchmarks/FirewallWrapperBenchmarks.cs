using System.Diagnostics;
using BenchmarkDotNet.Attributes;
using DRPC.Shared.Message;

namespace DRPC.Benchmarks;

/// <summary>How the registered implementation completes, which decides whether the wrapper's state machine is boxed.</summary>
public enum WrapperImplementation
{
    /// <summary><c>Task.FromResult</c> — nothing suspends anywhere on the path.</summary>
    SyncResult,

    /// <summary>An <c>async</c> implementation whose single await sees a completed task: a state machine is built but never suspends.</summary>
    AwaitCompleted,

    /// <summary>An <c>async</c> implementation that awaits an incomplete task (<c>Task.Yield</c>): it suspends, and so does every await above it.</summary>
    AwaitSuspend,
}

/// <summary>
/// Cost of the inbound dispatch per implementation kind. Since the firewall and the dispatch share one async method
/// (<c>HubBase.ProcessRequestAsync</c>; the separate <c>ProcessRequestCoreAsync</c> was merged away on 2026-11-11), a
/// request that never suspends allocates no dispatch state machine at all, and one that does pays exactly one.
/// The measured operation is one inbound dispatch through the full gate path (default <c>MaxConcurrentIncoming</c>).
///
/// <para>
/// <see cref="WrapperImplementation.AwaitSuspend"/> is the case the earlier two-valued parameter could not see:
/// <c>await Task.CompletedTask</c> resumes inline, so the async implementation reported the same 104 B as the sync one and
/// the boxed state machine stayed unmeasured. Here the implementation awaits <c>Task.Yield</c>, which is genuinely
/// incomplete, so the box is allocated on the dispatching thread inside the measured region. The continuation runs on a
/// thread-pool thread, so the response send is allocated off this thread in every variant — between runs of this benchmark
/// that off-thread part is identical, which is why the delta is the number under test.
/// </para>
///
/// <para>
/// History, because these numbers are quoted in <c>Document/03-Reference/Performance.md</c>: before the merge —
/// <c>ProcessRequestAsync</c> awaiting its own <c>ProcessRequestCoreAsync</c> — <see cref="WrapperImplementation.AwaitSuspend"/>
/// measured 438 B per request (two boxes plus two continuation records); after the merge it measures 319 B. The two
/// non-suspending kinds stayed at 104 B in both. The parameter name <c>WrapperImplementation</c> is kept from that era.
/// </para>
/// </summary>
[MemoryDiagnoser]
public class FirewallWrapperBenchmarks
{
    readonly byte[] _payload = { 1, 2, 3 };
    readonly byte[] _response = { 1, 2, 3 };
    BenchSession _session = null!;
    BenchHub _hub = null!;
    ProcedureCallRequestMessage _request = null!;
    int _answered;

    [Params(WrapperImplementation.SyncResult, WrapperImplementation.AwaitCompleted, WrapperImplementation.AwaitSuspend)]
    public WrapperImplementation Implementation { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _request = new ProcedureCallRequestMessage(1u, 1, _payload);
        _session = new BenchSession();
        _hub = new BenchHub(_ => _session);

        // The route only records that a response left the hub; nothing per-operation is allocated here.
        _session.Route = _ => Volatile.Write(ref _answered, 1);

        switch (Implementation)
        {
            case WrapperImplementation.SyncResult:
                _hub.RegisterAction(1, _ => Task.FromResult(_response));
                break;
            case WrapperImplementation.AwaitCompleted:
                _hub.RegisterAction(1, async _ =>
                {
                    await Task.CompletedTask.ConfigureAwait(false);
                    return _response;
                });
                break;
            default:
                _hub.RegisterAction(1, async _ =>
                {
                    await Task.Yield();
                    return _response;
                });
                break;
        }
    }

    [GlobalCleanup]
    public void Cleanup() => _hub.Dispose();

    [Benchmark(Description = "Inbound dispatch — wrapper state machine by implementation kind")]
    public void Dispatch()
    {
        if (Implementation != WrapperImplementation.AwaitSuspend)
        {
            _hub.OnReceiveRPCRequestMessage(_request);
            return;
        }

        // Suspending path: wait for the off-thread completion so the next operation does not overlap this one. The spin
        // allocates nothing; without it the boxed continuations would pile up across iterations and the measured
        // thread's allocation would still be right but the run would drift into a queue benchmark.
        Volatile.Write(ref _answered, 0);
        _hub.OnReceiveRPCRequestMessage(_request);

        long started = Stopwatch.GetTimestamp();
        SpinWait spin = new();
        while (Volatile.Read(ref _answered) == 0)
        {
            spin.SpinOnce();
            if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromSeconds(10))
            {
                throw new TimeoutException("The suspended dispatch never answered — the benchmark harness is broken, not the hub.");
            }
        }
    }
}
