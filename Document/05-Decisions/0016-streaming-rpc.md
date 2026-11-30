---
project: DS_RPC
type: adr
status: accepted
tags: [adr, streaming, tcp, flow-control, rpc]
updated: 2026-11-30
---

# 0016 — 스트리밍 RPC(양방향): 3.11.0, DS_Communication 스트림 채널 소비 · 기능 비트 뒤에 숨김 · 취소는 리셋 하나

## Status

Accepted (2026-11-30) — 버전 `3.11.0`(마이너, F07a 다운로드 + F07b 업로드). `RpcEndpointOptions.Streams` 를 주지 않은 배포의 와이어·동작·테스트는 3.10.0 과 같다. 이 ADR 은 F07a 가 "업로드 방향과 함께 쓴다"며 미뤄 둔 결정을 양방향에 대해 한 번에 확정한다.

## Context

- 감사 요구(`RPC-F07`): 허브 절차가 **스트림**을 주고받아야 한다. 서버가 요소를 밀어내는 다운로드 방향(F07a)과 클라이언트가 요소를 밀어 넣는 업로드 방향(F07b)이 한 쌍이다.
- 형제 경계: 스트림 전송·다중화·신용 윈도는 DS_Communication **3.2.2** 가 이미 제공한다(`Session.OpenStreamAsync`, `IStreamHandle`, `StreamOptions`, `StreamAbortedException`). DRPC 가 새 흐름제어·새 프레이밍을 만들면 형제 스택과 두 벌의 버퍼링이 생긴다.
- 하드 제약: 기본값에서 와이어·동작·기존 테스트 불변. 마이너 릴리스이므로 공개 시그니처 **파괴 금지**(add-only).
- 표면 충돌: RPC 호출은 요청 → 응답 한 쌍인데 스트림은 **한 방향이 여러 요소**다. 계약 표면(메서드 시그니처)에 스트림을 어떻게 표현하느냐가 결정 지점이었다 — 다운로드는 반환형, 업로드는 **인자**가 자연스러운 자리다.
- 이전 결정과의 정합: 전송은 옵션이다([[0008-tcp-transport-selection|ADR-0008]]) — 스트림도 계약이 아니라 옵션(`Streams`) 뒤에 둔다. 재개는 RUDP 전용([[0007-peer-identity-and-session-resume|ADR-0007]]) — 스트림에는 재개 훅이 없다.

## Decision

