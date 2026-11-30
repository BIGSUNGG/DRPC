---
project: DS_RPC
type: overview
status: stable
tags: [scope, spec, feature]
updated: 2026-12-01
---

# Feature Spec — 재구축 구현 기능 명세

레거시(`Legacy/`)가 지원한 기능 스펙을 새 프로젝트에서 이어 구현한다.
이 문서는 **구현할 기능의 범위·동작·수용 기준**을 정의한다.
레거시 동작 근거는 아카이브 문서: [[../../Legacy/Document/03-Reference/Public-API|Public-API (Legacy)]], [[../../Legacy/Document/02-Architecture/Data-Flow|Data-Flow (Legacy)]], [[../../Legacy/Document/06-Troubleshooting/Known-Issues|Known-Issues (Legacy)]].

## 구현 상태 (2026-09-09)

> 현행(2026-11-30): `dotnet test DRPC.slnx -c Release` **341개 통과**(생성기 106 · Shared 151 · E2E 84, 실패·건너뜀 0), 형제 스택 **MessageProtocol 3.6.0**·**Communication 3.2.2**. 아래 본문의 수치·버전은 그 시점 기록이다.

F1–F9·F11 구현 완료 + **제네릭 프로시저(F12)·**패킷 암호화(F13)**·구현 전 검증 게이트(F14)** 구현 완료**(`dotnet test DRPC.slnx` 141개 통과) — 형제 NuGet **MessageProtocol 3.1.0**(2026-09-14 채택 — KI-43 게이트 완결·CodeGenerator 의존성 전파, 와이어·공개 API 무변화; 3.0.0 파괴 변경 마이그레이션 이력·카테고리 배분표는 [[../03-Reference/Public-API|Public-API]]), **Communication.Network.RUDP.*/Communication.Shared 2.7.0**(2026-09-14 채택 — TargetHost 이름 전용 매칭 옵트인 전환[`TlsAllowNameOnlyCertificateMatch`]·2.6.0 DTLS 최적화 포함. CRC32c 무결성·흐름제어·프레임 상한·ConnectTimeout·끊김 레치 재생 + **DTLS 1.2 패킷 암호화** 채택). F10(Template)만 범위 밖.
**`v2.1.0` 릴리스** — 태그 푸시 → run 34136624883 success, 5개 패키지 2.1.0 NuGet 업로드 확인.
형제 스택은 NuGet 안정판으로만 참조한다(형제 저장소 소스 참조 없음).

## 원칙

1. **레거시 패리티 우선**: 아래 기능은 레거시와 동일한 동작이 기준이다. 단 §재구축 결정에서 확정한 항목은 새 설계가 기준이다.
2. **재구축으로 자연 해소되는 항목**은 새 이름/설계로 바로 반영한다 (§ 재구축 결정).
3. **형제 프로젝트 경계 유지**: 전송 = DS_Communication(RUDP·TCP), 직렬화 = DS_MessageProtocol. 직접 구현하지 않는다.
4. 수용 기준 미달 기능은 완료로 보지 않는다.

---

## 기능 목록

