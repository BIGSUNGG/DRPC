---
name: drpc
description: Usage manual for DRPC (DS_RPC) — a declarative RPC library for .NET/Unity over reliable UDP or TCP. Use when writing or debugging C# code that consumes the DRPC NuGet packages (DRPC.Attribute, DRPC.Shared, DRPC.Client, DRPC.Server, DRPC.CodeGenerator) — declaring RPC contracts, implementing client/server hubs, connecting and listening, choosing delivery modes, handling RPC exceptions and faults, tuning timeouts/concurrency/encryption (DTLS/TLS), switching transport to TCP, or fixing DRPCGEN* source-generator diagnostics.
---

# DRPC — Agent Usage Manual

This is the operator's manual for **consuming** DRPC as a library (from another project). It is not a contributor guide. Everything here reflects the current implementation.

## Overview

DRPC is a distributed RPC framework for .NET that runs over reliable UDP (RUDP). You declare your API as C# interfaces, annotate methods with `[RemoteProcedure]`, and a Roslyn source generator emits typed async call stubs, inbound dispatch, connection wiring, and payload encoding. You never write transport or serialization code.

- **Transport** (RUDP with DTLS 1.2, or TCP with TLS 1.2/1.3 since 3.10) is delegated to `DS_Communication` (NuGet: `Communication.Network.RUDP.*` / `Communication.Network.TCP.*`, `Communication.Shared`).
- **Serialization** is delegated to `DS_MessageProtocol` (NuGet: `MessageProtocol`).
- **DRPC** owns contract declaration, source generation, and the runtime hubs.

| Package | What it gives you |
| --- | --- |
| `DRPC.Attribute` | `[RemoteProcedure]`, `[GenericProcedure]`, `RpcDeliveryMode` (no dependencies) |
| `DRPC.Shared` | `HubBase` runtime, wire messages, error model, `RpcEndpointOptions` |
| `DRPC.Client` / `DRPC.Server` | Side-specific hub bases; generated `ConnectAsync` / `ListenAsync` wiring |
| `DRPC.CodeGenerator` | Roslyn source generator — development dependency, analyzer-only reference |

**Platform:** runtime packages target `netstandard2.1` — usable from modern .NET and Unity 2021.2+. NOT consumable from .NET Framework (tops out at netstandard2.0). Since 3.5.0 the generator references Roslyn 4.3 and runs inside Unity 6's bundled compiler directly.

**Mental model (memorize these four):**

1. Contracts are interfaces: `IServerProcedureDeclarations` = server implements / client calls; `IClientProcedureDeclarations` = the reverse. Both sides share the same contract assembly.
2. Contract methods use **plain return types** (`int Add(int a, int b);`) — never `Task`. The generator creates `Task`-returning stubs.
3. Calling side gets `{Method}Async(...)` stubs; implementing side fills `private partial Task<T> {Method}_Implementation(...)` in a `partial` hub class.
4. The wire payload format has **no cross-version compatibility guarantee** — build both ends with the same package versions.

## Installation & Project Setup

Three projects: a shared **Contracts** project (both sides reference it), a client app, and a server app.

```powershell
# Contracts project (shared by both sides)
dotnet add package DRPC.Attribute
dotnet add package DRPC.Shared
dotnet add package MessageProtocol

# Client / server app projects
dotnet add package DRPC.Client      # client app
dotnet add package DRPC.Server      # server app
dotnet add ./Client reference ./Contracts/Contracts.csproj
dotnet add ./Server reference ./Contracts/Contracts.csproj
```

Each app that declares or implements a hub must also reference the generator as an **analyzer**:

```xml
<PackageReference Include="DRPC.CodeGenerator" Version="<latest-stable>"
                  OutputItemType="Analyzer" ReferenceOutputAssembly="false" />
```

Use matching stable versions of all DRPC packages (check NuGet for the current release line). Keep `MessageProtocol` referenced only by the contract project — its serializer generators do not need to propagate to the apps.

A complete runnable example (contracts + server + client covering every feature below) lives in the DRPC repository's [`Sandbox/`](https://github.com/BIGSUNGG/DS_RPC) directory.

## Declaring Contracts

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
```

`[RemoteProcedure]` signature: `(RpcDeliveryMode mode = ReliableOrdered, int methodId = -1)` plus named args `OneWay`, `TimeoutMs`, `Validation`.

**Method IDs:** omit `methodId` and the generator assigns a stable FNV-1a hash of (interface FQN + method name + parameter signature) — the same name always maps to the same wire ID, independent of declaration order. Hash collisions inside one contract are a compile error (`DRPCGEN005`).

> **Trap #1:** the first positional argument is the *mode*, not the ID. `[RemoteProcedure(0)]` means `Unreliable`, NOT method ID 0. To set only the ID, write `[RemoteProcedure(methodId: 3)]`.

**Contract rules (violations are compile errors, see Generator Diagnostics):**

- Plain return types only — no `Task`/`Task<T>` returns (`DRPCGEN003`).
- No `ref`/`out` parameters, no overloading (same method name twice) — `DRPCGEN003`.
- No generic methods without `[GenericProcedure]` — `DRPCGEN003`.
- `OneWay = true` requires a `void` return — `DRPCGEN006`.
- Responses and errors are sent back using the delivery mode registered for the request's method ID.

**Supported parameter/return types:** primitives, `string` (null allowed), `enum`, `T?` (primitive/enum), `byte[]`, one-dimensional arrays, `List<T>`, and MessageProtocol message types. **Not supported:** `ref`/`out`, `Dictionary`, `IEnumerable<T>` (other than `List<T>`), `Span`-like types. `byte[]`, arrays, and `List<T>` arguments must be **non-null** (null throws NRE).

## Delivery Modes

Per-method `RpcDeliveryMode` — the only delivery enum you ever touch; semantics are provided by the RUDP stack.

| Mode | Guarantee | Use for |
| --- | --- | --- |
| `Unreliable` | No guarantee; fastest send | Throwaway telemetry |
| `ReliableUnordered` | Delivered, any order | Events where order doesn't matter |
| `Sequenced` | Loss/reordering tolerated; newer supersedes older | Continuous state streams (position) |
| `ReliableOrdered` | **Default.** Every call, in order | Commands, transactions |
| `ReliableSequenced` | Reliable + newest-wins ordering | State streams that must not lose updates |

## DTOs and Polymorphic Messages

DTO parameters and return values are MessageProtocol message types. Decorate them in the contract project with the unified `[Message]` attribute:

```csharp
using MessageProtocol;

