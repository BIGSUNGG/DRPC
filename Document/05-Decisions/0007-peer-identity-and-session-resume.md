---
project: DS_RPC
type: adr
status: accepted
tags: [adr, security, session, wire-format]
updated: 2026-11-29
---

# 0007 — 피어 신원(F06)·세션 재개(F08): 3.9.0, 순수 추가 와이어

## Status

Accepted (2026-11-29) — 버전 `3.9.0`(마이너). 기존 와이어/기본 동작 변경 0, 신규 표면은 전부 옵트인.

## Context

- F06 요구: 연결 시 애플리케이션 신원(피어 ID·역할)을 교환하는 **옵트인** 핸드셰이크, 서버 측 허용 목록 검증, 실패 시 **명확한 거부 사유**와 연결 종료. 전송 계층 인증(mTLS·인증서 회전, COM-F07)은 DS_Communication 소관이므로 RPC 는 소비만 하고 중복 구현하지 않는다(lift-down 규칙).
- F08 요구: 끊김 후 재연결 시 진행 중 호출 정책 두 가지 — (a) 멱등 호출 재전송, (b) 비멱등 호출은 `SessionLost` 로 종결. **기본값 (b)**. 재연결 자체는 COM `ReconnectingConnector`/`ReconnectPolicy` 를 소비한다.
- 하드 제약: 옵션을 쓰지 않으면 3.8.3 과 **동일 바이트**. 3.8.3 피어와 공존해야 하고(`Sandbox/mixed-version-check.sh` 가 v3.7.0 양방향을 검사), 할당 예산 게이트(`--filter AllocationBudget`)도 그대로 통과해야 한다.
- 참고한 기존 계약: hello/ack(id 3·4)은 `EnableFeatureNegotiation` 옵트인이고 교집합 비트로 기능을 활성화한다([[0006-timeout-scan-per-hub-timer|ADR-0006]] 이전 라운드의 F04 결정). `RpcEndpointOptions.ReceiverFilter` 는 "계약(인터페이스)을 건드리지 않고 옵션 델리게이트로 정책을 넣는" 선례다.

## Decision