1. **버전은 `3.11.0`(마이너)이다.** 새 공개 표면(상수 클래스 2개·옵션 속성 `Streams`·기능 비트 2개·protected 런타임 메서드·생성 스텁 형태)만 추가했고 기존 시그니처는 하나도 바꾸지 않았다.
2. **표면은 시그니처가 정한다.** 반환형이 `IAsyncEnumerable<T>` 면 **다운로드**, 인자가 `IAsyncEnumerable<T>` 면 **업로드**다. 새 애트리뷰트·새 모드를 만들지 않았다 — 계약을 읽는 사람이 방향을 시그니처에서 바로 안다.
3. **한 메서드에 스트림은 하나다.** 업로드 인자를 하나 더 받거나, 업로드 + 다운로드 반환을 같이 두면 "응답은 어느 스트림의 끝인가"라는 규칙이 필요해진다. `DRPCGEN015`/`DRPCGEN016` 이 생성 시점에 거부한다(둘 이상의 `IAsyncEnumerable<T>` 인자, 제네릭 메서드, `OneWay`, `Validation`, 다운로드 반환 + 업로드 인자).
4. **스트림 채널은 DS_Communication 3.2.2 것을 그대로 소비한다.** 요소 하나 = 프레임 하나(`[tag][int32 길이][payload]`), 요소 직렬화는 기존 `RpcPayload`(MessageProtocol), 백프레셔는 채널의 신용 윈도(`InitialWindowBytes`), 상한은 `MaxStreamBytes`/`MaxTotalBytes`/`MaxConcurrentStreams` 다. DRPC 는 자기 버퍼를 두지 않는다 — 요소 하나를 미리 당겨오지 않는다.
5. **와이어 위 신규 메시지는 0개.** 스트림은 세션 위 별도 라우트(`"drpc/stream/1"` 다운로드, `"drpc/upload/1"` 업로드)로 열리고, 요청 헤더·요소·응답·fault 는 모두 그 스트림의 프레임 안에만 있다. 메시지 큐·재전송·순서 보장 코드는 손대지 않았다.
6. **기능 비트 뒤에 숨긴다** (`RpcPeerFeatures.DownloadStreams = 0x8`, `UploadStreams = 0x10`). `Streams` 가 설정된 엔드포인트만 광고하고, 협상 결과는 교집합이다 — 한쪽만 켜면 스트림 없이 동작하고 스트림 호출만 fail-fast 한다. `RpcContract.LocalFeatures`(정적 계약)는 그대로 두고 허브 인스턴스가 광고값을 계산한다 — 정적 상수를 바꾸면 기존 계약 테스트·바이너리가 조용히 다른 의미가 된다.
7. **업로드의 답은 메서드의 평범한 반환값이다.** 요소를 다 쓴 뒤 half-close 하고, 서버는 핸들러가 끝나면 응답 프레임 하나를 쓴다. "스트림에는 응답이 없다"로 두면 업로드 성공/실패를 클라이언트가 알 방법이 스트림 리셋뿐이라 오류 모델이 반쪽이 된다.
8. **서버가 일찍 멈추면 클라이언트 쓰기가 실패한다**(핸들러가 다 읽지 않고 반환 → 런타임이 스트림 abort). 클라이언트가 "다 올렸다"고 믿는 상태를 만들지 않는다.
9. **오류는 fault 프레임 하나로 통일한다** — 핸들러 예외 `Unhandled`(`SendErrorDetails` 면 메시지), 검증 실패 `ValidationFailed`, 게이트 거부(`Overloaded`/`PermissionDenied`/`UnknownMethod`). fault 를 쓴 뒤 **남은 수신을 배수한다** — 클라이언트는 업로드를 끝낸 다음에야 응답을 읽으므로, 먼저 닫으면 답할 수 있는 오류가 쓰기 블록으로 바뀐다.
10. **취소는 리셋 하나로 표현한다.** 클라이언트 `CancellationToken`/열거 중단 → 로컬 abort(리셋) → 서버 열거가 끝난다. 서버 쪽 중단(핸들러 조기 반환·예외) → 리셋 또는 fault → 클라이언트 쓰기 실패. 별도 취소 프레임을 만들지 않았다 — 채널이 이미 리셋을 양방향 종료 신호로 정의한다.

## 제약 (문서화한 것)

| 항목 | 값 | 근거 |
| ---- | -- | ---- |
| 전송 | **TCP 전용** | 스트림은 바이트 스트림 위 다중화다. RUDP 는 datagram 경계라 스트림 채널이 없고, 옵션 단계에서 `NotSupportedException` |
| 재개 | **없음** | 끊긴 스트림은 재개되지 않는다. `SessionResume` 은 메시지 경로 전용이고, 스트림에는 재생할 버퍼가 없다 |
| 흐름제어 | Communication 신용 윈도 | `InitialWindowBytes`(기본 256KB)·`MaxChunkBytes`(64KB). DRPC 노브 없음 |
| 상한 | Communication `StreamOptions` | `MaxStreamBytes`(128MB)·`MaxTotalBytes`(64MB)·`MaxConcurrentStreams`(16). `MaxConcurrentIncoming` 은 스트림에 적용되지 않는다 |
| 라우트 화이트리스트 | `AllowedRoutes` | `null` 이면 전부 허용. 지정 시 `RpcDownloadStream.Route`/`RpcUploadStream.Route` 를 넣어야 한다(빠지면 `RouteRejected`) |
| 협상 | `EnableFeatureNegotiation = true` 필수 | 스트림은 비트 뒤에 있으므로 협상 없는 엔드포인트는 스트림을 켤 수 없다(`InvalidOperationException`) |
| 핸들러 인자 | `IAsyncEnumerable<T>` 하나 | 업로드 요소는 **한 번만** 열거 가능(와이어 순서, 재생 불가) |
| 호출 컨텍스트 | `RpcCallContext` | 업로드 핸들러도 일반 호출과 같은 앰비언트 컨텍스트를 받는다(`CallId`, 취소 토큰) |

