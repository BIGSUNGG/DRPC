using System;
using System.Diagnostics;
using DRPC.Client.Network;
using DRPC.Shared.Network;
using Xunit;

namespace DRPC.E2E.Tests;

/// <summary>
/// F11 — a receiver filter set on the client's options must stop a one-way push before it reaches the wire, and let it
/// through unchanged once the predicate says yes.
/// </summary>
public sealed class F11ReceiverFilterTests
{
    const string Key = "e2e-key";

    [Fact]
    public async Task Receiver_filter_drops_a_one_way_push_and_lets_it_through_when_allowed()
    {
        int port = NextPort();
        await using RpcListenHandle handle = await E2EServerHub.ListenAsync(port, Key, _ => Task.CompletedTask);

        bool allow = false;
        var options = new RpcEndpointOptions
        {
            ConnectionKey = Key,
            ReceiverFilter = (_, hubName, methodName) => allow
                && hubName == nameof(E2EClientHub)
                && methodName == "Note"  // the contract method, not the generated stub name
        };

        using E2EClientHub client = await E2EClientHub.ConnectAsync("127.0.0.1", port, options);

        string dropped = "f11-dropped-" + Guid.NewGuid().ToString("N");
        await client.NoteAsync(dropped);
        await Task.Delay(400);
        Assert.DoesNotContain(dropped, E2EServerHub.ReceivedNotes);

        // Flipping the predicate is enough: no call site and no reconnect changes.
        allow = true;
        string delivered = "f11-delivered-" + Guid.NewGuid().ToString("N");
        await client.NoteAsync(delivered);
        await WaitUntilAsync(() => E2EServerHub.ReceivedNotes.Contains(delivered));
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
