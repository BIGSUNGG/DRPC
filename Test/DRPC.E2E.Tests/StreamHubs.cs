using DRPC;
using DRPC.Client.Network;
using DRPC.Server.Network;
using DRPC.Shared.Interface;

namespace DRPC.E2E.Tests;

/// <summary>
/// F07a download-stream contracts. A procedure whose return type is <c>IAsyncEnumerable&lt;T&gt;</c> is served as a
/// server→client stream: the client enumerates it, the hub produces it element by element.
/// </summary>
public interface IStreamProcedures : IServerProcedureDeclarations
{
    /// <summary>Ascending <c>int</c>s: the shape test and the large-count test.</summary>
    [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 0)]
    IAsyncEnumerable<int> Count(int count);

    /// <summary>Fixed-size binary elements: the large-payload and backpressure tests.</summary>
    [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)]
    IAsyncEnumerable<byte[]> Chunks(int count, int chunkSize);

    /// <summary>Yields <paramref name="after"/> elements and then throws: the fault test.</summary>
    [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 2)]
    IAsyncEnumerable<int> FailAfter(int after);

    /// <summary>Never ends on its own: the consumer-cancellation test.</summary>
    [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 3)]
    IAsyncEnumerable<int> Endless();

    /// <summary>An ordinary round trip on the same contract — the rollback probe checks it still answers when the
    /// stream itself is unavailable.</summary>
    [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 4)]
    int Scalar(int value);
}

/// <summary>No callbacks are needed, so the client-side contract of the stream hubs is empty.</summary>
public interface IStreamClientProcedures : IClientProcedureDeclarations
{
}

/// <summary>The producing side. Counters are instance state: <c>RpcHost</c> creates one hub per accepted peer, so a
/// parallel test cannot see another test's progress.</summary>
public partial class StreamServerHub : ServerHub<IStreamProcedures, IStreamClientProcedures>
{
    int _produced;

    /// <summary>Elements handed to the runtime so far — the observable "did the server stop producing" signal.</summary>
    public int Produced => Volatile.Read(ref _produced);

    private partial async IAsyncEnumerable<int> Count_Implementation(int count)
    {
        for (int i = 0; i < count; i++)
        {
            Interlocked.Increment(ref _produced);
            yield return i;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    private partial async IAsyncEnumerable<byte[]> Chunks_Implementation(int count, int chunkSize)
    {
        for (int i = 0; i < count; i++)
        {
            byte[] chunk = new byte[chunkSize];
            chunk[0] = (byte)i;
            chunk[chunkSize - 1] = (byte)(255 - (i & 0xFF));
            Interlocked.Increment(ref _produced);
            yield return chunk;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    private partial async IAsyncEnumerable<int> FailAfter_Implementation(int after)
    {
        for (int i = 0; i < after; i++)
        {
            Interlocked.Increment(ref _produced);
            yield return i;
        }

        throw new InvalidOperationException("intentional stream failure");
    }

    private partial async IAsyncEnumerable<int> Endless_Implementation()
    {
        for (int i = 0; ; i++)
        {
            Interlocked.Increment(ref _produced);
            yield return i;
            await Task.Delay(5).ConfigureAwait(false);
        }
    }

    private partial Task<int> Scalar_Implementation(int value) => Task.FromResult(value + 1);
}

/// <summary>The consuming side. The generated stubs of <see cref="IStreamProcedures"/> live here.</summary>
public partial class StreamClientHub : ClientHub<IStreamProcedures, IStreamClientProcedures>
{
}