1. **버전은 `3.9.0`(마이너)이다. `4.0.0` 이 아니다.** 이번 변경은 전부 추가다 — 새 메시지 id 7·8, 새 기능 비트 `PeerIdentity`(0x4), 새 오류 코드 `SessionLost`(9, 클라이언트 전용·와이어 미전송), 새 옵션 객체 2개. 기존 메시지 레이아웃·기본값·미협상 경로는 한 바이트도 바뀌지 않았고, 기본값에서 관측되는 동작도 3.8.3 과 같다(회귀 테스트가 양방향으로 고정). 파괴적 변경이 없으므로 메이저 범프 근거가 없다.
2. **hello 메시지를 확장하지 않고 신규 메시지 id 7·8 을 쓴다.** `RpcPeerHelloMessage` 에 신원 필드를 더하면 3.7/3.8 피어의 역직렬화가 깨져 세션이 끊긴다. 반면 모르는 id 는 **그 비트를 광고한 피어에게만** 보내므로, 광고하지 않은 피어는 그 메시지를 영원히 받지 않는다. 이 비대칭이 3.8.3 공존의 근거다.
3. **신원 교환은 `PeerIdentity` 비트 교집합에서만 일어난다.** 광고하지 않은 피어에게는 프레임이 나가지 않고, 비트 없이 신원 프레임이 도착하면 `"An identity message arrived outside the negotiated feature set."` 로 거부한다(위조·주입 시도 차단).
4. **서버 측 검증은 옵션의 허용 목록으로 한다.** `RpcPeerIdentityOptions.AllowedPeerIds`/`AllowedPeerRoles` 는 ordinal(대소문자 구분) 일치, 하나라도 설정되면 검증이 **필수**가 된다(목록을 걸었는데 통과시키는 무의미한 설정 방지). 거부 시 `RpcPeerIdentityAckMessage(false, 사유)` 를 **flush 한 뒤** 연결을 끊는다 — 사유가 와이어에 남아야 호출자가 "왜 거부됐는지" 본다. 검증 전 세션의 수신 호출은 `PermissionDenied`(6) 로 거부한다(`PermissionDenied` 재사용 — 새 코드를 만들지 않는다).
5. **멱등 판정은 옵션 델리게이트다(`Func<string hubTypeName, int methodId, bool>`).** 계약 속성(`[RemoteProcedure(Idempotent = true)]`)을 새로 만들면 생성기·스텁·문서·기존 계약이 전부 흔들린다. `ReceiverFilter` 선례를 따르면 계약 변경 0 으로 같은 정책을 표현할 수 있고, 기존 계약도 옵션 한 줄로 재개 대상이 된다.
6. **`SessionLost`(9) 는 클라이언트 측 오류 코드다.** 재개 실패·재개 포기·비멱등 호출 종결은 `RpcFaultException(callId, SessionLost, 사유)` 로 관찰된다. 와이어로는 전송되지 않는다(피어는 이미 사라졌다). 일반 끊김은 지금까지처럼 `InvalidOperationException` — 재개를 켠 허브에서만 `SessionLost` 가 나온다.
7. **재개는 같은 허브 인스턴스가 새 세션에 다시 붙는 방식이다(`ReattachSession(ISession)`).** 호출자는 `ConnectAsync` 가 돌려준 허브 참조를 계속 쥐고 있으므로, 허브를 갈아치우면 그 참조가 죽는다. 세션은 교체되지만 허브·핸들러 등록·`PeerFeatures` 는 새 연결에서 다시 협상된다(계약·신원은 연결 단위이므로 상속하지 않는다).
8. **재연결 구현은 COM 을 소비한다.** `RpcSessionResumeDriver` 는 `ReconnectingConnector<OwnedChannel>` + `ReconnectPolicy` 로 다시 dial 하고, RPC 는 **호출 단위 정책**(재전송/`SessionLost`)만 소유한다. 인증서 회전·전송 인증은 COM-F07 이 제공하면 그대로 얻게 된다 — 이번 웨이브에서 COM 변경 없음, 추가 요구도 없음.
9. **기본값은 (b) 비멱등 실패다.** `RpcEndpointOptions.SessionResume = null` 이면 재개 자체가 꺼지고, 옵션을 켜도 `Mode = FailNonIdempotent` 가 기본이라 명시적으로 `IsIdempotent` 를 주지 않는 한 어떤 호출도 재전송되지 않는다. 이중 실행 위험이 기본값이 되지 않게 하는 것이 이 결정의 핵심이다.
10. **예산은 호출에 속한다.** 재개 후 남은 데드라인은 최초 요청 시점 기준으로 다시 계산되고, 끊긴 동안 만료된 호출은 재전송 대신 `TimeoutException` 으로 끝난다(끊김 시간이 예산을 되돌려주지 않는다).

## Consequences

- 3.7/3.8 피어와의 공존: 옵션 미사용 시 와이어 불변(`mixed-version-check.sh` PASS). 신원을 **필수**로 켠 서버는 신원 비트를 광고하지 않는 구버전 피어를 거부한다 — 의도된 동작이며 문서에 명시했다. 단계적 배포는 "서버는 허용만, 클라이언트부터 신원 송신" 순서를 권장한다.
- 할당: 재개를 켜지 않은 허브는 `_resendInfo` 가 `null` 이라 요청 경로에 추가 할당이 없다(`RequestRPC` 의 한 줄 `if` 뿐). 예산 게이트 6건이 무변경으로 통과한다.
- 재개 중에는 `Disconnected` 가 즉시 발생하지 않는다(포기·성공 시점에만). 이 변화는 재개를 켠 허브에만 적용되고, 그 사실은 `IsSessionResumeEnabled`/`SessionLost` 로 관찰 가능하다.
- 신원은 **애플리케이션 신원**일 뿐 전송 인증이 아니다. 암호학적 신원 보장이 필요하면 DTLS(`TlsCertificateValidation`)와 COM 인증을 함께 켜야 한다 — 문서에 명시.
- 표면 증가: 공개 타입 2개(`RpcPeerIdentityOptions`, `RpcSessionResumeOptions`), 공개 옵션 속성 2개, `HubBase` 공개 멤버 5개(`PeerId`, `PeerRole`, `PeerIdentityRejectionReason`, `IsPeerIdentityVerified`, `IsSessionResumeEnabled`), 이벤트 1개(`SessionLost`), 메서드 3개(`ReattachSession`, `AbandonSessionResume`, `AttachSessionResumeDriver`). 버전 표기·문서(Public-API·Configuration·Feature-Spec·README·SKILL)에 반영했다.
