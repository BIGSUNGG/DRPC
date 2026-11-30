using System.Collections.Concurrent;
using Communication.Shared.Connection;
using Communication.Shared.Sessions;
using Communication.Shared.Streaming;
using DRPC.Shared.Interface;
using DRPC.Shared.Message;

namespace DRPC.Shared.Network;

/// <summary>
/// Shared runtime of the RPC hub. Parameterized by <typeparamref name="TSPD"/> (server contract) and
/// <typeparamref name="TCPD"/> (client contract) so both endpoint kinds reuse the same runtime.
/// </summary>
/// <typeparam name="TSPD">The procedure-declaration interface the server implements.</typeparam>
/// <typeparam name="TCPD">The procedure-declaration interface the client implements.</typeparam>
public abstract class HubBase<TSPD, TCPD> : HubBase
    where TSPD : IServerProcedureDeclarations
    where TCPD : IClientProcedureDeclarations
{
    /// <summary>Initializes the hub with the session factory.</summary>
    protected HubBase(Func<HubBase, ISession> sessionFactory)
        : base(sessionFactory)
    {
    }
}

/// <summary>
/// The round-trip RPC runtime: outgoing calls (CallId allocation, response wait, timeouts), incoming
/// dispatch (concurrency cap), and disconnection cleanup. Only the generated hub stubs use this class's
/// protected API — user code does not touch it directly.
/// </summary>
public abstract class HubBase : IHubBase, IDisposable
{
    // Mutable only so session resume (F08) can rebind this hub to a reconnect's session. Written under Volatile and
    // only between sessions (the old one is already dead), so hot-path reads stay plain.
    ISession _session;

    /// <summary>One pair of inbound tables, replaced as a unit so a reader that takes the holder once always sees a
    /// matching action/mode pair (two separate reference writes could mix a new table with the previous one under a
    /// weak memory model). The holder is immutable; the dictionaries inside stay mutable because hand-built hubs
    /// register through the protected surfaces — which is exactly why every hub needs its OWN empty pair: a shared
    /// static one would let one hub's direct registration serve another hub's inbound requests.</summary>
    sealed class MethodTable
    {
        public static MethodTable CreateEmpty()
            => new(new Dictionary<int, Func<byte[], Task<byte[]>>>(), new Dictionary<int, RpcDeliveryMode>(), null, false);

        public MethodTable(
            Dictionary<int, Func<byte[], Task<byte[]>>> actions,
            Dictionary<int, RpcDeliveryMode> modes,
            Dictionary<int, string>? names,
            bool usesCallContext)
        {
            Actions = actions;
            Modes = modes;
            Names = names;
            UsesCallContext = usesCallContext;
        }

        public Dictionary<int, Func<byte[], Task<byte[]>>> Actions { get; }
        public Dictionary<int, RpcDeliveryMode> Modes { get; }

        /// <summary>MethodId → contract method name, for the <c>method</c> metric tag. Null for hand-built hubs.</summary>
        public Dictionary<int, string>? Names { get; }

        /// <summary>
        /// True when at least one inbound handler declared an <c>RpcCallContext</c> parameter. Gates the
        /// ambient-context write on the receive path, so hubs without one pay nothing for it.
        /// </summary>
        public bool UsesCallContext { get; }
    }

    MethodTable _methodTable = MethodTable.CreateEmpty();

    /// <summary>MethodId → handler delegate (payload bytes → response payload bytes).</summary>
    protected Dictionary<int, Func<byte[], Task<byte[]>>> MethodCallActions => Volatile.Read(ref _methodTable).Actions;

    /// <summary>Incoming MethodId → delivery mode used when sending the response or error (matched to the request's mode).</summary>
    protected Dictionary<int, RpcDeliveryMode> MethodDeliveryModes => Volatile.Read(ref _methodTable).Modes;

    /// <summary>Snapshot of the pair, for a reader that must use one consistent action/mode set.</summary>
    MethodTable InboundMethodTable => Volatile.Read(ref _methodTable);

    /// <summary>Next CallId. 0 is reserved for one-way and is never allocated.</summary>
    int _nextCallId;

    sealed class PendingCall
    {
        public PendingCall(TaskCompletionSource<byte[]> tcs, long deadlineTimestamp, TimeSpan effectiveTimeout)
        {
            Tcs = tcs;
            DeadlineTimestamp = deadlineTimestamp;
            EffectiveTimeout = effectiveTimeout;
        }

        public TaskCompletionSource<byte[]> Tcs { get; }

        /// <summary>
        /// Monotonic deadline (<see cref="System.Diagnostics.Stopwatch">Stopwatch</see> ticks). 0 means unlimited (excluded from timeout scans).
        /// Wall-clock time is never read here: a clock step (NTP correction, VM resume) must not stretch or cut an RPC deadline.
        /// </summary>
        public long DeadlineTimestamp { get; }

        /// <summary>The budget actually applied to this call (hub default or per-call override) — used in the expiry message.</summary>
        public TimeSpan EffectiveTimeout { get; }
    }

    readonly ConcurrentDictionary<uint, PendingCall> _pendingCalls = new();

    /// <summary>
    /// Approximate number of entries in <see cref="_pendingCalls"/> — the cap check reads this instead of
    /// <c>ConcurrentDictionary.Count</c> (a full bucket scan under locks on every send). Adjusted only after a
    /// successful add/remove, so a concurrent completion can make it briefly differ from the table size.
    /// </summary>
    int _pendingCount;

    Timer? _timeoutTimer;
    readonly object _timeoutTimerGate = new();

    /// <summary>
    /// Approximate number of entries in <see cref="_pendingCalls"/> with a bounded deadline (deadline &gt; 0). The
    /// timeout scan's parking decision reads this counter instead of enumerating the wait table under
    /// <see cref="_timeoutTimerGate"/> — that enumeration held the lock for a full bucket scan, serializing every
    /// sender behind the 1 Hz tick. A concurrent completion can make it briefly overstate the table, which only
    /// defers the parking decision to the next tick (the timer is never returned while a timed wait is registered).
    /// </summary>
    int _timedPendingCount;

    /// <summary>The approved default for <see cref="MaxConcurrentIncoming"/> — a finite cap, not unlimited.</summary>
    const int DefaultMaxConcurrentIncoming = 32;

    /// <summary>
    /// The incoming gate. It exists from construction because the default cap is finite; it becomes <c>null</c> only
    /// when a caller opts into 0 (unlimited) — the unlimited path therefore stays supported.
    /// </summary>
    SemaphoreSlim? _incomingGate = new(DefaultMaxConcurrentIncoming, DefaultMaxConcurrentIncoming);
    int _maxConcurrentIncoming = DefaultMaxConcurrentIncoming;

    /// <summary>Serializes gate publication (<see cref="MaxConcurrentIncoming"/>, <see cref="Dispose"/>) — never taken by the receive path.</summary>
    readonly object _incomingGateLock = new();

    /// <summary>The approved default for <see cref="MaxPendingCalls"/> — a finite cap, not unlimited.</summary>
    const int DefaultMaxPendingCalls = 256;

    int _maxPendingCalls = DefaultMaxPendingCalls;

    /// <summary>Receive dispatches that have been admitted and not yet finished (drain bookkeeping).</summary>
    int _inFlightIncoming;

    /// <summary>One-way drain latch (0 = accepting, 1 = draining). Written before the in-flight count is read.</summary>
    int _draining;

    /// <summary>Completes when a drain has observed the in-flight count at zero; created by the first <see cref="DrainAsync"/>.</summary>
    TaskCompletionSource<bool>? _drainCompleted;

    /// <summary>Serializes drain publication and the zero-count completion — never taken by the receive hot path.</summary>
    readonly object _drainGate = new();

    /// <summary>
    /// Whether the remote response for <see cref="RpcErrorCode.Unhandled"/> errors carries the exception
    /// detail (<c>ex.Message</c>). Default <c>true</c> (existing behavior — convenient when developing
    /// between trusted peers). When <c>false</c>, a fixed message is sent instead of the internal exception
    /// text (which can leak paths and internal state) — recommended for internet-exposed endpoints. The
    /// server-side <c>Trace</c> log is always written regardless of this setting.
    /// </summary>
    public bool SendErrorDetails { get; set; } = true;

    int _disconnectRaised;

    /// <summary>
    /// 1 once <see cref="Dispose"/> claimed the hub. An <c>Interlocked</c> flag, not a bool: two shutdown paths (listener
    /// stop and the app's <c>using</c>) reach <see cref="Dispose"/> concurrently, and a check-then-set let both through —
    /// double disconnect, double gate disposal. Read through <see cref="Volatile"/> everywhere else.
    /// </summary>
    int _disposedFlag;

    /// <summary>
    /// 1 once <see cref="SetMethodTable"/> published the generated inbound table. The generated constructor registers RPC
    /// handlers in its BODY, while the base constructor has already opened the session (the receive loop starts there), so
    /// a request that arrives inside that window finds an empty table. A retryable <see cref="RpcErrorCode.Overloaded"/> is
    /// the truthful answer there — reporting <see cref="RpcErrorCode.UnknownMethod"/> for a method that is about to exist
    /// makes the caller give up on a call that would have succeeded.
    /// </summary>
    int _inboundTablePublished;

    /// <summary>
    /// The maximum wait for an outgoing RPC response. Default 30 seconds. <see cref="Timeout.InfiniteTimeSpan"/>
    /// or a value of 0 or less means unlimited. Expired calls complete with <see cref="TimeoutException"/>.
    /// </summary>
    /// <remarks>Ticks are read and written as volatile to prevent TimeSpan tearing on 32-bit platforms (Unity IL2CPP).</remarks>
    public TimeSpan RpcTimeout
    {
        get => new TimeSpan(Volatile.Read(ref _rpcTimeoutTicks));
        set => Volatile.Write(ref _rpcTimeoutTicks, value.Ticks);
    }

    long _rpcTimeoutTicks = TimeSpan.FromSeconds(30).Ticks;

    /// <summary>
    /// The cap on concurrent incoming processing. Default 32; 0 means unlimited (the previous default — set it
    /// explicitly to restore unbounded concurrency). When exceeded, non-one-way requests receive a
    /// <see cref="RpcErrorCode.Overloaded"/> error and one-way requests are dropped. While the hub is draining
    /// (<see cref="DrainAsync"/>), every new request takes the same rejection path regardless of this cap.
    /// </summary>
    /// <remarks>Set right after connecting or while idle. Re-arming the semaphore against in-flight executions is not supported:
    /// executions already under way keep their old slot and the new cap applies from the next request on. A request that overlaps
    /// a reset (its gate was disposed between the read and the wait) skips the cap and is processed normally — answering it
    /// outranks the limit. It used to be dropped without any response, leaving the caller waiting for its own timeout.</remarks>
    public int MaxConcurrentIncoming
    {
        get => Volatile.Read(ref _maxConcurrentIncoming);
        set
        {
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            SemaphoreSlim? next = value > 0 ? new SemaphoreSlim(value, value) : null;
            lock (_incomingGateLock)
            {
                // Publish the new gate before disposing the previous one: the receive path reads the reference
                // without the lock, so publishing first keeps the disposed-reference window as short as possible
                // (the receive path tolerates it either way — see ProcessRequestAsync).
                SemaphoreSlim? previous = _incomingGate;
                Volatile.Write(ref _incomingGate, next);
                Volatile.Write(ref _maxConcurrentIncoming, value);
                previous?.Dispose();
            }
        }
    }

    /// <summary>
    /// The cap on concurrently pending outgoing RPCs (CallIds awaiting a response). Default 256; 0 means unlimited
    /// (the previous default — set it explicitly to restore unbounded pending calls).
    /// At the cap, a new call fails immediately with <see cref="InvalidOperationException"/> instead of queueing
    /// (fail-fast) — it cuts unbounded growth of the wait table (memory exhaustion) against a peer that never
    /// answers. A momentary overshoot slightly beyond the cap is possible due to the check-then-register race
    /// (approximate enforcement); the check reads an Interlocked counter rather than the wait table's actual size.
    /// </summary>
    public int MaxPendingCalls
    {
        get => _maxPendingCalls;
        set
        {
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            _maxPendingCalls = value;
        }
    }

    /// <summary>Raised when the connection ends (once per hub). Pending calls have already been failed by the time this runs.</summary>
    public event Action? Disconnected;

    /// <summary>
    /// Raised for every transport drop while <see cref="RpcEndpointOptions.SessionResume"/> is active: the hub keeps
    /// running and rebinds to a reconnected session, so <see cref="Disconnected"/> does not fire for the gap. Read the
    /// cause <see cref="LastDisconnectReason"/>. A resume that gives up ends the hub normally (<see cref="Disconnected"/>,
    /// pending calls failed with <c>SessionLost</c>).
    /// </summary>
    public event Action<Exception?>? SessionLost;

    /// <summary>
    /// The last observed disconnection cause (sibling proposal P4 operational signal — identifies
    /// <see cref="DisconnectReason.FlowControl"/> backpressure, etc.). <c>null</c> before disconnection.
    /// Read it inside a <see cref="Disconnected"/> handler (instead of extending event args — keeps the
    /// signature stable).
    /// </summary>
    public DisconnectReason? LastDisconnectReason { get; private set; }

    /// <summary>
    /// Whether the <see cref="Disconnected"/> event has already fired (remote disconnect, <see cref="Disconnect()"/>,
    /// or <see cref="Dispose"/> completed). The event fires once per hub lifetime, so <b>a hub that disconnected
    /// before you subscribed cannot deliver the event</b> — an observable signal for immediate reclamation on
    /// listener sides and for late subscribers to check first.
    /// </summary>
    public bool IsDisconnected => Volatile.Read(ref _disconnectRaised) != 0;

    /// <summary>Outgoing calls currently waiting for a response (the same counter the pending-call cap checks).</summary>
    public int PendingCallCount => Volatile.Read(ref _pendingCount);

    /// <summary>Inbound requests currently executing (including their response send) and inbound streams being served.</summary>
    public int InFlightRequestCount => Volatile.Read(ref _inFlightIncoming);

    /// <summary>Initializes the hub by opening its session through the factory.</summary>
    protected HubBase(Func<HubBase, ISession> sessionFactory)
    {
        if (sessionFactory is null)
        {
            throw new ArgumentNullException(nameof(sessionFactory));
        }

        _session = sessionFactory.Invoke(this);

        // F07a: the stream channel is a session event, not a message handler, so the hub subscribes once per session. A
        // session whose pipeline has no Streams configured never raises it, so this costs a null-event add by default.
        SubscribeStreamChannel(_session);
    }

    /// <summary>The transport entry point, also used to observe session events. Protected surface used by generated code.</summary>
    protected internal ISession Session => _session;

    /// <summary>Publishes the generated inbound method table in one step. The generated <c>RegisterRpcHandlers</c> method calls
    /// this with fully built dictionaries, so a receive thread never observes a partially filled table.</summary>
    /// <remarks>Replaces (does not merge with) whatever the tables held before — direct <c>Add</c>/indexer registration is only
    /// for hand-built hubs and the test doubles. The two dictionaries are published as ONE holder reference
    /// (<c>Volatile.Write</c>), so under a weak memory model (ARM64, Unity IL2CPP) a reader can never pair the new action
    /// table with the previous mode table; the receive path takes the holder once per request for the same reason.</remarks>
    protected void SetMethodTable(
        Dictionary<int, Func<byte[], Task<byte[]>>> methodCallActions,
        Dictionary<int, RpcDeliveryMode> methodDeliveryModes)
        => PublishMethodTable(methodCallActions, methodDeliveryModes, null, false);