| ID | 기능 | 패키지 | 우선 |
| ---- | ------ | -------- | ------ |
| F1 | Attribute RPC 계약 | DRPC.Attribute | P0 |
| F2 | Hub 런타임 (HubBase) | DRPC.Shared | P0 |
| F3 | 와이어 메시지·오류 모델 | DRPC.Shared | P0 |
| F4 | 메시지 핸들러 라우팅 | DRPC.Shared | P0 |
| F5 | 코드 생성기 (Hub 스텁) | DRPC.CodeGenerator | P0 |
| F6 | 클라이언트 Hub·연결 | DRPC.Client | P1 |
| F7 | 서버 Hub·리스너 수명 | DRPC.Server | P1 |
| F8 | NuGet 패키징·게시 | Source/* | P1 |
| F9 | Sandbox 데모 | Sandbox/* | P2 |
| F10 | Template | TemplateSource/* | P2 |
| F11 | 테스트 인프라 | Test/* | P0–P2 |
| F12 | 제네릭 프로시저 호출 | DRPC.Attribute·CodeGenerator | P0 |
| F13 | 패킷 암호화 (DTLS 1.2 옵트인) | DRPC.Shared | P0 |
| F14 | 구현 전 검증 게이트 (Validation 옵트인) | DRPC.Shared·CodeGenerator | P1 |
| F15 | 전송 선택 (RUDP·TCP) — 감사 F09 | DRPC.Shared·Client·Server·CodeGenerator | P1 |

---

## F1 — Attribute RPC 계약 (`DRPC.Attribute`)

인터페이스 메서드에 원격 호출 계약을 표시한다.

- `[RemoteProcedure(RpcDeliveryMode mode = ReliableOrdered, int methodId = -1)]`, `OneWay` named 프로퍼티.
- 암시 MethodId 는 **이름 해시**(인터페이스 FQN+메서드명+매개변수 시그니처의 FNV-1a) — 선언 순서 재배치에도 값 유지(결정 2026-09-11, DRPCGEN004 폐기).
- 계약 마커 인터페이스: `IServerProcedureDeclarations` / `IClientProcedureDeclarations` (Shared).
- 메서드별 전송 방식(DRPC 자체 `RpcDeliveryMode`)을 계약에서 고정 — 전송 스택 열거형은 계약면에 노출하지 않는다(ADR-0002 결정 2).

### 수용 기준

- Attribute·enum **두 타입만으로** 계약이 완결되고 `DRPC.Attribute` 의 패키지 의존은 0이다.
- `methodId` 미지정 시 이름 해시로 안정 할당(DRPCGEN004 폐기 — 경고 없음), 선언 순서 재배치에도 와이어 id 불변 (F5).
- 함정: 첫 positional 인자는 `mode` 다. `[RemoteProcedure(0)]` 은 methodId 0 이 아니라 `Unreliable`.

### 제네릭 프로시저 (F12)

`[RemoteProcedure]` 제네릭 메서드의 타입 파라미터 슬롯별 허용 타입을 사전 선언한다.

- `[GenericProcedure(params Type[] types)]` → 슬롯 0. `[GenericProcedure(int slot, params Type[] types)]` → 지정 슬롯. `AllowMultiple` — 슬롯마다 1회.
- 지원 형태 4가지: ① 반환 제네릭 `T Proc<T>()`, ② 매개변수 제네릭 `void Proc<T>(T v)`, ③ 복합 `T1 Proc<T1,T2,T3>(T2 v1, T3 v2)`(슬롯별 목록 × 데카르트 곱, 상한 64구성), ④ `[GenericMessage]` 파라미터 `void Proc<T>(Package<T> v)` — 미선언 슬롯은 파라미터 메시지의 [GenericMessage] 구성 선언에서 T 집합을 상속(이때 T 는 ID 헤더 메시지여야 한다 — 구성 등록이 `(MessageId, ClassId)` 디스패치를 요구, NonId·프리미티브는 DRPCGEN009).
- 호출·구현은 일반 프로시저와 동일 패턴: 클라 `await hub.XxxAsync(42)`(타입 추론) / `await hub.XxxAsync<int>()`(반환 전용 명시), 서버 `Task<T> Xxx_Implementation<T>(...)` partial.
- 제약: 타입 파라미터 제약(`where`) 미지원(DRPCGEN009).
- 함정: 와이어 구성 인덱스는 선언 순서(슬롯 0이 가장 느리게 도는 오도미터)로 결정적 산출 — 목록 순서를 바꾸면 기존 피어와 호환 깨짐(컴파일 타임 감지 불가, 문서로만 관리).

## F2 — Hub 런타임 (`HubBase`, DRPC.Shared)

RPC 호출의 실질 런타임 전부.

- **Outgoing**: `RequestRPC`(응답 대기, TCS) / `SendRPC`(one-way, **CallId 고정 0**). `MaxPendingCalls`(기본 256·0=무제한) 상한 도달 시 새 호출은 fail-fast `InvalidOperationException` — 응답 불능 피어에 대한 대기 테이블 무한 적체(메모리 고갈) 방어.
- **CallId**: `Interlocked` 단조 증가, **비재사용**. 0은 one-way 예약.
- **타임아웃·취소**: `RpcTimeout`(기본 30s, `<= Zero`/Infinite면 무제한), Hub 공용 타이머 스캔(per-call CTS 없음). **호출별 타임아웃 정책(v2.10.0)**: `[RemoteProcedure(TimeoutMs = N)]`(양수 ms) 이 그 호출에만 예산을 적용 — 허브 기본은 그대로 두고 느린 배치 호출에만 넉넉한 상한(DRPCGEN010: 0/음수 거부, DRPCGEN011: OneWay+TimeoutMs 경고). 런타임 직접 호출은 `RequestRPC(…, TimeSpan? timeout, …)` 오버로드(null=허브 기본, 해석 동일). 왕복 호출은 선택 `CancellationToken` 수용 — 취소 시 대기 즉시 취소 완료·슬롯 반납, 늦은 응답·오류는 무시, 송신된 요청은 회수 안 함. **수신측 실행 중단 여부는 협상에 달렸다**: `Cancellation` 이 협상된 쌍(V2 요청 id 5)이면 호출측 취소가 cancel(id 6)로 도착해 수신 `CancellationToken` 을 취소하므로, 토큰을 관찰하는 구현은 즉시 끝나고 응답은 `Cancelled`(8) 오류 1회다. 협상하지 않은 쌍(V1)은 cancel 이라는 메시지 자체가 없어 수신 구현이 끝까지 실행되고 정상 응답이 나간다.
- **Incoming**: 수신 → 비블로킹 처리 → 응답. `MaxConcurrentIncoming`(기본 32·0=무제한) 세마포어; 초과 시 요청은 `Overloaded` 오류, one-way는 drop. 호출 권한은 `AuthorizeRequestAsync` 훅(기본 전부 허용) — 거부 시 non-one-way 는 `PermissionDenied`, one-way 는 drop, 등록표 조회 전 판정으로 메서드 존재 미노출. **보장하지 않는 것**: 디스패치는 요청마다 독립 Task(fire-and-forget)라 전송이 순서를 지켜도 **실행·완료 순서를 보장하지 않는다**(순차가 필요하면 응용 계층에서 직렬화; `MaxConcurrentIncoming = 1` 은 초과분을 큐잉하지 않고 거부한다). 또 in-flight 수신은 `DrainAsync` 로만 기다린다 — `Disconnect()`·`RpcListenHandle.Dispose()` 는 종전대로 진행 중 구현의 종료를 기다리지 않는다(옵트인 드레인이 아닌 기본 동작 — [[../06-Troubleshooting/Known-Issues|Known-Issues]]).
- **수명**: `Disconnected` 이벤트, `Disconnect()`, `IDisposable`; 끊김 시 `CancelPendingCalls`로 pending TCS 예외 완료. **세션 끊김은 진행 중인 수신 구현의 토큰도 취소한다** — 협상한 쌍에서 수신 `RpcCallContext.CancellationToken` 은 (1) 원격 cancel(id 6), (2) 예산 만료(`DeadlineUnixMs`), (3) 세션 끊김 중 먼저 오는 사유로 취소되고, 구현이 그 토큰을 관찰할 때만 실행이 일찍 끝난다(관찰하지 않으면 끝까지 실행 — 기본 계약은 "토큰은 취소된다"이지 "실행이 강제 중단된다"가 아니다). 끊긴 뒤이므로 응답은 전송되지 않는다. 끊김 시퀀스는 `CancelPendingCalls`(호출측 대기 실패) → 수신 in-flight 토큰 취소 → `Disconnected` 이벤트 순서다. **일방 호출(id 0)은 등록하지 않으므로**(v3.8.1 PERF 수정) 그 핸들러의 토큰은 `CancellationToken.None` 이다 — 끊김은 `IsDisconnected`/`Disconnected` 로 관찰한다.

### 수용 기준

- 응답 지연·중복 CallId는 대기 Task 없으면 무시(잘못된 완료가 없어야 함).
- `MaxConcurrentIncoming`은 **연결 직후·유휴 시에만** 설정하도록 문서화(사용 중 변경은 미지원). 기본값은 유한 상한 32(0=무제한 — 이전 기본).
- 그레이스풀 종료: `HubBase.DrainAsync(TimeSpan, CancellationToken)`(신규 요청·스트림 거부 + 진행 중 핸들러·스트림 서빙 완료 대기, true=전부 완료/false=타임아웃) + `RpcListenHandle.DrainAsync`(수락 중단 → 보유 허브 드레인, Dispose 는 호출자 몫).
- `MaxPendingCalls` 도달 시 즉시 예외로 실패(대기하지 않음); 슬롯 해제(응답·오류·타임아웃·끊김) 후 재시도 가능. 검사·등록 경쟁으로 순간적 초과 허용(근사 강제).

## F3 — 와이어 메시지·오류 모델 (DRPC.Shared)

| MessageId | 타입 | 필드 |
| ----------- | ------ | ------ |
| 0 | `ProcedureCallRequestMessage` | `CallId`, `MethodId`, `ParameterData` |
| 1 | `ProcedureCallResponseMessage` | `CallId`, `ReturnData` |
| 2 | `ProcedureCallErrorMessage` | `CallId`, `ErrorCode`, `Message` |
| 3 | `RpcPeerHelloMessage` | `ContractVersion`, `FeatureFlags`, `ContractHash` |
| 4 | `RpcPeerHelloAckMessage` | `ContractVersion`, `FeatureFlags`, `ContractHash` |
| 5 | `ProcedureCallRequestMessageV2` | `CallId`(long), `MethodId`, `ParameterData`, `DeadlineUnixMs` |
| 6 | `ProcedureCallCancelMessage` | `CallId` |

- `[Message(MessageKind.Standalone)]` 등록, MessageProtocol 직렬화.
- `RpcErrorCode`: `Unhandled` / `UnknownMethod` / `Timeout` / `Disconnected` / `Overloaded` / `PermissionDenied`.
- `Unhandled` 응답의 상세 문구는 `SendErrorDetails`(기본 true)로 제어 — false면 고정 문구(정보유출 방어), 서버측 Trace 는 항상 기록.
- **원격 오류는 호출측에서 `RpcFaultException`으로 관찰.**
- **CallId 는 32비트다 — 요청은 64비트 필드를 실을 수 있지만 응답은 `uint` 만 담는다.** `ProcedureCallResponseMessage`/`ProcedureCallErrorMessage` 의 `CallId` 가 `uint` 이므로 수신측은 **0 ~ `uint.MaxValue` 밖의 요청 id 를 거부**하고(음수 포함) 그 피어를 끊는다 — 잘린 응답이 다른 호출의 대기표에 도착하는 것보다 연결 종료가 안전하다. 0 은 one-way 예약이라 왕복 요청에는 쓰이지 않는다. 64비트 응답 id 는 `DS_MessageProtocol` 의 배리언트 확장이 필요하므로 DRPC 단독으로는 넓힐 수 없다(교차 요구).
- **응답·오류의 전송 방식은 요청 MethodId 에 등록된 방식(`MethodDeliveryModes`)을 따른다.**
- **one-way 신호는 `CallId == 0`** — 수신 측 등록표로 판정하지 않는다(ADR-0002 결정 3).

### 수용 기준

- Unknown MethodId(non-one-way) → `UnknownMethod`; Implementation 예외 → `Unhandled`; 상한 초과 → `Overloaded`.
- `Timeout`·`Disconnected` 는 와이어 코드로 전송되지 않고 호출 측 `TimeoutException`·`InvalidOperationException` 로만 관찰된다(코드는 정의만 유지).
- 페이로드 이중 직렬화 제거는 **이번 범위 밖** ([[../../Legacy/Document/05-Decisions/0001-defer-double-serialization|ADR-0001 (Legacy)]] 유지).

## F4 — 메시지 핸들러 라우팅 (`DRPCMessageHandler`)

- 세션 수신 메시지 → 요청/응답/에러별 라우팅.
- 세션 끊김 시 `NotifyDisconnected` → pending 실패 처리와 연결.
- 라이브러리에 `Console.WriteLine` 등 콘솔 의존 금지(이벤트/콜백만).

## F5 — 코드 생성기 (`DRPC.CodeGenerator`)

Roslyn incremental generator. `partial` Hub + Hub 베이스 상속을 탐지해 스텁 생성.

- **탐지**: 클라 `ClientHub`, 서버 `ServerHub` 상속 partial class (명명 정렬 — [[../05-Decisions/0001-hub-naming-and-version-2|ADR-0001]]).
- **Outgoing**: `{Method}Async` **만** 생성(sync `[Obsolete]` 스텁 없음 — ADR-0002 결정 1). OneWay → `SendRPC`, 아니면 `RequestRPC`. 왕복 스텁은 맨 끝 선택 `CancellationToken`(기본 `default`)을 받아 `RequestRPC` 에 전달 — 취소는 대기만 즉시 종료(슬롯 반납·늦은 응답 무시)하고 송신된 요청은 회수하지 않는다. OneWay 는 대기가 없어 토큰을 받지 않는다. 매개변수 없는 스텁도 앞 쉼표 없이 토큰을 받는다.
- **Incoming**: `async Task<byte[]>` 디스패치(`{Name}_Requested`) + 사용자 `partial Task` / `Task<T>` `{Name}_Implementation`. `Validation = true` 면 구현 호출 전 `{Name}_Validate`(partial `Task<bool>`) 게이트를 건다(F14).
- **연결**: 클라 `ConnectAsync(host, port, connectionKey?, ct)`, 서버 `ListenAsync(port, connectionKey?, onConnected, ct)` → `RpcListenHandle`.
- **페이로드**: 메서드별 래퍼 메시지 타입 없이, 매개변수·반환을 `MessageBufferWriter` 에 선언 순서로 이어 붙인다(ADR-0002 결정 4).
  메시지 타입 값만 MessageProtocol 에 위임한다 — `[Message(MessageKind.NonId)]` 은 타입 고정 `Serialize<T>`/`Deserialize<T>`,
  ID 헤더 메시지(Standalone/Group/Generic)는 `SerializeToWriter`/`DeserializeFromReader`(그룹 다형성 보존).
- **진단**: DRPCGEN001 partial / 002 Hub 베이스 / 003 지원 타입·오버로드·`Task` 반환 / 004 명시 methodId 권장(warning) / 005 중복 methodId(error) / 006 OneWay+non-void(error).
  DRPCGEN001 은 실제로 발화해야 하므로 생성기 파이프라인 전제조건에서 `partial` 을 빼고(베이스명에 `Hub` 포함만으로 후보 선별) 판정한다.
- **제네릭 스텁(F12)**: 페이로드 첫 4바이트 = 구성 인덱스(와이어 포맷 불변, HubBase 불변). Outgoing 스텁은 제네릭 메서드 그대로 방출해 내부에서 `typeof(T)` 체인으로 구성별 닫힌 헬퍼에 캐스팅해 넘긴다(선언 밖 조합은 마지막 `else` throw — 런타임 백스톱). Incoming 은 구성 인덱스 `switch` 후 닫힌 타입으로 `_Implementation<T...>` 호출.
- **제네릭 진단**: 007 타입 파라미터 미선언(error) / 008 호출 지점 미선언 타입 인자(error — 미해결 `{Method}Async` 호출을 구조적으로 탐지, 명시 인자·매개변수 추론 모두 검사, 추론 불가 슬롯은 런타임 백스톱에 맡김) / 009 [GenericProcedure] 선언 무효(비제네릭 메서드·슬롯 범위 밖·중복·타입 중복·제약·구성 상한·[GenericMessage] 슬롯에 비-ID-헤더 타입)(error).

### 수용 기준

- 생성 단계: 탐지→수집→연결 배선→Outgoing/Incoming 스텁→페이로드 헬퍼. (레거시 6단계 중 "래퍼 타입 직렬화 생성"단계가 페이로드 인라인으로 흡수됨)
- 서버 Hub 기준 Outgoing=ClientDecls·Incoming=ServerDecls(클라는 반대).
- `DRPC.CodeGenerator` 는 `Microsoft.CodeAnalysis.CSharp` 만 참조한다 — MessageProtocol 생성기·형제 저장소 경로를 참조하지 않는다(F8 잔여 이슈의 구조적 해소).

## F6 — 클라이언트 Hub·연결 (`DRPC.Client`)

- Hub 베이스 `ClientHub<TSPD, TCPD>`(`DRPC.Client.Network`) + `RpcClient.ConnectAsync` — 2.0.0 의 `RudpConnector` 가 `IMessageChannel` 을 노출한다.
- 세션 어댑터 클래스는 두지 않는다: 2.0.0 `RudpSession(channel, converter, handlerFactory)` 을 `HubSessionFactory.CreateRudpSession` 이 조립한다. `LiteNetLib` 직접 참조 없음.
- 실패 시 `InvalidOperationException("Failed to connect to server.")`.

## F7 — 서버 Hub·리스너 수명 (`DRPC.Server`)

- Hub 베이스 `ServerHub<TSPD, TCPD>`(`DRPC.Server.Network`) + `RpcHost.ListenAsync`(2.0.0 `RudpListener.Accepted`); peer마다 Hub 인스턴스 + `onConnected(hub)` 콜백(예외는 `Trace` 로 격리, 콘솔 의존 없음).
- `RpcHost.ListenAsync` `maxConnections` 오버로드(2.2 이후) — 동시 수락 연결 상한(연결 고갈 공격 방어). 초과 접속은 즉시 거부되고 수락은 계속된다(Communication 2.0.1 `MaxConnections`).
- `ListenAsync` → `Task<RpcListenHandle>`(`IAsyncDisposable`): 리스너 Stop/Dispose + CT cancel, 등록 peer 정리.
- `RpcListenHandle.ListenTask`는 **관찰 가능하게** 노출/완료 보장(레거시 미관찰 이슈 해소).

## F8 — NuGet 패키징·게시 (완료)

- `Source/` 5개 라이브러리, TFM `netstandard2.1`(CodeGenerator 는 netstandard2.0), `IsPackable=true` (CodeGenerator는 `DevelopmentDependency`).
- 버전은 루트 `Directory.Build.props`(`MessageProtocolPackageVersion`·`CommunicationPackageVersion` 포함).
- 태그 `v*` → GitHub Actions pack·publish — 이미 존재하던 `.github/workflows/nuget-publish.yml`(런 이름 "NuGet Publish")가 그 동작이다.

### 채택: MessageProtocol 3.0.0 (2026-09-11, DRPC 릴리스 아님)

- 파괴 변경 마이그레이션 — 구문법 4종 메시지 속성·`MessageCategoryAttribute` 제거에 따른 전면 이전. 기존 명시 ID 불변(DRPC 0/1/2, Sandbox 11/60/61), 카테고리 계열별 배분(DRPC=Category1, Sandbox 게임=Category2 — 배분표는 [[../03-Reference/Public-API|Public-API]]), 생성기 `AttributeReferences` 신문법 `[Message]`+`MessageKind` 해독 교체, 신규 인식 테스트 1건 추가(총 133). DRPC 패키지 버전은 무변동(2.13.0).

### 게시 상태 (2.10.0)

- `v2.10.0` 태그 푸시 → run 34166254578 success, 5개 패키지 NuGet push 승인(5/5)·flatcontainer 색인 확인.
- 내용: 호출별 타임아웃 정책(`[RemoteProcedure(TimeoutMs)]` + `RequestRPC` TimeSpan? 오버로드 + DRPCGEN010/011). minor.
- `Source/Directory.Build.props` `<Version>` 2.10.0(릴리스 커밋 `e091aaf`).

### 게시 이력: 2.9.2

- `v2.9.2` 태그 푸시 → run 34165482893 success, 5개 패키지 NuGet push 승인·flatcontainer 색인 확인.
- 내용: MessageProtocol 2.3.4 → 2.3.7 채택(KI-41 안내형 와이어 거부 등) + 신뢰 경계 회귀 테스트. patch.
- `Source/Directory.Build.props` `<Version>` 2.9.2(릴리스 커밋 `4f97d3d`).

### 게시 이력: 2.9.1

- `v2.9.1` 태그 푸시 → run success, 5개 패키지 flatcontainer 확인(전부 HTTP 206).
- 내용(patch — 공개 API 무변화): 송신 핫패스 중간 배열 제거 + Communication 2.4.0 채택.
- `Source/Directory.Build.props` `<Version>` 2.9.1(릴리스 커밋 `fd090aa`).

### 게시 상태 (2.9.0)

- `v2.9.0` 태그 푸시 → run success, 5개 패키지 flatcontainer 확인(전부 HTTP 206).
- 내용: 형제 제안 P4 운영 신호(`ActiveConnectionCount`·`LastDisconnectReason`) + MessageProtocol 2.3.4 채택.
- `Source/Directory.Build.props` `<Version>` 2.9.0(릴리스 커밋 `ca98c88`).

### 게시 상태 (2.8.0)

- `v2.8.0` 태그 푸시 → run success, 5개 패키지 flatcontainer 확인(전부 HTTP 206).
- 내용: `SendErrorDetails` 노브(Unhandled 정보유출 방어) + 서버측 항상 Trace.
- `Source/Directory.Build.props` `<Version>` 2.8.0(릴리스 커밋 `7355010`).

### 게시 상태 (2.7.0)

- `v2.7.0` 태그 푸시 → run success, 5개 패키지 flatcontainer 확인(전부 HTTP 206).
- 내용: 형제 제안 P3 채택 — `CreateRudpSession` 큐 옵션(`MessageQueueOptions`: FrameTimeout·MaxFrameLength 등) 통과.
- `Source/Directory.Build.props` `<Version>` 2.7.0(릴리스 커밋 `4758919`).

### 게시 상태 (2.6.0)

- `v2.6.0` 태그 푸시 → run success, 5개 패키지 flatcontainer 확인(전부 HTTP 206).
- 내용: `AuthorizeRequestAsync` 호출 권한 훅 + `RpcErrorCode.PermissionDenied`(6) + 형제 3차 채택(Communication 2.3.0·MessageProtocol 2.3.2).
- `Source/Directory.Build.props` `<Version>` 2.6.0(릴리스 커밋 `f8e613d`).

### 게시 상태 (2.5.0)

- `v2.5.0` 태그 푸시 → run 34152401923 success, 5개 패키지 flatcontainer 확인(전부 HTTP 206).
- 내용: 형제 2차 채택(Communication 2.2.1 — CRC32c 무결성, MessageProtocol 2.3.1) + `RpcEndpointOptions`·`ConnectWithOptionsAsync`/`ListenWithOptionsAsync`(옵션 일괄 지정, null-모호성 없는 별명 메서드).
- `Source/Directory.Build.props` `<Version>` 2.5.0(릴리스 커밋 `314890d`).

### 게시 상태 (2.4.0)

- `v2.4.0` 태그 푸시 → run 34151310315 success, 5개 패키지 flatcontainer 확인(전부 HTTP 206).
- 내용: 왕복 RPC 호출자 취소 — 스텁 전부(일반·제네릭) 맨 끝 선택 `CancellationToken`, `RequestRPC` 취소 시 즉시 취소 완료·슬롯 반납·늦은 응답 무시.
- `Source/Directory.Build.props` `<Version>` 2.4.0(릴리스 커밋 `74569f3`).

### 게시 상태 (2.3.0)

- `v2.3.0` 태그 푸시 → run 34150180755 success (Require API key → Pack → Push, 5개 nupkg 푸시).
- 내용: `HubBase.MaxPendingCalls`(outgoing 대기 상한, fail-fast) + `RpcHost.ListenAsync` `maxConnections` 오버로드(연결 고갈 방어) — 리소스 고갈 방어 3종 세트 완성(수신 동시성·송신 대기·수락 연결).
- `Source/Directory.Build.props` `<Version>` 2.3.0(릴리스 커밋 `fab7836`).

### 게시 상태 (2.2.0)

- `v2.2.0` 태그 푸시 → run 34148443218 success (Require API key → Pack → Push, 5개 nupkg 푸시 로그 확인).
- 업로드된 5개 패키지: `DRPC.Attribute`·`DRPC.Shared`·`DRPC.Client`·`DRPC.Server`·`DRPC.CodeGenerator` 모두 2.2.0,
  flatcontainer 인덱스 전부 2.2.0 등재 확인(nupkg blob 유입은 지연 관측 — [[../00-AI/PENDING|PENDING]]).
- 내용: 형제 스택 채택(Communication 2.0.1 — RUDP 흐름제어·프레임 상한·ConnectTimeout, MessageProtocol 2.3.0) + `RpcClient.ConnectAsync` 연결 타임아웃 오버로드.
- `Source/Directory.Build.props` `<Version>` 도 2.2.0 으로 갱신(릴리스 커밋 `046a9a0`) — 태그가 권위이나 기본값도 일치.

### 게시 상태 (2.1.0)

- `v2.1.0` 태그 푸시 → run 34136624883 success (Require API key → Pack → Push, 모든 스텝 ✓).
- 업로드된 5개 패키지: `DRPC.Attribute`·`DRPC.Shared`·`DRPC.Client`·`DRPC.Server`·`DRPC.CodeGenerator` 모두 2.1.0,
  flatcontainer 등록 + nupkg HTTP 200 확인(유입 지연 약 4분 — 정상).
- `Source/Directory.Build.props` `<Version>` 도 2.1.0 으로 갱신(릴리스 커밋 `1edd8f3`) — 태그가 권위이나 기본값도 일치.

### 게시 상태 (2.0.0)

- `v2.0.0` 태그 푸시 → run 33979153588 success (Require API key → Pack → Push, 모든 스텝 ✓).
- 업로드된 5개 패키지: `DRPC.Attribute`·`DRPC.Shared`·`DRPC.Client`·`DRPC.Server`·`DRPC.CodeGenerator` 모두 2.0.0,
  registration `upper=2.0.0` 이고 flatcontainer nupkg HTTP 200.
- 워크플로는 태그에서 버전을 뽑아 `-p:Version`·`-p:PackageVersion` 으로 주입하므로 `Source/Directory.Build.props` 의
  `<Version>` 은 로컬 기본값일 뿐이다(태그가 권위).
- 유입(ingestion) 지연: 푸시 직후 몇 분간 flatcontainer·검색 API 가 구버전만 보여도 정상 — registration 으로 판정한다.

### 수용 기준

- 레거시 잔여 이슈였던 **CodeGenerator↔MessageProtocol CI pack 실패**가 재발하지 않는 구조 — 생성기가 형제 저장소 경로를 전혀 참조하지 않으므로 저장소 단독 pack 이 성립한다.
- 태그 `v*` → GitHub Actions publish 워크플로는 **미구현**(범위 밖).

## F9 — Sandbox 데모 (`Sandbox/*`, 비배포)

- `Sandbox.Contracts`(계약·메시지) / `Sandbox.Server` / `Sandbox.Client`, TFM net10.0.
- Analyzer 규칙: `MessageProtocol` 패키지 참조는 `Sandbox.Contracts` 만 한다(NuGet 기본 PrivateAssets 가 analyzers 를 전파하지 않음 → Client/Server 로 안 퍼진다). Client/Server 는 `DRPC.CodeGenerator` 를 `OutputItemType=Analyzer` 로만 참조.
- 기본: `127.0.0.1:9050`, key `sandbox-key`. 두 실행 파일 모두 `--port <n>`(1~65535, 기본 9050, 잘못된 값은 종료 코드 2)을 받으므로 한 대에서 여러 인스턴스를 띄울 수 있고 `mixed-version-check.sh` 가 케이스마다 빈 포트를 쓸 수 있다. 데모 내용: 기본 ReliableOrdered 호출, `Sequenced`/`ReliableUnordered` 오버라이드, OneWay, DTO(NonId) 왕복, 양방향 역호출, 그룹 다형성(`ShoutChatLine`), 검증 게이트(`TransferGold` — F14: 통과 호출은 구현 실행, `amount <= 0`·동일 플레이어 이체는 `_Validate` false → 코드 7 거부 관찰), stdin 종료. **stdin 이 리다이렉션되면(EOF 즉시 도달) 종료하지 않고 강제 종료될 때까지 대기한다** — 하네스·CI 가 클라이언트를 띄우기 전에 서버가 사라지는 경쟁을 없애고, stdin 을 붙잡아 두는 `sleep` 프로세스도 필요 없앤다.
- 혼용 배포 실측(`Sandbox/mixed-version-check.sh [baseline-tag]`): 케이스마다 빈 UDP 포트를 **동적으로 할당**해 두 역할에 `--port` 로 넘기고(고정 9050 폴링·케이스 사이 `sleep` 없음), 기준 태그 트리는 임시 복사본에서 9050 리터럴·stdin 종료 형태만 바꿔 빌드한다(RPC 코드는 태그 그대로). 준비는 로그의 `RUDP listener running (...:port` 를 폴링해 확인하고, 클라이언트는 종료 코드 0 이어야 하며, 통과 케이스 수를 `passes == 2` 로 코드에서 강제한다. `baseline-tag` 가 워킹트리와 같은 커밋이고 `Source`/`Sandbox` 에 미커밋 변경도 없으면 "검사할 혼용 버전이 없다"로 **즉시 실패**한다.

## F10 — Template (`TemplateSource/`, 비배포)

- 계약·Hub·생성기 사용 최소 템플릿(앱 스캐폴드 용도).

## F11 — 테스트 인프라 (`Test/*`)

| 단계 | 프로젝트 | 내용 | 결과 |
| ------ | ---------- | ------ | ------ |
| 단위 (P0) | `Test/DRPC.Shared.Tests` | CallId·타임아웃·동시성 상한·오류 3종·one-way(CallId 0)·전송 매핑·핸들러 라우팅 | 19 통과 |
| 생성기 (P1) | `Test/DRPC.CodeGenerator.Tests` | DRPCGEN001–006, 생성 형태(Async 전용·`[Obsolete]` 금지·페이로드 인코딩·NonId/Group 경로), 생성 결과 컴파일 | 22 통과 |
| 루프백 E2E (P2) | `Test/DRPC.E2E.Tests` | 실제 RUDP(127.0.0.1) 왕복: 기본/오버라이드 전송·OneWay·DTO·양방향·UnknownMethod·Unhandled·타임아웃·ListenTask/끊김 + 생성 산출물 형태(리플렉션: Async 전용·접속 팩토리 서명·후킹 배치) | 17 통과 |

---

## 재구축 결정 (레거시 잔여의 자연 해소)

재구축이므로 레거시가 호환 때문에 미룬 항목을 **지금 확정**한다. 이견 시 ADR(`Document/05-Decisions/`)로 기록.

| 레거시 잔여 | 재구축 결정 |
| ------------- | ------------- |
| `DRPC.Server.Netwrok` 오타 | `Network`로 철자 정정 (신규 네임스페이스) |
| Hub 명명 혼동 (클라=ServerHub 등) | **결정(2026-08-31)**: 소유 주체 기준 정렬 — 클라 측 `ClientHub`(DRPC.Client), 서버 측 `ServerHub`(DRPC.Server). 레거시 별칭 제거 |
| 전송 스택의 신뢰도 enum 을 계약에 재사용 | **결정(2026-09-05)**: `DRPC.RpcDeliveryMode` 자체 정의 + `RpcDeliveryMap` name-based 매핑 — 2.0.0 에서 개칭·이동된 외부 열거형에 계약을 묶지 않는다(구 이름은 ADR-0002 에 기록) |
| 메서드별 래퍼 메시지 타입(`{Method}_Paramter`) | **결정(2026-09-05)**: 래퍼 타입 폐기, flat 페이로드 인코딩(오타 교정 자체가 무효화됨) |
| sync Outgoing `[Obsolete]` 생성 | **결정(2026-09-05)**: Async 전용 — 오픈 이슈 1 해소 |
| one-way 를 수신 측 등록표로 판정 | **결정(2026-09-05)**: `CallId == 0` 만 신호, `OneWayMethodIds` 폐기 |
| 암시 MethodId 를 선언 순서로 할당 | **결정(2026-09-11)**: 이름 해시(FNV-1a, FQN+메서드+시그니처)로 변경 — 순서 재배치에도 와이어 id 안정, DRPCGEN004 폐기, 충돌은 DRPCGEN005 차단 |
| Template 계약 파일명 오타 | 보류(F10 범위 밖) |
| 버전 `1.1.0` | **결정(2026-08-31)**: `2.0.0` 출발 |

근거: [[../05-Decisions/0001-hub-naming-and-version-2|ADR-0001]] (명명·버전), [[../05-Decisions/0002-async-only-delivery-and-payload|ADR-0002]] (스텁·전송·one-way·페이로드)

## 범위 밖

- 저수준 소켓/전송 구현 (→ DS_Communication)
- 범용 직렬화 엔진 (→ DS_MessageProtocol)
- TemplateSource(F10)
- 페이로드 이중 직렬화·버퍼 풀링 최적화 (측정 후, 형제 합의 필요)
- Communication 수신 핸들러 async 화 (형제 프로젝트 영역)
- 페이로드 와이어 포맷의 버전 간 호환(단방향 인코딩만 보장)

## F13 — 패킷 암호화 (DTLS 1.2 옵트인)

- **위임 구조** — 암호화 구현은 전송 스택(Communication 2.5.0, BouncyCastle DTLS 1.2)에 위임하고 DRPC 는 옵션 표면만 노출한다([[../05-Decisions/0003-dtls-delegation-and-flat-options|ADR-0003]]). `RpcEndpointOptions` 에 TLS 필드를 하나라도 설정하면 `ToTransportOptions()` 가 `RudpTlsOptions` 를 조립해 `RudpTransportOptions.Tls` 로 전달.
- **역할 분리 속성** — 서버: `ServerCertificate`(`X509Certificate2`). 클라: `TlsTargetHost`(SAN/CN 일치) 또는 `TlsCertificateValidation`(핀닝 콜백 — `RudpTlsOptions.GetSha256Fingerprint` 지문 비교 권장). 검증 수단 없는 클라는 서버 인증서 **기본 거부**(fail-closed — Communication 계약 승계).
- **기본 평문** — 미설정(null)이면 기존 동작·와이어 호환 100% 유지(하위호환). **양단 모두 암호화 모드여야 한다**(와이어 비호환 — 평문 끝단은 RUDP 연결까진 성공하지만 어떤 RPC 도 완료되지 않는다, CRC32c 와 동일 표기 계약).
- **시점** — 연결 확립(키 수락) 후 DTLS 핸드셰이크를 완료한 뒤에만 채널을 전달한다(핸드셰이크 상한 기본 15초 — Communication 기본값 승계, DRPC 표면에는 미노출). 실패·상한 초과는 연결 실패로 확정.
- **미노출** — `HandshakeTimeout` 등 세부 노브는 Communication 기본값으로 충분하다고 판단해 DRPC 표면에서 제외(필요 시 옵션 추가는 순수 가산).
- Sandbox `--tls`(서버: 자가서명 인증서 생성·지문 출력, 클라: `--tls <지문>` 핀닝) — 수동 왕복 확인 경로.

### 수용 기준

- E2E(실제 RUDP 소켓): 핀닝 왕복·TargetHost 왕복·핀 불일치 거부·검증 수단 없음 거부(fail-closed)·평문 클라이언트 비호환 5건 통과.

## F14 — 구현 전 검증 게이트 (`Validation` 옵트인)

- **옵트인** — `[RemoteProcedure(Validation = true)]` 만 게이트가 켜진다(기본 false — 기존 생성 텍스트·와이어 불변). 제네릭 메서드도 같은 `[RemoteProcedure]` 속성으로 지정한다(`[GenericProcedure]` 는 타입 슬롯 선언 전용이라 속성을 두지 않는다).
- **계약** — 사용자는 `private partial Task<bool> {Name}_Validate(매개변수 원본과 동일)` 을 구현한다(제네릭은 `{Name}_Validate<T...>` 열림 partial 하나, 디스패치는 구성별 닫힌 타입으로 호출). 디스패치가 `_Implementation` 호출 전 `await` 하고 **true 를 반환해야만** 구현을 호출한다 — 인자 수준 사전 검증(권한·범위·상태 체크) 용도.
- **실패 경로** — false 시 `DRPC.Shared.RpcValidationFailedException`(서버 내부 신호) → 허브가 `RpcErrorCode.ValidationFailed`(7) 오류 응답으로 변환, 클라는 `RpcFaultException.ErrorCode == 7` 로 관찰. one-way 는 응답 채널이 없어 구현을 조용히 스킵. 예상된 거부이므로 `Unhandled` 트레이스에 남지 않는다.
- **Fail-closed** — `Validation = true` 인데 `_Validate` partial 를 구현하지 않으면 partial 선언이 컴파일에서 소택되어 호출 지점이 컴파일 에러로 실패한다(검증 누락이 조용히 통과되는 일 없음).

### 수용 기준

- 생성기 형태 테스트 4건: 게이트 방출·partial 선언 동반·미구현 컴파일 실패·미지정 시 무방출(일반+제네릭 구성별).
- E2E(실제 RUDP 루프백) 3건: 통과 시 구현 호출·false 시 구현 미호출 + 코드 7·제네릭 구성별 게이트. `dotnet test` 총 131개 통과.

## 3.8 확장 — 협상·취소·관측성·다중 엔드포인트 (라운드 2 기능, 현재 구현)

`v3.8.0` 의 add-only 확장 5종. 레거시(F1–F14) 명세 위에 얹히며, 기본값에서는 와이어·바이트 레이아웃이 3.7.0 과 같다.

### 피어 계약·기능 협상 (hello/ack, id 3·4) — 옵트인

- 생성된 `RegisterRpcHandlers()` 가 등록표를 게시한 뒤 `PublishContract(descriptor)` 를 호출한다. descriptor 는 두 계약 인터페이스의 `MethodId=시그니처해시` 를 정렬 집계한 문자열이고, 허브가 FNV-1a 64 로 16 hex 해시를 만든다(`RpcContract.Version` = 2).
- hello 송신은 `RpcEndpointOptions.EnableFeatureNegotiation`(기본 `false`)일 때만. 기본값에서 hello 는 한 번도 나가지 않고 **ack 은 피어가 hello 를 보냈을 때만** 나간다 — 3.7.0 피어는 id 3 을 역직렬화하지 못해 세션을 스스로 끊으므로 이것이 혼용 배포 안전의 근거다(`Sandbox/mixed-version-check.sh` 가 직전 태그 트리와 양방향 실측).
- **수신은 옵션과 무관**하다: 남이 보낸 hello 는 항상 ack 로 답하고 그 피어의 기능을 활성화한다(hello 를 보내는 빌드는 id 3·4 를 아는 신버전뿐이다).
- 활성 기능은 양쪽 `FeatureFlags` 의 **교집합**이며 `HubBase.PeerFeatures`(허브 인스턴스 상태)로 읽는다 — 옵션 객체는 피어마다 공유되므로 협상 결과를 담지 않는다(`RpcEndpointOptions.PeerFeatures` 는 호환용으로 남아 있으나 항상 `None`).
- 버전·해시 불일치는 호출을 막지 않는다: `rpc.peer.contract_mismatch` 카운터 + Trace 1회, `RejectContractMismatch = true` 일 때만 접속 종료(이때 ack·hello 를 보내지 않는다). 계약 게시와 hello 도착이 동시에 일어나도 비교는 **정확히 한 번** 확정된다(평가 게이트 — 두 진입점 중 늦은 쪽이 반드시 완결한다).

### 취소·데드라인 예산 (V2 요청 id 5·cancel id 6)

- `Cancellation`/`DeadlineBudget` 이 협상된 쌍에서만 V2 요청을 쓴다. 송신 측은 대기 종료 후 cancel 을 **최대 1회** 보낸다(중복 없음).
- 수신 측은 수신한 `DeadlineUnixMs` 로 `CancellationTokenSource` 를 만들고 cancel 도착 시 취소한다. 예산이 이미 0 이면 구현을 실행하지 않고 `Timeout` 으로 답한다.
- 응답은 **정확히 1회**: 피어 취소로 끝난 호출은 `Cancelled`(8), 예산 초과는 `Timeout`(와이어 코드). 슬롯은 어느 경로에서든 회수된다.
- `CallContext = true` 허브는 `RpcCallContext`(CallId·`CancellationToken`·`Deadline`)를 AsyncLocal 로 받는다. 토큰 취소 사유는 원격 cancel, 예산 만료, 세션 끊김 셋이다.
- **호출 id 계약**: 왕복 요청 id 범위는 `1 ~ uint.MaxValue`(0 은 one-way). 수신측은 범위를 벗어난 V2 요청을 거부하고 피어를 끊으며(응답 id 가 32비트라 잘림이 상태를 망칠 수 있다), 같은 id 가 이미 in-flight 면 두 번째 요청을 `ValidationFailed` 로 거부한다 — 살아 있는 호출의 상태·토큰·대기표는 바뀌지 않는다. 수신 상태 등록은 **권한 확인 이전**에 일어나므로, 훅이 결정하는 동안 도착한 cancel 도 구현에 전달된다.

### 관측성 (`Meter("DRPC")`·`ActivitySource("DRPC")`)

- 수신 디스패치가 시작·완료·오류·거절 지점에서 계측하고, 리스너가 없으면 `Enabled`/`HasListeners` 검사만 하고 끝난다(수신 경로 할당 0). 이름표·태그·카디널리티 상한은 [[../03-Reference/Observability|Observability]].
- 부분 수집기(일부 계측기만 구독) 일관성: 시작을 보고하지 않았으면 완료·소요시간·활성 게이지도 보고하지 않는다 — 시작 없는 완료나 음수 활성 게이지가 나오지 않는다.

### 다중 엔드포인트·재접속·수신자 필터

- `RpcEndpointOptions.Endpoints` 후보를 순서대로 시도하고 `ReconnectPolicy.MaxAttempts`(연속 **접속 실패** 수)로 백오프한다. 성공한 커넥션은 `RpcClient.CurrentEndpoint` 로 읽는다.
- `ReceiverFilter`(기본 `null` = 방송 불변)는 one-way 송신의 수신자 술어다. 필터 예외는 송신을 실패시키지 않고 그 수신자만 제외한다.

### 수용 기준

- 기본 옵션 빌드가 3.7.0 피어와 양방향 호출 성공(`mixed-version-check.sh` PASS).
- 기본값에서 hello 전송 0회·`PeerFeatures == None`, E2E 3건이 고정한다.
- 같은 옵션 객체를 공유하는 두 피어가 서로 다른 `PeerFeatures` 를 유지하고 옵션 값은 `None`.
- 범위 밖 call id·중복 call id·권한 확인 중 cancel 각각을 고정하는 단위 테스트가 있다.

## 3.9 확장 — 피어 신원·세션 재개 (F06·F08)

두 기능 다 **옵트인**이다. 옵션을 주지 않은 허브는 3.8.3 과 같은 바이트·같은 동작이며, `Sandbox/mixed-version-check.sh` 가 계속 v3.7.0 양방향을 검사한다. 버전 판단 근거는 [[../05-Decisions/0007-peer-identity-and-session-resume|ADR-0007]](`3.9.0`, 순수 추가 와이어).

### 피어 신원 — 앱 신원 핸드셰이크 (id 7·8, 비트 0x4) — 옵트인

- 신원은 **애플리케이션 신원**이다 — 피어 ID·역할 같은 논리 식별자. 전송 계층 인증(mTLS·인증서 회전)은 DS_Communication 소관이므로 RPC 는 그것을 소비만 하고 중복 구현하지 않는다(이번 라운드 COM 변경 없음). 암호학적 보장이 필요하면 DTLS 와 COM 인증을 함께 켜야 한다.
- 새 기능 비트 `RpcPeerFeatures.PeerIdentity`(0x4)를 hello/ack 교집합으로 협상한다. **비트를 광고한 피어에게만** `RpcPeerIdentityMessage`(id 7)가 나가고, 응답은 `RpcPeerIdentityAckMessage`(id 8, `Accepted`+`Reason`)다. hello 메시지 레이아웃은 손대지 않았다 — 3.7/3.8 피어의 역직렬화가 깨지지 않게 하려는 의도적 선택(ADR-0007 결정 2).
- 클라이언트는 `RpcEndpointOptions.PeerIdentity` 에 `PeerId`/`PeerRole` 을 주면 ack 를 받은 뒤 `HubBase.IsPeerIdentityVerified = true` 가 된다. 신원 옵션을 켜면서 `EnableFeatureNegotiation` 을 끄면 `AttachEndpointOptions` 가 즉시 던진다(거부만 하는 리스너를 조용히 만들지 않기 위해서).
- 서버는 `AllowedPeerIds`/`AllowedPeerRoles` 로 검증한다(ordinal, 대소문자 구분). 목록이 하나라도 있으면 검증이 **필수**가 되고, `RequirePeerIdentity = true` 는 목록 없이도 신원 제출 자체를 요구한다.
- 거부는 조용하지 않다: `RpcPeerIdentityAckMessage(false, 사유)` 를 **flush 한 뒤** 연결을 끊는다. 사유는 수신 측 `PeerIdentityRejectionReason` 과 발신 측 `RpcPeerIdentityAckMessage.Reason` 에 남는다 — "왜 끊겼는지"가 와이어에 있어야 하기 때문이다.
- 위조·주입 방어: 비트를 광고하지 않은 피어가 신원 프레임을 보내면 거부하고, 한 세션에 신원을 두 번 보내도 거부한다. 검증이 끝나기 전에 도착한 수신 호출은 `PermissionDenied`(6) 로 거부한다.
- 허용되지 않은 신원을 제출한 쪽도 ack 를 받으므로 거부 사실을 알 수 있다(기록 후 연결 종료, `Disconnected` 1회).
- 신원은 연결마다 새로 협상한다 — 재개로 새 세션이 붙으면 이전 신원은 상속되지 않는다.

### 세션 재개 — 끊김 후 호출 정책 (F08) — 옵트인

- `RpcEndpointOptions.SessionResume` 을 주면 그 허브는 재개 가능해진다(`HubBase.IsSessionResumeEnabled`). 옵션이 `null` 이면 지금까지처럼 **곧바로 최종 끊김**이다.
- 끊김 시 정책 두 가지: **기본값 (b) `FailNonIdempotent`** — 대기 중인 호출을 전부 `RpcFaultException(callId, SessionLost, 사유)` 로 종결한다. (a) `ResendIdempotent` 는 `IsIdempotent`(
  `Func<hubTypeName, methodId, bool>`)가 true 인 호출만 재전송하고 나머지는 (b) 와 똑같이 `SessionLost` 로 끝낸다. 멱등 판정을 기본값으로 낙관하지 않는 이유는 이중 실행 위험이다.
- 재연결은 **COM 에서 온다**: `RpcSessionResumeDriver` 가 `ReconnectingConnector<T>` + `ReconnectPolicy` 로 다시 dial 하고, 성공하면 **같은 허브 인스턴스**에 `ReattachSession(ISession)` 으로 새 세션을 붙인다. 호출자가 쥔 허브 참조가 살아 있어야 하므로 핸들이 갈아치우지 않는다.
- 재개 중에는 `Disconnected` 가 즉시 울리지 않는다(성공: 계속, 포기: `SessionLost` + `Disconnected` **1회**). 재개를 켜지 않은 허브는 지금처럼 즉시 `Disconnected` 다. 명시적 `Disconnect()` 는 재개보다 우선한다(터미널).
- 예산은 호출에 속한다: 끊긴 시간이 예산을 되돌려주지 않고, 재전송은 남은 데드라인으로 V2 요청을 다시 만든다. 끊긴 동안 만료된 호출은 재전송 대신 `TimeoutException` 이다.
- 재전송은 **같은 callId**·최초 레이아웃(V1/V2)을 유지하고, 새 세션에서 계약·기능·신원을 처음부터 다시 협상한다.
- 재전송은 **협상이 끝난 뒤에** 나간다. 재개 직후 바로 쏘면 신원을 요구하는 리스너(`RequirePeerIdentity`)가 아직 검증 전인 요청을 `PermissionDenied`(6)로 거부한다 — 그래서 재개는 hello 만 보내고, 계약·기능·신원 협상이 끝나는 시점에 대기 호출을 풀어 놓는다.
- 재전송이 싣는 예산은 **그 호출이 처음 실었던 와이어 데드라인**이다(제1 시도가 데드라인을 실었는지 `ResendDescriptor` 에 기록). 재협상 결과를 다시 읽지 않으므로, 새 세션의 기능 교집합이 달라도 남은 예산이 0 으로 사라지거나 되살아나지 않는다.
- 관측: `rpc.connections.active` 는 상태 전이로 이동한다(재개 성공 재증가·포기 시 감소), 검증 안 된 신원 거부는 `rpc.requests.dropped`(`identity_unverified`), 재전송 실패는 `rpc.calls.failed`(`resend_failed`)로 보인다.
- 구버전 공존: 옵션을 쓰지 않으면 재개 경로는 존재하지 않는다 — 재전송 사전조차 할당되지 않아 요청 경로에 추가 할당이 없다.

### 수용 기준

- `PeerIdentityTests` 10건: 제출·ack 검증, 허용 목록 수용, 거부(aack flush + 끊김 + 사유 전달), 신원 미광고 피어 거부(호출 거부 `PermissionDenied`), 비트 밖 신원 거부, 중복 신원 거부, 신원 미광고 피어에 프레임 연송, 옵션 없이 신원 설정 시 예외.
- `SessionResumeTests` 8건: 멱등 재전송(같은 callId), 비멱등 `SessionLost`, 끊긴 동안 만료 → `TimeoutException`(재전송 0), 포기 시 `SessionLost` + `Disconnected` 1회 + 이후 재개 불가, 옵션 없이는 즉시 끊김, 새 세션에서 협상·신원 재수립, 재개 옵션 유무로 재개 가능성 판정.
- 하위호환: 옵션 미사용 기본 빌드가 3.7.0 피어와 양방향 호출 성공(`mixed-version-check.sh` PASS), `--filter AllocationBudget` 6건 무변경 통과.

## 3.10 확장 — 전송 선택: TCP (감사 `RPC-F09`)

`3.9.0` 위에 얹힌 **순수 추가**다. `RpcEndpointOptions.Transport` 를 주지 않은 배포는 3.9.0 과 같은 와이어·같은 동작이며(기존 330 테스트 그대로 통과), TCP 경로는 DS_Communication 3.2.2 의 `TcpConnector`/`TcpListener`/`TcpSession` 위에서 돈다. 버전 판단 근거는 [[../05-Decisions/0008-tcp-transport-selection|ADR-0008]](`3.10.0`).

### 표면

- `RpcTransport`(`DRPC.Shared.Network`) — `Rudp = 0`(기본)·`Tcp = 1`. `RpcEndpointOptions.Transport` 로 선택하고, TCP 전용 TLS 는 `RpcEndpointOptions.TcpTls`(`TcpTlsOptions`)에 둔다. RUDP 의 DTLS 클러스터(`ServerCertificate`/`TlsTargetHost`/`TlsCertificateValidation`/`TlsAllowNameOnlyCertificateMatch`)는 TCP 에서 쓰지 않는다 — TLS 설정 경로가 둘로 갈리지 않게 하려는 의도다.
- 옵션 번들은 전송별로 하나씩이다: `ToTransportOptions()`(RUDP)는 `Transport = Tcp` 에서, `ToTcpTransportOptions()`(TCP)는 `Transport = Rudp` 에서 `InvalidOperationException` 을 던진다. 조용히 다른 전송의 설정을 읽지 않는다.
- 세션 팩토리 — `HubSessionFactory.CreateTcpSession(IByteChannel, IHubBase[, MessageQueueOptions])` 가 `new TcpSession(channel, Converter, session => new DRPCMessageHandler(session, hub), queueOptions)` 를 만든다. 허브는 전송을 모른다(`HubBase` 는 `ISession` 만 받는다) — RUDP/TCP 가 같은 라우팅·오류·관측 코드를 그대로 쓴다.
- 진입점 — `RpcClient.ConnectTcpAsync<THub>(host, port, RpcEndpointOptions, Func<IByteChannel,THub>, ct)`, `RpcHost.ListenTcpAsync<THub>(port, RpcEndpointOptions, Func<IByteChannel,THub>, onConnected, ct)`. 생성 스텁 `ConnectAsync`/`ListenAsync`(옵션 오버로드)는 `options.Transport` 로 분기한다(3줄) — 소비자는 전송을 몰라도 되고, 전송별 위임 타입(`IMessageChannel` vs `IByteChannel`)은 스텁이 흡수한다. 기존 `Func<IMessageChannel,THub>` 오버로드는 그대로 남아 있다(소스·바이너리 호환).

### 특성·제약 (전송별 계약)

| 항목 | RUDP (기본, 3.9.0 그대로) | TCP (`Transport = Tcp`) |
| ---- | ---------------------- | ---------------------- |
| 전달 보장·순서 | `RpcDeliveryMode` 4종이 의미를 가진다 | 스트림이라 **항상 신뢰·도착 순서**. 모드 지정은 받아들이되 관측 차이가 없다 |
| 재개(`SessionResume`) | 지원(ADR-0007) | **없음** — `NotSupportedException`. 스트림 연결에는 재개 훅이 없다 |
| 연결당 스트림 | 다중 스트림(`StreamMultiplexer`) | **1개**(TCP 스트림 하나) |
| 프레이밍 | datagram 경계 | 4바이트 길이 접두사(Communication `MessagePipeline`) |
| keep-alive | Communication RUDP 설정 | `TcpTransportOptions.KeepAlive` — Communication 기본값(활성·60s·15s·4회) **재사용**, DRPC 노출 없음 |
| 무결성(`EnableCrc32c`) | 옵트인 CRC32c | `NotSupportedException`(TCP 가 이미 체크섬) |
| 연결 키 | 지원(인증 아님) | **무시**(문서화) — datagram 키 개념이 없다. RUDP 와 설정을 공유해도 기동된다 |
| 끊김 판정(`DisconnectTimeoutMs`) | 하트비트 타임아웃 | `NotSupportedException` — EOF/RST·keep-alive 가 판정 |
| 암호화 | DTLS 1.2(RUDP TLS 클러스터) | **TLS 1.2/1.3**(`TcpTls`), 핸드셰이크 완료 후에만 채널 전달 |
| 연결 상한 | `MaxConnections`(기본 1024, 0=무제한 → `int.MaxValue`) | 같은 값(0=무제한 → `null` — 전송이 0 을 거부한다) |
| 수신 거절 | 키/필터/상한 | 상한·TLS 검증. 핸드셰이크 실패 채널은 허브가 되지 않고 게이지에도 잡히지 않는다 |
| 압축 | Communication 옵션(기본 off) | 같은 계층·같은 기본값 |

- **전송 혼용은 fail-closed** 다 — TCP 클라이언트는 RUDP 리스너에 붙으면 `InvalidOperationException`(시도 소진)으로 끝나고 무응답 대기로 남지 않는다. `mixed-version-check.sh` 는 RUDP 기본 경로만 검사한다.
- **거부 표면의 목적은 조용한 무시 금지**다. RUDP 전용 옵션을 TCP 에서 그냥 버리면 배포자는 보안/타임아웃을 걸었다고 믿게 되므로, 명시 설정은 전부 예외로 알린다(예외 목록: `EnableCrc32c`, `DisconnectTimeoutMs`, `SessionResume`, DTLS 클러스터, `AllowInsecurePlaintextDefaults = false`). 예외는 `ToTcpTransportOptions()` 호출 시점(=연결/리스너 시작 직전)에 난다.
- 관측: 전송과 무관하게 같은 계측기 이름(`rpc.connections.active` 등)을 쓰고, 태그도 그대로다 — 대시보드를 전송별로 쪼개지 않는다.

### 수용 기준

- `TcpTransportTests` **11건 통과**(실제 TCP 루프백): 왕복, 1MB 대용량, 동시 24호출, one-way + 서버→클라 콜백, 핸들러 예외 → `RpcFaultException(Unhandled)` 후 같은 연결로 다음 호출 성공, TLS 핀닝 왕복, TLS 거부(fail-closed + 연결 회수), 무응답 포트 접속 실패(상한 내), 호출 취소, 기본값·거부 표면 단위 검증, 전송 혼용 실패.
- 기본값 불변: 옵션 미지정 빌드가 기존 330 테스트를 그대로 통과하고, 생성 스텁의 RUDP 분기가 종전 문자열 그대로다(`RpcHubGeneratorTests` 2건이 고정).
- 되돌림 프로브 2건: ① 생성 스텁의 전송 분기를 없애면 TCP 테스트 8건이 실패, ② `RejectRudpOnlySettings()` 호출을 빼면 거부 표면 테스트가 실패.

## 3.11 확장 — 서버→클라이언트 다운로드 스트림 (감사 `RPC-F07` 중 다운로드 방향)

`3.10.0` 위에 얹힌 **순수 추가**다. `RpcEndpointOptions.Streams` 를 주지 않은 배포는 3.10.0 과 **같은 와이어·같은 동작**이며(기존 341 테스트 그대로 통과), 스트림은 DS_Communication **3.2.2** 의 스트림 채널을 **그대로 소비**한다 — 새 전송도, 새 흐름제어도 DRPC 에 없다. 양방향 결정과 제약·실패 모드는 [[../05-Decisions/0016-streaming-rpc|ADR-0016]](`3.11.0`)에 있다.

### 표면

- `RpcEndpointOptions.Streams` (`Communication.Shared.Streaming.StreamOptions?`, 기본 `null`) — Communication 의 스트림 옵션을 그대로 노출한다(`AllowedRoutes`, `MaxConcurrentStreams`, `InitialWindowBytes`, `MaxStreamBytes`, `MaxTotalBytes`, `MaxChunkBytes`). **양 끝**에 필요하고, `EnableFeatureNegotiation = true` 가 필요하며(아니면 `ToTcpTransportOptions()` 가 `InvalidOperationException`), **TCP 전용**이다(RUDP 면 `NotSupportedException`). `AllowedRoutes` 화이트리스트에는 `RpcDownloadStream.Route`(`"drpc/stream/1"`)가 들어가야 한다.
- `HubSessionFactory.CreateQueueOptions(StreamOptions?)` — 옵션을 `MessageQueueOptions` 로 감싼다(`null` 이면 `null`). 생성 스텁의 옵션 오버로드가 `options.Streams` 를 이걸로 세션 팩토리에 넘긴다.
- `RpcPeerFeatures.DownloadStreams`(`0x8`) — `Streams` 가 설정된 엔드포인트만 광고한다. `RpcContract.LocalFeatures` 상수는 그대로(정적 계약)이고, 허브는 인스턴스 속성 `HubBase.LocalFeatures` 로 광고값을 계산한다.
- **생성 스텁** — 핸들러 반환형이 `IAsyncEnumerable<T>` 면 계약이 다운로드 스트림이 된다: 클라이언트 스텁은 `public async IAsyncEnumerable<T> {Name}Async({params}, [EnumeratorCancellation] CancellationToken = default)`, 서버 스텁은 `byte[]` 를 내보내는 `{Name}_Streamed` 핸들러를 `PublishStreamHandlers` 로 등록한다(`__actions` 에는 들어가지 않는다).
- `HubBase.OpenDownloadStreamAsync<T>`(protected — 생성 스텁 전용), `HubBase.PublishStreamHandlers(...)`(protected), `HubBase.LocalFeatures`.
- `DRPCGEN015` — 스트림 메서드는 **제네릭일 수 없다**(닫힌 요소 타입을 선언하라). `OneWay` 는 기존 `DRPCGEN006`(void 반환 요구)이 먼저 막는다.

### 흐름

클라이언트 스텁이 세션에 스트림을 **하나** 열고 요청 프레임 `[methodId][callId][params]` 를 한 번 쓴 뒤 half-close(`CompleteAsync`)한다. 서버는 `Session.StreamOpened` 에서 그 프레임을 읽어 게이트(드레이닝 → 수신 테이블 준비 → 신원 검증 → 권한 → 메서드 조회)를 메시지 경로와 **같은 순서**로 통과시키고, 핸들러가 낸 요소마다 프레임 하나를 쓴 뒤 `CompleteAsync` 한다. 클라이언트는 프레임을 읽어 `T` 로 역직렬화하며 `IAsyncEnumerable<T>` 로 낸다. **신규 메시지 0개** — 요청 헤더와 요소는 스트림 프레임 안에만 있다. 오류는 fault 프레임(`Unhandled`/`ValidationFailed` + 선택적 메시지)으로 와 `RpcFaultException` 이 되고, 취소는 소비자의 열거 중단 → 스트림 abort 로 전파된다.

### 특성·제약 (문서화한 것)

- **TCP 전용.** RUDP 에는 스트림 채널이 없어 `NotSupportedException` 이다(옵션 단계에서 막는다).
- **백프레셔는 Communication 신용 윈도**다(`InitialWindowBytes`). DRPC 는 요소 하나 이상을 미리 버퍼링하지 않는다 — 소비 속도가 생산 속도를 제한한다.
- **취소** — 열거 중단·`CancellationToken` → 스트림 abort(양방향 리셋). 서버 핸들러의 토큰은 **리셋을 관측한 다음 쓰기**에서 발화한다. 핸들러가 다른 `await` 에 매달려 있으면 그 시점까지 실행이 계속된다 — 명시적 한계다(핸들러가 스트림 쓰기에서 대기하는 통상 경로는 즉시 멈춘다).
- **오류** — 핸들러 예외는 `RpcErrorCode.Unhandled`(`SendErrorDetails` 면 예외 메시지), 검증 실패는 `ValidationFailed`. 첫 요소 전에 실패해도 같은 fault 프레임이므로 클라이언트는 "빈 스트림 성공"과 실패를 구분한다.
- **동시성 상한은 `MaxConcurrentIncoming` 이 아니다** — 스트림은 세션 위 별도 채널이라 그 카운터를 잡지 않는다. 상한은 Communication `StreamOptions.MaxConcurrentStreams` 다.
- 요소 직렬화는 기존 MessageProtocol 경로(`RpcPayload`)를 그대로 쓴다 — `[Message]` DTO·제네릭 요소 모두 메시지 경로와 같은 규칙이다.

### 수용 기준

- `Test/DRPC.E2E.Tests/StreamDownloadTests.cs` **11건**(실제 TCP 루프백): 요소 순서·개수(2,000개), 2 MB 단일 요소, 한 윈도를 넘는 다수 요소(200×32 KB), 백프레셔(64 KB 윈도·80×64 KB, 소비를 멈추면 생산도 멈춘다), 중간 실패 → 전달분 뒤 `RpcFaultException(Unhandled)`, 취소 → 소비자 예외 + 생산 중단, 미설정 → `NotSupportedException`, 되돌림 프로브(서버만 `Streams` → 일반 호출 성공), 기능 비트 광고, RUDP+`Streams` → `NotSupportedException`, `Streams`+협상 off → `InvalidOperationException`.
- `RpcHubGeneratorTests` **+3건**: 스텁·요소 페이로드 쌍 배출, `__streams` 등록 + `__actions` 미등록, 제네릭 스트림 `DRPCGEN015`.
- 기본값 불변: 옵션 미지정 빌드가 3.10.0 테스트(341)를 그대로 통과하고, 스트림을 쓰지 않는 허브의 등록 코드는 종전 문자열 그대로다.
- 되돌림 프로브 1건: 생성 스텁의 스트림 분기(`method.IsStream`)를 없애면 스트림 테스트가 컴파일 실패한다.

## 3.12 확장 — 클라이언트→서버 업로드 스트림 (감사 `RPC-F07` 중 업로드 방향)

`3.11.0` 의 다운로드 방향 위에 얹은 **순수 추가**다. 다운로드 경로·와이어는 한 바이트도 바뀌지 않았고, 업로드는 **다른 라우트**(`"drpc/upload/1"`)와 **다른 기능 비트**(`UploadStreams = 0x10`)를 쓴다. 결정 근거: [[../05-Decisions/0016-streaming-rpc|ADR-0016]].

### 표면

- **계약** — 핸들러 인자가 `IAsyncEnumerable<T>` 면 그 메서드가 업로드 스트림이 된다. 새 애트리뷰트는 없다. 인자는 핸들러에서 **한 번만** 열거 가능하다(와이어 순서, 재생 불가).
- **생성 스텁** — 클라이언트: `public async Task {Name}Async({params incl. IAsyncEnumerable<T>}, CancellationToken = default)`(반환형이 있으면 `Task<T>`; 반환값은 업로드가 끝난 뒤의 응답이다). 서버: `{Name}_Uploaded(byte[] __parameterData, IAsyncEnumerable<byte[]> __elements, CancellationToken)` 핸들러를 `PublishUploadHandlers` 로 등록하고 `__actions`/`__streams` 에는 넣지 않는다.
- `HubBase.PublishUploadHandlers(...)`·`HubBase.SendUploadStreamAsync<T>(...)`·`HubBase.ReadUploadElementsAsync<T>(...)`(protected — 생성 스텁 전용). 런타임은 핸들러가 준 `IAsyncEnumerable<byte[]>` 를 요소 코덱 하나로 감싸므로 두 방향이 같은 직렬화 규칙을 쓴다.
- `RpcUploadStream.Route`(`"drpc/upload/1"`), `RpcPeerFeatures.UploadStreams`(`0x10`). `AllowedRoutes` 화이트리스트를 쓰는 배포는 두 라우트를 모두 넣어야 한다.
- `DRPCGEN016` — 업로드로 서비스할 수 없는 형태를 생성 시점에 거부한다: `IAsyncEnumerable<T>` 인자 둘 이상, 제네릭 메서드, `OneWay`, `Validation`, 다운로드 반환 + 업로드 인자. `DRPCGEN015` 는 다운로드 전용으로 남는다.

### 흐름

클라이언트가 업로드 라우트로 스트림을 열고 요청 프레임(`methodId`·`callId`·**비스트림 파라미터만** 직렬화)을 쓴 뒤, 요소마다 `TagElement` 프레임을 하나씩 쓴다. 다 쓰면 half-close(`CompleteAsync`)하고 **응답 프레임 하나**를 읽는다. 서버는 같은 게이트(드레이닝 → 수신 테이블 → 신원 → 권한 → 메서드)를 통과시킨 뒤 핸들러에게 요소 열거를 넘기고, 핸들러가 끝나면 응답 페이로드를 `TagResponse` 로 쓴다. 응답이 곧 메서드의 반환값이므로 업로드 성공/실패가 스트림 리셋에만 의존하지 않는다.

### 특성·제약 (문서화한 것)

- **백프레셔는 다운로드와 같은 신용 윈도**다 — 생산 속도가 소비 속도보다 빠르면 생산자의 `WriteAsync` 가 대기한다. DRPC 는 요소를 미리 당겨오지 않는다.
- **서버가 일찍 멈추면 클라이언트 쓰기가 실패한다.** 핸들러가 다 읽지 않고 반환하면 런타임이 스트림을 abort 하므로 클라이언트는 `RpcFaultException(SessionLost, "…was reset…")` 를 본다 — "다 올렸다"는 착각을 만들지 않는다.
- **취소는 양방향 모두 리셋 하나다.** 클라이언트 `CancellationToken`/열거 중단 → 로컬 abort → 서버 열거 종료(`StreamAbortedException`). 서버 중단 → 리셋 또는 fault → 클라이언트 쓰기 실패.
- **오류** — 핸들러 예외 `Unhandled`, 검증 실패 `ValidationFailed`, 게이트 거부 `Overloaded`/`PermissionDenied`/`UnknownMethod`. fault 를 쓴 서버는 **남은 수신을 배수**한 뒤 닫는다(클라이언트는 업로드를 끝낸 뒤에야 응답을 읽으므로, 먼저 닫으면 답할 수 있는 오류가 쓰기 블록이 된다).
- **상한·재개·전송 제약은 다운로드와 동일**하다 — TCP 전용, 재개 없음, 상한은 `StreamOptions`(`MaxStreamBytes`·`MaxTotalBytes`·`MaxConcurrentStreams`·`MaxChunkBytes`). `MaxConcurrentIncoming` 은 스트림에 적용되지 않는다.
- `EnableFeatureNegotiation = true` 가 필요하고, 한쪽만 `Streams` 를 켜면 스트림 호출만 `NotSupportedException` 으로 fail-fast 한다(기능 비트 교집합).

### 수용 기준

- `Test/DRPC.E2E.Tests/StreamUploadTests.cs` **8건**(실제 TCP 루프백): 요소 순서·개수(2,000개 업로드 → 서버 합계·소비 수), 백프레셔(서버가 150ms 멈추는 동안 32 KB 요소가 8개 이하로만 앞서감), 클라이언트 취소 → 소비자 예외 + 서버 열거 종료, 핸들러 예외 → `RpcFaultException(Unhandled)` + 메시지, 핸들러 조기 반환 → 클라이언트 쓰기 실패(`SessionLost`), 미설정 → `NotSupportedException` + 일반 호출 성공, 기능 비트 광고, 되돌림 프로브(서버만 `Streams` → 일반 호출 성공·업로드 실패).
- `Test/DRPC.E2E.Tests/StreamHubs.cs` 에 업로드 계약 4개(`Sum`, `CountChunks`, `FirstOnly`, `FailIngestAfter`)와 소비/종료 카운터를 추가 — 다운로드 계약은 그대로다.
- `RpcHubGeneratorTests` **+3건**: 업로드 스텁·요소 페이로드 쌍 + 반환 코덱, `__uploads` 등록 + `__actions`/`__streams` 미등록, `DRPCGEN016` 4형태.
- 기본값 불변: 옵션 미지정 빌드가 3.10.0 테스트를 그대로 통과하고, 다운로드 경로·와이어 문자열은 F07a 그대로다.
- 되돌림 프로브 1건(생성기): 업로드 분기(`method.IsUploadStream`)를 없애면 업로드 테스트가 컴파일 실패한다.

## F07c — 협상 대기 게이트 (L 라운드 5 · 3.11.0 유지)

F07a/F07b 의 스트림은 **기능 비트가 협상된 뒤에만** 정상 동작하는데, 서빙 게이트가 `PeerFeatures` 를 **hello 처리 전에** 평가했다 — `ConnectAsync` 는 hello/ack 교환을 기다리지 않으므로 연결 직후의 첫 스트림 호출은 정상 연결에서도 `The RPC download stream was reset: The peer reset the stream (Aborted).` 로 실패했다(리뷰 `lwave5-RPC.md` F1, High). 와이어·기능 비트·공개 시그니처는 **한 바이트도 바뀌지 않았고** 버전도 `3.11.0` 그대로다.

### 고친 것

- **"아직 모름"과 "없음"을 구분한다.** `HubBase` 에 연결 단위 협상 신호(`_negotiationSettled`, `TaskCompletionSource`)를 추가했다. `Negotiate`(hello/ack 처리) · `Disconnect` · `NotifyDisconnectedCore` · `ResetNegotiationForNewSession` 이 이 신호를 완료시킨다 ⇒ **대기 종료가 곧 "비트가 있다"는 뜻은 아니다** — 깨어난 쪽은 `PeerFeatures` 를 다시 읽는다.
- **유한 대기, 무한 대기 금지.** `HubBase.AwaitPeerFeatureAsync(feature, token)` 는 ① 비트가 이미 있으면 즉시 true, ② 협상 자체가 꺼져 있으면(`NegotiationExpected == false`) 즉시 false(기다릴 비트가 없다), ③ 그 외에는 최대 `RpcTimeout`(기본 30초, 무제한이면 10초 백오프)까지 신호를 기다린다. 연결 종료도 신호를 완료시키므로 상대가 사라지면 대기가 끝난다.
- **서빙 게이트**(`ServeDownloadStreamAsync` / `ServeUploadStreamAsync`): 게이트가 위 대기를 거친 뒤 판정하고, "없음"이면 **요청 프레임을 읽기 전에** `stream.Abort()` 후 반환한다(세션은 살아남는다 — 스트림 리셋은 전송 실패가 아니다). hello 가 큐에 남아 있는 정상 피어는 이제 abort 되지 않는다.
- **여는 쪽 게이트**(`OpenDownloadStreamHandleAsync` / `SendUploadStreamAsync`): 스트림 프레임을 **한 개도 쓰기 전에** 같은 대기를 거치고, 비트가 없으면 `NotSupportedException`(메시지에 `RpcEndpointOptions.Streams`, 그리고 "협상이 끝나지 않았다"와 "비트를 광고하지 않았다"를 구분해 표기)으로 **로컬 거부**한다. 로컬 거부여야 하는 이유: 받는 쪽에 스트림 채널이 없으면 DS_Communication 이 **첫 스트림 프레임을 프로토콜 오류로 보고 세션을 끊는다** ⇒ 조기 프레임은 스트림이 아니라 **연결**을 잃는다.
- **취소 경로 단일화** — 다운로드 서빙의 바깥 `catch` 가 하던 `callLifetime.Cancel()` 을 제거했다. 요소 루프의 `finally` 가 **열거자 dispose 전에** 이미 같은 취소를 수행하므로 중복이었고, 남은 한 지점이 "핸들러 토큰이 취소되었는가"를 검증 가능한 계약으로 만든다.

### 검증 (실측)

- `Test/DRPC.E2E.Tests/StreamDownloadTests.cs` / `StreamUploadTests.cs` — **4조합 × 양방향 8케이스**(클라이언트만/서버만/양쪽/양쪽 미광고)를 `[Theory]` 로 고정: 성공 조합은 요소 수, 거부 조합은 `NotSupportedException` + `Produced`/`Consumed == 0`(프레임이 나가지 않았다) + **거부 후에도 일반 호출이 응답**(세션 생존).
- 경합 제거: `PeerFeatures` 를 연결 직후 즉시 단정하던 두 테스트를 `StreamTestWait.UntilAsync` 로 교체(리뷰 F3/F4), `Download_stream_cancellation_tells_the_handler_before_disposing_it` 추가(`Endless_Implementation` 이 dispose 시점의 토큰 취소 여부를 기록).
- `Test/DRPC.Shared.Tests/StreamServingGateTests.cs` **3건** — 서빙 게이트를 직접 고정: 협상 없는 피어의 다운로드/업로드 open 은 **읽기 0회** + `Aborted`, hello 미도착(대기 중)은 즉시 abort 하지 않고 `RpcTimeout` 안에 포기.
- **변이 표 재현**(`fix(RPC)-F07` 커밋 기준, `dotnet test --filter`): M1(다운로드 게이트 삭제) → 2건 실패, M2(업로드 게이트 삭제) → 1건 실패, M6(dispose 전 토큰 취소 삭제) → 1건 실패. M4(업로드 조기 반환 abort 삭제)·M5(로컬 취소→`OperationCanceledException` 매핑 삭제)는 **공개 API 로 결정적으로 구분 불가**임을 근거와 함께 보고서에 기록(마스킹 경로: 성공 경로의 `finally { stream.Dispose(); }` 가 남은 수신 방향을 리셋해 클라이언트가 보는 실패가 같다 / 취소 매핑은 `StreamHandle.ReadAsync` 가 버퍼드 데이터를 abort 후에도 반환하고 취소된 read 는 OCE 로 먼저 끝나므로 경합 전용 폴백).
- 게이트: `dotnet build -c Release --no-incremental` 0/0, 전체 테스트 0 실패, `--filter "Stream"` 10회 연속 0 실패, `bash Sandbox/mixed-version-check.sh` PASS, `--filter AllocationBudget` 통과.

### 관련

- 리뷰: `.crew/reviews/lwave5-RPC.md`(F1) · 보고서: `.crew/audit/lfeat/RPC_f07c_report.md`
- 결정: [[../05-Decisions/0016-streaming-rpc|ADR-0016]] (스트림 게이트·비트 정의는 그대로, 평가 **시점**만 고쳤다)

## 오픈 이슈

없음 — 레거시로부터 넘겨받은 오픈 이슈 1(sync Outgoing 스텁 존폐)은 **Async 전용**으로 확정 해소했다(ADR-0002 결정 1).

## 관련

- [[./Home|Home]]
- [[../02-Architecture/Overview|Architecture Overview]] · [[../03-Reference/Public-API|Public-API]] · [[../04-Guides/Getting-Started|Getting-Started]]
- [[../06-Troubleshooting/Known-Issues|Known-Issues]]
- [[../../Legacy/Document/01-Overview/Scope|Scope (Legacy)]]
- [[../../Legacy/Document/02-Architecture/Overview|Architecture Overview (Legacy)]]
- [[../_meta/Changelog|Changelog]]
