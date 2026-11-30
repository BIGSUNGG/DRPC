# DS_RPC (DRPC)

DRPC is a distributed RPC library for .NET that runs over reliable UDP. You declare your API as C# interfaces, annotate methods with `[RemoteProcedure]`, and a Roslyn source generator emits typed async stubs, incoming dispatch, connection wiring, and payload encoding — you never write transport or serialization code.

- **Transport** (RUDP with optional DTLS 1.2, or TCP with optional TLS 1.2/1.3) is delegated to [DS_Communication](https://github.com/BIGSUNGG/DS_Communication).
- **Serialization** is delegated to [DS_MessageProtocol](https://github.com/BIGSUNGG/DS_MessageProtocol).
- **DRPC itself** handles contract declaration, source generation, and the runtime hubs.

All runtime packages target `netstandard2.1` (the source generator targets `netstandard2.0`), so they are usable from modern .NET and other `netstandard2.1`-capable targets such as Unity 2021.2+ (they are **not** consumable from .NET Framework, which tops out at `netstandard2.0`). Since 3.5.0 the generator references Roslyn 4.3, so it also runs directly inside Unity 6's bundled compiler — no rebuilt `-unity` package is needed.

## Features

- Interface-based RPC contracts: declare once, call from the client with `await hub.MethodAsync(...)`, implement on the server with a `{Method}_Implementation` partial.
- Five delivery modes per method (`Unreliable`, `ReliableUnordered`, `Sequenced`, `ReliableOrdered`, `ReliableSequenced`) — chosen per declaration, mapped onto the RUDP stack.
- Fire-and-forget one-way calls (`OneWay = true`) with no response wait.
- Two-way RPC: the server can call back into connected clients through the same stub pattern.
- DTO parameters and returns via MessageProtocol messages (`[Message(MessageKind.NonId)]`), plus polymorphic delivery through message groups.
- Generic procedures (`[GenericProcedure]`) with compile-time-checked allowed type sets.
- Per-call response timeouts (`TimeoutMs`), caller-side cancellation tokens, and an opt-in server-side validation gate (`Validation = true`).
- Opt-in DTLS 1.2 packet encryption with certificate pinning.
- Transport selection (3.10): keep the default reliable-UDP path, or set `Transport = RpcTransport.Tcp` to run the same hubs over DS_Communication's TCP stack with TLS 1.2/1.3 — no contract, wire, or code-generation change.
- Streaming (3.11): a handler that returns `IAsyncEnumerable<T>` is streamed to the caller, and a handler that takes `IAsyncEnumerable<T>` consumes what the caller uploads — same contracts, same stubs, elements serialized as MessageProtocol messages, flow control and cancellation delegated to DS_Communication's stream channel (TCP only, opt-in).
- A structured error model surfaced as `RpcFaultException` with typed error codes.
- Peer contract negotiation (round 2): both ends exchange a version and a contract hash on connect, and a mismatch is counted and logged rather than made fatal.
- Cancellation and deadline propagation (round 2): a cancelled call also cancels the remote handler through an optional `RpcCallContext` parameter.
- OpenTelemetry-ready observability (round 2): one `Meter("DRPC")` and one `ActivitySource("DRPC")` behind listener checks that cost nothing when unused.
- Multi-endpoint failover (round 2): an ordered endpoint list with `ReconnectPolicy` backoff, exposed as `RpcClient.CurrentEndpoint`.
- Receiver filter hook (round 2): gate one-way broadcasts per connection for interest management, with no wire change.
- Peer identity negotiation (3.9): an optional application-identity handshake (peer id/role) on top of feature negotiation, with a server-side allowlist and a refusal reason carried on the wire before the connection closes.
- Session resume (3.9): after a drop, pending calls either replay on the re-established session (opt-in idempotency predicate) or fail with `SessionLost` — the default. Reconnection itself is DS_Communication's `ReconnectingConnector`.

Not in scope (handled by the sibling stacks): low-level sockets and the transport itself (DS_Communication), and the general serialization engine (DS_MessageProtocol). The payload wire format guarantees one-way encoding only — no cross-version wire compatibility is promised.

## Quick Start

This walkthrough builds a minimal client → server round trip. A complete, runnable version of everything shown here lives in [`Sandbox/`](Sandbox/).

### 0. Install the packages

Contract project (shared by both sides):

```powershell
dotnet add package DRPC.Attribute
dotnet add package DRPC.Shared
dotnet add package MessageProtocol
```

Client and server app projects:

```powershell
dotnet add package DRPC.Client      # client app
dotnet add package DRPC.Server      # server app
```

Both apps must also reference the shared contract project (mirrors `Sandbox/`, where each app has a `ProjectReference` to `Sandbox.Contracts`):

```powershell
dotnet add ./Client reference ./Contracts/Contracts.csproj
dotnet add ./Server reference ./Contracts/Contracts.csproj
```

Then reference the source generator as an analyzer in each project that declares or implements a hub (client and server apps):

```xml
<PackageReference Include="DRPC.CodeGenerator" Version="2.13.0"
                  OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
```

> Keep `MessageProtocol` referenced only by the contract project — its serializer generators do not need to propagate to the apps.

### 1. Declare the contract

`IServerProcedureDeclarations` = the server implements, the client calls. `IClientProcedureDeclarations` = the reverse. Return types are **plain** (no `Task`) — the generated stubs are already async.

```csharp
using DRPC;
using DRPC.Shared.Interface;

public interface IGameServerProcedures : IServerProcedureDeclarations
{
    [RemoteProcedure(methodId: 0)]                          // default: ReliableOrdered
    int Add(int value1, int value2);

    [RemoteProcedure(RpcDeliveryMode.Sequenced, 2)]         // delivery-mode override
    void SetPosition(int playerId, float x, float y);

    [RemoteProcedure(RpcDeliveryMode.ReliableUnordered, 3, OneWay = true)]
    void LogChat(string text);                              // fire-and-forget
}

public interface IGameClientProcedures : IClientProcedureDeclarations
{
    [RemoteProcedure(methodId: 0)]
    float EchoSum(List<float> values);
}
```

Both sides must share the same contract; `methodId` values are the wire dispatch keys.

### 2. Implement the server side

Declare a `partial` hub class inheriting `ServerHub<server contract, client contract>` and fill in a `{Name}_Implementation` partial for each served method. The generator emits everything else.

```csharp
using DRPC.Server.Network;

public partial class GameServerHub : ServerHub<IGameServerProcedures, IGameClientProcedures>
{
    private partial Task<int> Add_Implementation(int value1, int value2)
        => Task.FromResult(value1 + value2);

    private partial Task SetPosition_Implementation(int playerId, float x, float y)
        => Task.CompletedTask;

    private partial Task LogChat_Implementation(string text)
    {
        Console.WriteLine($"chat: {text}");
        return Task.CompletedTask;
    }
}
```

### 3. Implement the client hub

The walkthrough's server reverse-calls `EchoSum` on every client that connects, so the client must provide a hub class too — declare a `partial` class inheriting `ClientHub<server contract, client contract>` and fill in the implementation for each method in the client contract:

```csharp
using DRPC.Client.Network;

public partial class GameClientHub : ClientHub<IGameServerProcedures, IGameClientProcedures>
{
    private partial Task<float> EchoSum_Implementation(List<float> values)
        => Task.FromResult(values.Sum());
}
```

Without this class the client project does not compile: `GameClientHub` is the generated-contract type the walkthrough connects with, and the server's reverse call needs `EchoSum_Implementation` to exist.

### 4. Listen and connect

```csharp
// Server: listen; the callback runs per connected peer.
await using var handle = await GameServerHub.ListenAsync(9050, "secret-key", async hub =>
{
    // Reverse call into the client through its contract stub.
    float sum = await hub.EchoSumAsync(new List<float> { 1.5f, 2.25f });
});
Console.ReadLine();   // keep the server alive
```

```csharp
// Client: connect, then await the generated stubs.
using var hub = await GameClientHub.ConnectAsync("127.0.0.1", 9050, "secret-key");

int result = await hub.AddAsync(2, 3);                       // 5
await hub.SetPositionAsync(7, 1.25f, -3.5f);                 // Sequenced
await hub.LogChatAsync("hello");                             // one-way
```

That is the full loop: `ListenAsync` on the server, `ConnectAsync` on the client, `{Method}Async` stubs to call, `{Method}_Implementation` partials to serve. Run the Sandbox demo (below) to see it working end to end.

## Packages and Requirements

| Package | Contents |
| -------- | -------- |
| `DRPC.Attribute` | `[RemoteProcedure]`, `[GenericProcedure]`, `RpcDeliveryMode` (no dependencies) |
| `DRPC.Shared` | `HubBase` runtime, wire messages, error model, `RpcEndpointOptions` |
| `DRPC.Client` / `DRPC.Server` | Side-specific hub bases, generated `ConnectAsync` / `ListenAsync` wiring |
| `DRPC.CodeGenerator` | Roslyn source generator (development dependency, analyzer-only reference) |

Current versions: DRPC packages **3.11.2** (release tags are authoritative), `MessageProtocol` **3.6.0** (the unified `[Message]` attribute — see below), `Communication.Network.RUDP.*` / `Communication.Network.TCP.*` / `Communication.Shared` **3.2.2**.

Runtime packages target `netstandard2.1` and run on Unity and other `netstandard2.1`-capable frameworks. Building this repository or the sandbox from source requires the .NET 10 SDK.

## Declaring a Contract

```csharp
[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, methodId: 0, OneWay = false)]
int Add(int value1, int value2);
```

- `[RemoteProcedure]` with no arguments means `ReliableOrdered` with the `methodId` derived from a **name hash** (FNV-1a over the interface FQN, the method name and the parameter types). The id is therefore stable when you reorder declarations — it only changes if you rename the method, change its parameters, or move the contract interface. No warning is reported for an implicit id (`DRPCGEN004` was retired); a hash that collides with another id in the same contract is a compile error (`DRPCGEN005`).
- **Trap:** the first positional argument is the *mode*, not the method ID. `[RemoteProcedure(0)]` means `Unreliable`, not method ID 0. To set only the ID, write `[RemoteProcedure(methodId: 3)]`.
- Duplicate method IDs in one contract are a compile error (`DRPCGEN005`).
- Contract methods use plain return types, cannot return `Task`, cannot use `ref`/`out`, cannot be overloaded, and cannot be generic without `[GenericProcedure]` (all rejected as `DRPCGEN003`).
- Responses and errors are sent back using the delivery mode registered for the request's method ID.

## Delivery Modes

| `RpcDeliveryMode` | Guarantee |
| ------------------ | --------- |
| `Unreliable` | No delivery guarantee; fastest possible send. |
| `ReliableUnordered` | Delivered, but arrival order is not guaranteed. |
| `Sequenced` | Tolerates loss and reordering; newer calls supersede older ones — suited to continuous state updates. |
| `ReliableOrdered` | **Default.** Every call delivered, in order. |
| `ReliableSequenced` | Reliable delivery with newest-wins ordering for state streams. |

Semantics are provided by the RUDP transport stack; DRPC's `RpcDeliveryMode` is the only delivery enum you ever touch.

## Two-Way RPC (Server → Client)

The server's `onConnected` callback receives the peer hub, whose client-contract members are outgoing stubs:

```csharp
await using var handle = await GameServerHub.ListenAsync(9050, "secret-key", async hub =>
{
    float sum = await hub.EchoSumAsync(new List<float> { 1.5f, 2.25f, 4f });
});
```

The client implements its own contract the same way as the server does:

```csharp
public partial class GameClientHub : ClientHub<IGameServerProcedures, IGameClientProcedures>
{
    private partial Task<float> EchoSum_Implementation(List<float> values)
        => Task.FromResult(values.Sum());
}
```

Naming is ownership-based: the client-side hub inherits `ClientHub`, the server-side hub inherits `ServerHub`.

## DTOs and Polymorphic Messages

DTO parameters and return values are MessageProtocol message types. Decorate them once in the contract project with the unified `[Message]` attribute:

```csharp
using MessageProtocol;

[Message(MessageKind.NonId)]   // plain DTO: no wire ID, no category argument allowed
public partial class Player
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
}
```

Then use them directly in contracts — `[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] PlayerJoined Join(Player player);`

**Group polymorphism:** declare a parent (`MessageKind.Parent`) with an explicit wire ID and category, and child types (`MessageKind.Child`) inheriting it, then send derived instances through the parent-typed parameter. The concrete type is preserved on the wire and restored on arrival:

```csharp
[Message(MessageKind.Parent, 11, MessageCategory.Category2)]
public partial class ChatLine { public string Text { get; set; } = string.Empty; }

[Message(MessageKind.Child)]   // no ID argument — omitted ID defaults to a hash of the type's full name
public partial class ShoutChatLine : ChatLine { }

// Declared as: void ChatMessage(ChatLine line);  — sending ShoutChatLine arrives as ShoutChatLine.
```

## Generic Procedures

Generic contract methods require allowed type sets declared per type-parameter slot with `[GenericProcedure]` (`AllowMultiple`, one per slot):

```csharp
[RemoteProcedure(methodId: 5)]
[GenericProcedure(typeof(int), typeof(string))]
T GetConfig<T>();                       // call: await hub.GetConfigAsync<int>()

[RemoteProcedure(methodId: 6)]
[GenericProcedure(typeof(int), typeof(string))]
string Describe<T>(T value);            // call: await hub.DescribeAsync(42) — T inferred

[RemoteProcedure(methodId: 7)]
[GenericProcedure(0, typeof(int), typeof(string))]   // slot 0
[GenericProcedure(1, typeof(float), typeof(double))] // slot 1
[GenericProcedure(2, typeof(Player), typeof(ChatLine))] // slot 2
T1 Blend<T1, T2, T3>(T2 left, T3 right); // supported combinations are the Cartesian product
```

- A generic method whose type parameter appears only as a `[GenericMessage]` parameter (e.g. `void Unwrap<T>(GiftBox<T> box)`) inherits the allowed set from that message's `[GenericMessage]` composition declarations instead. `T` must be an ID-header message type there (`MessageKind.Standalone` / `Parent`/`Child` types — not `MessageKind.NonId` or primitives).
- Calls or declarations outside the allowed sets fail at compile time (`DRPCGEN008` / `DRPCGEN007`, `DRPCGEN009`) with a runtime throw as backstop.
- Generic type-parameter constraints (`where T : ...`) are not supported.
- **Wire compatibility warning:** the emitted combination index depends on declaration order. Reordering `[GenericProcedure]` lists changes the wire format for existing peers — this is not detected at compile time; manage it as a versioning concern.

## Timeouts and Cancellation

- Hub-wide response timeout: `hub.RpcTimeout` (default 30 seconds; `TimeSpan.Zero` or less, or `Timeout.InfiniteTimeSpan`, means unlimited). Expiry surfaces as `TimeoutException`.
- Per-call budget: `[RemoteProcedure(methodId: 9, TimeoutMs = 400)]` overrides the wait budget for that call only (positive milliseconds; `0`/negative is `DRPCGEN010`; combining `TimeoutMs` with `OneWay` warns `DRPCGEN011`). A budget that travels on the wire is capped on the receiving side at `int.MaxValue` ms (~24.8 days): a larger one saturates there rather than overflowing the receive timer, so a long budget never fails the call.
- Cancellation: every round-trip stub takes an optional trailing `CancellationToken`. Cancelling ends the wait immediately and frees the call slot; late responses are ignored. A peer that negotiated `Cancellation` (round 2) also cancels the remote handler's token — see [Cancellation and Deadline Budget](#cancellation-and-deadline-budget); peers without that feature still run the remote implementation to completion. One-way stubs take no token because there is no wait.
- `hub.MaxPendingCalls` (default 256) caps outstanding outgoing calls; reaching the limit fails new calls immediately with `InvalidOperationException` (fail-fast, no queuing). Set it to `0` to restore the previous behavior (unlimited).

## Validation Gate

Opt in per method with `Validation = true` to run an argument-level check before the implementation:

```csharp
[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 9, Validation = true)]
int TransferGold(int fromPlayer, int toPlayer, int amount);
```

```csharp
// Server hub: must return true for the implementation to run.
private partial Task<bool> TransferGold_Validate(int fromPlayer, int toPlayer, int amount)
    => Task.FromResult(amount > 0 && fromPlayer != toPlayer);

private partial Task<int> TransferGold_Implementation(int fromPlayer, int toPlayer, int amount)
    => Task.FromResult(amount);
```

- `_Validate` runs before `{Name}_Implementation`; returning `false` skips the implementation and the caller observes `RpcFaultException` with `RpcErrorCode.ValidationFailed` (7). One-way calls have no response channel, so a failed gate silently skips them.
- Fail-closed: if `Validation = true` but `_Validate` is not implemented, the generated partial declaration fails compilation — a missing validator can never silently pass.

## DTLS Encryption

Encryption is opt-in via `RpcEndpointOptions` and delegated to the transport stack (DTLS 1.2). Set any TLS field on either endpoint to enable it.

```csharp
// Server: provide a certificate.
var serverOptions = new RpcEndpointOptions
{
    ConnectionKey = "secret-key",
    ServerCertificate = certificate,          // X509Certificate2
};
await using var handle = await GameServerHub.ListenAsync(9050, serverOptions, OnConnected);

// Client: verify the server by target host (SAN/CN match) or by pinning.
var clientOptions = new RpcEndpointOptions { ConnectionKey = "secret-key" };
clientOptions.TlsCertificateValidation = der =>
    RudpTlsOptions.GetSha256Fingerprint(der) == expectedSha256Fingerprint;
using var hub = await GameClientHub.ConnectAsync("127.0.0.1", 9050, clientOptions);
```

Rules that matter:

- **Both ends must enable encryption.** A plaintext endpoint still completes the RUDP handshake but no RPC ever succeeds — this is a wire incompatibility, not a fallback.
- A client with neither `TlsTargetHost` nor `TlsCertificateValidation` set **rejects** the server certificate by default (fail-closed).
- The DTLS handshake completes after the connection key is accepted; handshake failure or timeout fails the connection. Handshake tuning knobs are intentionally not exposed.
- `RpcEndpointOptions.EnableCrc32c` is a separate both-ends-must-match integrity flag.
- `ConnectionKey` left `null`/unset does **not** mean "no key": it falls back to the transport layer's default key — a public constant, not authentication. Never rely on it for access control; pair it with DTLS and app-layer authorization (`AuthorizeRequestAsync`).
- A plaintext listener that keeps that default key still starts: `RpcEndpointOptions.AllowInsecurePlaintextDefaults` defaults to `true` in DRPC, preserving the behavior before the Communication 2.8.0 pin. Set it to `false` to adopt the transport's fail-closed guard — a listener with no TLS and the public default key is then refused at start.

## TCP Transport (3.10)

RUDP stays the default: if you never touch `Transport`, the wire, the behavior, and every existing test are unchanged. Setting `Transport = RpcTransport.Tcp` moves the *same* hubs onto DS_Communication's `TcpConnector`/`TcpListener` — DRPC still owns only contracts, stubs, and routing. The generated `ConnectAsync(host, port, options)` / `ListenAsync(port, options, onConnected)` stubs dispatch on the option, so consumer code does not change.

```csharp
// Server: TCP + TLS 1.2/1.3
var serverOptions = new RpcEndpointOptions
{
    Transport = RpcTransport.Tcp,
    TcpTls = new TcpTlsOptions { ServerCertificate = certificate },
};
await using var handle = await GameServerHub.ListenAsync(9050, serverOptions, OnConnected);

// Client: verify the certificate by pinning (fail-closed when no validation is provided)
var clientOptions = new RpcEndpointOptions
{
    Transport = RpcTransport.Tcp,
    TcpTls = new TcpTlsOptions
    {
        RemoteCertificateValidation = (_, cert, _, _) =>
            cert is not null && cert.GetCertHashString() == expectedThumbprint,
    },
};
using var hub = await GameClientHub.ConnectAsync("127.0.0.1", 9050, clientOptions);
```

What changes, and what does not:

| Aspect | RUDP (default) | TCP |
| ------ | -------------- | --- |
| Ordering / delivery modes | `RpcDeliveryMode` is meaningful per method | Always reliable and in order — a mode value is accepted but makes no observable difference |
| Session resume (`SessionResume`) | Supported (3.9) | **Not supported** — `NotSupportedException` |
| Streams per connection | Multiple (multiplexed) | **One** |
| Keep-alive | Communication's RUDP settings | `TcpTransportOptions.KeepAlive`, i.e. Communication's defaults (enabled, 60 s idle, 15 s interval, 4 probes) — not re-exposed by DRPC |
| Integrity (`EnableCrc32c`) | Opt-in CRC32c | `NotSupportedException` (TCP already checksums) |
| Dead-peer detection (`DisconnectTimeoutMs`) | Heartbeat window | `NotSupportedException` — EOF/reset and keep-alive decide |
| `ConnectionKey` | Supported (not authentication) | **Ignored** (documented) — a datagram key has no meaning on a stream, so a shared config keeps working |
| Encryption | DTLS 1.2 (TLS fields on the options) | TLS 1.2/1.3 via `TcpTls`; the DTLS fields throw instead of being silently dropped |
| Accept cap | `MaxConnections` (0 = unlimited → `int.MaxValue`) | Same value (0 = unlimited → `null`) |

Rules that matter:

- **RUDP-only settings are refused, not ignored.** `EnableCrc32c`, `DisconnectTimeoutMs`, `SessionResume`, the DTLS cluster (`ServerCertificate`, `TlsTargetHost`, `TlsCertificateValidation`, `TlsAllowNameOnlyCertificateMatch`), and `AllowInsecurePlaintextDefaults = false` throw `NotSupportedException` from `ToTcpTransportOptions()` when `Transport = Tcp`. Silently dropping a security or timeout setting would leave you believing it applied. `ConnectionKey` is the single documented exception.
- **The option bundles are transport-specific.** `ToTransportOptions()` (RUDP) throws when the transport is TCP and `ToTcpTransportOptions()` throws when it is RUDP — a half-configured endpoint fails loudly instead of being reinterpreted.
- **Mixing transports fails closed.** A TCP client pointed at a RUDP listener runs out its attempts and throws `InvalidOperationException`; there is no transport negotiation or silent fallback.
- TLS handshakes complete before a connection is handed to a hub, so a failed handshake never becomes a hub. See DS_Communication's `TCP.md` for the transport-level details.

## Streams (3.11)

A handler that returns `IAsyncEnumerable<T>` is streamed to the caller instead of being awaited once; a handler that takes `IAsyncEnumerable<T>` consumes elements the caller pushes, and its ordinary return value is the answer. Nothing new appears on the wire when you do not opt in: without `RpcEndpointOptions.Streams` the endpoint advertises no stream feature, the hello, the contract hash and every frame stay exactly as in 3.10.

```csharp
// Contract (shared): the stream IS the answer
[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 12)]
IAsyncEnumerable<Chunk> Download(string name);

// Server
private async IAsyncEnumerable<Chunk> Download_Implementation(string name)
{
    foreach (Chunk chunk in LoadChunks(name))     // your code decides how much to produce
    {
        yield return chunk;
    }

    await Task.CompletedTask;
}

// Client
await foreach (Chunk chunk in GameClientHub.DownloadAsync("level-1"))
{
    Write(chunk);                              // breaking out aborts the stream on the server
}

// Both endpoints (TCP only)
var options = new RpcEndpointOptions
{
    Transport = RpcTransport.Tcp,
    EnableFeatureNegotiation = true,            // required: the stream bits are negotiated on the hello
    Streams = new StreamOptions
    {
        AllowedRoutes = { RpcDownloadStream.Route, RpcUploadStream.Route },   // opt-in whitelist (omit = accept all)
        InitialWindowBytes = 64 * 1024,                // backpressure window, per stream
        MaxConcurrentStreams = 16,
    },
};
```

Uploads are the mirror image: the stream is an **argument**, and the method still answers with its return value once the caller finishes writing.

```csharp
// Contract (shared): the caller pushes elements, the handler answers
[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 13)]
int Import(IAsyncEnumerable<Chunk> chunks);

// Server — one enumeration, and the answer is the return value
private async Task<int> Import_Implementation(IAsyncEnumerable<Chunk> chunks)
{
    int total = 0;
    await foreach (Chunk chunk in chunks)
    {
        total += chunk.Length;                     // pull at your own pace; the window throttles the caller
    }

    return total;
}

// Client — the await completes after the handler answers
int bytes = await GameClientHub.ImportAsync(ReadLocalChunks("level-1"), cancellationToken);
```

- **Flow control is the transport's.** `WriteAsync` waits for credit, so a slow consumer stops the producer; DRPC never buffers more than one element. Tune `StreamOptions.InitialWindowBytes` rather than adding your own queue.
- **Cancellation propagates.** Cancelling the token or leaving the `await foreach` early aborts the stream; the handler's token fires at its next write (a handler parked on an unrelated `await` keeps running until then). On an upload, a cancelled caller gets `OperationCanceledException` and the server's enumeration simply ends.
- **A stream call made right after connect waits for the hello.** `PeerFeatures` is only known once this connection's hello (and, for the caller, the ack) is processed, and `ConnectAsync` does not wait for that. So the first stream call on a fresh connection waits instead of guessing: the opening end holds the call until the negotiated bit is known and then refuses locally (`NotSupportedException`) when the peer never advertised it — no stream frame is written, because a peer without a stream channel treats the first one as a protocol error and drops the whole session. The serving end does the same on its side and resets the stream unanswered (`Aborted`) when the verdict is "absent". The wait is bounded by `RpcEndpointOptions`' `RpcTimeout` (30 s by default, 10 s when that is unlimited) and is woken early by the connection ending, so an unnegotiated peer costs one bounded wait, never a hang.
- **Failures arrive as faults.** A handler exception reaches the client as `RpcFaultException` (`Unhandled`, plus the message when `SendErrorDetails` is on; validation failures are `ValidationFailed`), including when it happens before the first element — an empty stream never looks like success. On an upload the server writes the fault and keeps draining, so the still-writing caller finishes and then reads it instead of blocking.
- **A handler that stops early fails the caller.** Returning from an upload handler without consuming every element resets the stream, so the caller's next write throws (`SessionLost`) rather than believing it uploaded everything.
- **TCP only, both ends opt in.** `Streams` on a RUDP endpoint throws `NotSupportedException`; `Streams` without `EnableFeatureNegotiation` throws `InvalidOperationException`. A hub that only does ordinary calls is byte-identical to 3.10.
- **One stream per method.** An `IAsyncEnumerable<T>` parameter is an upload, an `IAsyncEnumerable<T>` return is a download, and a method cannot combine them or take two (`DRPCGEN016`).
- **Streams are not counted against `MaxConcurrentIncoming`** — the cap lives in `StreamOptions.MaxConcurrentStreams`, and stream limits (`MaxStreamBytes`, `MaxTotalBytes`, `MaxChunkBytes`) are Communication's settings, not DRPC's. Streams cannot be resumed after a reconnect.

## Connection Options

`RpcEndpointOptions` bundles endpoint settings (all default to unset except the finite cap): `Transport` (`Rudp` by default, or `Tcp` — see §TCP Transport above), `TcpTls` (TCP TLS options, reused verbatim from Communication), `Streams` (`StreamOptions` for streams in either direction — TCP only, see §Streams above), `ConnectionKey`, `ConnectTimeoutMs` (0 = built-in default of roughly 5 s), `DisconnectTimeoutMs` (0 = built-in default of roughly 5 s, dead-peer detection), `MaxConnections` (server-side concurrent-accept cap, default `RpcEndpointOptions.DefaultMaxConnections` = 1024; 0 = unlimited, the previous behavior — sent to the transport as `int.MaxValue`, since Communication 2.8.0 reads a null cap as 1000), `EnableCrc32c`, `AllowInsecurePlaintextDefaults` (server-side; default `true` keeps keyless plaintext listeners working, `false` makes the transport refuse them), the TLS fields above, and — since round 2 — `Endpoints`, `ReconnectPolicy`, `ReceiverFilter`, `RejectContractMismatch`, `EnableFeatureNegotiation` (off by default: no hello leaves the endpoint, which is what keeps a mixed 3.7.0 fleet working), plus the read-only negotiated `PeerFeatures` (kept for source compatibility only and marked obsolete, always `None` — read the per-connection result from `HubBase.PeerFeatures` instead, because a server's peers share one options instance). Pass it to `ConnectAsync(host, port, options)` / `ListenAsync(port, options, onConnected)` instead of the plain `connectionKey` string overloads.

For code that composes hubs manually instead of using generated wiring, `RpcClient.ConnectAsync<THub>` (with a connect-timeout overload) and `RpcHost.ListenAsync<THub>` (with a `maxConnections` overload) are the underlying helpers.

The server listen handle (`RpcListenHandle`) is `IAsyncDisposable`, exposes `ListenTask` (guaranteed to complete on stop/cancel), and `ActiveConnectionCount`.

## Cancellation and Deadline Budget

Round 2 lets a cancellation reach the peer instead of only ending the local wait. Both halves are opt-in per contract method through `CallContext = true`:

```csharp
[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 23, CallContext = true)]
int WaitForCancel(int delayMs);
```

```csharp
private partial async Task<int> WaitForCancel_Implementation(int delayMs, RpcCallContext rpcCallContext)
{
    Console.WriteLine($"call {rpcCallContext.CallId}, deadline {rpcCallContext.Deadline?.ToString() ?? "none"}");
    await Task.Delay(delayMs, rpcCallContext.CancellationToken);
    return delayMs;
}
```

- `RpcCallContext` is `CallId`, `CancellationToken`, and `Deadline` (`DateTimeOffset?`, null when unlimited). It never travels in the payload, so `MethodId`, the contract hash, and validation signatures are unaffected. Existing methods keep their exact signatures.
- The generator appends the parameter to the `_Implementation` declaration only. Hand-written implementations just add it there.
- Sending: cancelling the `CancellationToken` ends the local wait first, then sends exactly one `ProcedureCallCancelMessage` (only when the peer negotiated `Cancellation`).
- Receiving: a V2 request builds a `CancellationTokenSource` from the remaining budget and cancels it when the cancel message arrives. A budget that is already spent answers `Timeout` **without** running the handler.
- Exactly one response is sent per call: a peer-cancelled call answers `Cancelled` (8), a spent budget answers `Timeout` (3). The concurrency slot is always released, so `hub.InFlightRequestCount` and `hub.PendingCallCount` return to zero.
- Only an explicit per-call budget (attribute `TimeoutMs` or the `timeout` argument) is put on the wire. The hub-wide `RpcTimeout` stays a local decision, which keeps the default path allocation-free.
- The receiving `CancellationToken` also fires when the **session drops** (`Disconnect()`, a dead peer, `RpcListenHandle.Dispose()`), not only on an explicit cancel or a spent budget; observe it when a handler owns files, transactions or long loops. DRPC never aborts your method — it cancels the token, and nothing can be sent after the drop, so no error frame results. An un-negotiated (V1) pair has no cancel frame at all: the caller's cancellation never reaches the handler. A **one-way** request (call id `0`) is not tracked for cancellation — its handler token is `CancellationToken.None` — so observe `IsDisconnected` or the `Disconnected` event there instead.
- The inbound call state is recorded **before** `AuthorizeRequestAsync` runs, so a cancel arriving while your authorization hook is deciding still reaches the handler; rejected calls are still `PermissionDenied` and counted as before.

## Peer Contract Negotiation

On connect, **an endpoint that opted into negotiation** sends a `RpcPeerHelloMessage` carrying `RpcContract.Version`, a feature bitmask, and a 16-hex contract hash aggregated over every `[RemoteProcedure]` in the two declaration interfaces. The peer answers with `RpcPeerHelloAckMessage`.

- Negotiation is **opt-in**: `RpcEndpointOptions.EnableFeatureNegotiation = true` (default `false`). With the default no endpoint initiates a hello, so the wire is byte-for-byte the 3.7.0 one while the peer stays quiet — a mixed deployment (a new endpoint next to a 3.7.0 peer) works in both directions, and every hub's `PeerFeatures` stays `None`. `Sandbox/mixed-version-check.sh` runs that pairing against the last release tag.
- Enable it only when every peer runs 3.8 or later. A 3.7.0 peer cannot parse message id 3 and drops the session, and that is precisely why the default sends nothing.
- Receiving is unconditional: an endpoint answers a hello with an ack even when its own `EnableFeatureNegotiation` is `false`, and activates the shared features for that peer. Answering is always safe because only a build that knows message ids 3 and 4 sends a hello, so a 3.8 fleet can also be rolled out one side at a time — the side that keeps the default never initiates, but it does answer.
- Features activate on the **intersection**: `RpcPeerFeatures.Cancellation` (0x1) and `RpcPeerFeatures.DeadlineBudget` (0x2). Read the result from `HubBase.PeerFeatures` — the per-connection value. `RpcEndpointOptions.PeerFeatures` still compiles but is `[Obsolete]` and stays `None` (kept for source compatibility only; a single options instance is shared by every accepted peer, so it cannot hold a per-peer result).
- A version or hash mismatch does **not** block calls: it increments `rpc.peer.contract_mismatch` and emits one trace warning. Set `RpcEndpointOptions.RejectContractMismatch = true` to refuse the connection instead — handy in tests and closed fleets.
- Only a hub whose generated `RegisterRpcHandlers()` ran `PublishContract` has a contract to announce, so hand-composed hubs and test doubles never start negotiation on their own.

## Multi-Endpoint Failover

```csharp
var options = new RpcEndpointOptions
{
    ConnectionKey = key,
    ConnectTimeoutMs = 500,
    Endpoints = new[]
    {
        new RpcEndpoint("10.0.0.5", 7777),
        new RpcEndpoint("backup.example.com", 7777)
    },
    ReconnectPolicy = new ReconnectPolicy { InitialDelay = TimeSpan.FromMilliseconds(250), MaxAttempts = 12 }
};

using GameClientHub hub = await GameClientHub.ConnectAsync("ignored", 0, options, cancellationToken);
Console.WriteLine(RpcClient.CurrentEndpoint);   // the candidate that accepted, e.g. 10.0.0.5:7777
```

Candidates are tried in order. A failed candidate counts as one consecutive failure (a pass that fails on every candidate waits `ReconnectPolicy.NextDelay(failures - 1)` and starts over), and `MaxAttempts` caps those consecutive connect failures — `null` = until cancelled. Without a policy the previous single-shot behavior is kept, including the `InvalidOperationException` on failure. The backoff wait is cancellable, and the retry loop is serialized **per destination** (the sorted candidate `host:port` list), so parallel `ConnectAsync` calls to the same destination cannot fan out into duplicate loops while unrelated destinations never queue behind each other. The wire format is unchanged.

## Receiver Filter (Interest Management)

```csharp
var options = new RpcEndpointOptions
{
    ReceiverFilter = (connectionId, hubName, methodName) => interest.Contains(connectionId)
};
```

The predicate runs for **one-way sends only**, before the payload is serialized, and receives the target `HubBase.ConnectionId`, the hub type name and the contract method name. `false` skips the send and increments `rpc.requests.dropped{reason=receiver_filter}`; a throwing predicate skips only that send (`reason=receiver_filter_error`) and logs once. The default `null` is the previous broadcast behavior, unchanged.

Round trips are never filtered — silently dropping one would strand the caller. The interest decision itself (cull distance, grid, …) belongs to the layer above; UniNet is the intended consumer of this hook.

## Peer Identity (3.9)

```csharp
// server: an allowlist makes verification mandatory
var options = new RpcEndpointOptions
{
    EnableFeatureNegotiation = true,
    PeerIdentity = new RpcPeerIdentityOptions { AllowedPeerRoles = new[] { "game-server" } },
};
```

- Two new messages (ids 7 and 8) carry `PeerId`/`PeerRole` and an accept/refuse answer. They are only sent to a peer that advertised `RpcPeerFeatures.PeerIdentity` (0x4), so a 3.7/3.8 peer never receives a frame it cannot parse — the hello layout is untouched.
- Verification runs on the receiving side: `AllowedPeerIds`/`AllowedPeerRoles` (ordinal, case-sensitive) or `RequirePeerIdentity`. An allowlist with at least one entry makes verification mandatory; a refusal sends `RpcPeerIdentityAckMessage(false, reason)` and flushes it before closing, so the refused side can read the reason.
- Read the result from `HubBase.IsPeerIdentityVerified` / `PeerId` / `PeerRole`; the refusal reason is `HubBase.PeerIdentityRejectionReason` on one side and the ack's `Reason` on the other. Requests that arrive before verification are refused with `PermissionDenied`.
- This is an **application identity**, not transport authentication: pair it with DTLS (`TlsCertificateValidation`) and DS_Communication's certificate handling when you need cryptographic proof.
- Setting `PeerIdentity` without `EnableFeatureNegotiation` throws at `AttachEndpointOptions` — a listener that would refuse every call is a configuration mistake, not a silent no-op.

## Session Resume (3.9)

```csharp
var options = new RpcEndpointOptions
{
    SessionResume = new RpcSessionResumeOptions
    {
        Mode = RpcSessionResumeMode.ResendIdempotent,          // default: FailNonIdempotent
        IsIdempotent = (hubTypeName, methodId) => methodId is 1 or 2,
    },
};
```

- Off by default (`SessionResume = null`): a drop fails pending calls and raises `Disconnected` exactly as in 3.8.3.
- When on, a drop raises `HubBase.SessionLost` instead of ending the hub. `RpcSessionResumeDriver` re-dials through DS_Communication's `ReconnectingConnector` (honouring `ReconnectPolicy`) and re-attaches the new session to the **same hub instance**, so the reference you got from `ConnectAsync` stays valid.
- Default policy (`FailNonIdempotent`) settles every waiting call with `RpcFaultException(callId, RpcErrorCode.SessionLost, reason)`. `ResendIdempotent` replays only the calls your predicate marks idempotent, keeping the original call id and wire layout; the rest still fail with `SessionLost`. Nothing is replayed unless you opt in — a silently duplicated `SetGold` is worse than a failed one.
- Budget belongs to the call: time spent disconnected still counts down, and a call that expired meanwhile fails with `TimeoutException` instead of being replayed.
- Giving up (`AbandonSessionResume`) fails the remaining calls with `SessionLost` and raises `Disconnected` once. An explicit `Disconnect()` always wins over resume.
- Contract and identity are per connection: a resumed session renegotiates both from scratch.
- A replay waits for that handshake: it goes out only after contract, features and identity are renegotiated, so a `RequirePeerIdentity` listener never sees an early replay (`PermissionDenied`). The replay also keeps the wire deadline the first attempt carried, so the remaining budget survives the reconnect instead of resetting.

## Error Model

Remote and local failures surface as exceptions on the calling side:

| `RpcErrorCode` | Value | Observed as |
| ---------------- | ----- | ----------- |
| `Unhandled` | 1 | `RpcFaultException` — the peer's implementation body threw. |
| `UnknownMethod` | 2 | `RpcFaultException` — method ID not registered on the peer. |
| `Timeout` | 3 | `TimeoutException` on the caller — never sent on the wire. |
| `Disconnected` | 4 | `InvalidOperationException` on the caller — never sent on the wire. |
| `Overloaded` | 5 | `RpcFaultException` — peer's `MaxConcurrentIncoming` exceeded, the peer is draining for shutdown, or the peer is still registering its RPC handlers (retry). |
| `PermissionDenied` | 6 | `RpcFaultException` — peer's `AuthorizeRequestAsync` hook denied the call. |
| `ValidationFailed` | 7 | `RpcFaultException` — peer's `_Validate` gate rejected the call, or the inbound call id is already in flight. |
| `Cancelled` | 8 | `RpcFaultException` — the peer cancelled the in-flight call (round 2 cancel propagation). A deadline that was already spent answers `Timeout` (3) instead. |

```csharp
try
{
    await hub.TransferGoldAsync(7, 7, -50);
}
catch (RpcFaultException fault) when (fault.ErrorCode == RpcErrorCode.ValidationFailed)
{
    Console.WriteLine($"rejected: {fault.Message}");   // CallId and original message available
}
```

**Inbound call ids are bounded by the 32-bit response field.** A V2 request (`ProcedureCallRequestMessageV2`, `CallId` is a `long`) must use an id in `1..uint.MaxValue` (`0` marks one-way). An out-of-range id disconnects the peer instead of running the method, because a truncated response id could complete another caller's pending call; DRPC's own sender never produces one. This only matters for a hand-written sender or a MessageProtocol-level peer, and lifting the limit needs a 64-bit response-id variant in `DS_MessageProtocol`.

## Hub Runtime Knobs

Configure on the hub instance, ideally right after connect/listen:

```csharp
hub.RpcTimeout = TimeSpan.FromSeconds(5);   // default 30 s
hub.MaxConcurrentIncoming = 32;             // default 32; set only while idle
hub.SendErrorDetails = false;               // stop leaking exception text in Unhandled errors
hub.MaxPendingCalls = 256;                  // default 256
hub.Disconnected += () => Console.WriteLine("dropped");
hub.Dispose();                              // cancels pending calls, closes the session
```

- `MaxConcurrentIncoming` (default 32): excess non-one-way calls get `Overloaded`; one-way calls are dropped. Only set it immediately after connection or while idle. `0` = unlimited (the previous default).
- `MaxPendingCalls` (default 256): `0` = unlimited (the previous default).
- Graceful shutdown (opt-in): `await handle.DrainAsync(TimeSpan.FromSeconds(10))` stops accepting, refuses new requests and streams (`Overloaded` / one-way dropped) and waits for the handlers and stream transfers already running; then call `Dispose()`. `Dispose()` alone keeps its immediate, non-waiting behavior.
- `SendErrorDetails` (default `true`): `false` sends a fixed generic message instead of exception details — recommended for internet-exposed endpoints. Server-side trace logs always keep the full detail.
- `AuthorizeRequestAsync(int methodId)`: override on a server hub for per-method permission checks. Denials return `PermissionDenied` (one-way calls are dropped silently). The check runs before the method table lookup, so it does not reveal whether a method exists.
- `LastDisconnectReason`: read inside the `Disconnected` handler for the observed cause of the drop.

## Generator Diagnostics

The source generator rejects invalid hubs at compile time:

| ID | Severity | Meaning |
| ---- | -------- | ------- |
| `DRPCGEN001` | error | Hub class is not `partial`. |
| `DRPCGEN002` | error | Class does not inherit `ClientHub<,>`/`ServerHub<,>` with contract type arguments. |
| `DRPCGEN003` | error | Unsupported member: unsupported types, `ref`/`out`, generic method without `[GenericProcedure]`, `Task` return, or overloads. |
| `DRPCGEN005` | error | Duplicate method ID within one contract. |
| `DRPCGEN006` | error | `OneWay = true` but return type is not `void`. |
| `DRPCGEN007`–`009` | error | Invalid generic-procedure declarations or undeclared type arguments at call sites. |
| `DRPCGEN010`–`011` | error/warning | `TimeoutMs` misuse (non-positive; combined with `OneWay`). |
| `DRPCGEN012` | error | A hand-declared hub constructor never reaches the generated `RegisterRpcHandlers()` — call it from that constructor (directly or through a helper it calls declared on that same hub) or chain with `: this(...)`. A derived hub is not exempt: `: base(<base hub ctor>)` publishes the *base* hub's table. |
| `DRPCGEN013` | error | An explicit `[RemoteProcedure(...)]` `methodId` is negative — it must be `-1` (auto) or a non-negative id. |
| `DRPCGEN014` | error | A hub is nested inside another type — the generator extends hubs from a namespace-scope partial, so declare the hub as a top-level type. |

Declaring your own hub constructor skips the generated one, so that constructor must reach `RegisterRpcHandlers()` itself — call it (also as `this.RegisterRpcHandlers()` or through a helper method the constructor declares) or chain to a constructor that does with `: this(...)`. Without it the inbound method table stays empty and every inbound call fails as `UnknownMethod`, so the generator reports `DRPCGEN012` as a build error. The only exemption is a hub whose incoming contract declares no method (an empty table is its correct state). A derived hub is **not** exempt: the generator emits `{Method}_Requested` per hub and the registration table holds instance delegates, so `: base(<base hub ctor>)` (or a helper declared on the base hub) publishes the base hub's delegates and the derived hub's own `{Method}_Implementation` never runs — a derived hub must call its own `RegisterRpcHandlers()` too.

## Building and Testing

```powershell
dotnet build DRPC.slnx -c Release
dotnet test  DRPC.slnx -c Release     # 366 tests: 112 generator, 151 unit, 103 E2E over real RUDP/TCP loopback
```

Use `-c Release`: Debug builds can fail to copy `DRPC.CodeGenerator.dll` while a language server holds the file.

## Sandbox Demo

`Sandbox/` contains a complete working demo (contracts, server, client) covering: delivery modes, one-way, DTOs, group polymorphism, generic procedures, the validation gate, and DTLS:

```powershell
dotnet build DRPC.slnx -c Release
dotnet run --no-build -c Release --project Sandbox/Sandbox.Server   # listens on 127.0.0.1:9050, key "sandbox-key"
dotnet run --no-build -c Release --project Sandbox/Sandbox.Client   # in a second terminal
```

The server console shows the calls arriving (including the server→client reverse calls), and stops on ENTER. Run the server with `--tls` to enable DTLS with a self-signed certificate — it prints the SHA-256 fingerprint, which you pass to the client as `--tls <fingerprint>` for pinning.

## Documentation and Legacy

- An agent-consumable usage manual for coding agents (pi / Claude Code / Codex skill format) that write code against the DRPC packages lives at [`skills/drpc/SKILL.md`](skills/drpc/SKILL.md) — overview, full feature usage, error model, and advanced tuning.
- Deeper documentation lives in the [`Document/`](Document/) Obsidian vault — start at [`Document/01-Overview/Home.md`](Document/01-Overview/Home.md); the full public API surface is [`Document/03-Reference/Public-API.md`](Document/03-Reference/Public-API.md), and production hardening guidance is [`Document/04-Guides/Production-Hardening.md`](Document/04-Guides/Production-Hardening.md).
- The pre-2.0 1.x codebase and its docs are archived under [`Legacy/`](Legacy/).
