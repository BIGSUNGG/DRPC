# DRPC 상용 투입 전수 감사 원장 (목표 20261110140147-7kb4al)

형식: `- [ ] FIX: <CRITICAL|HIGH|MEDIUM|LOW>: 설명 (파일:줄)` · `- [?] DECIDE: …` · `- [?] REJECTED: … (근거)`
닫기: `- [x] … — fixed in <커밋>` · `— DEFERRED (사용자 결정 <날짜>)`. 상태 전환 외 기존 줄 삭제·재작성 금지.
운영 결정: artifacts/production-audit/decisions.md · 패스 원문: artifacts/production-audit/pass-<N>-<각도>.md

## 패스 1 (HEAD 01b561d, 2026-11-10 — 보안·속도·구조 3명 모두 ISSUES)

- [x] FIX: CRITICAL: 생성 페이로드 리더가 컬렉션 길이 프리픽스를 검증 없이 사전 할당한다 — `int[]`/`List<T>` 파라미터에 4바이트 길이만 담은 프레임으로 GB급 할당 유발(원격 DoS·OOM). 배열은 `new T[__length]`, List는 `new List<T>(__length)` (Source/DRPC.CodeGenerator/RpcPayload.cs:202-204,223-225; 형제 MessageProtocol은 이미 방어) — fixed in aa2a912
- [x] FIX: HIGH: 사용자 선언 생성자가 있으면 생성기가 배선 ctor를 건너뛰어 수신 등록표가 영원히 비고, 모든 수신 호출이 조용히 `UnknownMethod`로 실패한다(DI 도입 즉시 전면 장애). 등록표 게시가 base ctor 이후라 수신 스레드와 경쟁할 여지도 있다 (Source/DRPC.CodeGenerator/Emitter/RpcHubEmitter.cs:161-186; Source/DRPC.Shared/Network/HubBase.cs:36,40,169,401) - fixed in 19833a9
- [x] FIX: MEDIUM: `hubFactory` 예외 시 연결된 클라 채널을 Dispose하지 않아 UDP 소켓·폴링 스레드가 영구 누수된다(재접속 루프에서 누적) (Source/DRPC.Client/Network/RpcClient.cs:112-113) - fixed in 3d9abdd
- [x] FIX: MEDIUM: 계약 인터페이스가 상속한 `[RemoteProcedure]` 멤버를 `GetMembers()`만 써서 버린다 — 계약 합성 경로가 진단 없이 빈 허브가 되고 구현이 CS0759로 막힌다(`Implements()`는 AllInterfaces라 비대칭) (Source/DRPC.CodeGenerator/Metadata/DeclarationsMetadata.cs:24-31) - fixed in e54b725
- [x] FIX: MEDIUM: DRPCGEN001(partial) 검사가 DRPC 베이스 확인보다 앞이라, 이름에 `Hub`가 든 비-DRPC 클래스(자체 인터페이스·SignalR 등)가 non-partial이면 엉뚱한 오류로 빌드가 깨진다 (Source/DRPC.CodeGenerator/RpcHubSourceGenerator.cs:30-36) - fixed in e54b725
- [x] FIX: MEDIUM: 생성 소스 hint name이 단순 클래스명이라 같은 어셈블리의 동명 허브(Client.GameHub/Server.GameHub)에서 AddSource가 충돌해 원인 대신 CS8785만 보인다 (Source/DRPC.CodeGenerator/RpcIncrementalGenerator.cs:104) - fixed in e54b725
- [x] FIX: MEDIUM: 생성기가 사실상 비증분이다 — 세 파이프라인 전부 `Combine(CompilationProvider)`이고 `stubCalls`는 프로젝트의 모든 `*Async()` 호출부를 잡아 semantic model·`AttributeReferences`를 재생성한다(Unity 대형 프로젝트 IDE/빌드 지연) (Source/DRPC.CodeGenerator/RpcIncrementalGenerator.cs:21-45,65-95) - fixed in 902916c (부분: 중복 분석 제거, 파이프라인 재설계는 DECIDE)
- [x] FIX: MEDIUM: 송신마다 `_pendingCalls.Count`(ConcurrentDictionary 전체 순회)로 상한을 검사해 상한을 켠 상용 설정에서 매 호출이 O(n) 비용을 지불한다 (Source/DRPC.Shared/Network/HubBase.cs:206) - fixed in 855d9d6
- [x] FIX: MEDIUM: 성능 회귀 검출 장치가 없다 — 벤치는 3바이트 payload·가짜 세션으로 `HubBase`만 재고 생성 스텁 경로(할당·LOH)·취소 경로는 0건, CI는 벤치를 돌리지 않으며 Performance.md 기준선은 v2.9.1(현 코드는 v3.6.0) (Test/DRPC.Benchmarks/HubBenchmarks.cs:20-77; Document/03-Reference/Performance.md:16-22; .github/workflows/ci.yml) - fixed in 8e3ad71 (벤치 수치 재측정은 잔여)
- [x] FIX: MEDIUM: E2E 시나리오 공백 — 29개 테스트가 전부 단일 peer 순차라 다중 peer·connect/disconnect churn·수신 in-flight 중 Dispose·재접속이 검증되지 않는다 (Test/DRPC.E2E.Tests/RudpLoopbackTests.cs) - fixed in 10d05a6
- [x] FIX: LOW: 명시 `methodId`가 음수(-1 제외)면 조용히 해시 ID로 폴백해 와이어 ID가 의도와 달라지고 진단이 남지 않는다 (Source/DRPC.CodeGenerator/Metadata/MethodMetadata.cs:117-139) - fixed in e54b725
- [x] FIX: LOW: 생성 클래스가 `public partial class`로 고정이라 `internal partial class` 허브는 CS0262로 빌드 실패한다 (Source/DRPC.CodeGenerator/Emitter/RpcHubEmitter.cs:69,107) - fixed in e54b725
- [x] FIX: LOW: `connectionKey` XML doc이 "null for none"이라 하지만 null이면 공개 상수 기본 키가 쓰인다 — "키 없음"으로 오해한 운영이 무인증 노출로 이어진다 (Source/DRPC.Server/Network/RpcHost.cs:20,42; Source/DRPC.Client/Network/RpcClient.cs:19,40) - fixed in 3d9abdd
- [x] FIX: LOW: 문서 드리프트 4종 — Public-API.md에 `DisconnectTimeoutMs`·`CreateTransportOptions(...,disconnectTimeoutMs)` 누락, Architecture/Overview.md가 Communication 2.7.0·MP 3.1.0(실제 2.7.1·3.2.1) 표기, Known-Issues.md:35가 "제네릭 메서드 미지원"이라 F12와 모순, SKILL이 직접 ctor의 수신 등록 무력화를 경고하지 않음 (Document/03-Reference/Public-API.md:159-160; Document/02-Architecture/Overview.md:11; Document/06-Troubleshooting/Known-Issues.md:35; skills/drpc/SKILL.md:350-351) - fixed in a37874f
- [x] FIX: LOW: Production-Readiness-Review.md 잔여 리스크 2행이 이미 해소된 항목(타임아웃 문구·MCI 폐기 세마포어)인데 미해소로 남아 있고 테스트 수치(119)가 현행(144)과 다르다 (Document/03-Reference/Production-Readiness-Review.md:57-63) - fixed in a37874f
- [x] FIX: LOW: 수신 실행 순서 비보장과 in-flight 종료 대기 부재가 어디에도 문서화되지 않아, `ReliableOrdered` 전송을 순차 실행 보장으로 오해할 수 있다 (Source/DRPC.Shared/Network/HubBase.cs:339-342; Document/06-Troubleshooting/Known-Issues.md) - fixed in a37874f

