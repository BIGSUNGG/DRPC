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
| `ConnectionKey` | 접속 키. `null`/빈 문자열이면 전송 기본 키(공개 상수) — 인증 아님 | `null` |
| `ConnectTimeoutMs` | 클라이언트 연결 시도 상한(ms). 0=전송 기본(약 5초), 음수 거부 | `0` |
| `DisconnectTimeoutMs` | 끊김 판정 창(ms). 0=전송 기본(5000ms), 음수 거부 | `0` |
| `MaxConnections` | 서버 동시 수락 상한. 0=무제한(전송 옵션에 **`int.MaxValue`** 로 실어 보낸다 — Communication 2.8.0 은 `null` 을 `?? DefaultMaxConnections`(1000)로 해석하므로 null 은 무제한이 아니다), 음수 거부 | `1024`(`DefaultMaxConnections`) |
| `EnableCrc32c` | 패킷 무결성(CRC32c). 양단 일치 필수, 검출 전용 | `false` |
| `AllowInsecurePlaintextDefaults` | 평문 + 공개 기본 키 리스너 시작 허용. 아래 §평문 기본 경로 참고 | `true` |
| `ServerCertificate` | 서버 DTLS 1.2 인증서 | `null`(평문) |
| `TlsTargetHost` | 클라이언트 SAN/CN 검증 대상. `TlsAllowNameOnlyCertificateMatch` 옵트인 필요 | `null` |
| `TlsAllowNameOnlyCertificateMatch` | 이름 전용 매칭 옵트인(fail-closed 기본) | `false` |
| `TlsCertificateValidation` | 클라이언트 인증서 핀닝 콜백(DER → 신뢰 여부) | `null` |
| `Endpoints` | 장애 조치 후보 목록(`IReadOnlyList<RpcEndpoint>`). 설정하면 connect 인자의 `host`/`port` 를 무시한다 | `null` |
| `ReconnectPolicy` | 후보 전체를 한 번 도는 라운드 사이 백오프(`Communication.Shared.Reconnect.ReconnectPolicy`) | `null` |
| `ReceiverFilter` | one-way 송신 수신자 술어 `(connectionId, hubName, methodName) -> bool` | `null` |
| `EnableFeatureNegotiation` | hello(3)/ack(4) 협상 옵트인. `false` 면 hello 를 한 번도 보내지 않아 3.7.0 피어와 혼용 배포가 안전하다(ack 은 피어가 hello 를 보냈을 때만 나간다). 모든 피어가 3.8 이상일 때만 켜라 | `false` |
| `PeerFeatures` | **`[Obsolete]`(호환용)** — 허브가 더 이상 쓰지 않아 항상 `None`. 협상 결과는 연결마다 존재하므로 `HubBase.PeerFeatures` 로 읽는다(서버는 피어들이 옵션 인스턴스를 공유한다). 읽으면 컴파일 경고 CS0618 이 난다 | `None` |
| `RejectContractMismatch` | 계약 버전·해시 불일치 시 접속 거부 | `false` |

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

## 관련

- [[../03-Reference/Public-API|Public-API]] · [[../03-Reference/Observability|Observability]]
- [[../03-Reference/Packages|Packages]]
- [[../05-Decisions/0003-dtls-delegation-and-flat-options|ADR-0003 DTLS 위임·평탄 옵션]]
