---
project: DS_RPC
type: reference
status: stable
tags: [reference, performance, benchmark]
updated: 2026-11-10
---

# Performance — 핫패스 기준선

`Test/DRPC.Benchmarks`(BenchmarkDotNet) — 루프백 메모리 세션으로 **DRPC 런타임만** 측정(전송 스택 비용 제외). 실행:

```powershell
dotnet run -c Release --project Test/DRPC.Benchmarks -- --filter "*" --job short
```

## 기준선 상태

- **현재 기준선은 2026-11-11 측정(커밋 `394f63c`, net10.0, BenchmarkDotNet 기본 잡)이다.** 아래 표가 **회귀 판정 기준**이며, v2.9.1 표는 역사 기록으로 내려갔다.
- **측정 이후 제품 코드는 바뀌지 않았다** — `394f63c` 이후 커밋들은 벤치·문서·테스트 주석만 건드렸고 `git diff 426ed1c..HEAD -- Source/` 는 빈 출력이다. 따라서 이 표는 현재 HEAD 의 코드에도 그대로 유효하다.
- **CI 는 벤치를 돌리지 않는다**(시간·러너 노이즈). 할당 회귀는 `Test/DRPC.Shared.Tests/AllocationBudgetTests.cs` 의 xUnit 할당 예산 테스트가 CI 에서 잡는다. 게이트와 이 표의 수치가 다른 것은 **하네스가 달라서**다(게이트는 응답을 직접 주입해 스레드 로컬 카운터로 재고, 벤치는 실제 왕복 대기까지 포함한다 — 예: 왕복 벤치 392 B vs 게이트 352 B). 두 수치를 서로 맞추려 하지 말고, 같은 하네스 안에서의 변화만 회귀로 판정한다.

```powershell
dotnet run -c Release --project Test/DRPC.Benchmarks -- --filter "*HubBenchmarks*" "*GeneratedStubPayload*" "*CancelToken*"
```

## 기준선 (2026-11-11, `394f63c`, net10.0, 기본 잡)

13 benchmarks · Global total 241.91 s.

| 벤치마크 | 평균 | 할당/오퍼레이션 |
| ----------- | ------ | ----------------- |
| Outgoing roundtrip (loopback session) — `RequestRPC` 송신→루프백 응답→대기 완성 | **215.74 ns** | **392 B** |
| Outgoing roundtrip (pending cap 256) — 상한 판정 분기 포함 | 218.54 ns | 392 B |
| Incoming dispatch — 수신 요청→구현→응답 송신 | **88.10 ns** | **104 B** |
| One-way send (CallId 0) — `SendRPC` | **19.52 ns** | **32 B** |
| Converter serialize (RPC request) — MessageProtocol 직렬화+`IBufferWriter` 단일 복사 | 113.95 ns | 344 B |
| Roundtrip (cancel token: none) | 200.0 ns | 320 B |
| Roundtrip (cancel token: live, 취소 안 함) | 247.5 ns | 384 B |
| Generated stub payload → roundtrip, 3 B | 233.83 ns | 352 B |
| Generated stub payload → one-way, 3 B | 54.42 ns | 64 B |
| Generated stub payload → roundtrip, 1 KB | 411.24 ns | 1368 B |
| Generated stub payload → one-way, 1 KB | 197.39 ns | 1080 B |
| Generated stub payload → roundtrip, 100 KB (LOH) | 67.66 µs | 102775 B |
| Generated stub payload → one-way, 100 KB (LOH) | 65.82 µs | 102478 B |

역사 표와 **직접 비교하지 말 것**(잡·런타임·하네스가 다르다). 참고로 달라진 지점: 수신 디스패치 할당이 312 B → **104 B**(방화벽 래퍼·게이트 경로 정리 이후), `Converter serialize` 는 58 ns → 114 ns 로 **느려졌다** — 이번 측정은 기본 잡이고 역사 값은 ShortRun 이라 잡 차이가 섞여 있어 회귀로 단정하지 않으며, 정밀 비교가 필요하면 같은 날 두 커밋을 같은 잡으로 재측정해야 한다.

## 역사 기록 — v2.9.1 (2026-09-09, ShortRun, 회귀 판정에 쓰지 않음)

