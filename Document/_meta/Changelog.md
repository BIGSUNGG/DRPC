---
project: DS_RPC
type: meta
status: stable
tags: [meta, changelog]
updated: 2026-12-01
---

# Changelog

## 2026-12-01 — v3.11.2 드레인이 진행 중 스트림 서빙까지 기다린다 (L 라운드 6 · RPC-ROB-003)

감사 `RPC-ROB-003`(MEDIUM)만 해소한 **패치 릴리스**다. 공개 시그니처·와이어·기본값은 바뀌지 않았고, 동작 변화는 하나다 — `HubBase.DrainAsync` 가 이제 **이미 시작된 다운로드/업로드 스트림**도 in-flight 로 세고, 그것이 끝날 때까지 `true` 를 반환하지 않는다.

**원인** — 스트림 수신은 드레인 래치로 새 스트림만 거절했고(`HubBase.cs:2615-2621`, `:2958-2964`), in-flight 카운터에는 들어가지 않았다(증가 지점은 메시지 디스패치 `HubBase.cs:1763` 뿐). 그래서 드레인 전에 시작된 다운로드는 `DrainAsync == true` 이후에도 계속됐고, 이어지는 `Dispose()` 가 연결을 끊어 **성공으로 보고된 그레이스풀 종료가 스트림을 중간에서 잘랐다**. 문서 4곳은 이미 "진행 중 핸들러 완료 대기"를 약속하고 있었다.

**고친 것** — `Source/DRPC.Shared/Network/HubBase.cs`

- `ServeDownloadStreamAsync`·`ServeUploadStreamAsync` 진입(기능 게이트 대기 전)에서 `Interlocked.Increment(ref _inFlightIncoming)`, 기존 최종 `finally`(스트림 Dispose 뒤)에서 `EndInFlightRequest()`. 모든 반환 경로가 그 `finally` 를 지나므로 증가·감소가 대칭이고, 카운트가 0 이 되는 순간 대기 중인 드레인이 풀린다.
- 증가가 래치 판독보다 앞서므로 메시지 경로와 같은 보장이 성립한다: 드레인이 0 을 본 뒤 시작한 스트림은 래치를 보고 `Overloaded` 로 거절되고, 래치 전에 시작된 스트림은 드레인이 기다린다.
- `InFlightRequestCount`·`DrainAsync` XML doc, `Public-API.md`·`Feature-Spec.md`·`README.md`·`skills/drpc/SKILL.md` 를 스트림 포함으로 정합.

**검증** — 회귀 2건(다운로드: 백프레셔로 서빙을 붙잡은 채 드레인 → 완주 후 `true`; 업로드: 전송 중 드레인이 즉시 `true` 가 아니고, 취소로 스트림이 끝나면 같은 래치가 `true` → 누수 0). 되돌림 프로브: `HubBase.cs` 수정만 되돌리면 두 테스트가 정확히 실패하고 나머지 드레인 테스트 3건은 통과. 전체 380건 실패 0, `--filter Stream` 3회 연속 0 실패, 혼용 배포 PASS. 상세: `.crew/audit/lfeat/RPC_fix4_report.md`.

## 2026-12-01 — v3.11.0 스트림 서빙 게이트 경합 해소 (L 라운드 5 · F07c)

리뷰 `lwave5-RPC.md` 의 **BLOCK 사유 F1(High)** 만 해소했다 — 와이어·기능 비트·공개 시그니처·버전(`3.11.0`)은 그대로다.

**원인** — 서빙 게이트가 `if ((PeerFeatures & RpcPeerFeatures.DownloadStreams) == 0) { stream.Abort(); return; }` 처럼 **hello 처리 전에** 평가됐다(`HubBase.cs:2495`, 업로드 `:2838`). `ConnectAsync` 는 hello/ack 교환을 기다리지 않으므로, 연결 직후의 첫 스트림 호출은 **정상 연결에서도** `The RPC download stream was reset: The peer reset the stream (Aborted).` 로 실패했다(스트림 필터 19건 × 11회 중 6회에서 4개 테스트가 무작위 실패).

**고친 것** — 선택지 (a)를 택했다: "아직 모름"과 "없음"을 구분해 **유한 대기** 후 평가한다. (b)(문서/API 로 기다리라고 알려주기)는 자연스러운 사용법이 여전히 경합하기 때문이다.

- `HubBase.AwaitPeerFeatureAsync(feature, token)` + 연결 단위 신호(`_negotiationSettled`): `Negotiate`·`Disconnect`·`NotifyDisconnectedCore`·`ResetNegotiationForNewSession` 이 완료시킨다. 신호 완료는 "비트가 있다"가 아니라 "더 이상 모름이 아니다"이므로 깨어난 쪽이 `PeerFeatures` 를 다시 읽는다.
- 유한 대기: `RpcTimeout`(기본 30초, 무제한이면 10초) 또는 연결 종료 중 먼저 오는 쪽. 무한 대기 경로 없음.
- 서빙 게이트는 대기 후 판정하고 "없음"이면 **요청 프레임 읽기 전에** abort(세션 생존). 여는 쪽은 스트림 프레임을 **한 개도 쓰기 전에** `NotSupportedException` 으로 로컬 거부 — 받는 쪽에 스트림 채널이 없으면 DS_Communication 이 첫 스트림 프레임을 프로토콜 오류로 보고 **세션을 끊기** 때문에, 조기 프레임은 스트림이 아니라 연결을 잃는다.
- 다운로드 서빙 `catch` 의 중복 `callLifetime.Cancel()` 제거(요소 루프 `finally` 가 dispose 전에 이미 수행) — 취소 지점이 하나가 되어 "핸들러 토큰이 취소되었는가"가 검증 가능해졌다.

**검증** — 4조합 × 양방향 8케이스 매트릭스, 서빙 게이트 직접 고정 3건(`StreamServingGateTests`), 핸들러 토큰 취소 1건, `PeerFeatures` 즉시 단정 2건을 유한 대기로 교체. 변이 표 재현: M1(다운로드 게이트 삭제) 2건 실패, M2(업로드 게이트) 1건, M6(dispose 전 취소) 1건 — 이전 라운드에서 **미검출**이던 세 변이가 이제 검출된다. M4·M5 는 공개 API 로 결정적 구분이 불가함을 근거와 함께 `.crew/audit/lfeat/RPC_f07c_report.md` 에 기록.

## 2026-11-30 — v3.11.0 클라이언트→서버 업로드 스트림 (L 라운드 3b · F07b)

`3.11.0`(F07a) 위에 얹힌 **순수 추가** 릴리스다. 감사 `RPC-F07` 의 남은 절반, 즉 **업로드 방향**을 채웠고 다운로드 경로·와이어는 한 바이트도 바뀌지 않았다(업로드는 다른 라우트 `"drpc/upload/1"`, 다른 기능 비트 `0x10`). `RpcEndpointOptions.Streams` 를 주지 않은 배포는 3.10.0 과 **같은 와이어·같은 동작**이며, 스트림 채널·신용 윈도·리셋은 전부 DS_Communication **3.2.2** 것을 그대로 소비한다 — DRPC 는 새 전송도, 새 흐름제어도 만들지 않았다. 양방향 결정·제약·실패 모드는 [[../05-Decisions/0016-streaming-rpc|ADR-0016]].

### 표면 (전부 가산 — 기존 시그니처 불변)

- **계약** — 핸들러 **인자**가 `IAsyncEnumerable<T>` 면 그 메서드가 업로드 스트림이 된다. 새 애트리뷰트는 없다. 인자는 핸들러에서 한 번만 열거 가능하고(와이어 순서, 재생 불가), 요소는 기존 `RpcPayload`(MessageProtocol) 경로로 직렬화된다. 다운로드(반환형)와 업로드(인자)는 시그니처만으로 구분된다.
- **생성 스텁** — 클라이언트 `public async Task {Name}Async({params incl. IAsyncEnumerable<T>}, CancellationToken = default)`(반환형이 있으면 `Task<T>`; 그 반환값이 업로드가 끝난 뒤의 응답이다). 서버는 `{Name}_Uploaded(byte[] __parameterData, IAsyncEnumerable<byte[]> __elements, CancellationToken)` 핸들러를 `PublishUploadHandlers` 로 등록하고 `__actions`/`__streams` 에는 넣지 않는다.
- **protected 내부 표면** — `HubBase.PublishUploadHandlers(...)`, `HubBase.SendUploadStreamAsync<T>(...)`, `HubBase.ReadUploadElementsAsync<T>(...)`. 생성 스텁 전용이고 직접 쓸 일은 없다.
- **`RpcUploadStream.Route`**(`"drpc/upload/1"`), **`RpcPeerFeatures.UploadStreams`**(`0x10`) — `Streams` 가 설정된 엔드포인트만 광고하고 협상 결과는 교집합이다. `RpcContract.LocalFeatures`(정적 계약)는 그대로 두고 `HubBase.LocalFeatures` 가 두 비트를 계산한다.
- **`DRPCGEN016`** — 업로드로 서비스할 수 없는 형태를 생성 시점에 거부한다: `IAsyncEnumerable<T>` 인자 둘 이상, 제네릭 메서드, `OneWay`, `Validation`, 다운로드 반환 + 업로드 인자. `DRPCGEN015` 는 다운로드 전용으로 남는다.

### 흐름과 의미

클라이언트가 업로드 라우트로 스트림을 열고 요청 프레임(`methodId`·`callId`·**비스트림 파라미터만**)을 쓴 뒤, 요소마다 `TagElement` 프레임을 하나씩 쓰고 half-close 한 다음 **응답 프레임 하나**를 읽는다 — 그 응답이 메서드의 반환값이다. 서버는 다운로드와 **같은 게이트 순서**(드레이닝 → 수신 테이블 → 신원 → 권한 → 메서드)를 통과시킨 뒤 핸들러에게 요소 열거를 넘기고, 핸들러가 끝나면 `TagResponse` 를 쓴다. 신규 메시지 0개 — 요청·요소·응답·fault 는 모두 그 스트림의 프레임 안에만 있다.

**문서화한 제약** — ① TCP 전용·재개 없음(다운로드와 동일). ② 백프레셔는 Communication 신용 윈도이고 DRPC 는 요소를 미리 당겨오지 않는다. ③ 클라이언트 취소 → 리셋 → 서버 열거 종료(`OperationCanceledException` / 열거 끝). ④ **서버가 일찍 멈추면 클라이언트 쓰기가 실패한다** — 핸들러가 다 읽지 않고 반환하면 런타임이 abort 하므로 클라이언트는 `RpcFaultException(SessionLost, "…was reset…")` 를 본다. ⑤ 오류 fault 를 쓴 서버는 **남은 수신을 배수**한 뒤 닫는다(클라이언트는 업로드를 끝낸 뒤에야 응답을 읽으므로, 먼저 닫으면 답할 수 있는 오류가 쓰기 블록이 된다). ⑥ 상한은 `StreamOptions`(`MaxStreamBytes`·`MaxTotalBytes`·`MaxConcurrentStreams`·`MaxChunkBytes`)이고 `MaxConcurrentIncoming` 은 스트림에 적용되지 않는다. ⑦ 한 메서드에 스트림은 하나다.

### 검증 (실측)

- **빌드** — `dotnet build DRPC.slnx -c Release` **경고 0·오류 0**.
- **테스트** — `dotnet test DRPC.slnx -c Release` **366 통과 · 실패 0 · 건너뜀 0**(생성기 112 · Shared 151 · E2E 103). 신규 `Test/DRPC.E2E.Tests/StreamUploadTests.cs` **8건**(실제 TCP 루프백): 요소 순서·개수(2,000개 업로드 → 서버 합계·소비 수), 백프레셔(서버가 150ms 멈추는 동안 32KB 요소가 8개 이하로만 앞서감), 클라이언트 취소 → 소비자 예외 + 서버 열거 종료, 핸들러 예외 → `RpcFaultException(Unhandled)` + 메시지, 핸들러 조기 반환 → 클라이언트 쓰기 실패(`SessionLost`), 미설정 → `NotSupportedException` + 일반 호출 성공, 기능 비트 광고, 되돌림 프로브(서버만 `Streams` → 일반 호출 성공·업로드 실패). `StreamHubs.cs` 에 업로드 계약 4개(`Sum`/`CountChunks`/`FirstOnly`/`FailIngestAfter`)와 소비·종료 카운터 추가 — 다운로드 계약·테스트는 그대로다. 생성기 `RpcHubGeneratorTests` **+3건**: 업로드 스텁·요소 페이로드 쌍 + 반환 코덱, `__uploads` 등록 + `__actions`/`__streams` 미등록, `DRPCGEN016` 4형태.
- **되돌림 프로브(실측)** — `MethodMetadata.IsUploadStream` 을 `false` 로 무력화하면 생성기 테스트 **3건 실패**(109/112 통과) + E2E 프로젝트 **컴파일 오류 29개(고유 error CS 라인 29, 오류 33건)**. 원복 후 0 마커·전체 통과 재확인.
- **기본값 불변** — 옵션 미지정 빌드가 3.10.0 테스트 341건을 그대로 통과하고, 다운로드 경로·와이어 문자열은 F07a 그대로다(기존 스트림 E2E 11건 무변경 통과).

### 문서

신규 [[../05-Decisions/0016-streaming-rpc|ADR-0016]](양방향 결정·제약 표·실패 모드 표·되돌림). [[../01-Overview/Feature-Spec|Feature-Spec]] §3.12(표면·흐름·제약·수용 기준) + §3.11 ADR 링크, [[../03-Reference/Public-API|Public-API]](스트림 절을 양방향으로 확장·동작 표), `README.md`(§Streams — 업로드 예제·제약·테스트 수), `skills/drpc/SKILL.md`(§3.11 양방향 계약·옵트인·소비·업로드 의미 + Known Limitations). [[../00-AI/CONTEXT|CONTEXT]] 한 줄 갱신.

## 2026-11-30 — v3.11.0 서버→클라이언트 다운로드 스트림 (L 라운드 3b · F07a)

`3.10.0` 위에 얹힌 **순수 추가** 릴리스다. 감사 `RPC-F07` 중 **다운로드 방향만** 구현했다(업로드는 다음 라운드 — ADR 도 그때 완성한다). `RpcEndpointOptions.Streams` 를 주지 않은 배포는 3.10.0 과 **같은 와이어·같은 동작**이다(기존 341 테스트 그대로 통과, 신규 와이어 메시지 0개). 스트림 채널·신용 윈도·취소 시 크레딧 반환·리셋은 전부 DS_Communication **3.2.2** 것을 그대로 소비한다 — DRPC 는 새 전송도, 새 흐름제어도 만들지 않았다.

### 표면 (전부 가산 — 기존 시그니처 불변)

- **계약** — 핸들러 반환형이 `IAsyncEnumerable<T>` 면 그 메서드가 다운로드 스트림이 된다. 클라이언트 스텁은 `public async IAsyncEnumerable<T> {Name}Async({params}, [EnumeratorCancellation] CancellationToken = default)`, 서버 스텁은 `{Name}_Streamed` 핸들러를 `PublishStreamHandlers` 로 등록하고 `__actions`/`__modes` 에는 넣지 않는다. 요소 페이로드는 기존 `RpcPayload` 경로(MessageProtocol)를 그대로 쓴다.
- **`RpcEndpointOptions.Streams`** (`Communication.Shared.Streaming.StreamOptions?`, 기본 `null`) — Communication 스트림 옵션 그대로 노출. **양 끝**에 필요하고 `EnableFeatureNegotiation = true` 가 필요하며(아니면 `ToTcpTransportOptions()` 가 `InvalidOperationException`), **TCP 전용**이다(RUDP 면 `NotSupportedException` — 스트림 채널이 없다). `AllowedRoutes` 에 `RpcDownloadStream.Route`(`"drpc/stream/1"`)를 넣어야 수신된다.
- **`HubSessionFactory.CreateQueueOptions(StreamOptions?)`** — 옵션을 `MessageQueueOptions` 로 감싼다(`null` 이면 `null`). 생성 스텁의 옵션 오버로드가 `options.Streams` 를 이걸로 세션 팩토리에 넘긴다(수동 조립 경로는 그대로 `null`).
- **`RpcPeerFeatures.DownloadStreams`(0x8)** — `Streams` 가 설정된 엔드포인트만 광고한다. `RpcContract.LocalFeatures` 상수는 정적 계약이라 그대로이고, 허브는 인스턴스 속성 **`HubBase.LocalFeatures`** 로 광고값을 계산한다(hello·ack·협상 교집합이 모두 이 값을 쓴다).
- **protected 내부 표면** — `HubBase.OpenDownloadStreamAsync<T>`, `HubBase.PublishStreamHandlers(...)`, `HubBase.LocalFeatures`. 생성 스텁 전용이고 직접 쓸 일은 없다.
- **`DRPCGEN015`** — 스트림 메서드는 제네릭일 수 없다(닫힌 요소 타입 선언 필요). `OneWay` 는 기존 `DRPCGEN006`(void 반환 요구)이 먼저 막는다.

### 흐름과 의미

클라이언트 스텁이 기존 세션에 스트림을 **하나** 열고 요청 프레임(`methodId`·`callId`·파라미터 바이트)을 한 번 쓴 뒤 half-close 한다. 서버는 `Session.StreamOpened` 에서 그 프레임을 읽어 **메시지 경로와 같은 순서**로 게이트(드레이닝 → 수신 테이블 준비 → 피어 신원 → `AuthorizeRequestAsync` → 메서드 조회)를 통과시키고, 요소마다 프레임 하나를 쓴 뒤 `CompleteAsync` 한다. 오류는 fault 프레임(`Unhandled`/`ValidationFailed`, `SendErrorDetails` 면 메시지 포함) → 클라이언트에서 `RpcFaultException`. 첫 요소 전 실패도 같은 프레임이라 "빈 스트림 성공"과 구분된다. `StreamOpened` 핸들러는 수신 루프에서 불리므로 절대 블록하지 않는다(핸드오프 후 즉시 반환).

**문서화한 제약** — ① TCP 전용(옵션 단계에서 거부). ② 백프레셔는 Communication 신용 윈도(`InitialWindowBytes`)이고 DRPC 는 요소 하나 이상을 미리 버퍼링하지 않는다. ③ 취소(열거 중단·토큰)는 스트림 abort 로 전파되고, 서버 핸들러 토큰은 **리셋을 관측한 다음 쓰기**에서 발화한다 — 핸들러가 다른 `await` 에 매달려 있으면 그때까지 계속 실행된다(명시적 한계, 정리 보장 아님). ④ 동시 스트림 상한은 `MaxConcurrentIncoming` 이 아니라 `StreamOptions.MaxConcurrentStreams` 다. ⑤ 클라이언트는 개방 시점에 `PeerFeatures` 로 사전 판정하지 않는다 — hello-ack 이 아직 이동 중일 수 있어 경합이 생기고, 실제 판정은 순서가 보장되는 서버(hello 를 먼저 읽는다)가 한다. 서버 쪽 비트 게이트는 유지했다.

### 검증 (실측)

- **빌드** — `dotnet build DRPC.slnx -c Release` **경고 0·오류 0**.
- **테스트** — `dotnet test DRPC.slnx -c Release` **355 통과 · 실패 0 · 건너뜀 0**(생성기 109 · Shared 151 · E2E 95). 신규 `Test/DRPC.E2E.Tests/StreamDownloadTests.cs` **11건**(실제 TCP 루프백): 요소 순서·개수(2,000), 2 MB 단일 요소, 한 윈도를 넘는 다수 요소(200×32 KB), 백프레셔(64 KB 윈도·80×64 KB — 소비를 멈추면 생산도 멈춘다), 중간 실패 → 전달분 뒤 `RpcFaultException(Unhandled)`, 취소 → 소비자 예외 + 생산 중단, 미설정 → `NotSupportedException`, 되돌림 프로브(서버만 `Streams` → 일반 호출 성공), 기능 비트 광고, RUDP+`Streams` → `NotSupportedException`, `Streams`+협상 off → `InvalidOperationException`. 생성기 `RpcHubGeneratorTests` **+3건**: 스텁·요소 페이로드 쌍 배출, `__streams` 등록 + `__actions` 미등록, 제네릭 스트림 `DRPCGEN015`.
- **되돌림 프로브(실측)** — `EmitStreamOutgoing` 분기(`method.IsStream`)를 무력화하면 생성기 테스트 1건이 실패하고 E2E 프로젝트가 **컴파일 오류 26건**으로 깨진다. 원복 후 0 마커·전체 통과 재확인.
- **기본값 불변** — 옵션 미지정 빌드가 3.10.0 테스트 341건을 그대로 통과하고, 스트림이 없는 허브의 등록 코드 문자열도 종전 그대로다.

### 문서

[[../01-Overview/Feature-Spec|Feature-Spec]] §3.11(표면·흐름·제약·수용 기준), [[../03-Reference/Public-API|Public-API]](버전 3.11.0·다운로드 스트림 표면·동작 표), `README.md`(§Download Streams·버전·테스트 수), `skills/drpc/SKILL.md`(계약 선언·옵트인·소비·금지사항 + Known Limitations). [[../00-AI/CONTEXT|CONTEXT]] 한 줄 갱신. ADR 은 업로드 방향과 함께 쓰기로 미뤘다(이번 방향만으로는 결정 기록이 필요할 만한 갈림길이 DS_Communication 에 이미 있다 — 그대로 소비한다).

## 2026-11-30 — v3.10.0 전송 선택: TCP (L 라운드 3a · F09)

`3.9.0` 위에 얹힌 **순수 추가** 릴리스다. `RpcEndpointOptions.Transport` 를 지정하지 않은 배포는 3.9.0 과 **같은 와이어·같은 동작**이고(기존 330 테스트 그대로 통과), `RpcTransport.Tcp` 를 고르면 같은 허브·같은 생성 스텁이 DS_Communication **3.2.2** 의 `TcpConnector`/`TcpListener`/`TcpSession` 위에서 돈다. F07(스트리밍)은 이번 범위가 아니다.

### 표면 (전부 가산 — 기존 시그니처 불변)

- **`RpcTransport`**(`DRPC.Shared.Network`) — `Rudp = 0`(기본)·`Tcp = 1`.
- **`RpcEndpointOptions`** — `Transport`(기본 `Rudp`)와 `TcpTls`(`TcpTlsOptions`, `null` = 평문) 추가. 전송별 번들은 하나씩이다: `ToTransportOptions()`(RUDP)는 `Transport = Tcp` 에서, `ToTcpTransportOptions()`(TCP)는 `Rudp` 에서 `InvalidOperationException` — 반쯤 설정된 엔드포인트를 다른 의미로 재해석하지 않는다.
- **`HubSessionFactory`** — `CreateTcpSession(IByteChannel, IHubBase[, MessageQueueOptions?])`(`new TcpSession(...)` 로 같은 `DRPCMessageHandler`·같은 `Converter`)와 `CreateTcpTransportOptions(int connectTimeoutMs = 0, int maxConnections = 0, TcpTlsOptions? tls = null)`.
- **수동 조립 경로** — `RpcClient.ConnectTcpAsync<THub>(host, port, RpcEndpointOptions, Func<IByteChannel, THub>, ct)`·`RpcHost.ListenTcpAsync<THub>(port, RpcEndpointOptions, Func<IByteChannel, THub>, onConnected, ct)`. 기존 `Func<IMessageChannel, THub>` 오버로드는 그대로 RUDP 다.
- **생성 스텁** — 옵션 오버로드가 `options.Transport == RpcTransport.Tcp ? ConnectTcpAsync(...)/ListenTcpAsync(...) : ConnectWithOptionsAsync(...)/ListenWithOptionsAsync(...)` 3줄로 분기한다. 비-옵션 오버로드는 손대지 않았고, RUDP 분기 문자열을 그대로 두어 `RpcHubGeneratorTests` 의 기존 단정이 유지된다.
- **허브는 전송을 모른다** — `HubBase` 는 `ISession` 만 받으므로 라우팅·오류 모델·관측·협상 코드가 두 전송에서 같은 경로다.

### 계약 차이 (문서화한 특성·제약)

순서 보장(전달 모드 값은 받아들이되 관측 차이 없음) · **재개 없음**(`SessionResume` 은 `NotSupportedException`) · **연결당 스트림 1개** · keep-alive 는 Communication `TcpTransportOptions` 기본값(활성·60 s·15 s·4회) 재사용 · `EnableCrc32c`·`DisconnectTimeoutMs`·`AllowInsecurePlaintextDefaults = false` 도 TCP 에서 예외 · TLS 는 `TcpTls`(1.2/1.3)이고 DTLS 클러스터(`ServerCertificate`/`TlsTargetHost`/`TlsCertificateValidation`/`TlsAllowNameOnlyCertificateMatch`)는 예외 — **보안·타임아웃 설정을 조용히 버리지 않는다**. 유일한 무시 항목은 `ConnectionKey`(스트림에는 데이터그램 키 개념이 없고, RUDP 와 같은 설정 객체를 공유한 채 전송만 바꿀 수 있어야 한다). 혼용은 fail-closed: TCP 클라이언트 → RUDP 리스너는 시도 소진 후 `InvalidOperationException`(자동 협상·폴백 없음). `MaxConnections = 0`(무제한)은 RUDP 에서 `int.MaxValue`, TCP 에서 `null` 이다.

### 검증

- **빌드** — `dotnet build DRPC.slnx -c Release --no-incremental` **경고 0·오류 0**(12개 프로젝트 전부).
- **테스트** — `dotnet test DRPC.slnx -c Release` **341 통과 · 실패 0 · 건너뜀 0**(생성기 106 · Shared 151 · E2E 84). 신규 `Test/DRPC.E2E.Tests/TcpTransportTests.cs` **11건**: TCP 왕복(정수·문자열·DTO), 1 MB 대용량, 한 연결 위 24건 동시 호출, OneWay + 서버→클라이언트 역호출, 핸들러 예외 → `RpcFaultException(Unhandled)` 후 연결 재사용, TLS 인증서 핀닝 왕복, 클라이언트가 거부한 인증서(TLS 실패) → 시도 소진 예외 + 연결 0 수렴, 리스너 없음(타임아웃), 진행 중 호출 취소(협상 피어), 기본값 `Rudp` + 전송별 번들·RUDP 전용 설정 예외, TCP 클라이언트 → RUDP 리스너 실패.
- **되돌림 프로브 2건(실측)** — ① 생성 스텁의 전송 분기를 `return false` 로 되돌리면 11건 중 **8건 실패**, ② `ToTcpTransportOptions()` 의 `RejectRudpOnlySettings()` 호출을 지우면 옵션 표면 테스트가 `NotSupportedException` 기대에서 **실패**. 둘 다 원복 후 0 마커·전체 통과 재확인.
- **혼용** — `bash Sandbox/mixed-version-check.sh` **3회 연속 PASS**.

### 문서

[[../05-Decisions/0008-tcp-transport-selection|ADR-0008]] 신규, [[../01-Overview/Feature-Spec|Feature-Spec]] §3.10(F15 행·표면·특성 표·수용 기준), [[../03-Reference/Public-API|Public-API]](핀 3.6.0/3.2.2·새 표면·전송 비교 표), [[../03-Reference/Configuration|Configuration]] §전송 선택·`CreateTcpTransportOptions`, [[../03-Reference/Packages|Packages]](TCP 패키지 의존), `README.md`(§TCP Transport·버전·테스트 수), `skills/drpc/SKILL.md`(전송 선택·함정), [[../00-AI/CONTEXT|CONTEXT]]·[[../00-AI/PENDING|PENDING]](보류 질문 → 채택 종결).

## 2026-11-30 — v3.9.0 재검토 BLOCK 해소: 재전송 순서·와이어 데드라인 + 혼용 배포 증거 보존

리뷰 `.crew/reviews/lwave1-RPC.md` 의 BLOCK 2건을 고쳤다(브랜치 `feature/l1`, 커밋 접두 `fix(RPC)-review:`). 공개 표면·와이어 레이아웃·기본값은 그대로다.

- **B1 — 재전송이 신원 협상보다 먼저 나갔다.** `ReattachSession` 이 재개 직후 `ResumePendingCalls` 를 바로 부르는 바람에 재전송이 hello/신원보다 앞서 나가고, `RequirePeerIdentity` 리스너가 그것을 `PermissionDenied`(6)로 거부했다. 이제 재개는 hello 만 보내고 래치(`_resumeAfterNegotiation`)를 세우며, `Negotiate` 가 계약·기능·신원(`SendPeerIdentity`)까지 끝낸 뒤 래치를 소비해 재전송을 푼다. 협상을 끄면 재개 시 바로 재전송한다(종전 동작). 회귀: `A_resent_call_follows_the_renegotiated_identity_instead_of_racing_it`(두 옵션 동시 사용 — 재개 직후 프레임은 `hello` 뿐, 협상 ack 후 `hello`·`identity`·`request` 순서, 실제 프레임을 `RequirePeerIdentity` 리스너에 재생해 `PermissionDenied` 대신 응답).
- **B2 — 재전송이 와이어 데드라인을 잃었다.** 재전송 시점의 `PeerFeatures` 를 다시 읽어 V2 요청을 만들었는데, `ResetNegotiationForNewSession` 이 비트를 0 으로 만든 뒤라 `DeadlineUnixMs=0` 이 됐다. 이제 등록 시점에 `CarriesWireDeadline` 로 제1 시도의 판정을 `ResendDescriptor.HadWireDeadline` 에 기록하고 재전송은 그 값을 쓴다 — 새 세션의 교집합이 달라도 호출의 남은 예산은 그대로다([[05-Decisions/0007-peer-identity-and-session-resume|ADR-0007]] 결정 10). 회귀: `A_resent_call_keeps_its_remaining_wire_deadline`(30초 예산 → 끊김 → 재개 → 재전송 `DeadlineUnixMs > 0` 이고 `[원본−5초, 원본]` 범위 — 예산 유지, 연장·리셋 없음).
- **되돌림 프로브 2건** — B1 만 되돌리면 순서 테스트만 `Expected: ["hello"] / Actual: ["hello", "request"]` 로 실패, B2 만 되돌리면 데드라인 테스트만 "the resend dropped the wire deadline the first attempt carried" 로 실패(각 8/9 통과 — 한 픽스가 다른 테스트를 구제하지 않음을 확인).
- **N1 — 혼용 배포 스크립트 견고화.** 3회 중 1회 `v3.7.0 server + 새 client` 가 `[server] EchoSum -> 7.75` 줄을 못 남기고 타임아웃했다(브랜치 귀책 아님). 원인 후보는 역방향 콜백과 클라이언트 꼬리 대기의 경쟁(포트 재사용은 아님 — 케이스마다 새 포트를 잡고 준비 줄에서 포트까지 확인한다). 수정: 케이스별 로그 분리 + 실패 시 `${TMPDIR}/drpc-mixed-logs-<stamp>` 로 복사한 경로 출력(임시 트리와 함께 증거가 사라지던 문제), 역호출 줄은 즉시 grep 대신 최대 10초 폴링, 샌드박스 클라이언트 꼬리 대기 500ms→2s, 샌드박스 서버가 실패한 역호출을 `[server] <단계> failed: <예외>`로 기록(종전엔 한 줄도 없었다). 재시도 로직은 넣지 않았다 — 호환성 게이트의 재시도는 실제 회귀를 숨긴다. 증거: 5회 연속 PASS.
- **게이트** — `dotnet build DRPC.slnx --no-incremental` 경고 0·오류 0, `-c Release --no-incremental` 경고 0·오류 0, `dotnet test DRPC.slnx -c Release --no-build` **330 통과 0 실패 0 건너뜀**(106 생성기·151 Shared·73 E2E — Shared +2), `--filter AllocationBudget` 6건 통과(Debug 모드에서는 이 머신에서 5건이 예산 초과로 실패하나 `git stash` 로 확인한 선존 환경 문제 — 할당 게이트는 Release 로 돌린다), `bash Sandbox/mixed-version-check.sh` **5회 연속 PASS**. 문서: Feature-Spec(3.9)·Architecture(Overview)·Configuration·Changelog·README·`skills/drpc/SKILL.md`. 상세 보고: `.crew/audit/lfeat/RPC_fix1_report.md`.