- [x] DECIDED: 자원 상한 3종(MaxConnections·MaxConcurrentIncoming·MaxPendingCalls) 기본값이 무제한이다 — 유한 기본값으로 강화할지(근거: Production-Hardening §2 권장 32/256, 형제 스택은 무제한), 아니면 무제한 유지 + 미설정 시 경고할지 (사용자 결정 2026-11-11 — 아래 DECIDE 사용자 결정 절 참조)
- [x] DECIDED: 피어별 순차 실행 모드(세션별 단일 소비자 큐)를 새 옵션으로 제공할지 — 현재는 `MaxConcurrentIncoming=1`이 순서를 복구하지만 초과분을 큐잉하지 않고 `Overloaded`로 거부한다 (사용자 결정 2026-11-11 — 아래 DECIDE 사용자 결정 절 참조)
- [x] DECIDED: 그레이스풀 종료용 `DrainAsync(TimeSpan)`(수락 중단 → in-flight 완료 대기) API를 추가할지 — 정상 종료 중 진행 중 구현이 잘려 응답이 폐기된다 (사용자 결정 2026-11-11 — 아래 DECIDE 사용자 결정 절 참조)
- [x] DECIDED: 제네릭 스텁의 `(Closed)(object)value` 박싱(값 형식 호출당 최대 2할당)을 `Unsafe.As`로 제거할지 — 먼저 벤치 측정 필요, IL2CPP 지원 확인 필요 (사용자 결정 2026-11-11 — 아래 DECIDE 사용자 결정 절 참조)
- [x] DECIDED: `IHubBase.NotifyDisconnected(Exception?, DisconnectReason)`가 유일한 default interface method다 — Unity 6 IL2CPP 실기 지원 미검증. 미지원이면 클라 출하 불가이므로 실기 스모크 검증 또는 major에서 추상 선언 전환 필요 (사용자 결정 2026-11-11 — 아래 DECIDE 사용자 결정 절 참조)

