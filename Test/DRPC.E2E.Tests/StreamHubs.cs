using DRPC;
using DRPC.Client.Network;
using DRPC.Server.Network;
using DRPC.Shared.Interface;

namespace DRPC.E2E.Tests;

/// <summary>
/// Stream contracts for both directions. F07a: a procedure whose return type is <c>IAsyncEnumerable&lt;T&gt;</c> is
/// served as a server→client stream. F07b: a procedure whose parameter is <c>IAsyncEnumerable&lt;T&gt;</c> is served as
/// a client→server stream whose ordinary return payload is the answer.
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

    /// <summary>F07b: consumes an upload stream and answers once the caller is done writing.</summary>
    [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 5)]
    int Sum(IAsyncEnumerable<int> values);

    /// <summary>F07b: slows down on the first element so the caller's window has to stall the producer.</summary>
    [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 6)]
    int CountChunks(IAsyncEnumerable<byte[]> chunks);

    /// <summary>F07b: answers after one element without consuming the rest — the caller's writes must fail.</summary>
    [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 7)]
    int FirstOnly(IAsyncEnumerable<int> values);

    /// <summary>F07b: throws while the caller is still writing — the fault has to reach it.</summary>
    [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 8)]
    int FailIngestAfter(IAsyncEnumerable<int> values, int after);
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

    int _consumed;
    int _uploadEnded;

    int _handlerEnded;
    int _handlerTokenCancelled;

    /// <summary>Elements handed to the runtime so far — the observable "did the server stop producing" signal.</summary>
    public int Produced => Volatile.Read(ref _produced);

    /// <summary>F07b: elements the handler consumed — the observable "did the server accept the upload" signal.</summary>
    public int Consumed => Volatile.Read(ref _consumed);

    /// <summary>F07b: set once an upload enumeration returned, faulted, or was reset.</summary>
    public bool UploadEnded => Volatile.Read(ref _uploadEnded) != 0;

    /// <summary>F07c: set when a download handler's enumerator is disposed, i.e. when the runtime ended the call.</summary>
    public bool HandlerEnded => Volatile.Read(ref _handlerEnded) != 0;

    /// <summary>
    /// F07c: whether the handler's own token was already cancelled when its enumerator was disposed. Only the runtime
    /// can cancel it, so a true here means the handler was told why it is being disposed instead of being abandoned.
    /// </summary>
    public bool HandlerTokenCancelled => Volatile.Read(ref _handlerTokenCancelled) != 0;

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
        // The call's own token: the runtime cancels it when the consumer goes away, and this is what the handler is
        // supposed to observe. Captured outside the iterator so the finally can still read it during disposal.
        CancellationToken handlerToken = CurrentCallContext.CancellationToken;
        try
        {
            for (int i = 0; ; i++)
            {
                Interlocked.Increment(ref _produced);
                yield return i;
                await Task.Delay(5).ConfigureAwait(false);
            }
        }
        finally
        {
            // F07c: disposal is the last moment the handler can be told the call is over — record whether it was.
            Volatile.Write(ref _handlerTokenCancelled, handlerToken.IsCancellationRequested ? 1 : 0);
            Volatile.Write(ref _handlerEnded, 1);
        }
    }

    private partial Task<int> Scalar_Implementation(int value) => Task.FromResult(value + 1);

    private partial async Task<int> Sum_Implementation(IAsyncEnumerable<int> values)
    {
        int total = 0;
        try
        {
            await foreach (int value in values.ConfigureAwait(false))
            {
                Interlocked.Increment(ref _consumed);
                total += value;
            }
        }
        finally
        {
            Volatile.Write(ref _uploadEnded, 1);
        }

        return total;
    }

    private partial async Task<int> CountChunks_Implementation(IAsyncEnumerable<byte[]> chunks)
    {
        int bytes = 0;
        try
        {
            await foreach (byte[] chunk in chunks.ConfigureAwait(false))
            {
                if (Interlocked.Increment(ref _consumed) == 1)
                {
                    // Hold the consumer: this stall is what the caller's window turns into backpressure.
                    await Task.Delay(150).ConfigureAwait(false);
                }

                bytes += chunk.Length;
            }
        }
        finally
        {
            Volatile.Write(ref _uploadEnded, 1);
        }

        return bytes;
    }

    private partial async Task<int> FirstOnly_Implementation(IAsyncEnumerable<int> values)
    {
        try
        {
            await foreach (int value in values.ConfigureAwait(false))
            {
                Interlocked.Increment(ref _consumed);
                return value;
            }
        }
        finally
        {
            Volatile.Write(ref _uploadEnded, 1);
        }

        return -1;
    }

    private partial async Task<int> FailIngestAfter_Implementation(IAsyncEnumerable<int> values, int after)
    {
        int count = 0;
        try
        {
            await foreach (int value in values.ConfigureAwait(false))
            {
                Interlocked.Increment(ref _consumed);
                if (++count > after)
                {
                    throw new InvalidOperationException("intentional upload failure");
                }
            }
        }
        finally
        {
            Volatile.Write(ref _uploadEnded, 1);
        }

        return count;
    }
}

/// <summary>The consuming side. The generated stubs of <see cref="IStreamProcedures"/> live here.</summary>
public partial class StreamClientHub : ClientHub<IStreamProcedures, IStreamClientProcedures>
{
}

/// <summary>Bounded waits for tests: a negotiation-dependent assertion re-checks instead of racing the hello.</summary>
static class StreamTestWait
{
    public static async Task UntilAsync(Func<bool> condition, string what, int timeoutMs = 30_000)
    {
        using var timeout = new CancellationTokenSource(timeoutMs);
        while (!condition())
        {
            if (timeout.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out waiting for {what}.");
            }

            await Task.Delay(10).ConfigureAwait(false);
        }
    }
}