## 2026-11-29 — v3.9.0: 피어 신원(F06)·세션 재개(F08) — 순수 추가 와이어

L 기능 라운드 1(F06·F08) 이다. 두 기능 다 **옵트인**이고, 옵션을 쓰지 않은 허브는 3.8.3 과 같은 바이트·같은 동작이다. 브랜치 `feature/l1`, 커밋 접두 `feat(RPC)-F06:` / `feat(RPC)-F08:`. 버전을 `4.0.0` 이 아니라 `3.9.0` 으로 정한 근거는 [[05-Decisions/0007-peer-identity-and-session-resume|ADR-0007]] — 기존 메시지 레이아웃·기본값·미협상 경로가 한 바이트도 바뀌지 않았다.

- **F06 — 앱 신원 핸드셰이크.** 새 기능 비트 `RpcPeerFeatures.PeerIdentity`(0x4) + 신규 메시지 id 7(`RpcPeerIdentityMessage`: `PeerId`, `PeerRole`)·8(`RpcPeerIdentityAckMessage`: `Accepted`, `Reason`). hello(id 3) 레이아웃은 건드리지 않았다 — 필드를 더하면 3.7/3.8 피어의 역렬화가 깨져 세션이 끊기지만, 모르는 id 는 그 비트를 광고한 피어에게만 나가므로 구버전은 이 프레임을 영원히 받지 않는다. 서버 검증은 `RpcPeerIdentityOptions.AllowedPeerIds`/`AllowedPeerRoles`(ordinal, 목록을 걸면 필수가 된다)·`RequirePeerIdentity`, 거부 시 ack(false, 사유)를 **flush 한 뒤** 끊어 사유를 와이어에 남긴다. 검증 전 수신 호출은 `PermissionDenied`(6), 비트 없이 도착한 신원·세션 내 중복 신원은 거부(위조·주입 차단). 전송 인증(mTLS·인증서 회전)은 COM 소관이라 RPC 는 소비만 한다(lift-down).
- **F08 — 세션 재개.** `RpcEndpointOptions.SessionResume` 옵트인. 끊기면 정책이 둘이다 — **기본값 `FailNonIdempotent`**(대기 호출을 `RpcFaultException(callId, SessionLost)` 로 종결)와 `ResendIdempotent`(`IsIdempotent(hubTypeName, methodId)` 가 true 인 호출만 재전송). 재연결은 COM `ReconnectingConnector` + `ReconnectPolicy` 를 소비해 새 채널을 dial 하고, **같은 허브 인스턴스**가 `ReattachSession(ISession)` 으로 새 세션에 재부착한다(호출자가 쥔 허브 참조가 살아야 한다). 예산은 호출 소유라 끊긴 시간이 되돌아오지 않고, 만료 호출은 재전송 대신 `TimeoutException` 이다. 포기는 `AbandonSessionResume` → 전원 `SessionLost`(9, 호출 측 전용 코드) + `Disconnected` 1회. 명시적 `Disconnect()` 는 재개를 이긴다.
- **새 표면** — 타입 `RpcPeerIdentityOptions`·`RpcSessionResumeOptions`(및 `RpcSessionResumeMode`), 옵션 `RpcEndpointOptions.PeerIdentity`/`SessionResume`, 허브 `PeerId`/`PeerRole`/`PeerIdentityRejectionReason`/`IsPeerIdentityVerified`/`IsSessionResumeEnabled`/`SessionLost`/`ReattachSession`/`AbandonSessionResume`/`AttachSessionResumeDriver`. 계약(인터페이스) 변경은 0 — 멱등 판정을 속성이 아니라 옵션 델리게이트로 둔 이유다(`ReceiverFilter` 선례).
- **관심사 하나만 바뀜** — `rpc.connections.active` 가드가 이벤트 1회 해제에서 **상태 전이** 로 바뀌었다. 재개한 허브는 소켓보다 오래 살아서, 재개 성공 시 +1·포기 시 −1 로 계속 맞춰야 게이지가 샌다. 재개를 쓰지 않는 허브는 동작이 같다(끊김 1회에 −1 1회).
- **게이트** — `dotnet build DRPC.slnx -c Release --no-incremental` 경고 0·오류 0, `dotnet test DRPC.slnx -c Release --no-build` **328 통과 0 실패 0 건너뜀**(106 생성기·149 Shared·73 E2E — Shared +16), `--filter AllocationBudget` 6건 통과(예산 무변경), `bash Sandbox/mixed-version-check.sh` PASS(v3.7.0 양방향). 문서: ADR-0007·Feature-Spec(3.9)·Public-API·Configuration·README·`skills/drpc/SKILL.md`. 상세 보고: `.crew/audit/lfeat/RPC_wave1_report.md`.

## 2026-11-29 — 라운드 4 수렴 수정: 수신 예산 포화·수신 계기 시작 시점 스냅샷

감사 라운드 4 의 수정 대상 2건(`RPC-SEC-002`·`RPC-ARCH-022`)만 고쳤다. 기록 전용 항목(ARCH-023~026, 이월 PERF-004·ARCH-018·ARCH-019)은 건드리지 않았다 — 브랜치 `audit/round4`, 커밋 접두 `fix(RPC)-SEC-002:` / `fix(RPC)-ARCH-022:`.

- **SEC-002 — 예산이 `int` 를 넘으면 `int.MaxValue` ms 로 포화(좌표사 결정).** 와이어 `DeadlineUnixMs` 에는 상한이 없는데 `RemainingBudgetMs` 가 남은 예산을 `long` 그대로 돌려줘 `CancelAfter(TimeSpan.FromMilliseconds(...))` 에 들어갔다. `long.MaxValue` 데드라인은 `TimeSpan.FromMilliseconds` 에서 `OverflowException`, 흔한 60일 `TimeoutMs` 는 `CancelAfter` 상한(0xFFFFFFFE ms ≈ 49.7일) 초과로 `ArgumentOutOfRangeException` — 둘 다 디스패치 예외 방화벽이 받아 호출자가 핸들러 대신 `Unhandled` 오류와 스택 트레이스를 받았다. 이제 `Math.Min(remaining, int.MaxValue)` 로 자르고, XML(`RemainingBudgetMs`)·Public-API 수신 동작·Observability·README·SKILL 에 "예산이 `int` 범위를 넘으면 `int.MaxValue` ms(약 24.8일)로 포화"를 명시했다. 포화는 만료(`0`)와 구분되므로 잘린 예산이 `ExpiredCall`/조기 `Timeout` 으로 오분류되는 경로가 없다(만료 판정은 여전히 `remaining <= 0`). 회귀: `A_budget_past_the_timer_maximum_still_runs_the_handler`(`long.MaxValue`·60일 두 케이스 — 핸들러 1회 실행, 정상 응답 1건, in-flight 0). 되돌림 프로브: 수정 전 두 케이스 모두 `Expected: 1 / Actual: 0`(핸들러 미실행).
- **ARCH-022 — 수신 계기는 호출 시작 시점 스냅샷으로 게이트.** `TryBegin` 은 `AnyListener`(메트릭 또는 트레이스)로 상태를 잡지만 `Report` 는 보고 시점의 계기별 `Enabled` 로 판정했다 — Activity 만 듣는 수집기가 있으면 상태가 생기고, 호출 도중 메트릭 수집기가 붙으면 시작을 못 본 완료 1건·가동시간 규모 duration·음수 `rpc.calls.active` 가 기록됐다. 이제 `InboundCallMetrics` 가 `RpcMetrics.Enabled`(시작 카운터)와 `ActiveGaugeEnabled`(액티브 게이지)를 시작 시점에 보관하고 `Report` 가 그 값으로만 계기를 낸다(신설 `internal static bool ActiveGaugeEnabled => CallsActive.Enabled`). 트레이스 쪽(Activity 생성·상태·종료)은 게이트와 무관하게 그대로다. 회귀: `A_metric_collector_attached_mid_call_sees_no_completion_without_a_start`(트레이스 전용 리스너로 시작 → 핸들러 중지 중 `MetricCapture` 부착 → 해제 — completed/duration/active 합 0, 응답 1건, Activity 1건). 되돌림 프로브: 수정 전 `Expected: 0 / Actual: 1`(completed).
- **게이트** — 빌드 `-c Release --no-incremental` 경고 0·오류 0, 전체 테스트 **312 통과 0 실패 0 건너뜀**(106 생성기·133 Shared·73 E2E, Shared +3), `--filter AllocationBudget` 6건 × 3회 통과(예산 780 B 무변경 — 리스너 없는 기본 경로는 두 픽스 전후 동일), `bash Sandbox/mixed-version-check.sh` PASS(양방향 v3.7.0 호출). 문서: Public-API·Observability(새 절 "수집기 부착 시점과 부분 수집기")·README·`skills/drpc/SKILL.md`(Timeout budgets·Round 2 cancel·Round 3 관측 bullet). 상세 보고: `.crew/audit/round4/RPC_fix_report.md`.

## 2026-11-29 — v3.8.1 CI 실패 해소: 일방 수신 경로 등록 제거·디스패치 박스 216→168 B (예산 상향 없음)

`DRPC.Shared.Tests` 의 할당 게이트 `IncomingDispatchOfSuspendingImplementation_StaysWithinAllocationBudget` 가 CI(ubuntu) 에서 `805 B / 예산 780 B` 로 실패했다. **예산을 올리지 않고 할당을 줄이는 쪽으로** 해소했다(브랜치 `audit/round3`, 커밋 접두 `fix(RPC)-PERF:`).

- **원인은 라운드 3 이 박스에 얹은 필드** — 계측 로컬 7개(F01)·`callState`(F02)·`cancelled`·try/finally wrap 이 누적되어 디스패치 상태머신 박스가 병합 시점 128 B → **216 B/24필드**가 됐다. 수정 전 트리에서 같은 테스트를 5회 격리 실행하면 772·763·714·**785(실제 실패)**·766 B — 게이트에 여유가 없었다(런 간 ±80 B).
- **일방 요청(`CallId == 0`)은 in-flight 추적을 건너뛴다** — `CallState`·`CancellationTokenSource`·`_inFlightCalls` 삽입 없음. 응답 채널도, id 0 을 지목하는 피어 취소도 존재하지 않으므로 등록은 아무도 읽을 수 없는 비용이었다. 강제 지점은 `BeginInboundCall` 한 곳(`CallId == 0` → null)과 V2 수신 경계(`cancellable: message.CallId != 0`) — 진입로가 낡은 플래그를 넘겨도 규칙이 사라지지 않는다. 핸들러 실행·예외 격리·계측·`MaxConcurrentIncoming` 슬롯은 그대로다.
- **계측 7필드 → 조건부 `InboundCallMetrics` 객체** — 수집기가 붙었을 때만 할당되고(`RpcMetrics.AnyListener` — 메트릭 또는 트레이스 수집기), 붙지 않은 기본 경로는 참조 1개만 낸다. 이름 해석(`MethodNameOf`)도 같은 가드 안에서만 하므로 등록 이름표 없는 허브에서 `"#id"` 문자열이 매 요청 할당되지 않는다(구현 중 실측으로 잡은 자체 회귀). `cancelled`/`mode` 로컬은 패턴 매치와 `table` 스냅샷 재계산으로 대체해 박스 필드 2개를 지웠다.
- **계약 변화 1건(문서 반영)** — 일방 호출의 핸들러 토큰은 이제 `CancellationToken.None` 이다(등록이 없으므로 세션 끊김이 취소할 대상도 없다). 원격 cancel 은 id 0 을 지목할 수 없고, 끊김은 `hub.IsDisconnected`/`Disconnected` 로 관찰한다 — `RpcCallContext` XML·Feature-Spec·Architecture/Overview·Known-Issues·README·SKILL 에 명시. 만료 데드라인 drop 은 `CallState.Expired` 대신 봉투 재판독으로 유지했다(`One_way_request_past_its_deadline_never_runs_the_handler`).
- **회귀 고정·되뒬림 프로브** — `One_way_request_runs_its_handler_without_registering_an_in_flight_call`(핸들러 중지 중 `_inFlightCalls` = 0, 응답 0건), `Cancellable_envelope_for_call_id_zero_registers_nothing`(등록 지점 단위), `One_way_request_past_its_deadline_never_runs_the_handler`. 프로브: 두 가드를 되돌리면 첫 두 테스트가 `Expected: 0 / Actual: 1` 로, 만료 보존을 되돌리면 세 번째가 핸들러 실행 1건으로 실패.
- **측정** — 상태머신 박스 **216 B/24필드 → 168 B/16필드**, 게이트 테스트 `--filter AllocationBudget` 3회 중앙값 **750 → 689 B**(최악 710 = 9.0 % 여유), 격리 5회 중앙값 766 → 687 B. 양방향 경로는 불변(352/352/104/416/32 B). 상세: `03-Reference/Performance.md` 2026-11-29 항목.
- **게이트** — `dotnet build DRPC.slnx -c Release --no-incremental` 경고 0/오류 0, `dotnet test DRPC.slnx -c Release --no-build` **309 통과**(106 생성기 / 130 단위 / 73 E2E)·실패 0·건너뜀 0, `Sandbox/mixed-version-check.sh` PASS(v3.7.0 양방향, 일방 메시지 포함).

## 2026-11-29 — 라운드 3 재검토 BLOCK 1건·NOTE 4건 해소 (인바운드 등록 누수·회귀 고정·문구 정합)

재검토 판정서(`.crew/reviews/round3-RPC.md`, **BLOCK**)의 차단 사유와 NOTE-1·2·3·4 를 처리했다. 브랜치 `audit/round3`, 커밋 접두 `fix(RPC)-ARCH-0xx:`. 직전 수정 보고(`.crew/audit/round3/RPC_fix_report.md`) §7 의 "조기 반환도 `finally` 가 등록을 정리한다"는 서술은 사실이 아니었다 — 코드가 아니라 그 서술에 코드를 맞췄다.

- **BLOCK — ARCH-017 이 도입한 인바운드 등록 누수** — `BeginInboundCall` 을 인가 앞으로 옮기면서 해제는 핸들러 `try` 의 `finally` 에만 남아, 인가 거절(`PermissionDenied`)과 미지의 메서드(`unknown_method`) 조기 반환이 `_inFlightCalls` 항목(과 그 `CancellationTokenSource`, 데드라인이 있으면 `CancelAfter` 타이머)을 허브 수명 동안 남겼다. 협상된(V2) 피어는 같은 요청을 반복하는 것만으로 서버 메모리를 무한정 늘릴 수 있었고, 누수된 id 는 이후 "이미 진행 중"으로 영구 거절됐다. 해제를 등록을 감싸는 바깥 `finally`(`HubBase.ProcessRequestAsync`)로 옮기고 핸들러 쪽 중복 해제를 지웠다 — 등록과 해제가 모든 경로에서 대칭이다(등록이 응답 송신까지 유지되는 것은 무해하다). `EndInboundCall` 은 `KeyValuePair` 로 지우므로 같은 id 의 다른 호출을 건드리지 않고, 시작 전에 만료된 호출은 애초에 등록되지 않았으므로 해제도 없다(주석 정정). 회귀 테스트 `InboundCallLifecycleTests.Early_returns_leave_no_registration_behind` 가 인가 거절 5회 + 미지의 메서드 5회 뒤 `_inFlightCalls` = 0, `InFlightRequestCount` = 0, 오류 프레임 10건을 고정한다. 되돌림 프로브(바깥 `finally` 의 해제 제거)에서 `Expected: 0 / Actual: 10` 으로 실패함을 확인했다.
- **NOTE-1 — ARCH-011 문구·기록 정합** — `RpcEndpointOptions.PeerFeatures` 에 `[Obsolete]` 를 붙였다(메시지: 협상 결과는 `HubBase.PeerFeatures` — 서버는 옵션 인스턴스를 피어와 공유한다). 속성은 계속 `None` 이고 `internal set` 도 유지하므로 소스·바이너리 호환은 그대로이며, 읽는 쪽에만 CS0618 경고가 난다(그 값을 `None` 으로 고정하는 테스트 3파일은 파일 단위 `#pragma warning disable CS0618` + 사유 주석). 근거(3.8.1 태그·섹션)가 없던 "3.8.1 이후" 표기는 버전을 없애는 쪽으로 정합했다 — XML·README 는 "no hub populates it" / "`[Obsolete]`(호환용)", `Configuration.md`·`Public-API.md`·`Architecture/Overview.md`·`skills/drpc/SKILL.md` 도 `[Obsolete]` 와 CS0618 을 명시한다.
- **NOTE-2 — ARCH-012 는 구조적 보장이며 회귀 고정 대상이 아니다** — `_contractGate` 락 수정은 x86-64 TSO 에서 되돌려도 스트레스 테스트가 통과한다(원 결함은 weak memory 모델 대상). 테스트는 회귀 그물이 아니라 락 구조를 지키는 문서 역할이고, ARM/weak-memory 대상에서만 실패가 재현된다는 사실을 기록으로 남긴다.
- **NOTE-3 — ARCH-016 회귀 테스트 추가** — `F10MultiEndpointTests.Client_gauge_is_released_when_the_hub_is_already_disconnected_when_returned` 가 커스텀 허브 팩토리에서 `NotifyDisconnected` 를 먼저 발생시켜 "구독 시점에 이미 끊긴" 창을 결정적으로 만든다(실제 루프백 RUDP). `rpc.connections.active` 합계 0, 측정 발생 1회 이상을 요구한다. 되돌림 프로브(`if (hub.IsDisconnected) ReleaseConnection();` 제거)에서 `Expected: 0 / Actual: 1` 로 실패함을 확인했다. 기존 계측 테스트의 인라인 `MeterListener` 는 `ActiveConnectionsGauge` 헬퍼로 정리해 같은 수집기를 공유한다.
- **NOTE-4 — ARCH-021 혼용 하네스 정리** — `run_case` 의 4번째 인자 `patched`(선언만 되고 쓰이지 않음)와 호출부의 `1` 을 제거했고, 같은 빌드 가드는 `git diff --quiet` 대신 `git status --porcelain -- Source Sandbox` 를 보므로 **스테이징된 변경**(과 미추적 파일)도 "검사할 혼용 버전이 있다"로 인정된다(종전에는 스테이징만 한 상태를 같은 빌드로 오판해 즉시 fail 했다).
- **게이트** — `dotnet build DRPC.slnx -c Release --no-incremental` 경고 0/오류 0, `dotnet test DRPC.slnx -c Release --no-build` **306 통과**(106 생성기 / 127 단위 / 73 E2E)·실패 0·건너뜀 0, `Sandbox/mixed-version-check.sh` PASS(동적 포트, `v3.7.0` 양방향).

## 2026-11-29 — 라운드 3 수렴 수정: ARCH 10건 (수신 취소·id 검증·관측성·혼용 하네스)

라운드 3 수렴 감사(`.pi-glla/audit-loop/round-3/findings.md`)의 수정 대상 10건(RPC-ARCH-009·010·011·012·013·014·015·016·017·021)을 처리했다. 브랜치 `audit/round3`, 커밋 접두 `fix(RPC)-ARCH-0xx:`. 기록 전용 3건(ARCH-018·019·020)과 PERF P3 는 설계대로 손대지 않았다.

- **ARCH-010 (S1) — 세션 끊김이 인바운드 토큰을 취소한다** — `RaiseDisconnected()` 가 `_inFlightCalls` 를 순회해 각 `CallState.Source` 를 취소한다(`CancelInFlightIncomingCalls`, `RemoteCancelled` 도 1 로). `RpcCallContext.CancellationToken` XML 이 약속하던 3트리거(호출자 취소·데드라인·세션 끊김)가 이제 실제와 일치하며, 죽은 피어의 핸들러가 `MaxConcurrentIncoming` 슬롯을 쥔 채 계속 도는 상태가 사라진다. DRPC 는 여전히 사용자 메서드를 강제 중단하지 않는다 — 토큰을 취소할 뿐이고, 끊김 뒤에는 보낼 수 있는 오류 프레임도 없다. V1(미협상) 쌍에는 cancel 프레임 자체가 없다.
- **ARCH-014 (S1) — 인바운드 호출 등록이 원자적** — `_inFlightCalls[callId] = state` 인덱서 대입을 `TryAdd` 로 바꾸고, 중복 id 는 핸들러를 실행하지 않고 `ValidationFailed`(7)로 즉시 거절한다(`rpc.calls.dropped{reason=duplicate_call_id}`). `EndInboundCall` 은 키가 아니라 **인스턴스**(`KeyValuePair`)로 제거하므로 뒤에 등록된 다른 호출의 `CallState` 를 지우거나 취소를 오배송하지 않는다.
- **ARCH-012 (S1) — 계약 비교가 인터리빙에서 사라지지 않는다** — `_contractHash` 를 volatile 로 쓰고, 버전·해시 비교와 `_contractEvaluated` 확정을 `_contractGate` 락 안에서 수행한다. 각 측이 게이트 진입 전에 자기 값을 쓰므로 늦게 들어간 쪽은 반드시 둘 다 본다(이전에는 두 읽기가 각자 상대 쓰기를 놓치면 `_contractEvaluated` 없이 조기 반환). 거부(`Disconnect()`)는 사용자 핸들러를 호출하므로 락 밖에서 한다.
- **ARCH-013 (S2) — 인바운드 `CallId` 범위 검증** — V2 요청의 `CallId`(long)가 `0..uint.MaxValue` 를 벗어나면 메서드를 실행하지 않고 피어 세션을 끊는다(`FitsResponseCallId`, `rpc.calls.dropped{reason=invalid_call_id}`). 응답 `ResponseCallId` 는 32비트 필드이므로 2^32 이상 id 는 다른 호출의 대기를 완료시킬 수 있었다. 한계는 XML·README·Feature-Spec 에 명시했고, 한계 자체를 없애려면 `DS_MessageProtocol` 에 64비트 응답 id 배리언트가 필요하다(교차요구, 이번 라운드 범위 밖).
- **ARCH-011 (S2) — `PeerFeatures` 는 허브(연결 단위) 상태** — `AttachEndpointOptions`/`Negotiate` 가 더 이상 공유 `RpcEndpointOptions` 인스턴스에 협상 결과를 쓰지 않는다. 속성은 소스 호환을 위해 그대로 두되(`internal set` 유지, 공개 API 변경 0) 항상 `None` 이며, XML·README·SKILL·Configuration·Public-API 가 `HubBase.PeerFeatures` 를 단일 진실로 안내한다(서버는 피어 N개가 옵션 1개를 공유하므로 "마지막 hello 를 보낸 피어" 값이 남아 거짓이 됐다).
- **ARCH-017 (S2) — 인바운드 등록을 권한 확인 앞으로** — `BeginInboundCall` 을 `await AuthorizeRequestAsync` 이전으로 옮겨, 비동기 인증이 진행되는 창에 도착한 취소가 핸들러 토큰에 도달한다. 거절 경로(`PermissionDenied`)의 의미·카운터는 그대로이고, 조기 반환은 `finally` 가 등록을 정리한다.
- **ARCH-015 (S2) — 부분 리스너에서 완료만 계수되지 않는다** — 시작 계측이 실행된 경우에만(`metricsOn`) 완료·오류·active 게이지를 기록한다. `rpc.calls.completed` 만 구독한 수집기에서 `duration` 이 가동 시간으로, `calls.active` 가 음수로 가던 문제가 사라졌다.
- **ARCH-016 (S2) — 클라이언트 연결 게이지 누수** — 구독 직후 `hub.IsDisconnected` 를 재확인하고, 증가·감소를 `Interlocked` 1회 게이트(`ReleaseConnection`)로 묶어 정확히 한 번만 감소한다(구독 창에서 끊긴 연결이 +1 로 남지 않는다).
- **ARCH-021 (S2) — 혼용 하네스의 거짓 PASS·고정 포트·유기 프로세스 제거** — `Sandbox/mixed-version-check.sh` 가 케이스마다 빈 UDP 포트를 동적으로 잡아 두 역할에 `--port` 로 넘기고(고정 9050·케이스 사이 `sleep 1` 제거), TFM 을 csproj 에서 유도하며, 클라이언트 종료 코드 0 을 요구하고, 통과 케이스 수를 `passes == 2` 로 코드에서 강제한다. `baseline-tag` 가 워킹트리와 같은 커밋이고 `Source`/`Sandbox` 변경도 없으면 "검사할 혼용 버전이 없다"로 즉시 실패한다. 기준 태그 트리는 임시 복사본에서 9050 리터럴과 stdin 종료 형태만 패치하고 RPC 코드는 태그 그대로 둔다(형태가 다르면 `fail` — 조용한 통과 없음). `<(sleep 600)`·FIFO 로 stdin 을 붙잡던 방식은 없앴다: Sandbox 서버/클라이언트가 `--port` 를 받고, **stdin 이 리다이렉션되면 서버는 강제 종료될 때까지 대기**하므로 하네스는 `</dev/null` 로 띄우고 유기 프로세스가 남지 않는다.
- **ARCH-009 (S2) — 릴리스 문서가 3.8.0 표면과 일치** — `Feature-Spec.md` 에 3.8 확장 절(협상·취소/데드라인·관측성·다중 엔드포인트·수용 기준)을 추가하고, 메시지 표에 id 3·4·5·6, 32비트 `CallId` 한계, "협상된 쌍에서만 취소가 전달된다"를 명시했다(종전 "수신측 구현은 끝까지 실행됨" 문장은 오해를 낳는 서술이라 정정). `Known-Issues.md` 의 "호출측 취소도 수신 구현을 중단시키지 않는다" 항목도 실제 동작(토큰 취소, 관측 필요, V1 은 미전달)에 맞게 고쳤다.
- **회귀 그물** — `Test/DRPC.Shared.Tests/InboundCallLifecycleTests.cs` 신규 9건(세션 끊김 취소·32비트 경계·중복 id·인증 중 취소·계약 경합 200회·불일치 거부 중 재진입·부분 수집기), `PeerContractNegotiationTests.Two_peers_sharing_one_options_instance_each_keep_their_own_negotiated_features`. 5개 프로브(010·013·014·015·017)는 수정 되돌림 상태에서 새 테스트가 실패함을 확인했고, 012 스트레스 테스트는 x86/x64 TSO 때문에 되돌려도 통과한다(약한 메모리 모델·ARM 대상 결함이라 결정적 재현이 어렵다 — 보고서에 명시).
- **게이트** — `dotnet build DRPC.slnx -c Release --no-incremental` 경고 0/오류 0, `dotnet test DRPC.slnx -c Release --no-build` **304 통과**(106 생성기 / 126 단위 / 72 E2E)·실패 0·건너뜀 0, `Sandbox/mixed-version-check.sh` PASS(동적 포트, `v3.7.0` 양방향).

## 3.8.0 — 2026-11-29 릴리스 (Round 2 기능 추가)

`v3.8.0` 태그로 게시. 라운드 2 기능 4종을 add-only 로 넣었다: **F04** 피어 계약·기능 협상(hello/ack id 3·4, `RpcEndpointOptions.EnableFeatureNegotiation` 기본 `false` — 기본값에서는 hello 를 한 번도 보내지 않아 3.7.0 피어와 혼용 배포 안전), **F02** 취소·데드라인 예산 전파(V2 요청 id 5·취소 id 6·`RpcCallContext` 옵트인), **F01** 관측성(`Meter("DRPC")`·`ActivitySource("DRPC")`, 리스너 없으면 계측 비용 0), **F10** 다중 엔드포인트 후보 순회·재접속 정책(`ReconnectPolicy.MaxAttempts` = 연속 실패 수)·`CurrentEndpoint`, **F11** 수신자 필터 훅(`RpcEndpointOptions.ReceiverFilter`, 기본 null = 방송 불변).

형제 패키지 핀: `MessageProtocol` **3.3.0**, `Communication.*` **2.9.0**. 와이어 레이아웃은 새 메시지 추가뿐이고 기존 3종은 불변, 공개 시그니처 삭제 0(추가만). 기본값 경로에서 hello/ack 이 나가지 않음을 E2E 로 고정했고, `Sandbox/mixed-version-check.sh` 가 `v3.7.0` 트리와 양방향 호출 성공을 실측한다. 게이트: `dotnet build DRPC.slnx -c Release --no-incremental` 경고 0/오류 0, `dotnet test DRPC.slnx -c Release --no-build` **294 통과 / 0 실패 / 0 건너뜀**.

## 2026-11-29 — 라운드 2 재리뷰 NOTE 4건 해소 (문구 정합 · XML 정정 · 계약 평가 완결)

재리뷰 판정서(`.crew/reviews/round2-RPC-rereview.md`, PASS_WITH_NOTES)의 NOTE-1~NOTE-4 를 처리했다. 브랜치 `feature/round2`, 커밋 접두 `fix(RPC):`/`docs(RPC):`.

- **NOTE-1 — "기본값이면 ack 도 0" 과장 5곳** — 기본값(`false`)도 옵트인 피어의 hello 에는 ack 로 답하므로(설계상 정상, E2E 3번 고정) `Document/_meta/Changelog.md`, `Document/03-Reference/{Configuration,Public-API}.md`, `Document/02-Architecture/Overview.md`, `skills/drpc/SKILL.md` 를 "hello 를 한 번도 보내지 않는다(ack 은 피어가 hello 를 보냈을 때만 나간다)"로 통일했다. `README.md`·`Public-API.md` 의 기존 정확한 문장과 같은 표현이다.
- **NOTE-2 — `EnableFeatureNegotiation` XML 자기모순** — "양쪽 모두 켜야 한다"를 "시작하는 쪽만 옵트인하면 되고, hello 를 받은 피어는 옵트인 없이 ack 로 기능을 얻는다"로 고쳤다(NuGet XML 문서에 실리는 문장).
- **NOTE-3 — `ReconnectPolicy` XML 이 pass 기준** — `MaxAttempts` 를 "라운드 수"가 아니라 "연속 접속 실패 수(후보 1회 시도 = 1)"로 정정했다. 구현(`RpcClient.cs` `NextDelay(consecutiveFailures - 1)`)·README·SKILL 과 일치.
- **NOTE-4 — hello 가 `PublishContract` 보다 먼저 오면 해시 비교가 영구 생략** — `EvaluateContract()` 가 로컬 해시(`_contractHash`)가 아직 없으면 평가를 확정하지 않고 보류하며, `PublishContract` 의 재진입이 비교를 완성한다. 피어 해시→버전 순서로 쓰고 버전은 volatile 로 읽고 써서 게시 스레드가 hello 내용을 확실히 본다. 게시 시점에 완성된 거부는 hello 도 보내지 않는다(ack 과 같은 규칙). 계약을 게시하지 않는 수제 허브는 비교할 계약이 없으므로 불일치를 보고하지 않는다.
- **회귀 그물** — `PeerContractNegotiationTests.Hello_before_the_contract_is_published_is_compared_once_the_contract_is_published` 와 `A_rejection_completed_by_the_publish_sends_no_hello` 가 새 경로를 고정한다(수정 전 코드에서 둘 다 실패함을 확인).
- **게이트** — `dotnet build DRPC.slnx -c Release --no-incremental` 경고 0/오류 0, `dotnet test DRPC.slnx -c Release --no-build` **294 통과**(106 생성기 / 116 단위 / 72 E2E)·실패 0·건너뜀 0.

## 2026-11-29 — 라운드 2 리뷰 BLOCK 해소: 기능 협상을 **옵트인**으로 전환 (혼용 배포 안전)

라운드 2 리뷰 판정서(`.crew/reviews/round2-RPC.md`, BLOCK)의 지적을 처리했다. 좌표사 결정: 혼용 배포 안전이 우선이므로 **기능 협상을 옵트인**으로 바꾼다. 커밋 접두 `fix(RPC)-F04:`, 브랜치 `feature/round2`.