- [x] DECIDED: 생성기 파이프라인을 속성 단위(`ForAttributeWithMetadataName`)로 재설계할지 — 현재 세 파이프라인이 `Combine(CompilationProvider)` 라 파일 1줄 수정에도 후보별 의미 분석이 다시 돈다(비용만, 정확성 무관). API 는 4.3.0 에 존재하므로 제약이 아니라 파이프라인 형태 변경·동작 재검증 비용의 문제 (사용자 결정 2026-11-11 — 아래 DECIDE 사용자 결정 절 참조)

## 패스 2 (HEAD 98be437, 2026-11-10 — 3명 모두 ISSUES: 새 발견 15건)

- [x] FIX: MEDIUM: `Nullable<T>` 원소 컬렉션이 개수 상한을 우회해 4MB 프레임으로 80MB급 LOH 할당을 유도한다 (Source/DRPC.CodeGenerator/RpcPayload.cs) — fixed in 4a8fcae
- [x] FIX: MEDIUM: `HubBase.NotifyDisconnected(Exception?, DisconnectReason?)` 가 `IHubBase` 의 비-널러블 선언을 구현하지 못해 DIM 으로 흘러 끊김 사유가 유실되고 `LastDisconnectReason` 이 항상 null (Source/DRPC.Shared/Network/HubBase.cs) — fixed in 4a8fcae
- [x] FIX: MEDIUM: DRPCGEN012 의 `: base(<허브 ctor>)` 면제가 파생 허브의 구현을 조용히 죽인다(베이스 delegate 표 유지) (Source/DRPC.CodeGenerator/RpcHubSourceGenerator.cs) — fixed in 4a8fcae
- [x] FIX: MEDIUM: 송신마다 `_timeoutTimerGate` 락을 잡고, 타임아웃 스캔이 같은 락을 잡은 채 `_pendingCalls` 를 열거해 송신 스레드와 convoy 를 만든다 (Source/DRPC.Shared/Network/HubBase.cs:279,312,350,361) - fixed in 955dbff
- [x] FIX: MEDIUM: 수신 메시지마다 `lock (_incomingGateLock)` 으로 게이트 참조만 읽는다(기본 설정에서 게이트 없음) (Source/DRPC.Shared/Network/HubBase.cs:420-425) - fixed in 955dbff
- [x] FIX: MEDIUM: `MaxConcurrentIncoming` 재설정이 세마포어를 Dispose 하는 순간 `gate.WaitAsync(0)` 이 `ObjectDisposedException` 을 던지고 방화벽이 삼켜 **응답 없는 hang** 이 된다 (Source/DRPC.Shared/Network/HubBase.cs:127,425) - fixed in 955dbff
- [x] FIX: MEDIUM: `stubCalls` 파이프라인이 Compilation 결합이라 편집마다 모든 `*Async` 호출을 재분석하고, 비제네릭 호출에도 `DeclarationsMetadata` 를 2회 만들어 버린다 (Source/DRPC.CodeGenerator/RpcIncrementalGenerator.cs:79; GenericCallSiteCheck.cs:35,59) - fixed in 7bf965c
- [x] FIX: MEDIUM: `IncomingDispatch` 벤치가 측정 구간 안에서 TCS·클로저를 만들어 수신 경로 할당 수치가 하네스 자신의 할당을 포함한다 (Test/DRPC.Benchmarks/HubBenchmarks.cs:67-80) - fixed in 5bc3d55
- [x] FIX: MEDIUM: 할당 예산 게이트가 송신 3경로만 덮고 수신 디스패치·생성 스텁 payload·상한 판정 분기가 비어 있다 (Test/DRPC.Shared.Tests/AllocationBudgetTests.cs) - fixed in 5bc3d55
- [x] FIX: MEDIUM: README.md:173·384 이 폐기된 DRPCGEN004(선언 순서 추론)를 살아있는 동작으로 서술한다 - fixed in 7bf965c
- [x] FIX: MEDIUM: Document/01-Overview/Feature-Spec.md:64 수용 기준에 폐기된 DRPCGEN004 경고가 남아 있다 - fixed in 7bf965c
- [x] FIX: MEDIUM: Document/03-Reference/Public-API.md 진단 표에 007·008·009·010·011 이 없고 012→014→013 순서가 뒤집혀 있으며 존재하지 않는 행을 참조한다 - fixed in 7bf965c
- [x] FIX: LOW: 테스트 수치가 실제와 다르다 — 현재 203(생성기 95/Shared 58/E2E 50), 문서는 189 표기 (Public-API.md, Feature-Spec.md) - fixed in 7bf965c
- [x] FIX: LOW: payload 헬퍼 이름이 선언 인터페이스의 짧은 이름 기반이라 두 계약이 같은 인터페이스를 공유하면 CS0111 충돌 (Source/DRPC.CodeGenerator/Emitter/RpcHubEmitter.cs:136,374) - fixed in 7bf965c
- [x] DECIDED: 타임아웃 스캔 타이머가 허브(=피어)마다 하나라 연결 5천이면 타이머 5천·열거 1만회/s 가 된다 — 프로세스 전역 스캐너로 바꿀지 (사용자 결정 2026-11-11 — 아래 DECIDE 사용자 결정 절 참조)
- [x] DECIDED: `RpcHubSourceGenerator` 가 430줄로 네 책임(후보 판정·생성자 도달성·계약 검증·페이로드 타입 검증)을 진다 — 기계적 분리를 할지 (사용자 결정 2026-11-11 — 아래 DECIDE 사용자 결정 절 참조)

