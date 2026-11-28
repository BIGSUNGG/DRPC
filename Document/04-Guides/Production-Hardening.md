---
project: DS_RPC
type: guide
status: stable
tags: [guide, production, hardening, operations]
updated: 2026-11-11
---

# Production-Hardening — 상용 투입 런북

게임 서버를 인터넷에 내놓기 전에 켤 것·정할 것을 한 곳에 정리한다. 모든 예시는 v2.9.1 실제 API.

## 1. 접속 예산 — 침묵 호스트에 낭비 없애기

```csharp
// 클라: 연결 실패를 기본(약 5초) 대신 800ms 안에 확정
using var client = await GameClientHub.ConnectAsync("game.example.com", 9050, key);            // 기본 경로
using var fast = await RpcClient.ConnectAsync(host, port, key, 800,
    channel => new GameClientHub(h => HubSessionFactory.CreateRudpSession(channel, h)));       // 상한 지정
```

끝점 단위 묶음(`RpcEndpointOptions`)은 키·타임아웃·상한·CRC 를 한 객체로:

```csharp
var options = new RpcEndpointOptions
{
    ConnectionKey = "server-only-key",
    ConnectTimeoutMs = 800,
    EnableCrc32c = true,          // §3 참고 — 양단 일치 필수
};
```

## 2. 서버 상한 — 고갈 공격 방어 3종

| 계층 | 노브 | 기본 | 도달 시 동작 |
| ------ | ------ | ------ | --------------- |
| 수락 연결 | `RpcHost.ListenAsync(port, maxConnections, …)` / `RpcEndpointOptions.MaxConnections` | **1024** | 초과 접속 **즉시 거부**, 수락 계속 |
| 수신 동시성 | `hub.MaxConcurrentIncoming` | **32** | `Overloaded` 오류 응답(one-way 는 폐기) |
| 송신 대기 | `hub.MaxPendingCalls` | **256** | 새 호출 fail-fast `InvalidOperationException` |

세 노브 모두 **기본값이 유한 상한**이다(이전에는 셋 다 0 = 무제한이었다). 기본값만으로도 무제한 적체는 막히므로,
"상한을 안 정했으니 무제한"인 서버는 더 이상 없다. 트래픽 규모가 다르면 표의 숫자를 명시값으로 덮으면 된다.
**이전 동작(무제한) 복원**: 세 노브에 명시적으로 **0** 을 넣는다 — `RpcEndpointOptions.MaxConnections = 0`, `hub.MaxConcurrentIncoming = 0`, `hub.MaxPendingCalls = 0`. 0 은 여전히 "무제한"이며, 상한 판정 자체를 건너뛴다(세마포어 미생성·카운터 비교 생략).

```csharp
// 트래픽이 적은 내부 서버라 상한을 키우고 싶다 — 명시값이 기본값을 덮는다.
var options = new RpcEndpointOptions { ConnectionKey = "server-only-key", MaxConnections = 4096 };

// 상한 추적 대신 이전(무제한) 동작을 그대로 쓰려면 0.
hub.MaxConcurrentIncoming = 0;
hub.MaxPendingCalls = 0;
```

상한을 조정할 때는 `MaxConcurrentIncoming` 이 **연결 직후·유휴 시에만** 안전하다는 제약을 지킨다([[../06-Troubleshooting/Known-Issues|Known-Issues]]).

## 3. 패킷 무결성 — CRC32c (옵트인)

```csharp
options.EnableCrc32c = true;   // 서버·클라 양단 같은 값 (와이어 비호환 — 한쪽만 켜면 통신 불가)
```

송신마다 체크섬(4B)을 붙이고 수신은 위반 패킷을 **프로토콜 처리 전에 폐기** — IPv4 UDP 체크섬 비활성(0) 경로 차단. 위변조 **검출** 전용(키 없는 CRC — 기밀성·인증 없음).

## 3.5. 패킷 암호화 — DTLS 1.2 (옵트인, v2.11.0+)

```csharp
// 서버: 인증서 지정 — 이 순간 모든 패킷이 DTLS 1.2 로 암호화된다(양단 모두 켜야 함 — 와이어 비호환)
var serverOptions = new RpcEndpointOptions { ServerCertificate = serverCert };

// 클라: 핀닝(권장 — 게임 표준) 또는 TargetHost 검증. 둘 다 없으면 서버 인증서 기본 거부(fail-closed)
var clientOptions = new RpcEndpointOptions
{
    TlsCertificateValidation = der => RudpTlsOptions.GetSha256Fingerprint(der) == expectedFingerprint,
};
```

