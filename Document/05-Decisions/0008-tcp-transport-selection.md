---
project: DS_RPC
type: adr
status: accepted
tags: [adr, transport, tcp, tls]
updated: 2026-11-30
---

# 0008 — 전송 선택(RUDP·TCP): 3.10.0, 순수 추가 · 전송은 옵션 · 설정은 조용히 버리지 않는다

## Status

Accepted (2026-11-30) — 버전 `3.10.0`(마이너). `Transport` 를 주지 않은 배포의 와이어·동작·테스트는 3.9.0 과 같다.

## Context

- 감사 요구(`RPC-F09`): RPC 가 RUDP 외에 **TCP 위에서도** 동작해야 한다. TCP 구현은 형제 스택 DS_Communication 3.2.2 가 이미 제공한다(`TcpConnector`/`TcpListener`/`TcpSession`, TLS 1.2/1.3, 길이 접두사 프레이밍, keep-alive) — DRPC 는 소켓을 직접 만들지 않는다(형제 경계 유지, [[../01-Overview/Feature-Spec|Feature-Spec]] 원칙 3).
- 하드 제약: 기본값에서 와이어·동작·기존 330 테스트 불변. 마이너 릴리스이므로 공개 시그니처 **파괴 금지**.
- 표면 충돌: DRPC 의 허브 팩토리는 `Func<IMessageChannel, THub>`(RUDP 채널)인데 TCP 채널은 `IByteChannel` 이고 두 인터페이스는 **상속 관계가 없다**(Communication 이 공유하는 것은 `MessagePipeline`·`ISession` 뿐). 생성 스텁은 컴파일 시점에 하나의 진입점을 호출해야 하는데 런타임에 전송이 정해진다.
- 이전 결정의 무게중심: DTLS 는 "구현하지 않고 위임한다"([[0003-dtls-delegation-and-flat-options|ADR-0003]]), 인증서 회전·전송 인증은 COM 소관([[0007-peer-identity-and-session-resume|ADR-0007]]). TCP 도 같은 원칙을 따른다.

## Decision