## 패스 3 (HEAD bb1f3ec) — 보안 CLEAN · 속도 CLEAN · 구조 ISSUES 4건

- [x] FIX: MEDIUM: `SetMethodTable` 쌍 원자성 주장이 두 `Volatile.Write` 로 성립하지 않는다 — 단일 홀더 게시로 교체(수신당 스냅샷 1회) (Source/DRPC.Shared/Network/HubBase.cs) — fixed in d0f0a18
- [x] FIX: LOW: README 테스트 수치 132·CONTEXT 144 가 실제와 다르다 — fixed in d0f0a18
- [x] FIX: LOW: 할당 예산 주석이 "잠정"·`Performance.md` 가 "측정 예정"이라 실측 근거와 모순 — fixed in d0f0a18

## 패스 4 (HEAD d0f0a18) — 3명 모두 ISSUES (동일 지적 1건 + 권장 2건)

- [x] FIX: HIGH: 홀더 리팩터링이 `MethodTable.Empty` 를 프로세스 전역 static 으로 두어 직접 등록 허브끼리 표를 공유한다(A 허브 핸들러가 B 허브 요청 처리, 비스레드안전 Dictionary 병렬 변이) — 인스턴스별 빈 표로 교체 + 회귀 테스트 (Source/DRPC.Shared/Network/HubBase.cs) — fixed in 0ee8666
- [x] FIX: MEDIUM: 4인자 `RequestRPC` 의 async 전달 래퍼가 서스펜션당 상태머신을 1개 더 박싱 — `async`/`await` 제거 (Source/DRPC.Shared/Network/HubBase.cs) — fixed in 0ee8666
- [x] FIX: MEDIUM: 오류 경로가 `ResolveMode(int)` 로 두 번째 스냅샷을 떠 remark 의 "요청당 1스냅샷" 주장이 성립하지 않음 — 스냅샷을 try 앞으로 올리고 오버로드 삭제 — fixed in 0ee8666
- [x] FIX: LOW: d0f0a18 Changelog 항목 누락·폐기 근거 미표기 — 2026-11-11 항목 추가 + 옛 근거 폐기 명시 — fixed in 0ee8666
- [x] DECIDED: 수신 방화벽 `ProcessRequestAsync` 래퍼가 서스펜션 시 상태머신을 1개 더 박싱한다 — 구현이 await 하는 경우가 흔하므로 비동기 구현 기준 실측 후 래퍼 병합 여부 결정 필요 (사용자 결정 2026-11-11 — 아래 DECIDE 사용자 결정 절 참조)

