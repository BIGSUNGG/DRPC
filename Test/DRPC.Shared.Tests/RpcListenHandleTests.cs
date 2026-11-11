using DRPC.Shared.Network;
using Xunit;

namespace DRPC.Shared.Tests;

/// <summary>
/// <see cref="RpcListenHandle.DrainAsync"/> contract: stop accepting first, then drain the held hubs, and never
/// dispose as part of the drain (the caller still owns that step).
/// </summary>
public class RpcListenHandleTests
{
    [Fact]
    public async Task DrainAsync_stops_accepting_before_draining_the_held_hubs()
    {
        var order = new List<string>();
        var handle = new RpcListenHandle(stop: null, linkedCts: null, activeConnectionCount: () => 2)
        {
            StopAccepting = () => order.Add("stop-accepting"),
            DrainHubsAsync = (timeout, cancellationToken) =>
            {
                order.Add(timeout == TimeSpan.FromSeconds(3) && !cancellationToken.IsCancellationRequested
                    ? "drain-hubs"
                    : "unexpected-arguments");
                return Task.FromResult(true);
            },
        };

        Assert.True(await handle.DrainAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(new[] { "stop-accepting", "drain-hubs" }, order);
    }

    [Fact]
    public async Task DrainAsync_reports_the_hub_drain_result_and_does_not_dispose()
    {
        int drainCalls = 0;
        var handle = new RpcListenHandle(stop: () => throw new InvalidOperationException("Dispose's stop action must not run during a drain"))
        {
            StopAccepting = () => { },
            DrainHubsAsync = (timeout, cancellationToken) =>
            {
                drainCalls++;
                return Task.FromResult(false); // timed out
            },
        };

        Assert.False(await handle.DrainAsync(TimeSpan.FromMilliseconds(1)));
        Assert.Equal(1, drainCalls);
    }

    [Fact]
    public async Task DrainAsync_on_a_hand_built_handle_completes_immediately()
    {
        // No accept loop and no peer hubs to drain — nothing to wait for (the drain step is still optional).
        var handle = new RpcListenHandle(stop: null);

        Assert.True(await handle.DrainAsync(TimeSpan.Zero));
    }
}
