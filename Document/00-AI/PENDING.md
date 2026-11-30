---
project: DS_RPC
type: context
status: stable
tags: [ai, pending]
updated: 2026-09-08
---

# PENDING — 보류 사항 기록

사용자 판단이 필요한 사안이나 해결되지 않은 블로커를 기록한다. 해결되면 해당 줄을 지운다.

## [해결] TCP 전송 지원 여부 — 형제 제안 P1 (2026-09-09 → 2026-11-30)

- **무엇**: 형제 DS_Communication `Document/01-Overview/Proposals-Upstream.md` P1 — DS_RPC가 TCP 전송(\+TLS, `TcpTlsOptions`)을 노출할 것인지.
- **결정**: **채택 — 3.10.0**(L 라운드 3a, 감사 `RPC-F09`). `RpcEndpointOptions.Transport`(`RpcTransport.Rudp` 기본·`Tcp`)로 선택하고, TCP 는 DS_Communication 3.2.2 의 `TcpConnector`/`TcpListener`/`TcpSession` 위에서 **같은 허브·스텁**을 돌린다. TLS 는 `TcpTls`(`TcpTlsOptions` 그대로 재사용). 기본값 배포는 무변경(와이어·동작·기존 330 테스트).
- **계약 차이**: TCP 는 순서 보장·연결당 스트림 1개·세션 재개 없음. RUDP 전용 설정(`EnableCrc32c`·`DisconnectTimeoutMs`·`SessionResume`·DTLS 클러스터·`AllowInsecurePlaintextDefaults=false`)은 TCP 에서 `NotSupportedException`, `ConnectionKey` 만 문서화된 무시 항목.
- **근거·표면**: [[../05-Decisions/0008-tcp-transport-selection|ADR-0008]], [[../03-Reference/Public-API|Public-API]] §전송 선택, [[../03-Reference/Configuration|Configuration]] §전송 선택, [[../01-Overview/Feature-Spec|Feature-Spec]] §3.10.
- **남은 것**: 형제 ADR-0008(TLS·Schannel 주의사항)의 mTLS·인증서 회전은 여전히 DS_Communication 소관 — DRPC 는 그 표면을 다시 노출하지 않는다.

## [후보] 운영 신호 소비 — 형제 제안 P4 (2026-09-09)

- ~~**무엇**: `ActiveConnectionCount`(TCP·RUDP)·`DisconnectReason.FlowControl` 노출해 앱이 백프레셔·포화 지표로 쓰게 한다.~~
- **채택 완료 (2026-09-09, v2.9.0)**: `RpcListenHandle.ActiveConnectionCount` + `HubBase.LastDisconnectReason`(사유 전달 `NotifyDisconnected` 오버로드 — 인터페이스는 DIM 기본 구현으로 호환 유지).

## [검증] `IHubBase` DIM — Unity 6 IL2CPP 실기 확인 (2026-11-11)

- **무엇**: 위 DIM 을 유지하려면 IL2CPP 가 netstandard2.1 DIM 을 지원해야 한다 — 감사 구조 검토 항목 9 가 "확인 필요" 로 남겨둔 항목.
- **결과**: Unity `6000.0.83f1` IL2CPP 빌드·실행 모두 성공(`DIM_PROBE_RESULT: DIM_IMPLEMENTED=True BARE_DIM_FORWARDED=True HUBBASE_CAUSE_RECORDED=True`) → **추상 선언 전환 불필요**. 근거·한계·재검증 트리거: [[../03-Reference/IL2CPP-Verification|IL2CPP-Verification]].
- **남은 후속(비차단)**: (a) 일반 Windows x64 플레이어 IL2CPP 모듈 설치 후 같은 프로브 재실행(`Test/Manual/Il2CppDimProbe/`) — 현재는 Dedicated Server subtarget 으로만 실측. (b) 릴리스 체크리스트에 `Managed Stripping Level` 명시(High 조합 미검증).

## [판정] 타이머 기반 타임아웃 스캔 — 허브별 유지 (2026-11-11)

- **무엇**: 허브마다 1 Hz `Timer` 를 두고 자기 대기표를 훑는 현재 구조를 프로세스 전역 스캐너 하나로 바꿀지.
- **결과**: **유지 결정** — 실측상 전환이 없애는 것은 허브 수 비례 wakeup 뿐이고 스캔(5k 89 ms/s)은 남으며, 이득이 구조 변경(전역 등록부·격리 손실)을 정당화하지 못한다. 근거·수치·재검토 트리거: [[../05-Decisions/0006-timeout-scan-per-hub-timer|ADR-0006]], 원자료: `artifacts/production-audit/list-followups/timer-cost.md`.
- **남은 후속(비차단)**: 만료 **위상 정렬**은 5k 에서 84.4 → 4.7 ms/s(−94 %)로 더 싸지만 **총 CPU 만 측정**했다 — 도입 전에 같은 tick 버스트가 만료 지연 분포를 얼마나 나르는지 지연 분포 측정이 필요하다.

## [관측] pi-lens LSP CS1061·CS0117·CS1503 — 패키지 버전업 후 메타데이터 캐시 (2026-09-08)

- **무엇**: Communication 2.0.0→2.0.1 버전업 이후 pi-lens LSP 뷰에서만 존재하지 않는 멤버·변환 오류(예: `RudpTransportOptions.ConnectTimeout` 부재, `FakeSession`→`ISession` 변환 불가 — 후자는 버전업 전부터 통과하던 테스트). 언어 서버 재시작 후에도 잔존.
- **왜 캐시 아티팩트인가**: `dotnet build DRPC.slnx -c Release` 0경고/0오류, `-c Debug` 0/0, `dotnet test` 87/87 통과(해당 테스트 전부 포함), `project.assets.json` 2.0.1 해석, 동일 소스 CI 게시 성공. 컴파일러·런타임·CI 전부 수용.
- **임시 조치**: 해당 진단 7건 `lens_diagnostic_mark` false-positive 처리 완료(2026-09-08). 새 버전업 때 재발하면 동일 절차로 기록; 근본 해결(버전업 시 LSP 캐시 리셋)은 pi-lens 쪽 과제.