- **BLOCK — 혼용 배포 불가** — 라운드 2 구현은 새 허브가 생성자에서(계약 게시 직후) **무조건** hello(id 3)를 보냈다. 3.7.0 피어는 그 프레임을 역직렬화하지 못해(`Message type with ID 553648131 is not registered`) 세션을 스스로 끊었고, 양방향 모두 첫 호출조차 성립하지 않았다. `RpcEndpointOptions.EnableFeatureNegotiation`(기본 `false`)을 추가해 **기본값에서는 hello 를 와이어에 한 번도 보내지 않게**(ack 은 피어가 hello 를 보냈을 때만 나간다) 했다 — `PeerFeatures == None`, V1 경로·바이트 레이아웃이 3.7.0 과 동일하다. 혼용 배포 조건: **기본값 그대로면 3.7.0 피어와 양방향 통신**, 협상을 쓰려면 모든 피어가 3.8 이상이어야 한다(3.8 끝끼리는 한쪽만 켜도 되지만, 켜지 않은 쪽은 스스로 시작하지 않고 상대 hello 에만 ack 한다).
- **송신 시점** — 생성자는 옵션을 알기 전에 `PublishContract` 를 실행하고, 옵션은 접속/리스너 수락 직후 `AttachEndpointOptions` 로 도착한다. `SendHello` 가 옵션을 첫 검사로 보고(보류 시 `_helloSent` 를 소모하지 않는다), `AttachEndpointOptions` 가 계약이 이미 게시됐고 옵션이 켜졌으면 보류된 hello 를 송신한다.
- **수신은 무조건** — 받은 hello 는 옵션과 무관하게 ack 로 응답하고 그 피어에 대해 기능을 활성화한다(hello 를 보내는 빌드는 id 3·4 를 아는 신버전뿐이라 안전). 거부 경로(`RejectContractMismatch`)에서는 `Disconnect()` 뒤 ack 를 보내지 않는다 — `Negotiate` 끝의 도달 불가 `if (_contractMismatchRejected) return;` 죽은 코드도 제거했다.
- **F01 잔여 2건** — (a) `rpc.calls.failed` 의 `code` 는 `RpcErrorCode` 십진 문자열이거나 전송 실패 로컬 사유 `send_failed` 라는 것을 계기 설명·문서에 명시(와이어 코드가 없는 실패라 코드 값으로 바꾸지 않았다). (b) 응답 전송이 실패하면 종전에는 `failed{send_failed}` 와 `completed{status=ok}` 가 같이 남았다 — `SendOrRecordAsync` 가 전달 성공 여부를 돌려주고 `status` 가 `ok`/`error` 로 갈린다.
- **F10 잔여 2건** — (a) `MaxAttempts` 를 라운드(후보 전체 순회) 대신 **연속 접속 실패 수**로 세어 `Communication.Shared.Reconnect` 문서 의미와 맞췄다(`NextDelay(consecutiveFailures - 1)`, 예외 문구도 같은 수). (b) 프로세스 전역 `static SemaphoreSlim ConnectGate` 를 **목적지별** 게이트(`ConcurrentDictionary<destinations, SemaphoreSlim>`)로 바꿔 무관한 클라이언트끼리 머리 막힘(head-of-line)이 사라졌다.
- **회귀 그물** — E2E `RpcNegotiationOptInTests` 가 기본 옵션의 실제 왕복에서 세션 직렬화 경계를 감싸 hello/ack 프레임이 **한 번도** 송신되지 않음을 고정하고, 옵트인 대조군·비옵트인 측의 ack 응답도 함께 고정한다. `Sandbox/mixed-version-check.sh` 는 `git archive v3.7.0` 트리를 임시로 풀어 구버전/신버전 서버·클라이언트를 양방향 실행하고 `Add(2,3)==5` 와 서버→클라이언트 `EchoSum==7.75` 를 확인한다(실측 출력: `.crew/audit/round2/RPC_mixed_evidence.txt`).
- **문서 정정** — `README.md`·`skills/drpc/SKILL.md`·`Document/02-Architecture/Overview.md`·`Document/03-Reference/{Public-API,Configuration,Observability,Performance}.md` 의 "exactly as before" 문장을 옵트인 사실과 일치하게 고쳤고, 스펙 `.crew/audit/round2/RPC_r2.md` §F04-2·4·5 도 같은 결론으로 정리했다.
- **게이트** — `dotnet build DRPC.slnx -c Release --no-incremental` 경고 0/오류 0, `dotnet test DRPC.slnx -c Release --no-build` **292 통과**(106 생성기 / 114 단위 / 72 E2E)·실패 0·건너뜀 0, 혼용 스크립트 양방향 성공.

## 2026-11-29 — 라운드 2 기능 추가 (F04 계약 협상 · F02 취소/예산 · F01 관측성 · F10 다중 엔드포인트 · F11 수신자 필터)

브랜치 `feature/round2`(main `1138d92` 에서 분기). 항목별 커밋 1개, 되돌리면 실패하는 회귀 테스트를 동반한다.
**불변 조건**: 기존 공개 시그니처 유지(추가·옵션 오버로드만), 기존 와이어 레이아웃 무변경(신규 메시지 id 3–6 으로만 확장).

| 항목 | 커밋 | 내용 |
| --- | --- | --- |
| F04 | `78bad53` | 피어 hello/ack(id 3·4), `RpcContract`(Version 2·FNV-1a 64 해시), 기능 교집합(`Cancellation`·`DeadlineBudget`), 불일치 카운터·Trace·`RejectContractMismatch`, `PeerFeatures`·`AttachEndpointOptions`, 생성기 `PublishContract`/`PublishMethodTable`. **hello 송신은 이후 BLOCK 해소 항목에서 `EnableFeatureNegotiation` 옵트인(기본 `false`)으로 바뀌었다** |
| F02 | `ebd718f` | V2 요청(id 5)·취소(id 6)·`RpcCallContext`(CallContext 옵트인), 송신 취소 → 로컬 종료 + cancel 1회, 수신 예산 CTS·예산 0 즉시 `Timeout`, 취소 응답 정확 1회·슬롯 회수, `RpcErrorCode.Cancelled`(8) |
| F01 | `b349ae2` | 수신 계측 지점(Meter·ActivitySource), `rpc.calls.*`·`rpc.call.duration`·`rpc.requests.dropped`·`rpc.connections.active`, RpcHost 연결 게이지, Observability 레퍼런스 문서 신설 |
| F10 | `b54996a` | `RpcEndpoint`·`Endpoints`·`ReconnectPolicy`(COM 2.9.0 타입 그대로 소비), 후보 순회·백오프·취소 가능 대기·`RpcClient.CurrentEndpoint`, 클라이언트 `endpoint` 태그 |
| F11 | `a92f01f` | `RpcEndpointOptions.ReceiverFilter`·`HubBase.ConnectionId`·`ShouldSendToPeer` 생성기 게이트. 기본 null = 기존 브로드캐스트 불변, 필터 예외는 그 1건만 미전송 + 카운터 |

핀: `CommunicationPackageVersion` **2.8.0 → 2.9.0** (`ReconnectPolicy` 게시분 채택, 좌표사 지시). `MessageProtocolPackageVersion` 은 3.2.2 유지.
게이트: `dotnet build DRPC.slnx -c Release --no-incremental` 경고 0/오류 0, `dotnet test DRPC.slnx -c Release --no-build` **284 통과**(106 생성기 / 111 단위 / 67 E2E)·실패 0·건너뜀 0(직전 244 에서 증가).

## 3.7.0 — 2026-11-29 릴리스 (Round 1 감사 개선)

`v3.7.0` 태그로 게시. 라운드 1 감사에서 확정한 7개 결함(ARCH-001·002·003·004·007, SEC-001, PERF-001)과 Release 빌드 경고 6건을 수정했고, 형제 패키지 핀을 `MessageProtocol` 3.2.2 · `Communication.*` 2.8.0 으로 올렸다. 공개 표면은 **추가만** 있다(`RpcEndpointOptions.AllowInsecurePlaintextDefaults`, 선택 인자 추가 — 소비자 재컴파일 필요). 동작 변경 2건: 비-nullable `string` 반환은 피어가 null 을 보내도 `string.Empty` 로 정규화(계약 위반 방지), `MaxConnections = 0` 은 전송에 `int.MaxValue` 로 매핑(Communication 2.8.0 의 `?? 1000` 해석 회피). 게이트: `dotnet build DRPC.slnx -c Release --no-incremental` 경고 0/오류 0, `dotnet test DRPC.slnx -c Release --no-build` 244 통과/0 실패.

## 2026-11-29 — Round 1 리뷰 지적 수정: `MaxConnections` 무제한 매핑·비-nullable `string` 반환 정규화·문서 정정

브랜치 `audit/round1` 의 라운드 1 리뷰 판정서(`.crew/reviews/round1-RPC.md`, PASS_WITH_NOTES)가 지적한 9건을 처리했다. 지적별 커밋 1개, 되돌리면 실패하는 회귀 테스트를 동반한다.

| 지적 | 커밋 | 내용 |
| --- | --- | --- |
| 1 — `MaxConnections = null` 매핑 회귀 | `e9dc50e`·`816a71a` | `0 = 무제한` 이 전송 옵션에 `int.MaxValue` 로 나간다(2.8.0 은 `null` 을 `?? DefaultMaxConnections`(1000)로 해석) + 계약을 잘못 전파한 문서 6곳 정정 |
| 2 — 중첩 슬롯 고갈 증상 서술 | `7e3d9b0`(문서만) | `HubBase.cs` `gate.WaitAsync(0)` 실패 경로와 모순되던 "`RpcTimeout` 까지 교착" 서술을 "재시도 가능한 `Overloaded` 로 즉시 거절"로 정정(4곳) |
| 3 — 반환 경로의 `string` null | `99fd867` | 비-nullable `string` **반환**도 `string.Empty` 로 정규화(`__ReadReturn_*` 는 호출자에서 피어 응답 바이트를 읽는다) |
| 4 — fail-closed 무검증 | `6db6a81` | `AllowInsecurePlaintextDefaults = false` 평문 리스너가 `InvalidOperationException` 으로 시작을 거부하는 E2E + 전송 옵션 전달 단위 테스트 |
| 5 — 등록 누락 허브 문구 | `53c407b` | "모든 수신 호출이 `UnknownMethod`" → "등록 전에는 재시도 가능한 `Overloaded`"(진단 문구·생성 문서·스킬·Public-API) |
| 6 — 원장 상태 불일치 | `8000e84` | 라운드 1 원장의 ARCH-001 을 closed(7964979)로, 닫힌 6건 체크박스를 브랜치 실제와 일치 |
| 7 — "공개 API 시그니처 변경 없음" 문구 | `8000e84` | "추가만 있고 제거·의미 변경 없음(선택 인자 추가로 소비자 재컴파일 필요)"로 정정 |
| 8 — 테스트 위생(BOM·응답 대기) | `f84e7c8` | `HubBaseTests.cs` 첫 줄 BOM 제거, 슬롯 특성화 테스트가 응답 도착까지 기다린다 |
| 9 — 역방향 실패가 OOM | `47cd016` | 상한 계산을 포와(Long)시켜 8 × 10⁴ 조합이 되돌리면 OOM 이 아니라 결정적 진단 누락으로 실패한다 |

- **지적 1 (기능 회귀)** — `HubSessionFactory.CreateTransportOptions(..., maxConnections: 0)` 이 `RudpTransportOptions.MaxConnections = null` 을 실었다. Communication 2.7.1 에는 `??` 보정이 없어 `null` 이 곧 무제한이었지만, 2.8.0 은 `options?.MaxConnections ?? DefaultMaxConnections` 로 해석하고 설정자도 0 을 거부한다 — 즉 `RpcEndpointOptions.MaxConnections = 0`(문서화된 무제한)이 **1000 으로 캡**되고, 그마저도 DRPC 기본 상한 1024 **보다 낮았다**. 전송 옵션에는 `int.MaxValue` 를 싣는다(유일하게 실질 무제한인 정수 상한). `HubSessionFactoryTests.Transport_options_max_connections_maps_and_defaults` 가 `int.MaxValue` 와 "전송 기본 1000 보다 크다"를 함께 고정한다. 와이어 포맷 불변. (공개 API는 **추가만 있고 제거·의미 변경은 없다** — 선택 인자 추가로 기존 소스는 그대로 컴파일되지만, 재컴파일하지 않은 소비자 바이너리는 `MissingMethodException` 을 본다.)
- **지적 2 (문서가 코드와 모순, 코드 0줄)** — `Incoming_SlotIsHeldAcrossTheHandlerAwait` 특성화 테스트는 상한 초과 수신이 `Overloaded` 로 즉시 거절됨을 단언하는데, 문서는 "양쪽이 슬롯을 다 채우면 서로의 응답을 기다리며 `RpcTimeout` 까지 교착"이라고 적어 짝이 맞지 않았다. 코드 경로(`HubBase.ProcessRequestAsync`: `slotHeld = await gate.WaitAsync(0)` → 즉시 `Overloaded`("Hub is at MaxConcurrentIncoming capacity."))를 근거로, 중첩 1홉이 상대 슬롯 1개를 추가로 요구하고 상한이 얇으면 정당한 호출이 **재시도 가능한 `Overloaded`** 로 즉시 실패한다고 적었다(`Known-Issues` 수신 슬롯 bullet·`Production-Hardening §11`·`skills/drpc/SKILL.md` 오용 행과 bullet·`.pi-glla/audit-loop/round-1/findings.md`·`summary.md`). `TimeoutMs` 처방은 교착 회피가 아니라 **핸들러 예산 관리**로 용도를 다시 적었다.
- **지적 3 (SEC-001 잔여 경로)** — 매개변수만 정규화하고 **반환 경로는 그대로** 뒀다. `__ReadReturn_*` 는 호출자 쪽에서 **피어가 만든 응답 바이트**를 읽으므로 "반환값은 피어 공급이 아니다" 주석 자체가 거짓이었고, 원격이 비-nullable `string` 계약에 null 을 돌려주면 호출자가 null 을 받아 NRE 로 이어졌다. 파라미터와 같은 규칙으로 통일했다: `RpcPayload.EmitRead` 의 `peerSupplied` 를 반환 호출처(`RpcHubEmitter.Payload.cs`·`RpcHubEmitter.Generic.cs`)에서도 `true` 로 넘기고, 배열·`List<T>`·`T?` 분기로 일관 전파한다. **비-nullable `string` 반환은 null 대신 `string.Empty`**(계약 위반 방지), `string?` 반환은 null 유지(계약이 이미 알린다). 와이어 포맷 불변 — 종전 라운드트립 기대 2건(`GetDefaultAsync<string>`·`BlendAsync<string, …>`)을 새 계약으로 갱신하고, `string` 반환·`List<string>` 반환·`string?` 반환을 E2E 계약 methodId 20–22 로 고정했다.
- **지적 4 (무검증)** — `AllowInsecurePlaintextDefaults = false` 는 ARCH-001 에서 공개 서술로 바로 더하고 실제 거부 경로는 아무 테스트가 밟지 않았다. 키·TLS 없이 `RpcHost.ListenWithOptionsAsync(port, new RpcEndpointOptions { AllowInsecurePlaintextDefaults = false }, …)` 가 전송의 fail-closed 가드로 `InvalidOperationException`("Refusing to start a plaintext RUDP listener with the public default connection key…")을 던지는 것을 E2E 로 고정했고, `HubSessionFactoryTests.Transport_options_plaintext_default_flag_is_forwarded` 가 플래그를 양방향(`true`/`false`)으로 전송 옵션에 전달하는지 단언한다. 되돌리면(전달을 `true` 로 고정) 두 테스트가 모두 실패한다.
- **지적 5 (stale 문구)** — DRPCGEN012(등록 누락)가 설명하는 증상이 ARCH-002 이전 것이다. 이제 미등록 허브는 빈 테이블로 `UnknownMethod` 를 만들지 않고 `_inboundTablePublished` 가 계속 false 라 `ProcessRequestAsync` 가 재시도 가능한 `Overloaded` 를 먼저 돌려준다(one-way 는 드레인 규칙대로 폐기). 진단 문구(`DiagnosticDescriptors.cs`), 생성 `RegisterRpcHandlers()` 문서 주석, 검사기 요약(`ConstructorRegistrationCheck.cs`), `skills/drpc/SKILL.md` 2곳, `Public-API.md` DRPCGEN012 행을 같은 서술로 맞추고, 진단 테스트가 메시지에 "retryable Overloaded" 가 들어가는지 단언한다.
- **지적 6 (원장 상태 불일치)** — 라운드 1 요약은 ARCH-001 을 **open**·커밋 `—`·"nuget.org 에 2.7.1 뿐" 위험으로 남겼지만, 같은 브랜치가 `7964979` 로 이미 핀을 올렸다(교차 저장소 블록은 해소됨). `open` → `closed`(`7964979`)로 바꾸고 "7964979 로 종결(단 `MaxConnections` 매핑은 리뷰 지적 1에서 수정)"를 명시했다. 상위 원장 `.pi-glla/audit-loop/findings.md` 의 Round 1 체크박스도 브랜치 실제와 맞췄다 — SEC-001·ARCH-002·ARCH-003·ARCH-004·ARCH-007·PERF-001 6건을 완료 처리하며 각 행에 커밋·검증 근거를 붙이고, ARCH-007 행의 "`RpcTimeout` 까지 교착" 문구는 지적 2와 같은 사실로 정정했다. `round-1/*.md` 는 `.gitignore:418`(`.pi-glla/`)로 추적되지 않으므로 그 수정은 디스크에만 남고, 커밋되는 것은 추적 중인 `findings.md` 다.
- **지적 7 (문구)** — 선택 인자를 더한 메서드는 소스 호환이지만 바이너리 비호환이다. "공개 API 시그니처 변경 없음"을 "추가만 있고 제거·의미 변경 없음(선택 인자 추가로 소비자 재컴파일 필요)"로 바꿨다(이 절·라운드 1 절·`.pi-glla/audit-loop/round-1/summary.md`).
- **지적 8 (테스트 위생)** — `HubBaseTests.cs` 첫 줄의 UTF-8 BOM 을 걷어 diff 잡음을 없앴고, `Incoming_SlotIsHeldAcrossTheHandlerAwait` 가 `release.TrySetResult()` 뒤 응답 전송이 끝나기를 `WaitUntilAsync` 로 기다린다(종전엔 `using` 이 허브를 먼저 Dispose 하는 경합으로 끝났다 — 오늘은 무해, Dispose 가 엄격해지면 간헐 실패). 이 변경은 동작이 아니라 경합 방지라 되돌려도 즉시 실패하지 않는다.
- **지적 9 (역방향 실패 품질)** — PERF-001 회귀 테스트를 되돌리면 10^8 행을 만들다 OOM 이 나 CI 신호가 지저분했다. 8 슬롯 × 10⁴ 타입 = 10^32 계약을 추가했는데, 순진한 곱셈은 `long` 을 넘겨 **음수로 감싸이고** 상한 비교를 통과한 뒤 `Cartesian` 경계도 음수라 0행으로 끝나 `DRPCGEN009` 없이 통과했다. `InstantiationCount` 가 이제 `long.MaxValue` 로 포화한다(포와값은 `Cartesian` 에 도달하지 않으므로 루프 경계는 그대로 정확). 새 테스트 `Overflowing_cartesian_product_is_rejected_without_building_any_rows` 는 상한 계산을 되돌리면 OOM 대신 "진단 없음" 단언 실패로 5초 안에 끝난다.
- **게이트(이 절 전체)** — `dotnet build DRPC.slnx -c Release --no-incremental` **경고 0 / 오류 0**, `dotnet test DRPC.slnx -c Release --no-build` **244 통과 / 0 실패**(생성기 102·Shared 84·E2E 58). 지적별 신규·변경 테스트는 수정을 되돌려 실패를 실측했다(지적 8 은 경합 방지라 예외 — 위 참조).

## 2026-11-28 — Round 1 보완: ARCH-001 핀 상향·평문 기본 경로 옵션 + Release 경고 6→0

라운드 1에서 선행 게시 미충족으로 블록됐던 **RPC-ARCH-001** 을 닫고, Release 빌드에 남아 있던 경고 6건을 0으로 만들었다. 브랜치 `audit/round1`, 핀 상향/옵션과 xUnit2017 은 `7964979`(같은 E2E 테스트 파일), 나머지 경고 수정은 이 커밋.

| 항목 | 등급 | 커밋 | 근거 |
| --- | --- | --- | --- |
| RPC-ARCH-001 | S2 | `7964979` | E2E `RudpLoopbackTests.Default_plaintext_listener_starts_and_serves_without_a_key_or_tls` + `dotnet list package --include-transitive` |
| Release 경고 6→0 | — | `7964979`·이 커밋 | `dotnet build DRPC.slnx -c Release` 경고 0 / 오류 0 |

- **RPC-ARCH-001 (S2)** — `Directory.Build.props` 핀을 MessageProtocol **3.2.2**·Communication **2.8.0** 으로 올렸다. 핀 상향 직후 키/TLS 없는 `ListenAsync` 가 Communication 2.8.0 의 fail-closed 가드에서 `InvalidOperationException`(`Refusing to start a plaintext RUDP listener with the public default connection key ...`)으로 죽는 것을 E2E 로 먼저 재현했다. 2.8.0 어셈블리(ilspycmd)에서 실제 옵션 `RudpTransportOptions.AllowInsecurePlaintextDefaults`(기본 `false`)를 확인하고, `RpcEndpointOptions.AllowInsecurePlaintextDefaults` 로 동일 이름을 노출하되 **기본 `true`** 로 기존 동작(키 없는 로컬/사설망 연결)을 유지했다. `false` 는 전송의 fail-closed 기본을 따른다([[../03-Reference/Configuration|Configuration]]). 2.8.0 의 `MaxConnections` 기본 1000 변경은 `0 = 무제한` 계약을 지키도록 기존 테스트 2건 회귀를 복구했다 — ** 단 그때 실은 `null` 은 2.8.0 이 `?? DefaultMaxConnections`(1000)로 해석해 무제한 리스너를 1000 으로 캡했다(리뷰 지적 1). 2026-11-29 절에서 `int.MaxValue` 매핑으로 수정했다.
- **Release 경고 6→0** — (1) Benchmarks `CS0067`: `BenchSession.Disconnect()` 가 `Disconnected` 를 실제로 발생시키도록 수정. (2) Sandbox.Server·E2E `SYSLIB0057`: `new X509Certificate2(pfx, ...)` → `X509CertificateLoader.LoadPkcs12(...)`. (3) 생성 허브 `CS8629` ×2: `RpcPayload.EmitWrite` 의 nullable 분기가 `if (x.HasValue) { T v = x.Value; }` 로 리스트 인덱서를 두 번 평가하던 것을 `if (x is { } __value)` 로 바꿔 흐름 분석이 값을 증명하게 했다(생성 결과는 동일 의미, 생성기 테스트 기대 문자열 갱신). (4) `xUnit2017`: `Assert.True(list.Contains(x))` → `Assert.Contains(x, list)`. 전역 `NoWarn`·`#pragma` 억제는 추가하지 않았다.
- **게이트** — `dotnet build DRPC.slnx -c Release` **경고 0 / 오류 0**, `dotnet test DRPC.slnx -c Release --no-build` **238 통과 / 0 실패**(생성기 100·Shared 83·E2E 55). 회귀 테스트는 수정 전 실패를 실측했다.

## 2026-11-28 — Round 1 감사 개선: 수신 준비 창·단조 시계·원자적 Dispose·널 문자열·제네릭 상한 — 6건 종결 / 1건 블록

읽기 전용 감사(`.pi-glla/audit-loop/round-1/findings.md`)가 지목한 활성 코드 항목 중 와이어 포맷·권한 경계를 건드리지 않는 6건을 구현·검증했고, 교차 저장소 1건은 선행 게시가 없어 블록으로 남겼다(이후 `7964979` 로 해소). 공개 API는 항목 전체에 걸쳐 **추가만 있고 제거·의미 변경은 없다** — 선택 인자 추가(`HubSessionFactory.CreateTransportOptions` 의 `allowInsecurePlaintextDefaults`, `GenericProcedure` 관련 오버로드)로 기존 소스는 그대로 컴파일되지만, 재컴파일하지 않은 소비자 바이너리는 `MissingMethodException` 을 본다. 브랜치 `audit/round1`, 항목당 커밋 1개 + 회귀 테스트 1개 이상.

| ID | 등급 | 커밋 | 회귀 테스트 |
| --- | --- | --- | --- |
| RPC-ARCH-002 | S1 | `7a6cda1` | `HubBaseTests.Incoming_BeforeHandlersAreRegistered_AnswersOverloaded` · `Incoming_AfterEmptyTableIsPublished_AnswersUnknownMethod` |
| RPC-ARCH-003 | S2 | `0da925c` | `HubBaseTests.Timeout_Deadline_IsMonotonic_NotWallClock` |
| RPC-ARCH-004 | S2 | `9adb3e8` | `HubBaseTests.Dispose_ConcurrentCalls_DisconnectOnce` |
| RPC-ARCH-007 | S2 | `5bc89be` | `HubBaseTests.Incoming_SlotIsHeldAcrossTheHandlerAwait` (특성화) + 문서 |
| RPC-SEC-001 | Low | `18b2972` | `RpcHubGeneratorTests.String_read_normalizes_peer_null_unless_the_contract_is_nullable` · E2E `Peer_null_string_reaches_the_implementation_as_empty` |
| RPC-PERF-001 | P2 | `ff8f0b8` | `GenericProcedureGeneratorTests.Oversized_cartesian_product_is_rejected_before_the_rows_are_built` |
| RPC-ARCH-001 | S2 | — | **블록**: `Communication.Network.RUDP.Shared`/`.Client`/`.Server`·`Network.TCP.Shared` 가 nuget.org 에 **2.7.1** 까지만 게시(2.8.0 아님). `AllowInsecurePlaintextDefaults` 는 2.8.0 API 라 핀을 올릴 수 없다 — 확인 2026-11-28T13:46Z |

- **RPC-ARCH-002 (S1)** — 생성자 창의 요청이 `UnknownMethod` 로 거절되던 문제. 생성된 허브는 기반 생성자가 세션을 연 **뒤** 본문에서 `RegisterRpcHandlers()` 를 부르므로, 그 사이 도착한 요청은 빈 테이블을 봤다. `SetMethodTable` 이 테이블 다음에 준비 플래그(`_inboundTablePublished`)를 발행하고, `ProcessRequestAsync` 가 스냅샷 **전에** 준비 상태를 읽어 미준비 허브에는 재시도 가능한 `Overloaded`("still registering its RPC handlers — retry the call")를 돌려준다(one-way 는 기존 드레인 규칙대로 폐기). `SetMethodTable` 을 쓰지 않고 보호된 딕셔너리로 직접 등록하는 허브(수제 허브·테스트 더블)는 핸들러가 1개라도 있으면 준비로 간주해 `UnknownMethod` 의 의미를 보존한다. 와이어·공개 시그니처 무변경(오류 코드 선택만 변경). 되돌리면 테스트가 `Expected 5 (Overloaded) / Actual 2 (UnknownMethod)` 로 실패.
- **RPC-ARCH-003 (S2)** — 타임아웃 마감이 벽시계(`DateTime.UtcNow`) 기준이라 시계 보정·VM 재개에 취약했다. `PendingCall.DeadlineTimestamp` 를 `Stopwatch.GetTimestamp() + effective.TotalSeconds * Stopwatch.Frequency` 로 계산하고(`long.MaxValue` 클램프), `ScanTimeouts` 도 같은 클록을 읽는다. 왕복 지연·1 Hz 스캔 주기·타임아웃 예산은 불변.
- **RPC-ARCH-004 (S2)** — `Dispose` 의 check-then-set 을 `Interlocked.Exchange(ref _disposedFlag, 1) != 0` 으로 교체(`RpcListenHandle` 과 같은 패턴, 나머지 판독은 `Volatile.Read`). 동시 종료 경로 2개가 둘 다 통과해 세션을 두 번 끊고 게이트를 두 번 Dispose 하던 문제. 200라운드 × 8스레드 테스트로 고정(되돌리면 `Expected 1 / Actual 3`).
- **RPC-ARCH-007 (S2)** — 수신 슬롯이 핸들러 `await` 너머 유지되어 양방향 중첩 시 `RpcTimeout` 까지 교착하는 경계를 **문서화 + 특성화 테스트**로 고정했다(코드 변경 없음). `await` 이전 반납은 문서화된 상한 의미를 "동시 실행"에서 "동시 진입"으로 바꾸고, 재진입 감지는 새 옵션을 요구하므로 이번 범위 밖. `Known-Issues`·`Production-Hardening §11`·`skills/drpc/SKILL.md` 에 원인·증상·회피(상한 여유, 중첩 경로의 짧은 호출별 `TimeoutMs`)를 적었다.
- **RPC-SEC-001 (Low)** — 생성기가 `ReadString()!` 로 문자열을 읽어, 피어가 보낸 `-1`(null) 길이 접두사가 non-nullable 매개변수에 그대로 들어가 구현이 NRE 하고 호출자는 `Unhandled` 만 봤다. `EmitRead` 에 `peerSupplied` 를 두어 **피어가 쓴 값**(인자·그 원소)은 `?? string.Empty` 로 정규화하고, `string?` 은 null 을 유지하며, **반환값**(`__result`)은 정규화하지 않는다(`default(string)` 은 종전대로 null 왕복 — 기존 라운드트립 테스트 2건이 이를 고정). E2E 계약 methodId 19 `TextLength(string)` 로 실 소켓 검증.
- **RPC-PERF-001 (P2)** — 제네릭 프로시저의 카티션 곱을 **상한 검사 전에** 전부 물질화해, 4슬롯 × 100타입(1억 행) 선언 하나가 생성기에서 **89.85초**를 쓰고 같은 DRPCGEN009 로 끝났다(IDE 정지). `InstantiationCount` 로 `long` 곱을 먼저 계산해 상한(64) 초과를 즉시 진단하고, `Cartesian` 도 같은 헬퍼를 재사용한다. 수용된 계약의 생성 결과·진단 문구·상한은 동일.
- **게이트** — `dotnet build DRPC.slnx -c Release` 오류 0 / 경고 6(기존 목록과 동일, 신규 0), `dotnet test DRPC.slnx -c Release` 100 + 83 + 54 = **237 통과 / 0 실패**.
- **블록 항목** — RPC-ARCH-001(교차 저장소). `Directory.Build.props` 핀을 2.8.0/3.2.2 로 올리면 `NU1102 ... Communication.Network.RUDP.Shared ... 가장 가까운 버전: 2.7.1` 로 restore 가 실패한다. MP 3.2.2·COM 2.8.0(`Communication.Shared`)은 게시됐지만 전송 계층 4개 패키지가 2.7.1 에 멈춰 있으므로, 그 게시 이후에 `AllowInsecurePlaintextDefaults` 노출을 재개한다.

## 2026-11-11 — 수신 방화벽 래퍼의 async(중단) 경로 실측 → 두 메서드 병합 — **−119 B/요청**

같은 날 ③ 항목은 "방화벽 래퍼가 async 구현에서 상태머신을 하나 더 만든다"는 우려를 **기각**했다. 그 측정은 `await Task.CompletedTask` — 즉 **완료된** task 만 await 하는 구현으로 재서, 중단이 한 번도 일어나지 않는 경로만 봤다. 이번 항목은 그 빈 곳을 메운다: `await` 가 **완료되지 않은** task 를 만나면 래퍼의 상태머신이 실제로 박싱되고, 그 값이 요청당 얼마인지 재서 유의미하면 병합하기로 한 목표를 그대로 수행했다.

