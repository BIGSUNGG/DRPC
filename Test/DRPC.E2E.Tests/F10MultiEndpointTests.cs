using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using DRPC.Client.Network;
using DRPC.Shared.Network;
using Xunit;

namespace DRPC.E2E.Tests;

/// <summary>
/// F10 — ordered endpoint list, failover between candidates and the bounded reconnect loop. The round-1 single-endpoint
/// path must keep its exact behavior: one attempt, then <see cref="InvalidOperationException"/>.
/// </summary>
public sealed class F10MultiEndpointTests
{
    const string Key = "e2e-key";

    [Fact]
    public async Task Endpoint_list_fails_over_to_the_reachable_candidate()
    {
        int livePort = NextPort();
        int deadPort = NextPort();

        await using RpcListenHandle handle = await E2EServerHub.ListenAsync(livePort, Key, _ => Task.CompletedTask);

        var options = new RpcEndpointOptions
        {
            ConnectionKey = Key,
            ConnectTimeoutMs = 250,
            // The dead candidate is first on purpose: the connect must walk past it.
            Endpoints = new[] { new RpcEndpoint("127.0.0.1", deadPort), new RpcEndpoint("127.0.0.1", livePort) },
            ReconnectPolicy = new Communication.Shared.Reconnect.ReconnectPolicy { InitialDelay = TimeSpan.FromMilliseconds(50), MaxAttempts = 3 }
        };

        using E2EClientHub client = await E2EClientHub.ConnectAsync("127.0.0.1", deadPort, options);

        Assert.Equal(5, await Within(client.AddAsync(2, 3)));
        Assert.Equal(new RpcEndpoint("127.0.0.1", livePort), RpcClient.CurrentEndpoint);
    }

    [Fact]
    public async Task Explicit_endpoint_list_overrides_the_host_and_port_arguments()
    {
        int livePort = NextPort();
        int deadPort = NextPort();

        await using RpcListenHandle handle = await E2EServerHub.ListenAsync(livePort, Key, _ => Task.CompletedTask);

        var options = new RpcEndpointOptions
        {
            ConnectionKey = Key,
            ConnectTimeoutMs = 250,
            Endpoints = new[] { new RpcEndpoint("127.0.0.1", livePort) }
        };

        // The positional arguments point at a dead port: only the configured list can make this succeed.
        using E2EClientHub client = await E2EClientHub.ConnectAsync("127.0.0.1", deadPort, options);

        Assert.Equal(7, await Within(client.AddAsync(3, 4)));
    }

    [Fact]
    public async Task Reconnect_policy_retries_a_dead_endpoint_until_max_attempts()
    {
        int deadPort = NextPort();

        var options = new RpcEndpointOptions
        {
            ConnectionKey = Key,
            ConnectTimeoutMs = 200,
            Endpoints = new[] { new RpcEndpoint("127.0.0.1", deadPort) },
            ReconnectPolicy = new Communication.Shared.Reconnect.ReconnectPolicy
            {
                InitialDelay = TimeSpan.FromMilliseconds(150),
                MaxAttempts = 2
            }
        };

        var stopwatch = Stopwatch.StartNew();
        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => E2EClientHub.ConnectAsync("127.0.0.1", deadPort, options));
        stopwatch.Stop();

