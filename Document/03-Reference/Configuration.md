---
project: DS_RPC
type: reference
status: stable
tags: [reference, configuration]
updated: 2026-11-28
---

# Configuration

DRPC가 노출하는 런타임 옵션 요약. 전송 스택의 전체 옵션 원천은 DS_Communication 문서이고, 여기서는 DRPC가
실제로 전달하는 값만 싣는다. 타입 표면은 [[../03-Reference/Public-API|Public-API]] 참고.

## RpcEndpointOptions

`ConnectAsync(host, port, options)` / `ListenAsync(port, options, onConnected)` / `RpcHost.ListenWithOptionsAsync` /
`RpcClient.ConnectWithOptionsAsync` 에 전달한다. `ToTransportOptions()` 가 `RudpTransportOptions` 로 변환한다.

| 옵션 | 설명 | 기본 |
| ------ | ------ | ------ |
| `Transport` | 전송 선택 — `RpcTransport.Rudp`(기본) 또는 `RpcTransport.Tcp`. TCP 경로는 DS_Communication 의 `TcpConnector`/`TcpListener` 를 쓰고, 아래 RUDP 전용 옵션은 TCP 에서 예외다(§전송 선택) | `Rudp` |
| `ConnectionKey` | 접속 키. `null`/빈 문자열이면 전송 기본 키(공개 상수) — 인증 아님. **TCP 에서는 무시**(dtagram 키 개념 없음) | `null` |
| `ConnectTimeoutMs` | 클라이언트 연결 시도 상한(ms). 0=전송 기본(약 5초), 음수 거부 | `0` |
| `DisconnectTimeoutMs` | 끊김 판정 창(ms). 0=전송 기본(5000ms), 음수 거부 | `0` |
| `MaxConnections` | 서버 동시 수락 상한. 0=무제한(전송 옵션에 **`int.MaxValue`** 로 실어 보낸다 — Communication 2.8.0 은 `null` 을 `?? DefaultMaxConnections`(1000)로 해석하므로 null 은 무제한이 아니다), 음수 거부 | `1024`(`DefaultMaxConnections`) |
| `EnableCrc32c` | 패킷 무결성(CRC32c). 양단 일치 필수, 검출 전용 | `false` |
| `AllowInsecurePlaintextDefaults` | 평문 + 공개 기본 키 리스너 시작 허용. 아래 §평문 기본 경로 참고 | `true` |
| `ServerCertificate` | 서버 DTLS 1.2 인증서 | `null`(평문) |
| `TlsTargetHost` | 클라이언트 SAN/CN 검증 대상. `TlsAllowNameOnlyCertificateMatch` 옵트인 필요 | `null` |
| `TlsAllowNameOnlyCertificateMatch` | 이름 전용 매칭 옵트인(fail-closed 기본) | `false` |
| `TlsCertificateValidation` | 클라이언트 인증서 핀닝 콜백(DER → 신뢰 여부) | `null` |
| `TcpTls` | **TCP 전용 TLS** 옵션(`Communication.Network.TCP.TcpTlsOptions` 그대로 — 서버 인증서·최소 TLS 버전·클라 검증 콜백). `Transport = Tcp` 일 때만 쓰인다 | `null`(평문) |
| `Endpoints` | 장애 조치 후보 목록(`IReadOnlyList<RpcEndpoint>`). 설정하면 connect 인자의 `host`/`port` 를 무시한다 | `null` |
| `ReconnectPolicy` | 후보 전체를 한 번 도는 라운드 사이 백오프(`Communication.Shared.Reconnect.ReconnectPolicy`) | `null` |
| `SessionResume` | 끊김 후 재개 옵트인(`RpcSessionResumeOptions`). `null` 이면 끊김이 곧 종결이다 | `null` |
| `ReceiverFilter` | one-way 송신 수신자 술어 `(connectionId, hubName, methodName) -> bool` | `null` |
| `EnableFeatureNegotiation` | hello(3)/ack(4) 협상 옵트인. `false` 면 hello 를 한 번도 보내지 않아 3.7.0 피어와 혼용 배포가 안전하다(ack 은 피어가 hello 를 보냈을 때만 나간다). 모든 피어가 3.8 이상일 때만 켜라 | `false` |
| `PeerFeatures` | **`[Obsolete]`(호환용)** — 허브가 더 이상 쓰지 않아 항상 `None`. 협상 결과는 연결마다 존재하므로 `HubBase.PeerFeatures` 로 읽는다(서버는 피어들이 옵션 인스턴스를 공유한다). 읽으면 컴파일 경고 CS0618 이 난다 | `None` |
| `RejectContractMismatch` | 계약 버전·해시 불일치 시 접속 거부 | `false` |
| `PeerIdentity` | 앱 신원 핸드셰이크 옵트인(`RpcPeerIdentityOptions`). `EnableFeatureNegotiation` 없이 설정하면 `AttachEndpointOptions` 가 던진다 | `null` |