[Message(MessageKind.NonId)]   // plain DTO: no wire ID, no category argument allowed
public partial class Player
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
}
// then: [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] PlayerJoined Join(Player player);
```

**Group polymorphism:** declare a parent (`MessageKind.Parent` with explicit wire ID + category) and children (`MessageKind.Child`, no ID — omitted ID defaults to a hash of the type's full name). Send derived instances through a parent-typed parameter; the concrete type survives the wire:

```csharp
[Message(MessageKind.Parent, 11, MessageCategory.Category2)]
public partial class ChatLine { public string Text { get; set; } = string.Empty; }

[Message(MessageKind.Child)]
public partial class ShoutChatLine : ChatLine { }

// Declared: void ChatMessage(ChatLine line);  — a sent ShoutChatLine arrives as ShoutChatLine.
```

## Generic Procedures

Generic contract methods require per-slot allowed type sets via `[GenericProcedure]` (`AllowMultiple`, one attribute per slot):

```csharp
[RemoteProcedure(methodId: 5)]
[GenericProcedure(typeof(int), typeof(string))]
T GetConfig<T>();                        // call: await hub.GetConfigAsync<int>()

[RemoteProcedure(methodId: 6)]
[GenericProcedure(typeof(int), typeof(string))]
string Describe<T>(T value);             // call: await hub.DescribeAsync(42) — T inferred

[RemoteProcedure(methodId: 7)]
[GenericProcedure(0, typeof(int), typeof(string))]    // slot 0
[GenericProcedure(1, typeof(float), typeof(double))]  // slot 1
[GenericProcedure(2, typeof(Player), typeof(ChatLine))] // slot 2
T1 Blend<T1, T2, T3>(T2 left, T3 right); // supported combos = Cartesian product
```

- A type parameter used only as a `[GenericMessage]` parameter (e.g. `void Unwrap<T>(GiftBox<T> box)`) inherits its allowed set from that message's `[GenericMessage]` composition declarations instead — no `[GenericProcedure]` needed. There `T` must be an ID-headered message type (`Standalone`/`Parent`/`Child`), not `NonId` or a primitive.
- Undeclared type arguments fail at compile time (`DRPCGEN008` at call sites, `DRPCGEN007`/`DRPCGEN009` for bad declarations) with a runtime throw as backstop.
- More than 64 declared combinations per method (slots × allowed types) is rejected (`DRPCGEN009`).
- Generic constraints (`where T : ...`) are **not supported**.
- **Wire-compat warning:** the emitted combination index depends on `[GenericProcedure]` declaration order. Reordering the list silently changes the wire format for existing peers — version it deliberately.

## Hubs, Connect, and Listen

**Server hub** — `partial` class inheriting `ServerHub<server contract, client contract>`:

```csharp
using DRPC.Server.Network;

public partial class GameServerHub : ServerHub<IGameServerProcedures, IGameClientProcedures>
{
    private partial Task<int> Add_Implementation(int value1, int value2)
        => Task.FromResult(value1 + value2);

    private partial Task LogChat_Implementation(string text)
    {
        Console.WriteLine($"chat: {text}");
        return Task.CompletedTask;
    }
}
```

**Client hub** — same pattern, inheriting `ClientHub<server contract, client contract>`. If the server ever reverse-calls the client, the client hub is mandatory (the generated connect type won't compile without it):

```csharp
using DRPC.Client.Network;

public partial class GameClientHub : ClientHub<IGameServerProcedures, IGameClientProcedures>
{
    private partial Task<float> EchoSum_Implementation(List<float> values)
        => Task.FromResult(values.Sum());
}
```

**Listen / connect:**

```csharp
// Server — the onConnected callback runs per accepted peer hub.
await using var handle = await GameServerHub.ListenAsync(9050, "secret-key", async hub =>
{
    float sum = await hub.EchoSumAsync(new List<float> { 1.5f, 2.25f });  // server -> client call
});
Console.ReadLine();   // keep the server alive