        Assert.Contains("2 attempt(s)", failure.Message);
        // One backoff wait happened between the two attempts, so the loop is not a tight retry.
        Assert.True(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(120), $"gave up in {stopwatch.Elapsed} — the policy wait was skipped.");
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"took {stopwatch.Elapsed} — the retry bound did not hold.");
    }

    /// <summary>
    /// F10(a) — <c>MaxAttempts</c> bounds consecutive connect failures, one per candidate try, the meaning
    /// Communication's <c>ReconnectPolicy</c> documents. Counting whole passes let a two-endpoint list run twice the
    /// advertised attempts before giving up.
    /// </summary>
    [Fact]
    public async Task MaxAttempts_counts_consecutive_connect_failures_not_full_passes()
    {
        int deadPortA = NextPort();
        int deadPortB = NextPort();

        var options = new RpcEndpointOptions
        {
            ConnectionKey = Key,
            ConnectTimeoutMs = 200,
            Endpoints = new[] { new RpcEndpoint("127.0.0.1", deadPortA), new RpcEndpoint("127.0.0.1", deadPortB) },
            ReconnectPolicy = new Communication.Shared.Reconnect.ReconnectPolicy
            {
                InitialDelay = TimeSpan.FromMilliseconds(50),
                MaxAttempts = 3
            }
        };

        var stopwatch = Stopwatch.StartNew();
        InvalidOperationException failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => E2EClientHub.ConnectAsync("127.0.0.1", deadPortA, options));
        stopwatch.Stop();

        // Three failures = the two candidates once plus the first candidate again. A per-pass count would have needed 4
        // tries (two full passes) to reach the same cap.
        Assert.Contains("after 3 attempt(s) over 2 endpoint(s)", failure.Message);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"took {stopwatch.Elapsed} — the attempt bound did not hold.");
    }

    /// <summary>
    /// F10(b) — the connect gate is per destination, so one client's long retry loop cannot hold up a connect to a
    /// different server (the process-wide gate serialized them, delaying an unrelated client by the whole loop).
    /// </summary>
    [Fact]
    public async Task A_retrying_connect_does_not_block_a_connect_to_another_destination()
    {
        int deadPort = NextPort();
        int livePort = NextPort();
        await using RpcListenHandle handle = await E2EServerHub.ListenAsync(livePort, Key, _ => Task.CompletedTask);

        var deadOptions = new RpcEndpointOptions
        {
            ConnectionKey = Key,
            ConnectTimeoutMs = 200,
            // ~2s of loop: one candidate, three attempts and two backoff waits in between.
            ReconnectPolicy = new Communication.Shared.Reconnect.ReconnectPolicy
            {
                InitialDelay = TimeSpan.FromMilliseconds(700),
                MaxAttempts = 3
            }
        };

        var liveOptions = new RpcEndpointOptions
        {
            ConnectionKey = Key,
            ConnectTimeoutMs = 2000,
            ReconnectPolicy = new Communication.Shared.Reconnect.ReconnectPolicy { InitialDelay = TimeSpan.FromMilliseconds(50), MaxAttempts = 2 }
        };

        Task<E2EClientHub> dead = E2EClientHub.ConnectAsync("127.0.0.1", deadPort, deadOptions);
        await Task.Delay(250); // the dead loop is inside its backoff wait by now
        Assert.False(dead.IsCompleted, "the dead-endpoint connect finished before the test could race it");

        Task<E2EClientHub> live = E2EClientHub.ConnectAsync("127.0.0.1", livePort, liveOptions);
        Assert.Same(live, await Task.WhenAny(live, dead));

        using E2EClientHub client = await live;
        Assert.Equal(3, await Within(client.AddAsync(1, 2)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => dead);
    }

    [Fact]
    public async Task Cancelling_the_backoff_wait_returns_immediately_and_leaves_no_waiter()
    {
        int deadPort = NextPort();

        var options = new RpcEndpointOptions
        {
            ConnectionKey = Key,
            ConnectTimeoutMs = 200,
            Endpoints = new[] { new RpcEndpoint("127.0.0.1", deadPort) },
            // No MaxAttempts: the loop would wait forever without a cancellation.
            ReconnectPolicy = new Communication.Shared.Reconnect.ReconnectPolicy { InitialDelay = TimeSpan.FromSeconds(30) }
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        var stopwatch = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => E2EClientHub.ConnectAsync("127.0.0.1", deadPort, options, cts.Token));
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"cancellation took {stopwatch.Elapsed} — the backoff wait was not cancellable.");

        // The gate must be free again: a fresh connect still runs instead of hanging behind the aborted loop.
        int livePort = NextPort();
        await using RpcListenHandle handle = await E2EServerHub.ListenAsync(livePort, Key, _ => Task.CompletedTask);
        using E2EClientHub client = await E2EClientHub.ConnectAsync("127.0.0.1", livePort, new RpcEndpointOptions { ConnectionKey = Key });
        Assert.Equal(3, await Within(client.AddAsync(1, 2)));
    }

    [Fact]
    public async Task Client_connection_gauge_is_tagged_with_the_reached_endpoint()
    {
        int port = NextPort();
        await using RpcListenHandle handle = await E2EServerHub.ListenAsync(port, Key, _ => Task.CompletedTask);

        string expectedTag = "127.0.0.1:" + port;
        using var gauge = new ActiveConnectionsGauge(expectedTag);

        var options = new RpcEndpointOptions
        {
            ConnectionKey = Key,
            Endpoints = new[] { new RpcEndpoint("127.0.0.1", port) }
        };
        E2EClientHub client = await E2EClientHub.ConnectAsync("127.0.0.1", port, options);
        await WaitUntilAsync(() => gauge.Sum == 1);

        client.Dispose();
        await WaitUntilAsync(() => gauge.Sum == 0);

        Assert.True(client.IsDisconnected);
    }

    /// <summary>
    /// ARCH-016: the gauge is incremented before the hub's Disconnected handler is attached. A session that is already gone
    /// by then used to leave the gauge at +1 for the life of the process — the event never fires twice. The connect path
    /// now re-checks IsDisconnected and releases through the same one-shot gate, so the pair is always balanced.
    /// </summary>
    [Fact]
    public async Task Client_gauge_is_released_when_the_hub_is_already_disconnected_when_returned()
    {
        int port = NextPort();
        await using RpcListenHandle handle = await E2EServerHub.ListenAsync(port, Key, _ => Task.CompletedTask);

        using var gauge = new ActiveConnectionsGauge("127.0.0.1:" + port);

        // The factory stands in for a peer that drops while the hub is still being assembled: the Disconnected event has
        // already fired by the time the connect path can subscribe to it.
        using E2EClientHub client = await RpcClient.ConnectAsync(
            "127.0.0.1", port, Key,
            channel =>
            {
                var hub = new E2EClientHub(h => HubSessionFactory.CreateRudpSession(channel, h));
                hub.NotifyDisconnected(new System.IO.IOException("peer dropped during hub assembly"));
                return hub;
            });

        Assert.True(client.IsDisconnected);
        // The increment must have been recorded, and its release must have brought the sum back to zero.
        Assert.True(gauge.Measurements > 0, "the connection gauge was never recorded — the test proved nothing");
        Assert.Equal(0, gauge.Sum);
    }

    /// <summary>Collects rpc.connections.active for one endpoint tag: a missing release shows up as a nonzero sum.</summary>
    sealed class ActiveConnectionsGauge : IDisposable
    {
        readonly MeterListener _listener;
        readonly string _endpointTag;
        long _sum;
        int _measurements;

        public ActiveConnectionsGauge(string endpointTag)
        {
            _endpointTag = endpointTag;
            _listener = new MeterListener
            {
                InstrumentPublished = static (instrument, state) =>
                {
                    if (instrument.Meter.Name == "DRPC" && instrument.Name == "rpc.connections.active")
                    {
                        ((MeterListener)state!).EnableMeasurementEvents(instrument);
                    }
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                foreach (KeyValuePair<string, object?> tag in tags)
                {
                    if (tag.Key == "endpoint" && (string?)tag.Value == _endpointTag)
                    {
                        Interlocked.Add(ref _sum, value);
                        Interlocked.Increment(ref _measurements);
                        return;
                    }
                }
            });
            _listener.Start();
        }

        /// <summary>Net connection count for the tag: 0 means every increment was matched by a release.</summary>
        public long Sum => Interlocked.Read(ref _sum);

        /// <summary>How many measurements arrived — proves the instrument was actually collected.</summary>
        public int Measurements => Volatile.Read(ref _measurements);

        public void Dispose() => _listener.Dispose();
    }

    static async Task<T> Within<T>(Task<T> task, int timeoutMs = 8000)
    {
        Task completed = await Task.WhenAny(task, Task.Delay(timeoutMs));
        Assert.True(ReferenceEquals(completed, task), $"task did not complete within {timeoutMs}ms");
        return await task;
    }

    static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 8000)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.ElapsedMilliseconds > timeoutMs)
            {
                throw new TimeoutException($"condition not satisfied within {timeoutMs}ms");
            }

            await Task.Delay(10);
        }
    }

    static int NextPort()
    {
        using var probe = new System.Net.Sockets.UdpClient(0);
        return ((System.Net.IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }
}