TLS 필드가 모두 `null` 이면 평문이다. 하나라도 설정하면 양단 모두 DTLS 1.2 여야 한다(와이어 비호환).

## 다중 엔드포인트 연결과 재접속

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
    ReconnectPolicy = new ReconnectPolicy
    {
        InitialDelay = TimeSpan.FromMilliseconds(250),
        MaxAttempts = 12
    }
};

using GameClientHub hub = await GameClientHub.ConnectAsync("ignored", 0, options, cancellationToken);
Console.WriteLine(RpcClient.CurrentEndpoint); // 10.0.0.5:7777 등 실제로 붙은 후보
```

- 후보를 순서대로 시도하고, 한 라운드가 전부 실패하면 `NextDelay` 만큼 대기한 뒤 처음부터 다시 돈다. `MaxAttempts` 는 **연속 접속 실패 수** 상한(`null` = 취소 전까지 무한) — 라운드가 아니라 실패한 후보 시도마다 1씩 오르므로 `NextDelay(attempt)` 도 `Communication.Shared` 문서의 "연속 실패" 의미를 그대로 따릅니다.
- 성공하면 attempt 가 리셋된다. 실패 라운드가 상한에 닿으면 `InvalidOperationException`("Failed to connect to server after N attempt(s) over M endpoint(s).").
- `ReconnectPolicy = null`(기본) 이면 예전과 똑같이 **1회 시도 후 `InvalidOperationException`** 이다 — 재시도도 대기도 없다.
- 각 후보 시도에는 `ConnectTimeoutMs` 가 걸린다. 정책 대기는 취소 가능하므로 취소/Dispose 경로에서 즉시 빠져나온다.
- 재시도 루프는 **목적지(정렬된 후보 집합 `host:port` 목록)별** 게이트로 직렬화된다 — 같은 곳으로 가는 `ConnectAsync` 를 동시에 호출해도 중복 루프가 생기지 않고, 다른 목적지끼리는 서로 기다리지 않는다(전역 락을 쓰면 무관한 클라이언트가 뒤로 밀린다).

## 수신자 필터 (관심도 훅)

```csharp
var options = new RpcEndpointOptions
{
    // 연결 id 는 HubBase.ConnectionId — 서버에서는 피어 연결, 클라이언트에서는 자기 연결.
    ReceiverFilter = (connectionId, hubName, methodName) => interest.Contains(connectionId)
};
```

- 술어는 **one-way 송신**에서만 호출된다. false → 전송하지 않고 `rpc.requests.dropped{reason=receiver_filter}` 1 증가. 예외 → 그 1건만 미전송 + `reason=receiver_filter_error`(프레임 전체는 계속 흐른다).
- 판정은 페이로드 직렬화 전에 이뤄진다 — 버려질 푸시는 할당도 전송도 없다.
- 기본값 `null` 은 기존 브로드캐스트와 완전히 동일하다. 응답을 기다리는 호출은 대상이 아니다(게이트하면 호출자가 매달린다).
- 판정 근거(컬 거리·그리드 등)는 상위 계층 소관이며, RPC 는 "누가 받을지" 훅만 제공한다. UniNet 관심도 복제가 이 훅을 소비할 예정.

## 피어 신원 (F06)

```csharp
// 서버: id/역할 허용 목록 — 목록을 걸면 검증이 필수가 된다.
var server = new RpcEndpointOptions
{
    EnableFeatureNegotiation = true,
    PeerIdentity = new RpcPeerIdentityOptions
    {
        AllowedPeerIds = new[] { "matchmaker-1", "matchmaker-2" },
        AllowedPeerRoles = new[] { "game-server" },
    },
};