| 벤치마크 | 평균 | 할당/오퍼레이션 |
| ----------- | ------ | ----------------- |
| Outgoing roundtrip (loopback session) — `RequestRPC` 송신→루프백 응답→대기 완성 | ~222 ns | 384 B |
| Incoming dispatch — 수신 요청→구현→응답 송신 | ~109 ns | 312 B |
| One-way send (CallId 0) — `SendRPC` | ~21 ns | 32 B |
| Converter serialize (RPC request) — MessageProtocol 직렬화+IBufferWriter 단일 복사 | ~58 ns | 344 B |

## 할당 예산 게이트 (CI, 시간이 아니라 바이트)

`AllocationBudgetTests` 는 워밍업 100회 → `GC.GetAllocatedBytesForCurrentThread()` 기준 100회 실행 → 호출당 바이트로 나눠 상한을 단언한다. 측정 구간이 **한 스레드에서 동기 완료**(fake session 이 `Task.CompletedTask`/즉시 응답)되므로 스레드 로컬 카운터가 온전히 그 호출을 센다 — continuation 이 다른 스레드로 가면 측정이 무의미해지므로 대상 경로는 이 조건을 만족하는 것만 넣었다. 실측값은 테스트 출력(`ITestOutputHelper`)에 남는다.

| 대상 경로 | 상한(예산) | 근거 |
| --------- | ---------- | ---- |
| one-way `SendRPC`(CallId 0) | 48 B | 실측 32 B + 50% 여유 |
| `RequestRPC` + 응답 주입(왕복) | 528 B | 실측 352 B + 50% 여유 |
| 취소 토큰 왕복 | 624 B | 실측 416 B + 50% 여유(토큰 등록이 왕복 대비 +64 B) |
| 수신 디스패치(`OnReceiveRPCRequestMessage` → 구현 → 응답 송신) | 160 B | 실측 104 B + 50% 여유 — 기본 상한(32)으로 세마포어 `WaitAsync(0)`이 항상 실행되는 상태에서도 동일(할당 0) |
| `MaxPendingCalls = 256` 왕복(상한 미달 판정 분기) | 528 B | 실측 352 B + 50% 여유(상한 판정은 `Interlocked` 읽기·비교라 왕복과 동일) |

상한은 2026-11-10 로컬 실측값(net10.0, 루프백 fake session)에 50% 여유를 둔 것이다 — 경로가 2배가 되는 회귀는 잡고, 런타임 쪽 상수 변화로는 깨지지 않는 선. 실측값은 각 테스트가 `ITestOutputHelper` 로 출력하므로 상한을 다시 유도할 수 있다.

수신 디스패치는 `OnReceiveRPCRequestMessage` → `ProcessRequestAsync`(방화벽+디스패치 한 메서드) → 구현 → 응답 송신의 모든 `await` 가 완료된 태스크(권한 기본 허용·`Task.FromResult` 구현·`Task.CompletedTask` fake session)를 만나므로 호출 스레드에서 동기 완료된다 — 이 조건이 성립하지 않는 경로(실제 전송 스택·비동기 구현·타임아웃 스캔)는 게이트에 넣지 않았다.

## 벤치 항목 (`Test/DRPC.Benchmarks/HubBenchmarks.cs`)

- `Outgoing roundtrip (loopback session)` — `RequestRPC` 송신→루프백 응답→대기 완성
- `Outgoing roundtrip (pending cap 256)` — `MaxPendingCalls = 256` 경로(상한 판정 비용)
- `Incoming dispatch (request→impl→response)` — 수신 요청→구현→응답 송신(측정 구간에 하네스 할당 없음 — 응답 캡처 TCS·라우팅 델리게이트·수신 메시지는 `[GlobalSetup]` 필드)
- `One-way send (CallId 0)` — `SendRPC`
- `Converter serialize (RPC request)` — MessageProtocol 직렬화 + `IBufferWriter` 단일 복사
- `Generated stub payload path`(`GeneratedStubPayloadBenchmarks`) — 생성 스텁과 같은 방식(`MessageBufferWriter` 생성→쓰기→`ToArray` 1회 복사)으로 payload 를 **매 호출 새로 만들어** `RequestRPC`/`SendRPC` 하는 경로. payload 3 B·1 KB·100 KB(`[Params]`, 100 KB 는 LOH 경계 초과)
- `Cancel token roundtrip`(`CancelTokenRoundtripBenchmarks`) — 같은 루프백 왕복을 `CancellationToken.None` 과 실제 토큰(재사용 `CancellationTokenSource`, 취소 안 함)으로 비교(`[Params(false, true)]`) — 호출당 등록/해지 비용 분리