// Client — then await generated stubs.
using var hub = await GameClientHub.ConnectAsync("127.0.0.1", 9050, "secret-key");
int result = await hub.AddAsync(2, 3);                        // 5
await hub.SetPositionAsync(7, 1.25f, -3.5f);                  // Sequenced
await hub.LogChatAsync("hello");                              // one-way, no wait
```

Generated connection surfaces per hub (overload families):

- `ConnectAsync(host, port [, connectionKey | RpcEndpointOptions] [, CancellationToken])`
- `ListenAsync(port [, connectionKey | RpcEndpointOptions] [, onConnected] [, CancellationToken])`
- `connectionKey` `null`/omitted means the transport layer's default key — a public constant, **not authentication**. Never use it as an auth mechanism; combine it with DTLS and app-layer authorization (`AuthorizeRequestAsync`).
- A keyless **plaintext** listener still starts: `RpcEndpointOptions.AllowInsecurePlaintextDefaults` is `true` by default in DRPC (Communication 2.8.0's own default is `false`). Set it to `false` to make the transport refuse a listener that has no TLS and the public default key.
- Outgoing stubs are **async-only** (`{Method}Async`); round-trip stubs take an optional trailing `CancellationToken`. One-way stubs take no token (nothing to wait for).
- `RpcListenHandle`: `IAsyncDisposable`, `ListenTask` (always completes on stop/cancel), `ActiveConnectionCount`.

For code that composes hubs manually instead of using generated wiring: `RpcClient.ConnectAsync<THub>(...)` (has a connect-timeout-ms overload) and `RpcHost.ListenAsync<THub>(...)` (has a `maxConnections` overload), with `HubSessionFactory.CreateRudpSession(channel, hub)` as the session factory. The TCP twins take the byte-channel factory instead: `RpcClient.ConnectTcpAsync<THub>(host, port, RpcEndpointOptions, Func<IByteChannel, THub>, ct)` and `RpcHost.ListenTcpAsync<THub>(port, RpcEndpointOptions, Func<IByteChannel, THub>, onConnected, ct)`, with `HubSessionFactory.CreateTcpSession(channel, hub)`.

## Exception & Error

Remote and local failures surface as exceptions on the calling side:

| `RpcErrorCode` | Value | Observed as | Cause |
| --- | --- | --- | --- |
| `Unhandled` | 1 | `RpcFaultException` | Peer's implementation body threw |
| `UnknownMethod` | 2 | `RpcFaultException` | Method ID not registered on peer (version drift between ends) |
| `Timeout` | 3 | `TimeoutException` (caller-local, never sent on the wire) | Response budget expired |
| `Disconnected` | 4 | `InvalidOperationException` (caller-local, never sent on the wire) | Session dropped |
| `Overloaded` | 5 | `RpcFaultException` | Peer's `MaxConcurrentIncoming` exceeded, the peer is draining for shutdown, or the peer is still registering its RPC handlers (retry — the constructor window) |
| `PermissionDenied` | 6 | `RpcFaultException` | Peer's `AuthorizeRequestAsync` denied the call |
| `ValidationFailed` | 7 | `RpcFaultException` | Peer's `_Validate` gate rejected the call |
| `Cancelled` | 8 | `RpcFaultException` | Peer-cancelled in-flight call (round 2 cancel propagation). A spent deadline answers `Timeout` (3) instead |

```csharp
try
{
    await hub.TransferGoldAsync(7, 7, -50);
}
catch (RpcFaultException fault) when (fault.ErrorCode == RpcErrorCode.ValidationFailed)
{
    Console.WriteLine($"rejected: {fault.Message}");   // CallId, ErrorCode, original message available
}
```

`RpcFaultException` lives in `DRPC.Shared` (namespace `DRPC.Shared`); `RpcErrorCode` in `DRPC.Shared.Message`. (`RpcValidationFailedException` is a server-internal signal you normally never see — dispatch converts it to the `ValidationFailed` wire response.)

**Wrong usage → what actually happens:**

| Mistake | Result |
| --- | --- |
| `[RemoteProcedure(0)]` intending method ID 0 | Silently means `Unreliable` mode. Use `methodId:` named arg. |
| `Task`/`Task<T>` return in a contract | Compile error `DRPCGEN003` |
| Overloaded method names in one contract | Compile error `DRPCGEN003` |
| `ref`/`out`, `Dictionary<,>`, `Span`, undeclared generic | Compile error `DRPCGEN003` |
| `null` for `byte[]`/array/`List<T>` argument | NRE |
| Duplicate methodId (explicit or hash collision) | Compile error `DRPCGEN005` |
| `OneWay = true` with non-void return | Compile error `DRPCGEN006` |
| `TimeoutMs = 0` or negative | Compile error `DRPCGEN010` |
| `TimeoutMs` on a `OneWay` method | Warning `DRPCGEN011` (no wait exists) |
| Hub class not `partial` | Compile error `DRPCGEN001` |
| Hub not inheriting `ClientHub<,>`/`ServerHub<,>` | Compile error `DRPCGEN002` |
| Hand-declared hub constructor that doesn't register the generated handlers | Compile error `DRPCGEN012` (if it slipped through: every inbound call answers retryable `Overloaded`) |
| `Validation = true` but no `_Validate` implemented | Compile error (fail-closed — partial declaration disappears) |
| Calling a method whose ID is missing on the peer (one end rebuilt without the other) | `RpcFaultException` (`UnknownMethod`) at runtime |
| One end encrypted, other plaintext | RUDP connect succeeds but **no RPC ever completes** — wire incompatibility, not a fallback |
| `EnableCrc32c` set on only one end | Wire incompatibility; packets discarded |
| Setting `MaxConcurrentIncoming` while calls are in flight | Cap not enforced (semaphore already created) — set only while idle/right after connect |
| A handler that calls back into the peer while its own slot is held (both directions nest) | The nested inbound call needs **one more slot on that peer**. With no headroom it is rejected immediately with retryable `Overloaded` (5) — no deadlock, no `TimeoutException`. Keep the cap above nesting depth + concurrent calls |
| Expecting one-way failures to come back | They don't — one-way has no response channel; send failures and handler exceptions vanish (server-side `Trace` only) |
| Relying on `Timeout`/`Disconnected` wire codes | Never sent — they exist as enum values only; observe `TimeoutException`/`InvalidOperationException` locally |

**Generator diagnostics (DRPCGEN\*):**

| ID | Severity | Meaning |
| --- | --- | --- |
| `DRPCGEN001` | error | Hub class is not `partial` |
| `DRPCGEN002` | error | Hub doesn't inherit `ClientHub<,>`/`ServerHub<,>` with contract type args |
| `DRPCGEN003` | error | Unsupported member: unsupported types, `ref`/`out`, undeclared generic, `Task` return, overloads (checked on the contract declaration itself, hub or not) |
| `DRPCGEN005` | error | Duplicate method ID within one contract (explicit or hash collision) |
| `DRPCGEN006` | error | `OneWay = true` but return type isn't `void` |
| `DRPCGEN007`–`009` | error | Invalid generic-procedure declaration / undeclared call-site type argument / malformed declaration |
| `DRPCGEN010` | error | `TimeoutMs` not positive and not -1 |
| `DRPCGEN011` | warning | `TimeoutMs` combined with `OneWay` (meaningless) |
| `DRPCGEN012` | error | A hand-declared hub constructor never reaches the generated handlers — call `RegisterRpcHandlers()` from it or chain with `: this(...)`. Exempt only: hubs with no incoming method. A derived hub is not exempt — `: base(<base hub ctor>)` publishes the base hub's delegates |
| `DRPCGEN013` | error | An explicit `[RemoteProcedure(...)]` `methodId` is below `-1` — it must be `-1` (auto) or a non-negative id |
| `DRPCGEN014` | error | A hub is nested inside another type — declare it as a top-level type (the generator extends hubs from a namespace-scope partial) |

## Advanced

### Transport & call tuning

**Transport selection (3.10, opt-in).** Leave `RpcEndpointOptions.Transport` unset for the unchanged RUDP path. Setting `Transport = RpcTransport.Tcp` runs the *same* hubs and stubs over `TcpConnector`/`TcpListener`; the generated `ConnectAsync(host, port, options)` / `ListenAsync(port, options, onConnected)` stubs dispatch on it, so nothing else in consumer code changes. TLS comes from `TcpTls = new TcpTlsOptions { … }` (the Communication type, reused verbatim; `null` = plaintext). See README §TCP Transport and ADR-0008 for the decision record.

| Aspect | RUDP (default) | TCP |
| --- | --- | --- |
| Delivery modes | Per-method `RpcDeliveryMode` is meaningful | Always reliable + ordered — the value is accepted but changes nothing |
| `SessionResume` | Supported | Not supported (`NotSupportedException`) |
| Streams per connection | Multiplexed | One |
| Keep-alive | Communication RUDP settings | `TcpTransportOptions.KeepAlive` defaults (enabled, 60 s idle, 15 s, 4 probes) |
| `EnableCrc32c` / `DisconnectTimeoutMs` | Opt-in / heartbeat window | Both `NotSupportedException` (TCP checksums; EOF/reset + keep-alive decide) |
| `ConnectionKey` | Supported (not auth) | Ignored — the one documented exception, so a shared config keeps working |
| Encryption | DTLS 1.2 via the TLS fields | TLS 1.2/1.3 via `TcpTls`; the DTLS fields throw instead of being dropped |

Pitfalls: RUDP-only settings set together with `Transport = Tcp` throw `NotSupportedException` from `ToTcpTransportOptions()` (which runs right before connect/listen — not at property assignment). `ToTransportOptions()` throws under TCP and `ToTcpTransportOptions()` throws under RUDP, so a half-configured endpoint fails loudly. Mixing transports fails closed: a TCP client against a RUDP listener exhausts its attempts and throws `InvalidOperationException` — there is no negotiation. `MaxConnections = 0` (unlimited) means `int.MaxValue` on RUDP but `null` on TCP.

**Timeout budgets.** `hub.RpcTimeout` is the hub-wide response wait (default 30 s; `TimeSpan.Zero`/negative or `Timeout.InfiniteTimeSpan` = unlimited; expiry = `TimeoutException`). Don't stretch the hub default to accommodate one slow call — that weakens protection for everything else. Give the slow call its own budget instead:

```csharp
[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 42, TimeoutMs = 400)]      // this call only: 400 ms
int FastProbe();

