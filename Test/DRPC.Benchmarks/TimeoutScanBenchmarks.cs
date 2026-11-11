using System.Diagnostics;
using System.Reflection;
using BenchmarkDotNet.Attributes;
using DRPC.Shared.Network;

namespace DRPC.Benchmarks;

/// <summary>
/// Per-hub 1 Hz timeout-scan cost — one invocation is one tick of <c>HubBase.ScanTimeouts</c> over a hub holding
/// 1k / 5k pending timed calls, so the reported mean is already the per-hub tick cost (no cross-hub division needed).
/// The measured region is the scan body only: timer callback dispatch and the thread-pool hop the real timer adds
/// are excluded, and no call expires (deadlines are an hour out), so the table is stable across iterations.
/// </summary>
[MemoryDiagnoser]
public class TimeoutScanBenchmarks
{
    /// <summary>
    /// The exact body the 1 Hz timer runs. Private in the shared runtime and invoked by the timer only, so the
    /// benchmark binds it once through an open-instance delegate instead of going through a sender-side path.
    /// </summary>
    static readonly Action<HubBase> ScanTimeouts = typeof(HubBase)
        .GetMethod("ScanTimeouts", BindingFlags.Instance | BindingFlags.NonPublic)!
        .CreateDelegate<Action<HubBase>>();

    readonly byte[] _payload = { 1, 2, 3 };
    BenchSession _session = null!;
    BenchHub _hub = null!;

    /// <summary>Pending timed calls the hub is holding when the tick runs.</summary>
    [Params(1000, 5000)]
    public int PendingCalls { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _session = new BenchSession();
        _hub = new BenchHub(_ => _session)
        {
            MaxPendingCalls = 0,                    // the default 256 cap would refuse the 1k/5k registrations
            RpcTimeout = TimeSpan.FromHours(1),     // no entry expires while the benchmark runs
        };

        // No route on the session → every request stays pending, so the scan sees a full wait table.
        for (int i = 0; i < PendingCalls; i++)
        {
            _ = _hub.Roundtrip(1, _payload);
        }
    }

    [GlobalCleanup]
    public void Cleanup() => _hub.Dispose();

    [Benchmark(Description = "1 Hz timeout scan over the hub's pending table (per-hub tick)")]
    public void TimeoutScanTick() => ScanTimeouts(_hub);
}

/// <summary>
/// Per-hub 1 Hz timer wakeup cost — one <see cref="Timer"/> per hub at period 1000 ms (the production shape).
/// One invocation is a 5 s window whose return value is the CPU the process burned per hub per second, so
/// <c>Hubs × value</c> is what all hubs' wakeups cost for one second. Process CPU time is quantized to the OS clock
/// tick (15.625 ms on Windows), which sets the resolution floor: 15.625 ms / (Hubs × window seconds) per hub-second.
/// The callback only counts fires, so this isolates the dispatch from the scan body that
/// <see cref="TimeoutScanBenchmarks"/> measures.
/// </summary>
[MemoryDiagnoser]
[InvocationCount(1)]
[WarmupCount(1)]
[IterationCount(5)]
public class TimeoutWakeupBenchmarks
{
    const int WindowMilliseconds = 5000;

    readonly Process _process = Process.GetCurrentProcess();
    Timer[] _timers = null!;
    long _fires;

    /// <summary>Hubs each holding one 1 Hz timeout timer.</summary>
    [Params(1000, 5000)]
    public int Hubs { get; set; }

    /// <summary>True: each hub arms at its own phase (hubs connect at different times — the production shape).
    /// False: every hub arms at the same instant, which batches the wakeups onto one clock tick.</summary>
    [Params(true, false)]
    public bool Staggered { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        var phases = new Random(1);
        _timers = new Timer[Hubs];
        for (int i = 0; i < Hubs; i++)
        {
            int dueTime = Staggered ? phases.Next(0, 1000) : 1000;
            _timers[i] = new Timer(
                static state => Interlocked.Increment(ref ((TimeoutWakeupBenchmarks)state!)._fires),
                this, dueTime, period: 1000);
        }

        Thread.Sleep(2500);   // one full period after setup, so every phase has fired before measuring
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        foreach (Timer timer in _timers)
        {
            timer.Dispose();
        }
    }

    [Benchmark(Description = "1 Hz timer wakeup — CPU ns per hub per second")]
    public double WakeupCpuPerHubSecond()
    {
        // Kept out of the measured CPU delta so a collection cannot land inside the window.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long firesBefore = Volatile.Read(ref _fires);
        TimeSpan cpuBefore = _process.TotalProcessorTime;
        long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        Thread.Sleep(WindowMilliseconds);   // the measuring thread burns no CPU while the ticks land
        TimeSpan cpu = _process.TotalProcessorTime - cpuBefore;
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        long fires = Volatile.Read(ref _fires) - firesBefore;

        long expected = (long)Hubs * (WindowMilliseconds / 1000);
        if (fires * 10 < expected * 9)
        {
            throw new InvalidOperationException(
                $"Only {fires} of ~{expected} wakeups landed in the window — it does not represent {Hubs} hubs at 1 Hz.");
        }

        double cpuNanosecondsPerSecond = cpu.TotalMilliseconds * 1_000_000.0 / (WindowMilliseconds / 1000.0);

        // Process-wide managed allocation across the window, divided by the wakeups that actually landed. The timer
        // callback allocates nothing itself, so this is the timer machinery's share for the whole window — the number
        // contract item 4 wants next to the CPU figure. GC.GetTotalAllocatedBytes is process-wide because the callbacks
        // run on thread-pool threads, where a thread-local counter would miss them entirely.
        double bytesPerFire = fires == 0 ? double.NaN : (double)allocated / fires;
        double bytesPerHubSecond = (double)allocated / Hubs / (WindowMilliseconds / 1000.0);

        // BDN reports wall time, not this value — print each sample so the CPU figure survives in the run output.
        // Written after the CPU delta is read, so the write is outside the measured window.
        Console.WriteLine(
            $"[timer-cost] hubs={Hubs} staggered={Staggered} fires={fires} windowCpuNsPerSecond={cpuNanosecondsPerSecond:F0} perHubNs={cpuNanosecondsPerSecond / Hubs:F0} " +
            $"windowAllocBytes={allocated} bytesPerFire={bytesPerFire:F2} bytesPerHubSecond={bytesPerHubSecond:F2}");
        return cpuNanosecondsPerSecond / Hubs;
    }
}
