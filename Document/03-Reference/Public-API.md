---
project: DS_RPC
type: reference
status: stable
tags: [reference, api, packages, nuget]
updated: 2026-12-01
---

# Public-API — 재구축 3.11.4

사용자가 실제로 만지는 표면만 싣는다. 생성 산출물(`{Hub}.g.cs`)의 멤버는 §생성기가 만드는 것 참고.

## NuGet 의존 (고정 버전)

`Directory.Build.props` 의 두 프로퍼티가 단일 사실원이다.

| 프로퍼티 | 값 | 패키지 |
| --------- | ----- | -------- |
| `MessageProtocolPackageVersion` | `3.6.0` | `MessageProtocol`(런타임, GenericMessage 포함 — `MessageProtocol.CodeGenerator` 는 nuspec 의존성 전파로 동반 설치, analyzers/dotnet/cs 동봉은 3.1.0 부터 폐지) |
| `CommunicationPackageVersion` | `3.2.2` | `Communication.Shared`, `Communication.Network.RUDP.{Shared,Client,Server}`, `Communication.Network.TCP.{Shared,Client,Server}` (라운드 3a 에서 2.9.0 → 3.2.2 — TCP 전송(`TcpConnector`/`TcpListener`/`TcpSession`)·`TlsHandshake`·keep-alive 표면 채택) |