기밀성 + 서버 인증(클라 관점). ConnectionKey 평문 비교·클라이언트 인증은 그대로 앱 계층 몫(세션 토큰 + `AuthorizeRequestAsync`).
`connectionKey` 를 생략(null/빈 값)하면 전송 계층 **기본 키(공개 상수)** 가 그대로 쓰인다 — 인증 수단이 아니므로 키 없음으로 오해하지 말고 DTLS 와 앱 계층 인가를 함께 켜라.
자세한 계약: [[../01-Overview/Feature-Spec|Feature-Spec]] F13, [[../05-Decisions/0003-dtls-delegation-and-flat-options|ADR-0003]].

## 4. 호출 권한 — 관리자 전용 프로시저

```csharp
public sealed class GameServerHub : ServerHub<IGameProcedures, IGameClientProcedures>
{
    private partial Task Shutdown_Implementation() …;

    protected override Task<bool> AuthorizeRequestAsync(int methodId)
        => Task.FromResult(methodId != MethodIds.Shutdown || _isAdminSession);
    // 거부: non-one-way → PermissionDenied 오류, one-way → 폐기. 메서드 존재 여부도 노출 안 함(조회 전 판정).
}
```

## 5. 오류 위생 — 내부 예외 문구 새는 것 막기

```csharp
hub.SendErrorDetails = false;   // 기본 true(개발 편의). 인터넷 노출 엔드포인트는 false 권장.
```

`false` 시 `Unhandled` 원격 응답은 고정 문구. 서버 측 `Trace` 기록은 설정과 무관하게 항상 남는다(운영자 관측 보장).

엔진 진단 전부(미처리 예외·디스패치 방화벽 기록 포함)는 `System.Diagnostics.Trace` 로 나간다 — 상용 호스트에서는 `TraceListener` 를 달아 파일·로그 파이프라인으로 연결해야 관측된다(기본 리스너만으로는 헤드리스 서비스에서 사라진다).

## 6. 큐 정책 — 슬로로리스·프레임 폭탄

```csharp
var queue = new MessageQueueOptions
{
    FrameTimeout = TimeSpan.FromSeconds(10),  // 기본 30초 — 첫 바이트 도착 후 프레임 완성 마감(완전 유휴 미적용)
    MaxFrameLength = 1 << 20,                 // 기본 4MB
};
using var client = await RpcClient.ConnectAsync(host, port, key,
    channel => new GameClientHub(h => HubSessionFactory.CreateRudpSession(channel, h, queue)));
```

## 7. 운영 신호 — 포화·백프레셔 관측

```csharp
await using var handle = await GameServerHub.ListenAsync(port, 100, key, factory, onConnected);
int live = handle.ActiveConnectionCount;        // 수락된 peer 수 — 상한 포화 근사 지표
// 수용 직후 끊긴 피어(구독 전 단절)도 즉시 회수되므로 이 값은 실제 생존 peer 수를 따라간다.

hub.Disconnected += () =>
{
    if (hub.LastDisconnectReason == DisconnectReason.FlowControl)
        metrics.BackpressureDisconnects.Increment();   // 수신 미처리 상한 단결 — "서버가 느리다"의 정확한 신호
};
```

## 8. 호출 취소 — 로비 이탈 등

```csharp
using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
int result = await client.MatchMakeAsync(request, cts.Token);
// 취소는 대기만 끊는다: 송신된 요청은 회수 안 됨(서버 구현은 완주), 늦은 응답은 무시, 세션은 재사용 가능.
```

## 9. 호출별 타임아웃 — 혼합 부하 예산 (v2.10.0)
허브 기본 `RpcTimeout`(30s) 하나로 섞인 부하를 다스리면 — 느린 배치 호출에 맞춰 상한을 올리는 순간
나머지 전부의 보호가 약해진다. 호출에만 예산을 건다:

```csharp
[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 42, TimeoutMs = 400)]   // 이 호출만 400ms
int FastProbe();

[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 43, TimeoutMs = 120_000)] // 느린 배치는 2분
async Task<Snapshot> BuildSnapshotAsync();
```

- 미지정(-1)이면 허브 기본 상속 — 기존 계약의 생성 코드는 바이트 단위 불변.
- 런타임 직접 호출은 `RequestRPC(…, TimeSpan? timeout, …)` 오버로드(null=허브 기본).
- `TimeoutMs = 0`·음수는 컴파일 거부(DRPCGEN010), OneWay+TimeoutMs 는 경고(DRPCGEN011 — 대기가 없어 무의미).
- 만료는 `TimeoutException`, 취소와 동일하게 세션을 오염시키지 않는다(뒤늦은 응답 무시·재사용 가능 — §8 참조).

