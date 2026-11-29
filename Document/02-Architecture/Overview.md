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

**계약 협상 (F04) — 옵트인** — 생성된 `RegisterRpcHandlers()` 는 등록표 게시 직후 `PublishContract(descriptor)` 를 호출한다. descriptor 는 두 계약 선언 인터페이스 전체의 `MethodId=시그니처해시` 를 정렬 집계한 문자열이고, 허브가 이를 FNV-1a 64 로 16 hex 해시로 만든다. hello(`RpcPeerHelloMessage`, id 3) 송신은 **`RpcEndpointOptions.EnableFeatureNegotiation`(기본 `false`)이 켜졌을 때만** 일어난다. 기본값에서는 hello 를 와이어에 한 번도 보내지 않고(ack 은 피어가 hello 를 보냈을 때만 나간다) `PeerFeatures` 는 `None` 이며 V1 경로·바이트 레이아웃이 3.7.0 과 같다 — 구버전 피어는 id 3 을 역직렬화하지 못해 세션을 스스로 끊으므로, 혼용 배포 안전이 기본값의 존재 이유다(스크립트: `Sandbox/mixed-version-check.sh`, 직전 태그 트리와 양방향 실측). **수신은 옵션과 무관**하다: 남이 보낸 hello 는 항상 `RpcPeerHelloAckMessage`(id 4)로 답하고 그 피어에 대해 기능을 활성화한다(hello 를 보내는 빌드는 id 3·4 를 아는 신버전뿐이라 수신은 안전하다). 양쪽 `FeatureFlags` 의 **교집합**만 활성화되고 **`HubBase.PeerFeatures`**(허브 = 연결 단위 상태)로 읽힌다 — `RpcEndpointOptions.PeerFeatures` 는 3.8.0 소비자 소스 호환을 위해 `[Obsolete]` 속성만 남아 있고 허브가 더 이상 쓰지 않으므로 항상 `None` 이다(서버는 피어마다 하나의 공유 옵션 인스턴스를 쓰므로 거기에 협상 결과를 쓰면 "마지막 hello 를 보낸 피어" 값이 남아 다른 피어·서버 관점에서 거짓이 된다). 버전·해시 불일치는 호출을 막지 않고 카운터(`rpc.peer.contract_mismatch`)와 Trace 1회로만 남기며, `RejectContractMismatch = true` 일 때만 접속을 끊는다(이때 ack 도 hello 도 보내지 않는다 — 거부 후 전송 금지). 계약 게시 전에 도착한 hello 는 평가를 확정하지 않고, 게시가 버전·해시 비교를 완성한다. 옵션은 커넥션 쪽에서 허브가 `PublishContract` 를 이미 실행한 뒤 `AttachEndpointOptions` 로 도착하므로, `AttachEndpointOptions` 가 보류된 hello 를 대신 송신한다(반대 순서면 `PublishContract` 가 보낸다).

**취소·예산 (F02)** — `Cancellation`/`DeadlineBudget` 이 협상된 쌍에서만 V2 요청(id 5)을 쓴다. 송신 측은 로컬 대기를 먼저 끝낸 뒤 cancel(id 6)을 **1회** 보낸다(PendingCall 제거가 코얼레싱 지점이라 중복 전송이 없다). 수신 측은 `DeadlineUnixMs` 로 `CancellationTokenSource` 를 만들고 cancel 도착 시 취소한다. 예산이 이미 0 이면 핸들러를 실행하지 않고 `Timeout` 으로 답한다. 응답은 **정확히 1회** — 피어 취소로 끝난 호출은 `Cancelled`(8) 오류이고 슬롯은 반드시 회수된다. 핸들러는 `CallContext = true` 로 `RpcCallContext` 를 받는데, 이 값은 디스패치 델리게이트 시그니처를 바꾸지 않기 위해 AsyncLocal 주변 컨텍스트로 전달된다.

**관측성 (F01)** — `Meter("DRPC")`/`ActivitySource("DRPC")` 하나씩. 수신 디스패치가 시작·완료·오류·거절 지점에서 계측하고, 리스너가 없으면 `Enabled`/`HasListeners` 검사만 하고 끝난다. 이름표·태그·카디널리티 상한은 [[../03-Reference/Observability|Observability]].

**장애 조치 (F10)** — 클라이언트가 후보 목록을 순서대로 시도하고, 전부 실패하면 `ReconnectPolicy.NextDelay` 로 대기 후 반복한다. 와이어 무변경, 재시도 루프는 DRPC 소유.

**수신자 필터 (F11)** — one-way 송신 직전 `ReceiverFilter` 판정. 기본 `null` 은 기존 브로드캐스트와 완전히 동일하고, 판정은 페이로드 직렬화 이전에 이뤄진다.

## 라운드 3 수렴 (감사 후속 — 계약·수명 경계)