- **벤치 확장** (`Test/DRPC.Benchmarks/FirewallWrapperBenchmarks.cs`) — `AsyncImplementation` 불리언을 3값 열거형으로 교체: `SyncResult`(`Task.FromResult`) · `AwaitCompleted`(`await Task.CompletedTask`) · `AwaitSuspend`(`await Task.Yield()`). 세 번째만 진짜 중단하며, 응답이 다른 스레드에서 오므로 벤치 본문이 스핀으로 기다린다(스핀은 할당 0, 10초 타임아웃으로 하니스 고장을 즉시 드러낸다).
- **측정**(BenchmarkDotNet 기본 잡, `--iterationCount 5`, 원문 `artifacts/production-audit/firewall-wrapper-{before,after}-5it.log`):

  | 등록 구현 | 병합 전 | 병합 후 |
  | --- | ---: | ---: |
  | `Task.FromResult` | 104 B | **104 B** |
  | `await Task.CompletedTask` | 104 B | **104 B** |
  | `await Task.Yield()` (중단) | 438 B | **319 B** |

  중단 경로만 **−119 B/요청(−27 %)**, 중단 없는 두 경로는 무변화 → 병합이 핫패스에 비용을 추가하지 않는다.
- **정적 검산** — 컴파일러 생성 상태머신 크기를 직접 읽어(`Unsafe.SizeOf` + 박스 정렬) 박스 몫을 분리했다: 수신 경로 박싱은 병합 전 **192 B**(래퍼 48 B 구조체 → 64 B 박스 + 디스패치 112 B → 128 B 박스), 병합 후 **128 B**(디스패치 박스 하나) = **−64 B**. 나머지 ≈55 B 는 별도 `Task` 를 await 할 때 그 task 에 등록되는 continuation 레코드로, 박스 계산에 잡히지 않는 몫이다. 즉 "−119 B" 는 박스 + continuation 등록이 함께 사라진 값이다.
- **병합**(`Source/DRPC.Shared/Network/HubBase.cs`) — `ProcessRequestCoreAsync` 를 `ProcessRequestAsync` 안으로 인라인하고 두 번째 async 메서드를 제거했다. 방화벽은 없어지지 않는다: 인라인된 본문 전체를 감싸는 **바깥 catch**(모든 탈출 예외 → `Trace.TraceError`)로 남고, 게이트 획득·해제는 같은 `finally` 안에 있다. 의미 보존을 위해 catch 중첩 구조를 그대로 유지했다(안쪽 `Unhandled`/`ValidationFailed` 응답, 바깥 추적).
- **회귀 테스트 2건 상주**:
  - `AllocationBudgetTests.IncomingDispatchOfSuspendingImplementation_StaysWithinAllocationBudget` — 중단 경로 요청당 할당 ≤ **780 B**. 계측기를 **one-way 요청**으로 바꿔 응답 생성을 측정 창에서 제거하고 두 트리를 원문 로그로 남겼다(`artifacts/production-audit/suspending-dispatch-{before,after}.log`, 각 6회, 모든 런에서 테스트가 실제 로드한 DLL 심볼 확인): 병합 후 **667–720 B** / 병합 전 **811–829 B** = **≈110 B** 차이로 정적 박스 64 B + continuation 레코드와 일치하며 BDN(438 → 319 B)과도 맞는다. 예산 780 B 는 최악 병합 런 위 60 B / 최저 병합 전 런 아래 31 B 에 있어, 검증 실행에서 **병합 전 832 B → 실패, 병합 후 708 B → 통과**를 확인했다. **측정 함정 기록**: Source 프로젝트만 빌드한 뒤 `--no-build` 로 테스트를 돌리면 테스트 출력 폴더의 이전 트리 DLL 을 재게 되며, 조사 중기 "구간 겹침" 오독이 여기서 나왔다(철회).
  - `HubBaseTests.Incoming_SuspendingImplementationThrows_SendsUnhandledError_AndHubKeepsServing` — 중단 후 예외가 `Unhandled` 오류 응답으로 나가고, 같은 허브가 다음 요청을 정상 처리(=슬롯 반납)하는지.
- **문서**: `03-Reference/Performance.md` 에 3행 비교표·정적 검산·병합 근거·게이트와 한계를 추가하고, 같은 파일의 이전 "둘 다 104 B" 문장에 **중단 없는 구현으로 잰 값**이라는 각주를 달았다. `Production-Readiness-Review.md` 의 방화벽 위치 설명도 병합된 메서드명으로 정정.
- **미검증으로 남긴 것**: 실제 전송 스택(I/O) 위에서의 중단 경로, 다중 동시 요청에서의 boxing·continuation 상호작용.

## 2026-11-11 — `IHubBase` DIM IL2CPP 검증을 레퍼런스 문서로 승격 — **제품 코드 변경 0**

같은 날 ① 항목으로 기록했던 Unity 6 IL2CPP 실측을, 다음 목표("DIM 을 IL2CPP 실기에서 검증하고 미지원이면 major 에서 추상 선언으로 전환")의 종결 기록으로 정리했다. **판정은 그대로 — DIM 은 동작하며 추상 선언 전환은 불필요하다.**

- **새 레퍼런스 문서**: [[../03-Reference/IL2CPP-Verification|IL2CPP-Verification]] — 환경 표, 프로브 3검사(`METADATA`/`BARE`/`HUB`), 빌드·플레이어 로그 발췌와 파일:줄, 판정, **재검증 트리거 3개**(Unity 메이저 업그레이드 · High stripping 릴리스 · 일반 플레이어 IL2CPP 모듈 설치), 미검증 한계.
- **프로브 소스를 저장소에 커밋**: `Test/Manual/Il2CppDimProbe/`(`DimProbe.cs`·`BuildIl2Cpp.cs`·`README.md`). 지금까지 프로브는 `.gitignore` 대상인 `artifacts/` 안에만 있어 재현이 그 환경에 묶여 있었다 — 이제 저장소에서 재실행 절차를 따라갈 수 있다. CI 에는 포함되지 않는다(Unity 에디터 필요).
- **연결**: `Public-API.md` 의 `NotifyDisconnected` 계약 행과 `00-AI/CONTEXT.md` 현 상태에 포인터를 넣고, `00-AI/PENDING.md` 에 "[검증] `IHubBase` DIM" 항목으로 판정·남은 후속(일반 플레이어 IL2CPP 모듈 재실행, 릴리스 체크리스트에 `Managed Stripping Level` 명시)을 남겼다.
- **미검증으로 남긴 것**: 일반 Windows x64 플레이어 IL2CPP(Dedicated Server subtarget 으로 대체 실측), High/Low stripping, 6000.3/6000.5 에디터, ARM64·Android.

## 2026-11-11 — 감사 후속 3건 실측·결정 + 성능 기준선 재측정 — **제품 코드 변경 0**

지난 감사에서 후속 대기열로 넘긴 3건을 "**측정 → 근거 있는 결정 → 기록**" 으로 종결하고, 미뤄 두었던 기준선 재측정까지 마쳤다. 결론적으로 **제품 코드는 바뀌지 않았다** — 세 건 모두 측정 결과가 "현행 유지"를 지지했다. 상세 원문은 `artifacts/production-audit/list-followups/`(저장소 ignore 경로), 벤치 코드는 `394f63c`, 기록 커밋은 `8d05559`·`86c87d2`, 할당 축 보강은 `476e38a`.

- **① `IHubBase` DIM 의 Unity 6 IL2CPP 실기 검증 — 동작 확인, 추상 선언 전환 불필요**
  - Unity `6000.0.83f1` + IL2CPP 로 최소 계약 프로젝트를 빌드(`BUILD_RESULT: Succeeded errors=0`, `GameAssembly.dll` 생성)하고 빌드된 플레이어를 실행 — `DIM_PROBE_RESULT: DIM_IMPLEMENTED=True BARE_DIM_FORWARDED=True HUBBASE_CAUSE_RECORDED=True`, exit 0.
  - 부수 정정: `IHubBase` 의 DIM 은 **2인자 `NotifyDisconnected` 하나뿐**이고 `LastDisconnectReason` 은 `HubBase` 의 public 속성(인터페이스 멤버가 아님). 문서(`Public-API.md`)는 이미 이 형태와 일치해 수정 불필요.
  - **한계(기록)**: 이 머신에 Windows x64 **일반 플레이어** IL2CPP variation 이 없어(6000.0/6000.3/6000.5 공통) 동일 IL2CPP 런타임인 **Dedicated Server subtarget** 으로 우회 실측했다. High stripping·ARM64·6000.3/6000.5 에디터는 미검증.
- **② 타임아웃 스캔 타이머 비용 실측 — 전역 스캐너 전환 보류**
  - 스캔 본문(허브당 1 tick): 대기 1k **3.536 µs**, 5k **17.827 µs**, **할당 0 B** — 비용은 허브 수가 아니라 **허브당 대기표 크기**에 비례.
  - 허브당 1 Hz wakeup: **20.31 µs/허브/초**(1k), 16.88 µs/허브/초(5k) → 전체 20.31 / 84.38 ms/s(코어 2.03 % / 8.44 %).
  - **할당 축 추가 측정** — 계약은 타이머의 CPU·할당 둘 다를 요구하므로, 같은 벤치에 프로세스 전역 관리 할당 계측(`GC.GetTotalAllocatedBytes`)을 넣어 다시 돌렸다: 25,000회 발화를 담은 5초 창의 전체 할당이 **0–624 B**, 발화당 **0.00–0.07 B** → 타이머 발화는 **사실상 할당하지 않는다**. BDN 표의 `1.56 / 1.56 / 1.7 / 1.57 KB`(`timer-alloc-run.log`)는 `InvocationCount=1` 로 인해 "창 전체 할당"을 "오퍼레이션 1회"로 보고한 것이며 발화당 비용이 아니다 — 두 수치의 관계를 `timer-cost.md` 에 명시했다.
  - **결정을 ADR 로 기록**: [[../05-Decisions/0006-timeout-scan-per-hub-timer|ADR-0006]] — 허브별 1 Hz 타이머 유지, 전역 스캐너 보류, 재검토 트리거(상시 5k+ 허브·대기표 지배 워크로드·더 싼 대안 적용 후)와 먼저 검토할 대안(만료 위상 정렬, 지연 분포 검증 필요)을 함께 못박았다.
  - 판정: 전환이 줄이는 것은 허브 수 비례 wakeup 뿐(1k −85 %, 5k −49 %)이고 스캔 비용(5k 89 ms/s)은 남는다. 1k 규모 절감이 코어 2 %라 구조적 비용을 정당화하지 못함 → **보류**, 트리거는 **상시 5k+ 허브**. 측정 근거 있는 대안(위상 정렬: 84.4 → 4.7 ms/s)은 지연 분포 리스크와 함께 문서에 남겼다.
- **③ 수신 방화벽 래퍼 추가 상태머신 실측 — 병합 불필요**
  - 같은 수신 요청을 `Task.FromResult` 구현과 `await` 하는 구현으로 각각 디스패치: **둘 다 104 B/요청**, 시간 87.86 → 94.38 ns.
  - 완료된 task 를 await 하면 async 상태머신이 힙에 남지 않으므로 "래퍼가 async 구현에서 상태머신을 하나 더 만든다"는 우려는 **기각**. 병합은 0 B 를 얻기 위해 방화벽·실행 코어 분리를 깨는 거래라 하지 않는다.
  - **한계**: 진짜 I/O await(스레드풀 hop)는 할당이 측정 구간 밖 continuation 에서 발생해 이 방법으로 잡히지 않는다.
  - **정정(같은 날 후속)**: 위 결론은 **중단이 없는** 구현에만 유효하다. `await Task.CompletedTask` 는 인라인 재개라 박싱이 없었을 뿐이고, `await` 가 **완료되지 않은** task 를 만나면 래퍼의 상태머신도 힙에 남는다 — 아래 항목이 그 경로를 재서 두 메서드를 병합했다.
- **④ 성능 기준선 재측정** — `Performance.md` 의 v2.9.1 역사 표를 `394f63c`·2026-11-11·기본 잡 실측 13 벤치로 교체하고 "재측정 예정" 표기를 제거했다. 대표 변화: 수신 디스패치 할당 **312 B → 104 B**, 현재 왕복 215.74 ns/392 B. `Converter serialize` 는 역사값 58 ns 대비 114 ns 로 느리게 나왔으나 잡·런타임 차이가 섞여 있어 **회귀로 단정하지 않고** 같은 잡 A/B 재측정이 필요하다고 문서에 적었다(숨기지 않음).
- **할당 예산 게이트 대조** — 실측(one-way 32 B·왕복 352 B·취소 토큰 416 B·수신 디스패치 104 B·상한 판정 352 B)이 문서 기재값과 **일치해 재조정 불필요**. 벤치 표와 게이트 수치가 다른 이유(하네스 차이)도 `Performance.md` 에 명시했다.

## 2026-11-11 — 생성기 파이프라인을 속성 단위(선언 단위)로 재설계 + 허브 생성기 클래스 분리 — **동작·진단·생성 결과 무변화**

- **① 파이프라인 재설계(형태만 변경)** — `RpcIncrementalGenerator` 의 세 파이프라인을 "선언 단위 후보 단계 + 컴파일 의존 단계"로 나눴다. 후보 단계는 그 선언이 담긴 파일이 그대로면 캐시되고, 후속 단계는 입력이 실제로 바뀔 때만 재실행된다.
  - `[RemoteProcedure]` 선언 검증(DRPCGEN003): 구문 후보 + 수동 심볼 확인 → `SyntaxProvider.ForAttributeWithMetadataName("DRPC.RemoteProcedure")`(메타데이터 이름은 `Source/DRPC.Attribute/RemoteProcedure.cs` 의 `DRPC.RemoteProcedure`). 메타데이터 이름 매칭이므로 using 별칭(`using Rpc = DRPC.RemoteProcedure;` → `[Rpc]`)은 그대로 잡히고, 이름만 같은 외부 속성(`[Obsolete("RemoteProcedure")]`, `Legacy.RemoteProcedure`)은 후보가 되지 않으며, `DRPC.Attribute` 미참조 프로젝트는 후보 0건이다.
  - 허브 후보: 기존 구문 후보를 유지하고 컴파일 의존 부분(선언 심볼 바인딩 + `TryResolveHub` 확인)을 별도 단계(`drpc-hub-symbols`)로 분리했다. `HubBase<,>` 파생(DRPCGEN002)은 후보 단계에서 버리지 않고 방출 단계까지 전달해 진단 시점·위치를 보존한다.
  - `{Method}Async` 호출부(DRPCGEN008)는 구문 후보 + 계약 메타데이터 캐시 구조를 현행 유지했다(비제네릭이면 `DeclarationsMetadata` 생성 전 조기 반환 포함).
  - 추적 이름: `drpc-hub-candidates`(구문)·`drpc-hub-symbols`(컴파일 의존)·`drpc-declaration-candidates`(속성 매칭)·`drpc-stub-calls`·`drpc-references`·`drpc-contract-metadata`.
- **② 캐시 검증 테스트 추가** — `Test/DRPC.CodeGenerator.Tests/IncrementalPipelineCachingTests.cs` 의 `Candidate_stages_are_reused_after_an_unrelated_edit`: `GeneratorDriver` + `trackIncrementalGeneratorSteps: true` 로 2패스를 돌려 무관한 파일 1줄 변경 후 `drpc-hub-candidates`·`drpc-declaration-candidates`·`drpc-stub-calls` 의 **모든 출력이 `Cached` 또는 `Unchanged`** 임을 단언한다. 컴파일 의존 단계(`drpc-hub-symbols`·방출·payload/호출부 검사)는 컴파일이 바뀌면 재실행되는 것이 정상이므로 단언 대상이 아니며, 테스트 주석에 그 이유를 명시했다. 성능 수치는 측정하지 않았으므로 주장하지 않는다.
- **③ 클래스 책임 분리(기계적 이동, 로직 무변경)** — `RpcHubSourceGenerator`(397줄)에서 계약·페이로드 타입 검증(`Validate`·`CheckPayloadTypes`·`UnsupportedReason`·`IsTask`)을 `ContractValidation.cs` 로, DRPCGEN012 검사(`ReportUnregisteredConstructors`·`ReachesRegistration`)를 `ConstructorRegistrationCheck.cs` 로 옮겼다. 메서드 본문·doc 주석은 그대로 복사했고 가시성만 `internal` 로 맞췄다. `RpcHubSourceGenerator` 에는 후보 판정(`TryResolveHub`)·partial/중첩 검사·오케스트레이션(`Generate`)만 남는다.
- **동작 보존** — 진단 ID·메시지·위치, 생성 소스의 의미, hint name, 스켈레톤 경로, internal 접근성, 상속 계약, payload 헬퍼 이름 모두 불변. 기존 생성기 테스트 97건은 수정·약화 없이 그대로 통과해야 한다(정적 대조로 확인: 이동한 메서드 본문 동일, 호출 순서 동일).
- **공개 API 무변화** — 생성기의 공개 표면은 `RpcIncrementalGenerator` 뿐이고 이동한 타입은 모두 `internal` 이다. `RoslynAnalyzerApiVersion` 4.3.0 핀 유지(`ForAttributeWithMetadataName` 은 4.3.0 에 존재).
- **문서** — `Document/06-Troubleshooting/Known-Issues` 의 "생성기는 컴파일에 결합" 항목을 단계별 캐시/비캐시 사실로 교체, `Document/02-Architecture/Overview` 에 생성기 파이프라인 2단 구조 3줄 추가. `README.md`·`skills/drpc/SKILL.md` 는 소비자 관점 변화(공개 API·진단·생성 결과)가 없어 수정하지 않았다.

## 2026-11-11 — 유한 기본 상한 · 그레이스풀 드레인(`DrainAsync`) · 제네릭 박싱 제거 보류

- **① (동작 변경, 승인) 자원 상한 3종의 기본값을 유한값으로** — `HubBase.MaxConcurrentIncoming` 0 → **32**, `HubBase.MaxPendingCalls` 0 → **256**, `RpcEndpointOptions.MaxConnections` 0 → **1024**(`RpcEndpointOptions.DefaultMaxConnections`). 무제한이 기본이던 시절 고갈 방어가 전적으로 운영자 설정에 달려 있었고, 미설정 서버는 요청 플러드에 스레드풀·메모리가 무한정 늘었다.
- **① 이전 동작 복원** — **0 이 곧 무제한**이다. `hub.MaxConcurrentIncoming = 0`, `hub.MaxPendingCalls = 0`, `RpcEndpointOptions.MaxConnections = 0`(또는 `RpcHost.ListenAsync(port, 0, …)` 오버로드)이면 상한 판정 자체를 건너뛴다. `MaxConcurrentIncoming = 0` 은 세마포어를 만들지 않고, `MaxConnections = 0` 은 전송 옵션에 상한을 싣지 않는다. 상한 "미설정"과 "무제한"이 이제 같은 뜻이 아니므로, 무제한을 원하면 **명시적으로 0** 을 넣어야 한다.
- **① 기본 상한의 의미 유지** — 상한 도달 시 동작은 바뀌지 않았다: 수신은 non-one-way `Overloaded`·one-way 폐기, 송신은 fail-fast `InvalidOperationException`, 수락은 초과 접속 즉시 거절(수락 계속). `ListenAsync` 의 상한 없는 오버로드는 `RpcEndpointOptions` 경로로 라우팅해 기본값의 **표기가 하나**가 되게 했다. `ListenAsync(port, maxConnections, …)` 의 명시값 경로는 그대로다.
- **② (가산 API) 그레이스풀 종료 `DrainAsync`** — `HubBase.DrainAsync(TimeSpan timeout, CancellationToken ct = default)` → `Task<bool>`: 드레인 래치를 세워 새 수신 요청을 거부하고(non-one-way `Overloaded`, one-way 폐기), 진행 중 핸들러가 끝날 때까지 기다린다. true = 전부 완료, false = 타임아웃(핸들러는 **취소하지 않는다** — 응답은 정상 전송). 래치는 단방향(허브 = 연결 1개)이라 이후 호출은 남은 작업만 다시 기다린다. `RpcListenHandle.DrainAsync` 는 **수락 중단 → 보유 허브 드레인** 순서의 편의 오버로드이며 아무것도 Dispose 하지 않는다(기존 `Dispose`/`Stop` 동작 유지 — 드레인은 옵트인).
- **② 구현 비용** — 수신 핫패스는 `Interlocked.Increment`/`Decrement` 2회와 `volatile` 래치 읽기뿐이고 **추가 할당 없음**(drain `TaskCompletionSource` 는 `DrainAsync` 첫 호출에서만 생성, 마지막 요청의 감소만 락을 잡는다). 수락 중단은 전송 계층에 "피어는 유지하고 수락만 중지" 수단이 없어(`RudpListener.Stop()` 이 피어까지 끊는다) DRPC 계층 게이트로 구현했다 — 드레인과 동시에 수락된 접속 1건은 다음 `Dispose` 가 정리한다(최선 노력, 문서화).
- **③ 제네릭 스텁 박싱 제거는 채택하지 않았다** — 조사 결과 `System.Runtime.CompilerServices.Unsafe` 는 netstandard2.1 BCL 에 없고 이 저장소에서는 `MessageProtocol.Core → System.Memory → Unsafe 4.5.3` 의 **전이 의존**으로만 도달한다. 생성 코드에 `Unsafe.As` 를 넣으면 소비 프로젝트(특히 Unity)가 생성기 계약에 없는 컴파일·런타임 의존을 갖게 되고, `ref` 재해석의 IL2CPP AOT 공유 제네릭 동작은 이 저장소에서 **검증할 수 없다**(검증 수단 없음, 실패 시 예외가 아니라 페이로드 손상). 의존성 없는 대안(`where` 제약 기반 캐스팅)은 C# 으로 표현 불가다. 따라서 **억지 최적화를 하지 않고** 기존 `(object)` 캐스팅을 유지했다(와이어·동작·진단 불변). 제네릭 값 형식 왕복 1건의 박싱 비용은 측정 전이며, 채택하려면 런타임 패키지에 Unsafe 의존을 명시하고 IL2CPP 빌드로 검증하는 별도 결정이 필요하다.
- **테스트** — `Resource_caps_default_to_finite_values`(32/256/1024), `MaxConcurrentIncoming_DefaultCapRejectsExcessRequests`(기본 상한 도달 시 `Overloaded`), `MaxConcurrentIncoming_ZeroStillMeansUnlimited`(명시 0 = 무제한 경로 유지), `MaxPendingCalls_ZeroStillMeansUnlimited`(기존 기본값 가정 테스트를 명시값으로 교체 — 약화 없음), `Endpoint_options_default_connection_cap_is_finite`/`Endpoint_options_zero_connection_cap_restores_unlimited_accepts`(옵션 기본·0 복원), `RpcListenHandleTests`(수락 중단 → 허브 드레인 순서·Dispose 미호출·수제 핸들 즉시 완료), `DrainAsync_*` 4건(완주·응답 전송, 타임아웃 false 후 핸들러 계속, 드레인 중 신규 요청 `Overloaded`/one-way 폐기, 음수 타임아웃 거부), E2E `Listener_drain_*` 3건(실제 RUDP: 완주·응답 전달, 타임아웃 false, 신규 요청 `Overloaded`). 기존 "in-flight 중 Dispose" 테스트는 드레인 미사용 경로로 그대로 유지.
- **문서** — `Document/04-Guides/Production-Hardening` §2 표(기본 열)·0 복원 절 + §10 그레이스풀 종료 신설, `Document/03-Reference/Public-API`(노브 기본값·`DrainAsync`·`RpcListenHandle`·`RpcHost`/`RpcEndpointOptions`·`Overloaded` 발생 지점), `README.md`, `skills/drpc/SKILL.md`, `Document/06-Troubleshooting/Known-Issues`(Dispose 는 여전히 대기 없음 — 드레인은 옵트인), `Document/04-Guides/Getting-Started`, `Document/02-Architecture/Overview`, `Document/01-Overview/Feature-Spec`, `Document/03-Reference/Production-Readiness-Review`.
- **공개 API** — 가산만(`HubBase.DrainAsync`, `RpcListenHandle.DrainAsync`/`StopAccepting`/`DrainHubsAsync`, `RpcEndpointOptions.DefaultMaxConnections`, `RpcEndpointOptions.AllowInsecurePlaintextDefaults`). 기존 시그니처 제거·의미 변경 없음(단 `HubSessionFactory.CreateTransportOptions` 처럼 **선택 인자가 늘어난** 메서드는 소스 호환·바이너리 비호환이다 — 소비자는 재컴파일이 필요하다), 와이어 포맷 무변경, 생성기 진단 불변.

## 2026-11-11 — 수신 등록표를 단일 홀더 스냅샷으로 게시

- **왜** — `SetMethodTable` 이 액션 표와 모드 표를 `Volatile.Write` 두 번으로 게시했는데, 주석은 "새 표 참조와 이전 다른 표 값이 섞여 보이지 않는다"고 단정했다. 두 release 쓰기는 그 보장을 주지 않는다 — 수신 경로가 `MethodCallActions` 와 응답 모드를 따로 읽었기 때문이다(재게시가 지원 경로이고 손수 만든 허브·`RegisterRpcHandlers()` 재호출이 그 문서화된 사용법이다).
- **무엇** — 두 표를 하나의 홀더(`MethodTable`)에 담아 **참조 1회 `Volatile.Write`** 로 게시하고, 수신 경로는 요청당 **홀더 스냅샷 1회**를 잡아 핸들러·응답 모드·오류 응답 모드를 모두 그 스냅샷에서 해석한다(용량 거부 포함). `MethodCallActions`/`MethodDeliveryModes` 표면과 `Add`/인덱서 직접 등록은 그대로다. 홀더는 **허브 인스턴스마다** 새로 만든다 — 정적 빈 표를 공유하면 직접 등록 경로가 허브 간에 표를 공유해 A 허브의 핸들러가 B 허브의 요청을 처리하게 된다(회귀 테스트로 고정).
- **부수 정리** — 4인자 `RequestRPC` 의 `async`/`await` 전달 래퍼를 제거해 서스펜션 시 상태머신 박싱을 1회 줄였다(동작·예외·취소 동일). `ResolveMode(int)` 는 삭제하고 스냅샷 오버로드만 남았다.
- **폐기** — 2026-11-10 항목의 "액션 표를 먼저 대입하는 순서는 안전하다"는 근거는 위 이유로 **폐기**되었다(그 두 쓰기 자체가 쌍 일관성을 주지 않는다).
- **문서 정정** — `README.md` 테스트 수치 132 → 211, `Document/00-AI/CONTEXT.md` 144 → 211, 할당 예산 주석·`Performance.md` 의 "잠정/측정 예정" 표기를 실측 근거로 교체.
- **검증** — `dotnet build` 0오류, `dotnet test` 211/211. 테스트 1건 추가(직접 등록 허브 2개가 표를 공유하지 않음).
- **공개 API·와이어·기본값 무변화**.

## 2026-11-10 — 벤치 측정 품질(수신 디스패치 하네스 할당 제거) + 할당 예산 게이트 커버리지 확장 (테스트·문서만 — 제품 코드 무변경)

- **① (MEDIUM) `IncomingDispatch` 벤치가 측정 구간에서 하네스를 할당** — `Test/DRPC.Benchmarks/HubBenchmarks.cs` 의 `IncomingDispatch` 는 `[Benchmark]` 본문에서 `TaskCompletionSource`·라우팅 클로저를 매 op 만들고 `_session.Route` 를 재대입했다. 루프백 디스패치는 동기 완료라 이 벤치가 재는 것은 수신 경로(디스패치+응답 송신)뿐인데, 역사 기준선의 "Incoming dispatch 312 B" 중 상당분이 **하네스 자신의 할당**이어서 수신 경로 할당 회귀를 그 수치로 판정할 수 없었다.
- **① 수정** — 수신 메시지(`_inboundRequest`)·응답 캡처 라우팅 델리게이트(`_captureResponse`)·완료 신호(`_responseArrived`)를 `[GlobalSetup]` 에서 한 번 만들어 필드로 둔다. 수신 벤치는 **전용 세션·허브**(`_dispatchSession`/`_dispatchHub` — 같은 `BenchHub` 로 구성)를 써서 다른 벤치의 루프백 배선을 건드리지 않으므로 측정 구간에 `Route` 재대입이 없다(기존 코드의 "restore" 가 필요 없음). 측정 조건·의미는 그대로다 — 페이로드 3 B·MethodId 1·루프백 메모리 세션(전송 스택 제외), 측정 대상은 "수신 요청→구현→응답 송신". 다른 벤치(`OutgoingRoundtrip`·`OutgoingRoundtripAtPendingCap`·`OneWaySend`·`ConverterSerialize`·`GeneratedStubPayloadBenchmarks`·`CancelTokenRoundtripBenchmarks`)는 무수정.
- **① 신호의 의미** — 루프백 세션이 응답을 디스패치 호출 **안에서** 보내므로 디스패치가 돌아온 시점에 캡처는 이미 실행됐고, 벤치가 BDN 에 넘기는 태스크는 매 op 이미 완료 상태다(추가 대기는 측정에 들어가지 않는다). 즉 이 벤치의 수치는 "수신 디스패치 경로의 할당"이지 "응답 대기"의 할당이 아니다.
- **② (MEDIUM) 할당 예산 게이트 커버리지 확장** — `Test/DRPC.Shared.Tests/AllocationBudgetTests.cs` 는 송신 3경로(one-way·왕복·취소 토큰)만 덮어, 수신 경로(등록표 게시 조회·수신 게이트 읽기·컬렉션 가드가 전부 지나는 곳)와 `MaxPendingCalls` 상한 판정 분기가 게이트 밖이었다. 기존 3개는 그대로 두고 2개를 **추가**했다(삭제·약화 없음).
- **②-a 수신 디스패치** — `IncomingDispatch_StaysWithinAllocationBudget`: fake session + `Task.FromResult` 구현으로 `OnReceiveRPCRequestMessage` → 구현 → 응답 송신이 **호출 스레드에서 동기 완료**되는 경로를 잰다. 동기 완료 근거는 두 가지다: (i) 디스패치의 모든 `await` 가 완료된 태스크(권한 기본 허용·구현·`Task.CompletedTask` 송신)를 만나므로 서스펜션이 없다, (ii) 응답이 `SendAsync` 반환 전에 `session.Sent` 에 기록되므로 테스트는 호출 직후 아무것도 기다리지 않고 `Assert.Single(session.Sent)` 로 "이미 응답이 나갔다"를 단언한다(비동기로 새면 이 단언이 실패 = 측정이 아니라 전제가 깨진 것으로 드러나게 했다). 수신 메시지는 프로덕션에서 전송 계층이 역직렬화해 주는 것이므로 테스트가 한 번만 만들어 재사용한다(매 반복 생성하면 하네스 할당이 경로에 붙는다).
- **②-b `MaxPendingCalls` 상한 판정** — `RoundtripAtPendingCap_StaysWithinAllocationBudget`: `MaxPendingCalls = 256` (프로덕션 권장값) 을 켠 허브의 동기 완료 왕복. 측정 호출들은 상한 **미달** 분기(`pendingCap > 0 && _pendingCount >= pendingCap` 의 거짓 쪽)를 지나므로 이번에 `Interlocked` 카운터 비교로 바뀐 분기가 실행된다. 그 분기가 실제로 살아 있음은 측정 **전에** 따로 고정했다: 캡을 1 로 낮추고 응답을 보류한 호출 1건을 in-flight 로 둔 뒤 다음 호출이 `InvalidOperationException` 으로 즉시 거부되는지(거부된 호출은 송신되지 않는다) 단언하고, in-flight 호출은 응답을 주입해 결정적으로 완료시킨다(대기표·카운터를 측정 시작 시점에 깨끗하게 두고, 타이머·sleep 없음).
- **② 할당 게이트 2경로 추가(실측 기반 상한)** — 수신 디스패치 160 B(실측 104 B)·`MaxPendingCalls = 256` 왕복 640 B(실측 424 B)는 2026-11-10 로컬 실측에 50% 여유를 둔 값이다. 상한 판정은 `Interlocked` 읽기·비교라 왕복 대비 추가 할당이 없다.
- **② 제외한 경로** — `GC.GetAllocatedBytesForCurrentThread` 는 같은 스레드 동기 완료에서만 유효하다. 실제 RUDP 전송 스택을 지나는 E2E 경로·비동기 구현·타임아웃 스캔(1 Hz 타이머)·수신 게이트 대기(`MaxConcurrentIncoming > 0` 에서 슬롯을 기다리는 경우)는 동기 완료가 보장되지 않아 넣지 않았다(게이트 수신 경로는 기본값 0=무제한 구성으로 재므로 게이트 **참조 읽기**만 실행된다).
- **문서** — `Document/03-Reference/Performance.md` "할당 예산 게이트" 표에 2행 추가(실측 기반 상한) + 동기 완료 조건 1단락 + 벤치 항목 설명에 "측정 구간에 하네스 할당 없음" 1줄. **역사 기준선 표는 무수정**(새 수치를 쓰지 않았다 — 재측정은 별도 작업).
- **`skills/drpc/SKILL.md`·`README.md` 무변경** — 소비자 관점 변화가 없다(공개 API·와이어·오류 모델·생성기 진단·기본값 불변, 바뀐 것은 테스트·벤치 하네스와 문서뿐).