## 10. 그레이스풀 종료 — 드레인 후 Dispose

`RpcListenHandle.Dispose()` 는 즉시 정지한다(진행 중 핸들러를 기다리지 않는다 — 종전 동작 유지).
배포·재시작 중 처리 중인 요청을 끝가지 끝내고 응답까지 보내려면 **옵트인 드레인**을 먼저 돌린다:

```csharp
// 1) 수락 중단 → 2) 보유 허브 드레인(신규 요청 거부, 진행 중 핸들러 완료 대기) → 3) Dispose
bool drained = await handle.DrainAsync(TimeSpan.FromSeconds(10));
if (!drained)
{
    // 예산 초과: 핸들러는 죽이지 않고 계속 실행된다(취소 아님). 필요하면 더 기다리거나 바로 Dispose.
}

handle.Dispose();   // 리스너와 피어 허브 반납 (DrainAsync 는 아무것도 Dispose 하지 않는다)
```

- 드레인 중 도착한 요청은 **거부**된다: non-one-way 는 `Overloaded` 오류 응답, one-way 는 폐기(응답 채널 없음). 피어 연결 자체는 유지된다.
- 드레인은 **단방향 래치**다 — 한 번 시작한 허브는 남은 수명 동안 새 요청을 받지 않는다(허브 = 연결 1개). 두 번째 호출은 남은 작업만 다시 기다린다.
- 타임아웃은 핸들러를 취소하지 않는다 — 응답은 정상 전송된다. 반환값 `false` = 예산 안에 다 끝나지 않았다.
- `RpcListenHandle.DrainAsync` 는 수락만 멈추고(새 채널은 허브 없이 반납) 보유 허브들을 **하나의 예산**으로 동시에 드레인한다. 수락 루프 정지는 DRPC 계층 게이트다 — `RudpListener.Stop()` 이 피어까지 끊어버리기 때문에 전송 계층에는 \"수락만 중지\" 수단이 없다. 따라서 드레인과 동시에 수락된 접속 1건은 다음 `Dispose` 가 정리한다(최선 노력).

## 11. 양방향 중첩 호출 — 슬롯 여유와 핸들러 예산

수신 슬롯(`MaxConcurrentIncoming`)은 **핸들러가 끝날 때까지** 잡혀 있다. 핸들러가 다른 허브로 호출하고 그 핸들러가 다시 이쪽으로
호출하는 양방향 구조에서, 되돌아온 중첩 요청은 **이쪽 슬롯을 하나 더** 요구한다. 상한에 여유가 없으면(상한 1 이거나 실행 중인
핸들러가 상한을 채운 상태) 중첩 요청은 수신 즉시 `gate.WaitAsync(0)` 실패로 **재시도 가능한 `Overloaded`(5)** 로 거절된다 —
교착도, `RpcTimeout` 만료도 아니다. 호출자는 `RpcFaultException`(`ErrorCode = Overloaded`)을 받고, 그 실패는 원래 핸들러의
응답 경로를 타고 첫 호출자에게 전달된다(one-way 중첩 호출은 응답 채널이 없어 폐기된다).

- 상한은 **중첩 깊이 + 동시 호출 수보다 크게** 둔다. 예: 깊이 2 · 동시 호출 4 → `MaxConcurrentIncoming >= 8`. 모자라면 정당한 중첩 호출이 `Overloaded` 로 즉시 거절된다(상한이 그대로면 재시도해도 같은 결과다).
- 중첩 경로(핸들러 안에서 다른 허브로 나가는 호출)에는 **호출별** `TimeoutMs` 를 준다 — 슬롯 거절은 막지 못하고, 상대 핸들러가 느린 경우를 덮는 **핸들러 예산 관리**다(교착 회피 장치가 아니다).
- 슬롯은 `await` 이전에 반납하지 않는다(그러면 상한이 동시 실행이 아니라 동시 진입을 세게 되어 다른 의미가 된다). 재진입 감지도 없다.
- one-way 호출은 응답을 기다리지 않으므로 이 경로의 거절을 관측할 수 없다(수신 측에서 조용히 폐기) — 순서만 중요하면 one-way 로 끊는다.

```csharp
[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 10, TimeoutMs = 2000)]  // 중첩 경로 — 핸들러 예산
int RelayToClient(int value);
```

## 관련

- [[../03-Reference/Public-API|Public-API]] — 노브 전체 표 · [[../03-Reference/Performance|Performance]] — 핫패스 기준선
- [[../01-Overview/Feature-Spec|Feature-Spec]] F2·F6·F7 — 동작 규격