    /// <summary>
    /// Publishes the generated inbound method table together with its method names (metric tags) and the flag that says
    /// whether any handler takes an <c>RpcCallContext</c>. Generated hubs call this overload;
    /// <see cref="SetMethodTable"/> keeps hand-built hubs and test doubles working unchanged.
    /// </summary>
    protected void PublishMethodTable(
        Dictionary<int, Func<byte[], Task<byte[]>>> methodCallActions,
        Dictionary<int, RpcDeliveryMode> methodDeliveryModes,
        Dictionary<int, string>? methodNames,
        bool usesCallContext)
    {
        if (methodCallActions is null)
        {
            throw new ArgumentNullException(nameof(methodCallActions));
        }

        if (methodDeliveryModes is null)
        {
            throw new ArgumentNullException(nameof(methodDeliveryModes));
        }

        // One reference write publishes both tables together; a reader therefore sees the new pair or the old pair.
        Volatile.Write(ref _methodTable, new MethodTable(methodCallActions, methodDeliveryModes, methodNames, usesCallContext));

        // Published only AFTER the table: a request that observes readiness is guaranteed to snapshot the new table.
        Volatile.Write(ref _inboundTablePublished, 1);
    }

    /// <summary>The contract method name for <paramref name="methodId"/>, or <c>#id</c> when the hub published no names.</summary>
    static string MethodNameOf(MethodTable table, int methodId)
    {
        Dictionary<int, string>? names = table.Names;
        return names is not null && names.TryGetValue(methodId, out string? name) ? name : "#" + methodId.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Whether an inbound request may be resolved against <paramref name="table"/>. See <see cref="_inboundTablePublished"/> for
    /// the constructor window. A hub that registers through the protected dictionaries instead of <see cref="SetMethodTable"/>
    /// (hand-built hubs, test doubles) counts as ready as soon as its table holds a handler — without that, every such hub
    /// would answer Overloaded for its whole lifetime. The count read is approximate under concurrent registration, which can
    /// only pick UnknownMethod over Overloaded for a request that raced the very first Register call.
    /// </summary>
    bool IsInboundTableReady(MethodTable table)
        => Volatile.Read(ref _inboundTablePublished) != 0 || table.Actions.Count > 0;

    // ---- peer contract & feature negotiation (F04) ----

    /// <summary>Sentinel for "no hello received yet" — <see cref="RpcContract.Version"/> is never negative.</summary>
    const int NoPeerHello = -1;

    /// <summary>
    /// Intersection of this end's and the peer's feature bits. <see cref="RpcPeerFeatures.None"/> until a hello arrives.
    /// </summary>
    /// <remarks>
    /// Read-only view of the negotiation result; it never changes the wire path on its own. This is the per-connection
    /// answer: with <c>RpcHost</c> every accepted peer is a separate hub, so read it here rather than on the shared
    /// <see cref="RpcEndpointOptions.PeerFeatures"/>.
    /// </remarks>
    public RpcPeerFeatures PeerFeatures => (RpcPeerFeatures)Volatile.Read(ref _negotiatedFeatures);

    /// <summary>
    /// The feature bits this end advertises on the hello. F07a's download-stream bit is advertised only when the endpoint
    /// configured <see cref="RpcEndpointOptions.Streams"/>: an endpoint that never enabled the stream channel keeps the
    /// pre-F07 feature set on the wire, so the negotiation result of an existing deployment does not change.
    /// </summary>
    RpcPeerFeatures LocalFeatures
    {
        get
        {
            RpcPeerFeatures features = RpcContract.LocalFeatures;
            return _endpointOptions?.Streams is null
                ? features
                : features | RpcPeerFeatures.DownloadStreams | RpcPeerFeatures.UploadStreams;
        }
    }

    int _negotiatedFeatures;
    int _helloSent;
    int _helloAckSent;
    int _contractEvaluated;
    readonly object _contractGate = new();
    int _peerContractVersion = NoPeerHello;
    string? _peerContractHash;
    string? _contractHash;
    RpcEndpointOptions? _endpointOptions;

    /// <summary>
    /// Completes when this connection's negotiation stops being <i>pending</i> — a hello/ack was processed, or the
    /// connection ended. Completion says "no longer pending", never "streams agreed": a waiter re-reads
    /// <see cref="PeerFeatures"/>. Per connection, so a new session completes this one and installs a fresh signal.
    /// </summary>
    TaskCompletionSource<bool> _negotiationSettled = NewNegotiationSignal();

    static TaskCompletionSource<bool> NewNegotiationSignal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Whether this connection negotiates at all — without a hello, no feature bit can ever arrive.</summary>
    bool NegotiationExpected => _endpointOptions?.EnableFeatureNegotiation == true;

    /// <summary>Wakes every negotiation waiter without claiming any feature was granted.</summary>
    void SettleNegotiation() => Volatile.Read(ref _negotiationSettled).TrySetResult(true);

    /// <summary>Bound for the negotiation wait when <see cref="RpcTimeout"/> is unlimited: a gate must give up.</summary>
    static readonly TimeSpan NegotiationWaitFallback = TimeSpan.FromSeconds(10);

    /// <summary>
    /// True when <paramref name="feature"/> is shared with the peer, waiting while the negotiation is still in flight.
    /// </summary>
    /// <remarks>
    /// A hello is an ordinary message, so the peer's first stream frame can reach a serving gate before the hello is
    /// read: evaluating the gate first aborted a stream the peer was entitled to, because a connection whose hello is
    /// still queued looked exactly like one that never negotiates (F07c). The wait is bounded by
    /// <see cref="RpcTimeout"/> — <see cref="NegotiationWaitFallback"/> when that is unlimited — and a connection that
    /// ends wakes it, so a peer that never answers fails the call instead of holding it forever. Both "settled without
    /// the bit" and "never answered" return false: the caller must not continue into an unagreed stream either way.
    /// </remarks>
    async ValueTask<bool> AwaitPeerFeatureAsync(RpcPeerFeatures feature, CancellationToken cancellationToken)
    {
        if ((PeerFeatures & feature) == feature)
        {
            return true;
        }

        // No hello was sent and none is expected here, so no bit can arrive: the verdict is final and waiting would only
        // add latency to a refusal that is already certain.
        if (!NegotiationExpected)
        {
            return false;
        }

        TaskCompletionSource<bool> signal = Volatile.Read(ref _negotiationSettled);
        if (!signal.Task.IsCompleted)
        {
            TimeSpan budget = RpcTimeout;
            if (budget == Timeout.InfiniteTimeSpan || budget <= TimeSpan.Zero)
            {
                budget = NegotiationWaitFallback;
            }

            using var waitGate = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task expiry = Task.Delay(budget, waitGate.Token);
            await Task.WhenAny(signal.Task, expiry).ConfigureAwait(false);
            // Stops the timer now instead of leaving it scheduled for a wait that already ended.
            waitGate.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
        }

        return (PeerFeatures & feature) == feature;
    }

    /// <summary>
    /// Refuses a stream call this connection has not agreed to, before a single stream frame is written (F07c).
    /// </summary>
    /// <remarks>
    /// Refusing locally is not politeness: an endpoint with no stream channel treats the first stream frame as a protocol
    /// error and drops the whole session, so a premature frame would cost the connection, not just the stream. The peer's
    /// hello may still be queued when the caller makes its first stream call right after connect, so the gate waits for it
    /// (bounded, see <see cref="AwaitPeerFeatureAsync"/>) instead of guessing either way.
    /// </remarks>
    async ValueTask RequirePeerStreamFeatureAsync(RpcPeerFeatures feature, string direction, CancellationToken cancellationToken)
    {
        if (await AwaitPeerFeatureAsync(feature, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        string reason = Volatile.Read(ref _peerContractVersion) == NoPeerHello
            ? "the peer never completed its feature negotiation on this connection"
            : "the peer did not advertise the stream bit in its feature negotiation";

        throw new NotSupportedException(
            $"The peer cannot take {direction} streams: {reason}. RpcEndpointOptions.Streams must be assigned on both ends " +
            "with EnableFeatureNegotiation = true.");
    }

    /// <summary>Hub ids are process-local and monotonic; 0 is never handed out so a filter can treat it as "unknown".</summary>
    static long s_nextConnectionId;

    readonly long _connectionId = Interlocked.Increment(ref s_nextConnectionId);

    /// <summary>
    /// Attaches the endpoint options this hub belongs to — the connect/listen path calls it right after construction, so
    /// <see cref="RpcEndpointOptions.RejectContractMismatch"/> and <see cref="RpcEndpointOptions.EnableFeatureNegotiation"/> are
    /// readable here. The negotiation result is <b>not</b> written back: one server options instance is shared by every
    /// accepted peer, so it has no single value — read <see cref="PeerFeatures"/> on this hub instead. Runtime plumbing:
    /// only call it yourself when you build a hub without <c>RpcClient</c>/<c>RpcHost</c>.
    /// </summary>
    public void AttachEndpointOptions(RpcEndpointOptions endpointOptions)
    {
        if (endpointOptions is null)
        {
            throw new ArgumentNullException(nameof(endpointOptions));
        }

        _endpointOptions = endpointOptions;
        Volatile.Write(ref _receiverFilter, endpointOptions.ReceiverFilter);

        // F06/F08 bundles are validated here, once, so a misconfiguration fails at connect time instead of silently
        // refusing every call later.
        RpcPeerIdentityOptions? identity = endpointOptions.PeerIdentity;
        if (identity is not null)
        {
            if (!endpointOptions.EnableFeatureNegotiation)
            {
                throw new InvalidOperationException(
                    "RpcEndpointOptions.PeerIdentity requires EnableFeatureNegotiation — without the hello exchange no identity " +
                    "is ever sent, so a listener that required one would refuse every call it received.");
            }

            Volatile.Write(ref _identityRequired, identity.IsVerificationRequired ? 1 : 0);
        }

        // Streams/negotiation compatibility is validated in RpcEndpointOptions.ToTcpTransportOptions (the one gate both
        // ConnectAsync and ListenAsync pass through before any hub exists), so it fails at connect time, not per peer.

        if (endpointOptions.SessionResume is { } resume)
        {
            _resumeOptions = resume;
            // Populated before the latch: a call that reads the enabled flag must find the table it registers into.
            Volatile.Write(ref _resendInfo, new ConcurrentDictionary<uint, ResendDescriptor>());
            Volatile.Write(ref _resumeEnabled, 1);
        }

        // The generated constructor publishes the contract before this call (RpcClient/RpcHost attach the options right
        // after the hub factory runs), so the hello held back by the option gate is sent here. A contract published later
        // sends it from PublishContract instead. Both orders are covered; only one EndpointOptions wins the race.
        if (endpointOptions.EnableFeatureNegotiation && _contractHash is not null)
        {
            SendHello();
        }
    }

    /// <summary>
    /// Identifies the connection this hub represents — one hub owns one session, so on a server this is the peer's
    /// connection and on a client it is the client's own. Process-local, monotonic, stable for the hub's lifetime;
    /// it is what a <c>ReceiverFilter</c> receives as its first argument.
    /// </summary>
    public long ConnectionId => _connectionId;

    Func<long, string, string, bool>? _receiverFilter;

    /// <summary>
    /// Consults <see cref="RpcEndpointOptions.ReceiverFilter"/> for one outgoing one-way call. Generated stubs call this
    /// before they build the payload, so a filtered push allocates nothing. No filter (the default) = always send.
    /// A filter that throws rejects that one call and counts it — it never propagates into the caller's frame.
    /// </summary>
    /// <param name="methodName">Contract method name, for the predicate and the drop counter.</param>
    /// <returns>True when the call should go on the wire.</returns>
    protected bool ShouldSendToPeer(string methodName)
    {
        Func<long, string, string, bool>? filter = Volatile.Read(ref _receiverFilter);
        if (filter is null)
        {
            return true;
        }

        bool send;
        try
        {
            send = filter(_connectionId, GetType().Name, methodName);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError(
                $"RPC receiver filter threw for {methodName} on connection {_connectionId}: {ex}");
            Observability.RpcMetrics.RequestDropped("receiver_filter_error");
            return false;
        }

        if (!send)
        {
            Observability.RpcMetrics.RequestDropped("receiver_filter");
        }

        return send;
    }

    /// <summary>
    /// Declares this hub's contract and sends the peer hello. Generated hubs call it from <c>RegisterRpcHandlers</c> with a
    /// descriptor covering both contracts (sorted <c>MethodId=signature-hash</c> entries), which is then aggregated into the
    /// 16-hex hash carried on the wire. A hub that never calls this behaves like a legacy peer: no hello, no features.
    /// </summary>
    protected void PublishContract(string contractDescriptor)
    {
        // Volatile: the hello thread reads it outside this frame (see EvaluateContract).
        Volatile.Write(ref _contractHash, RpcContract.ComputeHash(contractDescriptor));
        EvaluateContract();
        SendHello();
    }

    void SendHello()
    {
        // A rejected peer is already gone (EvaluateContract disconnected it): a hello now would be a send onto a dead
        // session that reports success. Negotiate guards the ack the same way.
        if (_contractMismatchRejected)
        {
            return;
        }

        // Opt-in (default off) — the mixed-deployment guarantee. A 3.7.0 peer has no handler for message id 3 and drops
        // the connection when one arrives, so an endpoint that did not ask for negotiation must never put a hello on the
        // wire. Checked before the one-shot flag: a hello withheld here must still be sendable once the options arrive.
        if (_endpointOptions?.EnableFeatureNegotiation != true)
        {
            return;
        }

        if (Interlocked.Exchange(ref _helloSent, 1) != 0)
        {
            return;
        }

        SendNegotiationMessage(new RpcPeerHelloMessage(RpcContract.Version, (uint)LocalFeatures, LocalContractHash()));
    }

    void SendHelloAck()
    {
        if (Interlocked.Exchange(ref _helloAckSent, 1) != 0)
        {
            return;
        }

        SendNegotiationMessage(new RpcPeerHelloAckMessage(RpcContract.Version, (uint)LocalFeatures, LocalContractHash()));
    }

    string LocalContractHash() => _contractHash ?? RpcContract.UnhashedContract;

    /// <summary>
    /// Sends a negotiation message without awaiting it — the hub may still be inside its constructor, so blocking is not an
    /// option. A failure is traced, never thrown: an unreachable peer must not stop the hub from being usable.
    /// </summary>
    void SendNegotiationMessage(object message)
    {
        try
        {
            Task send = _session.SendAsync(message, RpcDeliveryMode.ReliableOrdered.ToSendOptions());
            if (!send.IsCompletedSuccessfully)
            {
                _ = ObserveSendAsync(send);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"RPC peer negotiation message could not be sent: {ex.Message}");
        }
    }

    static async Task ObserveSendAsync(Task send)
    {
        try
        {
            await send.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"RPC peer negotiation message failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Handles the peer's hello and answers with a hello-ack — regardless of <see cref="RpcEndpointOptions.EnableFeatureNegotiation"/>
    /// on this side. Receiving is always safe: only a build that knows the hello sends one, so the peer already understands
    /// the ack, and answering is what lets a 3.8 endpoint opted out of negotiation still take part in one it was offered.
    /// </summary>
    public void OnReceivePeerHelloMessage(RpcPeerHelloMessage message)
        => Negotiate(message.ContractVersion, message.FeatureFlags, message.ContractHash, replyWithAck: true);

    /// <summary>Handles the peer's hello-ack (the answer side never answers again).</summary>
    public void OnReceivePeerHelloAckMessage(RpcPeerHelloAckMessage message)
        => Negotiate(message.ContractVersion, message.FeatureFlags, message.ContractHash, replyWithAck: false);

    void Negotiate(int contractVersion, uint featureFlags, string? contractHash, bool replyWithAck)
    {
        // Only the intersection is enabled — a feature one end does not advertise is silently off, never an error.
        var shared = (RpcPeerFeatures)(featureFlags & (uint)LocalFeatures);
        Volatile.Write(ref _negotiatedFeatures, (int)shared);
        // Wakes a gate that is waiting for this verdict — after the write above, so a woken waiter cannot read 0.
        SettleNegotiation();
        // Hash first, then the version: EvaluateContract serializes on _contractGate and only reads the hash once the
        // version says a hello arrived, so the pair it compares is always the one that hello carried.
        _peerContractHash = contractHash;
        Volatile.Write(ref _peerContractVersion, contractVersion);
        // Not written back to _endpointOptions: the server shares one options instance across every accepted peer, so a
        // value there would only be "whichever peer negotiated last". PeerFeatures on this hub is the per-peer answer.

        EvaluateContract();

        // After EvaluateContract, which may have disconnected this peer (RejectContractMismatch): acking then would be a
        // send onto a dead session and would tell the peer the negotiation succeeded.
        if (replyWithAck && !_contractMismatchRejected)
        {
            SendHelloAck();
        }

        if (_contractMismatchRejected)
        {
            return;
        }

        // F06: a listener that requires identity refuses a peer that cannot even negotiate it, instead of admitting it and
        // refusing every call it makes.
        if (_identityRequired != 0 && (PeerFeatures & RpcPeerFeatures.PeerIdentity) == 0)
        {
            RejectPeerIdentity("The peer does not support peer-identity negotiation.");
            return;
        }

        // Identity travels after the ack: both ends now know the shared feature set, so a peer that did not advertise
        // the identity bit never receives a message id it does not register.
        SendPeerIdentity();

        // B1: a resume holds its resends for exactly this point. Identity closes the handshake, so replaying now puts every
        // resent request behind the frame a listener verifies before it accepts one — replaying from ReattachSession put
        // the request first and a listener with RequirePeerIdentity answered PermissionDenied. Consumed after the early
        // returns on purpose: a refused session leaves its calls parked for the next one. Held calls stay bounded — the
        // peer always acks a hello, the call's own budget keeps counting (ScanTimeouts), and AbandonSessionResume fails them.
        if (Interlocked.Exchange(ref _resumeAfterNegotiation, 0) != 0)
        {
            ResumePendingCalls();
        }
    }

    bool _contractMismatchRejected;

    /// <summary>
    /// Compares version and hash once both sides are known (our contract may be published after the peer's hello arrives,
    /// so either event can be the one that completes the comparison). A mismatch is not fatal by default: it counts on
    /// <c>rpc.peer.contract_mismatch</c>, logs once, and lets the calls through.
    /// </summary>
    void EvaluateContract()
    {
        // Runs from PublishContract and from Negotiate, on different threads. Without a serializing point the two can
        // each read the other's half as "not there yet" (publish sees no hello, hello sees no local hash), both return,
        // and the comparison is lost for the connection's lifetime. Each side writes its own value before entering the
        // gate, so whichever enters second sees both — one of them always settles _contractEvaluated.
        bool versionMismatch;
        bool hashMismatch;
        int peerVersion;
        string? peerHash;
        string? localHash;

        lock (_contractGate)
        {
            if (_contractEvaluated != 0)
            {
                return;
            }

            peerVersion = Volatile.Read(ref _peerContractVersion);

            // Our own hash only exists after PublishContract: hold off rather than silently skipping the hash half.
            // A hub that never publishes has no contract to compare and never reports one.
            localHash = Volatile.Read(ref _contractHash);
            if (peerVersion == NoPeerHello || localHash is null)
            {
                return;
            }

            _contractEvaluated = 1;
            peerHash = _peerContractHash;
            versionMismatch = peerVersion != RpcContract.Version;
            hashMismatch = !string.IsNullOrEmpty(peerHash) && !string.Equals(peerHash, localHash, StringComparison.Ordinal);
        }

        if (!versionMismatch && !hashMismatch)
        {
            return;
        }

        Observability.RpcMetrics.PeerContractMismatch();
        System.Diagnostics.Trace.TraceWarning(
            $"RPC peer contract mismatch on {GetType().Name}: peer version {peerVersion} / hash '{peerHash}', " +
            $"local version {RpcContract.Version} / hash '{localHash}'. Calls continue unless RpcEndpointOptions.RejectContractMismatch is set.");

        // Outside the gate: Disconnect raises user handlers, which must never run while the gate is held.
        if (_endpointOptions?.RejectContractMismatch == true)
        {
            _contractMismatchRejected = true;
            Disconnect();
        }
    }

    // ---- peer identity (F06) ----

    /// <summary>
    /// The peer's application identity as verified against <see cref="RpcPeerIdentityOptions"/>. Null while the identity
    /// has not been negotiated or the peer presented none. This is not transport authentication — the certificate is the
    /// communication layer's job; this is what the peer <i>claims</i>, checked against this end's allowlist.
    /// </summary>
    public string? PeerId { get; private set; }

    /// <summary>The peer's role as presented, or null when it presented none.</summary>
    public string? PeerRole { get; private set; }

    /// <summary>Why this peer's identity was refused. Non-null means the session is being closed because of it.</summary>
    public string? PeerIdentityRejectionReason { get; private set; }

    /// <summary>
    /// True once the peer's identity was accepted. A peer that presented none stays false — which is what refuses its
    /// calls when <see cref="RpcPeerIdentityOptions.IsVerificationRequired"/> is on.
    /// </summary>
    public bool IsPeerIdentityVerified => Volatile.Read(ref _peerIdentityVerified) != 0;

    int _peerIdentityVerified;
    int _peerIdentityReceived;
    int _identitySent;
    int _identityRequired;
    int _peerIdentityRejected;

    /// <summary>
    /// Sends this end's identity once per connection, and only when the peer advertised
    /// <see cref="RpcPeerFeatures.PeerIdentity"/> and this endpoint configured one. A peer that never advertises it is a
    /// pre-4.0 peer and receives nothing it does not register.
    /// </summary>
    void SendPeerIdentity()
    {
        if (_contractMismatchRejected || Volatile.Read(ref _peerIdentityRejected) != 0)
        {
            return;
        }

        RpcPeerIdentityOptions? identity = _endpointOptions?.PeerIdentity;
        if (identity is null || (string.IsNullOrEmpty(identity.PeerId) && string.IsNullOrEmpty(identity.PeerRole)))
        {
            return;
        }

        if ((PeerFeatures & RpcPeerFeatures.PeerIdentity) == 0)
        {
            return;
        }

        if (Interlocked.Exchange(ref _identitySent, 1) != 0)
        {
            return;
        }

        SendNegotiationMessage(new RpcPeerIdentityMessage(identity.PeerId ?? string.Empty, identity.PeerRole ?? string.Empty));
    }

    /// <summary>
    /// Handles the peer's identity — the gate that decides whether this connection keeps running. The presented values are
    /// checked against this end's allowlist; a refusal answers with the reason and then closes the session.
    /// </summary>
    public void OnReceivePeerIdentityMessage(RpcPeerIdentityMessage message)
    {
        if ((PeerFeatures & RpcPeerFeatures.PeerIdentity) == 0)
        {
            // Never negotiated on this connection, yet the message arrived: a forged or replayed frame, not a peer feature.
            RejectPeerIdentity("An identity message arrived outside the negotiated feature set.");
            return;
        }

        if (Interlocked.Exchange(ref _peerIdentityReceived, 1) != 0)
        {
            // An identity cannot change mid-session: a second one is a replay or an attempt to swap identities after a check.
            RejectPeerIdentity("A second peer identity arrived for the same session.");
            return;
        }

        string? rejection = _endpointOptions?.PeerIdentity?.ValidatePresented(message.PeerId, message.PeerRole);
        if (rejection is not null)
        {
            RejectPeerIdentity(rejection);
            return;
        }

        PeerId = message.PeerId;
        PeerRole = message.PeerRole;
        Volatile.Write(ref _peerIdentityVerified, 1);
        SendNegotiationMessage(new RpcPeerIdentityAckMessage(true, string.Empty));
    }

    /// <summary>Handles the peer's verdict on the identity this end presented. A refusal ends the session with the peer's reason.</summary>
    public void OnReceivePeerIdentityAckMessage(RpcPeerIdentityAckMessage message)
    {
        if (message.Accepted)
        {
            return;
        }

        string reason = string.IsNullOrEmpty(message.Reason) ? "The peer rejected this identity." : message.Reason;
        PeerIdentityRejectionReason = reason;
        System.Diagnostics.Trace.TraceWarning($"RPC peer rejected this identity on {GetType().Name}: {reason}");
        Disconnect();
    }

    /// <summary>
    /// Refuses the peer: records the reason, tells the peer why (flush first, so the reason is actually on the wire before
    /// the session goes down) and then closes the connection.
    /// </summary>
    void RejectPeerIdentity(string reason)
    {
        if (Interlocked.Exchange(ref _peerIdentityRejected, 1) != 0)
        {
            return;
        }

        PeerIdentityRejectionReason = reason;
        System.Diagnostics.Trace.TraceWarning($"RPC peer identity refused on {GetType().Name}: {reason}");
        _ = RefuseIdentityAsync(reason);
    }

    async Task RefuseIdentityAsync(string reason)
    {
        try
        {
            await _session.SendAndFlushAsync(
                new RpcPeerIdentityAckMessage(false, reason),
                RpcDeliveryMode.ReliableOrdered.ToSendOptions(),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"RPC identity rejection could not be sent: {ex.Message}");
        }
        finally
        {
            Disconnect();
        }
    }

    // ---- session resume (F08) ----

    /// <summary>True when this hub was started with <see cref="RpcEndpointOptions.SessionResume"/>.</summary>
    public bool IsSessionResumeEnabled => Volatile.Read(ref _resumeEnabled) != 0;

    int _resumeEnabled;
    int _resumeAbandoned;

    /// <summary>
    /// Set by <see cref="ReattachSession"/> when the new session still owes a negotiation: the resends wait for
    /// <see cref="Negotiate"/> to close the handshake. See the B1 notes there and at the end of <see cref="Negotiate"/>.
    /// </summary>
    int _resumeAfterNegotiation;
    RpcSessionResumeOptions? _resumeOptions;
    IDisposable? _resumeDriver;
    ConcurrentDictionary<uint, ResendDescriptor>? _resendInfo;

    /// <summary>What replaying one in-flight call on a new session needs.</summary>
    sealed class ResendDescriptor
    {
        public ResendDescriptor(int methodId, byte[] parameterData, RpcDeliveryMode mode, bool v2Layout,
            bool hadWireDeadline)
        {
            MethodId = methodId;
            ParameterData = parameterData;
            Mode = mode;
            V2Layout = v2Layout;
            HadWireDeadline = hadWireDeadline;
        }

        public int MethodId { get; }

        public byte[] ParameterData { get; }

        public RpcDeliveryMode Mode { get; }

        /// <summary>
        /// The layout the first attempt used. A peer that understood the V2 request before the drop understands it after,
        /// and the new hello may still be in flight when the resend goes out.
        /// </summary>
        public bool V2Layout { get; }

        /// <summary>
        /// Whether the first attempt carried a wire deadline (budget feature negotiated and an explicit per-call budget).
        /// Recorded because the resend cannot re-derive it: <see cref="ResetNegotiationForNewSession"/> clears the
        /// negotiated features until the new hello is answered, and reading them there turned every resent deadline into 0.
        /// </summary>
        public bool HadWireDeadline { get; }
    }

    /// <summary>
    /// Ties the resume driver (the client's reconnect loop) to this hub's lifetime: disposing the hub stops the attempts.
    /// Runtime plumbing — only the client connect path calls it, and only when resume is enabled.
    /// </summary>
    public void AttachSessionResumeDriver(IDisposable driver)
    {
        if (driver is null)
        {
            throw new ArgumentNullException(nameof(driver));
        }

        Interlocked.Exchange(ref _resumeDriver, driver)?.Dispose();
    }

    /// <summary>
    /// Binds a reconnected session to this hub. Same hub object, same state: callers keep the reference they got from
    /// <c>ConnectAsync</c>, and the hello/identity exchange runs again because it is per connection. Runtime plumbing —
    /// the resume driver calls it; calling it on a live session would strand that session.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The hub is disposed.</exception>
    /// <exception cref="InvalidOperationException">Resume is not enabled for this hub.</exception>
    public void ReattachSession(ISession session)
    {
        if (session is null)
        {
            throw new ArgumentNullException(nameof(session));
        }

        if (Volatile.Read(ref _disposedFlag) != 0)
        {
            throw new ObjectDisposedException(GetType().Name);
        }

        if (Volatile.Read(ref _resumeEnabled) == 0)
        {
            throw new InvalidOperationException("Session resume is not enabled for this hub.");
        }

        // Volatile: the field is read without a lock from the send paths, and this write must be visible to them.
        Volatile.Write(ref _session, session);
        // The stream event belongs to the session, so the reconnect must re-subscribe on the new one.
        SubscribeStreamChannel(session);
        ResetNegotiationForNewSession();

        if (_endpointOptions?.EnableFeatureNegotiation == true)
        {
            // B1: contract, features and identity are per session, so the replay waits for the handshake to close on the
            // new one — Negotiate sends the identity frame last and replays from there. Resending here put the request in
            // front of the identity and a listener that requires it answered PermissionDenied.
            Volatile.Write(ref _resumeAfterNegotiation, 1);
            SendHello();
            return;
        }

        // Negotiation is off: contract and identity are not per-session state here, so there is nothing to wait for.
        ResumePendingCalls();
    }

    /// <summary>
    /// Ends a resume that cannot succeed (the driver gave up). Pending calls fail with <c>SessionLost</c>, and
    /// <see cref="Disconnected"/> fires once — a resumed hub ends exactly like an ordinary one.
    /// </summary>
    public void AbandonSessionResume(string reason)
    {
        if (Interlocked.Exchange(ref _resumeAbandoned, 1) != 0)
        {
            return;
        }

        // Off before Disconnected is raised, so the session's own notification cannot start another reconnect.
        Volatile.Write(ref _resumeEnabled, 0);
        string message = string.IsNullOrEmpty(reason) ? "The RPC session could not be resumed." : reason;
        System.Diagnostics.Trace.TraceWarning($"RPC session resume abandoned on {GetType().Name}: {message}");
        FailPendingCallsWithSessionLost(message);
        RaiseDisconnected();
    }

    /// <summary>
    /// Settles every waiting call with <c>SessionLost</c> and the caller's reason. Distinct from
    /// <see cref="CancelPendingCalls"/>, which reports the generic disconnect exception a non-resumable hub has always used.
    /// </summary>
    void FailPendingCallsWithSessionLost(string message)
    {
        foreach (var pair in _pendingCalls)
        {
            if (_pendingCalls.TryRemove(pair.Key, out PendingCall? pending))
            {
                ReleasePendingCounters(pending);
                pending.Tcs.TrySetException(new RpcFaultException(pair.Key, RpcErrorCode.SessionLost, message));
            }
        }
    }

    /// <summary>
    /// Clears everything the previous connection negotiated. The hello/ack pair, the contract verdict and the identity are
    /// per connection; keeping the old values would let a reconnected session inherit a verdict nobody re-proved.
    /// </summary>
    void ResetNegotiationForNewSession()
    {
        lock (_contractGate)
        {
            _peerContractHash = null;
            Volatile.Write(ref _peerContractVersion, NoPeerHello);
            _contractEvaluated = 0;
        }

        Volatile.Write(ref _negotiatedFeatures, 0);
        // The next connection negotiates from scratch, so it gets a fresh pending signal; the old one wakes (a stream call
        // parked on the previous session must not inherit a verdict nobody re-proved).
        Interlocked.Exchange(ref _negotiationSettled, NewNegotiationSignal()).TrySetResult(true);
        Volatile.Write(ref _helloSent, 0);
        Volatile.Write(ref _helloAckSent, 0);
        _contractMismatchRejected = false;
        Volatile.Write(ref _identitySent, 0);
        Volatile.Write(ref _peerIdentityReceived, 0);
        Volatile.Write(ref _peerIdentityVerified, 0);
        Volatile.Write(ref _peerIdentityRejected, 0);
        PeerId = null;
        PeerRole = null;
        PeerIdentityRejectionReason = null;
    }

    /// <summary>
    /// Settles the calls that were in flight when the session dropped: a call the application declared idempotent is
    /// replayed on the new session with its remaining budget, everything else fails with <c>SessionLost</c>.
    /// </summary>
    void ResumePendingCalls()
    {
        ConcurrentDictionary<uint, ResendDescriptor>? resendable = Volatile.Read(ref _resendInfo);
        foreach (var pair in _pendingCalls)
        {
            // Key-only read: a call answered between the enumeration and here keeps its outcome.
            if (!_pendingCalls.TryGetValue(pair.Key, out PendingCall? pending))
            {
                continue;
            }

            if (resendable is not null && resendable.TryGetValue(pair.Key, out ResendDescriptor? descriptor))
            {
                _ = ResendCallAsync(pair.Key, pending, descriptor);
                continue;
            }

            if (_pendingCalls.TryRemove(pair.Key, out PendingCall? nonResendable))
            {
                ReleasePendingCounters(nonResendable);
                nonResendable.Tcs.TrySetException(new RpcFaultException(pair.Key, RpcErrorCode.SessionLost,
                    "The RPC session was lost and the call was not resendable."));
            }
        }
    }

    async Task ResendCallAsync(uint callId, PendingCall pending, ResendDescriptor descriptor)
    {
        long wireDeadline = 0;
        if (pending.DeadlineTimestamp > 0)
        {
            // The budget is the call's, not the session's: time spent disconnected counts against it.
            double remainingSeconds = (pending.DeadlineTimestamp - System.Diagnostics.Stopwatch.GetTimestamp())
                / (double)System.Diagnostics.Stopwatch.Frequency;
            if (remainingSeconds <= 0)
            {
                // Same verdict as the timeout scan, only sooner (the scan ticks once a second).
                if (_pendingCalls.TryRemove(callId, out PendingCall? expired))
                {
                    ReleasePendingCounters(expired);
                    expired.Tcs.TrySetException(new TimeoutException($"RPC call {callId} timed out after {pending.EffectiveTimeout}."));
                }

                return;
            }

            // B2: the descriptor's flag, not PeerFeatures — the reattach zeroed the negotiated features, so the feature
            // test alone dropped the deadline of every resend (ADR-0007 decision 10: the budget travels with the call).
            if (descriptor.HadWireDeadline)
            {
                wireDeadline = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + (long)(remainingSeconds * 1000);
            }
        }

        try
        {
            object request = descriptor.V2Layout
                ? new ProcedureCallRequestMessageV2(callId, descriptor.MethodId, descriptor.ParameterData, wireDeadline)
                : new ProcedureCallRequestMessage(callId, descriptor.MethodId, descriptor.ParameterData);
            await Volatile.Read(ref _session).SendAsync(request, descriptor.Mode.ToSendOptions()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Observability.RpcMetrics.CallFailed(MetricHubName, "resend_failed");
            if (_pendingCalls.TryRemove(callId, out PendingCall? failed))
            {
                ReleasePendingCounters(failed);
                failed.Tcs.TrySetException(new RpcFaultException(callId, RpcErrorCode.SessionLost,
                    $"The call could not be resent on the re-established session: {ex.Message}"));
            }
        }
    }

    // ---- cancellation, deadline budget & ambient call context (F02) ----

    static readonly AsyncLocal<RpcCallContext> _callContext = new();

    /// <summary>In-flight cancellable calls by wire call id (V2 requests only).</summary>
    readonly ConcurrentDictionary<long, CallState> _inFlightCalls = new();

    /// <summary>Per-call cancellation state; <see cref="Expired"/> marks a call whose budget was gone on arrival.</summary>
    sealed class CallState
    {
        public CallState(long callId)
        {
            CallId = callId;
            Source = new CancellationTokenSource();
        }

        public long CallId { get; }

        public CancellationTokenSource Source { get; }

        /// <summary>True only for <see cref="ExpiredCall"/>: the handler must not run at all.</summary>
        public bool Expired { get; init; }

        /// <summary>
        /// 1 once the caller cancelled (a cancel message) or the session dropped — distinguishes <c>Cancelled</c> from a
        /// deadline <c>Timeout</c>.
        /// </summary>
        public int RemoteCancelled;

        /// <summary>True only for <see cref="DuplicateCall"/>: the id is already in flight, so this call must not run.</summary>
        public bool Duplicate { get; init; }

        public static CallState ExpiredCall() => new(0) { Expired = true };

        public static CallState DuplicateCall() => new(0) { Duplicate = true };
    }

    /// <summary>
    /// Everything the dispatch core needs, independent of which request message carried it — one core means the
    /// cancellable layout cannot drift from the original one, and the struct costs nothing on the heap.
    /// </summary>
    public readonly struct RequestEnvelope
    {
        /// <summary>Describes one inbound request.</summary>
        public RequestEnvelope(long callId, int methodId, byte[] parameterData, long deadlineUnixMs, bool cancellable)
        {
            CallId = callId;
            MethodId = methodId;
            ParameterData = parameterData;
            DeadlineUnixMs = deadlineUnixMs;
            Cancellable = cancellable;
        }

        /// <summary>Wire call id; 0 means one-way.</summary>
        public long CallId { get; }

        /// <summary>The <c>[RemoteProcedure]</c> MethodId.</summary>
        public int MethodId { get; }

        /// <summary>Serialized parameters.</summary>
        public byte[] ParameterData { get; }

        /// <summary>Deadline as Unix milliseconds; 0 = none.</summary>
        public long DeadlineUnixMs { get; }

        /// <summary>Whether this request takes part in cancellation/deadline tracking.</summary>
        public bool Cancellable { get; }

        /// <summary>
        /// Responses carry a 32-bit call id; our ids come from a 32-bit counter, so this cast is exact. A request whose id
        /// does not fit is refused at the receive boundary (<see cref="FitsResponseCallId"/>), so this never truncates.
        /// </summary>
        public uint ResponseCallId => (uint)CallId;
    }

    /// <summary>The ambient context of the inbound call running on this logical flow.</summary>
    protected RpcCallContext CurrentCallContext => _callContext.Value;

    /// <summary>
    /// Remaining budget in ms; 0 when the deadline already passed, -1 when the call has none. A budget beyond
    /// <see cref="int.MaxValue"/> ms saturates at <see cref="int.MaxValue"/>: the wire deadline has no upper bound, and the
    /// value feeds a <c>CancelAfter</c> timer that cannot represent more than the platform maximum (~49.7 days) anyway.
    /// </summary>
    static long RemainingBudgetMs(long deadlineUnixMs)
    {
        if (deadlineUnixMs <= 0)
        {
            return -1;
        }

        long remaining = deadlineUnixMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // Saturated, not truncated: the result becomes a CancelAfter timer, and an unbounded wire value would otherwise
        // overflow TimeSpan.FromMilliseconds or exceed CancelAfter's maximum — an Unhandled error on a legitimate call.
        // A positive budget stays positive, so saturation can never be mistaken for the already-expired (0) case.
        return remaining > 0 ? Math.Min(remaining, int.MaxValue) : 0;
    }

    /// <summary>Registers the call for cancellation/deadline tracking, or reports that it must not run at all.</summary>
    CallState? BeginInboundCall(RequestEnvelope envelope)
    {
        // A one-way request (call id 0) can be neither answered nor cancelled, so it holds no state: no CallState, no
        // CancellationTokenSource, no deadline timer, no dictionary entry. Both request layouts end up here and the rule is
        // enforced here, so it cannot be lost by an entry point handing over a stale flag.
        if (!envelope.Cancellable || envelope.CallId == 0)
        {
            return null;
        }

        long remaining = RemainingBudgetMs(envelope.DeadlineUnixMs);
        if (remaining == 0)
        {
            return CallState.ExpiredCall();
        }

        var state = new CallState(envelope.CallId);
        if (remaining > 0)
        {
            state.Source.CancelAfter(TimeSpan.FromMilliseconds(remaining));
        }

        // Add, never replace: with an indexer a duplicated id silently overwrote the live call, leaking its source and
        // handing the peer's cancel to the wrong handler. The duplicate is refused and answered ValidationFailed.
        if (!_inFlightCalls.TryAdd(envelope.CallId, state))
        {
            state.Source.Dispose();
            return CallState.DuplicateCall();
        }

        return state;
    }

    void EndInboundCall(long callId, CallState? state)
    {
        if (state is null || state.Expired || state.Duplicate)
        {
            return;
        }

        // Removes only this instance: a call refused as a duplicate must not be able to drop the state that won. The
        // key-only TryRemove overload cannot express that, so this is the dictionary's conditional (key + value) removal.
        ((ICollection<KeyValuePair<long, CallState>>)_inFlightCalls).Remove(new KeyValuePair<long, CallState>(callId, state));
        state.Source.Dispose();
    }

    /// <summary>
    /// Wire deadline for the <see cref="RpcPeerFeatures.DeadlineBudget"/> feature. Only an explicit per-call timeout
    /// travels — the hub default <see cref="RpcTimeout"/> stays a local limit, so the default send keeps its old shape.
    /// </summary>
    long ComputeWireDeadline(TimeSpan? explicitTimeout)
        => explicitTimeout is { } budget && CarriesWireDeadline(explicitTimeout)
            ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + (long)budget.TotalMilliseconds
            : 0;

    /// <summary>
    /// Whether a request is sent with a wire deadline. Split out of <see cref="ComputeWireDeadline"/> because the resend
    /// has to remember the answer (<see cref="ResendDescriptor.HadWireDeadline"/>) instead of asking the negotiated
    /// features again on a session that has not finished negotiating.
    /// </summary>
    bool CarriesWireDeadline(TimeSpan? explicitTimeout)
        => (PeerFeatures & RpcPeerFeatures.DeadlineBudget) != 0 &&
           explicitTimeout is { } budget &&
           budget != Timeout.InfiniteTimeSpan &&
           budget > TimeSpan.Zero;

    /// <summary>Best effort: the local wait is already over, so nothing waits on this send. Coalesced by the caller.</summary>
    void SendCallCancel(uint callId)
    {
        try
        {
            Task send = _session.SendAsync(new ProcedureCallCancelMessage(callId), RpcDeliveryMode.ReliableOrdered.ToSendOptions());
            if (!send.IsCompletedSuccessfully)
            {
                _ = ObserveSendAsync(send);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"RPC cancel message could not be sent: {ex.Message}");
        }
    }

    /// <summary>Sends a one-way request. CallId is fixed at 0 (no wait-table entry).</summary>
    protected async Task SendRPC(int methodId, byte[] parameterData, RpcDeliveryMode mode)
    {
        const uint callId = 0;
        var request = new ProcedureCallRequestMessage(callId, methodId, parameterData);
        await _session.SendAsync(request, mode.ToSendOptions()).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a request and waits for the response bytes, completing on response, error, timeout,
    /// cancellation, or disconnection. If <paramref name="cancellationToken"/> is cancelled, the wait
    /// completes as cancelled and the slot is released (the already-sent request is not recalled; a late
    /// response is ignored because no wait entry remains).
    /// </summary>
    protected Task<byte[]> RequestRPC(int methodId, byte[] parameterData, RpcDeliveryMode mode,
        CancellationToken cancellationToken = default)
        => RequestRPC(methodId, parameterData, mode, null, cancellationToken);

    /// <summary>
    /// Per-call timeout variant. When <paramref name="timeout"/> is null, the hub default
    /// (<see cref="RpcTimeout"/>) applies; a value applies that budget to this call only (gives slow
    /// batch calls a generous limit while everything else keeps the hub default). Interpretation matches
    /// the hub knob — <see cref="Timeout.InfiniteTimeSpan"/> or 0 or less waits indefinitely for this call.
    /// </summary>
    protected async Task<byte[]> RequestRPC(int methodId, byte[] parameterData, RpcDeliveryMode mode,
        TimeSpan? timeout, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        int pendingCap = Volatile.Read(ref _maxPendingCalls);
        if (pendingCap > 0 && Volatile.Read(ref _pendingCount) >= pendingCap)
        {
            throw new InvalidOperationException(
                $"Outgoing RPC pending-call capacity ({pendingCap}) reached — the peer is not answering fast enough.");
        }

        uint callId = AllocateCallId();
        var waitResponse = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        TimeSpan effectiveTimeout = timeout ?? RpcTimeout;
        long deadline = ComputeDeadlineTimestamp(effectiveTimeout);

        // Counted BEFORE the entry becomes visible to the timeout scan. Counting after the add opened a window where
        // the scan could remove the entry and decrement a counter that had not been incremented yet — an under-count
        // that let the scan park the timer while another timed wait was registered, leaving that wait permanently
        // un-timed-out. Over-counting briefly is harmless: it only delays the park by one tick.
        Interlocked.Increment(ref _pendingCount);
        if (deadline > 0)
        {
            Interlocked.Increment(ref _timedPendingCount);
        }

        if (!_pendingCalls.TryAdd(callId, new PendingCall(waitResponse, deadline, effectiveTimeout)))
        {
            Interlocked.Decrement(ref _pendingCount);
            if (deadline > 0)
            {
                Interlocked.Decrement(ref _timedPendingCount);
            }

            throw new InvalidOperationException($"The call id {callId} is already in use.");
        }

        // F08: remember what a resend would need — but only for a call the application declared idempotent, so a mutation
        // is never replayed on its behalf. Registered before the send, so a drop during the send is already covered.
        if (Volatile.Read(ref _resendInfo) is { } resendable && _resumeOptions!.IsIdempotentCall(MetricHubName, methodId))
        {
            resendable[callId] = new ResendDescriptor(methodId, parameterData, mode,
                PeerFeatures != RpcPeerFeatures.None, CarriesWireDeadline(timeout));
        }

        CancellationTokenRegistration cancellation = default;
        try
        {
            if (cancellationToken.CanBeCanceled)
            {
                // Cancellation only ends the wait — it does not recall the sent request. Late responses hit no wait entry and are ignored.
                cancellation = cancellationToken.Register(() =>
                {
                    if (_pendingCalls.TryRemove(callId, out var cancelled))
                    {
                        ReleasePendingCounters(cancelled);
                        cancelled.Tcs.TrySetCanceled(cancellationToken);

                        // Coalesced by the removal above: at most one cancel message per call, and only when both ends
                        // negotiated the feature (an old peer never sees a message it does not know).
                        if ((PeerFeatures & RpcPeerFeatures.Cancellation) != 0)
                        {
                            SendCallCancel(callId);
                        }
                    }
                });
            }

            if (deadline > 0)
            {
                EnsureTimeoutTimer();
            }

            try
            {
                if (PeerFeatures != RpcPeerFeatures.None)
                {
                    // Negotiated: the V2 layout carries the id the peer can cancel and the deadline it must respect.
                    await _session.SendAsync(
                        new ProcedureCallRequestMessageV2(callId, methodId, parameterData, ComputeWireDeadline(timeout)),
                        mode.ToSendOptions()).ConfigureAwait(false);
                }
                else
                {
                    var request = new ProcedureCallRequestMessage(callId, methodId, parameterData);
                    await _session.SendAsync(request, mode.ToSendOptions()).ConfigureAwait(false);
                }
            }
            catch
            {
                // The caller keeps seeing the exception; the metric records that the request never left this process.
                Observability.RpcMetrics.CallFailed(MetricHubName, "send_failed");
                throw;
            }

            return await waitResponse.Task.ConfigureAwait(false);
        }
        finally
        {
            cancellation.Dispose();

            if (Volatile.Read(ref _resendInfo) is { } outstandingResends)
            {
                outstandingResends.TryRemove(callId, out _);
            }

            // Decrement only when this call actually removed the entry — a response/timeout/cancel that won the
            // race already decremented (a second decrement would inflate the effective cap).
            if (_pendingCalls.TryRemove(callId, out var removed))
            {
                ReleasePendingCounters(removed);
            }
        }
    }

    /// <summary>
    /// Deadline on the monotonic clock. <see cref="DateTime.UtcNow"/> was the deadline base, so a system time step moved
    /// every pending deadline with it — a backward step (NTP correction) delayed timeouts, a forward one expired healthy
    /// calls. Ticks and the budget are both converted through double: the product of a long frequency and a long tick
    /// count overflows in principle, the double keeps the precision that matters (sub-microsecond at any real budget).
    /// </summary>
    static long ComputeDeadlineTimestamp(TimeSpan effective)
    {
        if (effective == Timeout.InfiniteTimeSpan || effective <= TimeSpan.Zero)
        {
            return 0;
        }

        double deadline = System.Diagnostics.Stopwatch.GetTimestamp()
            + (effective.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
        return deadline >= long.MaxValue ? long.MaxValue : (long)deadline;
    }

    /// <summary>One shared scan timer (1s tick). No per-call CTS is ever created.</summary>
    /// <remarks>
    /// Double-checked: a live timer needs no action, so the steady state (every send with a timer already running)
    /// does not touch <see cref="_timeoutTimerGate"/> at all. Only creation — and the idle park in
    /// <see cref="ParkTimeoutTimerIfIdle"/> — takes the lock.
    /// </remarks>
    void EnsureTimeoutTimer()
    {
        if (Volatile.Read(ref _timeoutTimer) is not null)
        {
            return;
        }

        lock (_timeoutTimerGate)
        {
            // Re-checked under the lock: the parker can null the field between the fast-path read and here.
            if (_timeoutTimer is not null || Volatile.Read(ref _disposedFlag) != 0)
            {
                return;
            }

            Volatile.Write(ref _timeoutTimer, CreateTimeoutTimer());
        }
    }

    Timer CreateTimeoutTimer()
        => new(static state => ((HubBase)state!).ScanTimeouts(), this, dueTime: 1000, period: 1000);

    void ScanTimeouts()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (var pair in _pendingCalls)
        {
            long deadline = pair.Value.DeadlineTimestamp;
            if (deadline <= 0 || deadline > now)
            {
                continue;
            }

            if (_pendingCalls.TryRemove(pair.Key, out var pending))
            {
                ReleasePendingCounters(pending);
                pending.Tcs.TrySetException(
                    new TimeoutException($"RPC call {pair.Key} timed out after {pending.EffectiveTimeout}."));
            }
        }

        ParkTimeoutTimerIfIdle();
    }

    /// <summary>
    /// Idle parking — when no deadline-bounded wait (deadline &gt; 0) remains, return the timer. Peers with only
    /// unlimited (long-poll) calls also park (unlimited calls are not scanned, so ticks would be pure overhead).
    /// This kills both the idle cost of a 1 Hz tick lingering for the server's lifetime after a single reverse
    /// call, and the leak where a missed Dispose pins the hub via the timer.
    /// </summary>
    /// <remarks>
    /// Lock order: <see cref="_timeoutTimerGate"/> only, and only for the park decision — the wait table is never
    /// enumerated here (that scan under the same lock serialized every sender behind the tick). The decision reads
    /// <see cref="_timedPendingCount"/>. The add site counts before publishing the entry and rolls back if the add
    /// fails, so the count can only be transiently high (one tick's delay) — never low while a wait is registered,
    /// which is what would strand a timeout. The remove sites decrement once, after a successful removal.
    /// Park/re-create race: <see cref="EnsureTimeoutTimer"/> re-checks the field inside this lock, and the field is
    /// nulled here before the old timer is disposed. The residual case is a sender whose lock-free fast path read a
    /// live timer while this park was in flight and whose timed wait was registered after the counter check — the
    /// re-check below sees that wait and re-arms, so a registered timed call can never be left without a timer.
    /// </remarks>
    void ParkTimeoutTimerIfIdle()
    {
        lock (_timeoutTimerGate)
        {
            if (Volatile.Read(ref _disposedFlag) != 0)
            {
                return;
            }

            Timer? timer = _timeoutTimer;
            if (Volatile.Read(ref _timedPendingCount) > 0)
            {
                // A timed wait exists, so a timer must exist: re-arm when it is missing instead of returning, which
                // would strand that wait without a timeout.
                if (timer is null)
                {
                    Volatile.Write(ref _timeoutTimer, CreateTimeoutTimer());
                }

                return;
            }

            if (timer is null)
            {
                return;
            }

            Volatile.Write(ref _timeoutTimer, null);
            timer.Dispose();

            if (Volatile.Read(ref _timedPendingCount) > 0)
            {
                Volatile.Write(ref _timeoutTimer, CreateTimeoutTimer());
            }
        }
    }

    /// <summary>Returns a removed wait entry's counters — called only after a successful removal, so each entry is counted out exactly once.</summary>
    void ReleasePendingCounters(PendingCall removed)
    {
        Interlocked.Decrement(ref _pendingCount);
        if (removed.DeadlineTimestamp > 0)
        {
            Interlocked.Decrement(ref _timedPendingCount);
        }
    }

    uint AllocateCallId()
    {
        uint id;
        do
        {
            id = (uint)Interlocked.Increment(ref _nextCallId);
        }
        while (id == 0);

        return id;
    }

    /// <summary>
    /// Fire-and-forget: each request runs as an independent task (no processing queue), so execution order is not
    /// preserved. Does not occupy the transport callback thread. In-flight executions are tracked only for
    /// <see cref="DrainAsync"/> — <see cref="Dispose"/> still does not wait for them.
    /// </summary>
    public void OnReceiveRPCRequestMessage(ProcedureCallRequestMessage message)
    {
        _ = ProcessRequestAsync(message);
    }

    /// <summary>
    /// Receives a request in the negotiated layout (cancellable, carrying a deadline).
    /// Overloads <see cref="IHubBase.OnReceiveRPCRequestMessage(ProcedureCallRequestMessageV2)"/> on purpose: the
    /// interface member has a default (empty) body so third-party hubs keep compiling, and a differently named
    /// member would leave that default in place — the message would then be dropped without any error.
    /// </summary>
    public void OnReceiveRPCRequestMessage(ProcedureCallRequestMessageV2 message)
    {
        // ARCH-013: the request carries a 64-bit id but every response carries a 32-bit one (see ResponseCallId). A peer
        // sending an id outside that range would have its answer truncated onto another call — or onto 0, the one-way
        // sentinel — so the frame is refused and the peer dropped instead of corrupting state.
        if (!FitsResponseCallId(message.CallId))
        {
            System.Diagnostics.Trace.TraceWarning(
                $"RPC request on {GetType().Name} carried call id {message.CallId}, outside the 32-bit response range; " +
                "the peer is disconnected.");
            Observability.RpcMetrics.RequestDropped("invalid_call_id");
            Disconnect();
            return;
        }

        // One-way requests arrive through this layout too, and id 0 says so: there is no response channel to answer on and
        // no peer-side cancel that could ever name the call, so nothing is registered for it. Passing cancellable:true for
        // id 0 charged every one-way request a CallState, its CancellationTokenSource and a dictionary insert that no
        // reader could ever observe (PERF, 3.8.1).
        _ = ProcessRequestAsync(new RequestEnvelope(message.CallId, message.MethodId, message.ParameterData,
            message.DeadlineUnixMs, cancellable: message.CallId != 0));
    }

    /// <summary>
    /// Whether a wire call id fits the 32-bit response layout — 0 (one-way) up to <see cref="uint.MaxValue"/>. That range
    /// is the documented limit of the 3.8 wire format: the protocol's response message carries a 32-bit call id.
    /// </summary>
    static bool FitsResponseCallId(long callId) => callId >= 0 && callId <= uint.MaxValue;

    /// <summary>
    /// Cancels an in-flight call. Unknown ids are ignored: the call may have finished a moment ago, and a peer that
    /// never negotiated the feature keeps sending requests without this message.
    /// </summary>
    public void OnReceiveProcedureCallCancelMessage(ProcedureCallCancelMessage message)
    {
        if (!_inFlightCalls.TryGetValue(message.CallId, out CallState? state))
        {
            return;
        }

        Interlocked.Exchange(ref state.RemoteCancelled, 1);
        try
        {
            state.Source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The call completed between the lookup and the cancel — normal race, nothing left to stop.
        }
    }

    /// <summary>
    /// Fire-and-forget dispatch and the request firewall in one method. Any exception escaping the body below becomes an
    /// unobserved task exception (gate disposal racing server shutdown or session teardown, Overloaded error sends onto
    /// a dead session, etc.); this catch turns it into a Trace entry, including residual exceptions on the normal
    /// shutdown path. Exposes the dispatch task as observable via protected (for dual observation in tests — generated
    /// stubs do not use it either; not intended for direct user calls).
    /// <para>
    /// The dispatch body is inlined here instead of living in a second async method. Every await that is not completed
    /// synchronously pays for its enclosing async method twice — a boxed state machine and a continuation record on the
    /// awaited task — so a wrapper awaiting a separate core charged that twice per suspended request: 438 B measured
    /// before this merge, 319 B after (BenchmarkDotNet, <c>Document/03-Reference/Performance.md</c>). One method, one
    /// suspension point. A request that never suspends allocates neither, so the fast path is unchanged at 104 B.
    /// </para>
    /// </summary>
    protected Task ProcessRequestAsync(ProcedureCallRequestMessage message)
        => ProcessRequestAsync(new RequestEnvelope(message.CallId, message.MethodId, message.ParameterData, 0, cancellable: false));

    /// <summary>Dispatch core shared by both request layouts (see <see cref="RequestEnvelope"/>).</summary>
    protected async Task ProcessRequestAsync(RequestEnvelope envelope)
    {
        CallState? callState = null;

        // Instrumentation state for this call lives on the heap, in one object allocated only while a collector is
        // attached; with no listener it stays null and costs this state machine's box a single reference. Its seven
        // locals (hub, method, start timestamp, flag, activity, status, code) used to be box fields of their own, paid by
        // every suspending dispatch whether or not anything was listening.
        Observability.InboundCallMetrics? metrics = null;

        try
        {
            bool oneWay = envelope.CallId == 0;
            // Readiness is sampled BEFORE the holder snapshot: SetMethodTable publishes the table first and the flag second, so
            // "ready" observed here guarantees the snapshot below is the published table, never the pre-registration empty one.
            bool tableReady = IsInboundTableReady(Volatile.Read(ref _methodTable));
            // One holder snapshot for the whole request: the handler, the response mode and every error answer — including
            // the drain/capacity rejections below — come from the same publication.
            MethodTable table = InboundMethodTable;

            // Counted BEFORE the drain latch is read: a drain that observes a zero count can then never complete while
            // this request is still about to run — the request either sees the latch and answers Overloaded, or the drain
            // sees a non-zero count and waits for it. A request that runs during normal operation only pays these two
            // Interlocked operations (no allocation).
            Interlocked.Increment(ref _inFlightIncoming);

            if (Volatile.Read(ref _draining) != 0)
            {
                Observability.RpcMetrics.RequestDropped("draining");
                try
                {
                    // Draining refuses new work: a one-way request has no response channel, so it is dropped.
                    if (!oneWay)
                    {
                        await SendErrorAsync(envelope.ResponseCallId, RpcErrorCode.Overloaded,
                            "The hub is draining — no new requests are accepted.", ResolveMode(table, envelope.MethodId)).ConfigureAwait(false);
                    }
                }
                finally
                {
                    EndInFlightRequest();
                }

                return;
            }

            if (!tableReady)
            {
                Observability.RpcMetrics.RequestDropped("table_not_ready");
                try
                {
                    // Same rejection shape as the drain gate: a one-way request has no response channel, so it is dropped.
                    if (!oneWay)
                    {
                        await SendErrorAsync(envelope.ResponseCallId, RpcErrorCode.Overloaded,
                            "The hub is still registering its RPC handlers — retry the call.", ResolveMode(table, envelope.MethodId)).ConfigureAwait(false);
                    }
                }
                finally
                {
                    EndInFlightRequest();
                }

                return;
            }

            // F06: a listener that requires identity refuses work until the peer proved who it is. Same shape as the drain
            // gate — a one-way request has no response channel, so it is dropped. A peer that cannot negotiate identity at
            // all never gets this far: Negotiate rejects it at the hello.
            if (Volatile.Read(ref _identityRequired) != 0 && Volatile.Read(ref _peerIdentityVerified) == 0)
            {
                Observability.RpcMetrics.RequestDropped("identity_unverified");
                try
                {
                    if (!oneWay)
                    {
                        await SendErrorAsync(envelope.ResponseCallId, RpcErrorCode.PermissionDenied,
                            "The peer identity has not been verified for this session.", ResolveMode(table, envelope.MethodId)).ConfigureAwait(false);
                    }
                }
                finally
                {
                    EndInFlightRequest();
                }

                return;
            }

            // Lock-free reference read: the setter publishes the new gate before disposing the previous one, so the
            // captured reference is either live or disposed (the rare case handled in the wait below).
            SemaphoreSlim? gate = Volatile.Read(ref _incomingGate);
            bool slotHeld = false;
            bool gateSkipped = false;

            if (gate is not null)
            {
                try
                {
                    slotHeld = await gate.WaitAsync(0).ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    // A MaxConcurrentIncoming reset disposed this gate between the read above and the wait. Answering
                    // the caller outranks the cap: run this request without a slot (the new setting applies from the
                    // next request). Letting the exception escape would drop the response — the caller would wait for
                    // its own timeout and a one-way request would vanish silently.
                    gateSkipped = true;
                }

                if (!slotHeld && !gateSkipped)
                {
                    Observability.RpcMetrics.RequestDropped("overloaded");
                    try
                    {
                        if (!oneWay)
                        {
                            await SendErrorAsync(envelope.ResponseCallId, RpcErrorCode.Overloaded,
                                "Hub is at MaxConcurrentIncoming capacity.", ResolveMode(table, envelope.MethodId)).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        EndInFlightRequest();
                    }

                    return;
                }
            }

            try
            {
                // Registered before authorization, so a cancel that arrives while the hook is still deciding is not lost:
                // the caller may cancel from the moment it sent the request, not from the moment we started the handler.
                callState = BeginInboundCall(envelope);

                if (callState is { Duplicate: true })
                {
                    // Same id twice in flight: the first call keeps the id, the second is refused rather than replacing it.
                    Observability.RpcMetrics.RequestDropped("duplicate_call_id");

                    if (!oneWay)
                    {
                        await SendErrorAsync(envelope.ResponseCallId, RpcErrorCode.ValidationFailed,
                            $"The call id {envelope.CallId} is already in flight.", ResolveMode(table, envelope.MethodId)).ConfigureAwait(false);
                    }

                    return;
                }

                // Authorization — decided before the method lookup so even the existence of a rejected method is not revealed.
                if (!await AuthorizeRequestAsync(envelope.MethodId).ConfigureAwait(false))
                {
                    Observability.RpcMetrics.RequestDropped("unauthorized");

                    if (!oneWay)
                    {
                        await SendErrorAsync(envelope.ResponseCallId, RpcErrorCode.PermissionDenied,
                            $"The call to method {envelope.MethodId} is not authorized for this peer.",
                            ResolveMode(table, envelope.MethodId)).ConfigureAwait(false);
                    }

                    return;
                }

                // One holder snapshot per request: the action and the response mode always come from the same publication.
                // (the snapshot was taken at the top, before the gate wait)
                if (!table.Actions.TryGetValue(envelope.MethodId, out Func<byte[], Task<byte[]>>? action) || action is null)
                {
                    Observability.RpcMetrics.RequestDropped("unknown_method");

                    if (!oneWay)
                    {
                        await SendErrorAsync(envelope.ResponseCallId, RpcErrorCode.UnknownMethod,
                            $"The method {envelope.MethodId} does not exist.", ResolveMode(table, envelope.MethodId)).ConfigureAwait(false);
                    }

                    return;
                }

                // Expiry is decided before the add, so an expired call was never registered (EndInboundCall ignores it).
                // A one-way request (id 0) holds no state at all, so its budget — when the sender set one — is re-read
                // here; without this it would be the one path that runs past a spent deadline.
                if (callState is { Expired: true } || (oneWay && RemainingBudgetMs(envelope.DeadlineUnixMs) == 0))
                {
                    // The budget was already gone on arrival: the handler never runs, the call is answered once.
                    Observability.RpcMetrics.RequestDropped("deadline_expired");

                    if (!oneWay)
                    {
                        await SendErrorAsync(envelope.ResponseCallId, RpcErrorCode.Timeout,
                            "The call's deadline had already passed when it arrived.", ResolveMode(table, envelope.MethodId)).ConfigureAwait(false);
                    }

                    return;
                }

                // Null while nothing listens — the state the wire path runs in by default, and the one that must allocate
                // nothing. The guard is repeated here so the method name, which allocates a "#id" tag for a hand-built
                // registration table, is only resolved when a collector will actually read it.
                if (Observability.RpcMetrics.AnyListener)
                {
                    metrics = Observability.InboundCallMetrics.TryBegin(MetricHubName, MethodNameOf(table, envelope.MethodId));
                }

                byte[] result;
                try
                {
                    if (table.UsesCallContext)
                    {
                        // Only hubs that declare an RpcCallContext parameter pay for the ambient write.
                        _callContext.Value = new RpcCallContext(
                            envelope.CallId,
                            callState?.Source.Token ?? CancellationToken.None,
                            RpcCallContext.DeadlineFromUnixMs(envelope.DeadlineUnixMs));
                    }

                    result = await action(envelope.ParameterData).ConfigureAwait(false);
                }
                finally
                {
                    if (table.UsesCallContext)
                    {
                        _callContext.Value = default;
                    }
                }

                if (!oneWay)
                {
                    // The mode is resolved here rather than held across the handler's await: it is the same table snapshot
                    // either way, and a local that lives through the suspension point is a field of this box.
                    bool delivered = await SendOrRecordAsync(new ProcedureCallResponseMessage(envelope.ResponseCallId, result),
                        ResolveMode(table, envelope.MethodId), metrics?.Hub ?? string.Empty).ConfigureAwait(false);

                    // An answer that never left the transport is not a completed call: the same failure-routed outcome the
                    // error paths report, so rpc.calls.completed and rpc.calls.failed never disagree about one call.
                    metrics?.Ended(delivered ? "ok" : "error");
                }
                else
                {
                    metrics?.Ended("ok");
                }
            }
            catch (OperationCanceledException) when (callState is { Source.IsCancellationRequested: true })
            {
                // Exactly one answer either way — it usually arrives after the caller already gave up waiting. The filter
                // above already proved callState non-null, and binding its pattern to a variable would hoist that variable
                // into this box for the whole suspension.
                int code = Volatile.Read(ref callState!.RemoteCancelled) != 0 ? RpcErrorCode.Cancelled : RpcErrorCode.Timeout;
                metrics?.Ended(code == RpcErrorCode.Cancelled ? "cancelled" : "error", MetricsCode(code));

                if (!oneWay)
                {
                    string text = code == RpcErrorCode.Cancelled
                        ? "The call was cancelled by the caller."
                        : "The call exceeded its deadline.";
                    await SendErrorAsync(envelope.ResponseCallId, code, text, ResolveMode(table, envelope.MethodId))
                        .ConfigureAwait(false);
                }
            }
            catch (RpcValidationFailedException ex)
            {
                // Validation rejection is an expected outcome (not an implementation bug) — error response only. One-way has no response channel, so it is skipped.
                metrics?.Ended("error", MetricsCode(RpcErrorCode.ValidationFailed));

                if (!oneWay)
                {
                    await SendErrorAsync(envelope.ResponseCallId, RpcErrorCode.ValidationFailed, ex.Message, ResolveMode(table, envelope.MethodId)).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                // Server-side observation — always logged regardless of whether/how it is sent remotely (no console dependency — Trace only).
                System.Diagnostics.Trace.TraceError($"RPC method {envelope.MethodId} (call {envelope.ResponseCallId}) unhandled: {ex}");
                metrics?.Ended("error", MetricsCode(RpcErrorCode.Unhandled));

                if (oneWay)
                {
                    return;
                }

                try
                {
                    string detail = SendErrorDetails
                        ? ex.Message
                        : "An unhandled error occurred on the remote hub.";
                    await SendErrorAsync(envelope.ResponseCallId, RpcErrorCode.Unhandled, detail, ResolveMode(table, envelope.MethodId))
                        .ConfigureAwait(false);
                }
                catch
                {
                    // A failure to report the error must not mask the original failure.
                }
            }
            finally
            {
                // Every path out of the registration — including the authorization and unknown-method returns that skip the
                // handler — leaves the in-flight table here, so an add and its removal stay symmetric (a leaked entry would
                // keep its CTS (and deadline timer) for the hub's lifetime and permanently block that id).
                EndInboundCall(envelope.CallId, callState);

                // The one exit point that reports the call; a scope that recorded no outcome (a listener attached after
                // the call started) reports nothing, so a completed call never carries an uptime-sized duration or an
                // active-gauge decrement whose matching increment never happened.
                metrics?.Report();

                EndInFlightRequest();

                if (slotHeld)
                {
                    try
                    {
                        gate!.Release();
                    }
                    catch (ObjectDisposedException)
                    {
                        // Hub Dispose or a MaxConcurrentIncoming reset disposed the gate while a slot was held — normal shutdown race.
                    }
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError(
                $"RPC request {envelope.MethodId} (call {envelope.ResponseCallId}) dispatch failed: {ex}");
        }
    }

    /// <summary>
    /// The wire signal for one-way is a fixed CallId of 0. SendRPC sends 0 and
    /// RequestRPC allocates from 1, so the two ranges never overlap. It is not decided from
    /// the receive-side registration table — server and client contracts may declare the same MethodId
    /// differently as one-way without mismatch, and unregistered MethodIds are still handled correctly.
    /// </summary>
    static bool IsOneWay(ProcedureCallRequestMessage message) => message.CallId == 0;

    /// <summary>The delivery mode registered for the request's MethodId. ReliableOrdered when unregistered.</summary>
    static RpcDeliveryMode ResolveMode(MethodTable table, int methodId)
        => table.Modes.TryGetValue(methodId, out var mode) ? mode : RpcDeliveryMode.ReliableOrdered;

    /// <summary>
    /// Hook for authorizing incoming RPC calls. The default allows everything (true).
    /// Override in a server hub to check per-method call permission (e.g. admin-only procedures).
    /// On denial, non-one-way calls receive a <see cref="RpcErrorCode.PermissionDenied"/> error and one-way
    /// calls are discarded. It is decided before the method registration lookup, so the existence of an
    /// unregistered MethodId is not revealed either. Runs inside a MaxConcurrentIncoming slot — beware that
    /// long checks consume the concurrency budget.
    /// </summary>
    protected virtual Task<bool> AuthorizeRequestAsync(int methodId) => Task.FromResult(true);

    Task SendErrorAsync(uint callId, int errorCode, string message, RpcDeliveryMode mode)
        => SendOrRecordAsync(new ProcedureCallErrorMessage(callId, errorCode, message), mode, MetricHubName);

    /// <summary>
    /// Sends an answer for a received call and reports whether it reached the transport. A failure is recorded as
    /// <c>rpc.calls.failed{code=send_failed}</c> plus one Trace entry, and the caller turns it into the call's outcome — the
    /// two instruments stay consistent (a call that could not answer is not also counted as <c>status="ok"</c>). The
    /// exception is swallowed on purpose: the answer cannot be delivered anyway (the caller runs into its own timeout) and
    /// rethrowing would only make the dispatch catch answer the same error a second time.
    /// </summary>
    /// <returns>True when the session accepted the message, false when the send threw.</returns>
    async Task<bool> SendOrRecordAsync(object message, RpcDeliveryMode mode, string hubForMetrics)
    {
        try
        {
            await _session.SendAsync(message, mode.ToSendOptions()).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            if (hubForMetrics.Length > 0)
            {
                Observability.RpcMetrics.CallFailed(hubForMetrics, "send_failed");
            }

            System.Diagnostics.Trace.TraceError($"RPC answer send failed ({message.GetType().Name}): {ex}");
            return false;
        }
    }

    /// <summary>The hub's simple type name — the <c>hub</c> metric tag. The runtime caches it for non-generic types.</summary>
    string MetricHubName => GetType().Name;

    /// <summary>The wire error code as a decimal tag value: bounded, stable and unambiguous.</summary>
    static string MetricsCode(int code) => code.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Delivers response bytes to the waiting call. Responses with no wait entry (late or duplicate) are discarded.</summary>
    public void OnReceiveRPCResponseMessage(ProcedureCallResponseMessage message)
    {
        if (_pendingCalls.TryRemove(message.CallId, out var pending))
        {
            ReleasePendingCounters(pending);
            pending.Tcs.TrySetResult(message.ReturnData);
        }
    }

    /// <summary>Delivers an error response to the waiting call as a <see cref="RpcFaultException"/>.</summary>
    public void OnReceiveRPCErrorMessage(ProcedureCallErrorMessage message)
    {
        if (_pendingCalls.TryRemove(message.CallId, out var pending))
        {
            ReleasePendingCounters(pending);
            pending.Tcs.TrySetException(new RpcFaultException(message.CallId, message.ErrorCode, message.Message));
        }
    }

    /// <summary>
    /// Cancels every handler already running for this peer. Responses are best effort — the session is gone, so a send
    /// usually fails; what matters is the handler's token and the slot it holds.
    /// </summary>
    void CancelInFlightIncomingCalls()
    {
        foreach (var pair in _inFlightCalls)
        {
            // Same flag as a remote cancel: an answer that still leaves reports Cancelled, never a deadline Timeout.
            Interlocked.Exchange(ref pair.Value.RemoteCancelled, 1);

            try
            {
                pair.Value.Source.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The call finished (EndInboundCall disposed the source) between the enumeration and this cancel.
            }
            catch (AggregateException)
            {
                // A callback registered on the handler's token threw. The remaining calls must still be cancelled.
            }
        }
    }

    /// <summary>Fails every pending outgoing RPC with <paramref name="reason"/>.</summary>
    public void CancelPendingCalls(Exception reason)
    {
        foreach (var pair in _pendingCalls)
        {
            if (_pendingCalls.TryRemove(pair.Key, out var pending))
            {
                ReleasePendingCounters(pending);
                pending.Tcs.TrySetException(reason);
            }
        }
    }

    /// <summary>Fails pending RPCs and then raises <see cref="Disconnected"/> after ending the session.</summary>
    public void Disconnect()
    {
        // An explicit disconnect is terminal even for a resumed hub: switching resume off before the session goes down
        // keeps the session's own notification on the ordinary path, so nothing reconnects a hub the caller closed.
        Volatile.Write(ref _resumeEnabled, 0);

        CancelPendingCalls(new InvalidOperationException("RPC session disconnected."));

        try
        {
            _session.Disconnect();
        }
        catch
        {
            // Exceptions during disconnect cleanup must not propagate to the caller.
        }

        RaiseDisconnected();
    }

    /// <summary>Used by the inbound path (session events) to report a disconnection.</summary>
    public void NotifyDisconnected(Exception? reason)
        => NotifyDisconnectedCore(reason, null);

    /// <summary>
    /// Satisfies <see cref="IHubBase"/>'s non-nullable overload. Without it the class member does not implement the
    /// interface, so <c>DRPCMessageHandler</c> (typed as <see cref="IHubBase"/>) would fall through to the interface's
    /// default implementation and drop the cause. A <c>null</c> literal binds to the nullable overload only (a null
    /// literal is not convertible to the non-nullable enum), so the two do not become ambiguous.
    /// </summary>
    public void NotifyDisconnected(Exception? reason, DisconnectReason disconnectReason)
        => NotifyDisconnectedCore(reason, disconnectReason);

    /// <summary>Notifies with the disconnection cause recorded (when absent, <see cref="LastDisconnectReason"/> keeps its previous value).</summary>
    public void NotifyDisconnected(Exception? reason, DisconnectReason? disconnectReason)
        => NotifyDisconnectedCore(reason, disconnectReason);

    void NotifyDisconnectedCore(Exception? reason, DisconnectReason? disconnectReason)
    {
        // A gate waiting for the hello ends with the connection: its verdict is "not negotiated", never a hang.
        SettleNegotiation();

        if (disconnectReason is { } observed)
        {
            LastDisconnectReason = observed;
        }

        // F08: with resume enabled a drop is not the end — pending calls stay registered (and keep their deadlines) until
        // the new session exists, so they can be replayed or failed with SessionLost. Inbound work still has nowhere to
        // send its response, so it is cancelled here exactly as the terminal path would. A hub that already ended (explicit
        // Disconnect, Dispose) reports through Disconnected and is never resumed.
        if (Volatile.Read(ref _resumeEnabled) != 0 && Volatile.Read(ref _disconnectRaised) == 0)
        {
            CancelInFlightIncomingCalls();
            RaiseSessionLost(reason);
            return;
        }

        CancelPendingCalls(reason ?? new InvalidOperationException("RPC session disconnected."));
        RaiseDisconnected();
    }

    void RaiseSessionLost(Exception? reason)
    {
        try
        {
            SessionLost?.Invoke(reason);
        }
        catch (Exception ex)
        {
            // A driver that throws must not stop the runtime; the session is already gone either way.
            System.Diagnostics.Trace.TraceError($"RPC session-lost handler threw on {GetType().Name}: {ex}");
        }
    }

    void RaiseDisconnected()
    {
        if (Interlocked.Exchange(ref _disconnectRaised, 1) != 0)
        {
            return;
        }

        // The session-drop half of RpcCallContext.CancellationToken's promise: without this a peer that vanished mid-call
        // leaves its handler running — and holding a MaxConcurrentIncoming slot — until it finishes on its own.
        CancelInFlightIncomingCalls();

        try
        {
            Disconnected?.Invoke();
        }
        catch
        {
            // Subscriber exceptions must not kill the runtime.
        }
    }

    /// <summary>
    /// Graceful shutdown: refuses new incoming requests and streams, and waits until the requests and streams
    /// already running finish. A request that arrives during the drain is answered with
    /// <see cref="RpcErrorCode.Overloaded"/>; a one-way request is dropped (it has no response channel). Handlers are
    /// never cancelled — a response or stream element a completing handler sends is delivered normally. Returns
    /// <c>true</c> when every in-flight request and stream completed, <c>false</c>
    /// when <paramref name="timeout"/> elapsed first (the handlers keep running; call again to keep waiting).
    /// </summary>
    /// <remarks>
    /// The drain state is a one-way latch: a hub serves one connection, so the first call puts it in drain for the
    /// rest of its lifetime and later calls only wait for the work still in flight, each with its own timeout. The
    /// latch is set before the caller's first await, so a request that follows the call is already rejected.
    /// <see cref="Timeout.InfiniteTimeSpan"/> waits without a limit; <see cref="TimeSpan.Zero"/> polls — it reports
    /// <c>true</c> only when nothing is in flight. Cancelling the wait leaves the hub draining.
    /// </remarks>
    /// <param name="timeout">Maximum wait for the in-flight requests and streams to complete.</param>
    /// <param name="cancellationToken">Cancels the wait (not the drain itself).</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is negative and not infinite.</exception>
    public async Task<bool> DrainAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        cancellationToken.ThrowIfCancellationRequested();

        Task drained = BeginDrain();
        if (drained.IsCompleted)
        {
            return true;
        }

        // One alloc-free wait: the timer and the caller's token both just complete this gate, and whichever wins the
        // race below decides between "drained" and "gave up". Cold path — a single timer per drain call is fine.
        var stoppedWaiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration registration = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true), stoppedWaiting)
            : default;
        using Timer? timer = timeout == Timeout.InfiniteTimeSpan
            ? null
            : new Timer(static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true), stoppedWaiting, timeout, Timeout.InfiniteTimeSpan);

        _ = await Task.WhenAny(drained, stoppedWaiting.Task).ConfigureAwait(false);
        if (drained.IsCompleted)
        {
            return true;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return false;
    }

    /// <summary>Sets the drain latch and returns a task that completes when the in-flight count reaches zero.</summary>
    Task BeginDrain()
    {
        lock (_drainGate)
        {
            Volatile.Write(ref _draining, 1);
            TaskCompletionSource<bool> completion = _drainCompleted
                ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (Volatile.Read(ref _inFlightIncoming) == 0)
            {
                completion.TrySetResult(true);
            }

            return completion.Task;
        }
    }

    /// <summary>
    /// Counts one finished receive dispatch out and, while draining, releases the drain wait at zero. The last
    /// request of a drain is the only one that takes <see cref="_drainGate"/> here — the normal path only does the
    /// decrement and reads the latch.
    /// </summary>
    void EndInFlightRequest()
    {
        if (Interlocked.Decrement(ref _inFlightIncoming) != 0 || Volatile.Read(ref _draining) == 0)
        {
            return;
        }

        lock (_drainGate)
        {
            if (Volatile.Read(ref _inFlightIncoming) == 0)
            {
                _drainCompleted?.TrySetResult(true);
            }
        }
    }

    /// <summary>Fails pending calls, disconnects the session, and releases the timer and incoming gate.</summary>
    /// <remarks>The flag is claimed atomically, so a second (concurrent) Dispose returns immediately instead of repeating
    /// the disconnect and disposing the gates again.</remarks>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0)
        {
            return;
        }

        // First: a resume driver still reconnecting must stop before the session it would bind is dragged down below.
        Interlocked.Exchange(ref _resumeDriver, null)?.Dispose();

        lock (_timeoutTimerGate)
        {
            Timer? timer = _timeoutTimer;
            Volatile.Write(ref _timeoutTimer, null);
            timer?.Dispose();
        }

        Disconnect();

        lock (_incomingGateLock)
        {
            SemaphoreSlim? gate = _incomingGate;
            Volatile.Write(ref _incomingGate, null);
            gate?.Dispose();
        }
    }

    // ---- server→client download streams (F07a) ----

    /// <summary>Nothing published: a hand-built hub answers <see cref="RpcErrorCode.UnknownMethod"/> for every stream.</summary>
    static readonly Dictionary<int, Func<byte[], CancellationToken, IAsyncEnumerable<byte[]>>> NoStreamHandlers = new();

    /// <summary>MethodId → stream handler. Published by generated hubs only; null-shaped until then, so an inbound stream
    /// is answered with a fault instead of being silently accepted.</summary>
    Dictionary<int, Func<byte[], CancellationToken, IAsyncEnumerable<byte[]>>> _streamHandlers = NoStreamHandlers;

    /// <summary>
    /// Publishes the generated inbound table for server→client download streams. Kept beside
    /// <see cref="PublishMethodTable"/> rather than inside it: a stream handler has a different shape (it produces a
    /// sequence, not one response payload) and a hub with no stream method must stay byte-identical on the wire.
    /// </summary>
    protected void PublishStreamHandlers(Dictionary<int, Func<byte[], CancellationToken, IAsyncEnumerable<byte[]>>> streamHandlers)
    {
        if (streamHandlers is null)
        {
            throw new ArgumentNullException(nameof(streamHandlers));
        }

        Volatile.Write(ref _streamHandlers, streamHandlers);
    }

    void SubscribeStreamChannel(ISession session)
    {
        // Only a transport with a stream channel (TCP today) exposes the event at all; RUDP sessions never have one.
        if (session is Session streamSession)
        {
            streamSession.StreamOpened += OnStreamOpened;
        }
    }

    /// <summary>
    /// Enumerates a server→client download stream (F07a). The generated stub for a contract method whose return type is
    /// <c>IAsyncEnumerable&lt;T&gt;</c> calls this: one DS_Communication stream is opened, the method id and the same
    /// parameter bytes a request would carry are written once, and each frame the handler produced is deserialized into
    /// <typeparamref name="T"/>.
    /// </summary>
    /// <remarks>
    /// Requires <see cref="RpcEndpointOptions.Streams"/> on BOTH ends, <c>EnableFeatureNegotiation = true</c>, and a TCP
    /// transport (RUDP has no stream channel). Breaking out of the enumeration aborts the stream, so the handler stops
    /// instead of producing into a window nobody reads. Flow control is DS_Communication's credit window; this method
    /// never buffers more than one element.
    /// </remarks>
    protected async IAsyncEnumerable<T> OpenDownloadStreamAsync<T>(
        int methodId,
        byte[] parameterData,
        Func<byte[], T> readElement,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (parameterData is null)
        {
            throw new ArgumentNullException(nameof(parameterData));
        }

        if (readElement is null)
        {
            throw new ArgumentNullException(nameof(readElement));
        }

        IStreamHandle stream = await OpenDownloadStreamHandleAsync(methodId, parameterData, cancellationToken).ConfigureAwait(false);
        try
        {
            while (true)
            {
                RpcStreamFrame? frame = await ReadDownloadStreamFrameAsync(stream, cancellationToken).ConfigureAwait(false);
                if (frame is null)
                {
                    yield break;
                }

                RpcStreamFrame current = frame.Value;
                if (current.Tag == RpcStreamFrames.TagFault)
                {
                    (int errorCode, string message) = RpcStreamFrames.DecodeFault(current.Payload);
                    throw new RpcFaultException(0, errorCode, message);
                }

                if (current.Tag != RpcStreamFrames.TagElement)
                {
                    throw new RpcFaultException(0, RpcErrorCode.Unhandled,
                        $"The peer sent an unknown RPC download-stream frame (tag {current.Tag}).");
                }

                yield return readElement(current.Payload);
            }
        }
        finally
        {
            // Aborts a stream the caller abandoned half way (break, throw, cancellation); a no-op once both halves closed.
            stream.Dispose();
        }
    }

    async Task<IStreamHandle> OpenDownloadStreamHandleAsync(int methodId, byte[] parameterData, CancellationToken cancellationToken)
    {
        await RequirePeerStreamFeatureAsync(RpcPeerFeatures.DownloadStreams, "server→client download", cancellationToken).ConfigureAwait(false);
        IStreamHandle stream = await OpenStreamChannelAsync(RpcDownloadStream.Route, "download", cancellationToken).ConfigureAwait(false);
        long callId = Interlocked.Increment(ref _nextCallId);
        try
        {
            byte[] request = RpcStreamFrames.EncodeRequest(methodId, callId, parameterData);
            await RpcStreamFrames.WriteAsync(stream, RpcStreamFrames.TagRequest, request, cancellationToken).ConfigureAwait(false);
            // Half-close: the request is complete, so the peer's read returns 0 once it consumed this frame.
            await stream.CompleteAsync().ConfigureAwait(false);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>Opens one stream on this end's session, or explains why this endpoint has no stream channel.</summary>
    async Task<IStreamHandle> OpenStreamChannelAsync(string route, string direction, CancellationToken cancellationToken)
    {
        if (_session is not Session session)
        {
            throw new NotSupportedException("The session does not expose a stream channel.");
        }

        try
        {
            return await session.OpenStreamAsync(route, null, cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException ex)
        {
            // DS_Communication raises this when MessageQueueOptions.Streams is unset on this end.
            throw new NotSupportedException(
                "The stream channel is not enabled on this endpoint: assign RpcEndpointOptions.Streams (and pass it through " +
                $"HubSessionFactory.CreateQueueOptions) to use a {direction} stream.", ex);
        }
    }

    static async ValueTask<RpcStreamFrame?> ReadDownloadStreamFrameAsync(IStreamHandle stream, CancellationToken cancellationToken)
    {
        // Decided before the read: after a cancel the outcome of a read no longer matters, and a stream the cancel itself
        // reset would otherwise be reported as a reset (the reset and the cancel race inside the channel).
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            return await RpcStreamFrames.ReadAsync(stream, cancellationToken).ConfigureAwait(false);
        }
        catch (StreamAbortedException ex)
        {
            // A local cancel already aborted the stream: report the cancellation, not the reset it caused.
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            throw new RpcFaultException(0, RpcErrorCode.SessionLost, "The RPC download stream was reset: " + ex.Message);
        }
        catch (System.IO.InvalidDataException ex)
        {
            stream.Abort();
            throw new RpcFaultException(0, RpcErrorCode.Unhandled, ex.Message);
        }
    }

    /// <summary>
    /// Inbound stream admission. <see cref="Session.StreamOpened"/> is raised on the connection's receive loop, so the work
    /// is handed to its own task: blocking here would stall every message on the session.
    /// </summary>
    void OnStreamOpened(object? sender, StreamOpenedEventArgs e)
    {
        IStreamHandle stream = e.Stream;
        if (string.Equals(stream.Route, RpcDownloadStream.Route, StringComparison.Ordinal))
        {
            _ = ServeDownloadStreamAsync(stream);
            return;
        }

        if (string.Equals(stream.Route, RpcUploadStream.Route, StringComparison.Ordinal))
        {
            _ = ServeUploadStreamAsync(stream);
            return;
        }

        // The event is multicast: another subscriber owns this route, and aborting it would break their stream.
    }

    /// <summary>Serves one inbound download stream: request frame → handler → one frame per element → half-close.</summary>
    async Task ServeDownloadStreamAsync(IStreamHandle stream)
    {
        // Owned by this stream only: the handler's token fires when the consumer resets the stream, and every write below
        // observes that reset as a StreamAbortedException.
        using CancellationTokenSource callLifetime = new();
        try
        {
            // Counted from serving entry, not from the handler call: a drain must wait for the whole element loop and
            // the half-close, or it reports success and the caller's Dispose cuts the stream mid-transfer.
            Interlocked.Increment(ref _inFlightIncoming);

            if (!await AwaitPeerFeatureAsync(RpcPeerFeatures.DownloadStreams, callLifetime.Token).ConfigureAwait(false))
            {
                // The peer opened a stream this connection never negotiated — not an answerable call, so reset it
                // unanswered. Nothing was read or produced, and the session survives: a stream reset is not a transport
                // failure. The wait above is what keeps a peer whose hello is still queued from being treated the same.
                stream.Abort();
                return;
            }

            RpcStreamFrame? request = await RpcStreamFrames.ReadAsync(stream, callLifetime.Token).ConfigureAwait(false);
            if (request is not { Tag: RpcStreamFrames.TagRequest } frame)
            {
                await SendDownloadStreamFaultAsync(stream, RpcErrorCode.ValidationFailed,
                    "The RPC download stream did not start with a request frame.").ConfigureAwait(false);
                return;
            }

            (int methodId, long callId, byte[] parameters) = RpcStreamFrames.DecodeRequest(frame.Payload);

            // Same admission order as a message request (drain → registration → identity → authorization), minus the
            // MaxConcurrentIncoming slot: a stream outlives the slot model, and DS_Communication's MaxConcurrentStreams is
            // the bound that actually applies here.
            if (Volatile.Read(ref _draining) != 0)
            {
                await SendDownloadStreamFaultAsync(stream, RpcErrorCode.Overloaded,
                    "The hub is draining — no new requests are accepted.").ConfigureAwait(false);
                return;
            }

            if (!IsInboundTableReady(InboundMethodTable))
            {
                await SendDownloadStreamFaultAsync(stream, RpcErrorCode.Overloaded,
                    "The hub is still registering its RPC handlers — retry the call.").ConfigureAwait(false);
                return;
            }

            if (Volatile.Read(ref _identityRequired) != 0 && Volatile.Read(ref _peerIdentityVerified) == 0)
            {
                await SendDownloadStreamFaultAsync(stream, RpcErrorCode.PermissionDenied,
                    "The peer identity has not been verified for this session.").ConfigureAwait(false);
                return;
            }

            if (!await AuthorizeRequestAsync(methodId).ConfigureAwait(false))
            {
                await SendDownloadStreamFaultAsync(stream, RpcErrorCode.PermissionDenied,
                    "The peer is not authorized to call this procedure.").ConfigureAwait(false);
                return;
            }

            Dictionary<int, Func<byte[], CancellationToken, IAsyncEnumerable<byte[]>>> handlers = Volatile.Read(ref _streamHandlers);
            if (!handlers.TryGetValue(methodId, out var handler))
            {
                // Announce the method's existence only after authorization, exactly like the message path.
                await SendDownloadStreamFaultAsync(stream, RpcErrorCode.UnknownMethod,
                    $"No stream procedure is registered for method id {methodId}.").ConfigureAwait(false);
                return;
            }

            // Ambient context for a CallContext handler — the same slot the message dispatcher fills, scoped to this
            // stream's iteration so a concurrent message dispatch keeps its own value on its own execution context.
            _callContext.Value = new RpcCallContext(callId, callLifetime.Token, null);
            IAsyncEnumerator<byte[]>? elements = null;
            try
            {
                // Driven by hand instead of `await foreach` so the enumerator's disposal runs AFTER the token is
                // cancelled: on a consumer reset the handler's catch/finally has to see a token that already fired,
                // otherwise "the consumer went away" is invisible to it.
                elements = handler(parameters, callLifetime.Token).GetAsyncEnumerator(callLifetime.Token);
                while (await elements.MoveNextAsync().ConfigureAwait(false))
                {
                    await RpcStreamFrames.WriteAsync(stream, RpcStreamFrames.TagElement, elements.Current, callLifetime.Token).ConfigureAwait(false);
                }

                await elements.DisposeAsync().ConfigureAwait(false);
                elements = null;
                await stream.CompleteAsync().ConfigureAwait(false);
            }
            finally
            {
                if (elements is not null)
                {
                    try
                    {
                        callLifetime.Cancel();
                    }
                    catch (AggregateException)
                    {
                        // A throwing handler callback must not skip the cleanup below.
                    }

                    await elements.DisposeAsync().ConfigureAwait(false);
                }

                _callContext.Value = default;
            }
        }
        catch (StreamAbortedException)
        {
            // The consumer cancelled or went away: stop the handler. The reset already answered the peer. The token is
            // cancelled by the element loop's own finally, which runs before the enumerator is disposed — one cancel
            // point, so "did the handler see the cancellation" has exactly one thing to verify.
        }
        catch (OperationCanceledException)
        {
            // Same reason as above, observed through the token instead of a failed write.
        }
        catch (RpcValidationFailedException ex)
        {
            // A rejection is an expected outcome, so it keeps its own code instead of reading as an implementation bug.
            await SendDownloadStreamFaultAsync(stream, RpcErrorCode.ValidationFailed, ex.Message).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError($"RPC download stream failed: {ex}");
            string detail = SendErrorDetails ? ex.Message : "An unhandled error occurred on the remote hub.";
            await SendDownloadStreamFaultAsync(stream, RpcErrorCode.Unhandled, detail).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (stream.IsOpen)
                {
                    stream.Dispose();
                }
            }
            finally
            {
                // Matching decrement for the admission above; the inner finally keeps the count symmetric even if the
                // handle's disposal throws, because a leaked count would block every later drain.
                EndInFlightRequest();
            }
        }
    }

    /// <summary>Writes one fault frame and half-closes, so the consumer reads the fault before the stream ends.</summary>
    static async Task SendDownloadStreamFaultAsync(IStreamHandle stream, int errorCode, string message)
    {
        try
        {
            await RpcStreamFrames.WriteAsync(stream, RpcStreamFrames.TagFault, RpcStreamFrames.EncodeFault(errorCode, message), CancellationToken.None).ConfigureAwait(false);
            await stream.CompleteAsync().ConfigureAwait(false);
        }
        catch (StreamAbortedException)
        {
            // The consumer already reset the stream — the reset is the answer, nothing left to report.
        }
    }

    // ---- client→server upload streams (F07b) ----

    /// <summary>Nothing published: a hand-built hub answers UnknownMethod for every upload stream.</summary>
    static readonly Dictionary<int, Func<byte[], IAsyncEnumerable<byte[]>, CancellationToken, Task<byte[]>>> NoUploadHandlers = new();

    Dictionary<int, Func<byte[], IAsyncEnumerable<byte[]>, CancellationToken, Task<byte[]>>> _uploadHandlers = NoUploadHandlers;

    /// <summary>Publishes the generated upload-stream handlers, keyed by method id.</summary>
    protected void PublishUploadHandlers(Dictionary<int, Func<byte[], IAsyncEnumerable<byte[]>, CancellationToken, Task<byte[]>>> uploadHandlers)
    {
        if (uploadHandlers is null)
        {
            throw new ArgumentNullException(nameof(uploadHandlers));
        }

        Volatile.Write(ref _uploadHandlers, uploadHandlers);
    }

    /// <summary>
    /// Calls a method whose <c>IAsyncEnumerable&lt;T&gt;</c> parameter travels to the peer as a stream, and answers with the
    /// method's serialized return payload. The write side is bounded by the transport's window, so a fast producer waits
    /// instead of buffering, and a peer that stops reading eventually fails the write.
    /// </summary>
    protected async Task<byte[]> SendUploadStreamAsync<T>(
        int methodId,
        byte[] parameterData,
        IAsyncEnumerable<T> elements,
        Func<T, byte[]> writeElement,
        CancellationToken cancellationToken)
    {
        if (parameterData is null)
        {
            throw new ArgumentNullException(nameof(parameterData));
        }

        if (elements is null)
        {
            throw new ArgumentNullException(nameof(elements));
        }

        if (writeElement is null)
        {
            throw new ArgumentNullException(nameof(writeElement));
        }

        // Same gate as the download side: a peer without the bit must be refused locally, before the open frame, or an
        // endpoint with no stream channel drops the session over it (F07c).
        await RequirePeerStreamFeatureAsync(RpcPeerFeatures.UploadStreams, "client→server upload", cancellationToken).ConfigureAwait(false);
        IStreamHandle stream = await OpenStreamChannelAsync(RpcUploadStream.Route, "upload", cancellationToken).ConfigureAwait(false);
        try
        {
            long callId = Interlocked.Increment(ref _nextCallId);
            byte[] request = RpcStreamFrames.EncodeRequest(methodId, callId, parameterData);
            await RpcStreamFrames.WriteAsync(stream, RpcStreamFrames.TagRequest, request, cancellationToken).ConfigureAwait(false);

            await foreach (T element in elements.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                await RpcStreamFrames.WriteAsync(stream, RpcStreamFrames.TagElement, writeElement(element), cancellationToken).ConfigureAwait(false);
            }

            // Half-close: the handler's enumeration ends here, and the response frame is what remains on the wire.
            await stream.CompleteAsync().ConfigureAwait(false);
            return await ReadUploadStreamResponseAsync(stream, cancellationToken).ConfigureAwait(false);
        }
        catch (StreamAbortedException ex)
        {
            // A local cancel already reset the stream: report the cancellation, not the reset it caused.
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            throw new RpcFaultException(0, RpcErrorCode.SessionLost, "The RPC upload stream was reset: " + ex.Message);
        }
        catch (System.IO.InvalidDataException ex)
        {
            // A malformed response frame is a protocol error: reset the stream rather than leave the peer mid-call.
            stream.Abort();
            throw new RpcFaultException(0, RpcErrorCode.Unhandled, ex.Message);
        }
        finally
        {
            // After CompleteAsync this closes locally; anything else (the element source threw, a reset) resets the
            // stream, which is what ends the peer's enumeration.
            stream.Dispose();
        }
    }

    /// <summary>Reads the one frame an upload stream's method answers with: a response payload or a fault.</summary>
    static async ValueTask<byte[]> ReadUploadStreamResponseAsync(IStreamHandle stream, CancellationToken cancellationToken)
    {
        RpcStreamFrame? frame = await RpcStreamFrames.ReadAsync(stream, cancellationToken).ConfigureAwait(false);
        if (frame is null)
        {
            throw new RpcFaultException(0, RpcErrorCode.Unhandled, "The peer closed the RPC upload stream without a response.");
        }

        RpcStreamFrame response = frame.Value;
        if (response.Tag == RpcStreamFrames.TagFault)
        {
            (int errorCode, string message) = RpcStreamFrames.DecodeFault(response.Payload);
            throw new RpcFaultException(0, errorCode, message);
        }

        if (response.Tag != RpcStreamFrames.TagResponse)
        {
            throw new RpcFaultException(0, RpcErrorCode.Unhandled, $"The peer sent an unknown RPC upload-stream frame (tag {response.Tag}).");
        }

        return response.Payload;
    }

    /// <summary>
    /// Adapts the raw element frames of an upload stream to the handler's element type. The generated hub hop calls this
    /// so both directions decode elements through the one codec pair a stream method generates.
    /// </summary>
    protected static async IAsyncEnumerable<T> ReadUploadElementsAsync<T>(
        IAsyncEnumerable<byte[]> elements,
        Func<byte[], T> readElement,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (elements is null)
        {
            throw new ArgumentNullException(nameof(elements));
        }

        if (readElement is null)
        {
            throw new ArgumentNullException(nameof(readElement));
        }

        await foreach (byte[] payload in elements.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return readElement(payload);
        }
    }

    /// <summary>
    /// The element source an upload handler enumerates, plus the fact the runtime needs back from it: whether the
    /// enumeration reached the sender's half-close. Elements arrive in wire order and are not replayable, so one
    /// enumerator only — the transport enforces the same limit one layer down.
    /// </summary>
    sealed class UploadElementSource : IAsyncEnumerable<byte[]>
    {
        readonly IStreamHandle _stream;
        readonly CancellationToken _cancellationToken;
        int _enumerated;
        int _completed;

        internal UploadElementSource(IStreamHandle stream, CancellationToken cancellationToken)
        {
            _stream = stream;
            _cancellationToken = cancellationToken;
        }

        /// <summary>True once the sender half-closed — the handler consumed the whole upload.</summary>
        internal bool Completed => Volatile.Read(ref _completed) != 0;

        public IAsyncEnumerator<byte[]> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _enumerated, 1) != 0)
            {
                throw new InvalidOperationException(
                    "An upload stream can be enumerated only once: the elements arrive in wire order and are not replayable.");
            }

            return EnumerateAsync();
        }

        async IAsyncEnumerator<byte[]> EnumerateAsync()
        {
            while (true)
            {
                // A sender reset surfaces here as StreamAbortedException — that is "the caller went away", not a
                // malformed stream, so it is passed through rather than dressed up as a fault.
                RpcStreamFrame? frame = await RpcStreamFrames.ReadAsync(_stream, _cancellationToken).ConfigureAwait(false);
                if (frame is null)
                {
                    Volatile.Write(ref _completed, 1);
                    yield break;
                }

                RpcStreamFrame current = frame.Value;
                if (current.Tag != RpcStreamFrames.TagElement)
                {
                    throw new RpcFaultException(0, RpcErrorCode.Unhandled,
                        $"The peer sent an unknown RPC upload-stream frame (tag {current.Tag}).");
                }

                yield return current.Payload;
            }
        }
    }

    /// <summary>
    /// Serves one inbound upload stream: request frame → handler (which pulls elements) → one response frame → half-close.
    /// </summary>
    async Task ServeUploadStreamAsync(IStreamHandle stream)
    {
        // Owned by this stream only: the handler's token fires when the sender resets the stream, and every read below
        // observes that reset as a StreamAbortedException.
        using CancellationTokenSource callLifetime = new();
        try
        {
            // Same accounting as a download: the drain must wait for the upload's handler, the response frame and the
            // half-close before Dispose is allowed to disconnect the peer.
            Interlocked.Increment(ref _inFlightIncoming);

            if (!await AwaitPeerFeatureAsync(RpcPeerFeatures.UploadStreams, callLifetime.Token).ConfigureAwait(false))
            {
                // Same rule as the download gate: unknown is not the same as refused, so the wait above decides first.
                stream.Abort();
                return;
            }

            RpcStreamFrame? request = await RpcStreamFrames.ReadAsync(stream, callLifetime.Token).ConfigureAwait(false);
            if (request is not { Tag: RpcStreamFrames.TagRequest } frame)
            {
                await SendUploadStreamFaultAsync(stream, RpcErrorCode.ValidationFailed,
                    "The RPC upload stream did not start with a request frame.").ConfigureAwait(false);
                return;
            }

            (int methodId, long callId, byte[] parameters) = RpcStreamFrames.DecodeRequest(frame.Payload);

            // Same admission order as a message request (drain → registration → identity → authorization); the
            // MaxConcurrentIncoming slot does not apply, DS_Communication's MaxConcurrentStreams is the real bound.
            if (Volatile.Read(ref _draining) != 0)
            {
                await SendUploadStreamFaultAsync(stream, RpcErrorCode.Overloaded,
                    "The hub is draining — no new requests are accepted.").ConfigureAwait(false);
                return;
            }

            if (!IsInboundTableReady(InboundMethodTable))
            {
                await SendUploadStreamFaultAsync(stream, RpcErrorCode.Overloaded,
                    "The hub is still registering its RPC handlers — retry the call.").ConfigureAwait(false);
                return;
            }

            if (Volatile.Read(ref _identityRequired) != 0 && Volatile.Read(ref _peerIdentityVerified) == 0)
            {
                await SendUploadStreamFaultAsync(stream, RpcErrorCode.PermissionDenied,
                    "The peer identity has not been verified for this session.").ConfigureAwait(false);
                return;
            }

            if (!await AuthorizeRequestAsync(methodId).ConfigureAwait(false))
            {
                await SendUploadStreamFaultAsync(stream, RpcErrorCode.PermissionDenied,
                    "The peer is not authorized to call this procedure.").ConfigureAwait(false);
                return;
            }

            Dictionary<int, Func<byte[], IAsyncEnumerable<byte[]>, CancellationToken, Task<byte[]>>> handlers = Volatile.Read(ref _uploadHandlers);
            if (!handlers.TryGetValue(methodId, out var handler))
            {
                // Announce the method's existence only after authorization, exactly like the message path.
                await SendUploadStreamFaultAsync(stream, RpcErrorCode.UnknownMethod,
                    $"No upload stream procedure is registered for method id {methodId}.").ConfigureAwait(false);
                return;
            }

            // Ambient context for a CallContext handler — the same slot the message dispatcher fills, scoped to this
            // call so a concurrent message dispatch keeps its own value on its own execution context.
            _callContext.Value = new RpcCallContext(callId, callLifetime.Token, null);
            try
            {
                UploadElementSource source = new(stream, callLifetime.Token);
                byte[] response = await handler(parameters, source, callLifetime.Token).ConfigureAwait(false);
                if (!source.Completed)
                {
                    // The handler returned without consuming the upload. The sender is still writing, and answering now
                    // would leave it blocked on a window nobody drains, so reset: its next write fails and the caller
                    // learns the handler stopped early instead of seeing a success it did not get.
                    stream.Abort();
                    return;
                }

                await RpcStreamFrames.WriteAsync(stream, RpcStreamFrames.TagResponse, response, callLifetime.Token).ConfigureAwait(false);
                await stream.CompleteAsync().ConfigureAwait(false);
            }
            finally
            {
                _callContext.Value = default;
            }
        }
        catch (StreamAbortedException)
        {
            callLifetime.Cancel();
        }
        catch (OperationCanceledException)
        {
            callLifetime.Cancel();
        }
        catch (RpcValidationFailedException ex)
        {
            await SendUploadStreamFaultAsync(stream, RpcErrorCode.ValidationFailed, ex.Message).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError($"RPC upload stream failed: {ex}");
            string detail = SendErrorDetails ? ex.Message : "An unhandled error occurred on the remote hub.";
            await SendUploadStreamFaultAsync(stream, RpcErrorCode.Unhandled, detail).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (stream.IsOpen)
                {
                    stream.Dispose();
                }
            }
            finally
            {
                // Matching decrement for the admission above; a leaked count would block every later drain.
                EndInFlightRequest();
            }
        }
    }

    /// <summary>
    /// Writes one fault frame and half-closes, then drains what the sender is still writing: the sender reads the answer
    /// only after its upload finished, so closing the read side early would turn an answerable error into a blocked
    /// write. The drain is bounded by the transport's MaxStreamBytes and ends when a sender gives up and resets.
    /// </summary>
    static async Task SendUploadStreamFaultAsync(IStreamHandle stream, int errorCode, string message)
    {
        try
        {
            await RpcStreamFrames.WriteAsync(stream, RpcStreamFrames.TagFault, RpcStreamFrames.EncodeFault(errorCode, message), CancellationToken.None).ConfigureAwait(false);
            await stream.CompleteAsync().ConfigureAwait(false);

            byte[] discard = System.Buffers.ArrayPool<byte>.Shared.Rent(16 * 1024);
            try
            {
                while (await stream.ReadAsync(discard, CancellationToken.None).ConfigureAwait(false) > 0)
                {
                    // The caller's remaining elements exist only to be thrown away.
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(discard);
            }
        }
        catch (StreamAbortedException)
        {
            // The sender already reset the stream — the reset is the answer, nothing left to report.
        }
        catch (OperationCanceledException)
        {
            // The connection went away while draining; the caller sees the session close instead of a fault.
        }
    }
}
