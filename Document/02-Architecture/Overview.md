---
project: DS_RPC
type: architecture
status: stable
tags: [architecture, layers, data-flow, payload]
updated: 2026-11-11
---

# Architecture Overview — 재구축 2.0.0

RPC 계층만 구현한다. 전송은 DS_Communication(RUDP), 직렬화는 DS_MessageProtocol — **둘 다 NuGet 안정판 참조**(현재 Communication 2.8.0 · MessageProtocol 3.2.2, 버전 권위는 [[../00-AI/CONTEXT|CONTEXT]]),
형제 저장소 소스는 참조하지 않는다(근거: [[../05-Decisions/0002-async-only-delivery-and-payload|ADR-0002]] 결정 4).

## 패키지 그래프

| 패키지 | TFM | 의존 | 역할 |
| -------- | ------- | ------ | ------ |
| `DRPC.Attribute` | netstandard2.1 | 없음 | `[RemoteProcedure]`, `[GenericProcedure]`, `RpcDeliveryMode` — 계약 표면 |
| `DRPC.Shared` | netstandard2.1 | Attribute, MessageProtocol, Communication.Shared, Communication.Network.RUDP.Shared | `HubBase` 런타임, 와이어 메시지, 오류 모델, 수신 라우팅, 전송 매핑 |
| `DRPC.Client` | netstandard2.1 | Shared, Communication.Network.RUDP.Client | `ClientHub<,>` 베이스, `RpcClient` 접속 |
| `DRPC.Server` | netstandard2.1 | Shared, Communication.Network.RUDP.Server | `ServerHub<,>` 베이스, `RpcHost` 리스닝 |
| `DRPC.CodeGenerator` | **netstandard2.0** | Microsoft.CodeAnalysis.CSharp | Roslyn incremental generator(analyzer). DRPC 런타임·MessageProtocol **미참조** |

`LiteNetLib` 은 Client/Server 어디에도 직접 참조하지 않는다 — 2.0.0 이 채널(`IMessageChannel`)을 추상으로 노출한다.

```
사용자 코드(계약 인터페이스 + partial 허브)
        │  [RemoteProcedure]
        ▼
DRPC.CodeGenerator ──빌드 시──▶ {Hub}.g.cs (Async 스텁 · 디스패치 · 접속/리스닝 · 페이로드 헬퍼)
        │
        ▼
DRPC.Shared  HubBase ── ISession.SendAsync(msg, RudpSendOptions) ──▶ Communication.Network.RUDP ──▶ UDP
        │                       ▲
        └── MessageSerializer ──┘ MessageProtocol(직렬화·생성기)
```

생성기(`DRPC.CodeGenerator`) 파이프라인은 **선언 단위 후보 단계 + 컴파일 의존 단계**의 2단 구조다. 후보 단계는 그 선언이 담긴
파일이 그대로면 캐시되고(`drpc-hub-candidates` 구문 후보 · `drpc-declaration-candidates` = `ForAttributeWithMetadataName("DRPC.RemoteProcedure")` ·
`drpc-stub-calls`), 선언 심볼 바인딩·허브 방출·payload/호출부 검사는 컴파일이 바뀌면 다시 돈다(심볼·semantic model 종속).
진단·생성 결과는 파이프라인 형태와 무관하게 동일하다([[../06-Troubleshooting/Known-Issues|Known-Issues]]).

## 왕복 흐름

**Outgoing** `await hub.AddAsync(2, 3)`

1. 생성된 `__WriteParams_{계약}_{메서드}` 가 매개변수를 flat 버퍼로 인코딩 → `byte[]`.
2. `HubBase.RequestRPC(methodId, payload, mode)` — `CallId` 를 `Interlocked` 로 할당(0 제외), `PendingCall`(TCS + 만료 tick) 등록.
3. `ProcedureCallRequestMessage` 를 `ISession.SendAsync(msg, mode.ToSendOptions())` 로 전송. 만료 시점은 허브 공용 1초 타이머가 스캔.
4. 응답/오류/타임아웃/끊김 중 하나로 완료. 응답 바이트를 `__ReadReturn_…` 가 디코딩해 반환 타입으로 돌려준다.
5. `SendRPC`(OneWay) 는 같은 경로에서 CallId 를 **0 고정**으로 보내고 대기표를 만들지 않는다.

**Incoming** RUDP 수신 → `MessagePipeline` → `DRPCMessageHandler`(타입별 라우팅) → `HubBase.OnReceiveRPC*`