// 클라이언트: 제출할 신원.
var client = new RpcEndpointOptions
{
    EnableFeatureNegotiation = true,
    PeerIdentity = new RpcPeerIdentityOptions { PeerId = "matchmaker-1", PeerRole = "game-server" },
};
```

- 새 기능 비트 `RpcPeerFeatures.PeerIdentity`(0x4)를 hello/ack 교집합으로 협상한다. **비트를 광고한 피어에게만** 신원 프레임(id 7·8)이 나가고, 구버전 피어는 이 프레임을 영원히 받지 않는다. 그래서 3.7/3.8 혼용 배포에서도 와이어가 깨지지 않고, 수신 측은 프레임을 모른 채 떨어뜨린다.
- 검증 결과는 `HubBase.IsPeerIdentityVerified`·`PeerId`·`PeerRole` 로 읽고, 거부 사유는 `PeerIdentityRejectionReason`(거부한 쪽)·`RpcPeerIdentityAckMessage.Reason`(거부당한 쪽)으로 본다. 거부 시 **ack 를 flush 한 뒤** 끊으므로 사유가 와이어에 남는다.
- 검증이 끝나기 전에 도착한 수신 호출은 `PermissionDenied`(6) 로 거부한다. `AuthorizeRequestAsync` 훅이 아니라 **핸드셰이크 게이트**가 먼저 막는다.
- 이 옵션을 켜면서 `EnableFeatureNegotiation` 을 끄면 조용한 무동작 대신 `InvalidOperationException` 이 난다(거부만 하는 리스너를 만들지 않기 위해서).
- 신원은 **애플리케이션 논리 식별자**다. 전송 인증(mTLS·인증서 회전)은 DS_Communication 소관이므로 `TlsCertificateValidation`·`ServerCertificate` 와 함께 쓰는 것이 완전한 구성이다.

## 세션 재개 (F08)

```csharp
var options = new RpcEndpointOptions
{
    SessionResume = new RpcSessionResumeOptions
    {
        Mode = RpcSessionResumeMode.ResendIdempotent,   // 기본값은 FailNonIdempotent
        IsIdempotent = (hubTypeName, methodId) => methodId is 1 or 2,   // Get만 재전송
        Policy = new ReconnectPolicy { InitialDelay = TimeSpan.FromSeconds(1), MaxAttempts = 5 },
    },
};
```

- `SessionResume` 을 주지 않으면(기본 `null`) 재개 경로가 없다 — 끊김은 지금처럼 즉시 종결이고, 요청 경로에 추가 할당도 없다.
- 끊기면 재연결은 COM `ReconnectingConnector` + `ReconnectPolicy` 가 담당한다(중복 구현 금지). 성공하면 **같은 허브 인스턴스**가 새 세션에 다시 붙고(`ReattachSession`), 실패하면 `AbandonSessionResume` 이 대기 호출을 `SessionLost`(9) 로 종결하고 `Disconnected` 를 1회 올린다.
- 재개 중에는 `Disconnected` 가 즉시 올리지 않는다 — `SessionLost` 이벤트가 "지금 재개 중"을 알리고, 최종 판정은 성공(계속) 또는 포기(`Disconnected`)다. 명시적 `Disconnect()` 는 재개를 이긴다.
- 예산은 호출에 속한다: 끊긴 시간이 예산을 돌려주지 않고, 만료된 호출은 재전송 대신 `TimeoutException` 이다. 재전송은 같은 callId·최초 레이아웃(V1/V2)을 유지하고 **최초 시도가 실었던 와이어 데드라인**도 함께 유지한다(새 세션의 기능 교집합을 다시 읽지 않는다). 재전송은 새 세션의 계약·기능·신원 협상이 끝난 뒤에 나간다 — 그 전에 보내면 `RequirePeerIdentity` 리스너가 `PermissionDenied`(6)로 거부한다.
- `RpcSessionResumeOptions.SessionFactory` 는 재개 dial 로 얻은 새 채널로 세션을 만드는 팩토리다. 생성기가 만든 `ConnectAsync` 경로는 기본값으로 충분하지만, 허브를 수동 조립하며 큐 옵션을 직접 준 경우에는 반드시 자기 팩토리를 넣어야 한다(초기 채널을 닫은 팩토리를 재사용하면 새 채널과 무관한 세션이 만들어진다).
- 재개는 `rpc.connections.active` 재가산으로 보인다(성공 시 +1, 포기 시 −1). 재전송 실패는 `rpc.calls.failed{reason=resend_failed}` 다.

## 평문 기본 경로 — `AllowInsecurePlaintextDefaults`

Communication 2.8.0 의 `RudpListener.Start()` 는 **TLS 없음 + 공개 기본 `ConnectionKey` +
`AllowInsecurePlaintextDefaults = false`** 조합을 `InvalidOperationException` 으로 거부한다(2026-11-10 도입).
DRPC 의 키/TLS 없는 간단 경로(`ListenAsync(port, onConnected)` 등)는 정확히 이 조합이므로, 2.8.0 핀을 그대로
쓰면 기존 사용자가 깨진다.

DRPC 는 전송 옵션 이름을 그대로 노출하되 **기본값을 `true`** 로 둔다 — 업그레이드만으로 키 없는
루프백/사설망 리스너가 계속 동작한다. fail-closed 로 전환하려면 명시적으로 `false` 를 준다:

```csharp
var options = new RpcEndpointOptions
{
    AllowInsecurePlaintextDefaults = false, // 공개 기본 키 + 평문이면 시작 거부
    // ConnectionKey = "private-key",      // 또는 키를 바꾸거나
    // ServerCertificate = certificate,    // DTLS 를 켠다
};
await using var handle = await GameServerHub.ListenAsync(9050, options, OnConnected);
```

- 서버 리스너에만 의미가 있다(클라이언트는 리스너를 시작하지 않는다).
- `ConnectionKey` 를 바꾸거나 TLS 를 켜면 이 플래그와 무관하게 시작한다(전송 가드는 공개 기본 키 조합만 본다).
- 키 없이 평문으로 여는 경로는 여전히 인증이 아니다. 인터넷 노출은 DTLS + 앱 계층 인가와 함께 쓴다.

## 전송 선택 (RUDP·TCP, 3.10.0)

```csharp
// 서버 (TCP + TLS)
var serverOptions = new RpcEndpointOptions
{
    Transport = RpcTransport.Tcp,
    TcpTls = new TcpTlsOptions { ServerCertificate = certificate },
};
await using var handle = await GameServerHub.ListenAsync(9050, serverOptions, OnConnected);