[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 43, TimeoutMs = 120_000)] // slow batch: 2 min
Snapshot BuildSnapshot();
```

Unset (`-1`) inherits the hub default. Note the expiry scanner ticks at 1 Hz — sub-second `RpcTimeout` values can fire up to ~1 s late. A per-call budget that travels on the wire is capped on the receiving side: a budget past `int.MaxValue` ms (~24.8 days) **saturates** at `int.MaxValue` instead of overflowing the receive timer (the wire deadline itself has no upper bound, so a 60-day budget is legal and no longer fails the call).

**Cancellation.** Every round-trip stub accepts a trailing `CancellationToken`. Cancelling ends the wait immediately and frees the call slot; late responses are ignored and the session stays reusable. A peer that negotiated `Cancellation` (round 2) also cancels the remote handler's token; peers without it still run the remote implementation to completion.

```csharp
using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
int result = await hub.AddAsync(2, 3, cts.Token);   // trailing token on any round-trip stub
```

**Concurrency & backlog limits (finite defaults — 0 restores the previous unlimited behavior):**

| Knob | Layer | Default | When exceeded |
| --- | --- | --- | --- |
| `hub.MaxConcurrentIncoming` | Inbound execution | 32 | Non-one-way calls get `Overloaded`; one-way dropped. Set only while idle. |
| `hub.MaxPendingCalls` | Outbound in-flight | 256 | New calls fail fast with `InvalidOperationException` (no queuing) |
| `RpcEndpointOptions.MaxConnections` / `RpcHost.ListenAsync(port, maxConnections, ...)` | Accepted connections | 1024 | Excess connects rejected immediately (exhaustion-attack defense) |

Assign `0` to any of the three to accept without a limit (the pre-hardening behavior); the cap check is skipped entirely. `MaxConnections = 0` reaches the transport as `int.MaxValue`: Communication 2.8.0 resolves the transport's `MaxConnections` as `?? DefaultMaxConnections`, so `null` is 1000, not unlimited. Raising a cap is just an explicit value — production servers usually leave the defaults and tune from metrics.

**Graceful shutdown (opt-in).** `Dispose()` stays immediate: it does not wait for handlers that are already running. To finish in-flight work first:

```csharp
bool drained = await handle.DrainAsync(TimeSpan.FromSeconds(10));   // stop accepting → drain held hubs
handle.Dispose();                                                   // release listener + peers
```

While draining, new requests and new streams are refused — round-trips get `Overloaded`, one-way calls are dropped — and peers stay connected. A download or upload that was already being served keeps running, and the drain waits for it to finish, so the following `Dispose()` cannot cut a transfer that the drain reported as complete. `false` means the budget ran out: handlers are **not** cancelled, they still finish and answer. `HubBase.DrainAsync` does the same for a single hub (e.g. a client shutting down its callback channel).

**Connection budget.** `RpcEndpointOptions.ConnectTimeoutMs` (default 0 = transport default ≈ 5 s) bounds silent-host connect failures; or use the `RpcClient.ConnectAsync<THub>(host, port, key, connectTimeoutMs, factory)` overload.
**Dead-peer detection.** `RpcEndpointOptions.DisconnectTimeoutMs` (default 0 = transport default 5000 ms) bounds how long a silent peer is kept before disconnect; raise for lossy/mobile links.
**Plaintext default guard.** Communication 2.8.0 refuses to start a listener with no TLS and the public default `ConnectionKey`. DRPC keeps the pre-2.8.0 behavior by default (`RpcEndpointOptions.AllowInsecurePlaintextDefaults = true`); set it to `false` for fail-closed, or change the key / enable DTLS.

**DTLS 1.2 encryption (opt-in, delegated to the transport).** Setting any TLS field on either endpoint turns on encryption; **both ends must enable it**. The DTLS handshake completes after the connection key is accepted; failure/timeout fails the connection. Handshake tuning knobs are intentionally not exposed.

```csharp
// Server: provide a certificate.
var serverOptions = new RpcEndpointOptions { ConnectionKey = "secret-key", ServerCertificate = certificate };

// Client: verify by pinning (recommended) —
var clientOptions = new RpcEndpointOptions { ConnectionKey = "secret-key" };
clientOptions.TlsCertificateValidation = der =>
    RudpTlsOptions.GetSha256Fingerprint(der) == expectedSha256Fingerprint;