## 2026-11-10 — 생성기 파이프라인 낭비 제거 · payload 헬퍼 이름 충돌(CS0111) 해소 + 문서 드리프트 4건

- **① (MEDIUM) `stubCalls` 파이프라인이 호출부마다 계약 메타데이터를 재생성** — `Source/DRPC.CodeGenerator/RpcIncrementalGenerator.cs` 의 stub-call 콜백은 `stubCalls.Combine(compilation)` 이라 편집마다 프로젝트의 모든 `*Async` 호출 노드에 대해 다시 돌고, `GenericCallSiteCheck.Check` 는 그 안에서 서버·클라이언트 두 계약의 `DeclarationsMetadata` 를 **매번** 만들었다(생성자 1회당 계약의 `[RemoteProcedure]` 마다 `MethodMetadata` — `ToDisplayString` 수회·FNV-1a 이름 해시·LINQ 중복 제거). 정작 호출된 이름이 비제네릭 프로시저면 그 결과를 곧바로 버렸다.
- **①-a 비제네릭 조기 반환** — `GenericCallSiteCheck.DeclaresGenericMethod` 를 신설해, 허브로 확인한 계약의 **폐포**(인터페이스 + `AllInterfaces`)에 그 이름의 제네릭 메서드가 없으면 `DeclarationsMetadata` 생성 **전에** `continue` 한다. 슬롯을 바인딩할 수 없는 호출은 DRPCGEN008 대상이 될 수 없으므로 **진단 동작은 그대로**다(비제네릭 호출은 원래부터 진단 대상이 아니었다). 게이트는 진단 가능 집합의 상위집합(제네릭이지만 선언이 잘못된 메서드도 통과) — 과잉 응답은 메타데이터 패스 1회 비용뿐이고, 과소 응답은 오늘 보고되는 DRPCGEN008 을 놓친다.
- **①-b 계약 메타데이터 패스당 1회 캐시** — `GenericCallSiteCheck.ContractMetadataCache`(중첩 타입)를 신설하고, 파이프라인에서 `context.CompilationProvider.Select(static (_, _) => new ...)` 로 **컴파일 값당 1개** 인스턴스를 만들어 stub-call 콜백에 넘긴다. 캐시 키는 문자열 FQN 이 아니라 `SymbolEqualityComparer.Default` 로 비교하는 **심볼**이다(동명·동 FQN 타입이 다른 어셈블리에 있을 수 있고, 심볼 동일성은 한 컴파일 안에서만 의미가 있다). **정적 가변 캐시는 쓰지 않았다** — 정적 필드는 편집 후 이전 컴파일의 심볼을 계속 물고 도메인 리로드·동시 실행(같은 어셈블리를 두 호스트가 로드)에 공유되므로 증분성·동시성 안전이 깨진다. 대신 파이프라인 값(컴파일이 바뀌면 새 인스턴스)으로 두고, 인스턴스 락 하나로 계약당 1회만 물질화한다(컴파일당 서로 다른 계약 수 = 허브 수 × 2 라 선형 탐색으로 충분 — 심볼 키 사전용 컴퍼러 어댑터가 필요 없다). `DeclarationsMetadata`/`MethodMetadata` 자체는 손대지 않았다(지연 생성보다 캐시가 단순하고, 다른 파이프라인의 메타데이터 사용처에 영향이 없다).
- **①-c 시그니처 유지** — 공개 `Check(invocation, semanticModel, references)` 는 그대로 두고 캐시를 받는 오버로드를 추가했다(단일 호출부 진입점은 자기 캐시를 만들어 쓴다). 내부만 정리.
- **② (LOW) payload 헬퍼 이름 충돌 → CS0111** — `Source/DRPC.CodeGenerator/Emitter/RpcHubEmitter.cs` 의 헬퍼 이름은 `__WriteParams_{선언 인터페이스 짧은 이름}_{메서드명}` 이었다. 한 허브의 두 계약 폐포에 **같은 인터페이스**가 들어오면(`ServerHub<T,T>`, 공유 베이스 계약) 같은 이름·같은 시그니처 헬퍼가 두 번 방출되어 CS0111 이었고, 다른 네임스페이스의 동명 계약 + 동명 메서드도 같은 결과였다. 수정: 이름 스코프를 **네임스페이스·포함 타입을 모두 포함한 FQN**(`ToDisplayString(RpcPayload.Qualified)`)을 식별자 문자로 치환한 토큰으로 바꿨다(`HelperScope`/`FlattenIdentifier`) — 선두 `global::` 는 제거하므로 전역 네임스페이스 계약의 기존 이름은 바이트 그대로다. 그리고 `EmitPartialClass` 에서 Concat **전에** (인터페이스 FQN, 메서드명) 기준 `HashSet` 으로 중복을 제거한다(헬퍼 이름이 곧 그 키이므로 첫 선언이 이긴다 — 같은 심볼이라 본문도 동일). **스텁·구현 hook·등록 메서드 등 다른 방출 이름은 무변경** — 충돌하는 것은 payload 헬퍼뿐이었다.
- **③ 문서 드리프트 정정 4건** — (i) `README.md` 계약 문단: "methodId 선언 순서 추론 + DRPCGEN004 경고" → **FNV-1a 이름 해시**(인터페이스 FQN+메서드명+매개변수 타입)로 정정, 재배치에도 id 불변·암시 id 경고 없음(DRPCGEN004 폐기)·해시 충돌은 DRPCGEN005 명시. 진단 표의 DRPCGEN004 행 **삭제**. (ii) `Document/01-Overview/Feature-Spec.md` 수용 기준의 DRPCGEN004 경고 서술 → "이름 해시로 안정 할당(폐기 — 경고 없음), 재배치에도 와이어 id 불변". (iii) `Document/03-Reference/Public-API.md` 진단 표에 **빠져 있던 DRPCGEN007·008·009·010·011 행 추가** + 012→013→014 순 정렬(표에 없던 DRPCGEN010 을 참조하던 013 행의 서술이 이제 실제 행과 맞는다). (iv) 테스트 수치 `189(90/54/45)` → **`227(98/76/53)`** — `Public-API.md`(빌드·테스트 블록) · `Feature-Spec.md`(현행 1줄) · `Production-Readiness-Review.md`(현행 1줄).
- **공개 API·와이어·생성 코드 동작 무변화** — 공개 시그니처 삭제·변경 없음, 와이어 포맷·MethodId·방출 코드 동작 불변(바뀐 것은 생성 내부 이름과 생성기 비용뿐). 성능 수치는 이번 작업에서 **측정하지 않았다**(최적화는 작업량 제거이지 수치 주장이 아니다).
- **테스트(추가만 — 삭제·약화 없음)** — 생성기 `Non_generic_stub_call_reports_nothing_and_leaves_generation_unchanged`(제네릭 절차 없는 계약에 `AddAsync(2, 3)` 호출 → 진단 0건 + 호출부 유무에 따른 생성 소스 완전 일치 — ①-a 의 조기 반환이 진단·생성을 바꾸지 않음을 고정), `Shared_contract_emits_payload_helpers_once`(`ClientHub<ISharedProcedures, ISharedProcedures>` 생성 → 진단 0건·헬퍼 선언 각 1회·`CompileErrors()` 비어 있음 — 수정 전에는 CS0111). 기존 DRPCGEN008/009/007 테스트는 그대로 통과.
- `skills/drpc/SKILL.md` **무변경** — 소비자 관점 변화가 없다(공개 API·와이어·진단 동작 불변, payload 헬퍼는 생성 내부 이름으로 소비자가 쓰지 않는다). 스킬의 진단 표는 이미 007–014 를 모두 담고 있어 Public-API 표 이식의 원본이 됐다.

## 2026-11-10 — HubBase 핫패스 락/경합 3건 (재설정 중 수신 hang · 송신 타이머 락 축소 · 수신 게이트 락 제거)

- **① (MEDIUM) `MaxConcurrentIncoming` 재설정 중 수신 요청이 응답 없이 hang** — setter 가 `_incomingGate?.Dispose()` 후 새 세마포어를 만들었고(`incomingGateLock` 안), 그 순간 수신 경로의 `gate.WaitAsync(0)` 이 `ObjectDisposedException` 을 던졌다. `ProcessRequestAsync` 의 방화벽이 이를 삼켜 **응답이 전송되지 않아** 호출자는 자기 타임아웃까지 매달렸고 one-way 는 조용히 폐기됐다(Release 쪽만 catch 되어 있었다). 수정: `ProcessRequestCoreAsync` 의 슬롯 획득을 try/catch 로 감싸 `ObjectDisposedException` 이면 **게이트 없이 진행**한다(설정 변경은 그 요청 한 건에 한해 무시 — 응답이 나가는 것이 계약). finally 의 Release 는 실제 슬롯을 잡은 경우(`slotHeld`)에만 호출하도록 분리해, Dispose 경합이 헛 Release 로 번지지 않는다.
- **② (MEDIUM) 송신마다 잡히던 `_timeoutTimerGate` + 스캔 중 대기표 열거** — `EnsureTimeoutTimer()` 가 타이머가 이미 있어도 매 송신마다 무조건 락을 잡았고, `ScanTimeouts` 는 **같은 락을 잡은 채** `HasTimedPendingCall()` 로 `_pendingCalls` 전체를 열거해 그 시간 동안 모든 송신 스레드가 직렬화됐다(1초 1회 convoy). 수정: (a) `EnsureTimeoutTimer` 를 **이중 확인**으로 바꿔 살아있는 타이머는 락 없이 반환하고 생성만 락 안에서(재확인 + `_disposed`) 한다 — 타이머 필드는 `Volatile.Read/Write` 로 통일(`_rpcTimeoutTicks` 관용구와 동일). (b) 스캔의 주차 판단은 대기표 열거 대신 `Interlocked` 카운터 `_timedPendingCount`(deadline>0 대기 수)를 읽는다 — 대기표 열거는 락 **밖**(만료 스캔 자체)에서만 수행한다. 락은 `_timeoutTimerGate` 하나뿐이며 주차/재생성 결정에만 쓰인다.
- **② 주차/재생성 경쟁 차단** — 주차(`ParkTimeoutTimerIfIdle`)는 (i) 락 안에서 카운터를 재확인하고, (ii) **필드를 먼저 null 로 게시한 뒤** 이전 타이머를 Dispose 하며, (iii) 주차 직후 카운터를 한 번 더 읽어 0 이 아니면 락 안에서 즉시 재가동(re-arm)한다. 송신 측은 이중 확인으로 락 없이 통과하되, 주차가 진행 중이면 null 게시를 보고 락에서 새 타이머를 만든다 — 두 경로 중 하나는 반드시 타이머를 남기므로 **"타이머 없는 deadline>0 대기" 상태가 생기지 않는다**. `_disposed` 는 `volatile` 로 바꿔 Dispose 이후 타이머 재생성이 없도록 했고, `Dispose` 는 이전과 같이 락 안에서 필드를 null 게시 후 Dispose 한다. `ScanTimeouts` 재진입(콜백 여러 개 동시 실행)은 락 안 필드 null 검사로 무해하다.
- **② 카운터 대칭** — `_timedPendingCount` 는 `RequestRPC` 의 TryAdd 성공 직후(취소 콜백 등록 **전**) 증가하고, 제거 6곳(취소 콜백 · `RequestRPC` finally · 만료 스캔 · 응답 · 오류 · `CancelPendingCalls`)이 공용 헬퍼 `ReleasePendingCounters(PendingCall)` 로 감소한다(성공한 `TryRemove` 뒤에만 호출되어 1회 보장). 기존 `HasTimedPendingCall()` 은 삭제(대체된 열거).
- **③ (MEDIUM) 수신 메시지마다 `lock (_incomingGateLock)` 으로 참조만 복사** — 기본값(`MaxConcurrentIncoming=0`)이면 게이트가 없는데도 매 수신마다 락을 잡았다. 수정: setter 는 **새 게이트를 먼저 게시(`Volatile.Write`)** 하고 그 다음 이전 게이트를 Dispose 하며(둘 다 락 안 — 수신자는 항상 유효 참조를 보거나, 이미 Dispose 된 참조를 만나면 ①의 경로로 처리), 수신부는 `Volatile.Read(ref _incomingGate)` 로 참조를 읽는다. `_maxConcurrentIncoming` 도 getter/setter 모두 Volatile 로 통일. finally 의 Release 동작·`ObjectDisposedException` 흡수는 유지.
- **테스트(추가만 — 삭제·약화 없음)** — `HubBaseTests`: `MaxConcurrentIncoming_GateDisposedAfterCapture_StillAnswersTheRequest`(캡처된 게이트를 Dispose 한 상태 = 재설정 경합의 결정적 재현 — one-way 는 핸들러가 실행되고 reliable 은 응답을 받는다; 수정 전에는 방화벽이 삼켜 실패), `MaxConcurrentIncoming_ResetWhileReceiving_AnswersEveryRequest`(요청 300건을 수신하는 동안 다른 스레드가 `MaxConcurrentIncoming` 을 1↔4 로 반복 재설정 — 전부 "응답 또는 명시적 오류"를 받아야 한다), `TimeoutTimer_IsReusedAcrossSendsAndReArmsAfterIdleParking`(타이머가 살아있는 동안 N회 송신해도 같은 `Timer` 인스턴스 재사용 → 유휴 주차 → 새 timed 호출이 **새** 타이머로 재가동되고 per-call 예산이 실제로 만료). 기존 `TimeoutTimer_ParksWhenPendingTableIsEmpty` · `TimeoutTimer_ParksWhenOnlyInfiniteBudgetCallsRemain` · `MaxConcurrentIncoming_RejectsWhenFull` · `Dispose_WhileRequestInFlight_DoesNotLeakUnobservedException` 은 그대로 통과.
- **공개 API·와이어·기본값 무변화** — 시그니처·메시지 포맷·기본값(타임아웃 30초, 상한 0=무제한) 불변. 바뀐 것은 락 범위와 경합 처리뿐이며 **성능 수치는 이번 작업에서 측정하지 않았다**(벤치 재측정은 별도 — `Document/03-Reference/Performance.md` 무수정). `skills/drpc/SKILL.md` 무변경 — 소비자 API·동작·오류 모델·생성기 진단 변화 없음(허브 속성 XML 주석에 재설정 경합 시 동작 1줄만 보강).
- **문서** — `Document/06-Troubleshooting/Known-Issues.md` 의 "`MaxConcurrentIncoming` 은 처리 중에 바꾸지 않는다" 항목을 "재설정과 겹친 요청은 게이트를 건너뛰고 정상 응답(과거에는 hang)" 으로 정정(제약 자체는 유지).

## 2026-11-10 — 재심사 지적 3건 수정 (널러블 컬렉션 할당 증폭 · 끊김 사유 유실 · 파생 허브 등록 면제)

- **① (MEDIUM) `Nullable<T>` 원소 컬렉션의 할당 증폭** — `Source/DRPC.CodeGenerator/RpcPayload.cs` 의 수신 길이 가드는 개수 상한을 참조 형식 원소에만 걸었는데, `Nullable<T>` 는 값 형식이라 상한이 없었고 `MinimumElementWireSize` 는 1(존재 플래그)을 돌려줬다. 악성 피어가 `List<decimal?>` 파라미터에 4MB 프레임(전부 `0x00` = null 원소)을 보내면 개수 4,194,304 가 음수 검사·바이트 상한(`count × 1 ≤ Remaining`)을 모두 통과해 `new List<decimal?>(4194304)` 가 성공하고 **4M × 20바이트 ≈ 80MB LOH** 를 할당했다. 수정: `EmitCollectionLengthGuard` 의 플래그를 `isReferenceElement` → `needsCountCap` 으로 개명하고, 판정 헬퍼 `NeedsCountCap`(`element.IsReferenceType || element is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T }`)를 신설해 배열/List 두 분기에서 쓴다. 와이어 포맷·공개 API 불변. 실사용 계약 회귀 없음 — 비-null `decimal?` 원소(17바이트)만으로 4MB 프레임은 ~247k개까지만 담긴다.
- **① 진단 문구 일반화** — `"… exceeds the reference-element count limit (1048576)."` → `"… exceeds the element count limit (1048576)."` (널러블 원소에도 맞는 문구). 같은 이유로 **개수 상한이 바이트 상한보다 먼저** 나오는 순서는 그대로 유지했다.
- **② (MEDIUM) `HubBase.NotifyDisconnected` 가 인터페이스를 구현하지 않아 끊김 사유 유실** — `IHubBase` 는 `void NotifyDisconnected(Exception?, DisconnectReason)`(비-널러블, DIM 본문 있음)를 선언하는데 `HubBase` 는 `(Exception?, DisconnectReason?)`(널러블)만 선언해 클래스 멤버가 인터페이스를 **구현하지 못했고**, `DRPCMessageHandler` 는 `IHubBase` 필드로 호출하므로 DIM 으로 흘러 `DisconnectedEventArgs.Reason` 을 버렸다 — 실제 끊김 경로에서 `LastDisconnectReason` 이 항상 null 이었다(백프레셔 지표로 쓰라는 문서와 불일치). 단위 테스트가 구체 타입(`TestHub`)으로 호출해 통과한 탓에 드러나지 않았다. 수정: 공개 시그니처를 삭제·변경하지 않고 인터페이스와 일치하는 비-널러블 오버로드를 **추가**하고, 본문을 `NotifyDisconnectedCore(Exception?, DisconnectReason?)` 한 곳으로 모았다. `null` 리터럴 호출은 비-널러블 enum 으로 변환할 수 없어 널러블 오버로드로만 해석되므로 모호성이 없다.
- **③ (MEDIUM) 파생 허브의 `: base(<DRPC 허브 ctor>)` 면제가 파생 구현을 조용히 죽임** — 생성기는 허브별로 `private {Method}_Requested` 를 방출하고(`RpcHubEmitter`), 등록은 **인스턴스 표를 게시**하는 것이다. 베이스 ctor 가 게시한 표의 delegate 는 베이스의 `{Method}_Requested` 를 가리키므로 파생 허브가 자기 `{Method}_Implementation` 을 재정의해도 베이스 구현이 실행됐고 진단·런타임 경고가 0건이었다. 수정: `Source/DRPC.CodeGenerator/RpcHubSourceGenerator.cs` 에서 `ChainsToHubConstructor` 면제를 **삭제**하고, `ReachesRegistration` 의 "베이스 체인 허용"(`IsDeclaredByHubOrBase`)을 **허브 자신 타입으로 한정**했다(둘 다 삭제). 면제가 남는 곳은 **수신 메서드 0개인 허브**뿐이며 진단 문구(DRPCGEN012)는 원래부터 `: this(...)`/`RegisterRpcHandlers()` 만 제시했으므로 문구 변경은 없다. 최종 판정 규칙: `: this(...)` → 통과 / 허브 **자신**이 선언한 메서드 호출 → 통과 / 심볼 미해결 → 통과(오탐 회피) / 그 외(`: base(허브 ctor)` 포함) → DRPCGEN012.
- **③-문서 4곳 동시 수정** — `README.md`(진단 표 행 + 계약 문단), `skills/drpc/SKILL.md`(진단 표 행 + Manual composition 계약 문단), `Document/03-Reference/Public-API.md`(진단 표 행), 이 파일의 위 DRPCGEN012 판정 규칙 ②·④. 모두 "`: base(<DRPC 허브 ctor>)` 전달은 예외" 서술을 삭제하고, 파생 허브도 `RegisterRpcHandlers()`/`: this(...)` 가 필요하다는 사실과 그 이유(표의 delegate 가 인스턴스 메서드를 가리킨다) 1줄을 남겼다.
- **테스트(추가·뒤집기만, 삭제·약화 없음)** — 생성기: `Nullable_element_collection_caps_the_count_before_the_byte_bound`(`List<decimal?>`·`decimal?[]` 각각 음수 → 개수 상한 → 바이트 상한 순서 + 새 문구), `Collection_read_bounds_each_element_type_by_its_minimum_wire_size` 의 `int?` 케이스를 `countCapped: true` 로 뒤집고 파라미터를 `referenceElement` → `countCapped` 로 개명, `Derived_hub_constructor_forwarding_to_base_hub_has_no_DRPCGEN012` → `..._reports_DRPCGEN012`(Error 1건), `User_constructor_calling_registration_through_base_has_no_DRPCGEN012` → `User_constructor_calling_registration_through_base_hub_reports_DRPCGEN012`(`base.Init()` 도 같은 이유로 위반), 신규 `Derived_hub_calling_its_own_RegisterRpcHandlers_has_no_DRPCGEN012_and_publishes_its_own_table`(진단 0건 + 파생 partial 뒤에 `RegisterRpcHandlers`·`SetMethodTable`·자기 `Add_Requested` 존재). `User_constructor_chaining_to_framework_base_still_reports_DRPCGEN012` 유지. 단위: `HubBaseTests.NotifyDisconnected_through_IHubBase_records_the_reason`(`IHubBase` 변수로 호출 후 `LastDisconnectReason == FlowControl`; 기존 코드에서는 실패). E2E: `RudpLoopbackTests.Collection_of_nullable_elements_caps_the_count_before_the_byte_bound`(계약 `CountPresent(List<decimal?>)` methodId 18 추가 — 개수 2,000,000 프리픽스만 전송 → `RpcFaultException`/`Unhandled` + 메시지에 `element count limit`, 직후 같은 메서드 정상 왕복 + `Add` 성공으로 서버 생존 확인).
- **공개 API 추가만·와이어 불변·버전 범프 없음** — `HubBase` 오버로드 1개 추가뿐이며 기존 시그니처 삭제·변경은 없다.

## 2026-11-10 — 성능 회귀 검출 장치 신설 (할당 예산 CI 게이트 3경로 + 벤치 확장 — 제품 코드 무변경)

- **결함** — 벤치(`Test/DRPC.Benchmarks/HubBenchmarks.cs`)는 3바이트 payload·가짜 세션으로 `HubBase` 만 측정해 **생성 스텁 페이로드 경로(할당·복사)와 취소 토큰 경로가 0건**이었고, CI(`.github/workflows/ci.yml`)는 벤치를 돌리지 않아 기준선이 조용히 퇴화해도 잡히지 않았다. `Document/03-Reference/Performance.md` 기준선도 v2.9.1(2026-09-09) 측정이라 v3.2.0 핫패스 변경(디스패치 방화벽 래퍼·유휴 타이머 주차·`_pendingCount`) 이후 코드를 대표하지 않는다.
- **CI 게이트 신설(시간 아님 — 바이트)** — `Test/DRPC.Shared.Tests/AllocationBudgetTests.cs`: `GC.GetAllocatedBytesForCurrentThread()` 로 워밍업 100회 후 100회 실행 → 호출당 바이트(`(after-before)/N`)를 계산해 상한을 단언한다(러너 속도와 무관 = 결정적). 대상 3경로: (a) one-way `SendRPC`(CallId 0), (b) `RequestRPC` + 응답 주입 왕복, (c) 취소 토큰을 넘기는 왕복. 기존 `HubBaseTests` 의 `FakeSession`/`TestHub`(`TestDoubles.cs`)를 재사용했다.
- **동기 완료 경로로만 측정** — `TaskCreationOptions.RunContinuationsAsynchronously` 때문에 continuation 이 다른 스레드로 가면 스레드 로컬 카운터가 그 할당을 놓친다. 그래서 fake session 이 `Task.CompletedTask` 를 반환하고, 응답은 `OnSend` 훅 안에서(=`SendAsync` 반환 전) 주입해 `RequestRPC` 가 **송신·대기 모두 동기 완료**한다. 테스트는 매 측정 후 `IsCompletedSuccessfully` 로 이 전제를 단언한다(깨지면 측정값이 아니라 전제 실패로 보이게). 수신 디스패치(`ProcessRequestAsync`, fire-and-forget)·타임아웃 스캔 경로는 이 조건을 만족하지 않아 **측정 대상에서 제외**했다. 왕복 측정 허브는 `RpcTimeout = TimeSpan.Zero` 로 1 Hz 스캔 타이머 생성을 측정 구간 밖에 둔다(타이머 생성은 일회성 할당이라 어느 호출에 붙는지가 비결정적).
- **할당 상한(예산)** — one-way 48 B·왕복 640 B·취소 토큰 왕복 736 B — 2026-11-10 로컬 실측(32/424/488 B)에 50% 여유를 둔 값이며, 실측값은 각 테스트가 출력해 상한을 다시 유도할 수 있다. 근거는 `Document/03-Reference/Performance.md` 의 유일한 실측값이며, v3.2.0 이 발신 경로에 할당을 추가하지 않았다(`Interlocked` 카운터·게이트 검사 — 둘 다 무할당)는 전제 위에 있다. **상한은 측정값이 아니라 천장**이고, 실측값은 각 테스트가 `ITestOutputHelper` 로 출력한다(첫 실행 실측 후 조일 수 있다).
- **벤치 확장(추가만 — 기존 벤치 무수정)** — `GeneratedStubPayloadBenchmarks`: 실제 생성 스텁처럼 매 호출 `MessageBufferWriter.Create(64)`→쓰기→`ToArray` 1회 복사로 payload 를 만들어 `RequestRPC`/`SendRPC` 하는 벤치, payload 크기는 `[Params(3, 1024, 102400)]`(작음/1KB/LOH 경계 85KB 초과). `CancelTokenRoundtripBenchmarks`: `CancellationToken.None` vs 실제 토큰(재사용 `CancellationTokenSource`, 취소 안 함) `[Params(false, true)]`. 두 클래스는 기존 `BenchSession`/`BenchHub` 를 재사용하고 루프백 배선만 `BenchLoopback.RouteRequestsBack` 으로 공유한다. 기존 `HubBenchmarks` 5개 항목은 그대로.
- **CI 워크플로 무변경** — 할당 예산 테스트는 기존 `dotnet test` 에 자동 포함되므로 별도 잡이 필요 없다. 벤치 프로젝트는 게이트에서 제외되지만 **빌드에는 포함**된다(부패 방지). `Document/03-Reference/Performance.md` 에 "CI 는 벤치를 돌리지 않는다(시간·러너 노이즈)" 1줄을 남겼다.
- **기준선 재측정은 별도 작업** — 이번 작업에서 성능 수치를 **측정하지 않았다**. `Performance.md` 의 v2.9.1 표는 "역사 기록"으로 격리하고 "현재 코드를 대표하지 않는다 — 재측정 예정" 을 명시했다. 새 수치를 쓰지 않았다.
- **`skills/drpc/SKILL.md` 무변경** — 소비자 API·동작·오류 모델·생성기 진단이 바뀌지 않는 테스트/벤치/문서 작업이라 반영할 소비자 관점 변화가 없다.

## 2026-11-10 — 생성기 중복 의미분석 제거 (비용만 개선 — 동작·진단·생성 결과 무변화)

- **결함** — `Source/DRPC.CodeGenerator/RpcIncrementalGenerator.cs` 의 세 파이프라인(허브 후보·`{Method}Async` 호출부·선언 검증)이 모두 `Combine(context.CompilationProvider)` 로 컴파일과 결합되어, 후보마다 `new AttributeReferences(compilation)`(내부 `GetTypeByMetadataName` 3회)를 새로 만들었다. `stubCalls` 파이프라인은 `GetSemanticModel` 을 DRPC 참조 유무 확인보다 **먼저** 호출해 DRPC 미참조 프로젝트에서도 후보마다 semantic model 을 만들었고(가장 큰 낭비), 선언 후보 필터는 "속성이 하나라도 붙은 모든 메서드"라 `[MenuItem]`·`[Test]` 등 수백 개가 매 컴파일마다 의미 분석된다(아래 "검토 후 채택하지 않은 것" 참조 — 구문 선필터는 진단 소실 위험 때문에 제외).
- **수정 ① 컴파일당 `AttributeReferences` 1회** — `context.CompilationProvider.Select(static (c, _) => new AttributeReferences(c))` 로 provider 승격(`drpc-references`). 세 `RegisterSourceOutput` 은 `...Combine(attributeReferences).Combine(context.CompilationProvider)` 로 바꿨다. `AttributeReferences` 는 적용 컴파일을 보관하지 않으므로 **컴파일도 함께 결합**했다(속성 추가 없음) — 의미 모델이 필요한 단계는 같은 컴파일에서 얻어, 해석된 심볼과 semantic model 이 항상 동일 컴파일 출처다.
- **수정 ② 조기 반환 순서** — 참조 확인(`RemoteProcedureAttributeType == null`)을 `GetSemanticModel` **앞**으로 옮겼다. 지시된 `stubCalls` 외에 허브 후보·선언 검증도 같은 순서로 통일했다(셋 다 결과 동일 — 참조가 없으면 원래도 진단·생성이 없었다). DRPC 미참조 프로젝트에서 semantic model 을 만들지 않는다.
- **수정 ③ 증분 단계 추적 이름** — `drpc-references`·`drpc-hub-candidates`·`drpc-stub-calls`·`drpc-declaration-candidates` (`WithTrackingName`, 4.3.0 참조 API 의 공개 확장).
- **검토 후 채택하지 않은 것: 선언 후보 구문 선필터** — 속성 이름 기반 선필터는 드문 형태에서 의미 단계에 도달하지 못해 진단이 조용히 사라질 수 있고(이 리포는 진단 소실을 결함으로 다룬다 — `DRPCGEN012`/`013`), 그 이득이 그 트레이드오프를 정당화하지 못해 제외했다. 따라서 선언 파이프라인은 **속성이 붙은 모든 메서드를 후보로 방문한다**(비용이며 정확성 문제는 아니다).
- **동작·진단·생성 결과 무변화** — 진단 ID/메시지/위치, 생성 소스 형태, hint name, 공개 API 전부 그대로다. 줄어든 것은 의미 분석 횟수뿐이며 **성능 수치는 이번 작업에서 측정하지 않았다**(측정은 별도 작업).
- **전체 증분 재설계는 범위 밖** — 속성 단위 파이프라인(`ForAttributeWithMetadataName`) 전환은 **API 부재 때문이 아니라**(Roslyn 4.3.0 에 존재한다) 파이프라인 형태·동작 검증 비용 때문에 이번 범위 밖이며 별도 결정 사항이다. `RoslynAnalyzerApiVersion` 4.3.0 핀은 유지했다(Unity 6 번들 호환).
- **테스트 추가** — `Test/DRPC.CodeGenerator.Tests/RpcHubGeneratorTests.cs`: `Compilation_without_drpc_reference_reports_nothing_and_generates_nothing`(DRPC 참조가 없는 컴파일에서 허브 후보·`[RemoteProcedure]` 선언·`{Method}Async` 호출부가 모두 들어와도 진단·생성 소스 0건, 생성기 예외 없음 = CS8785 부재), `Unrelated_attributes_named_remote_procedure_are_not_validated`(`[Obsolete("RemoteProcedure")]`·무관한 `Legacy.RemoteProcedure` 가 붙은 미지원 페이로드 메서드가 DRPCGEN003 오탐을 만들지 않음 — 진단은 실제 `[RemoteProcedure]` 1건뿐). 하네스 `GeneratorHarness` 에 `ReferencesWithoutDrpc` 참조 집합과 `Run(source, references)` 오버로드를 추가했다(테스트 인프라).
- **문서** — `Document/06-Troubleshooting/Known-Issues.md` "동작상 알려진 한계" 절에 같은 한계 1항목 추가. `Document/03-Reference/Performance.md` 는 측정 작업이 아니므로 손대지 않았다.