저장소 자체는 어떤 형제 프로젝트 경로도 참조하지 않는다(`Source/Sandbox/Test`의 csproj에서 `ProjectReference` 가
`../../DS_…` 로 가는 경우 없음 — 계약 확인 항목). DRPC 패키지 자체 버전은 릴리스 태그(`v*`)가 권위 — 현재 **3.11.4**(핀 추종 — Communication 3.4.4; 직전 **3.11.3**(Communication 3.4.3 핀 추종), **3.11.2**(L 라운드 6 — `DrainAsync` 가 진행 중 스트림 서빙까지 대기, patch; 직전 **3.11.0**(Round L 3b — F07a 서버→클라이언트 다운로드 스트림 + F07b 클라이언트→서버 업로드 스트림, MP 3.6.0·Communication 3.2.2 핀, add-only; 직전 **3.10.0**(F09 TCP 전송 선택, add-only); 3.9.0 은 Round 1 감사 — F06 피어 신원·F08 세션 재개, add-only; 3.8.0 은 협상·취소·관측성·다중 엔드포인트, 3.7.0 은 Round 1 감사 — MP 3.2.2·Communication 2.8.0 핀, 3.6.0 은 MP 3.2.1·Communication 2.7.1 채택).

### MessageCategory 니블 배분표 (MessageProtocol 3.0.0 마이그레이션, 2026-09-11)

3.0.0 부터 종류·ID·카테고리는 `[Message(MessageKind, id, MessageCategory)]` 단일 속성으로 선언한다(구문법
`StandaloneMessage`/`GroupRootMessage`/`GroupElementMessage`/`NonIdMessage`/`MessageCategory` 제거).

| 계열 | Category | 대상(종류·ID) | 비고 |
| ---- | -------- | ------------- | ---- |
| DRPC 프로토콜 | `Category1` | `ProcedureCallRequestMessage`(Standalone·0)·`ProcedureCallResponseMessage`(Standalone·1)·`ProcedureCallErrorMessage`(Standalone·2) | 기존 명시 ID 불변. `DRPC.Shared.Message` 네임스페이스가 `Message` 를 가려 완전 한정(`MessageProtocol.Message`) 필요 |
| Sandbox 게임 | `Category2` | `ChatLine`(Parent·11)·`GiftBox<T>`(Standalone·60)·`Token`(Standalone·61) | 기존 명시 ID 불변 |
| NonId 메시지 | 기본(Category0) | `Player`·`PlayerJoined`·`ScoreLine`·`ScoreBoard` + 테스트 인라인 | 3.0.0 제약: NonId 는 id·category 인자 사용 불가(MSGPROT018) |

특이 사항: `ShoutChatLine` 은 구문법 `[GroupElementMessage(0)]`(수동 위치 0) 이었으나 3.0.0 은 수동 id 0 을
표현할 수 없다(id 0 = 생략 → FullName 해시) — `[Message(MessageKind.Child)]` 해시 id 로 이전. 요소 id 와이어 **값**이
0 → 해시로 바뀌었으나 형식은 불변이고 Sandbox 양측 동시 재빌드로 무영향.

## DRPC.Attribute

```csharp
namespace DRPC;

[AttributeUsage(AttributeTargets.Method)]
public sealed class RemoteProcedure : Attribute
{
    public RemoteProcedure(RpcDeliveryMode mode = RpcDeliveryMode.ReliableOrdered, int methodId = -1);
    public RpcDeliveryMode Mode { get; }
    public int MethodId { get; }
    public bool OneWay { get; set; }      // named arg: OneWay = true
    public int TimeoutMs { get; set; } = -1;  // named arg: TimeoutMs = 400 — 호출별 응답 대기 상한(v2.10.0, 문서 누락 보강)
    public bool Validation { get; set; }  // named arg: Validation = true — _Implementation 전 _Validate 게이트(F14)
}

public enum RpcDeliveryMode
{
    Unreliable, ReliableUnordered, Sequenced, ReliableOrdered, ReliableSequenced,
}

/// 제네릭 프로시저(F12) — 타입 파라미터 슬롯별 허용 타입 사전 선언. AllowMultiple.
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class GenericProcedureAttribute : Attribute
{
    public GenericProcedureAttribute(params Type[] types);             // 슬롯 0
    public GenericProcedureAttribute(int slot, params Type[] types);   // 지정 슬롯
    public int Slot { get; }
    public Type[] Types { get; }
}
```

`[RemoteProcedure]` 인자 없이 붙이면 ReliableOrdered·MethodId 는 **이름 해시**(인터페이스 FQN+메서드명+매개변수 시그니처의 FNV-1a 32비트)로 자동 할당된다 —
선언 순서와 무관하게 이름이 같으면 항상 같은 값. 해시 충돌(한 계약 안 중복 MethodId)은 DRPCGEN005 컴파일 에러로 차단 → 충돌 메서드만 명시 methodId 지정.
**주의**: 첫 positional 인자는 `mode` 다. `[RemoteProcedure(0)]` 은 methodId 0 이 아니라 `Unreliable` —
methodId 만 지정할 때는 `[RemoteProcedure(methodId: 3)]` 을 쓴다(ADR-0002 결정 2).
명시 methodId 는 `-1`(자동) 또는 `0` 이상이어야 하며, `-1` 미만은 DRPCGEN013 컴파일 에러다(조용한 해시 폴백 없음).

제네릭 프로시저: `[RemoteProcedure(methodId: 7)] [GenericProcedure(typeof(int), typeof(string))] T GetDefault<T>();` —
타입 파라미터가 [GenericMessage] 파라미터(`void Unwrap<T>(GiftBox<T> box)`)로만 쓰이면 [GenericProcedure] 없이
그 메시지의 구성 선언에서 T 집합을 상속한다. 미선언 타입 인자 호출은 컴파일(DRPCGEN008)·런타임(스텁 throw) 양쪽에서 에러.
선언 결함은 DRPCGEN007(미선언 슬롯)·009(무효 선언·비-ID-헤더 [GenericMessage] 타입·제약·64구성 상한).

## 계약 인터페이스 (DRPC.Shared)

```csharp
namespace DRPC.Shared.Interface;

public interface IServerProcedureDeclarations { }   // 서버가 구현, 클라이언트가 호출
public interface IClientProcedureDeclarations { }   // 클라이언트가 구현, 서버가 호출
```

메서드는 **plain 반환 타입**으로 선언한다(`int Add(int a, int b);`) — 생성된 스텁이 이미 async.

## 허브 베이스

```csharp
namespace DRPC.Client.Network;
public abstract class ClientHub<TSPD, TCPD> : HubBase<TSPD, TCPD>
    where TSPD : IServerProcedureDeclarations where TCPD : IClientProcedureDeclarations
{
    protected ClientHub(Func<HubBase, ISession> sessionFactory);
}

namespace DRPC.Server.Network;
public abstract class ServerHub<TSPD, TCPD> : HubBase<TSPD, TCPD> { /* 위와 동일 형태 */ }
```

`HubBase`(공용 런타임, 사용자 코드는 보통 상속만 한다):

| 멤버 | 의미 |
| ------ | ------ |
| `TimeSpan RpcTimeout { get; set; }` | 기본 30초. `Timeout.InfiniteTimeSpan`·0 이하는 무제한. 만료는 `TimeoutException`(만료 보고 문구는 그 호출에 실제 적용된 예산을 말한다). ticks 를 volatile 저장해 32비트 플랫폼(IL2CPP) 티어 방지. 만료 스캔 타이머(1Hz)는 시간 제한 대기가 하나도 없으면 주차한다(무제한 대기만 남아도 — 다음 시간 제한 호출 시 재생성) |
| `int MaxConcurrentIncoming { get; set; }` | 기본 **32**. 0 = 무제한(이전 기본 동작 복원). 초과 시 non-one-way 는 `Overloaded` 오류, one-way 은 drop. **연결 직후·유휴 시에만 설정** — 재설정과 겹친 in-flight 요청은 그 1건만 상한을 건너뛰고 정상 처리된다(과거에는 응답 없이 매달렸다) |
| `DisconnectReason? LastDisconnectReason { get; }` | 관측된 마지막 끊김 사유(끊김 전 null) — `Disconnected` 핸들러 안에서 읽는다. `FlowControl` = 수신 미처리 상한 단결(백프레셔 신호, 형제 제안 P4) |
| `bool IsDisconnected { get; }` | `Disconnected` 이벤트가 이미 발화했는지. 이벤트는 허브 수명당 1회라 **구독 이전에 끊긴 허브는 이벤트를 받을 수 없다** — 리스너(`RpcHost`)의 즉시 회수·늦은 구독자의 사전 검사용 관측 신호 |
| `bool SendErrorDetails { get; set; } = true` | `Unhandled` 오류의 원격 응답에 예외 상세 실을지(기본 true·기존 동작). false면 고정 문구 전송 — 인터넷 노출 엔드포인트 권장. 서버측 Trace 기록은 항상 유지 |
| `protected virtual Task<bool> AuthorizeRequestAsync(int methodId)` | 호출 권한 검증 훯(기본 전부 허용). 서버 허브 override 로 메서드별 권한 검사 — 거부 시 non-one-way 는 `PermissionDenied` 오류, one-way 는 drop. 등록표 조회 전에 판정(메서드 존재 노출 없음) |
| `protected Task ProcessRequestAsync(ProcedureCallRequestMessage message)` | 수신 요청 디스패치(예외 방화벽 포함). 테스트 이중 관측용 시임 — 사용자 코드 직접 호출 비대상(생성 스텁도 호출하지 않는다) |
| `protected void SetMethodTable(Dictionary<int, Func<byte[], Task<byte[]>>> methodCallActions, Dictionary<int, RpcDeliveryMode> methodDeliveryModes)` | 생성된 수신 등록표(`MethodCallActions`/`MethodDeliveryModes`)를 **한 단계로 게시** — 완성된 표로 교체(병합 아님)하므로 수신 스레드가 부분 구축 상태를 관측하지 않는다. 생성 `RegisterRpcHandlers()` 가 호출. null 인자는 `ArgumentNullException` |
| `long ConnectionId { get; }` | 이 허브가 나타내는 연결 id — 허브 하나가 세션 하나를 소유하므로 서버에서는 피어 연결, 클라이언트에서는 자기 연결이다. 프로세스 로컬 단조 증가, 수명 동안 불변, 0 미사용. 수신자 필터의 첫 인자(R2-F11) |
| `void AttachEndpointOptions(RpcEndpointOptions endpointOptions)` | 옵션을 허브에 붙이는 런타임 배선 — 생성된 `ConnectAsync`/`ListenAsync` 가 허브 생성 직후 호출한다. 수동 조립에서만 직접 호출 필요. 수신자 필터를 등록하고 `EnableFeatureNegotiation` 이 켜져 있고 계약이 이미 게시됐으면 보류된 hello 를 송신한다(null 이면 `ArgumentNullException`). **`PeerFeatures` 는 더 이상 여기서 쓰지 않는다** — 협상 결과는 허브 상태(`HubBase.PeerFeatures`)뿐이다 |
| `protected void PublishContract(string contractDescriptor)` | 이 허브의 계약 선언과 피어 hello(id 3) 송신 — 단 `EnableFeatureNegotiation` 이 켜졌을 때만. 생성 `RegisterRpcHandlers()` 가 호출. 호출하지 않는 허브는 구버전 피어와 동일하게 동작(hello 없음 = 스스로는 협상하지 않음) |
| `protected void PublishMethodTable(Dictionary<int, Func<byte[], Task<byte[]>>> actions, Dictionary<int, RpcDeliveryMode> modes, Dictionary<int, string>? methodNames, bool usesCallContext)` | `SetMethodTable` 의 확장 게시 — 메서드 이름표(메트릭 `method` 태그)와 `RpcCallContext` 사용 여부를 함께 게시한다. 생성 코드 전용 |
| `protected bool ShouldSendToPeer(string methodName)` | 생성된 one-way 스텁이 호출하는 수신자 판정. 필터 없으면 항상 true(동작 불변) |
| `protected RpcCallContext CurrentCallContext { get; }` | 진행 중 수신 호출의 컨텍스트(`CallId`·`CancellationToken`·`Deadline`). 생성 스텁이 핸들러에 전달 |
| `protected Task ProcessRequestAsync(RequestEnvelope envelope)` | 취소·예산을 실은 디스패치 시임(V1 오버로드는 그대로 유지). 테스트 이중 관측용 |
| `int PendingCallCount { get; }` · `int InFlightRequestCount { get; }` | 대기 중 outgoing 호출 수 · 진행 중 수신 요청·스트림 서빙 수(진단·누수 확인) |
| `int MaxPendingCalls { get; set; }` | 기본 **256**. 0 = 무제한(이전 기본 동작 복원). 응답 대기 중 outgoing 호출 상한 — 도달 시 새 호출은 즉시 `InvalidOperationException`(fail-fast). 검사·등록 경쟁으로 순간적 초과 가능(근사 강제) |
| `Task<bool> DrainAsync(TimeSpan timeout, CancellationToken cancellationToken = default)` | 그레이스풀 종료: 새 수신 요청·스트림 거부(non-one-way 는 `Overloaded`, one-way 는 폐기) 후 **진행 중 핸들러와 스트림 서빙이 끝날 때까지 대기**. true = 전부 완료, false = 타임아웃(핸들러는 취소되지 않음). 단방향 래치 — 한 번 시작한 허브는 남은 수명 동안 새 요청을 받지 않는다. 음수 타임아웃(무한 제외)은 `ArgumentOutOfRangeException` |
| `event Action? Disconnected` | 끊김 1회(대기 호출은 이미 실패 처리된 뒤) |
| `void Disconnect()` | 대기 취소 + 세션 끊김 + 이벤트 |
| `void NotifyDisconnected(Exception? reason)` · `void NotifyDisconnected(Exception? reason, DisconnectReason disconnectReason)` · `void NotifyDisconnected(Exception? reason, DisconnectReason? disconnectReason)` | 수신 경로(세션 이벤트)가 호출. 사유가 있으면 `LastDisconnectReason` 에 기록한 뒤 대기 호출을 실패시키고 `Disconnected` 를 1회 발화. **비-널러블 오버로드가 `IHubBase` 구현**이므로 인터페이스 타입(`DRPCMessageHandler`)으로 호출해도 사유가 유실되지 않는다. `null` 리터럴은 널러블 오버로드로만 해석된다(비-널러블 enum 으로 변환 불가 — 모호성 없음). DIM 지원은 Unity 6 IL2CPP 실기에서 확인됨 — [[../03-Reference/IL2CPP-Verification|IL2CPP-Verification]] |
| `void Dispose()` | `Disconnect()` + 타이머·세마포어 정리 |

## 생성기가 만드는 것 (허브마다)

```csharp
public partial class GameClientHub : ClientHub<IGameServerProcedures, IGameClientProcedures>
{
    // 접속 (클라이언트 측) — connectionKey 단일 지정 또는 RpcEndpointOptions 일괄 지정
    public static Task<GameClientHub> ConnectAsync(string host, int port, CancellationToken ct = default);
    public static Task<GameClientHub> ConnectAsync(string host, int port, string? connectionKey, CancellationToken ct = default);
    public static Task<GameClientHub> ConnectAsync(string host, int port, RpcEndpointOptions options, CancellationToken ct = default);   // 키·DTLS/TLS·타임아웃·전송 일괄

    // 리스닝 (서버 측) — ListenAsync(port, onConnected, ct) / (port, connectionKey, onConnected, ct) / (port, options, onConnected, ct) / (port, ct)
    public static Task<RpcListenHandle> ListenAsync(int port, string? connectionKey, Func<GameServerHub, Task> onConnected, CancellationToken ct = default);
    public static Task<RpcListenHandle> ListenAsync(int port, RpcEndpointOptions options, Func<GameServerHub, Task> onConnected, CancellationToken ct = default);   // 옵션 일괄

    // Outgoing 스텁 (Async 전용 — sync 스텁은 없다). 왕복 호출은 맨 끝 선택 CancellationToken 을 받는다.
    public Task<int> AddAsync(int value1, int value2, CancellationToken cancellationToken = default);
    public Task NoteAsync(string text);                       // OneWay — 대기가 없어 취소 토큰 없음

    // 제네릭 스텁(F12) — 일반 호출과 동일한 방법(T 추론 가능, 반환 전용은 명시)
    public Task<T> GetConfigAsync<T>(CancellationToken cancellationToken = default);   // await hub.GetConfigAsync<int>()
    public Task<string> DescribeAsync<T>(T value, CancellationToken cancellationToken = default);  // await hub.DescribeAsync(42)

    // Incoming: 사용자가 이 partial 을 구현한다
    private partial Task<int> EchoSum_Implementation(List<float> values);
    private partial Task<T> GetConfig_Implementation<T>();    // 제네릭은 타입 파라미터까지 동일하게

    // 수신 등록 — 생성 ctor 가 호출한다. 직접 생성자를 선언했다면 그 생성자도 호출해야 한다(누락 시 DRPCGEN012)
    protected void RegisterRpcHandlers();
}
```

`RpcListenHandle` : `IAsyncDisposable`/`IDisposable`, `Task? ListenTask` (중지·취소 시 반드시 완료), `int ActiveConnectionCount`(수락된 peer 허브 수 — 형제 제안 P4 운영 신호), `Task<bool> DrainAsync(TimeSpan timeout, CancellationToken cancellationToken = default)`(옵트인 그레이스풀 종료 — 수락 중단 → 보유 허브 드레인, 아무것도 Dispose 하지 않는다. 반환 false = 예산 초과. `Dispose` 는 종전대로 즉시 정지·대기 없음).

## 헬퍼 (보일러플레이트 대체, 직접 호출할 일은 거의 없음)

| 타입 | 멤버 |
| ------ | ------ |
| `DRPC.Client.Network.RpcClient` | `Task<THub> ConnectAsync<THub>(string host, int port, string? connectionKey, Func<IMessageChannel, THub> hubFactory, CancellationToken ct = default)`, 오버로드 `ConnectAsync<THub>(host, port, connectionKey, int connectTimeoutMs, hubFactory, ct = default)` — 침묵 호스트 연결 실패를 상한 이내로 확정(Communication 2.0.1 `ConnectTimeout` 채택, 0=기본 약 5초, 음수는 `ArgumentOutOfRangeException`), `ConnectWithOptionsAsync<THub>(host, port, RpcEndpointOptions, hubFactory, ct)` — 옵션 일괄 지정(키·타임아웃·상한·CRC32c·DTLS), **`ConnectTcpAsync<THub>(host, port, RpcEndpointOptions, Func<IByteChannel, THub> hubFactory, ct = default)`** — TCP 전용(`RpcEndpointOptions.Transport` 가 `Tcp` 여야 한다, 아니면 `InvalidOperationException`) |
| `DRPC.Server.Network.RpcHost` | `Task<RpcListenHandle> ListenAsync<THub>(int port, string? connectionKey, Func<IMessageChannel, THub> hubFactory, Func<THub, Task>? onConnected, CancellationToken ct = default)` — 수락 연결 상한은 기본 **1024**(`RpcEndpointOptions.DefaultMaxConnections`), 오버로드 `ListenAsync<THub>(port, int maxConnections, connectionKey, hubFactory, onConnected, ct = default)` — 동시 수락 연결 상한(연결 고갈 공격 방어, 0=무제한·음수 거부), `ListenWithOptionsAsync<THub>(port, RpcEndpointOptions, hubFactory, onConnected, ct)` — 옵션 일괄 지정, **`ListenTcpAsync<THub>(port, RpcEndpointOptions, Func<IByteChannel, THub> hubFactory, onConnected = null, ct = default)`** — TCP 리스너(핸드셰이크 실패 연결은 허브가 되지 않는다) |
| `DRPC.Shared.Network.RpcEndpointOptions` | **`Transport`**(`RpcTransport.Rudp` 기본·`Tcp`)·**`TcpTls`**(TCP TLS 옵션, `Communication.Network.TCP.TcpTlsOptions` 그대로)·`ConnectionKey`·`ConnectTimeoutMs`(0=기본)·`DisconnectTimeoutMs`(끊김 검출 창 — 이 시간 동안 피어 패킷이 없으면 끊긴 것으로 판정, 전송 `RudpTransportOptions.DisconnectTimeout` 로 전달; 양수 적용·0=전송 기본 5000ms·음수 거부 — 스트림 종료 신호가 없는 UDP 에서 하프오픈을 아는 유일한 신호이고 앱 계층 하트비트와는 별개)·`MaxConnections`(기본 `DefaultMaxConnections` = **1024**, 0=무제한 — 이전 기본 동작 복원)·`EnableCrc32c`(양단 일치 필수 — 와이어 비호환, 검출 전용)·`AllowInsecurePlaintextDefaults`(평문 + 공개 기본 키 리스너 허용, 기본 **true** = 기존 동작 유지 — false 면 전송이 시작을 거부, [[../03-Reference/Configuration|Configuration]] 참고)·`ServerCertificate`(DTLS 서버 인증서)·`TlsTargetHost`(클라 검증 — SAN/CN 일치, Communication 2.7.0 부터 `TlsAllowNameOnlyCertificateMatch` 옵트인 필요 — 미설정 시 거부·옵트인 시 만료 인증서도 거부)·`TlsAllowNameOnlyCertificateMatch`(이름 전용 매칭 옵트인, 기본 false — fail-closed)·`TlsCertificateValidation`(클라 검증 — 핀닝 콜백, `RudpTlsOptions.GetSha256Fingerprint` 권장; 검증 수단 없으면 기본 거부 — F13, Communication 2.5.0 위임·[[../05-Decisions/0003-dtls-delegation-and-flat-options | ADR-0003]]) + `ToTransportOptions()`(RUDP 번들)·**`ToTcpTransportOptions()`**(TCP 번들) |
| `DRPC.Shared.Network.HubSessionFactory` | `IMessageConverter Converter`, `ISession CreateRudpSession(IMessageChannel, IHubBase)`, 오버로드 `CreateRudpSession(IMessageChannel, IHubBase, MessageQueueOptions?)`(FrameTimeout·MaxFrameLength 등 세션 큐 정책 — 형제 제안 P3), **`ISession CreateTcpSession(IByteChannel, IHubBase)`** / **`CreateTcpSession(IByteChannel, IHubBase, MessageQueueOptions?)`**, `RudpTransportOptions CreateTransportOptions(string? connectionKey, int connectTimeoutMs = 0, int maxConnections = 0, bool enableCrc32c = false, RudpTlsOptions? tls = null, int disconnectTimeoutMs = 0, bool allowInsecurePlaintextDefaults = true)`(각 0/false/null=미설정·음수 거부; `disconnectTimeoutMs`·`allowInsecurePlaintextDefaults` 는 **마지막 선택 인자**라 기존 호출처는 무변경 호환; `maxConnections = 0` 은 전송 옵션에 `int.MaxValue` 를 실어 무제한 유지(전송의 기본값 1000 을 쓰지 않는다 — `null` 은 2.8.0 에서 `?? 1000` 으로 해석된다)), **`TcpTransportOptions CreateTcpTransportOptions(int connectTimeoutMs = 0, int maxConnections = 0, TcpTlsOptions? tls = null)`**(TCP 쪽 같은 역할 — `0`/`null`=미설정, `maxConnections = 0` 은 `null` 로 무제한) |
| `DRPC.Shared.Network.RpcDeliveryMap` | `RudpSendOptions ToSendOptions(this RpcDeliveryMode)` — DRPC↔RUDP 열거형 유일한 대응 지점 |

## 라운드 2 추가 표면 (F04·F02·F01·F10·F11)

라운드 2 는 **추가만** 한다 — 기존 공개 시그니처와 기존 와이어 레이아웃은 불변이고, 확장은 신규 메시지 id 3–6 으로만 이뤄진다.

### 신규 와이어 메시지 (`Source/DRPC.Shared/Message/`, `MessageKind.Standalone`, Category1)

| id | 타입 | 필드 | 용도 |
| --- | --- | --- | --- |
| 3 | `RpcPeerHelloMessage` | `int ContractVersion`, `uint FeatureFlags`, `string ContractHash` | 연결 직후 계약 인사 |
| 4 | `RpcPeerHelloAckMessage` | 동일 | 인사 응답 |
| 5 | `ProcedureCallRequestMessageV2` | `long CallId`, `int MethodId`, `byte[] ParameterData`, `long DeadlineUnixMs` | 취소·예산을 실은 요청(`DeadlineUnixMs = 0` → 무제한) |
| 6 | `ProcedureCallCancelMessage` | `long CallId` | 진행 중 호출 취소 |
| 7 | `RpcPeerIdentityMessage` | `string PeerId`, `string PeerRole` | 앱 신원 제출(`PeerIdentity` 비트 협상 시만, F06) |
| 8 | `RpcPeerIdentityAckMessage` | `bool Accepted`, `string Reason` | 신원 수용/거부 + 사유(F06) |

기존 V1 요청(id 0)·응답(1)·오류(2) 레이아웃은 그대로이며, 협상이 비활성이면 V1 이 나간다. hello(3)·ack(4)은 `EnableFeatureNegotiation` 이 켜졌거나 피어가 hello 를 보냈을 때만 와이어에 나타난다.

### 피어 계약 협상 (F04)

| 표면 | 의미 |
| --- | --- |
| `RpcContract.Version` | 계약 레이아웃 버전 상수(현재 `2`) |
| `RpcPeerFeatures` · `RpcContract.LocalFeatures` | 기능 비트 — `Cancellation`(0x1), `DeadlineBudget`(0x2) |
| `RpcContract.ComputeHash(string)` | 16 hex 계약 해시(FNV-1a 64) |
| `RpcEndpointOptions.EnableFeatureNegotiation` | **기본 `false`** = hello 를 한 번도 보내지 않는다(ack 은 피어가 hello 를 보냈을 때만 나간다 — 3.7.0 피어와 혼용 배포 안전). `true` 면 `PublishContract`/`AttachEndpointOptions` 시점에 hello 를 보내고 ack 를 기다린다. 활성화는 모든 피어가 3.8 이상일 때만 |
| `RpcEndpointOptions.PeerFeatures` | **`[Obsolete]`(호환용)** — 항상 `None`, 읽으면 CS0618 경고. `internal set` 만 남아 있어 외부에서 쓸 수 없고 허브도 쓰지 않는다. 협상 결과는 `HubBase.PeerFeatures` 로 읽는다 — 허브는 연결 단위 상태이므로 공유 옵션 인스턴스로는 표현할 수 없다(서버 피어 N개가 하나의 옵션을 공유한다). 수신한 hello 에는 옵션과 무관하게 ack 로 답하고 그 피어에 대해 기능을 활성화한다 |
| `HubBase.PeerFeatures` | 그 연결의 협상 결과(양쪽 교집합). 협상 전·미수신·미협상이면 `None`. 서버는 피어 허브마다 따로 갖는다 |
| `RpcEndpointOptions.RejectContractMismatch` | 기본 `false` = 버전·해시 불일치여도 **호출 허용** + `rpc.peer.contract_mismatch` 카운터 + Trace 경고 1회. `true` 면 불일치 시 접속을 끊는다 |
| `IHubBase.OnReceivePeerHelloMessage/…AckMessage` | 새 수신 진입점 — 빈 본문 DIM 이라 기존 구현체 수정 불필요 |

계약 해시는 **두 계약 선언 인터페이스 전체**(수신·송신 MethodId + 시그니처 해시, 정렬 집계)를 덮는다. 한쪽만 해싱하면 모든 쌍이 불일치로 판정되기 때문이다. hello 송신은 `EnableFeatureNegotiation` 옵트인을 따른다 — 거부(`RejectContractMismatch`) 로 끊긴 경로에서는 ack 도 hello 도 보내지 않는다. 계약 게시 전에 도착한 hello 는 평가를 확정하지 않고, 게시 시점에 버전·해시 비교가 완성된다.

### 취소·예산 (F02, 협상 활성 시에만)

| 표면 | 의미 |
| --- | --- |
| `readonly struct RpcCallContext { long CallId; CancellationToken CancellationToken; DateTimeOffset? Deadline; }` | 핸들러가 받는 선택적 추가 매개변수 |
| `[RemoteProcedure(..., CallContext = true)]` | 계약 메서드가 컨텍스트를 원한다는 표시. 생성기는 `_Implementation` 선언 끝에 `RpcCallContext rpcCallContext` 를 붙이고 호출 시 `CurrentCallContext` 를 넘긴다. 와이어·MethodId·계약 해시 영향 없음(컨텍스트는 페이로드가 아니다) |
| `RpcErrorCode.Cancelled` (8) | 피어 취소로 끝난 호출의 오류 코드 |

동작: 송신 취소 → 로컬 대기 즉시 종료 + (협상 활성 시) cancel 1회 전송. 수신 V2 → 남은 예산으로 CTS 생성, 예산이 이미 0 이면 핸들러를 실행하지 않고 `Timeout` 응답. **예산이 `int` 범위를 넘으면 `int.MaxValue` ms 로 포화**한다(약 24.8일) — 와이어 deadline 에는 상한이 없고 `CancelAfter` 자체 상한이 49.7일이라, 상한 없는 값을 그대로 타이머에 넣으면 예외로 정상 호출이 죽는다. 포화는 만료(0)와 구분되므로 예산이 큰 호출이 조기 `Timeout` 으로 오분류되지 않는다. 취소로 끝난 호출도 응답은 **정확히 1회**, 슬롯은 회수된다. 와이어 deadline 은 **명시적 per-call 타임아웃**(`TimeoutMs` 또는 호출 인자)만 싣는다 — 허브 기본 `RpcTimeout` 은 로컬 판정에 남겨 핫패스 할당을 늘리지 않는다.

### 다중 엔드포인트·장애 조치 (F10)

| 표면 | 의미 |
| --- | --- |
| `readonly record struct RpcEndpoint(string Host, int Port)` | 접속 후보 주소 |
| `RpcEndpointOptions.Endpoints` | 후보 목록(순서 = 우선순위). `null`/빈 목록이면 인자 `host`/`port` 단일 경로 그대로 |
| `RpcEndpointOptions.ReconnectPolicy` | 후보 전체를 한 번 도는 라운드 사이 백오프(`Communication.Shared.Reconnect.ReconnectPolicy` 타입 그대로 소비). `null`(기본) = 1회 시도 후 기존 `InvalidOperationException` |
| `RpcClient.CurrentEndpoint` | 마지막 성공 후보(정적 — 접속 표면이 정적) |

와이어 무변경. 재시도 루프는 DRPC 가 직접 구현했고, 동시 접속 호출은 **목적지(후보 집합)별** 게이트로 직렬화해 같은 곳으로 가는 중복 루프만 막는다(다른 목적지끼리는 서로 기다리지 않고, 정책 없는 기존 경로는 게이트를 잡지 않아 동작·예외가 그대로다). `ReconnectPolicy.MaxAttempts` 는 **연속 접속 실패 수**를 센다 — 한 라운드(후보 전부 순회)를 한 번으로 세지 않고, 실패할 때마다 1씩 증가해 상한에 닿으면 예외다.

### 수신자 필터 (F11)

| 표면 | 의미 |
| --- | --- |
| `RpcEndpointOptions.ReceiverFilter` | `Func<long connectionId, string hubName, string methodName, bool>` — one-way 송신 직전 판정. `null`(기본) = 전부 전송하던 기존 브로드캐스트 그대로 |
| `HubBase.ConnectionId` | 이 허브가 나타내는 연결 id(프로세스 로컬 단조 증가, 0 미사용) |
| `HubBase.ShouldSendToPeer(string methodName)` (protected) | 생성 스텁이 호출하는 판정. 거절 시 `rpc.requests.dropped{reason=receiver_filter}`, 필터 예외 시 그 1건만 미전송 + `reason=receiver_filter_error` + Trace |

적용 범위는 **one-way(응답 없는) 송신만**이다. 응답을 기다리는 호출을 게이트하면 호출자가 매달리므로 제외했다. 판정은 페이로드 직렬화 이전에 이뤄져 버려질 푸시는 할당 0. 판정 근거(컬 거리·그리드 등)는 상위 계층 소관이며 RPC 는 "누가 받을지" 훅만 제공한다 — UniNet 관심도 복제가 이 훅을 소비할 예정.

### 전송 선택 — TCP (F09, 3.10.0)

RUDP 가 기본값이다. `Transport` 를 지정하지 않은 배포는 3.9.0 과 **같은 와이어·같은 동작**이고, TCP 경로는 DS_Communication 3.2.2 의 `TcpConnector`/`TcpListener`/`TcpSession` 위에서 돈다(소켓·TLS·프레이밍·keep-alive 전부 위임). 결정 근거는 [[../05-Decisions/0008-tcp-transport-selection|ADR-0008]].

| 표면 | 의미 |
| --- | --- |
| `enum RpcTransport { Rudp = 0, Tcp = 1 }` | 전송 선택자. `RpcEndpointOptions.Transport` 의 기본값은 `Rudp` |
| `RpcEndpointOptions.TcpTls` | `Communication.Network.TCP.TcpTlsOptions` 그대로 — 서버 인증서·최소 TLS 버전·클라 검증 콜백. `null`(기본) = 평문 |
| `RpcEndpointOptions.ToTcpTransportOptions()` | TCP 번들 조립. `Transport != Tcp` 면 `InvalidOperationException`, RUDP 전용 설정이 있으면 `NotSupportedException` |
| `RpcClient.ConnectTcpAsync<THub>` · `RpcHost.ListenTcpAsync<THub>` | 전송별 진입점(가산). 생성 스텁의 옵션 오버로드는 `Transport` 로 분기하므로 보통 직접 부르지 않는다 |
| `HubSessionFactory.CreateTcpSession` · `CreateTcpTransportOptions` | TCP 세션·전송 옵션 팩토리(수동 조립용) |

| 항목 | RUDP (기본) | TCP |
| ---- | ---------- | --- |
| 전달 보장·순서 | `RpcDeliveryMode` 4종이 의미를 가진다 | 항상 신뢰·도착 순서(모드 지정은 수용하되 차이 없음) |
| `SessionResume` | 지원 | **없음** — `NotSupportedException` |
| 연결당 스트림 | 다중 | **1개** |
| `DisconnectTimeoutMs` | 끊김 검출 창 | `NotSupportedException` — EOF/RST·keep-alive 가 판정 |
| `EnableCrc32c` | 옵트인 | `NotSupportedException`(TCP 체크섬) |
| `ConnectionKey` | 지원(인증 아님) | **무시**(유일하게 조용히 무시되는 설정 — RUDP 와 설정 공유 가능) |
| 암호화 | DTLS 1.2(`ServerCertificate`/`TlsTargetHost`/`TlsCertificateValidation`) | TLS 1.2/1.3(`TcpTls`). DTLS 클러스터를 TCP 에 설정하면 `NotSupportedException` |
| keep-alive | Communication RUDP 설정 | `TcpTransportOptions.KeepAlive` — Communication 기본값(활성·60s·15s·4회) 재사용, DRPC 노출 없음 |
| 연결 상한 | `MaxConnections`(0=무제한 → `int.MaxValue`) | 같은 값(0=무제한 → `null`) |

혼용은 fail-closed 다 — TCP 클라이언트가 RUDP 리스너에 붙으면 시도 소진 후 `InvalidOperationException` 이고, 전송 자동 협상·폴백은 없다.

### 스트림 — 서버→클라이언트 다운로드 (F07a) · 클라이언트→서버 업로드 (F07b), 3.11.0

핸들러가 `IAsyncEnumerable<T>` 를 **반환**하면 다운로드 스트림, **인자로 받으면** 업로드 스트림이다. 전송·흐름제어는 DS_Communication 3.2.2 의 스트림 채널 그대로이고, DRPC 는 신규 메시지를 만들지 않는다(`RpcEndpointOptions.Streams` 를 주지 않은 배포는 3.10.0 과 같은 바이트·같은 동작). 방향별 결정은 [[../05-Decisions/0016-streaming-rpc|ADR-0016]].

| 표면 | 의미 |
| --- | --- |
| `RpcEndpointOptions.Streams` (`StreamOptions?`, 기본 `null`) | Communication 스트림 옵션 그대로. **양 끝**에 필요하고 `EnableFeatureNegotiation = true` 가 필요하다(아니면 `ToTcpTransportOptions()` 가 `InvalidOperationException`). RUDP 에서는 `NotSupportedException`(스트림 채널 없음) |
| `StreamOptions.AllowedRoutes` | 수신 허용 라우트. 쓰는 방향의 라우트를 포함해야 한다 — `RpcDownloadStream.Route`(`"drpc/stream/1"`), `RpcUploadStream.Route`(`"drpc/upload/1"`). `null` 이면 전부 허용 |
| `HubSessionFactory.CreateQueueOptions(StreamOptions?)` | `MessageQueueOptions` 로 감싸는 헬퍼. 생성 스텁의 옵션 오버로드가 `options.Streams` 로 세션을 만든다 |
| `RpcPeerFeatures.DownloadStreams`(`0x8`) · `UploadStreams`(`0x10`) | `Streams` 가 설정된 엔드포인트만 광고하는 비트. 협상 결과는 교집합 |
| `HubBase.LocalFeatures` | 이 허브가 광고하는 기능 집합(`RpcContract.LocalFeatures` + `Streams` 면 두 비트) |
| `HubBase.OpenDownloadStreamAsync<T>` / `PublishStreamHandlers` (protected) | 다운로드 생성 스텁이 쓰는 하부 API — 직접 쓸 일은 없다 |
| `HubBase.SendUploadStreamAsync<T>` / `ReadUploadElementsAsync<T>` / `PublishUploadHandlers` (protected) | 업로드 생성 스텁이 쓰는 하부 API — 직접 쓸 일은 없다 |
| 생성 스텁 (다운로드) | `IAsyncEnumerable<T> {Name}Async({params}, CancellationToken = default)`. 서버는 `{Name}_Streamed` 핸들러를 `PublishStreamHandlers` 로 등록하고 `__actions` 에는 넣지 않는다 |
| 생성 스텁 (업로드) | `Task {Name}Async({IAsyncEnumerable<T> 포함 params}, CancellationToken = default)`(반환형이 있으면 `Task<T>`). 서버는 `{Name}_Uploaded` 핸들러를 `PublishUploadHandlers` 로 등록하고 `__actions`/`__streams` 에는 넣지 않는다 |
| `DRPCGEN015` / `DRPCGEN016` | 다운로드/업로드 메서드는 제네릭일 수 없다(닫힌 요소 타입 필요). 업로드 추가 거부: `IAsyncEnumerable<T>` 인자 둘 이상, `OneWay`, `Validation`, 다운로드 반환 + 업로드 인자. `OneWay`+void 반환은 기존 `DRPCGEN006` 이, 업로드+void 는 `DRPCGEN016` 이 막는다 |

흐름(다운로드): 클라이언트가 세션에 스트림을 하나 열고 요청 프레임(`methodId`·`callId`·파라미터 바이트)을 한 번 쓴 뒤 half-close 하면, 서버가 같은 게이트(드레이닝 → 수신 테이블 → 신원 → 권한 → 메서드)를 통과시킨 뒤 요소마다 프레임 하나를 쓰고 완료한다. 오류는 fault 프레임 → `RpcFaultException`(`Unhandled`/`ValidationFailed`), 취소·중단은 스트림 abort 로 전파된다.

흐름(업로드): 클라이언트가 업로드 라우트로 스트림을 열고 요청 프레임(**비스트림 파라미터만** 직렬화)을 쓴 뒤 요소마다 `TagElement` 프레임을 하나씩 쓰고 half-close 한 다음 **응답 프레임 하나**를 읽는다 — 그 응답이 메서드의 반환값이다. 서버는 핸들러가 요소를 다 소비하면 `TagResponse` 를 쓰고, 핸들러가 예외를 내면 fault 를 쓴 뒤 남은 수신을 배수한 뒤 닫는다(그래야 클라이언트가 쓰기를 끝내고 오류를 읽는다).

| 항목 | 동작 |
| --- | --- |
| 백프레셔 | Communication 신용 윈도(`StreamOptions.InitialWindowBytes`). DRPC 는 요소 하나 이상을 미리 버퍼링하지 않는다 — 양방향 모두 생산자의 `WriteAsync` 가 대기한다 |
| 취소 | 열거 중단·`CancellationToken` → 스트림 abort. 다운로드 핸들러 토큰은 **리셋을 관측한 다음 쓰기**에서 발화한다(핸들러가 다른 `await` 에 매달려 있으면 그때까지 계속 실행 — 문서화한 한계). 업로드 클라이언트는 자기 `CancellationToken` 을 `OperationCanceledException` 으로, 서버 열거는 `StreamAbortedException` 으로 본다 |
| 서버가 일찍 멈춤(업로드) | 핸들러가 다 읽지 않고 반환 → 런타임이 abort → 클라이언트는 `RpcFaultException(SessionLost, "…was reset…")` — "다 올렸다"는 착각을 만들지 않는다 |
| 첫 요소 전 실패 | "빈 스트림 성공"과 구분된다 — 같은 fault 프레임이 온다 |
| 동시 스트림 상한 | `MaxConcurrentIncoming` 이 아니라 Communication `StreamOptions.MaxConcurrentStreams` |
| 상한 | `MaxStreamBytes`·`MaxTotalBytes`·`MaxChunkBytes` 는 Communication `StreamOptions` — DRPC 노브 없음 |
| 재개 | **없음** — 끊긴 스트림은 재개되지 않는다(`SessionResume` 은 메시지 경로 전용) |
| 전송 | **TCP 전용.** RUDP 는 옵션 단계에서 거부(`NotSupportedException`) |

### 관측성 (F01)

계측 이름표·태그·카디널리티 상한은 [[../03-Reference/Observability|Observability]] 가 단일 사실원이다.

## 3.9 추가 표면 (F06·F08)

모든 표면은 **옵트인**이다 — 옵션을 주지 않으면 3.8.3 과 같은 바이트·같은 동작이다(ADR-0007).

### 신규 와이어 메시지

위 표 id 7·8 참조. `RpcPeerFeatures.PeerIdentity`(0x4) 비트를 광고한 피어에게만 나간다.

### 피어 신원 (F06)

| 표면 | 의미 |
| --- | --- |
| `RpcEndpointOptions.PeerIdentity` (`RpcPeerIdentityOptions?`, 기본 `null`) | 신원 핸드셰이크 옵트인. `EnableFeatureNegotiation` 없이 설정하면 `AttachEndpointOptions` 가 `InvalidOperationException` |
| `RpcPeerIdentityOptions.PeerId` / `PeerRole` | 제출할 애플리케이션 신원(논리 식별자 — 전송 인증이 아니다) |
| `RpcPeerIdentityOptions.AllowedPeerIds` / `AllowedPeerRoles` | 서버 수용 목록(ordinal 대소문자 구분). 하나라도 설정하면 검증이 필수 |
| `RpcPeerIdentityOptions.RequirePeerIdentity` | 목록 없이도 신원 제출을 요구 |
| `HubBase.PeerId` / `PeerRole` | 검증 통과한 상대 신원 — 미검증이면 `null` |
| `HubBase.IsPeerIdentityVerified` | `true` 면 그 세션에서 검증 완료 |
| `HubBase.PeerIdentityRejectionReason` | 거부·실패 사유 상세 문자열 |
| `RpcContract.LocalFeatures` | 이제 `PeerIdentity` 포함 — 교집합이 전체 비트가 된다 |
| `RpcErrorCode.SessionLost`(9) | 재개 실패·비멱등 종결(호출 측 전용, 와이어 미전송) |

### 세션 재개 (F08)

| 표면 | 의미 |
| --- | --- |
| `RpcEndpointOptions.SessionResume` (`RpcSessionResumeOptions?`, 기본 `null` = 재개 없음) | 끊김 시 재개 옵트인 |
| `RpcSessionResumeOptions.Mode` | `FailNonIdempotent`(기본, 전부 `SessionLost`) / `ResendIdempotent`(멱등만 재전송) |
| `RpcSessionResumeOptions.IsIdempotent` (`Func<string,int,bool>?`) | `ResendIdempotent` 에서만 사용. 미설정이면 재전송 0 |
| `RpcSessionResumeOptions.Policy` (`ReconnectPolicy`) | 재개 dial 백오프(COM `ReconnectingConnector` 에 그대로 전달) |
| `RpcSessionResumeOptions.SessionFactory` (`Func<IHubBase, IMessageChannel, ISession>?`) | 재개 연결의 세션 생성기. `null` 이면 기본 RUDP 세션 |
| `HubBase.IsSessionResumeEnabled` | 이 허브가 재개 가능한지(옵션 첨부 여부) |
| `HubBase.SessionLost` (`event Action<Exception?>`) | 끊김 — 재개 정책을 돌리는 중이다(즉시 종결 아님) |
| `HubBase.ReattachSession(ISession)` | 새 세션을 같은 허브에 붙인다(드라이버·직접 구현 공용) |
| `HubBase.AbandonSessionResume(string reason)` | 재개 포기 — 대기 호출 `SessionLost` + `Disconnected` 1회 |
| `HubBase.AttachSessionResumeDriver(IDisposable)` | 재개 드라이버 소유권 이전(허브 Dispose 시 같이 해제) |
| `RpcClient.TryConnectAsync` 의 `rpc.connections.active` | 재개 성공/끊김마다 전이적으로 재가산 |

## 오류 모델

와이어 오류는 `DRPC.Shared.RpcFaultException`(`CallId`, `ErrorCode`, 메시지=원문)으로 관찰된다.
`DRPC.Shared.RpcValidationFailedException`(primary constructor, 메서드명)은 서버 내부 신호 — `_Validate` false 시 디스패치가 던지고 허브가 `ValidationFailed`(7) 응답으로 변환한다(예상 거부라 `Unhandled` 트레이스에 남지 않음).

`[RemoteProcedure(Validation = true)]` 옵트인 시 디스패치는 `{Name}_Implementation` 호출 전
`private partial Task<bool> {Name}_Validate(매개변수 원본과 동일)` 을 먼저 기다린다(제네릭은 `{Name}_Validate<T...>`
열림 partial, 디스패치는 구성별 닫힌 타입으로 호출). **true 여야만** 구현이 호출된다. false → 구현 미호출 +
`ValidationFailed`(7) 응답(클라 `RpcFaultException` 관찰). one-way 는 응답 채널이 없어 조용히 스킵.
`_Validate` 미구현 시 partial 선언이 소거되어 컴파일 에러(fail-closed — F14).

`DRPC.Shared.Message.RpcErrorCode`:

| 상수 | 값 | 발생 지점 |
| ------ | ---- | ---------- |
| `Unhandled` | 1 | 피어 구현 본문 예외 (와이어) |
| `UnknownMethod` | 2 | 등록되지 않은 MethodId (와이어) |
| `Overloaded` | 5 | `MaxConcurrentIncoming` 초과 또는 드레인 중 신규 요청 (와이어) |
| `PermissionDenied` | 6 | `AuthorizeRequestAsync` 훅이 요청 거부 (와이어) |
| `ValidationFailed` | 7 | `_Validate` false 로 `_Implementation` 호출 거부 (와이어, F14) |
| `Cancelled` | 8 | 피어의 취소 메시지로 중단된 in-flight 호출 (와이어, R2-F02). 예산 만료는 `Timeout`(3) |
| `SessionLost` | 9 | 재개 포기·비멱등 호출 종결 (호출 측 전용, 와이어 코드로는 전송되지 않음, F08) |
| `Timeout` | 3 | 호출 측 `TimeoutException` — 와이어 코드로는 전송되지 않음 |
| `Disconnected` | 4 | 호출 측 `InvalidOperationException` — 와이어 코드로는 전송되지 않음 |

수신 디스패치: `DRPC.Shared.DRPCMessageHandler : MessageHandler`(9개 메시지 타입 라우팅 — V1 요청/응답/오류 + hello/helloAck + V2 요청 + 취소 + 신원/신원Ack + 세션 끊김을 허브로 연결).

## 진단

| ID | 심각도 | 내용 |
| ---- | -------- | ------ |
| DRPCGEN001 | error | 허브 클래스가 `partial` 이 아님 |
| DRPCGEN002 | error | `ClientHub<,>`/`ServerHub<,>` 를 상속하지 않음(또는 형식 인자가 계약 아님) |
| DRPCGEN003 | error | 지원 안 되는 타입·`ref/out`·제네릭 메서드·`Task` 반환·중복 메서드명(오버로드). **선언부 발동**: 허브 유무와 무관하게 계약을 선언한 어셈블리에서 매개변수·반환 검증(메서드 위치 진단). **엄격 규칙**: `[Message]`/`[GenericMessage]` 표시 속성이 없는 `IMessageSerializable<T>` 구현 타입도 거부. **스켈레톤**: 검증 실패 시에도 `_Implementation`/`_Validate` 정의 선언만 배출해 CS0759 후속 에러 벽 방지 |
| DRPCGEN005 | error | 한 계약 안에서 MethodId 중복(명시 중복·이름 해시 충돌 포함) |
| DRPCGEN006 | error | `OneWay = true` 인데 반환이 void 가 아님 |
| DRPCGEN007 | error | 제네릭 타입 파라미터에 허용 타입 선언(`[GenericProcedure]`/`[GenericMessage]` 상속)이 없음 |
| DRPCGEN008 | error | 호출부의 제네릭 타입 인자가 그 슬롯에 선언되지 않음 |
| DRPCGEN009 | error | 제네릭 프로시저 선언 자체가 잘못됨(슬롯 범위 밖·중복 선언·제약(`where`)·비제네릭 메서드의 `[GenericProcedure]`·`[GenericMessage]` 슬롯에 메시지 아닌 타입) |
| DRPCGEN010 | error | `TimeoutMs` 가 양수도 -1(상속)도 아님 |
| DRPCGEN011 | warning | `TimeoutMs` 와 `OneWay` 동시 지정 — 응답을 기다리지 않으므로 타임아웃이 무시됨 |
| DRPCGEN012 | error | 허브가 직접 선언한 생성자가 생성된 RPC 등록(`RegisterRpcHandlers()`)에 도달하지 않음 — 호출하거나 `: this(...)` 로 체인해야 한다(누락 시 등록표가 게시되지 않아 등록 전 모든 수신 호출이 재시도 가능한 `Overloaded`). 예외: 수신 메서드가 0개인 허브. `: base(<DRPC 허브 ctor>)` 전달은 예외가 **아니다** — 등록표는 인스턴스 메서드를 가리키므로 베이스 허브의 등록표는 베이스 구현을 실행한다(파생 허브도 `RegisterRpcHandlers()`/`: this(...)` 필요). 진단을 보고해도 생성 소스는 계속 방출된다 |
| DRPCGEN013 | error | 명시한 `[RemoteProcedure(...)]` `methodId` 가 -1(자동) 도 0 이상도 아님 — `methodId must be -1 (auto) or a non-negative id`. 이전에는 조용히 이름 해시로 폴백했다. 검증 실패이므로 DRPCGEN010 과 같이 스켈레톤만 방출된다 |
| DRPCGEN014 | error | 허브가 다른 타입 안에 중첩됨 — 생성기는 네임스페이스 범위 partial 로 허브를 확장하므로 중첩 허브는 완성될 수 없다. 톱레벨 타입으로 선언해야 한다 |

## 빌드·테스트

```powershell
dotnet build DRPC.slnx -c Release        # 5 라이브러리 + Sandbox 3 + Test 3
dotnet test  DRPC.slnx -c Release        # 341개 통과 (106 생성기 / 151 단위 / 84 E2E)
```

`Debug` 로 CLI 빌드하면 Roslyn 언어 서버가 `DRPC.CodeGenerator.dll`(bin/Debug) 을 점유해 복사가 실패할 수 있다 —
CLI 는 `Release` 를 쓴다([[../06-Troubleshooting/Known-Issues|Known-Issues]]).

## 관련

- [[../02-Architecture/Overview|Architecture Overview]] · [[../03-Reference/Observability|Observability]] · [[../03-Reference/Configuration|Configuration]] · [[../04-Guides/Getting-Started|Getting-Started]] · [[../05-Decisions/0002-async-only-delivery-and-payload|ADR-0002]]