## DECIDE 사용자 결정 (2026-11-11)

- [x] DECIDED: 자원 상한 3종 기본값 → **지금 유한 기본값으로 강화**(MaxConnections·MaxConcurrentIncoming·MaxPendingCalls; 근거 Production-Hardening §2 권장 32/256 + 연결 상한) — 이 목표에서 구현
- [x] DECIDED: 피어별 순차 실행 모드 → **영구 미채택**(비보장 사실은 Known-Issues·Feature-Spec 에 문서화 완료)
- [x] DECIDED: 그레이스풀 종료 `DrainAsync` → **추가** — 이 목표에서 구현
- [x] DECIDED: 제네릭 스텁 박싱 → **미채택(기술 근거)** — `Unsafe` 는 netstandard2.1 표면이 아니고 형제 스택 전이 자산으로만 도달한다. 생성 코드에 방출하면 소비자마다 선언되지 않은 패키지 의존과 Unity precompiled-assembly 참조가 생기며, 열린 타입 파라미터에 대한 ref 재해석의 IL2CPP AOT 동작은 이 환경에서 검증 불가(실패 모드가 예외가 아니라 **페이로드 오염**). 측정 이득도 미확인 → 강제 최적화하지 않음. 필요 시 후속 과제로 재검토.
- [x] DECIDED: `IHubBase` DIM → **후속**(Unity 6 IL2CPP 실기 검증, 미지원이면 major에서 추상 선언) — list_add
- [x] DECIDED: 생성기 속성 단위 재설계(`ForAttributeWithMetadataName`) → **지금 재설계** — 이 목표에서 구현
- [x] DECIDED: 타임아웃 스캔 전역 타이머 → **후속**(1k/5k 연결 실측 후) — list_add
- [x] DECIDED: `RpcHubSourceGenerator` 책임 분리 → **지금 기계적 분리** — 이 목표에서 구현
- [x] DECIDED: 수신 방화벽 래퍼 상태머신 → **후속**(async 구현 실측 후) — list_add

## Round 1 (2026-11-28, HEAD fd8965b — 전수 감사, 읽기 전용)

대상 64파일 / 11,628 LOC (Source·Sandbox·Test 62 + 프로브 2). 상세: `.pi-glla/audit-loop/round-1/findings.md`, 커버리지: `.pi-glla/audit-loop/round-1/coverage.csv`, 요약: `.pi-glla/audit-loop/round-1/summary.md`.