using var hub = await GameClientHub.ConnectAsync("127.0.0.1", 9050, clientOptions);
```

- A client with neither `TlsTargetHost` nor `TlsCertificateValidation` **rejects** the server certificate by default (fail-closed).
- `TlsTargetHost` (SAN/CN match) additionally requires `TlsAllowNameOnlyCertificateMatch = true` (opt-in; when enabled, expired certificates are still rejected). Prefer pinning in production. Never install an accept-all validation callback.
- `RpcEndpointOptions.EnableCrc32c` is a separate integrity flag (checksum per packet; violations discarded). Keyless CRC — detects tampering, prevents nothing. Both ends must match.

**Slowloris / frame-bomb defense** (manual path — see Manual hub composition below):

```csharp
var queue = new MessageQueueOptions
{
    FrameTimeout = TimeSpan.FromSeconds(10),  // default 30 s: frame must complete after first byte
    MaxFrameLength = 1 << 20,                 // default 4 MB
};
using var client = await RpcClient.ConnectAsync(host, port, key,
    channel => new GameClientHub(h => HubSessionFactory.CreateRudpSession(channel, h, queue)));
```

### Round 2: negotiation, deadline budget, observability, failover, receiver filter

- **Contract negotiation (opt-in since 3.8).** `RpcEndpointOptions.EnableFeatureNegotiation = true` makes generated hubs send a hello (`RpcPeerHelloMessage`, id 3; the answer is id 4) after they publish the contract descriptor at the end of `RegisterRpcHandlers()`. The default `false` never sends a hello (an ack leaves only when the peer sent one), which is what keeps a mixed deployment next to a 3.7.0 peer working — enable it only when every peer runs 3.8 or later, because an older peer cannot parse id 3 and drops the session. Receiving is unconditional: an endpoint acks a hello and activates features even with the option off, so a 3.8 fleet can roll out one side at a time. Features activate on the **intersection** of `FeatureFlags`: `Cancellation` (0x1), `DeadlineBudget` (0x2) — read the result from `HubBase.PeerFeatures` (per connection); `RpcEndpointOptions.PeerFeatures` is `[Obsolete]`, kept for source compatibility only, and stays `None`, because one options instance is shared by all accepted peers. A version or hash mismatch is non-fatal (`rpc.peer.contract_mismatch` counter + one trace warning) unless `RpcEndpointOptions.RejectContractMismatch = true`. Hand-composed hubs that skip `PublishContract` never initiate a hello.
- **Cancel propagation.** `[RemoteProcedure(..., CallContext = true)]` appends `RpcCallContext rpcCallContext` (`CallId`, `CancellationToken`, `Deadline`) to the `_Implementation` declaration. It is not a payload parameter, so `MethodId`, the contract hash and `_Validate` stay untouched, and existing methods keep their signatures. Cancelling the caller token ends the local wait and sends exactly one `ProcedureCallCancelMessage` when the feature is negotiated; the peer cancels the handler token and answers exactly once — `Cancelled` (8), or `Timeout` (3) when the budget was already spent (the handler never runs). Only an explicit per-call budget (`TimeoutMs` or the `timeout` argument) travels on the wire as `DeadlineUnixMs` in the V2 request (id 5); `hub.RpcTimeout` stays local. The receiving side saturates a budget above `int.MaxValue` ms (~24.8 days) at `int.MaxValue` — it never turns into a timer overflow or an early expiry.
- **Observability.** `DRPC.Shared.Observability.RpcMetrics` owns one `Meter("DRPC")` and one `ActivitySource("DRPC")`: `rpc.calls.started`, `rpc.calls.completed` (`status`), `rpc.calls.failed` (`code`), `rpc.requests.dropped` (`reason`), `rpc.call.duration` (`hub`,`method`), `rpc.calls.active`, `rpc.connections.active` (`endpoint`), `rpc.peer.contract_mismatch`. Never tag parameter values or call ids — cardinality. One Activity per inbound call (`ActivityKind.Server`, display name `{Hub}.{Method}`). With no listener attached the sites only run `Enabled`/`HasListeners()` checks.
- **Multi-endpoint failover.** `RpcEndpointOptions.Endpoints` (ordered `RpcEndpoint(host, port)` values) plus `RpcEndpointOptions.ReconnectPolicy` (`Communication.Shared.Reconnect.ReconnectPolicy`: `InitialDelay`, `MaxDelay`, `Multiplier`, `JitterFactor`, `MaxAttempts`, `NextDelay(attempt)`). `MaxAttempts` counts **consecutive connect failures** (each failed candidate try, not each full pass), and the retry loop is serialized per destination. `RpcClient.CurrentEndpoint` reports the candidate that accepted. With no policy you get the previous single attempt and `InvalidOperationException`.
- **Receiver filter.** `RpcEndpointOptions.ReceiverFilter = (connectionId, hubName, methodName) => bool` gates **one-way** sends before serialization; `HubBase.ConnectionId` identifies the connection (server: the peer; client: itself). `false` skips the send and increments `rpc.requests.dropped{reason=receiver_filter}`; a throwing predicate skips only that send (`receiver_filter_error`). Round trips are never filtered — dropping one would strand the caller. Generated one-way stubs call `ShouldSendToPeer("<method>")` first; the interest decision itself (grid, cull distance) belongs to the layer above (UniNet).

### 3.9: peer identity (F06) and session resume (F08)

Both are opt-in; with neither option set the wire and behavior are the 3.8.3 ones (ADR-0007).

- **Peer identity.** Set `RpcEndpointOptions.PeerIdentity = new RpcPeerIdentityOptions { PeerId, PeerRole }` (client) and, to verify, `AllowedPeerIds` / `AllowedPeerRoles` (ordinal, case-sensitive) or `RequirePeerIdentity` (server). Requires `EnableFeatureNegotiation = true` — otherwise `AttachEndpointOptions` throws, because no identity would ever be sent. The exchange rides on a new bit (`RpcPeerFeatures.PeerIdentity`, 0x4) and two new messages (`RpcPeerIdentityMessage` id 7, `RpcPeerIdentityAckMessage` id 8); they are only sent to a peer that advertised the bit, so a 3.7/3.8 peer never receives a frame it cannot parse and the hello layout stays untouched. A refusal sends `RpcPeerIdentityAckMessage(false, reason)` and **flushes it before** closing, so the refused side can read the reason. Read `HubBase.IsPeerIdentityVerified` / `PeerId` / `PeerRole`; the reason is `PeerIdentityRejectionReason` (refusing side) or the ack's `Reason` (refused side). Requests arriving before verification are refused with `PermissionDenied` (6), and an identity frame without the negotiated bit, or a second identity in one session, is refused as an injection attempt. This is an **application identity**, not transport authentication — pair it with DTLS for cryptographic proof; certificate rotation and mTLS stay with DS_Communication.
- **Session resume.** `RpcEndpointOptions.SessionResume = new RpcSessionResumeOptions { ... }` (default `null` = off; a drop then fails pending calls and raises `Disconnected` exactly as before). With it on, a drop raises `HubBase.SessionLost` instead of ending the hub: `RpcSessionResumeDriver` re-dials through DS_Communication's `ReconnectingConnector` (honouring `ReconnectPolicy`) and re-attaches the new session to the **same hub instance** (`ReattachSession`), so the reference from `ConnectAsync` stays valid. `Mode` decides the policy — the default `FailNonIdempotent` settles every waiting call with `RpcFaultException(callId, RpcErrorCode.SessionLost, reason)`; `ResendIdempotent` replays only calls your `IsIdempotent(hubTypeName, methodId)` predicate approves (same call id, same V1/V2 layout) and fails the rest the same way. A call's budget belongs to the call: disconnected time still counts down and an expired call fails with `TimeoutException` instead of being replayed. `AbandonSessionResume(reason)` ends the attempt (pending calls → `SessionLost`, `Disconnected` once), and an explicit `Disconnect()` always wins. Contract and identity are per connection, so a resumed session renegotiates both from scratch. The replay waits for that handshake (contract, features, identity) before it goes out — an earlier replay is refused with `PermissionDenied` by a `RequirePeerIdentity` listener — and it keeps the wire deadline the first attempt carried, so the remaining budget is not lost when the features are renegotiated. Custom hub assembly with its own queue options must supply `RpcSessionResumeOptions.SessionFactory`, or the resumed session comes from a factory still tied to the closed channel.

### 3.11: streaming — server→client download (F07a) and client→server upload (F07b)

- **Declaring one.** A handler that returns `IAsyncEnumerable<T>` is served as a download stream (`IAsyncEnumerable<T> {Name}Async({params}, CancellationToken = default)`); a handler that **takes** `IAsyncEnumerable<T>` is served as an upload stream (`Task {Name}Async({IAsyncEnumerable<T> 포함 params}, CancellationToken = default)`, or `Task<T>` when the method returns a value). The hub registers a stream handler (`PublishStreamHandlers`) or an upload handler (`PublishUploadHandlers`) instead of a call action. No new attribute, no new message type. The element must be a closed type — a generic stream method is `DRPCGEN015`, and an upload method is additionally rejected by `DRPCGEN016` when it declares two `IAsyncEnumerable<T>` parameters, `OneWay`, `Validation`, or a download return plus an upload parameter.
- **Opt-in on both ends, TCP only.** `RpcEndpointOptions.Streams` (`Communication.Shared.Streaming.StreamOptions`) must be set on the client and the listener, with `EnableFeatureNegotiation = true` and `StreamOptions.AllowedRoutes` containing the routes you use — `RpcDownloadStream.Route` (`"drpc/stream/1"`) and/or `RpcUploadStream.Route` (`"drpc/upload/1"`); `null` accepts every route. Without `Streams` nothing changes on the wire (the feature bits `RpcPeerFeatures.DownloadStreams`, 0x8, and `UploadStreams`, 0x10, are simply not advertised). RUDP throws `NotSupportedException` — there is no stream channel; `Streams` without negotiation throws `InvalidOperationException` at connect/listen time. Generated `ConnectAsync`/`ListenAsync` option overloads pass `options.Streams` through `HubSessionFactory.CreateQueueOptions`, so you do not touch `MessageQueueOptions` yourself.
- **One stream per call.** The client opens one DS_Communication stream on the existing session, writes one request frame (method id, call id, the same parameter bytes a normal call carries), half-closes it, then reads element frames. The server runs the same gates in the same order as a normal call (draining → inbound table → peer identity → `AuthorizeRequestAsync` → method lookup) and writes one frame per element. Flow control, credit return on cancellation and resets are entirely DS_Communication's.
- **A stream call right after connect waits for the hello.** `HubBase.PeerFeatures` is empty until this connection's hello (and, for the caller, the ack) is processed, and `ConnectAsync` does not wait for that — so the stream gate waits instead of reading an empty bit as "unsupported". The opening end refuses locally with `NotSupportedException` when the peer never advertised the bit (no stream frame is written: a peer without a stream channel treats the first one as a protocol error and drops the session); the serving end resets the stream unanswered (`Aborted`) when the verdict is "absent". The wait is bounded by `HubBase.RpcTimeout` (default 30 s, 10 s when that is unlimited) and wakes when the connection ends, so an unnegotiated peer costs one bounded wait. Do not pre-check `PeerFeatures` yourself before the first stream call — it is a race, not a check.
- **Consuming it.** `await foreach` and break out when you are done — leaving the loop (or cancelling the token) aborts the stream, and the server handler's `cancellationToken` fires at its next write to the stream. A handler parked on an unrelated `await` keeps running until then; that is a documented limit, not a cleanup guarantee. Errors arrive as `RpcFaultException` (`Unhandled`, or `ValidationFailed`), including before the first element, so an empty sequence never masks a failure.
- **Uploading.** The caller's elements travel on the same stream as the request: the stub writes one frame per element, half-closes, then reads the method's ordinary response — so `await ImportAsync(chunks)` completes with the handler's return value after the handler has consumed the stream. Enumerate the argument **once** (elements are wire-ordered, not replayable). A cancelled caller gets `OperationCanceledException` and the server enumeration ends; a handler that returns early without consuming everything resets the stream, so the caller's next write throws `RpcFaultException(SessionLost, "…was reset…")` instead of believing it uploaded everything. Handler exceptions arrive as the same `RpcFaultException(Unhandled)` a normal call produces — the server writes the fault and keeps draining, so a caller that is still writing finishes and then reads the error rather than blocking.
- **Do not build your own flow control.** Set `StreamOptions.InitialWindowBytes` for backpressure; DRPC buffers one element at most, in both directions. `MaxConcurrentIncoming` does not count streams — `StreamOptions.MaxConcurrentStreams` does, and `MaxStreamBytes`/`MaxTotalBytes`/`MaxChunkBytes` are Communication's settings too. A stream is never resumed after a reconnect.

### Round 3: convergence fixes

- **A session drop now cancels the handler token.** `RpcCallContext.CancellationToken` fires on any of three events: the peer's `ProcedureCallCancelMessage` (id 6), a spent deadline budget, or the session dropping (`Disconnect()`, peer death, `RpcListenHandle.Dispose()`). Observe the token when a handler holds resources (files, DB transactions, long loops) — DRPC never aborts your method, it only cancels the token, and a handler that ignores it still runs to completion. Nothing can be sent after a drop, so no error frame results. A pair without negotiation (V1) has no cancel message at all: the caller's cancellation never reaches the handler and it always runs to completion. A **one-way** request (call id `0`) is not tracked at all — nothing can answer it and no peer cancel can name it — so its handler gets `CancellationToken.None`; observe `hub.IsDisconnected` or the `Disconnected` event there instead.
- **Cancellation registered before authorization.** The inbound call state is recorded before `AuthorizeRequestAsync` runs, so a cancel that arrives while your authorization hook is still deciding is delivered to the handler rather than dropped. Unauthorized calls are still rejected (`PermissionDenied`) and counted as before.
- **Inbound call ids are bounded by the 32-bit response field.** A V2 request (`ProcedureCallRequestMessageV2`, `CallId` is a `long`) must carry an id in `1..uint.MaxValue`; `0` is the one-way marker. An id outside that range, or a duplicate id that is already in flight, never reaches your implementation: out-of-range disconnects the peer (a truncated response id would otherwise complete somebody else's pending call), a duplicate answers `ValidationFailed` (7) and leaves the live call's state, token and pending entry intact. DRPC's own sender never produces either case; this matters for a hand-written sender or a MessageProtocol-level peer.
- **Observability stays self-consistent.** The metric instruments are snapshotted when the call starts and `Report` is gated on that snapshot, so a completion, duration, failed count or active-gauge change is recorded only if the same instrument also had a collector when the call began. A trace-only listener therefore records no metric at all, and a metric collector attached mid-call sees no half-call (no completion without a start, no uptime-sized duration, no negative `rpc.calls.active`). Keep a collector attached for a whole call to see a matched start/end pair; disposing it mid-call loses the pair, which no instrument-level gate can repair.

### Manual hub composition

The generated `ConnectAsync`/`ListenAsync` wiring covers the common path. Drop to `RpcClient`/`RpcHost` when you need something it doesn't express — a scalar connect budget or accept cap without building an `RpcEndpointOptions`, a custom session queue policy (`MessageQueueOptions`), or constructing hubs through your own DI/factory.

**Contract:** hub bases declare `protected THub(Func<HubBase, ISession> sessionFactory)`, and the generator emits a `public` forwarding constructor on your hub — that public constructor is what lets `RpcClient`/`RpcHost` (and your examples) build the hub from outside. If you hand-declare the constructor instead, it must accept the session factory, be publicly accessible, **and reach the generated `RegisterRpcHandlers()`** (call it directly, call it as `this.RegisterRpcHandlers()`, or call a helper method on that same hub — or chain to a constructor that does with `: this(...)`) — the generated constructor is skipped in that case, so a constructor that never registers leaves the inbound method table unpublished and every inbound call answers retryable `Overloaded`; the generator turns that into a build error (`DRPCGEN012`). The only exemption is a hub whose incoming contract declares no method. A derived hub is not exempt: the generator emits `{Method}_Requested` per hub and registering publishes the *instance* method table, so `: base(<base hub ctor>)` (or a helper declared on the base hub) would bind the base hub's delegates and the derived hub's own `{Method}_Implementation` would never run — a derived hub must call its own `RegisterRpcHandlers()`. `HubSessionFactory.CreateRudpSession(channel, hub)` (optionally with `MessageQueueOptions`) is the standard session implementation, and both helpers take a `Func<IMessageChannel, THub>` hubFactory that receives the connected channel:

```csharp
// Client: manual connect with an 800 ms budget (fast-fail on silent hosts).
using var client = await RpcClient.ConnectAsync("game.example.com", 9050, "secret-key", 800,
    channel => new GameClientHub(h => HubSessionFactory.CreateRudpSession(channel, h)));