## 2026-11-10 — E2E 실사용 시나리오 공백 4건 보강 (테스트만 추가 — 제품 코드 무변경)

- **결함** — `Test/DRPC.E2E.Tests/RudpLoopbackTests.cs` 의 E2E 테스트가 전부 **단일 peer·순차** 실행이라, 상용 서버에서 흔한 (a) 다중 peer 동시 호출, (b) 접속/해제 churn, (c) 수신 in-flight 중 `RpcListenHandle.Dispose()`, (d) 같은 포트 재접속 시나리오가 검증되지 않았다. 기존 테스트는 삭제·약화하지 않고 4건을 **추가**했다.
- **① 다중 peer 동시 호출** — `Concurrent_peers_on_one_listener_each_get_only_their_own_results`: 리스너 1개에 클라이언트 3개를 동시에 접속시켜 각 10회 `AddAsync` 를 동시 실행. peer 인덱스를 피연산자에 접어 넣어(`peerIndex * 1000 + i`, `i`) **응답 교차 시 반드시 실패**하게 했고, `ActiveConnectionCount` 가 3에 도달하는지와 해제 후 0 복귀까지 단언. 3-peer 전용 로컬 헬퍼 `PeerGroupAsync`(연결 실패 시 부분 성공분·리스너를 정리) 추가.
- **② connect/disconnect churn** — `Repeated_connect_disconnect_churn_reclaims_every_session`: 같은 서버에 순차 접속·해제 **100회**(반복마다 `AddAsync` 1회로 실왕복 확인 → "연결됐지만 죽은 세션" 미검출), 종료 후 `WaitUntilAsync` 폴링으로 `ActiveConnectionCount == 0` 복귀 단언. 고정 sleep 없음.
- **③ 수신 in-flight 중 Dispose** — `Disposing_listener_during_inflight_call_leaks_no_unobserved_exception_and_port_is_reusable`: `Slow` (methodId 6, 이미 존재) 호출이 서버에서 **실행 중**임을 확인한 뒤 `RpcListenHandle.Dispose()` → `ListenTask` 완료, 대기 호출이 hang 하지 않고 종료되며, 같은 포트에 새 리스너·클라이언트를 띄워 정상 RPC 확인. `TaskScheduler.UnobservedTaskException` 핸들러로 누출 예외를 세고 `GC.Collect`×2 + `WaitForPendingFinalizers` 후 0건 단언(`try/finally` 로 핸들러 해제).
- **flaky 완화(사후 수정)** — 솔루션 전체 실행에서 100회 churn 테스트가 1회 실패(동시 실행되는 다른 어셈블리와의 CPU 경합으로 핸드셰이크 1회 누락)하고 단독·재실행에서는 통과했다. 회귀 대상(세션 회수)이 아니라 전송 계층의 일시적 핸드셰이크 실패이므로 **연결 시도 3회·재시도 누적 ≤10** 이라는 상한을 두어 흡수하되, 초과 시 테스트가 실패해 체계적 연결 회귀는 그대로 잡는다.
- **④ 재접속** — `Reconnecting_with_a_fresh_client_and_hub_on_the_same_port_serves_rpc`: 클라 Dispose 후 같은 포트에 새 커넥터·새 허브로 재접속해 RPC 정상 + `ActiveConnectionCount` 가 (이전 세션 회수 후) 정확히 1.
- **계약 확장 없음** — 지연 메서드는 이미 계약에 있었다(`IServerProcedures.Slow(int)`, methodId 6). 따라서 methodId 18 추가는 하지 않았고 공개 API·와이어는 불변. 테스트 픽스처 `E2EServerHub` 에 관측용 `SlowStarted`/`SlowFinished` 큐(정적)만 추가해 "실행 시작/응답 직전"을 고정 sleep 없이 결정적으로 기다린다.
- **제품 코드 무변경** — `Source/` 수정 없음(테스트 파일 2개만 변경). `Document/01-Overview/Feature-Spec.md` 는 테스트 수치를 쓰지 않기 위해 손대지 않았다.
- **flaky 방지** — E2E 어셈블리에 `xunit.runner.json`(`parallelizeTestCollections: false`)을 추가해 컬렉션을 직렬화했다(프로세스 전역 unobserved-exception 카운터·실제 UDP 포트를 쓰므로 병렬 실행이 다른 테스트의 실패를 이 테스트에 전가할 수 있었다). 예외 카운터 테스트는 등록 전에 `GC.Collect`+`WaitForPendingFinalizers`로 이전 테스트의 잔여 미관측 예외를 드레인하고, `SlowFinished`(구현 반환 시점 = 응답 전송 이전) 이후 짧은 재확인 폴링을 한 번 더 둔다.
- **문서** — `Document/06-Troubleshooting/Known-Issues.md` 의 '회귀 방지를 위해 남아 있는 테스트' 표에 다중 peer·churn 감지 매핑 2행을 추가했다.

## 2026-11-10 — 문서 드리프트 정정 (코드 동작 변경 없음 — 문서·주석만)

- **공개 API 레퍼런스 보강(`Document/03-Reference/Public-API.md`)** — `RpcEndpointOptions.DisconnectTimeoutMs`(양수 적용·0 = 전송 기본 5000 ms·음수 거부, 전송 `RudpTransportOptions.DisconnectTimeout` 로 전달)와 `HubSessionFactory.CreateTransportOptions(..., int disconnectTimeoutMs = 0)`(마지막 선택 인자 — 기존 호출처 호환)를 표에 추가.
- **형제 스택 버전 표기 정정(`Document/02-Architecture/Overview.md`)** — Communication 2.7.0 · MessageProtocol 3.1.0 → **2.7.1 · 3.2.1**(`Directory.Build.props` 의 `CommunicationPackageVersion`/`MessageProtocolPackageVersion` 과 일치, 버전 권위는 CONTEXT 라는 기존 문장 구조 유지).
- **제네릭 서술 모순 정정(`Document/06-Troubleshooting/Known-Issues.md`)** — "미지원: 제네릭 메서드"는 F12 와 모순이었다. **선언 없는 일반 제네릭 RPC 는 불가**이지만 `[GenericProcedure]`/`[GenericMessage]` 로 타입 슬롯을 사전 선언한 제네릭 프로시저는 지원된다는 사실을 명확히 하고(미선언 타입 인자는 DRPCGEN008/런타임 throw, `where` 미지원은 DRPCGEN009), `ref/out`·`List<T>` 이외 컬렉션·`Span` 등 나머지 제약은 그대로 유지.
- **잔여 리스크 2건 해소 표시(`Document/03-Reference/Production-Readiness-Review.md`)** — "타임아웃 메시지 오표기"(v3.2.0 상용 하드닝(유효 예산 보고)에서 `PendingCall.EffectiveTimeout` 이 그 호출의 실제 예산을 보고 — `HubBase.ScanTimeouts`)와 "`MaxConcurrentIncoming` 실행 중 변경 시 unobserved 예외"(`finally` 의 `catch (ObjectDisposedException)` + `ProcessRequestAsync` 방화벽)를 **해소(v3.x)** 로 표시하고 근거 코드 위치를 적었다. CallId 2^32 순환·one-way 무음 실패는 여전히 사실이라 유지. 문서 머리말에 "현행(2026-11-10): 테스트 189건(생성기 90 · Shared 54 · E2E 45)" 1줄만 추가 — 본문의 v2.10.0 시점 수치(119)는 역사 기록으로 보존.
- **수신 실행 순서·종료 대기 미문서화 보강(`Document/06-Troubleshooting/Known-Issues.md`·`Document/01-Overview/Feature-Spec.md`)** — 수신 디스패치가 fire-and-forget(`HubBase.OnReceiveRPCRequestMessage` → `_ = ProcessRequestAsync(...)`, 처리 큐 없음)이라 (a) ReliableOrdered 배달에도 두 요청이 핸들러 `await` 지점에서 인터리브 실행되어 완료 순서가 뒤집힐 수 있고(`MaxConcurrentIncoming = 1` 은 순서를 복구하지만 초과분을 큐잉하지 않고 `Overloaded`/drop 으로 거부), (b) in-flight 목록이 없어 `RpcListenHandle.Dispose()`/`ListenTask` 완료가 진행 중 `_Implementation` 의 종료를 기다리지 않는다는 사실을 "동작상 알려진 한계"와 F2 Incoming 절에 명시(스펙 수용 기준은 불변).
- **코드 주석 1곳 정정** — `HubBase.OnReceiveRPCRequestMessage` 의 XML 요약이 "processing queue 로 넘긴다"는 오해를 주던 것을 사실(fire-and-forget·순서/종료 보장 없음)에 맞게 2줄로 교정. **로직·시그니처 무변경**.
- **동작 변경 없음** — 코드 로직·공개 API·와이어 포맷·버전 전부 그대로(문서와 주석만 수정). 빌드·테스트 재실행 없음.

## 2026-11-10 — 발신 상한 판정 O(n) 제거(`ConcurrentDictionary.Count` → `Interlocked` 근사 카운터)

- **결함** — `HubBase.RequestRPC` 의 상한 판정이 `_pendingCalls.Count >= pendingCap` 이었다. `ConcurrentDictionary.Count` 는 O(1) 이 아니라 **전체 버킷 순회 + 내부 락**이라, `MaxPendingCalls` 를 켜면(`Document/04-Guides/Production-Hardening.md` 권장 256 — 상용 필수 설정) **모든 발신 RPC 마다** 그 비용을 지불했고 동시에 응답 완료 경로(`TryRemove`)도 같은 버킷 락 대기로 지연될 수 있었다. 기본값 0 에서는 조건 단락으로 회피되어 기존 벤치에 잡히지 않았다.
- **수정** — `HubBase` 에 `int _pendingCount` 필드를 추가하고 상한 판정은 `Volatile.Read(ref _pendingCount)` 로 읽는다(O(1), 락 없음). 증가는 `_pendingCalls.TryAdd` 가 **성공한 경우에만** `Interlocked.Increment`, 감소는 `TryRemove` 가 **성공한 모든 지점에서만** `Interlocked.Decrement` — 취소 등록 내부·완료/타임아웃 `finally`·`ScanTimeouts`·`OnReceiveRPCResponseMessage`·`OnReceiveRPCErrorMessage`·`CancelPendingCalls` 6곳이며, 이미 완료·경합 패배로 `TryRemove` 가 false 인 경우에는 절대 감소시키지 않는다(이중 감소는 상한을 무력화하고, 누수는 상한을 조기 발동시킨다). `ScanTimeouts`/`HasTimedPendingCall` 의 읽기 전용 `foreach` 는 그대로다.
- **의미 유지** — 카운터는 **근사치**다. 검사·등록 경쟁으로 상한을 소폭 넘을 수 있다는 기존 근사 강제 의미는 변하지 않으며, `MaxPendingCalls` XML doc 에 "카운터는 근사치(대기 테이블 실제 크기 아님)" 1줄을 명시했다.
- **공개 API·와이어·기본값 무변화** — 시그니처·와이어 포맷·기본값 0(무제한)·예외 형식(`InvalidOperationException`) 전부 그대로다(내부 계수 방식만 변경).
- **벤치 변형 추가** — `HubBenchmarks.OutgoingRoundtripAtPendingCap`(`"Outgoing roundtrip (pending cap 256)"`) — `MaxPendingCalls = 256` 을 설정한 두 번째 루프백 허브에서 같은 왕복을 측정해 상한이 켜진 경로를 기존 무제한 기준선과 같은 조건에서 비교한다. 기존 벤치는 그대로 두었다(측정은 다음 작업).
- **테스트 추가** — `HubBaseTests.MaxPendingCalls_CounterRewindsWhenSlotIsReleased`(상한 4: 4건 대기 → 5번째 거부 → 1건 완료 후 1건 성공 → 다시 상한 도달(이중 감소 검출) → 전건 완료 후 4건 재수용·5번째 거부(누수 검출) → 전건 완료), `MaxPendingCalls_CounterRewindsOnTimeout`(상한 1 + 50ms 예산: 타임아웃 스캔 경로의 `TryRemove` 가 카운터를 되돌려 다음 호출이 수용되는지). 기존 `MaxPendingCalls_FailsFastWhenWaitTableIsFull` 유지.

## 2026-11-10 — 생성기 정확성 6건 수정 (비-DRPC `*Hub` 오탐·hint name 충돌·계약 상속·internal 허브·`DRPCGEN013`·중첩 허브 `DRPCGEN014`)

- **① 비-DRPC `*Hub` 오탐 제거(DRPCGEN001)** — 후보 필터는 구문 기준("베이스 목록 문자열에 `Hub` 포함")이라 DRPC.Attribute 를 전이 참조하는 프로젝트의 `class ChatHub : Hub`(자체 베이스)·`class LobbyClient : IHubEvents` 까지 들어오는데, `RpcHubSourceGenerator.Generate` 가 DRPC 베이스 확인(`TryResolveHub`)보다 **먼저** MustBePartial(Error)을 보고해 무관한 빌드가 깨졌다. 이제 `TryResolveHub` 로 DRPC 허브임이 확인된 뒤에만 `DRPCGEN001` 을 보고하고, DRPC 허브가 아니면 진단 없이 `null` 을 반환한다(비-partial DRPC 허브의 `DRPCGEN001` 은 그대로 — 진단 순서만 바뀌었다).
- **② 생성 소스 hint name 충돌(CS8785)** — hint name 이 단순명(`$"{hubSymbol.Name}.g.cs"`)이라 같은 어셈블리에 `Client.GameHub`·`Server.GameHub` 처럼 단순명이 같은 허브가 둘 있으면 `AddSource` 중복 예외가 나고 사용자는 `CS8785` 만 봤다. 이제 `{네임스페이스}.{단순명}.g.cs`(전역 네임스페이스는 `global.` 접두), 제네릭 허브는 arity 접미(`.arity{n}`)를 붙여 결정적·유일하게 만든다.
- **③ 계약 상속 멤버 수용** — `DeclarationsMetadata` 가 `GetMembers()` 만 순회해, 계약이 다른 계약을 상속하면 상속된 `[RemoteProcedure]` 멤버를 **진단 없이 버리고 빈 허브를 생성**했다(사용자 구현은 CS0759 로 막힘). 허브측 베이스 확인(`Implements`)이 `AllInterfaces` 를 쓰는 비대칭이 원인이었다. 이제 자기 자신 + `AllInterfaces` 를 순회하고 **시그니처(이름·arity·매개변수 타입) + 해석된 MethodId 기준으로 중복 제거**한다 — 같은 메서드가 두 경로(기저 인터페이스 상속 + 형제 인터페이스의 동일 시그니처 재선언)로 보여도 등록은 1회다. 중복 제거 키가 MethodId 가 아니므로 서로 다른 인터페이스가 같은 MethodId 를 선언하는 경우는 그대로 `DRPCGEN005` 로 잡힌다.
MethodId 를 키에 포함하는 이유: 파생 계약이 같은 시그니처를 **다른 명시 ID** 로 재선언하면 키에서 빠질 경우 어느 선언이 살아남을지가 `AllInterfaces` 열거 순서에 달려 와이어 ID 가 비결정적이 된다. 그런 재선언은 두 항목으로 남아 기존 정체성 검사(`DRPCGEN003`/`005`)가 에러로 잡는다.
- **④ internal 허브 지원** — 생성 선언이 `public partial class` 고정이라 `internal partial class` 허브가 CS0262 로 실패했다. 이제 `DeclaredAccessibility` 가 `internal` 이면 `internal partial class` 로 방출하고(정상·스켈레톤 두 경로 모두), 그 외 접근성은 `public` 폴백이다.
- **⑤ `DRPCGEN013`(Error) 신설 — 명시 `methodId` 오타의 조용한 해시 폴백 제거** — `MethodMetadata.ResolveMethodId` 가 `>= 0` 만 명시 ID 로 인정해 `methodId: -2` 같은 값이 조용히 이름 해시로 폴백됐다(사용자가 쓴 와이어 ID 가 실제 ID 가 아님). 이제 `methodId` 가 `-1`(자동)도 아니고 0 미만이면 `methodId must be -1 (auto) or a non-negative id; got {0}.` 로 빌드 오류를 낸다. **명시 인자 판별**: `[RemoteProcedure]` 생성자의 `int methodId = -1` 기본값은 Roslyn 이 인자 생략 여부와 무관하게 `ConstructorArguments` 에 채워 주므로 "생략"과 "명시 -1" 은 구분할 수 없고 의미도 같다(둘 다 자동) — 따라서 **-1 미만 값은 명시 인자에서만 나올 수 있다**는 사실로 판별한다(`MethodId` 속성은 get-only 라 명명 인자로는 설정 자체가 불가). 검증 실패이므로 DRPCGEN010 과 같이 기존 실패 경로대로 스켈레톤을 배출한다.
- **⑥ `DRPCGEN014`(Error) 신설 — 중첩 허브 차단** — 생성 소스는 네임스페이스 범위 partial 이라 다른 타입 안에 중첩된 허브는 자기 자신을 확장하지 못하고 동명 톱레벨 클래스가 되어 사용자 구현이 `CS0534`/`CS0759` 로 막혔다. 이제 중첩 허브는 `DRPCGEN014`(Error)로 원인을 이름 붙여 알리고 소스를 방출하지 않는다(톱레벨로 선언하면 해결). hint name 의 '유일' 보장은 톱레벨 허브 범위로 명시했다. `[RemoteProcedure].MethodId` XML doc 과 `Public-API` 의 methodId 절에도 `-1` 미만이 `DRPCGEN013` 으로 거부된다는 사실을 추가했다.
- **공개 API·와이어 무변화** — Attribute·Shared·Client·Server 시그니처와 와이어 포맷·버전은 그대로다(생성기 내부 동작·진단만 변경). `Document/06-Troubleshooting/Known-Issues.md` 는 해당 없음.
- **테스트 추가** — `RpcHubGeneratorTests.Non_drpc_class_with_hub_like_base_reports_no_diagnostic`(자체 `Hub` 베이스·`IHubEvents` 구현 non-partial → DRPC 진단 0건·소스 미방출, 기존 `DRPCGEN001_when_hub_is_not_partial` 이 실제 DRPC 허브의 진단을 계속 고정), `Same_hub_name_in_two_namespaces_yields_two_sources_with_distinct_hint_names`(동명 허브 2개 → 소스 2개·hint name `Client.GameHub.g.cs`/`Server.GameHub.g.cs`), `Inherited_contract_methods_are_generated_once`(기저 인터페이스 멤버 스텁·등록 생성, 두 경로로 보이는 동일 시그니처 등록 1회, 생성 소스 컴파일 무오류), `Duplicate_method_id_across_inherited_contracts_still_reports_DRPCGEN005`(중복 제거가 ID 검사를 가리지 않음), `Internal_hub_is_generated_as_internal`(`internal partial class` + 컴파일 무오류로 CS0262 회귀 방지), `DRPCGEN013_when_explicit_method_id_is_negative`(`-2` → Error 1건·문구·스켈레톤), `Valid_method_ids_report_no_DRPCGEN013`(생략·`-1`·`methodId: -1`·`0`·양수 → 진단 0건), `Nested_hub_is_rejected_with_a_named_diagnostic`(중첩 허브 → `DRPCGEN014` 1건·소스 미방출·메시지에 허브·포함 타입 이름), `Signature_redeclared_with_a_different_method_id_reports_a_conflict`(동일 시그니처·다른 명시 ID 재선언 → 에러 진단). 테스트 하네스 `GeneratorResult` 에 `HintNames` 를 추가해 hint name 을 단언할 수 있게 했다.

## 2026-11-10 — 클라 허브 조립 실패 시 채널 Dispose(누수 수정) + `connectionKey` doc 정정

- **클라 연결 경로 채널 누수 수정(`RpcClient.ConnectCoreAsync`)** — `hubFactory(channel)` 이 예외를 던지면(허브 생성자 또는 `HubSessionFactory.CreateRudpSession` 실패) 방금 연결된 채널이 버려져 **`ownsHost: true` 인 클라 채널의 RUDP 호스트(폴링 스레드 + NetManager·UDP 소켓)가 영구 누수**됐다(채널 finalizer 없음). 재접속 루프에서 매 실패마다 스레드·소켓이 쌓이는 경로였다. 이제 `try { return hubFactory(channel); } catch { … }` 로 감싸 원 예외를 `throw;` 로 그대로 전파하고, `channel.Dispose()` 도 `try`/`catch` 로 감싸 **Dispose 예외가 원 예외를 가리지 않게** 한다. 서버 수락 경로(`RpcHost`)는 Communication 이 채널을 Dispose 하므로 무변경(비대칭 해소).
- **`connectionKey` XML doc 4곳 정정(`RpcHost.ListenAsync` 2곳·`RpcClient.ConnectAsync` 2곳)** — "null for none" 은 사실과 달랐다. null/빈 키는 전송 계층 기본 키(`RudpTransportOptions.ConnectionKey` 의 공개 상수)가 그대로 쓰이므로, 문구를 "null = the transport layer's default key (a public constant — not authentication)" 로 바로잡았다. 실제 키 문자열은 문서에 하드코딩하지 않았다. `Document/04-Guides/Production-Hardening.md` §3.5 에 같은 취지 한 줄 추가.
- **회귀 테스트** — `RudpLoopbackTests.Hub_factory_failure_disposes_client_channel_and_leaves_server_healthy`: 실제 서버를 띄우고 팩토리에서 결정적으로 throw → 원 예외 전파·`captured.IsConnected == false`(채널 Dispose 실행)·`ActiveConnectionCount` 0 복귀·새 클라 정상 RPC 를 한 번에 고정한다.
- **공개 API·와이어 무변화** — 시그니처·와이어 포맷·버전 그대로(문서·내부 동작만 수정).

## 2026-11-10 — 수신 등록표 원자 게시 + 생성 `RegisterRpcHandlers()` (무증상 UnknownMethod 제거)

- **등록표 원자 게시 지점 신설(`HubBase.SetMethodTable`)** — 수신 등록표(`MethodCallActions`/`MethodDeliveryModes`)를 채우는 곳은 생성 ctor 본문뿐이었는데, `: base(sessionFactory)` 가 `sessionFactory.Invoke(this)` 로 세션을 먼저 만들고 등록은 그 뒤 본문에서 건별 `Add`/인덱서로 이뤄졌다. 살아 있는 수신 파이프라인이 부분 구축된 Dictionary 를 관측할 수 있는 경쟁을 없애기 위해 두 속성을 private backing field 를 가진 식 본문 속성으로 바꾸고(`protected` 이름·타입·접근자 동일 — 외부 시그니처 무변화, `Add`/인덱서 직접 등록도 계속 동작), 완성된 두 표를 한 번에 교체하는 `protected void SetMethodTable(actions, modes)` 를 추가했다. 액션 표를 먼저 대입하는 순서는 안전하다 — 모드 미등록 MethodId 는 `ResolveMode` 가 `ReliableOrdered` 로 폴백한다.
- **생성 `RegisterRpcHandlers()` 분리** — 생성기가 ctor 본문의 등록 라인을 `local Dictionary` 를 채운 뒤 `SetMethodTable(__actions, __modes)` 로 게시하는 `protected void RegisterRpcHandlers()` 로 이동하고, 생성 ctor 본문은 `RegisterRpcHandlers();` 한 줄이 된다. 이 메서드는 **정상 방출 경로에서 항상** 방출된다(계약 메서드 0개·사용자 선언 생성자 존재 시에도) — 검증 실패로 스켈레톤만 나가는 경로에는 없다(그 경로에서는 호출을 요구할 수 없다).
- **`DRPCGEN012`(Error) 신설** — 사용자가 직접 선언한 허브 생성자가 등록 경로에 닿지 않으면 그 생성자 위치에 빌드 오류를 낸다. 판정 규칙은 다음과 같다.
  - **① `: this(...)`** — 통과. 대상 생성자가 스스로 검사된다.
  - **② `: base(<허브 ctor>)`** — **통과시키지 않는다(2026-11-10 정정, 아래 "재심사 지적 3건" 항목 참조)**. 생성기는 허브별로 `{Method}_Requested` 를 방출하고 등록은 **인스턴스 표를 게시**하는 것이므로, 베이스 허브의 생성된 ctor 가 게시하는 표는 베이스의 `{Method}_Requested` 를 가리킨다. 파생 허브가 자기 `{Method}_Implementation` 을 재정의해도 베이스 구현이 실행되고 진단·런타임 경고가 0건이었다. 파생 허브도 자신의 `RegisterRpcHandlers()` 호출 또는 `: this(...)` 가 필요하다.
  - **③ `: base(<프레임워크 베이스>)` 또는 이니셜라이저 없음** — 통과시키지 않고 본문의 허브 메서드 호출을 요구한다(`HubBase`·`ClientHub<>`·`ServerHub<>` 자체는 등록표를 게시하지 않는다).
  - **④ 본문의 허브 메서드 호출** — 블록/식 본문이 **허브 자신 타입**이 선언한 `Ordinary` 메서드를 호출하면 통과. 호출은 심볼로 바인딩하므로 `RegisterRpcHandlers()`·`this.`·헬퍼 메서드가 모두 동일하게 인정되고, 무관한 타입의 호출은 등록 경로가 아니다. 베이스 허브가 선언한 헬퍼(`base.Init()`)는 인정하지 않는다(2026-11-10 정정 — 베이스의 표를 게시해 파생 구현을 조용히 우회한다).
  - **⑤ 심볼 미해결** — 통과(오탐 회피). 생성된 메서드는 입력 컴파일에 존재하지 않는다.
  - **⑥ 수신 메서드가 0개인 허브** — 진단 대상에서 제외한다. 등록표가 빈 것이 그 허브의 정상 종착 상태이므로(리포 자신의 `RogueClientHub` 가 이 형태다 — 빈 계약 + 등록 호출 없는 생성자) 등록 호출이 없는 생성자를 결함으로 보지 않는다.
  - **⑦ 배경·영향** — 이전에는 등록표가 영원히 비어 **빌드는 성공하고 모든 수신 호출이 조용히 `UnknownMethod`(2)로 실패**하는 무증상 전면 장애였다. 진단을 보고해도 생성 소스는 계속 방출하므로 생성자가 등록 경로를 갖도록 고치면 즉시 해결되고, 베이스 허브 자신의 등록 누락은 그 베이스 허브 위치에서 따로 진단되므로 전달 체인 뒤에 무증상 누락이 숨지 않는다. DRPCGEN001–011 동작·문구 무변화.
- **공개 API·와이어 무변화** — 추가만 있다(`HubBase.SetMethodTable`·생성 `RegisterRpcHandlers()`); 기존 시그니처·와이어 포맷·버전은 그대로다.
- **테스트 추가** — `RpcHubGeneratorTests.Generated_constructor_registers_handlers_through_RegisterRpcHandlers`(생성 ctor 가 `RegisterRpcHandlers()` 호출·`SetMethodTable(` 게시를 쓰고 `MethodCallActions.Add(` 를 직접 쓰지 않음 + 생성 소스 컴파일 무오류), `User_constructor_calling_RegisterRpcHandlers_has_no_DRPCGEN012`, `User_constructor_without_registration_reports_DRPCGEN012_error`(Error 1건·해당 생성자 줄 위치·그래도 `RegisterRpcHandlers` 방출), `User_constructor_chaining_with_this_has_no_DRPCGEN012`, `User_constructor_this_qualified_registration_has_no_DRPCGEN012`, `User_constructor_registering_through_helper_method_has_no_DRPCGEN012`, `User_constructor_calling_registration_through_base_has_no_DRPCGEN012`, `User_constructor_calling_only_foreign_methods_reports_DRPCGEN012`, `Hub_with_no_incoming_methods_needs_no_registration_call`, `Derived_hub_constructor_forwarding_to_base_hub_has_no_DRPCGEN012`(순수 전달 생성자 오탐 없음), `User_constructor_chaining_to_framework_base_still_reports_DRPCGEN012`(프레임워크 베이스 대상은 여전히 Error 1건 — 오탐 수정이 진단을 무력화하지 않았음을 고정). 기존 등록 배선 단언 2건은 새 방출 형태(`__actions.Add`/`__modes[...]`)로 표기만 갱신했고, "진단 시 스텁 미방출" 단언 3곳(`Diagnostic_AssertIds` 헬퍼·`DRPCGEN005`·`DRPCGEN007` 테스트)은 더 이상 생성 소스에 없는 `MethodCallActions` 대신 정상 방출에만 존재하는 `RegisterRpcHandlers` 토큰으로 교체해 판별력을 되살렸다.

## 2026-11-10 — 컬렉션 길이 프리픽스 가드 (원격 DoS 수정)

- **수신 컬렉션 사전 할당 전 길이 검증 추가** — `RpcPayload.EmitRead` 의 배열(`T[]` — `byte[]` 제외)과 `List<T>` 분기가 와이어에서 읽은 개수를 검증 없이 `new T[__lengthN]`/`new List<T>(__lengthN)` 에 넘겨, 4바이트 길이 프리픽스(예: `0x40000000`)만 담은 프레임으로 서버에 GB급 할당을 유발할 수 있었다(원격 DoS·OOM). 이제 `ReadInt32()` 직후·할당 직전에 다음 순서로 검증한다:
  - **① 음수 개수는 항상 거부** — `__lengthN < 0` 이면 `InvalidDataException`(`"Collection length prefix (…) is negative."`).
  - **② 원소 힙 비용이 payload 에 비례하지 않는 컬렉션만 개수 상한 2^20(`1048576`)** — 참조 형식 원소(메시지 객체·`string`·중첩 배열/`List<T>`)와 **`Nullable<T>` 원소**가 대상이다(2026-11-10 확장 — 아래 "재심사 지적 3건" 항목 참조). 참조 원소는 payload 1바이트당 최소 8바이트 참조 + 객체 헤더로 증폭되고, null 인 `Nullable<T>` 원소는 와이어에서 존재 플래그 1바이트뿐이지만 컨테이너는 구조체 슬롯(`decimal?` = 20바이트)을 그대로 할당하므로 바이트 상한만으로는 개수를 억제하지 못한다(`"exceeds the element count limit (1048576)"` — 문구를 `reference-element` 에서 일반화).
  - **③ 모든 컬렉션에 바이트 상한** — 타입별 최소 와이어 크기 × 개수 ≤ 잔여 바이트 (`(long)__lengthN × minBytes ≤ __rd.Remaining`). 최소 크기는 `RpcPayload.MinimumElementWireSize` 가 정한다: 수치형(`bool`·`sbyte`·`byte`=1, `char`·`short`·`ushort`=2, `int`·`uint`·`float`=4, `long`·`ulong`·`double`=8, `decimal`=16), `string`=4(길이 프리픽스), enum=기반 정수형, `Nullable<T>`=1(존재 플래그), 1차원 배열·`List<T>`=4(길이 프리픽스), `[Message]`=1. 모델링하지 않은 형상의 fallback 은 **1** 이며, 오늘 `IsSupported` 가 허용하는 모든 payload 형상이 와이어에서 최소 1바이트를 소비하기 때문이다(이 값을 0으로 낮추는 형상이 생기면 그 형상이 자체 상한을 따로 가져야 한다).
  - **④ `byte[]` 는 이 가드 대상이 아니다** — 기존 `EnsureRemaining` 프레임 경계 경로 그대로 무변경.
  - **값 형식 컬렉션에는 개수 상한이 사실상 없다** — `List<bool>` 1,048,577개(≈1MB)·`List<byte>` 200만개(≈2MB)처럼 전송 기본 4MB 프레임에서 충분히 정상인 payload 를 거부하지 않는다. 개수 상한이 실제로 필요한 경우는 원소 힙 비용이 payload 바이트에 비례하지 않는 원소(참조 형식 + `Nullable<T>`)뿐이고, 나머지 값 형식은 ③ 의 바이트 상한만 받는다(계약이 금지하는 "정상 프레임 거부" 회귀 방지). `Nullable<T>` 는 비-null 원소(예: `decimal?` = 17바이트)만으로 4MB 프레임이 ~247k개까지만 담으므로 2^20 상한이 실사용 계약을 막지 않는다. `MinimumElementWireSize <= 0` 조기 반환 분기는 삭제 — `minBytes` 가 항상 ≥1 이라 도달 불가·불필요.