- 요청: `ProcessRequestAsync` — 드레인 래치(`DrainAsync`, 세팅 시 새 요청은 `Overloaded`/one-way 폐기) → `MaxConcurrentIncoming` 세마포어(기본 32·0=무제한) → 미등록 MethodId 이면 `UnknownMethod` 오류
  (one-way 는 침묵) → 등록 위임 `{Method}_Requested` → 생성된 `__ReadParams` → 사용자 `{Method}_Implementation` →
  `__WriteReturn` → `ProcedureCallResponseMessage`.
- **one-way 판정은 `CallId == 0`** (수신 측 등록표 아님 — ADR-0002 결정 3).
- 응답·오류의 전송 방식은 **요청 MethodId 에 등록된 방식**(`MethodDeliveryModes`)을 따른다.
- 끊김: `ISession.Disconnected` → `NotifyDisconnected` → 대기 TCS 전부 실패 + `Disconnected` 이벤트 1회.

## 페이로드 인코딩 (DRPC 고유)

메서드마다 매개변수를, 반환은 별도 버퍼를 쓴다. 모두 `MessageBufferWriter`(리틀엔디안)에 **선언 순서대로** 이어 붙이며,
프레임 구분은 정적 타입으로 알고 있으므로 별도 헤더를 두지 않는다.

| 타입 | 기록 |
| ------ | ------ |
| 프리미티브(`int`·`float`·`decimal`·`char` …) | 고정 폭 `WriteXxx` |
| `string`(null 허용) | `WriteString` = int32(UTF8 길이, null = -1) + 바이트 |
| `enum` | 기반 정수 타입으로 캐스팅 후 `WriteXxx` |
| `T?`(프리미티브·enum nullable) | `WriteBoolean(HasValue)` + 값(있을 때만) |
| `byte[]` | int32 길이 + 원시 바이트 |
| `T[]` / `List<T>` | int32 개수 + 요소 반복(요소도 이 표의 규칙) |
| `[NonIdMessage]` 등 타입 고정 메시지 | `MessageSerializer.Serialize<T>(v, ref buf)` (생성된 1바이트 헤더 포함) |
| Standalone/Group/Generic 메시지 | `MessageSerializer.SerializeToWriter(v, ref buf)` — 런타임 타입 기준 dispatch, **그룹 다형성 보존** |

읽기는 `MessageBufferReader` 로 같은 순서를 거꾸로 밟는다(`DeserializeFromReader` 는 헤더의 ID 로 라우팅).
미지원: `ref/out` 매개변수, 사전류, `Task`/`Task<T>` 반환(계약은 plain 반환 타입 — DRPCGEN003), 제약 있는 타입 파라미터(DRPCGEN009), **표시 속성 없는 `IMessageSerializable<T>` 구현 타입(엄격 규칙 — `[Message]`/`[GenericMessage]` 필수)**. 제네릭 메서드는 [GenericProcedure] 선언 슬롯으로 지원(F12) — 미선언 타입 인자는 DRPCGEN007/008/009·런타임 백스톱.
타입 검증은 **선언부 우선** — 계약을 선언한 어셈블리에서 `[RemoteProcedure]` 메서드 단위로 바로 돈다(허브 불필요, 메서드 위치에 진단). 허브 프로젝트 측 검증은 메타데이터로 들어온 선언의 안전망(허브 위치 진단). 검증 실패 시 생성기는 정의 선언만 담은 스켈레톤을 배출해 사용자 partial 구현이 고아(CS0759 벽)가 되지 않는다. 계약 프로젝트가 `DRPC.CodeGenerator` 를 애널라이저로 참조해야 선언부 검증이 돈다(Sandbox.Contracts 참조).

## 수명

- 클라이언트: `ConnectAsync` → `RudpConnector` → 채널 → `RudpSession`(채널 소유) + `DRPCMessageHandler` + 허브.
  접속 실패는 `InvalidOperationException("Failed to connect to server.")`. 허브 `Dispose()` = `Disconnect()` + 타이머/세마포어 정리.
- 서버: `RpcHost.ListenAsync` → `RudpListener.Start` → 수락마다 허브 1개(peer 추적). 핸들 `Dispose()` 시
  리스너 Stop + peer 허브 Dispose + `ListenTask` 완료(취소로도 완료 — 레거시 미관찰 이슈 해소).

## 라운드 2 확장 (F04·F02·F01·F10·F11)