// 클라이언트 — 같은 옵션 모양, 인증서는 핀닝 콜백으로 검증
var clientOptions = new RpcEndpointOptions
{
    Transport = RpcTransport.Tcp,
    TcpTls = new TcpTlsOptions { RemoteCertificateValidation = (_, cert, _, _) => Pinned(cert) },
};
using var hub = await GameClientHub.ConnectAsync("127.0.0.1", 9050, clientOptions);
```

- `Transport` 를 지정하지 않으면 지금까지와 **같은 RUDP 경로**다(와이어·동작·테스트 불변). 생성된 `ConnectAsync`/`ListenAsync` 의 옵션 오버로드가 `Transport` 로 분기하므로 소비자 코드는 전송을 몰라도 된다.
- **RUDP 전용 설정을 TCP 에 두면 `NotSupportedException`** 이다(조용히 버리지 않는다): `EnableCrc32c`, `DisconnectTimeoutMs`, `SessionResume`, DTLS 클러스터(`ServerCertificate`/`TlsTargetHost`/`TlsCertificateValidation`/`TlsAllowNameOnlyCertificateMatch`), `AllowInsecurePlaintextDefaults = false`. 예외는 `ToTcpTransportOptions()`(=연결·리스너 시작 직전)에서 난다.
- 예외 하나: `ConnectionKey` 는 TCP 에서 **받아들이고 무시**한다 — RUDP 와 같은 설정 객체를 공유한 채 전송만 바꿔 기동할 수 있게 하기 위해서다(문서화된 유일한 무시 항목).
- 옵션 번들 교차 사용도 예외다: `ToTransportOptions()`(RUDP)는 `Transport = Tcp` 에서, `ToTcpTransportOptions()` 는 `Rudp` 에서 `InvalidOperationException`.
- TCP 는 **순서 보장·스트림 1개·재개 없음**이고, keep-alive·프레이밍·TLS 핸드셰이크는 Communication 기본값을 그대로 쓴다(특성 표: [[../01-Overview/Feature-Spec|Feature-Spec]] §3.10, 결정: [[../05-Decisions/0008-tcp-transport-selection|ADR-0008]]).
- 혼용은 fail-closed — TCP 클라이언트가 RUDP 리스너에 붙으면 시도 소진 후 `InvalidOperationException` 이다(전송 자동 협상 없음).

## HubSessionFactory.CreateTransportOptions

```csharp
RudpTransportOptions CreateTransportOptions(
    string? connectionKey,
    int connectTimeoutMs = 0,
    int maxConnections = 0,
    bool enableCrc32c = false,
    RudpTlsOptions? tls = null,
    int disconnectTimeoutMs = 0,
    bool allowInsecurePlaintextDefaults = true)
```

`RpcEndpointOptions` 를 거치지 않고 직접 전송 옵션을 만드는 수동 조립 경로다. 마지막 인자도 기본값이
`true` 라 기존 호출처는 무변경 호환이다. `maxConnections = 0` 은 전송 옵션에 `int.MaxValue` 를 실어
DRPC 문서의 "무제한" 의미를 유지한다(정수 상한을 넘는 값만 실질 무제한이다 — Communication 2.8.0 은 `null` 을
`?? DefaultMaxConnections`(1000)로 해석하고 0 은 설정자에서 거부한다).

TCP 쪽 같은 역할은 `CreateTcpTransportOptions(int connectTimeoutMs = 0, int maxConnections = 0, TcpTlsOptions? tls = null)`
이다. 차이는 딱 하나 — `maxConnections = 0`(무제한)이 TCP 전송 옵션에는 **`null`** 로 실린다
(`TcpTransportOptions.MaxConnections` 가 0 을 거부하므로). 음수 인자는 양쪽 다 `ArgumentOutOfRangeException` 이다.

## 관련

- [[../03-Reference/Public-API|Public-API]] · [[../03-Reference/Observability|Observability]]
- [[../03-Reference/Packages|Packages]]
- [[../05-Decisions/0003-dtls-delegation-and-flat-options|ADR-0003 DTLS 위임·평탄 옵션]]