1. **버전은 `3.10.0`(마이너)이다.** 새 공개 표면(enum·옵션 속성·메서드 4개)만 추가했고 기존 시그니처는 하나도 바꾸지 않았다. RUDP 경로의 와이어·기본값·관측 이름은 그대로다.
2. **전송은 계약이 아니라 옵션이다**(`RpcEndpointOptions.Transport`, `Rudp = 0` 기본). 계약(`[RemoteProcedure]`·허브 타입)에 전송을 넣으면 같은 계약을 두 전송으로 서비스할 수 없고 생성기 출력도 갈라진다. 옵션이면 배포 설정 한 줄로 바뀐다.
3. **전송별 위임 타입은 스텁이 흡수한다.** 생성 스텁의 옵션 오버로드는 `options.Transport == RpcTransport.Tcp ? ConnectTcpAsync(... tcpChannel => new Hub(h => CreateTcpSession(tcpChannel, h))) : ConnectWithOptionsAsync(... channel => new Hub(h => CreateRudpSession(channel, h)))` 3줄로 분기한다. 대안이었던 ①공개 팩토리 타입 변경(`Func<IMessageChannel,THub>` → 중립 타입)은 **소스 파괴**라 채택하지 않았고, ②DRPC 전용 채널 추상화 신설은 어댑터·타입만 늘리고 얻는 것이 없어 채택하지 않았다. 전송별 진입점(`ConnectTcpAsync`/`ListenTcpAsync`)은 **가산**이므로 수동 배선 코드도 계속 컴파일된다.
4. **허브는 전송을 모른다.** `HubBase` 는 `ISession` 만 받고, 세션 팩토리(`CreateRudpSession`/`CreateTcpSession`)만 전송별 채널 타입을 안다. 라우팅·오류 모델·관측·협상 코드가 한 벌로 유지되는 근거이며, TCP 지원이 "새 경로"가 아니라 "새 세션"이 되는 이유다.
5. **옵션 번들은 전송별로 분리하고, 교차 호출은 예외다.** `ToTransportOptions()`(RUDP)는 TCP 에서, `ToTcpTransportOptions()`(TCP)는 RUDP 에서 `InvalidOperationException` 을 던진다. 한쪽 설정을 다른 전송이 조용히 재해석하면 디버깅 불가능한 반쪽 설정이 생긴다.
6. **RUDP 전용 설정은 TCP 에서 조용히 무시하지 않고 `NotSupportedException` 이다.** 대상: `EnableCrc32c`(TCP 는 체크섬이 있다), `DisconnectTimeoutMs`(끊김은 EOF/RST·keep-alive 가 판정), `SessionResume`(스트림에는 재개 훅이 없다), DTLS 클러스터(`ServerCertificate`/`TlsTargetHost`/`TlsCertificateValidation`/`TlsAllowNameOnlyCertificateMatch` — TLS 는 `TcpTls` 하나로 통일), `AllowInsecurePlaintextDefaults = false`(TCP 리스너에는 그 가드가 없다). 배포자가 보안·타임아웃을 걸었다고 믿는데 실제로는 안 걸리는 상태가 가장 위험하므로, 예외로 알린다.
7. **`ConnectionKey` 만은 받아들이고 무시한다(문서화).** datagram 키는 TCP 개념이 아니고, RUDP 와 같은 설정 객체를 공유하는 배포가 전송만 바꿔 기동되는 편이 낫다. "무시되는 유일한 설정"임을 공개 문서 표에 적는다.
8. **TLS 는 `TcpTlsOptions` 를 그대로 재사용한다**(`RpcEndpointOptions.TcpTls`). DRPC 는 자체 TLS 노브를 만들지 않고, `CreateTcpTransportOptions` 가 `ConnectTimeoutMs`/`MaxConnections`/`TcpTls` 만 옮겨 담는다. 핸드셰이크가 실패한 연결은 `TcpListener.Accepted` 에 도달하지 않으므로 **허브가 되지 않고** 게이지에도 잡히지 않는다(COM 계약).
9. **연결 상한 매핑**: DRPC `MaxConnections = 0`(무제한) 은 RUDP 에 `int.MaxValue`, TCP 에 `null` 로 간다 — COM 이 `0` 을 거부하기 때문이다. 의미(무제한)는 유지된다.
10. **혼용은 fail-closed.** TCP 클라이언트가 RUDP 리스너에 붙으면 시도 소진 후 `InvalidOperationException` 이다. 전송 협상·자동 폴백은 만들지 않았다(설정 실수를 조용히 다른 전송으로 덮지 않는다).

## Consequences

- 기본값 불변: `Transport` 미지정 빌드는 3.9.0 과 같은 바이트·같은 동작이고 기존 330 테스트가 그대로 통과한다. 생성 스텁의 RUDP 분기는 종전 문자열 그대로라 `RpcHubGeneratorTests` 2건이 계속 고정한다.
- 전송별 계약 차이를 문서화해야 한다(순서 보장, 재개 없음, 연결당 스트림 1개, keep-alive 는 COM 기본값 재사용) — 소비자가 모드·재개 옵션을 그대로 재사용하면 조용히 다른 의미가 되기 때문이다. 상세 표는 [[../01-Overview/Feature-Spec|Feature-Spec]] §3.10.
- 복구·관측 코드는 전송 불가지론을 유지한다. 재개가 없는 TCP 에서는 해당 옵션이 예외로 막히므로 "재개를 켰는데 동작하지 않는" 상태가 생기지 않는다.
- 한계: TCP 경로는 **추가 할당·지연 특성을 측정하지 않았다**(벤치마크는 RUDP 경로). 스트림 다중화·재개·전송 인증서 회전은 범위 밖이며 필요하면 COM 표면을 소비해 확장한다.
- 되돌림 가능: `Transport` 를 지우면(또는 RUDP 기본값을 유지하면) 동작은 3.9.0 이다. TCP 진입점은 호출되지 않는 한 비용이 없다.
