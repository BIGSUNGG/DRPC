using System;
using System.Collections.Generic;
using DRPC.Shared.Network;
using Xunit;

namespace DRPC.Shared.Tests;

/// <summary>
/// F11 — the receiver filter hook. A one-way push consults <see cref="RpcEndpointOptions.ReceiverFilter"/> before it
/// allocates a payload or touches the session; no filter means every push goes out exactly as before.
/// </summary>
[Collection(MetricsCollection.Name)]
public class ReceiverFilterTests
{
    [Fact]
    public void No_filter_sends_every_push_and_counts_nothing()
    {
        var session = new FakeSession();
        var hub = new TestHub(session);
        hub.AttachEndpointOptions(new RpcEndpointOptions());

        using var metrics = new MetricCapture();
        Assert.True(hub.ShouldSendToPeerForTest("Note"));
        Assert.Equal(0d, metrics.Sum("rpc.requests.dropped"));
    }

    [Fact]
    public void Filter_sees_the_connection_hub_and_method_and_can_reject_the_push()
    {
        var session = new FakeSession();
        var hub = new TestHub(session);
        long seenConnection = -1;
        string? seenHub = null;
        string? seenMethod = null;
        bool allow = false;

        hub.AttachEndpointOptions(new RpcEndpointOptions
        {
            ReceiverFilter = (connectionId, hubName, methodName) =>
            {
                seenConnection = connectionId;
                seenHub = hubName;
                seenMethod = methodName;
                return allow;
            }
        });

        using var metrics = new MetricCapture();
        Assert.False(hub.ShouldSendToPeerForTest("Note"));
        Assert.Equal(hub.ConnectionId, seenConnection);
        Assert.Equal(nameof(TestHub), seenHub);
        Assert.Equal("Note", seenMethod);
        Assert.Equal(1d, metrics.Sum("rpc.requests.dropped"));
        Assert.Equal("receiver_filter", metrics.Single("rpc.requests.dropped").Tag("reason"));

        // The same predicate lets the next push through and stays silent.
        allow = true;
        Assert.True(hub.ShouldSendToPeerForTest("Note"));
        Assert.Equal(1d, metrics.Sum("rpc.requests.dropped"));
    }

    [Fact]
    public void Throwing_filter_rejects_only_that_push_and_never_reaches_the_caller()
    {
        var session = new FakeSession();
        var hub = new TestHub(session);
        hub.AttachEndpointOptions(new RpcEndpointOptions
        {
            ReceiverFilter = static (_, _, _) => throw new InvalidOperationException("interest test blew up")
        });

        using var metrics = new MetricCapture();
        Assert.False(hub.ShouldSendToPeerForTest("Note"));
        Assert.Equal(1d, metrics.Sum("rpc.requests.dropped"));
        Assert.Equal("receiver_filter_error", metrics.Single("rpc.requests.dropped").Tag("reason"));
    }

    [Fact]
    public void Connection_ids_are_distinct_per_hub_and_never_zero()
    {
        var first = new TestHub(new FakeSession());
        var second = new TestHub(new FakeSession());

        Assert.NotEqual(0, first.ConnectionId);
        Assert.NotEqual(first.ConnectionId, second.ConnectionId);

        // Stable for the hub's lifetime (it is what the filter keys on).
        Assert.Equal(first.ConnectionId, first.ConnectionId);
    }
}