| 등급 | 건수 | 즉시 수정 대상 |
| --- | --- | --- |
| SEC Critical / High / Medium / Low | 0 / 0 / 0 / 1 | 1 |
| PERF P1 / P2 / P3 | 0 / 1 / 2 | 1 |
| ARCH S1 / S2 / S3 | 1 / 4 / 3 | 4 |

- [x] FIX: LOW: 생성 페이로드 리더가 `string` 계약 슬롯에 null을 그대로 넣는다 — `ReadString()`이 -1 프리픽스에서 null을 반환하는데 `ReadString()!`로 경고만 지우고, 생성 시그니처는 non-nullable `string`이라 피어가 null을 주면 구현에서 NRE→`Unhandled`로 관측된다(문서는 "string(null 포함)" 지원이라 적혀 있고 회귀 테스트는 0건) (Source/DRPC.CodeGenerator/RpcPayload.cs:180) — **완료 2026-11-28, `18b2972`**: 비-nullable `string` 매개변수를 `string.Empty` 로 정규화, `string?` 은 null 유지. 리뷰 지적 3에서 **반환 경로(`__ReadReturn_*` 는 호출자에서 피어 응답 바이트를 읽는다)까지 같은 규칙으로 통일**(배열·`List<T>`·`T?` 분기 전파 포함) — E2E 계약 methodId 20–22 로 고정.
- [x] FIX: MEDIUM(S1): 수신 등록표 게시가 세션 생성보다 늦다 — base ctor이 세션(수신 디스패치 스레드 포함)을 먼저 만들고 파생 ctor 본문에서 `RegisterRpcHandlers()`를 호출하므로, 그 창에 도착한 요청은 빈 표를 보고 `UnknownMethod`로 응답한다(재시도 가능 코드가 아님) (Source/DRPC.Shared/Network/HubBase.cs:241-250; Source/DRPC.CodeGenerator/Emitter/RpcHubEmitter.cs:202) — 19833a9 잔여 — **완료 2026-11-28, `7a6cda1`**: 준비 플래그(`_inboundTablePublished`)를 테이블 다음에 발행, 미준비 허브는 재시도 가능한 `Overloaded` 로 응답. DRPCGEN012 문구는 리뷰 지적 5에서 이 증상에 맞춰 정정.
- [x] FIX: MEDIUM(S2): RPC 타임아웃 마감이 벽시계(`DateTime.UtcNow`)라 시계 스텝(뒤로 가면 타임아웃 무효, 앞으로 가면 조기 만료)에 취약하다 — 모노토닉 클럭으로 교체 필요 (Source/DRPC.Shared/Network/HubBase.cs:378-385,418) — **완료 2026-11-28, `0da925c`**: `DeadlineUtcTicks` → `DeadlineTimestamp` 모노토닉 마감, `Timeout_Deadline_IsMonotonic_NotWallClock` 이 고정.
- [x] FIX: MEDIUM(S2): 핀 상향 시 키/TLS 없는 `ListenAsync`가 형제 트랜스포트의 fail-closed 가드로 예외가 되는데 DRPC에 옵트인 통로가 없다(`AllowInsecurePlaintextDefaults`는 v2.7.1 태그에 없고 미태그 `cf40756`부터 존재) — 옵션 재노출 + 문서 3곳 정정 + E2E 1건 (Source/DRPC.Shared/Network/RpcEndpointOptions.cs:19-20,94-96; README.md:322; skills/drpc/SKILL.md:216) → DS_Communication — **완료 2026-11-28, 커밋 `7964979`**: MP 3.2.2·Comm 2.8.0 핀 상향, `RpcEndpointOptions.AllowInsecurePlaintextDefaults`(기본 true = 기존 동작 유지, false = 전송 fail-closed) + E2E `Default_plaintext_listener_starts_and_serves_without_a_key_or_tls`(수정 전 `InvalidOperationException` 실패 재현), 문서 3곳 + `Document/03-Reference/Configuration.md` 신규. `7964979` 로 종결(단 `MaxConnections` 매핑은 리뷰 지적 1에서 수정 — 당시 `null` 로 실어 2.8.0 이 1000 으로 캡했고, 지금은 `int.MaxValue` 로 나간다).
- [x] FIX: LOW(S2): `HubBase.Dispose`가 비원자적 check-then-set이다 — 같은 저장소의 `RpcListenHandle`은 `Interlocked.Exchange`를 쓴다(현재는 내부 자원이 멱등이라 실해 없음) (Source/DRPC.Shared/Network/HubBase.cs:916-922) — **완료 2026-11-28, `9adb3e8`**: `Interlocked.Exchange` 로 교체, `Dispose_ConcurrentCalls_DisconnectOnce` 가 고정.
- [x] FIX: LOW(S2): 중첩(재진입) 호출이 `MaxConcurrentIncoming` 슬롯을 핸들러 `await` 너머로 잡는다 — 중첩 1홉이 상대 슬롯 1개를 더 요구하므로 상한이 얕으면 정당한 호출이 **수신 즉시 재시도 가능한 `Overloaded`(5)** 로 거절된다(교착·`RpcTimeout` 아님: `gate.WaitAsync(0)` 실패 경로가 즉시 응답한다). 문서화되어 있지 않았다 (Source/DRPC.Shared/Network/HubBase.cs:589-704,616) — **완료 2026-11-28, `5bc89be`**: 코드는 그대로(수정 방향이 새 옵션·의미 변경이라 범위 밖) 두고 `Known-Issues`·`Production-Hardening §11`·`skills/drpc/SKILL.md` 에 문서화 + `Incoming_SlotIsHeldAcrossTheHandlerAwait` 특성화 테스트. 리뷰 지적 2에서 "`RpcTimeout` 까지 교착" 서술을 위 문장으로 정정.
- [x] FIX: P2: 제네릭 프로시저의 카티션 곱을 64 상한 검사 **전에** 전부 물질화한다 — 합법적인 슬롯 4개×타입 200개 선언으로 컴파일러가 1.6e9 배열을 만들려 한다 (Source/DRPC.CodeGenerator/Metadata/GenericMethodMetadata.cs:160) — **완료 2026-11-28, `ff8f0b8`**: 행 수를 먼저 포화 계산해 상한 초과 시 `DRPCGEN009` 로 조기 거절, `Oversized_cartesian_product_is_rejected_before_the_rows_are_built` 가 고정.
- [ ] FIX: LOW(S3, 기록): `MethodId` 명명 인자 분기가 도달 불가능한 죽은 코드다(`MethodId`는 get-only) (Source/DRPC.CodeGenerator/Metadata/MethodMetadata.cs:151)
- [ ] FIX: LOW(S3, 기록): 종료 창(`Stop()` ↔ 수락 핸들러)에서 생성된 허브 1개가 Dispose되지 않고 `ActiveConnectionCount`가 실제보다 작게 보고된다 (Source/DRPC.Server/Network/RpcHost.cs:129-136,163-172,190)
- [ ] FIX: P3(기록): 호출부 검사 캐시가 리스트 선형 탐색 + 락이다(컴파일 내 모든 `…Async` 호출부마다 조회) (Source/DRPC.CodeGenerator/GenericCallSiteCheck.cs)
- [ ] FIX: P3(기록): 타입별 `MessageStyleOf` 재탐색이 파라미터 검사·쓰기·읽기마다 반복된다 (Source/DRPC.CodeGenerator/Reference/AttributeReferences.cs; Source/DRPC.CodeGenerator/RpcPayload.cs)
- [ ] FIX: LOW(S3, 기록): 핀 값(`MP 3.2.1`/`Communication 2.7.1`)이 레퍼런스 문서에 없어 문서만으로 최신 여부를 판단할 수 없다(형제 최신 태그와는 일치 — 드리프트 없음) (Directory.Build.props:29,37; Document/03-Reference/Packages.md)
