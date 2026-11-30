---
project: DS_RPC
type: context
status: stable
tags: [ai, context]
updated: 2026-11-29
---

# CONTEXT — 에이전트 진입점

재구축 중인 DS_RPC 저장소. 작업 시작 시 이 문서를 먼저 읽는다.

## 현 상태 (2026-11-29)

- **재구축 F1–F9·F11·F12·F13·F14 구현 완료 + F09(TCP 전송 선택).** `Source/` 5개 패키지(Attribute·Shared·CodeGenerator·Client·Server), `Sandbox/` 3개, `Test/` 3계층(**341개 통과 — 106 생성기·151 Shared·84 E2E**) + 벤치마크 1(DRPC.Benchmarks, [[../03-Reference/Performance|Performance]] 기준선).
- 형제 스택은 **NuGet 안정판만** 참조한다(`MessageProtocol` **3.6.0**(2026-11-30 채택 — L 라운드 3a; 직전 3.2.2 는 2026-11-28 채택 — RPC-ARCH-001; 직전 3.2.1 은 2026-09-22 채택 — v3.6.0 형제 채택, 빌드·144 테스트·RUDP 와이어 E2E 호환 확인), `Communication.Network.RUDP.*`·`Communication.Network.TCP.*`·`Communication.Shared` **3.2.2**(2026-11-30 채택 — L 라운드 3a; 직전 2.9.0 은 2026-11-29 채택 — 라운드 2 F10 이 `Communication.Shared.Reconnect.ReconnectPolicy` 를 소비; 직전 2.8.0 은 2026-11-28 채택 — RPC-ARCH-001 핀 상향, 그 전 2.7.1 은 2026-09-22 채택 — 2.7.0 패치) — 이력: MP 3.1.0(KI-43 충돌 판정 게이트 완결·`MessageProtocol` 단일 설치로 CodeGenerator nuspec 의존성 전파), Comm 2.7.0(RUDP TLS TargetHost 이름 전용 매칭 옵트인 전환[`RpcEndpointOptions.TlsAllowNameOnlyCertificateMatch` 신설, fail-closed·옵트인 시 만료 인증서 거부] + 2.6.0 DTLS 송신 풀링·세마포어 폐기·폴링 백오프·TCP null-host 검증 통일 포함) — CRC32c 무결성·흐름제어·프레임 상한·ConnectTimeout·끊김 래치 재생 + **DTLS 1.2 패킷 암호화(F13)** 포함) — 형제 저장소 프로젝트 참조·하드 경로 없음.
- **감사 라운드 1 완료(2026-11-28, `audit/round1`)**: RPC-ARCH-001 핀 상향(MP 3.2.2·Comm 2.8.0)과 평문 기본 경로 옵션(`RpcEndpointOptions.AllowInsecurePlaintextDefaults`, 기본 true = 기존 동작), Release 경고 6→0. 상세는 [[../_meta/Changelog|Changelog]].
- **감사 라운드 2 완료(2026-11-29, `feature/round2`)** — F04 피어 계약·기능 협상(hello/ack id 3·4, `RpcContract` — **옵트인**: `RpcEndpointOptions.EnableFeatureNegotiation` 기본 `false` 라 기본값에서는 hello 를 한 번도 보내지 않아 3.7.0 피어와 혼용 배포가 안전하다. 수신한 hello 에는 옵션과 무관하게 ack), F02 취소·데드라인 예산 전파(V2 요청 id 5·취소 id 6·`RpcCallContext`), F01 관측성(`Meter("DRPC")`·`ActivitySource("DRPC")`), F10 다중 엔드포인트·재접속 정책, F11 수신자 필터 훅(`RpcEndpointOptions.ReceiverFilter` — UniNet 관심도 연동 예정). 전부 add-only 공개 표면이고, **기본값 경로**의 기존 와이어 레이아웃은 불변이다(협상·V2·cancel 은 옵트인/협상 성립 시에만). 이름표·태그·카디널리티 상한은 [[../03-Reference/Observability|Observability]], 옵션 사용법은 [[../03-Reference/Configuration|Configuration]], 커밋·게이트는 [[../_meta/Changelog|Changelog]].
- **L 라운드 1 완료(2026-11-29, `feature/l1`)** — F06 피어 신원(앱 신원 핸드셰이크: 새 기능 비트 `PeerIdentity`(0x4)·신규 메시지 id 7·8, `RpcEndpointOptions.PeerIdentity` 와 서버 허용 목록 `AllowedPeerIds`/`AllowedPeerRoles`, 거부 시 ack 사유를 flush 한 뒤 연결 종료) + F08 세션 재개(`RpcEndpointOptions.SessionResume` 옵트인, 기본은 비멱등 `SessionLost`(9) 종결·`ResendIdempotent` 는 `IsIdempotent` 델리게이트 기준 재전송, 재연결은 COM `ReconnectingConnector` 소비·같은 허브가 `ReattachSession` 으로 새 세션에 재부착). **버전 `3.9.0`**(순수 추가, [[../05-Decisions/0007-peer-identity-and-session-resume|ADR-0007]]) — 옵션 미사용 시 3.8.3 과 동일 바이트, 전송 계층 인증은 COM 소관(lift-down). 전체 옵션·새 표면은 [[../03-Reference/Configuration|Configuration]]·[[../03-Reference/Public-API|Public-API]].
- **L 라운드 3a 완료(2026-11-30, `feature/l3`)** — F09 TCP 전송 선택: `RpcEndpointOptions.Transport`(`RpcTransport.Rudp` 기본·`Tcp`)와 `TcpTls`(`TcpTlsOptions` 그대로 재사용), 전송별 옵션 번들(`ToTransportOptions()`/`ToTcpTransportOptions()` 교차 사용 시 `InvalidOperationException`), `HubSessionFactory.CreateTcpSession`·`CreateTcpTransportOptions`, 수동 조립용 `RpcClient.ConnectTcpAsync`/`RpcHost.ListenTcpAsync`(`Func<IByteChannel,THub>`), 생성 스텁의 3줄 전송 분기. RUDP 전용 설정(`EnableCrc32c`·`DisconnectTimeoutMs`·`SessionResume`·DTLS 클러스터·`AllowInsecurePlaintextDefaults=false`)은 TCP 에서 `NotSupportedException`, `ConnectionKey` 만 문서화된 무시 항목. **버전 `3.10.0`**(순수 추가, [[../05-Decisions/0008-tcp-transport-selection|ADR-0008]]) — 기본값 배포는 3.9.0 과 동일 와이어·동작(기존 330 테스트 유지, +11 TCP 테스트).
- **L 라운드 3b 완료(2026-11-30, `feature/l3`)** — F07a **서버→클라이언트 다운로드 스트림** + F07b **클라이언트→서버 업로드 스트림**(같은 `3.11.0`): 핸들러 반환형이 `IAsyncEnumerable<T>` 면 다운로드(`IAsyncEnumerable<T> {Name}Async(...)` → 서버 `{Name}_Streamed` 를 `PublishStreamHandlers` 로 등록), **인자**가 `IAsyncEnumerable<T>` 면 업로드(`Task {Name}Async(..., CancellationToken = default)` → 서버 `{Name}_Uploaded` 를 `PublishUploadHandlers` 로 등록), 둘 다 `__actions` 미포함. `RpcEndpointOptions.Streams`(`StreamOptions` 그대로)·`HubSessionFactory.CreateQueueOptions`·기능 비트 `DownloadStreams`(0x8)/`UploadStreams`(0x10)·`HubBase.LocalFeatures`·`DRPCGEN015`/`DRPCGEN016`. **양 끝 옵트인 + `EnableFeatureNegotiation` + TCP 전용**(RUDP 는 `NotSupportedException`, 협상 없이 `Streams` 면 `InvalidOperationException`), 신규 와이어 메시지 0개 — DS_Communication 3.2.2 스트림 채널(신용 윈도·취소 시 크레딧 반환·리셋)을 그대로 소비한다. 업로드는 메서드의 반환값이 응답이고(끝나면 응답 프레임 하나), 서버가 일찍 멈추면 클라 쓰기가 실패하며, 오류 fault 는 수신을 배수한 뒤 닫아 클라가 쓰기를 끝내고 읽는다. **버전 `3.11.0`**(순수 추가) — 기본값 배포는 3.10.0 과 동일 와이어·동작(기존 341 테스트 유지, +19 스트림 E2E·+6 생성기). 결정은 [[../05-Decisions/0016-streaming-rpc|ADR-0016]], 표면은 [[../03-Reference/Public-API|Public-API]], 제약은 [[../01-Overview/Feature-Spec|Feature-Spec]] §3.11–§3.12.
- **L 라운드 6 수정(2026-12-01, `feature/l4`)** — `RPC-ROB-003`: `HubBase.DrainAsync` 가 진행 중인 다운로드/업로드 스트림을 in-flight 로 세지 않아, 성공으로 보고된 드레인 직후의 `Dispose()` 가 스트림을 중간에서 자르던 결함을 고쳤다. 스트림 서빙 진입에서 카운터를 올리고 기존 최종 `finally` 에서 내리며, 회귀 2건(다운로드 완주 대기·업로드 진행 중 즉시 `true` 아님)과 되돌림 프로브로 고정했다. **버전 `3.11.2`**(패치, 380 테스트), 게이트·증거는 [[../_meta/Changelog|Changelog]]·`.crew/audit/lfeat/RPC_fix4_report.md`.
- **번호 충돌 주의**: 감사 라운드 항목 번호(`F01`·`F02`·`F04`·`F10`·`F11`)는 **라운드 라벨**이며 [[../01-Overview/Feature-Spec|Feature-Spec]] 로드맵의 `F…` 번호와 무관하다(예: 로드맵 F10 = TemplateSource — 여전히 미구현).
- **감사 라운드 4 수렴 수정(2026-11-29, `audit/round4`)** — 수정 대상 2건만: `RPC-SEC-002` 수신 예산을 `int.MaxValue` ms 로 **포화**(와이어 데드라인 무상한 + `CancelAfter` 상한 49.7일 때문에 정상 60일 예산·`long.MaxValue` 데드라인이 `Unhandled` 오류로 죽었다; 포화는 만료와 구분되어 조기 `Timeout` 오분류 없음) + `RPC-ARCH-022` 수신 계기 게이트를 **호출 시작 시점 스냅샷**(`RpcMetrics.Enabled`·`ActiveGaugeEnabled`)으로 고정(트레이스 전용 수집기나 호출 도중 붙은 메트릭 수집기가 시작 없는 완료·가동시간 규모 duration·음수 `rpc.calls.active` 를 보던 경로). 기록 전용 항목(ARCH-023~026·PERF-004·ARCH-018·ARCH-019)은 미수정. 근거·게이트는 [[../_meta/Changelog|Changelog]].
- 저장소 루트 솔루션은 `DRPC.slnx`.
- `IHubBase` DIM(`NotifyDisconnected(reason, DisconnectReason)`)은 **Unity 6 IL2CPP 실기에서 동작 확인** — 추상 선언 전환 불필요, 근거·한계·재검증 트리거는 [[../03-Reference/IL2CPP-Verification|IL2CPP-Verification]].
- 빌드·테스트는 **`-c Release`** 를 쓴다. `Debug` 는 언어 서버가 생성기 DLL 을 점유해 복사가 실패할 수 있다([[../06-Troubleshooting/Known-Issues|Known-Issues]]).
- 구현 범위·수용 기준의 권위 문서는 [[../01-Overview/Feature-Spec|Feature-Spec]](F12 제네릭 프로시저·F13 패킷 암호화 포함). 설계 결정은 [[../05-Decisions/0001-hub-naming-and-version-2|ADR-0001]], [[../05-Decisions/0002-async-only-delivery-and-payload|ADR-0002]], [[../05-Decisions/0003-dtls-delegation-and-flat-options|ADR-0003]], [[../05-Decisions/0006-timeout-scan-per-hub-timer|ADR-0006]](타임아웃 스캔 타이머 유지). 상용 투입 런북은 [[../04-Guides/Production-Hardening|Production-Hardening]].
- 미구현: F10 TemplateSource. (릴리스: … → `v2.11.0`(패킷 암호화 F13 + Comm 2.5.0·MP 2.3.9 채택, minor) → `v2.12.0`(구현 전 검증 게이트 F14, minor) → `v2.13.0`(생성 허브 `RpcEndpointOptions` 오버로드 — 옵션 사용 시에도 간단 경로, minor) → `v3.0.0`(MP 3.0.0 채택 대응 **major** — 계약 코드가 `[Message(MessageKind, id, category)]` 신문법 필요, 2026-09-11) — 5개 패키지 NuGet 게시 확인. 이후 2026-09-11 **Comm 2.5.1 채택(패치, API 무변화)** → `v3.1.0`(암시 MethodId 이름 해시 — 선언 순서 폴백 폐기·재배치에도 와이어 id 안정·DRPCGEN004 폐기, minor, 2026-09-11) → `v3.2.0`(상용 하드닝 — 디스패치 방화벽·유휴 타이머 주차(무제한 잔여 포함)·조기 단절 피어 회수·유효 예산 보고·volatile RpcTimeout, 가산 API `HubBase.IsDisconnected`·protected `ProcessRequestAsync`, minor, 2026-09-13) — 5개 패키지 NuGet 게시 확인(워크플로 1m27s 성공) → `v3.3.0`(형제 채택 — Comm 2.6.0·2.7.0·MP 3.1.0, `TlsAllowNameOnlyCertificateMatch` 옵트인 플래그 신설·옵트인 미설정 거부 회귀 테스트, minor, 2026-09-14) → `v3.4.0`(선언부 타입 게이트 — DRPCGEN003 허브 없이 계약 어셈블리에서 발동·`[Message]` 표시 속성 필수 엄격 규칙·검증 실패 스켈레톤 배출, minor, 2026-09-14) → `v3.5.0`(유니티 메인라인 통합 — 생성기 Roslyn 참조 기본 4.14.0→4.3.0 전환으로 Unity 6 에서 nuget.org 패키지 직접 소비·`-unity` 이중 라인 폐지, minor, 2026-09-14) → `v3.5.1`(주석 영어화 — 활성 코드 52개 .cs 주석 영어화·공개 API XML doc 전수 61곳·한글 예외 메시지 영어화. 런타임 API·와이어 무변화, review-until-clean 2라운드 통과, patch, 2026-09-22) — 5개 패키지 NuGet 게시 확인(워크플로 1m25s 성공) → `v3.6.0`(형제 채택 — MP 3.2.1·Comm 2.7.1, 빌드·144 테스트·RUDP 와이어 E2E 호환 확인, 마이그레이션 불필요, minor, 2026-09-22) — 5개 패키지 NuGet 게시 확인(워크플로 1m33s 성공) → `v3.7.0`(Round 1 감사 개선 — 7개 결함 수정·Release 경고 6→0·MP 3.2.2/Comm 2.8.0 핀 채택·`AllowInsecurePlaintextDefaults` 옵트인, add-only 공개 표면, minor, 2026-11-29) — 5개 패키지 NuGet 게시 → `v3.8.0`(Round 2 기능 — F04 협상 옵트인(`EnableFeatureNegotiation` 기본 false)·F02 취소/예산·F01 관측성·F10 다중 엔드포인트·F11 수신자 필터, MP 3.3.0·Comm 2.9.0 핀 채택, add-only, minor, 2026-11-29) — 5개 패키지 NuGet 게시 → `v3.9.0`(L 라운드 1 — F06 피어 신원·F08 세션 재개, add-only·순수 추가 와이어, minor, 2026-11-29, **미게시** — `feature/l1`) → `v3.10.0`(L 라운드 3a — F09 TCP 전송 선택: `RpcTransport.Rudp|Tcp` 옵션·전송별 번들·`CreateTcpSession`·`ConnectTcpAsync`/`ListenTcpAsync`·생성 스텁 3줄 분기, MP 3.6.0·Comm 3.2.2 핀 채택, add-only, minor, 2026-11-30, **미게시** — `feature/l3`))
- 레거시 코드·문서는 `Legacy/` 아카이브. 동작 근거가 필요하면 레거시를 참고하되 **구현 대상은 Feature-Spec** 이다.

```powershell
dotnet build DRPC.slnx -c Release
dotnet test  DRPC.slnx -c Release
dotnet run --no-build -c Release --project Sandbox/Sandbox.Server   # + Client 별도 창
```

## 규칙

1. `Source/`, `Test/`, `Sandbox/`, `TemplateSource/` 변경 시 같은 턴에 `Document/` 갱신.
2. 문서 작성 규약은 [[../00-AI/CONVENTIONS|CONVENTIONS]].
3. 레거시 문서 링크는 **상대 경로 + 별칭** 형식만 사용(단축 링크는 Legacy/Document와 파일명 충돌로 Ambiguous).

## 관련

- [[../00-AI/CONVENTIONS|CONVENTIONS]]
- [[../01-Overview/Home|Home]]
