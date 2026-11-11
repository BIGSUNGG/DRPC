---
project: DS_RPC
type: context
status: stable
tags: [ai, pending]
updated: 2026-09-08
---

# PENDING — 보류 사항 기록

사용자 판단이 필요한 사안이나 해결되지 않은 블로커를 기록한다. 해결되면 해당 줄을 지운다.

## [보류 질문] TCP 전송 지원 여부 — 형제 제안 P1 (2026-09-09)

- **무엇**: 형제 DS_Communication `Document/01-Overview/Proposals-Upstream.md` P1 — DS_RPC가 TCP 전송(\+TLS, `TcpTlsOptions`)을 노출할 것인지.
- **왜 보류**: DRPC 재구축 스펙은 전송=RUDP 단일(Feature-Spec·ADR). TCP 추가는 전송 계층 이중화라는 구조 결정 — 루프가 임의로 정할 성격이 아님.
- **임시 조치**: 미채택. 필요 시 형제 ADR-0008(TLS·Schannel 주의사항 포함) 참고해 별도 반복에서 설계.

## [후보] 운영 신호 소비 — 형제 제안 P4 (2026-09-09)

- ~~**무엇**: `ActiveConnectionCount`(TCP·RUDP)·`DisconnectReason.FlowControl` 노출해 앱이 백프레셔·포화 지표로 쓰게 한다.~~
- **채택 완료 (2026-09-09, v2.9.0)**: `RpcListenHandle.ActiveConnectionCount` + `HubBase.LastDisconnectReason`(사유 전달 `NotifyDisconnected` 오버로드 — 인터페이스는 DIM 기본 구현으로 호환 유지).

## [검증] `IHubBase` DIM — Unity 6 IL2CPP 실기 확인 (2026-11-11)

- **무엇**: 위 DIM 을 유지하려면 IL2CPP 가 netstandard2.1 DIM 을 지원해야 한다 — 감사 구조 검토 항목 9 가 "확인 필요" 로 남겨둔 항목.
- **결과**: Unity `6000.0.83f1` IL2CPP 빌드·실행 모두 성공(`DIM_PROBE_RESULT: DIM_IMPLEMENTED=True BARE_DIM_FORWARDED=True HUBBASE_CAUSE_RECORDED=True`) → **추상 선언 전환 불필요**. 근거·한계·재검증 트리거: [[../03-Reference/IL2CPP-Verification|IL2CPP-Verification]].
- **남은 후속(비차단)**: (a) 일반 Windows x64 플레이어 IL2CPP 모듈 설치 후 같은 프로브 재실행(`Test/Manual/Il2CppDimProbe/`) — 현재는 Dedicated Server subtarget 으로만 실측. (b) 릴리스 체크리스트에 `Managed Stripping Level` 명시(High 조합 미검증).

## [관측] pi-lens LSP CS1061·CS0117·CS1503 — 패키지 버전업 후 메타데이터 캐시 (2026-09-08)

- **무엇**: Communication 2.0.0→2.0.1 버전업 이후 pi-lens LSP 뷰에서만 존재하지 않는 멤버·변환 오류(예: `RudpTransportOptions.ConnectTimeout` 부재, `FakeSession`→`ISession` 변환 불가 — 후자는 버전업 전부터 통과하던 테스트). 언어 서버 재시작 후에도 잔존.
- **왜 캐시 아티팩트인가**: `dotnet build DRPC.slnx -c Release` 0경고/0오류, `-c Debug` 0/0, `dotnet test` 87/87 통과(해당 테스트 전부 포함), `project.assets.json` 2.0.1 해석, 동일 소스 CI 게시 성공. 컴파일러·런타임·CI 전부 수용.
- **임시 조치**: 해당 진단 7건 `lens_diagnostic_mark` false-positive 처리 완료(2026-09-08). 새 버전업 때 재발하면 동일 절차로 기록; 근본 해결(버전업 시 LSP 캐시 리셋)은 pi-lens 쪽 과제.
