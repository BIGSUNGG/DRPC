using Communication.Shared.Channels;
using Communication.Shared.Connection;
using Communication.Shared.Sessions;
using DRPC.Shared.Message;
using DRPC.Shared.Network;

namespace DRPC.Shared.Tests;

/// <summary>
/// Memory session for exercising only the Hub runtime, with no transport stack. Records sent messages in order.
/// </summary>
internal sealed class FakeSession : ISession
{
    // Snapshots, not live lists: inbound dispatch is fire-and-forget, so several handler tasks append here while the
    // test enumerates. A bare List<object> lost or corrupted entries under that race (48 concurrent responses could
    // leave the count short), which made the tests fail on a busy machine with no product defect behind it.
    readonly List<object> _sent = new();
    readonly List<SendOptions?> _sentOptions = new();
    readonly object _sentGate = new();

    /// <summary>Messages sent so far, as a stable copy taken under the writer lock.</summary>
    public IReadOnlyList<object> Sent
    {
        get { lock (_sentGate) { return _sent.ToArray(); } }
    }

    /// <summary>Options of the messages sent so far, in the same order.</summary>
    public IReadOnlyList<SendOptions?> SentOptions
    {
        get { lock (_sentGate) { return _sentOptions.ToArray(); } }
    }

    public int DisconnectCount { get; private set; }
    public Func<object, bool>? OnSend { get; set; }

    public Task SendAsync(object message) => SendAsync(message, null);

    public Task SendAsync(object message, SendOptions? options)
    {
        lock (_sentGate)
        {
            _sent.Add(message);
            _sentOptions.Add(options);
        }

        OnSend?.Invoke(message);
        return Task.CompletedTask;
    }

    public Task SendAndFlushAsync(object message, SendOptions? options = null, CancellationToken cancellationToken = default)
        => SendAsync(message, options);

    public void Disconnect() => DisconnectCount++;

    public bool IsConnected() => DisconnectCount == 0;

    public event EventHandler<DisconnectedEventArgs>? Disconnected;

    public void RaiseDisconnected(DisconnectReason reason = DisconnectReason.Remote)
        => Disconnected?.Invoke(this, new DisconnectedEventArgs(reason));

    public T Expect<T>(int index)
    {
        lock (_sentGate) { return (T)_sent[index]; }
    }

    public void Clear()
    {
        lock (_sentGate)
        {
            _sent.Clear();
            _sentOptions.Clear();
        }
    }

    public void Dispose()
    {
    }
}

/// <summary>Exposes HubBase's protected surface (SendRPC/RequestRPC, registration dictionaries) to tests.</summary>
internal sealed class TestHub : HubBase
{
    public TestHub(ISession session)
        : base(_ => session)
    {
    }

    public void Register(int methodId, Func<byte[], Task<byte[]>> action,
        RpcDeliveryMode mode = RpcDeliveryMode.ReliableOrdered)
    {
        MethodCallActions[methodId] = action;
        MethodDeliveryModes[methodId] = mode;
    }

    /// <summary>Number of inbound handlers this instance has registered — used to prove hubs do not share a table.</summary>
    public int RegisteredHandlerCount => MethodCallActions.Count;

    /// <summary>Publishes a whole table in one step, the way the generated RegisterRpcHandlers does (SetMethodTable path).</summary>
    public void PublishForTest(Dictionary<int, Func<byte[], Task<byte[]>>> actions, Dictionary<int, RpcDeliveryMode> modes)
        => SetMethodTable(actions, modes);

    /// <summary>Publishes a whole table with its method names, the way a generated RegisterRpcHandlers does (PublishMethodTable path).</summary>
    public void PublishNamedForTest(Dictionary<int, Func<byte[], Task<byte[]>>> actions, Dictionary<int, RpcDeliveryMode> modes,
        Dictionary<int, string> names)
        => PublishMethodTable(actions, modes, names, usesCallContext: false);

    /// <summary>Publishes a contract descriptor the way a generated RegisterRpcHandlers does (PublishContract path, which also sends the hello).</summary>
    public void PublishContractForTest(string contractDescriptor) => PublishContract(contractDescriptor);

    /// <summary>Authorization hook injection — when unset, the default (allow all) applies.</summary>
    public Func<int, Task<bool>>? AuthorizeHandler { get; set; }

    protected override Task<bool> AuthorizeRequestAsync(int methodId)
        => AuthorizeHandler?.Invoke(methodId) ?? Task.FromResult(true);

    public new Task SendRPC(int methodId, byte[] parameterData, RpcDeliveryMode mode)
        => base.SendRPC(methodId, parameterData, mode);

    public new Task<byte[]> RequestRPC(int methodId, byte[] parameterData, RpcDeliveryMode mode,
        CancellationToken cancellationToken = default)
        => base.RequestRPC(methodId, parameterData, mode, cancellationToken);

    public new Task<byte[]> RequestRPC(int methodId, byte[] parameterData, RpcDeliveryMode mode, TimeSpan? timeout,
        CancellationToken cancellationToken = default)
        => base.RequestRPC(methodId, parameterData, mode, timeout, cancellationToken);

    /// <summary>Observes the fire-and-forget dispatch task — for verifying firewall absorption.</summary>
    public Task DispatchForTest(ProcedureCallRequestMessage message) => ProcessRequestAsync(message);

    public Task DispatchForTest(HubBase.RequestEnvelope envelope) => ProcessRequestAsync(envelope);

    /// <summary>Publishes a table that opts into the ambient call context, mirroring a generated hub with CallContext=true.</summary>
    public void PublishWithCallContextForTest(Dictionary<int, Func<byte[], Task<byte[]>>> actions,
        Dictionary<int, RpcDeliveryMode> modes)
        => PublishMethodTable(actions, modes, null, usesCallContext: true);

    public RpcCallContext CurrentCallContextForTest => CurrentCallContext;

    /// <summary>Exposes the generated-stub receiver-filter hook for the F11 tests.</summary>
    public bool ShouldSendToPeerForTest(string methodName) => ShouldSendToPeer(methodName);
}