라운드 2 확장의 구멍 7건을 코드로 메웠고 공개 표면은 그대로다(add-only 유지, 옵션 속성 삭제 0).

- **수신 상태 수명** — in-flight 등록이 **권한 확인 이전**으로 올라갔다(`RequestEnvelope` 단위). 그래서 `AuthorizeRequestAsync` 가 결정하는 동안 도착한 cancel(id 6)도 핸들러 토큰에 전달된다. 등록·해제는 인스턴스 단위(`ConcurrentDictionary` 의 `TryAdd` + `ICollection.Remove(KVP)`)이므로 같은 CallId 의 두 번째 요청은 `ValidationFailed` 로 거부되고 살아 있는 호출의 상태·토큰을 건드리지 않는다. **일방 요청(`CallId == 0`)은 등록 대상이 아니다** — 응답 채널도 id 0 을 지목하는 피어 취소도 없으므로 `CallState`·`CancellationTokenSource`·딕셔너리 삽입 없이 핸들러만 실행한다(`BeginInboundCall` 한 곳에서 강제, v3.8.1 PERF). 그 핸들러의 토큰은 `CancellationToken.None` 이다.
- **끊김 = 토큰 취소** — `Disconnect()`·`NotifyDisconnected` 가 pending 대기표를 실패시키는 것에 더해 in-flight 수신 토큰을 모두 취소한다(`RemoteCancelled` 표시 → `CancellationTokenSource.Cancel()`, 남은 예외는 삼킨다). 기다리지 않으므로 `Dispose` 지연은 늘지 않는다.
- **호출 id 경계** — 응답의 `CallId` 는 32비트(`uint`)라 수신측이 0..`uint.MaxValue` 밖의 V2 요청 id 를 거부하고 그 피어를 끊는다(잘린 응답이 다른 대기표를 완료시키는 사고 방지). 경계값 `uint.MaxValue` 는 정상 처리된다.
- **계약 평가 게이트** — `PublishContract` 와 hello 수신이 동시에 들어와도 `lock (_contractGate)` 안에서 모든 쓰기·비교·`_contractEvaluated=1` 이 일어나므로, 두 진입점 중 늦은 쪽이 반드시 결론을 남긴다. `Disconnect()` 는 락 밖에서 호출해 사용자 `Disconnected` 핸들러가 허브를 다시 만져도 교착이 없다.
- **계측 일관성** — "시작을 보고했을 때만 완료·소요시간·활성 게이지를 보고한다" 는 지역 불리언으로 강제된다(부분 수집기에서 시작 없는 완료·업타임 소요·음수 활성 게이지가 나오지 않는다).
- **클라이언트 연결 게이지** — 구독 직후 `IsDisconnected` 를 재확인하고 `Interlocked` 게이트로 −1 을 정확히 한 번만 적용해, 구독 전에 끊긴 커넥션이 게이지를 영구 +1 로 남기지 않는다.
- **`PeerFeatures` 정본** — 허브 상태만 정본이다(위 문단). 옵션 속성은 `[Obsolete]` 호환용이며 항상 `None`.
- **혼용 배포 스크립트** — `Sandbox/mixed-version-check.sh` 가 빈 UDP 포트를 동적으로 골라 두 트리에 `--port` 로 넘기고(직전 태그 트리는 임시 사본에서 포트 리터럴만 치환), 로그·종료코드 폴링으로 준비를 기다리며, 기준 태그가 워킹트리와 같은 빌드면 거부하고, 통과 건수를 코드로 강제한다(`== 2`). 고정 포트·`sleep` 경쟁·유출된 stdin 홀더가 없어졌다. 케이스마다 로그를 따로 남기고(`case-<케이스>-server|client.log`), 실패하면 `fail()` 이 두 로그를 `${TMPDIR}/drpc-mixed-logs-<stamp>`(= `DRPC_MIXED_LOG_DIR`)로 복사해 경로를 출력한다 — 임시 트리와 함께 증거가 사라지지 않게. 서버→클라이언트 역호출 줄(`[server] EchoSum -> 7.75`)은 즉시 grep 하지 않고 최대 10 초 폴링한다(클라이언트 종료 시점 샘플링이 3회 중 1회 늦은 역호출을 놓쳤다). 샌드박스 클라이언트는 서버 콜백이 끝날 시간을 두고(꼬리 대기 2 초), 샌드박스 서버는 실패한 역호출을 `[server] <단계> failed: <예외>`로 남긴다 — 이전에는 그 실패가 로그에 한 줄도 없었다.

## L 라운드 1 확장 (F06·F08 — 옵트인, 3.9.0)

코어 경로를 쓰지 않는 두 기능을 **기존 협상 위에** 얹었다. 둘 다 옵션을 주지 않으면 와이어·동작이 3.8.3 과 동일하다([[../05-Decisions/0007-peer-identity-and-session-resume|ADR-0007]]).