- **2026-11-29 (라운드 2)** — 계측·협상·수신자 필터 추가 후에도 할당 예산 게이트는 그대로 통과한다(one-way 48 B·roundtrip 528 B·cancellable roundtrip 624 B·수신 디스패치 160 B·pending 상한 528 B). 리스너가 없으면 계측 지점은 `Meter.Enabled`/`ActivitySource.HasListeners()` 검사뿐이고, hello 는 **`EnableFeatureNegotiation` 옵트인 시** 연결당 1회(기본값에서는 0회 — `SendHello` 의 첫 검사가 옵션이다), 수신자 필터는 one-way 송신마다 delegate 1회(설정했을 때만)다. 취소·예산 경로도 `AsyncLocal` 쓰기를 `CallContext = true` 허브로 한정해 기본 핫패스 할당을 늘리지 않았다.

## 읽는 법

- 역사 기준선의 왕복 384B = 요청/응답 메시지 객체 2 + TCS + 등록 해지 등 런타임 필수 할당. 10차(v2.9.1)의 중간 배열 제거 전에는 변환기 경로가 여기에 +배열 1건이었음.
- 현재 기준선은 **BenchmarkDotNet 기본 잡**이다(ShortRun 아님). 정밀 A/B 비교를 할 때는 두 커밋을 **같은 잡**으로 연속 측정해야 한다 — 잡이 다르면 ns 차이는 회귀가 아니다.
- 영역 3(성능) 개선은 이 기준선 대비 유의미한 개선이 있을 때만 수행 — 근거 없는 최적화 금지(스펙 원칙).

## 변경 이력

- 2026-11-29 **CI 게이트 실패(805 B) 해소 — 수신 상태머신 박스 216 B → 168 B, 일방 요청은 등록하지 않는다.** `DRPC.Shared.Tests` CI 가 `AllocationBudgetTests.IncomingDispatchOfSuspendingImplementation_StaysWithinAllocationBudget` 에서 `805 B / 예산 780 B` 로 붉어졌다. 원인은 예산이 아니라 **라운드 3 이 박스에 얹은 필드**였다 — 계측 로컬 7개(F01)·`callState`(F02)·`cancelled`·try/finally wrap 이 누적되어 디스패치 상태머신 박스가 2026-11-11 병합 시점 128 B 에서 **216 B/24필드**로 커졌다. 수정 전 트리에서 같은 테스트를 5회 격리 실행하면 772·763·714·**785(실제 실패)**·766 B — 게이트에 여유가 없다(런 간 ±80 B, 계층·JIT 워밍업 문맥 의존).

  | 측정 | 수정 전 | 수정 후 | 비고 |
  | --- | ---: | ---: | --- |
  | 상태머신 박스(`<ProcessRequestAsync>d__119`) | 216 B / 24필드 | **168 B / 16필드** | −48 B, 필드 목록으로 확인 |
  | 게이트 테스트, 격리 5회 중앙값 | 766 B | **687 B** | 최악 712 B (예산 대비 8.7 % 여유) |
  | 게이트 테스트, `--filter AllocationBudget` 3회 중앙값 | 750 B | **689 B** | 최악 710 B (9.0 % 여유) |
  | 임시 프로브(일방 디스패치 5000콜 평균) | 746.7 B | **703.9 B** | −42.8 B |

  - 일방 요청(`CallId == 0`)은 **등록 자체를 건너뛴다** — `CallState`·`CancellationTokenSource`·`_inFlightCalls` 삽입 없음(응답 채널도, id 0 을 지목하는 피어 취소도 존재하지 않는다). 강제 지점은 `BeginInboundCall` 한 곳(`CallId == 0` → null)과 V2 수신 경계(`cancellable: message.CallId != 0`). 핸들러 실행·예외 격리·계측·동시성 슬롯은 그대로다.
  - 계측 7필드는 **수집기가 붙었을 때만** 할당되는 `InboundCallMetrics` 객체 하나로 옮겼다(`RpcMetrics.AnyListener` 가드). 붙지 않은 경로는 참조 1개만 낸다 — "기본 상태가 무할당"이 이 게이트의 전제다. 이름 해석(`MethodNameOf`)도 같은 가드 **안**에서만 한다(밖에서 하면 등록 이름표 없는 허브에서 `"#id"` 문자열이 매 요청 할당된다 — 구현 중 실측으로 잡은 자체 회귀).
  - `cancelled` 로컬은 `when (callState is { Source.IsCancellationRequested: true })` 패턴 + `Volatile.Read(RemoteCancelled)` 로, `mode` 로컬은 성공·만료 경로에서 한 번 재계산(`table` 스냅샷이라 결과 동일)으로 대체해 두 박스 필드를 지웠다.
  - **계약 변화 1건** — 일방 호출의 핸들러 토큰은 이제 `CancellationToken.None` 이다(등록이 없으므로 세션 끊김이 취소할 대상도 없다). 원격 cancel 은 id 0 을 지목할 수 없고, 끊김은 `hub.IsDisconnected`/`Disconnected` 로 관찰한다. 만료 데드라인으로 인한 drop 은 `CallState.Expired` 대신 봉투 재판독으로 유지했다.
  - 회귀 고정: `InboundCallLifecycleTests.One_way_request_runs_its_handler_without_registering_an_in_flight_call`·`Cancellable_envelope_for_call_id_zero_registers_nothing`(둘 다 되돌림 프로브에서 `Expected: 0 / Actual: 1`), `One_way_request_past_its_deadline_never_runs_the_handler`(되돌림 프로브 실패 확인).
  - 남겨 둔 것: `<>u__2`/`<>u__3` awaiter 슬롯 병합(−16 B, `await (Task)` + `.Result` 꼼수)과 call-context `try/finally` wrap 필드(12 B, AsyncLocal 해제 스레드가 바뀜). 780 B 안에서 여유가 확보된 이상 가독성·동작 위험을 사지 않는다.

