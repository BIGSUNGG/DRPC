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

TLS 필드가 모두 `null` 이면 평문이다. 하나라도 설정하면 양단 모두 DTLS 1.2 여야 한다(와이어 비호환).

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

- [[../03-Reference/Public-API|Public-API]]
- [[../03-Reference/Packages|Packages]]
- [[../05-Decisions/0003-dtls-delegation-and-flat-options|ADR-0003 DTLS 위임·평탄 옵션]]