**계약 협상 (F04) — 옵트인** — 생성된 `RegisterRpcHandlers()` 는 등록표 게시 직후 `PublishContract(descriptor)` 를 호출한다. descriptor 는 두 계약 선언 인터페이스 전체의 `MethodId=시그니처해시` 를 정렬 집계한 문자열이고, 허브가 이를 FNV-1a 64 로 16 hex 해시로 만든다. hello(`RpcPeerHelloMessage`, id 3) 송신은 **`RpcEndpointOptions.EnableFeatureNegotiation`(기본 `false`)이 켜졌을 때만** 일어난다. 기본값에서는 hello 를 와이어에 한 번도 보내지 않고(ack 은 피어가 hello 를 보냈을 때만 나간다) `PeerFeatures` 는 `None` 이며 V1 경로·바이트 레이아웃이 3.7.0 과 같다 — 구버전 피어는 id 3 을 역직렬화하지 못해 세션을 스스로 끊으므로, 혼용 배포 안전이 기본값의 존재 이유다(스크립트: `Sandbox/mixed-version-check.sh`, 직전 태그 트리와 양방향 실측). **수신은 옵션과 무관**하다: 남이 보낸 hello 는 항상 `RpcPeerHelloAckMessage`(id 4)로 답하고 그 피어에 대해 기능을 활성화한다(hello 를 보내는 빌드는 id 3·4 를 아는 신버전뿐이라 수신은 안전하다). 양쪽 `FeatureFlags` 의 **교집합**만 활성화되고 `RpcEndpointOptions.PeerFeatures` 로 읽힌다. 버전·해시 불일치는 호출을 막지 않고 카운터(`rpc.peer.contract_mismatch`)와 Trace 1회로만 남기며, `RejectContractMismatch = true` 일 때만 접속을 끊는다(이때 ack 도 hello 도 보내지 않는다 — 거부 후 전송 금지). 계약 게시 전에 도착한 hello 는 평가를 확정하지 않고, 게시가 버전·해시 비교를 완성한다. 옵션은 커넥션 쪽에서 허브가 `PublishContract` 를 이미 실행한 뒤 `AttachEndpointOptions` 로 도착하므로, `AttachEndpointOptions` 가 보류된 hello 를 대신 송신한다(반대 순서면 `PublishContract` 가 보낸다).

**취소·예산 (F02)** — `Cancellation`/`DeadlineBudget` 이 협상된 쌍에서만 V2 요청(id 5)을 쓴다. 송신 측은 로컬 대기를 먼저 끝낸 뒤 cancel(id 6)을 **1회** 보낸다(PendingCall 제거가 코얼레싱 지점이라 중복 전송이 없다). 수신 측은 `DeadlineUnixMs` 로 `CancellationTokenSource` 를 만들고 cancel 도착 시 취소한다. 예산이 이미 0 이면 핸들러를 실행하지 않고 `Timeout` 으로 답한다. 응답은 **정확히 1회** — 피어 취소로 끝난 호출은 `Cancelled`(8) 오류이고 슬롯은 반드시 회수된다. 핸들러는 `CallContext = true` 로 `RpcCallContext` 를 받는데, 이 값은 디스패치 델리게이트 시그니처를 바꾸지 않기 위해 AsyncLocal 주변 컨텍스트로 전달된다.

**관측성 (F01)** — `Meter("DRPC")`/`ActivitySource("DRPC")` 하나씩. 수신 디스패치가 시작·완료·오류·거절 지점에서 계측하고, 리스너가 없으면 `Enabled`/`HasListeners` 검사만 하고 끝난다. 이름표·태그·카디널리티 상한은 [[../03-Reference/Observability|Observability]].

**장애 조치 (F10)** — 클라이언트가 후보 목록을 순서대로 시도하고, 전부 실패하면 `ReconnectPolicy.NextDelay` 로 대기 후 반복한다. 와이어 무변경, 재시도 루프는 DRPC 소유.

**수신자 필터 (F11)** — one-way 송신 직전 `ReceiverFilter` 판정. 기본 `null` 은 기존 브로드캐스트와 완전히 동일하고, 판정은 페이로드 직렬화 이전에 이뤄진다.

## 관련

- [[../01-Overview/Feature-Spec|Feature-Spec]] · [[../03-Reference/Public-API|Public-API]] · [[../05-Decisions/0002-async-only-delivery-and-payload|ADR-0002]]
- [[../06-Troubleshooting/Known-Issues|Known-Issues]]