- **와이어 포맷·공개 API 무변화** — 인코딩 규칙·시그니처는 그대로이고 수신 측 검증만 추가됐다. 악성 페이로드는 `InvalidDataException` 으로 거부되어 디스패치의 일반 오류 처리 경로를 타고 `Unhandled`(1) 오류 응답이 되며, one-way 호출은 응답 채널이 없어 폐기된다(서버는 생존해 다음 호출을 계속 처리).
- **테스트 추가** — 생성기 `RpcHubGeneratorTests.Collection_read_guards_length_prefix_before_allocating`(값 형식 `List<int>`·`int[]`: 음수 가드 → 바이트 상한 → 할당 순서 단언 + `1048576` 미방출 = 값 형식 무상한 고정), `Collection_read_bounds_each_element_type_by_its_minimum_wire_size`(12케이스: `bool`=1·`byte`=1·`char`=2·`short`=2·`int`=4·`long`=8·`decimal`=16·`string`=4·`int?`=1·enum=4·`List<int>`=4·메시지=1 로 방출 배율을 케이스별 고정 + 음수 → (참조면 개수) → 바이트 → 할당 순서, 참조 원소(`string`·`List<int>`·메시지)만 `1048576` 방출·값 원소(`bool`·`byte`·`char`·`short`·`int`·`long`·`decimal`·`int?`·enum)는 미방출). E2E `RudpLoopbackTests.Collection_length_prefix_beyond_payload_yields_unhandled_fault_and_server_survives`(methodId 15/16 에 `int.MaxValue` 프리픽스만, methodId 17 에 개수 상한 미만인 개수 `10` 만 전송 → 모두 `Unhandled`, 직후 정상 호출 성공으로 서버 생존 확인 — 17 은 개수 상한이 아니라 바이트 상한이 잡는 케이스)·`Collection_negative_length_prefix_yields_unhandled_fault_and_server_survives`(methodId 15 에 `-1` → `Unhandled`, 메시지에 `negative` 포함, 직후 정상 호출로 서버 생존 확인 — 값 형식이라 개수 상한이 없는 경로에서 ① 이 잡는다는 고정)·`Collection_parameters_roundtrip_within_the_length_guard`(`1,2,3`→6·`4,5`→9 정상 왕복)·`Collection_of_message_elements_roundtrips`(메시지 원소 컬렉션 정상 왕복: `List<EmptyPing>` 3개 → 3, 빈 리스트 → 0 — 가드 오탐 없음). E2E 계약에 `SumList`/`SumArray`(methodId 15/16)·`CountPings`(methodId 17) 추가.

## 2026-10-12 — v3.6.1 (local, UniNet ADR-0033 연동)
- **`RpcEndpointOptions.DisconnectTimeoutMs` 전달 추가** — 유지(하프오픈) 타임아웃을 엔드포인트 옵션에서 설정 가능하게 연결(양수 = 적용, 0 = 전송 기본 5000ms, 음수 거부). `HubSessionFactory.CreateTransportOptions`에 `disconnectTimeoutMs` 선택 파라미터 추가(기존 호출처 전부 호환). 드라이버: UniNet 실사용 값 항목 — 기존에는 전송 옵션에 해당 필드가 있었으나 DRPC 공개 경로로 전달 불가였음. 로컬 피드 패킹(nuget.org 미게시 — 형제 2.7.1/3.2.1 nupkg 확보와 함께 로컬 피드에 배치).

## 2026-09-30 — skills/drpc: 수동 허브 구성 절차 보강

- **사용서 Advanced에 "Manual hub composition" 소절 신설** — 생성기 wiring 대신 `RpcClient`/`RpcHost` 로 직접 구성하는 절차 추가. 허브 생성자 계약(`protected THub(Func<HubBase, ISession> sessionFactory)` — 세션 팩토리 호출자 supplied, `HubSessionFactory.CreateRudpSession` 표준 구현), 클라이언트 수동 접속 예제(connect-timeout 800ms 오버로드), 서버 수동 리스닝 예제(`RpcHost.ListenAsync<THub>` maxConnections + onConnected), 옵션 일괄 변형(`ConnectWithOptionsAsync`/`ListenWithOptionsAsync`) 포함. Slowloris 큐 정책 예제와 상호 참조 정리. API 시그니처는 Source/ 전수 대조로 검증.
- review-until-clean 검토 경과: 라운드 1 **ISSUES**(권장 2 — 드롭다운 근거 오류(연결 예산·수락 상한은 생성 options 오버로드로도 가능), 생성자 가시성 오류(베이스는 protected·생성기가 구체 허브에 public 전달 생성자 emit)) → 둘 다 수용·수정. 라운드 2 **CLEAN** — 판정문: “CLEAN”, 소스 전수 대조(EmitConstructor·ToTransportOptions·생성 overload 계열) 포함.

## 2026-09-30 — 하네스: Source/ 기능 변경 시 소비자용 에이전트 스킬 동기화 강제

- **AGENTS.md 원칙 1에 "Skills 갱신" 규칙 신설** — `Source/` 기능 추가·수정·제거 시 같은 세션에서 `skills/drpc/SKILL.md`(라이브러리 소비자용 에이전트 사용서)에 API·동작·오류 모델·생성기 진단·예제 변경을 반영. 반영 불필요 시 이유 보고 의무 — 기존 Document/·README 규칙과 동일 패턴. doc-sync 스킬 갱신 대상 표의 기능 추가/수정/제거 행에도 동일 추가.
- **doc-guard 훅 감시 확장(`.pi/extensions/doc-guard.ts`)** — `classify()`가 `skills/`·`Source/` 경로를 별도 플래그로 분류해 "코드 변경 + Document/ 미갱신"은 모든 코드 변경에서, "Source/ 변경 + skills/ 미갱신"은 Source/ 변경에서만 기존 방식(대화형 세션 전용·재촉 최대 2회)으로 경고·재촉 — Sandbox·Test 전용 변경은 스킬 재촉을 유발하지 않음. 재촉 메시지는 미갱신 갭별로 조립하는 `syncGap` 헬퍼로 추출해 핸들러 복잡도 정리. 경로 접두사 기반이라 신규 스킬 추가 시에도 무설정 대응.
- **문서화** — `Document/00-AI/HARNESS.md` doc-guard 행·문서 동기화 절차 갱신, ADR-0005 신설(배경·대안 3종 검토·결정). 상세: [[../05-Decisions/0005-skill-sync-on-feature-change|ADR-0005]].
- review-until-clean 검토 경과: 라운드 1 **ISSUES**(반드시 1 — ADR/Changelog의 “트리거는 Source/ 만” 서술과 훅 구현 불일치(Sandbox·Test 변경도 재촉), 권장 1 — doc-sync 표 범위 한정자 누락) → 방향 (b) 코드 수정으로 해소: `classify()`에 `Source/` 전용 `drpcSource` 플래그 추가, skills 갭은 Source/ 변경에서만 발동, 문서 3종 정정. 라운드 2 **ISSUES**(권장 1 — HARNESS.md 훅 요약·누락 방어 서술에 Source/ 한정자 누락) → 2곳 정정. 라운드 3 **CLEAN** — 판정문: “CLEAN”, 갭 로직 10케이스 node 시뮬레이션 전부 설계와 일치 확인 포함.

## 2026-09-30 — 에이전트용 사용서 스킬 신설 (skills/drpc/SKILL.md)

- **라이브러리 소비자(다른 프로젝트에서 DRPC NuGet 패키지를 쓰는 개발자) 관점의 에이전트용 사용서를 `skills/drpc/SKILL.md` 로 신설.** pi·Claude Code·Codex가 읽는 SKILL.md 표준 형식(YAML 프론트매터 name/description), 영어 본문, 단일 파일. 필수 3섹션(Overview·Exception & Error·Advanced) + 설치·계약 선언·전송 모드·DTO/다형 메시지·제네릭 프로시저·허브 접속·알려진 한계 섹션 포함. Advanced는 채택된 3주제(전송·호출 튜닝 — 타임아웃 예산·취소·동시성 상한·DTLS·큐 정책 / 오류 위생·복구 — SendErrorDetails·AuthorizeRequestAsync·재연결 신호·버저닝 규율 / 생성기·계약 고급 — MethodId 해시 안정성·생성물·검증 게이트·스켈레톤 안전망)를 다룬다.
- 콘텐츠는 현재 구현 기준(F1–F9·F11–F14)이며, README의 stale 표기(DRPCGEN004 경고)와 달리 소스 기준(DRPCGEN004 폐기 — MethodId 이름 해시 자동 할당, Known-Issues·DiagnosticDescriptors.cs 확인)으로 기술. TemplateSource(F10)는 미구현 1줄 표기. 잘못된 사용→결과 대응표(19행)·생성기 진단표·오류 코드 표 포함.
- 검증: skills/ 내 단일 파일·프론트매터·필수 섹션 grep 확인, 스킬이 가르치는 API 식별자 15종 전수 Source/ 존재 grep 확인, 5패키지 명시·생성기 analyzer wiring·`{Method}_Implementation` 패턴 확인. README에 스킬 안내 1줄 반영.
- review-until-clean 검토 경과: 라운드 1 **ISSUES** 2건(모두 권장 — 제네릭 프로시저 64조합 상한 누락·LogChat 예제 `...` 복붙 불가) → 둘 다 수용·수정. 정확성은 전수 대조 통과(DRPCGEN 진단표·오류 코드 표·파라미터 타입·TLS 계약·허브 노브 — 소스 기준, README의 DRPCGEN004 stale 표기와 달리 스킬이 더 정확). 라운드 2 **CLEAN** — 판정문: "CLEAN".

## 2026-09-22 — v3.6.0 (release)

- **형제 스택 최신 채택(minor)** — `MessageProtocol` 3.1.0 → **3.2.1**, `Communication.Network.RUDP.*`·`Communication.Shared` 2.7.0 → **2.7.1**. 마이그레이션 불필요 — DRPC 소스 무변화(버전 프로퍼티 2줄만 변경), 빌드 오류 0·144 테스트(52/52/40)·RUDP 와이어 E2E 전부 통과로 호환 확인. nuspec 의존성 버전은 패키지 참조에서 자동 전파.
- 버전 3.5.1 → 3.6.0 범프(전 5패키지). 태그 v3.6.0 푸시 → NuGet Publish 워크플로 5패키지 게시 확인(워크플로 1m33s 성공, nuget.org 인덱싱 확인).

## 2026-09-22 — v3.5.1 (release)

- **주석 영어화 릴리스(patch)** — 활성 코드 52개 .cs 파일 주석 전면 영어화·공개 API XML doc 전수(61개 public 선언)·한글 예외 메시지 영어화. 런타임 API·와이어 무변화, 사용자 가시 변경은 예외 메시지 텍스트뿐. 리뷰 게이트 review-until-clean 2라운드 통과(1: ISSUES 5건 → 수정, 2: CLEAN).
- 버전 3.5.0 → 3.5.1 범프(전 5패키지). 로컬 게이트 통과: 솔루션 전체 빌드 오류 0 + 144 테스트(52/52/40). 태그 v3.5.1 푸시 → NuGet Publish 워크플로 5패키지 게시 확인(워크플로 1m25s 성공, nuget.org 인덱싱 확인).

## 2026-09-22 — 코드 주석 전면 영어화 + 공개 API XML doc 전수 작성

- **활성 코드 52개 .cs 파일의 모든 주석을 영어로 재작성**(Source/ 5개 패키지, Sandbox/ 3개, Test/ 4개 프로젝트; Legacy/ 제외). 공개 API XML doc은 DRPC 라이브러리 소비자(Unity/.NET 개발자) 관점(IntelliSense)에서 재작성하고, 미문서 공개 API에 XML doc 신규 작성 — Source 5개 패키지 public 타입·멤버 61곳 전부 `<summary>` 확보(커버리지 스캔 확인). 내부 주석은 what보다 why(스레드 안전성·프로토콜 제약·fail-closed 근거)가 드러나게 정비. 기준: Microsoft XML doc 권장 태그·why-not-what 원칙 사전 조사.
- 예외 메시지 등 코드 내 한글 문자열 리터럴도 영어화(예: "알 수 없는 RpcDeliveryMode 입니다." → "Unknown RpcDeliveryMode value.") — 관련 테스트 assertion도 함께 갱신. 코드 로직·공개 API 시그니처 무변화(diff 정규화 비교로 순수 코드 변화 0건 확인).
- **review-until-clean 검토 경과**: 라운드 1 **ISSUES** 5건(Generate() 반환 계약 오류 기술 [반드시], Sequenced 문구 불일치·생성 허브 문서 모호·RpcPayload 빈 줄·CONVENTIONS 규칙 미반영 [권장]) → 반드시 1건+권장 3건 수정. Sequenced는 형제 저장소 DS_Communication `RudpDeliveryMethod` 원전(unreliable·ordered — 유실 패킷은 스킵되고 이후 메시지도 도착) 대조로 두 문구 정합. 라운드 2 **CLEAN**.
- 검증: 활성 코드(Source+Sandbox+Test) 한글 스캔 0건 · `dotnet build DRPC.slnx -c Release` 오류 0 · `dotnet test` 144/144 통과 · XML doc 커버리지 스캔 누락 0건. 리뷰 수정 과정에서 정리된 빌드 경고: CS1570(XML 형식 오류) 8건·CS0419(모호 cref) 1건 해소(경고 11→3, 잔여 3건은 주석 무관 기존 코드 경고).
- 후속 권고(범위 밖으로 미수행): `Document/00-AI/CONVENTIONS.md`에 "코드 주석·공개 API XML doc은 영어로 작성" 규칙 추가.

## 2026-09-14 — v3.5.0 (release)

- **유니티 메인라인 통합(사용자 결정)** — 생성기의 Roslyn 참조 기본을 4.14.0 → **4.3.0**으로 전환(`Directory.Build.props`). Unity 6(번들 Roslyn 4.3.0.0)에서 CS9057 스킵 없이 nuget.org 패키지 직접 소비가 가능해지며, 기존 `-unity` 이중 라인(재빌드·피드 드리프트)이 폐지된다. .NET 소비자 호환은 Roslyn 4.3+ 호스트(VS2022 17.3+, 2022 중반 이후)로 사실상 전 범위 유지.
- 버전 3.4.0 → 3.5.0 범프(전 5패키지, 기능 변화 없음 — 생성기 어셈블리의 AssemblyRef만 `Microsoft.CodeAnalysis(.CSharp) 4.3.0.0`로 변경). 로컬 게이트 통과: 솔루션 전체 빌드 + 144 테스트(52/52/40) — 테스트 드라이버는 4.14 유지로 "4.3 빌드 생성기를 상위 호스트에서 구동" = nuget.org 소비 시나리오 검증. 태그 v3.5.0 → NuGet Publish 워크플로 5패키지 게시.
- 문서: [[../03-Reference/Packages|Packages]] Unity 섹션 재작성(메인라인 통합·피드 폴백 용도), [[../03-Reference/Production-Readiness-Review|Production-Readiness-Review]] Unity 대응 라인 갱신, README Unity/버전 갱신, [[../00-AI/CONTEXT|CONTEXT]] 릴리스 사슬 갱신

## 2026-09-14 — Unity 피드 DRPC.CodeGenerator 3.5.0 배포 (접미사 폐지)

- 유니티 피드(`C:/Projects/DS/unity-nuget/`)에 **DRPC.CodeGenerator 3.5.0**(Roslyn 4.3 재빌드, 소스는 3.4.0과 동일) 배포. 사용자 결정으로 `-unity` 접미사를 폐지하고 접미사 없는 자체 버전 라인으로 전환 — AssemblyRef `Microsoft.CodeAnalysis(.CSharp) 4.3.0.0`·TFM netstandard2.0 검증 완료, 3.3.0/3.4.0-unity는 폴백 유지.
- [[../03-Reference/Packages|Packages]]의 재빌드 절차 섹션에 새 버전 정책(자체 라인 + nuget.org 버전 충돌 주의) 반영. 코드·빌드 로직 변경 없음

## 2026-09-14 — Unity 피드 DRPC.CodeGenerator 3.4.0-unity 갱신

- 로컬 유니티 피드(`C:/Projects/DS/unity-nuget/`)의 DRPC.CodeGenerator를 3.3.0-unity → **3.4.0-unity**로 갱신(main 기준, `-p:RoslynAnalyzerApiVersion=4.3.0` 재빌드). AssemblyRef `Microsoft.CodeAnalysis(.CSharp) 4.3.0.0`·TFM netstandard2.0 검증 완료. 3.3.0-unity는 폴백 유지.
- [[../03-Reference/Packages|Packages]]에 -unity 재빌드 절차·피드 위치·검증 방법 문서화(신규 섹션), Directory.Build.props 주석에 문서 포인터 추가. 코드·빌드 로직 변경 없음

## 2026-09-14 — 하네스 전환 (UniNet PI 하네스 도입)

- 기존 하네스 제거 — `.cursor/`(에이전트·훅·ds-document-vault 스킬), `.pi-subagents/`(미션 기록 포함), `.pi-glla/` 삭제, 구 워크플로 기반 `AGENTS.md` 전면 교체. 결정 배경·내용: [[../05-Decisions/0004-harness-switch-to-pi|ADR 0004]]
- UniNet과 동일한 PI 하네스 구축 — `.pi/`(reviewer 에이전트, doc-guard 훅, doc-sync·review-until-clean·review-structure·review-security·review-performance 스킬)
- 하네스 구성표 [[../00-AI/HARNESS|HARNESS]] 신설, doc-sync 스킬·AGENTS.md는 기존 Vault 구조(00-AI·_meta·05-Decisions)를 읽고 쓰도록 적응. 코드·테스트·기존 문서 구조 불변

## 2026-09-14 — v3.4.0 (release)

- **패키지 3.4.0 게시(minor)** — 선언부 타입 게이트. **타입 게이트 3각 강화** — `[RemoteProcedure]` 매개변수·반환 검증(DRPCGEN003)이 허브 배선이 아닌 속성 자체에서 발동한다:
  1. **선언부 발동**: 생성기가 메서드 단위로 검증 — 계약 어셈블리 단독 빌드에서 바로, 메서드 선언 라인에 찍힌다(기존: 허브 상속 시에만, 메타데이터 경유로 위치 없는 베어 CSC 에러). 허브 측은 메타데이터 선언의 안전망으로 잔류(허브 위치 진단).
  2. **엄격 규칙**: `MessageStyleOf` 가 `IMessageSerializable<T>` 구현 폴백을 폐기 — `[Message]`/`[GenericMessage]` 표시 속성이 없으면 구현 여부와 무관하게 거부.
  3. **스켈레톤 배출**: 검증 실패 시 생성기가 전체 생성물 대신 `_Implementation`/`_Validate` 정의 선언+베이스 생성자만 배출 — 사용자 partial 이 고아가 되는 CS0759 후속 에러 벽(13건 관측) 제거. DRPCGEN003 이 유일한 에러.
- 계약 프로젝트(Sandbox.Contracts)가 `DRPC.CodeGenerator` 를 애널라이저(`OutputItemType="Analyzer"`)로 추가 참조 — 선언부 검증은 계약 어셈블리에서 돈다. 소비자 안내는 Overview 갱신. 공개 API·와이어 무변화(컴파일 게이트 강화 전용).
- 테스트 3건 추가(선언부 허브 없음·엄격 규칙·스켈레톤 CS0759 0건) — 총 144개 통과(52/52/40). 검증: Release 빌드 0 오류, Sandbox 재현([Message] 제거 → Contracts/Server 모두 DRPCGEN003 위치 진단·CS 0건, 복원 → 전 green). 버전 표기 동기화: README·CONTEXT·Public-API.
- 문서: Public-API(진단 표·테스트 수), Overview(미지원·선언부 우선 서술) 갱신.

## 2026-09-14 — v3.3.0 (release)

- **패키지 3.3.0 게시(minor)** — 형제 스택 채택: `CommunicationPackageVersion` 2.5.1 → **2.7.0**(2.5.2 커넥터 Channel 재시도 계약·2.6.0 TCP null-host 검증 통일·DTLS 송신 풀링·세마포어 폐기·폴링 백오프·2.7.0 RUDP TLS TargetHost 이름 전용 매칭 옵트인 전환), `MessageProtocolPackageVersion` 3.0.0 → **3.1.0**(KI-43 충돌 판정 게이트 완결 — 3.0.0 오탐 제거·CodeGenerator nuspec 의존성 전파, 와이어·공개 API 무변화). **공개 API 가산 1건**: `RpcEndpointOptions.TlsAllowNameOnlyCertificateMatch`(기본 false — Comm 2.7.0 fail-closed 정세 1:1 전달, `TlsTargetHost` 단독 사용은 이제 핸드셰이크 거부). 검증 게이트: Release 빌드 0 오류 · 테스트 141/141(E2E `Tls_target_host_without_optin_fails_closed` 신설) · Sandbox 전 시나리오(평문·DTLS 1.2 핀닝 exit 0) 확인. 버전 표기 동기화: README·CONTEXT·Overview·Feature-Spec·Public-API.

## 2026-09-13 — v3.2.0 (release)

- **패키지 3.2.0 게시(minor)** — 하드닝 일괄 반영(2차·3차 항목). 가산 API: `HubBase.IsDisconnected`, protected `ProcessRequestAsync`. 공개 API 파손 없음.

문서 변경 기록(최신 위). 코드 변경은 커밋 메시지로 추적한다.

## 2026-09-13 (3차)

- **상용 하드닝 리뷰 수정 반영(공개 API·와이어 무변화)** — 3각 리뷰의 확정 수정 4건:
  1. 타이머 주차 조건 확장: 시간 제한 대기(deadline > 0)가 하나도 없으면 주차 — 무제한(롱폴) 호출만 남은 피어의
     1Hz 틱 영구 유지 해소. 판정은 게이트 안에서 재평가(스캔 루프의 낡은 값으로 판정하면 TryAdd 직후
     `EnsureTimeoutTimer` 와의 재생성 경쟁이 열린다 — 기존 `IsEmpty` 와 동일한 경쟁 안전성 유지).
  2. `RpcHost` 조기 단절 피어 스윕 E2E 회귀 테스트 신규(수용→구독 창구 단절 허브 → `onConnected` 관측 후
     `ActiveConnectionCount` 0 확인 — 수정 전엔 1 유지로 8초 타임아웃 실패).
  3. Dispose 경쟁 테스트 관측 강화: `ProcessRequestAsync` 를 protected 로 노출하고 `TestHub.DispatchForTest`
     로 디스패치 태스크를 await — 방화벽 부재(수정 전)면 `ObjectDisposedException` 이 테스트로 샌다.
     (internal 심 + `InternalsVisibleTo` 는 PolySharp 내부 폴리필이 테스트 어셈블리로 새어 CS0433 을 내 폐기 —
     protected 노출은 기존 TestHub 패턴과 동일.)
  4. 타이머 주차 테스트의 고정 2.5초 수면을 `WaitUntilAsync` 폴링으로 교체(약 2.4초 단축·플레이크 창 축소).
- 테스트 2건 추가(무제한 잔존 주차·조기 단절 스윕) — 총 140개 통과(Shared 52·E2E 39·CodeGenerator 49).
- 문서: `Public-API`(RpcTimeout 주차 주석)·`Production-Hardening`(§5 TraceListener 상용 연결 권고)·
  `CONTEXT`(테스트 수·다음 릴리스 ≥ v3.2.0 가산 원장 주석) 갱신.

## 2026-09-13 (2차)

- **상용 하드닝 — HubBase·RpcHost 런타임 결함 5건 수정(공개 API·와이어 무변화, 가산 1건)**
  1. fire-and-forget 수신 처리 방화벽: `ProcessRequestAsync` 를 코어+방화벽으로 분리 — 서버 중지·세션 소멸과 경쟁하는
     세마포 해지(ObjectDisposedException)·끊긴 세션으로의 Overloaded 오류 송신이 미관측 태스크 예외로 새던 경로 차단(Trace 로만 남긴다).
     `finally` 의 `gate.Release()` 도 해지 경쟁을 명시적 무시 처리.
  2. 만료 보고 문구 정확화: `TimeoutException` 이 허브 기본 `RpcTimeout` 이 아닌 그 호출에 실제 적용된 예산
     (`[RemoteProcedure(TimeoutMs)]` 오버라이드 포함)을 보고 — `PendingCall` 이 effective 예산을 보관.
  3. 타임아웃 타이머 유휴 주차: 대기표가 비면 스캔 타이머를 반납, 다음 시간 제한 호출 시 재생성(이중 검사로 경쟁 차단).
     역호출을 한 번이라도 한 피어마다 1Hz 틱이 서버 수명 내내 쌓이는 유휴 비용·Dispose 누락 시 타이머가 허브를 고정하는 누수 해소.
  4. 조기 단절 피어 즉시 회수: 수용→구독 창구에 끊긴 허브는 `Disconnected` 이벤트(수명당 1회)를 못 받아 `RpcHost.peers` 에
     Stop 까지 남던 유출 — 신규 `HubBase.IsDisconnected` 관측 후 구독 직후 회거. `ActiveConnectionCount` 부풀림 동시 해소.
  5. `RpcTimeout` ticks volatile 저장 — 32비트 플랫폼(Unity IL2CPP armv7) TimeSpan 티어 방지.
- 테스트 4건 추가(호출별 예산 보고·타이머 주차/재생성·IsDisconnected 래치·Dispose 경쟁 무결) — 총 138개 통과.
- `Public-API`(`IsDisconnected`·RpcTimeout 티어 주석)·`Production-Hardening`(§7 ActiveConnectionCount 정확성)·`CONTEXT`(테스트 수) 갱신.

## 2026-09-13

- **NuGet 패키지 설명 영문 재작성** — 5패키지(`DRPC.Attribute`·`CodeGenerator`·`Shared`·`Client`·`Server`) `<Description>` 을 한국어 한 줄에서 자기완결 영문으로 보강(패밀리 소개 + 기능 목록 + TFM/Unity 2021.2+ 호환 + 참조 방법). 각 패키지가 NuGet 에서 단독 노출되는 점을 고려해 전부 단독 독해 가능하게 작성. 팩 검증(`dotnet pack` nuspec 확인) 완료.
- `03-Reference/Packages.md` 신규: 5패키지 TFM·의존·역할 표 + Description 원천 규약(csproj 가 원천, 문서는 요약만).

## 2026-09-11 (25차)

- **v3.1.0 릴리스(minor, 암시 id 와이어 파괴)** — 암시 MethodId 이름 해시 할당. methodId 생략 시 선언 순서 폴백을 폐기하고 이름 해시(인터페이스 FQN+메서드명+매개변수 시그니처의 FNV-1a 32비트)로 자동 할당. 선언 순서 재배치에도 와이어 id 유지(구동기: 순서 변경으로 id 가 몰래 밀리는 호환 파괴 방지). 명시 methodId 는 여전히 우선, 해시 충돌은 DRPCGEN005 컴파일 에러로 차단. DRPCGEN004(descriptor·발생부·관련 테스트) 삭제.
  릴리스 게이트: Release 빌드 0 오류 · 테스트 134/134 · Sandbox 전 시나리오(exit 0) 확인.
  코드 변경: `DRPC.CodeGenerator`(MethodMetadata 해시 폴백·DeclarationsMetadata ordinal 제거·진단 삭제)·`DRPC.Attribute`(XML 주석).
  테스트: 기존 DRPCGEN004 테스트를 이름 해시 안정성(동일 식별자 동일 값·선언 순서 무관) 2건으로 교체 — 총 134개 통과.
  문서: Feature-Spec(F1·재구축 결정 표)·Public-API(암시 할당·진단 표)·Known-Issues(함정 주석 갱신) 갱신.
  주의: methodId 생략 계약은 재빌드 시 와이어 id 가 바뀐다 — 클라/서버 동시 재빌드 필요.

## 2026-09-11 (24차)

- **v3.0.0 릴리스(major)** — MP 3.0.0 채택 대응 파괴 변경 릴리스. 계약 코드가 구 메시지 속성(`NonIdMessage` 등 4종)에서 `[Message(MessageKind, id, category)]` 신문법으로 이전 필요(DRPC 생성기도 신문법만 해독). `Source/Directory.Build.props` Version 2.13.0 → 3.0.0, README·CONTEXT 릴리스 사슬·Public-API 버전표 동기화.

## 2026-09-11 (23차)

- **Communication 2.5.1 채택(패치)** — `Directory.Build.props` `CommunicationPackageVersion` 2.5.0 → 2.5.1. 형제 상용 하드닝(수용 루프 생존성·TLS/plain 스트림 생성 가드·소켓 오류 로그 스로틀) 반영 — **공개 API 무변화**라 코드 마이그레이션 없음. Release 빌드 0 오류·테스트 133/133·Sandbox 전 시나리오(exit 0) 확인. 버전 표기 동기화: CONTEXT·Overview·Feature-Spec·Public-API. DRPC 패키지 버전 무변동(2.13.0).

## 2026-09-11 (22차)

- **MessageProtocol 3.0.0 마이그레이션** — 형제 파괴 변경 릴리스(단일 `[Message(MessageKind, id, category)]` 속성화) 대응. `Directory.Build.props` 2.3.9 → 3.0.0. DRPC.Shared 프로토콜 3종 신문법 이전(명시 ID 0/1/2 불변, Category1 — `DRPC.Shared.Message` 네임스페이스가 `Message` 를 가려 완전 한정 필요), Sandbox.Contracts 이전(11/60/61 불변·Category2, NonId 4종은 kind 만, `ShoutChatLine` 은 수동 id 0 표현 불가로 FullName 해시로 이전 — 형식 불변·양측 동시 재빌드로 무영향). 생성기 `AttributeReferences.MessageStyleOf` 가 구문법 이름 매칭 대신 `[Message]`+`MessageKind` 해독(위치·명명 인자 양쪽)으로 교체, 신규 인식 테스트 1건 추가(총 133). 문서 동기화: 카테고리 배분표 Public-API 신설, CONTEXT·Overview·Feature-Spec·Getting-Started·ADR-0002 구문법 표기 갱신. Sandbox 전 시나리오 통과(client exit 0). DRPC 패키지 버전 무변동(2.13.0).

## 2026-09-09 (21차)

- **v2.13.0 릴리스(minor)** — 생성 허브 `RpcEndpointOptions` 오버로드(옵션 사용 시에도 간단 경로 유지). 태그 `v2.13.0` → Actions verify(build Release + test — run 34318814935, 132 통과) success → publish → 5개 패키지 게시 확인(flatcontainer 2.13.0 등록). README·CONTEXT 릴리스 사슬·`Source/Directory.Build.props` Version 동기화.

## 2026-09-09 (20차)

- **생성 허브 `RpcEndpointOptions` 오버로드 추가** — 옵션(키·DTLS·타임아웃)이 필요한 순간에도 간단 경로 유지가 최우선 원칙. `RpcHubEmitter` 가 `ConnectAsync(host, port, options, ct)`·`ListenAsync(port, options, onConnected, ct)` 를 emit 하고, 기존 위임 본문 `(port, null, …)` 의 `string?`↔options 모호성(CS0121)은 `(string?)null` 캐스트로 해소. Sandbox Client/Server 가 `RpcClient.ConnectWithOptionsAsync`·`RpcHost.ListenWithOptionsAsync` + `HubSessionFactory` 중첩 람다 대신 생성된 오버로드 한 줄로 복귀. 생성기 형태 테스트 1건 추가 — 테스트 132(생성기 47 / 단위 47 / E2E 38, 실측). Public-API 버전표 실측 동기화(MP 2.3.9·Comm 2.5.0·릴리스 2.12.0) + 오버로드 표기 추가.

## 2026-09-09 (19차)