- **신원은 협상 뒤에 온다.** `RpcContract.LocalFeatures` 에 `PeerIdentity`(0x4) 비트가 추가되고, `Negotiate` 가 이 비트를 교집합으로 올린 뒤에만 `SendPeerIdentity` 가 나간다. 프레임은 새 id 7·8(`RpcPeerIdentityMessage`/`AckMessage`)이라 hello 레이아웃은 그대로다 — 필드를 더하면 구버전 피어의 역직렬화가 깨지지만, 모르는 id 는 비트를 광고한 피어에게만 가기 때문이다. 수신 측 검증은 `HubBase.ProcessRequestAsync` 의 **핸드셰이크 게이트**(`_identityRequired && !_peerIdentityVerified` → `PermissionDenied`)가 `AuthorizeRequestAsync` 보다 먼저 막는다. 거부 경로만 세션을 즉시 닫는다(`SendAndFlushAsync` 후 `Disconnect`) — 사유를 와이어에 남기기 위해 flush 를 먼저 한다.
- **재개는 허브를 살리고 세션만 바꾼다.** `HubBase._session` 이 `readonly` 에서 `volatile` 쓰기 가능 필드가 됐고, 허브는 `SessionLost`(끊김) · `ReattachSession(ISession)`(재부탁) · `AbandonSessionResume(reason)`(포기) 세 구멍을 공개한다. `RpcEndpointOptions.SessionResume` 이 있으면 `RpcClient.TryConnectAsync` 가 `RpcSessionResumeDriver` 를 만들어 허브에 붙이고(소유권 이전), 드라이버는 COM `ReconnectingConnector<OwnedChannel>` + `ReconnectPolicy` 로 다시 dial 해 새 세션을 같은 허브에 붙인다 — **재연결 구현은 RPC 에 없다**(lift-down). 끊김 분기: `NotifyDisconnectedCore` 가 `_resumeEnabled && !_disconnectRaised` 면 터미널 대신 `SessionLost` 를 울리고 대기한 호출은 손대지 않는다(그 시점에 끊기면 무효).
- **대기 호출은 호출 단위 정책으로 결정된다.** `_pendingCalls` 엔트리 자체는 그대로이고, 재개를 켜면 `_resendInfo`(`ConcurrentDictionary<uint, ResendDescriptor>`)가 병렬로 생겨 **멱등 호출만** 메서드 id·페이로드·모드·V1/V2 레이아웃을 보관한다. 예산은 `PendingCall.DeadlineTimestamp`(Stopwatch 기준) 그대로라 재전송이 남은 시간을 다시 계산하고, 만료면 재전송 대신 `TimeoutException` 이다. 재개를 쓰지 않는 허브는 `_resendInfo == null` 이라 요청 경로에 추가 할당이 없다(할당 게이트 무변경).
- **재전송 순서와 예산.** `ReattachSession` 은 새 세션에 hello 만 보내고 재개 래치(`_resumeAfterNegotiation`)를 세운다. 실제 재전송은 `Negotiate` 가 계약·기능·신원(`SendPeerIdentity`)까지 끝낸 뒤 래치를 소비해 `ResumePendingCalls` 를 부를 때 나간다 — 재개 직후 바로 쏘면 신원 게이트(`_identityRequired && !_peerIdentityVerified` → `PermissionDenied`)가 거부한다. 재전송이 실을지 여부는 등록 시점에 `CarriesWireDeadline` 로 판정해 `ResendDescriptor.HadWireDeadline` 에 기록하고, 재전송 시점의 `PeerFeatures` 를 다시 읽지 않는다: `ResetNegotiationForNewSession` 이 비트를 0 으로 만든 뒤 읽으면 `DeadlineUnixMs=0` 이 되어 예산이 사라진다([[../05-Decisions/0007-peer-identity-and-session-resume|ADR-0007]] 결정 10).
- **새 연결은 새 계약이다.** `ResetNegotiationForNewSession` 이 계약·비트·신원 상태를 0 으로 돌리고 hello 를 다시 보낸다. 계약·신원을 연결 간에 상속하지 않는 것이 재개를 인증 우회로 만들지 않는 이유다.
- **관측성 상호작용.** 재개를 켜면 `rpc.connections.active` 가 이벤트 1회 해제가 아니라 상태 전이(+1/−1) 로 관리된다(`RpcClient` 의 `SetConnectionActive`) — 재개한 허브가 소켓보다 오래 살기 때문이다. 신원 미검증 거부는 `rpc.requests.dropped{reason=identity_unverified}`, 재전송 실패는 `rpc.calls.failed{reason=resend_failed}` 이다.

## 관련

- [[../01-Overview/Feature-Spec|Feature-Spec]] · [[../03-Reference/Public-API|Public-API]] · [[../05-Decisions/0002-async-only-delivery-and-payload|ADR-0002]]
- [[../06-Troubleshooting/Known-Issues|Known-Issues]]