```

```csharp
// Server: manual listen with a 100-connection accept cap + per-peer callback.
await using var handle = await RpcHost.ListenAsync<GameServerHub>(9050, 100, "secret-key",
    channel => new GameServerHub(h => HubSessionFactory.CreateRudpSession(channel, h)),
    async hub => { /* per-peer setup; reverse calls via the client-contract stubs */ });
```

- `RpcHost.ListenAsync<THub>(port, connectionKey, hubFactory, onConnected, ct)` is the no-cap overload (the listen-side cap is still the finite `RpcEndpointOptions.DefaultMaxConnections` = 1024); `onConnected` may be `null`.
- Options-batch variants bundle everything: `RpcClient.ConnectWithOptionsAsync<THub>(host, port, RpcEndpointOptions, hubFactory, ct)` and `RpcHost.ListenWithOptionsAsync<THub>(port, RpcEndpointOptions, hubFactory, onConnected, ct)` — key, connect timeout, `MaxConnections`, CRC32c, `AllowInsecurePlaintextDefaults`, and DTLS in one object. `MaxConnections = 0` there restores unlimited accepts (sent to the transport as `int.MaxValue`, not `null` — 2.8.0 reads `null` as its 1000 default). These are the RUDP entry points; a TCP options bundle throws. The generated stubs pick `ConnectTcpAsync`/`ListenTcpAsync` for you when `Transport = RpcTransport.Tcp`.

### Error hygiene & recovery

- **Stop leaking internals:** `hub.SendErrorDetails = false` sends a fixed generic message for `Unhandled` faults instead of exception text (recommended for internet-exposed endpoints). Server-side `Trace` logs always keep full detail regardless.
- **Per-method authorization:** override `AuthorizeRequestAsync(int methodId)` on the server hub. Runs *before* the method-table lookup (doesn't reveal whether a method exists). Denials: `PermissionDenied` for round-trip calls; one-way calls are silently dropped.
- **Observability:** all engine diagnostics (unhandled exceptions, dispatch firewall records) go to `System.Diagnostics.Trace` — attach a `TraceListener` on headless production hosts or the logs vanish.
- **Disconnect handling:** `hub.Disconnected` fires once per hub lifetime (pending calls are already failed by then). Read `hub.LastDisconnectReason` inside the handler — `DisconnectReason.FlowControl` means the receiver's unprocessed-data cap tripped: the accurate "server too slow" signal. `hub.IsDisconnected` lets late subscribers check whether the event already fired (a hub disconnected before you subscribe never raises it again).
- **Saturation signal:** `RpcListenHandle.ActiveConnectionCount` approximates live peers for capacity metrics.
- **Graceful shutdown:** `await handle.DrainAsync(timeout)` (opt-in) stops accepting, refuses new requests and waits for the handlers already running; then `Dispose()`. Returning `false` means the budget elapsed — the handlers keep running, nothing is cancelled. `Dispose()` alone still stops immediately.
- **Versioning discipline:** there is no cross-version wire compatibility. Deploy both ends together; a peer running old code surfaces as runtime `UnknownMethod` faults, not compile errors. Reordering `[GenericProcedure]` lists also changes the wire format silently.

### Generator & contract deep cuts

- **Method-ID stability:** hash-based auto IDs survive reordering and renaming-free refactors, but **renaming a method or changing its parameter list changes the wire ID**. For contracts peers share across deployments, pin explicit `methodId` values.
- **What the generator emits per hub:** static `ConnectAsync`/`ListenAsync` overload families, `protected void RegisterRpcHandlers()` (the inbound method table, published in one step; the generated constructor calls it — a hand-declared constructor must too, else `DRPCGEN012`), `Task`-returning `{Method}Async` stubs (async only — no sync stubs), generic stubs with type-parameter inference, and `private partial {Method}_Implementation` (+ `{Name}_Validate` when `Validation = true`) declarations for you to fill. Generic implementations keep the open type parameters (`_Implementation<T...>`); dispatch calls closed combinations.
- **Validation gate details:** `_Validate` receives the same parameters as the method and must return `Task<bool>`. Only `true` invokes `_Implementation`; `false` produces a `ValidationFailed` (7) response without executing it. One-way calls skip silently (no response channel). Missing `_Validate` under `Validation = true` is a compile error — the gate can never silently pass.
- **Skeleton safety net:** when validation of a member fails, the generator still emits the `_Implementation`/`_Validate` declarations so you get one precise error instead of a wall of CS0759 follow-ups.
- **Strict payload rule:** parameter/return types must be primitives, supported collections, or carry `[Message]`/`[GenericMessage]` — a type implementing the serializer interface without the attribute is rejected too.
- **DRPC protocol messages** (`ProcedureCallRequest/Response/Error`) reserve `MessageCategory.Category1` — don't reuse it for app DTOs.

## Known Limitations

- **TemplateSource (F10) is NOT implemented** — there is no scaffold template (`dotnet new`-style project templates do not exist yet).
- Expiry scanning is 1 Hz: sub-second timeout budgets can fire up to ~1 s late.
- One-way call failures are silent by design (no response channel).
- Round-2 features (cancel propagation, deadline budget) are active only between peers that both negotiate them; a legacy peer silently keeps the V1 path.
- A collection length prefix is validated before any allocation, in three ordered steps: (1) a negative count is always rejected; (2) collections of **reference** element types (`[Message]` objects, `string`, nested arrays/`List<T>`) also get an absolute count cap of 2^20 (`1048576`), because their per-element heap cost (an 8-byte reference plus an object header) is decoupled from payload bytes; (3) every collection must satisfy `count × minimum wire bytes ≤ remaining payload` (`bool`/`byte`/`sbyte` = 1, `char`/`short`/`ushort` = 2, `int`/`uint`/`float` = 4, `long`/`ulong`/`double` = 8, `decimal` = 16, `string` = 4, `Nullable<T>` = 1, arrays and `List<T>` = 4, `[Message]` = 1 because the MessageProtocol generated serializer always writes its header byte first). Value-element collections have **no** count cap, so a legal maximum frame carrying more than 2^20 of them (e.g. 1M+ `bool`s) is accepted. `byte[]` is not covered by this guard — its length is bounded by the existing `EnsureRemaining` frame check. Violations throw `InvalidDataException`, which surfaces as `Unhandled` (1) on the caller; one-way calls are dropped (no response channel).
- **TCP (3.10) has no session resume, no stream multiplexing, and no meaningful delivery modes** — the transport is always reliable-ordered and one stream per connection; RUDP-only settings (`EnableCrc32c`, `DisconnectTimeoutMs`, `SessionResume`, the DTLS fields, `AllowInsecurePlaintextDefaults = false`) throw instead of being ignored, and `ConnectionKey` is silently ignored by design. Transport-level tuning (keep-alive, no-delay, max connections) stays with DS_Communication's `TcpTransportOptions`.
- **Streams (3.11) are TCP-only, one stream per method, and gated on negotiation** — `Streams` on a RUDP endpoint throws `NotSupportedException`, and neither end can use a stream without `EnableFeatureNegotiation = true` plus `AllowedRoutes` containing the route (`drpc/stream/1` download, `drpc/upload/1` upload; `null` accepts all). A method cannot both receive and return a stream, cannot take two `IAsyncEnumerable<T>` parameters, and cannot be `OneWay` or `Validation` when it takes one (`DRPCGEN016`). The handler's cancellation token only fires once the runtime observes the reset at its next write, so treat a cancelled stream as "stop producing", not as "everything already stopped". A stream is not resumed after a reconnect — the transport has no resume hook for it.
- Wire payload format is one-way encoded — no cross-version compatibility promise.
- Generic type constraints (`where T :`) unsupported; overload sets unsupported.
- `MaxPendingCalls` enforcement is approximate (admission race can transiently exceed the cap by one).
- The inbound `MaxConcurrentIncoming` slot is held for the whole handler, including every `await` inside it, so a nested call back into the peer needs one more slot on that peer. With no headroom the nested request is answered immediately with retryable `Overloaded` (5) — not a deadlock and not an `RpcTimeout`. Size the cap above nesting depth + concurrent calls; a short per-call `TimeoutMs` on nested calls is a handler budget, not a deadlock guard.