- 2026-11-11 **기준선 재측정 완료**(v2.9.1 역사 표 → `394f63c` 실측 기준선). 남아 있던 "기준선 ns 재측정은 별도 작업" 두 건을 이 커밋이 해소한다. 벤치 2종 추가 — `TimeoutScanBenchmarks`(1 Hz 스캔 본문과 허브당 타이머 wakeup 분리)와 `FirewallWrapperBenchmarks`(동기 완료 vs await 구현의 요청당 할당). 결과: 스캔 1k 3.536 µs·5k 17.827 µs·할당 0 B, wakeup 20.31 µs/허브/초(1k), 방화벽 래퍼는 두 구현 모두 104 B → **전역 스캐너 전환 보류**([[../05-Decisions/0006-timeout-scan-per-hub-timer|ADR-0006]]), **래퍼 병합 불필요**.
  (그 "둘 다 104 B"는 **중단이 없는** 구현 두 가지로 잰 값이다 — 아래 2026-11-11 후속 항목이 진짜 중단 경로를 재서 정정했다.)

- 2026-11-11 **수신 방화벽 래퍼의 async 경로 실측 → 두 메서드 병합**(−119 B/요청). `FirewallWrapperBenchmarks` 에 **실제로 중단되는** 세 번째 구현(`await Task.Yield()`)을 추가해, 기존 표가 보지 못하던 경로를 쟀다. 상태머신이 힙에 남는 조건은 "await 하는 구현"이 아니라 "await 가 **완료되지 않은** 구현"이다 — `await Task.CompletedTask` 는 인라인 재개라 박싱이 없다.

  | 등록 구현 | 병합 전 | 병합 후 | 비고 |
  | --- | ---: | ---: | --- |
  | `Task.FromResult` (동기 완료) | 104 B | **104 B** | 무변화 |
  | `async` + `await Task.CompletedTask` (완료된 await) | 104 B | **104 B** | 무변화 |
  | `async` + `await Task.Yield()` (**실제 중단**) | 438 B | **319 B** | **−119 B (−27 %)** |

  - **정적 검산**(컴파일러 생성 상태머신 크기, `Unsafe.SizeOf` + 박스 정렬): 수신 경로의 박싱은 병합 전 **192 B**(래퍼 48 B 구조체→64 B 박스 + 디스패치 112 B→128 B 박스), 병합 후 **128 B**(디스패치 박스 하나) → 박스만 **−64 B**. 나머지 ≈55 B 는 별도 `Task` 를 await 할 때 그 task 에 등록되는 continuation 레코드로, 박스 계산에는 잡히지 않는다. *(128 B 는 그 시점의 값이다 — 이후 라운드 3 이 계측·`CallState`·id 검증 필드를 더해 216 B 가 되었고, 2026-11-29 항목이 168 B 로 줄였다.)*
  - 결정: **병합한다**(목표의 "유의미하면 병합" 조건 충족). 방화벽은 사라지지 않는다 — 인라인된 본문 전체를 감싸는 **바깥 catch** 로 남아 있고(모든 탈출 예외 → `Trace.TraceError`), 게이트 획득·해제도 같은 `finally` 안에 있다. 무중단 경로는 104 B 그대로라 핫패스 비용 변화는 0.
  - 게이트: `AllocationBudgetTests.IncomingDispatchOfSuspendingImplementation_StaysWithinAllocationBudget`(중단 경로 요청당 할당 ≤ 780 B) + `HubBaseTests.Incoming_SuspendingImplementationThrows_SendsUnhandledError_AndHubKeepsServing`(중단 후 예외가 응답으로 나가고 슬롯이 반납되는지).
  - **게이트는 병합 자체를 잰다** — 게이트 경로를 **one-way** 요청으로 바꿔 응답 생성을 측정 창에서 제거하고 두 트리를 원문 로그로 남겼다(`artifacts/production-audit/suspending-dispatch-{before,after}.log`, 병합 전 트리는 `git show 47ab8ba^:Source/DRPC.Shared/Network/HubBase.cs` 로 복원). **각 6회, 모든 런에서 테스트가 실제 로드한 DLL 의 심볼을 확인**한 값: 병합 후 **667–720 B** / 병합 전 **811–829 B**. 예산 780 B 는 두 구간 사이(최악 병합 런 위 60 B, 최저 병합 전 런 아래 31 B)이며, 검증 실행에서 **병합 전 트리 832 B → 실패 / 병합 후 708 B → 통과**를 확인했다.
  - **측정 프로토콜 주의** — `dotnet build Source/DRPC.Shared` 는 그 프로젝트의 bin 만 갱신한다. 이어서 `--no-build` 로 테스트를 돌리면 테스트 출력 폴더의 **이전 트리 DLL** 을 재게 되며, 조사 중기 "구간이 겹친다"는 오독이 여기서 나왔다(철회). 재측정에는 테스트 프로젝트 전체 빌드가 필요하고, 위 로그는 런마다 `Test/DRPC.Shared.Tests/bin/Release/net10.0/DRPC.Shared.dll` 의 심볼 수(0=병합)를 함께 남긴다.

- 2026-11-10 `IncomingDispatch` 벤치의 하네스 할당을 측정 구간 밖으로 이동(TCS·라우팅 델리게이트·수신 메시지를 `[GlobalSetup]` 필드로, 전용 세션·허브 사용 — 수신 벤치가 재는 것은 디스패치 경로뿐) + 할당 게이트에 수신 디스패치·`MaxPendingCalls` 상한 판정 2경로 추가(상한은 2026-11-10 실측 104 B·424 B + 50% 여유).
- 2026-11-10 할당 예산 CI 게이트 신설(one-way·왕복·취소 토큰 3경로, `AllocationBudgetTests`) + 벤치 확장(생성 스텁 payload 3종·취소 토큰). 기준선 재측정은 별도 작업.
- 2026-11-10 발신 상한 판정 O(n)(ConcurrentDictionary 전체 순회) → 근사 카운터(`Interlocked`) — 왕복 할당은 동일하게 실측 424 B(상한 판정 분기 포함), 기준선 ns 재측정은 별도 작업.
- 2026-09-09 최초 기준선 확정(v2.9.1, 10차 핫패스 최적화 직후).