## 실패 모드 표

| 상황 | 클라이언트가 보는 것 | 서버가 보는 것 | 와이어 |
| ---- | ------------------- | -------------- | ------ |
| 정상 완료 | 반환값 (`Task<T>`) | 핸들러 정상 종료 | 요소 N프레임 + 응답 1프레임 + half-close |
| 핸들러 예외 | `RpcFaultException(Unhandled)` | 예외는 런타임이 삼킨다(`Trace.TraceError`) | fault 프레임 + 수신 배수 + half-close |
| 검증 훅 실패 | `RpcFaultException(ValidationFailed)` | `DRPCGEN` 이 `Validation`+업로드를 생성 시 거부 | fault 프레임 |
| 핸들러가 일찍 반환 | `RpcFaultException(SessionLost, "…was reset…")` — 쓰기 실패 | 열거 중단 | 리셋 |
| 클라이언트 취소 | `OperationCanceledException` | 열거가 끝난다(`StreamAbortedException` → 종료) | 리셋 |
| 연결 끊김 | `RpcFaultException(SessionLost)` 또는 전송 예외 | 열거 종료 | 전송 EOF/RST |
| 상한 초과(`MaxStreamBytes` 등) | `RpcFaultException(SessionLost)`(리셋 사유 전달) | `StreamAbortedException` | 리셋(`TooLarge`) |
| 라우트 거부 | `RpcFaultException(SessionLost)` | 스트림 열리지 않음 | 리셋(`RouteRejected`) |
| 한쪽만 `Streams` 설정 | `NotSupportedException` (요소 쓰기 전) | 스트림 없음 | 스트림 프레임 0개 |
| 기능 비트 미협상 | 스트림을 열지 않는다 | 수신 라우트에서 `Abort` | 스트림 프레임 0개 |

## Consequences

- 기본값 불변: `Streams` 미설정 빌드는 3.10.0 과 같은 바이트·같은 동작이고, 기존 테스트가 그대로 통과한다(3.11.0 실측 363건 중 스트림 신규 19건).
- 스트림 방향마다 런타임 경로가 하나씩 늘었지만, 게이트 순서(드레이닝 → 수신 테이블 → 신원 → 권한 → 메서드)와 오류 모델은 메시지 경로와 동일한 코드를 재사용한다 — 세 번째 방향이 생겨도 같은 자리에 붙는다.
- 한계(명시): ①TCP 전용·재개 없음, ②동시 스트림 상한은 Communication 설정, ③업로드 인자는 메서드당 하나, ④핸들러가 스트림 쓰기에서 대기하지 않고 다른 `await` 에 매달려 있으면 취소 관측이 그 시점까지 늦어진다, ⑤스트림 경로의 할당·지연은 벤치마크하지 않았다(기존 벤치마크는 메시지 경로).
- 되돌림: `Streams` 를 지우면 스트림 비트가 광고되지 않고 스트림 라우트는 한 번도 쓰이지 않는다 — 3.10.0 동작. 생성기 쪽은 업로드 분기(`method.IsUploadStream`)를 없애면 스트림 테스트가 컴파일 실패한다(되돌림 프로브).
- 관련 문서: [[../01-Overview/Feature-Spec|Feature-Spec]] §3.11–§3.12, [[../03-Reference/Public-API|Public-API]] "스트림", [[../_meta/Changelog|Changelog]] 3.11.0.