- **v2.12.0 릴리스(minor)** — F14 구현 전 검증 게이트. 태그 → Actions verify+publish success(run 34314132311) → 5개 패키지 게시 확인(registration 2.12.0 등록 — flatcontainer 는 유입 지연 후 전파). README 버전 표기·CONTEXT 릴리스 사슬 동기화.

## 2026-09-09 (18차)

- **패킷 암호화(F13) 구현 + 형제 최신 채택** — Communication 2.5.0(RUDP DTLS 1.2·BouncyCastle)을 옵션 표면으로 노출: `RpcEndpointOptions` 에 `ServerCertificate`(서버)·`TlsTargetHost`/`TlsCertificateValidation`(클라 검증, 둘 다 없으면 기본 거부 fail-closed) 추가, `ToTransportOptions()` 가 `RudpTlsOptions` 를 조립해 전달(위임 구조·세부 노브 미노출 — [[../05-Decisions/0003-dtls-delegation-and-flat-options|ADR-0003]]). 미설정 시 평문 100% 하위호환. MessageProtocol 2.3.7 → **2.3.9**, Communication 2.4.0 → **2.5.0** 채택(형제 저장소 수정 없음 — 이미 게시됨). Sandbox `--tls`(서버 자가서명 인증서·지문 출력, 클라 `--tls <지문>` 핀닝) 추가. 테스트 119 → 124(E2E 5: 핀닝·TargetHost 왕복, 핀 불일치·검증 수단 없음 거부, 평문 비호환). Feature-Spec F13·Public-API·Production-Readiness-Review 전제 1 갱신(기밀성·서버 인증 해소, 클라 인증은 여전히 앱 계층)·Production-Hardening §3.5 신설·ADR-0003 신규.
- **v2.11.0 릴리스(minor)** — 태그 → Actions verify+publish success → 5개 패키지 게시 확인. README 버전 표기 동기화.

## 2026-09-09 (17차)

- **게시·개발 CI 게이트 신설** — `nuget-publish.yml` 이 pack(컴파일)만 하고 **테스트 없이** NuGet 에 푸시하던 구조였다(모든 릴리스가 로컬 머신 신뢰 전용). 태그 푸시 시 `verify` 잡(build Release + test)을 먼저 돌리고 `publish` 가 `needs: verify` 로 의존 — 배포 게이트가 개발 게이트보다 느슨하면 안 된다는 형제 원칙(Comm 후반 31·MP 2.3.8)과 정렬. `ci.yml`(push/PR → build+test)도 신설해 릴리스 시점 이전에 파손을 잡는다. 패키지 불변(버전 무관) — 릴리스 없음. 형제 확인: MP v2.3.9(테스트·퍼즈·문서 전용 — 채택 불필요), Comm 무변동.

## 2026-09-09 (16차)

- **호출별 타임아웃 정책 구현(기능 영역 — 스펙 명시 후보)** — 허브 전역 `RpcTimeout` 하나로 혼합 부하(빠른 조회 + 느린 배치)를 다스리면 어느 한쪽 보호를 희생해야 했다. `[RemoteProcedure(TimeoutMs = N)]`(양수 ms) 로 호출 단위 예산: 미지정(-1)이면 허브 기본 상속 — 기존 계약의 생성 텍스트는 바이트 단위 불변(오버로드 추가만으로 공개 표면 순수 가산, `RequestRPC(…, TimeSpan?, …)`). 검증 강제: 0/음수는 DRPCGEN010 컴파일 거부(조용한 무시 차단 — MP KI-8 계열 원칙), OneWay+TimeoutMs 는 DRPCGEN011 경고. 테스트 111 → 119(생성기 5: 인수 방출·미지정 불변·무효값 2·경고, 런타임 2: 단축/무제한 방향 오버라이드, E2E 1: 실제 RUDP 위 400ms 예산 만료 — 취소 e2e 와 동일 스타일). Feature-Spec 타임아웃 절·런북 §9 신설.
- **v2.10.0 릴리스(minor)** — 태그 → run 34166254578 success → 5개 패키지 게시 확인. README·버전 표기 동기화. 형제 확인: MP v2.3.8(CI/test/docs 전용 — 채택 불필요), Comm HEAD=v2.4.1 변동 없음.

## 2026-09-09 (15차 — 신규 루프 재개)

- **MessageProtocol 2.3.4 → 2.3.7 채택** — 하위 저장소 누적 수정 중 DRPC 와이어 신뢰 경계에 직접 닿는 것: ①KI-41(2.3.7) 불신 헤더가 다른 등록 타입으로 라우팅되던 디스패치 복원의 블라인드 캐스트를 안내형 `InvalidDataException`(원인·상대 타입 명시)으로 교정 + 플래그 비트 불법 프레임 거부 예외를 `InvalidCastException` → `InvalidDataException` 으로 재분류, ②2.3.5 생성기 힌트 이름의 `+` 보존(중첩 타입 AD0001 크래시 방지), ③2.3.6 오류형 ClassId 엔트리 스킵. DRPC 소스는 예외 형식에 의존하지 않아(HubBase 전달이 catch-all) 코드 변경 불필요 — 채택을 고정하는 신뢰 경계 회귀 테스트 신규(`HubSessionFactory.Converter` 가 불법 플래그 프레임을 `InvalidDataException` 으로 거부 — 이빨 확인: 2.3.4 로 되돌리면 실패). Communication 2.4.1 은 평가 후 미채택(유일 코드 수정이 TCP/TLS 리스너 — DRPC 는 RUDP 단일). 테스트 110 → 111.
- **v2.9.2 릴리스** — 태그 → Actions run success → 5개 패키지 NuGet 게시 확인. README 버전 표기 동기화.

## 2026-09-09 (14차 — 루프 종료)

- **영역 4(구조) 검토 수행 + 발견 위반 1건 수정** — `RpcClient` 의 커넥터 접속·허브 조립 본문이 타임아웃 오버로드·`ConnectWithOptionsAsync` 에 2벌 존재 → `ConnectCoreAsync` 단일 경로로 통합(동작 보존, 110/110 통과). 검토 결론: HubBase(~450줄 응집적 런타임 핵심)·RpcHost·생성기 이미 3파일 분할·DRPCMessageHandler 박형 — 그 외 SRP/SOLID 위반 없음. 릴리스 없음(내부 리팩터만 — 미출시 커밋로 feature/improvement 에 대기, 병합은 사용자 몫).
- **루프 종료(/loop stop)** — 14반복 · 13커밋 · 9릴리스(v2.2.0→v2.9.1) · 테스트 77→110 · 벤치마크 기준선 확보 · 런북 완결.

## 2026-09-09 (13차)

- **[[../04-Guides/Production-Hardening|Production-Hardening]] 런북 신규** — 스펙 목표(「실제 상용 서비스 투입 수준」)의 운영자 면 문서. 12개 노브·기능을 8절 런북으로 통합: 접속 예산(ConnectTimeout·RpcEndpointOptions)·고갈 방어 3종(연결/수신/대기 — 「상용 배포 시 명시적 상한 필수」 명시)·CRC32c 무결성(양단 일치·검출 전용 한계)·호출 권한(AuthorizeRequestAsync)·오류 위생(SendErrorDetails)·큐 정책(FrameTimeout·MaxFrameLength)·운영 신호(ActiveConnectionCount·FlowControl)·호출 취소. 모든 예시 v2.9.1 실제 API 기준. Getting-Started §관련·CONTEXT 에서 연결. 문서 전용 — 릴리스 없음.

## 2026-09-09 (12차)

- **호출 취소 E2E 검증 추가(스펙 영역 2/F11)** — 4차(v2.4.0)의 취소 기능이 단위 테스트로만 끝났던 간극 메움. 실 RUDP 위에서: 토큰 예산(300ms)이 서버 구현 지연(2초)보다 먼저 대기를 끊는다·취소 후 동일 연결로 후속 호출 정상 왕복(세션 무오염)·서버 구현은 끝까지 실행. 테스트 109→110건. Source 변경 없음 — 릴리스 없음.

## 2026-09-09 (11차)

- **벤치마크 인프라 신설 + 핫패스 기준선 확정(스펙 영역 3 근거 기반)** — `Test/DRPC.Benchmarks`(BenchmarkDotNet·ShortRun, 솔루션 포함·게이트는 빌드만) 4종: 왕복 ~222ns/384B·수신 디스패치 ~109ns/312B·one-way ~21ns/32B·변환기 직렬화 ~58ns/344B(루프백 메모리 세션 — 전송 스택 제외). 신규 [[../03-Reference/Performance|Performance]] 노트에 기준선·방법론·변경 이력 기록. 이후 영역 3 작업은 이 기준선 대비 유의미한 개선이 있을 때만(근거 없는 최적화 금지 원칙 문서화). Source 변경 없음 — 릴리스 없음.
- 구현 중 벤치 코드 설계 결함 2건 자체 수정(존재하지 않는 헬퍼 호출→루프백 세션 재설계, BenchHub/BenchSession Route 혼동) — 게이트가 CS1061·MSB4025(csproj 주석 `--`)로 포착.

## 2026-09-09 (10차)

- **송신 핫패스 중간 배열 제거(스펙 영역 3 성능)** — `MessageProtocolConverter.Serialize` 이 메시지마다 `ToArray()` 중간 배열(직렬화→복사→재복사 이중 복사)을 내던 것을 `writer.Write(buffer.WrittenSpan)` 단일 복사로 교체 — 송신 호출당 GC 할당 1건 제거. 단위 계약 테스트(왕복 바이트 정합) 추가로 복사 전략 무관 정합 고정. 테스트 108→109건.
- **형제 4차 채택 — Communication 2.4.0** — 늦은 구독자 끊김 전달 보장(래치·재생), 호스트 중지 시 생존 세션 `Local` 통지·사망 피어 송신 예외화. 채택 중 NU1102(유입 지연 약 5분) 재관측 — http-cache 클리어 해소(6차와 동일 패턴, 운영 지식으로 확립).
- [[../00-AI/CONTEXT|CONTEXT]]·[[../01-Overview/Feature-Spec|Feature-Spec]] 상태 동기화.
- **`v2.9.1` 릴리스(patch)** — 태그 푸시 → run success, 5개 패키지 flatcontainer HTTP 206 확인. 게시 상태·README 표기 갱신.

## 2026-09-09 (9차)

- **형제 제안 P4 채택 — 운영 신호 노출** — ① `RpcListenHandle.ActiveConnectionCount`(수락된 peer 허브 수 — 포화·연결 상한 근사 지표), ② `HubBase.LastDisconnectReason`(끊김 전 null, `Disconnected` 핸들러 안에서 판독 — 이벤트 시그니처 불변 유지). 사유 전달은 `NotifyDisconnected` 2인자 오버로드(인터페이스는 C# DIM 기본 구현으로 기존 구현 호환)·`DRPCMessageHandler` 가 세션 이벤트에서 `e.Reason` 전달. `FlowControl`(수신 미처리 상한 단결)로 백프레셔 식별 가능. 단위 1건(FlowControl 관측)·E2E 1건(카운트 0→1→0). 테스트 106→108건.
- **형제 채택 — MessageProtocol 2.3.4** — 직렬화기 캐시 volatile 화(ARM 메모리 모델 정합)·동시 중복 등록 경쟁 수정·진입점 계약 테스트. Communication 2.3.1 재확인(변화 없음 유지).
- [[../03-Reference/Public-API|Public-API]] HubBase 표·RpcListenHandle 행, [[../00-AI/PENDING|PENDING]] P4 채택완료 처리, [[../00-AI/CONTEXT|CONTEXT]] 갱신.
- **`v2.9.0` 릴리스** — 태그 푸시 → run success, 5개 패키지 flatcontainer HTTP 206 확인. 게시 상태·README 표기 갱신.

## 2026-09-09 (8차)

- **`HubBase.SendErrorDetails` — Unhandled 오류 정보유출 방어 + 서버측 항상 Trace** — 식별된 마지막 영역 1/2 잔여 항목 처리. 기존: 구현 예외의 `ex.Message`(경로·내부 상태 포함 가능)가 원격 피어로 그대로 전송되는 반면 **서버 운영자에겐 아무 기록도 남지 않던 역전**. 이제 ① 노브(기본 true·기존 동작 유지 — 하위호환, false면 고정 문구 전송·인터넷 노출 엔드포인트 권장) ② 예외는 설정과 무관하게 항상 `Trace.TraceError`(콘솔 의존 금지 규약 준수). 단위 2건(기본 상세 전송·억제 시 미누출). E2E 기본 경로 단언("intentional failure") 유지 통과로 기본 동작 불변 실증. 테스트 104→106건.
- [[../03-Reference/Public-API|Public-API]] HubBase 표, [[../01-Overview/Feature-Spec|Feature-Spec]] F3, [[../00-AI/CONTEXT|CONTEXT]] 카운트 동기화.
- **`v2.8.0` 릴리스** — 태그 푸시 → run success, 5개 패키지 flatcontainer HTTP 206 확인. 게시 상태·README 표기 갱신.

## 2026-09-09 (7차)

- **형제 제안 노트 소비 + P3 채택 — `CreateRudpSession` 큐 옵션 통과** — DS_Communication `Proposals-Upstream.md`(신규) 확인: P1(TCP TLS·보류 질문으로 PENDING 등록), P2(CRC32c·v2.5.0 채택완료), P3(타임아웃 정책 통일 — ConnectTimeout 은 v2.2.0 완료, **FrameTimeout·MaxFrameLength 등 `MessageQueueOptions` 를 `CreateRudpSession` 선택 매개변수로 노출**), P4(운영 신호·후보 등록). E2E — 64바이트 상한 세션에서 소형 프레임 왕복 정상·초과 페이로드 송신 격리(2초 이내 실패)로 배관 실증. 테스트 103→104건.
- **형제 태그 확인 — 버전 유지 결정**: Communication 2.3.1(테스트·문서·제안노트), MessageProtocol 2.3.3(생성기 리팩터·golden 검증) 은 기능 차이 없음 → 패키지 버전 유지(2.3.0/2.3.2). FrameTimeout 기본값(30초·첫 바이트 후 마감 — 완전 유휴 미적용) 확인으로 잠재 유휴 단절 결함 부재도 확인.
- [[../03-Reference/Public-API|Public-API]] 팩토리 표, [[../00-AI/CONTEXT|CONTEXT]] 카운트, [[../00-AI/PENDING|PENDING]] P1/P4 등록.
- **`v2.7.0` 릴리스** — 태그 푸시 → run success, 5개 패키지 flatcontainer HTTP 206 확인. 게시 상태·README 표기 갱신.

## 2026-09-08 (6차)

- **`HubBase.AuthorizeRequestAsync` RPC 호출 권한 검증 훅** — 스펙 개선 영역 1(보안 「RPC 호출 권한 검증」) 처리. `protected virtual Task<bool>`(기본 전부 허용 — 하위호환), 서버 허브 override 로 메서드별 권한 검사(예: 관리자 전용 프로시저). 거부 시 non-one-way 는 신규 오류 코드 `RpcErrorCode.PermissionDenied`(6) 반환, one-way 는 폐기. **등록표 조회 전 판정** — 거부된 MethodId 의 존재 여부도 노출하지 않음. 단위 4건(기본 허용·거부 시 오류+미실행·one-way 조용한 폐기·훅 인자 검증).
- **형제 3차 채택 — Communication 2.3.0·MessageProtocol 2.3.2** — Communication: 파이프라인 검증 통일·**기본 공개 접속 키로 리슨 시작 시 경고**(DRPC null-키 리스너에 즉시 적용), MessageProtocol: 역직렬화 진입 와이어 헤더-MessageId 검증·컨텍스트 사전 사전크기 성능개선. 채택 중 NuGet 유입 지연(NU1102) 관측 — http-cache 클리어로 해소(약 1분 지연). 테스트 99→103건 통과.
- [[../03-Reference/Public-API|Public-API]] 오류 코드 표·HubBase 훅, [[../01-Overview/Feature-Spec|Feature-Spec]] F2·F3·상태, [[../00-AI/CONTEXT|CONTEXT]] 동기화.

## 2026-09-08 (5차)

- **형제 스택 2차 채택 — Communication 2.2.1·MessageProtocol 2.3.1** — Communication 2.1.0(TCP TLS — DRPC 미사용) 건너뙄고 2.2.0 **RUDP CRC32c 패킷 무결성 레이어**(옵트인, 프로토콜 처리 전 위반 패킷 폐기 — IPv4 UDP 체크섬 비활성 우회 방어) + 2.2.1 프레이밍 버퍼 압축 개선, MessageProtocol 2.3.1(PooledBuffer 이중 반납 수정·생성기 파싱 강화) 채택.
- **`RpcEndpointOptions` + `ConnectWithOptionsAsync`/`ListenWithOptionsAsync`** — 전송 옵션 일괄 지정 묶음 타입(`ConnectionKey`·`ConnectTimeoutMs`·`MaxConnections`·`EnableCrc32c`, `ToTransportOptions()`). 기존 매개변수 오버로드에 `string?` 와 같은 위치 null-리터럴 모호성(CS0121·런타임 미스바인딩)을 만들지 않도록 **별명 메서드**로 추가 — 기존 호출 전부 무영향. CRC32c 는 양단 일치 필수(와이어 비호환)·검출 전용 문서화.
- E2E — 양단 CRC32c 왕복 정상 + 미스매치(끄고 접속) 연결 수립 불가 확인, 단위 4건(매핑·기본값·음수 거부). 테스트 94→99건 통과.
- [[../03-Reference/Public-API|Public-API]] 헬퍼 표·신규 타입, [[../01-Overview/Feature-Spec|Feature-Spec]]·[[../00-AI/CONTEXT|CONTEXT]] 상태 동기화.
- **`v2.5.0` 릴리스** — 태그 푸시 → run 34152401923 success, 5개 패키지 flatcontainer HTTP 206 확인. 게시 상태·README 표기 갱신.

## 2026-09-08 (4차)

- **왕복 RPC 호출자 취소 지원** — 스펙 개선 영역 2(정확성 「호출 타임아웃·취소 누수」) 처리. `HubBase.RequestRPC` 가 선택 `CancellationToken` 수용(사전 취소 → 미송신·`OperationCanceledException`, 대기 중 취소 → 즉시 취소 완료·슬롯 반납·늦은 응답 무시, 송신된 요청 회수 안 함). 생성 스텁(일반·제네릭) 왕복 호출 전부 맨 끝 선택 토큰 매개변수 획득(매개변수 없는 스텁 포함, 무득수 앞 쉼표 없음), OneWay 는 대기 부재로 제외. 기존 호출 전부 소스 호환(선택 매개변수). 단위 — 사전 취소 미송신·취소 슬롯 반납(MaxPendingCalls 상한 1에서 재수용)·늦은 응답 무시, 생성기 — 스텁 서명 ct 핀 3건·one-way 무토큰 핀. 테스트 91→94건 통과.
- [[../03-Reference/Public-API|Public-API]] 스텁 예시, [[../01-Overview/Feature-Spec|Feature-Spec]] F2(타임아웃→타임아웃·취소)·F5 갱신.
- **`v2.4.0` 릴리스** — 태그 푸시 → run 34151310315 success, 5개 패키지 flatcontainer HTTP 206 확인. 게시 상태·README 표기 갱신.

## 2026-09-08 (3차)

- **`RpcHost.ListenAsync` `maxConnections` 오버로드** — 스펙 개선 영역 1(보안·리소스 고갈 「대량 호출·연결 고갈」) 처리. 동시 수락 연결 수 상한을 DRPC 리슨 경로에 노출(Communication 2.0.1 `RudpTransportOptions.MaxConnections` 채택 완결 — ConnectTimeout 에 이은 두 번째). 상한 도달 시 초과 접속은 즉시 거부되고 수락은 계속(연결 고갈 공격 방어), 0(기본)=무제한·동작 불변, 음수 거부. `HubSessionFactory.CreateTransportOptions` 세 번째 선택 매개변수 추가. E2E — 상한 1에서 첫 클라 정상 동작·초과 접속 즉시 거부 + 음수 거부, 팩토리 단위 4건. 테스트 87→91건 통과.
- [[../03-Reference/Public-API|Public-API]] 헬퍼 표, [[../01-Overview/Feature-Spec|Feature-Spec]] F7 갱신.
- **`v2.3.0` 릴리스** — 태그 푸시 → run 34150180755 success. 누적 단위: `MaxPendingCalls`(2차) + `maxConnections` 오버로드(3차) — 리소스 고갈 방어 3종 세트. 게시 상태·README 표기 갱신.

## 2026-09-08 (2차)

- **`HubBase.MaxPendingCalls` — outgoing 대기 테이블 상한** — 스펙 개선 영역 1(보안·리소스 고갈 「대기 호출 적체」) 처리. 응답 불능 피어에 대해 호출자가 무한정 쌓는 대기 CallId(메모리 고갈 표면)를 상한으로 끊는다. 기본 0(무제한·동작 불변), 도달 시 새 호출은 대기 없이 즉시 `InvalidOperationException`(fail-fast), 슬롯 해제(응답·오류·타임아웃·끊김) 후 재시도 가능, 음수 거부. 검사·등록 경쟁의 순간적 초과는 근사 강제로 문서화. 단위 테스트 3건(상한 fail-fast·슬롯 해제 재시도·기본 무제한·음수 거부). 테스트 84→87건 통과.
- **PENDING 해소·정리** — v2.2.0 nupkg blob 5개 패키지 전부 확인(예전 404는 URL 형식 오류 — `{id}.{version}.nupkg` 로 206). LSP 캐시 아티팩트 진단 7건 `lens_diagnostic_mark` false-positive 처리, [[../00-AI/PENDING|PENDING]] 항목 정리.
- [[../03-Reference/Public-API|Public-API]] HubBase 멤버 표, [[../01-Overview/Feature-Spec|Feature-Spec]] F2 outgoing·수용 기준 갱신.

## 2026-09-08

- **형제 스택 채택 — Communication 2.0.1·MessageProtocol 2.3.0** — 하위 신기능 채택 절차(스펙 § 하위 프로젝트 채택) 최초 실행. `CommunicationPackageVersion` 2.0.0→2.0.1(RUDP 메시지 채널 흐름제어 실패폐쇄·MaxFrameLength 수신 적용·peer id 재사용 채널 오염 수정·폴링 오류 추적 스로틀·`ConnectTimeout` 신설), `MessageProtocolPackageVersion` 2.1.0→2.3.0(공유 참조 동일성·중복 (MessageId, ClassId) 컴파일 타임 거부·백레퍼런스 가이드 예외·등록 순서 검증).
- **`RpcClient.ConnectAsync` 연결 타임아웃 오버로드** — 신설 `connectTimeoutMs` 로 침묵 호스트(패킷 블랙홄) 연결 실패를 상한 이내로 확정. 기존 시그니처는 그대로(기본값 유지·하위호환), `HubSessionFactory.CreateTransportOptions` 도 `connectTimeoutMs` 선택 매개변수 추가(0=미설정, 음수 거부). E2E 회귀 — 침묵 포트 300ms 상한 실패(3초 미만 완료) + 팩토리 계약 단위 5건.
- **E2E 포트 할당 임시 포트 전환** — 고정 시드(9600+7n)가 Windows 예약 포트 범위·선행 실행 잔여 리스너와 충돌해 "RUDP 리스너 바인딩 실패" 플레이크(9607·9621·9705 관측) — OS 배정 임시 포트(UdpClient(0) 확보)로 교체. 테스트 77→84건 통과.
- [[../00-AI/CONTEXT|CONTEXT]]·[[../01-Overview/Feature-Spec|Feature-Spec]] 상태·버전 동기화, [[../03-Reference/Public-API|Public-API]] 헬퍼 표 갱신.
- **`v2.2.0` 릴리스** — 태그 푸시 → run 34148443218 success, 5개 패키지 flatcontainer 인덱스 2.2.0 등재 확인. 게시 상태·README 버전 표기 갱신, [[../00-AI/PENDING|PENDING]] 신규(LSP 캐시 아티팩트·nupkg blob 유입 지연 관측).

## 2026-09-07

- **`v2.1.0` 릴리스 · NuGet 게시**: `Source/Directory.Build.props` `<Version>` 2.1.0 → 태그 `v2.1.0` 푸시 →
  run 34136624883 success, `DRPC.{Attribute,Shared,Client,Server,CodeGenerator}` 2.1.0 flatcontainer 등록·nupkg HTTP 200 확인.
  README(기능 목록에 제네릭 프로시저·패키지 버전·테스트 수 77), `CONTEXT`(릴리스 상태), `Feature-Spec`(게시 상태 2.1.0 절),
  `Public-API`(버전 표기 2.1.0) 갱신.

- **F12 제네릭 프로시저 구현** — `[GenericProcedure(params Type[]) / (int slot, params Type[])]` 속성 신규(DRPC.Attribute, AllowMultiple). 4가지 형태 지원: 반환 전용 `T Proc<T>()`·매개변수 `void Proc<T>(T v)`·복합 `T1 Proc<T1,T2,T3>(T2,T3)`(데카르트 곱, 64구성 상한)·`[GenericMessage]` 파라미터 `void Proc<T>(Package<T>)`(미선언 슬롯은 메시지 구성 선언에서 상속). 호출은 일반 프로시저와 동일(`hub.XxxAsync(42)` 추론 / `hub.XxxAsync<int>()` 명시), 서버 구현은 `Task<T> Xxx_Implementation<T>(...)` partial. 와이어: 페이로드 첫 4바이트 구성 인덱스(슬롯 0이 가장 느린 오도미터) — 포맷·HubBase 불변. 진단: DRPCGEN007(슬롯 미선언)·008(호출 지점 미선언 타입 인자 — 미해결 `{Method}Async` 호출 구조적 탐지, 추론 불가 슬롯은 런타임 백스톱에 위임)·009(무효 선언·[GenericMessage] 슬롯의 비-ID-헤더 타입·타입 파라미터 제약·상한). 런타임 백스톱: 스텁 `else` throw + 수신측 알 수 없는 구성 인덱스 → `RpcErrorCode.Unhandled`.
- 형제 의존 승격: `MessageProtocol` 2.0.0 → **2.1.0**(GenericMessage 포함 안정판, 형제 저장소 태그 `v2.1.0` 게시 후 핀). Communication 2.0.0 유지.
- 구현 중 발견·승격된 제약: MessageProtocol 제네릭 구성은 T 멤버를 런타임 메시지 디스패치로 직렬화 → `[GenericMessage]` 슬롯 타입은 ID 헤더 메시지(Standalone/Group)여야 하고 NonId·프리미티브는 런타임 크래시 대신 DRPCGEN009 로 컴파일 타임 거부.
- 테스트 58→77(CodeGenerator 제네릭 18케이스 포함 36·E2E 루프백 5케이스 추가 22·Shared 19). Sandbox 데모에 4형태 호출 추가(GetConfig/Describe/Blend/Unwrap+GiftBox). `Feature-Spec` F12 절·F1·F5, `Public-API` 속성·스텁 서명·진단, `CONTEXT` 상태 갱신.

## 2026-09-05

- **F8 완료 · `v2.0.0` NuGet 게시**: 기존 `.github/workflows/nuget-publish.yml`(`v*` 트리거)에 태그를 붙여 푸시 →
  run 33979153588 success, `DRPC.{Attribute,Shared,Client,Server,CodeGenerator}` 2.0.0 이 등록·다운로드까지 확인.
  F8 을 "범위 밖/미구현"으로 적었던 문서(Feature-Spec·CONTEXT·Home·Known-Issues)를 실제에 맞게 정정하고,
  NuGet 유입 지연·`NU5128` 정상 경고·워크플로 공백 실패 가드를 Known-Issues 에 추가.
- 재구축 F1–F7·F9·F11 구현 완료에 맞춰 문서 신규: `02-Architecture/Overview.md`(패키지 그래프·호출 흐름·페이로드 인코딩),
  `03-Reference/Public-API.md`(표면·NuGet 2.0.0 고정·오류 코드·진단·빌드 명령), `04-Guides/Getting-Started.md`,
  `06-Troubleshooting/Known-Issues.md`.
- `05-Decisions/0002-async-only-delivery-and-payload.md` 신규: Async 전용 스텁, DRPC 자체 `RpcDeliveryMode` + 매핑 경계,
  one-way = `CallId 0`, 메서드별 래퍼 타입 폐기(flat 페이로드). 4결정 기록.
- `01-Overview/Feature-Spec.md` 갱신: 위 결정을 F1·F3·F5·F6·F7·F8·F9·F11 에 반영, 구현 상태 절 추가(테스트 58개),
  오픈 이슈 1 해소로 "없음", 스테일했던 전송 열거형 명세 제거, `MethodReliableTypes` → `MethodDeliveryModes` 개칭 반영.
- `00-AI/CONTEXT.md` 현 상태 갱신(초기 스켈레톤 → 구현 완료, `-c Release` 사용 이유, 빌드·테스트·샌드박스 명령),
  `01-Overview/Home.md` MoC 확장.
- `06-Troubleshooting/Known-Issues.md` 에 함정 두 개 추가: `EmitCompilerGeneratedFiles` 전역 플래그가 참조 프로젝트 obj 에
  생성 코드를 덤프해 `CS0102`·`CS0111` 중복 정의 오류를 내는 문제(경험 기록)와, 새로 만든 프로젝트의 restore 전 LSP 가짜 오류.
- `Test/DRPC.E2E.Tests/GeneratedShapeTests.cs` 신규: 생성 산출물 형태를 리플렉션으로 검증 (Async 전용·접속 팩토리 서명·
  구현 후킹 배치) — 파일 grep 대신 어셈블리를 보아 테스트 횟수 53 → 58.

## 2026-08-31

- `05-Decisions/0001-hub-naming-and-version-2.md` 신규: Hub 명명 소유 주체 기준 정렬(`ClientHub`/`ServerHub`) + `2.0.0` 출발 결정.
- `01-Overview/Feature-Spec.md` 갱신: 명명·버전 결정 반영, sync Outgoing은 오픈 이슈로 보류.
- `01-Overview/Feature-Spec.md` 신규: 레거시 패리티 기반 재구축 기능 명세(F1–F11, 재구축 결정, 오픈 이슈).
- `01-Overview/Home.md` 신규: 사람용 진입점(스텁).
- `00-AI/CONTEXT.md`, `00-AI/CONVENTIONS.md` 신규: 에이전트 진입점·작성 규약(레거시 승계).

## 2026-09-09

- `03-Reference/Production-Readiness-Review.md` 신규: v2.10.0 상용 투입 평가(조건부 가능 — 인증/상한/버전 고정/관측성 4대 전제).
- **F14 구현 — 구현 전 검증 게이트**: `[RemoteProcedure(Validation = true)]` 옵트인 시 디스패치가
  `{Name}_Implementation` 앞에서 `partial Task<bool> {Name}_Validate(매개변수 동일)` 를 기다려 true 여야만 구현 호출.
  false 는 신규 `DRPC.Shared.RpcValidationFailedException` → `RpcErrorCode.ValidationFailed`(7) 오류 응답
  (one-way 는 조용히 스킵). 미구현 시 컴파일 에러(fail-closed). 일반+제네릭(`RpcHubEmitter.Generic.cs` 구성별) 이미터 적용.
  코드 변경: `DRPC.Attribute`(속성)·`DRPC.Shared`(오류 코드 7·예외·`HubBase` catch 분기)·`DRPC.CodeGenerator`(메타데이터·이미터 게이트/선언).
- 테스트 7건 추가(생성기 4 + E2E 3) — 총 131개 통과. `Feature-Spec`(F14 신규·F5 Incoming 보강)·
  `Public-API`(Validation·TimeoutMs 누락 보강·오류 코드 7·_Validate 계약) 갱신.
- Sandbox 데모에 검증 게이트 예시 추가: `TransferGold(methodId 9, Validation = true)` — 계약·서버 허브 `_Validate`/`_Implementation`·
  클라이언트 통과/거부(`RpcFaultException` 코드 7 catch) 왕복 실측 확인. F9 데모 목록 갱신.
