---
project: DS_RPC
type: reference
status: stable
tags: [reference, observability, metrics, opentelemetry]
updated: 2026-11-29
---

# Observability — DRPC 계측 이름표

`Source/DRPC.Shared/Observability/RpcMetrics.cs` 가 `Meter("DRPC")` 와 `ActivitySource("DRPC")` 를 **각각 하나씩** 만든다.
리스너가 없으면 계측 지점은 `Meter.Enabled` / `ActivitySource.HasListeners()` 검사만 하고 끝나므로 비용은 사실상 0이다.
OpenTelemetry 등 어떤 수집기든 이름만 구독하면 된다.

## 카운터·히스토그램

| 계측 | 계기 종류 | 단위 | 태그 | 의미 |
| --- | --- | --- | --- | --- |
| `rpc.calls.started` | Counter | 건 | `hub` | 수신 호출 디스패치 시작(거절 전 단계 통과) |
| `rpc.calls.completed` | Counter | 건 | `hub`, `status` | 종료. `status` = `ok`·`cancelled`·`error` |
| `rpc.calls.failed` | Counter | 건 | `hub`, `code` | 실패. `code` = `RpcErrorCode` 값(십진 문자열) 또는 `send_failed`(응답을 전송 계층에 쓰지 못한 로컬 실패 — 와이어 코드가 없다)·`resend_failed`(F08 재개 재전송 실패 — 와이어 코드가 없다) |
| `rpc.requests.dropped` | Counter | 건 | `reason` | 디스패치 전 거절·폐기 |
| `rpc.call.duration` | Histogram | ms | `hub`, `method` | 수신 호출 처리 시간(시작~응답 결정) |
| `rpc.calls.active` | UpDownCounter | 건 | `hub` | 진행 중 수신 호출(+1 시작 / -1 종료) |
| `rpc.connections.active` | UpDownCounter | 건 | `endpoint` | 살아있는 연결. 서버는 `*:<port>`(리스너는 자기 호스트를 모른다), 클라이언트는 실제 접속 `host:port`. 재개(F08)를 쓴 허브는 **상태 전이**로 이동한다(재개 성공 +1·포기 −1) |
| `rpc.peer.contract_mismatch` | Counter | 건 | — | hello 버전·해시 불일치(R2-F04). 호출은 계속 허용된다 |

응답을 피어에게 전달하지 못한 경우(전송 예외)는 `rpc.calls.failed{code=send_failed}` 와 `rpc.calls.completed{status=error}` 가 함께 남는다 — 호출은 실패했고 그 실패가 성공으로 중복 기록되지 않는다.

`rpc.requests.dropped` 의 `reason` 값: `draining`(그레이스풀 종료), `table_not_ready`(등록표 게시 전), `overloaded`(`MaxConcurrentIncoming` 초과·슬롯 고갈), `unauthorized`(`AuthorizeRequestAsync` 거부), `unknown_method`(등록되지 않은 MethodId), `deadline_expired`(도착 시점에 예산 소진), `receiver_filter`(수신자 필터가 거절), `receiver_filter_error`(필터가 예외), `identity_unverified`(F06 — 신원 검증이 필수인데 이 세션의 신원이 아직 없거나 거부됨).

### 수집기 부착 시점과 부분 수집기

한 호출의 꼬리 계기는 **호출 시작 시점의 수집기 상태로 게이트**된다 — `InboundCallMetrics.TryBegin` 이 `RpcMetrics.Enabled`(시작 카운터)와 `ActiveGaugeEnabled` 를 스냅샷하고 `Report` 가 그 값만 본다. 따라서:

- **Activity(`ActivitySource`)만 듣는 수집기는 계기값을 하나도 만들지 않는다.** `TryBegin` 은 `AnyListener`(둘 중 하나)로 상태를 잡으므로, 트레이스 수집기만 붙은 경우에도 호출 1건짜리 인스턴스는 생기지만 계기 보고는 스냅샷(false)으로 막힌다.
- **호출 도중 붙은 메트릭 수집기는 시작을 못 본 호출의 꼬리를 받지 않는다** — 완료·실패·가동시간 규모 duration·음수 `rpc.calls.active` 가 없다.
- **계측기 수명 내내 붙어 있는 수집기는 항상 시작·종료 짝을 본다.** 단, 호출 도중 **수집기를 해제**하면(예: `MeterListener.Dispose`) 그 수집기는 이미 이벤트를 받지 않으므로 짝을 맞출 수 없다 — 이 경우 꼬리는 스냅샷대로 방출되므로, 그 사이 새로 붙은 수집기는 `rpc.calls.active` 의 `-1` 만 볼 수 있다. 이는 계기 계층에서 구분할 수 없는 경계이며, 판별 불가능한 상황을 없애려면 수집기를 호출 수명보다 길게 유지한다.
- **일부 계기만 듣는 수집기**(대시보드의 계기별 그래프)는 자기 계기만 받는다. `rpc.calls.completed`·`rpc.call.duration`·`rpc.calls.failed` 는 `rpc.calls.started` 계열 스냅샷으로, `rpc.calls.active` 는 자기 계기 스냅샷으로 따로 게이트된다.

## 태그와 카디널리티 상한

- `hub` — 허브 **타입 단순명**(`GetType().Name`, 예: `GameServerHub`). 애플리케이션이 선언한 허브 타입 수가 곧 상한이다.
- `method` — 계약 **메서드명**(생성기가 게시한 이름표, 없으면 `#<methodId>`). 허브당 계약 메서드 수가 상한.
- `endpoint` — `host:port` 문자열. 접속한 서버 수(= 후보 목록 크기)가 상한이며, 실행 중 값이 바뀌지 않는다.
- **금지**: 매개변수 값·CallId·플레이어 id·경로처럼 매 호출 달라지는 문자열은 태그로 쓰지 않는다. 카디널리티가 무한히 늘어나 수집기에서 시계열이 폭발한다. 그런 값은 Activity 속성이나 로그로 보낸다.
- 태그 조합 상한은 대략 `허브 수 × (계약 메서드 수 + status/code/기본값)` 이다. 허브 100개·허브당 메서드 100개면 최악 10,000 계열이고, 실제로는 사용된 조합만 생성된다.

## Activity

수신 호출 1건 = Activity 1개(`ActivityKind.Server`, 표시 이름 `{HubType}.{MethodName}`). 태그는 `hub`·`method`, 종료 시 `ActivityStatusCode`(`Ok` 또는 `Error`)를 남긴다.
메시지에 부모 컨텍스트가 있으면 `ActivityContext` 를 링크로 붙인다(송신 측 계측이 없는 현재 버전에서는 대부분 `Activity.Current` 가 비어 있다).
핸들러 예외는 Activity 에 상태로 기록되고, 와이어 동작은 기존 오류 응답 경로 그대로다(동작 변경 없음).

## 구독 예시

```csharp
using var meterListener = new MeterListener
{
    InstrumentPublished = (instrument, listener) =>
    {
        if (instrument.Meter.Name == "DRPC")
        {
            listener.EnableMeasurementEvents(instrument);
        }
    }
};
meterListener.SetMeasurementEventCallback<long>((instrument, value, tags, state) =>
    Console.WriteLine($"{instrument.Name} {value} {string.Join(",", tags)}"));
meterListener.Start();
```

테스트에서 리스너를 붙이면 계측 대상 경로가 할당하게 되므로 [[../03-Reference/Performance|Performance]] 의 할당 예산 게이트와
같은 프로세스에서 돌리지 않는다(현 저장소는 `DisableParallelization = true` 컬렉션으로 분리한다).

## 관련

- [[../03-Reference/Public-API|Public-API]] · [[../03-Reference/Configuration|Configuration]] · [[../03-Reference/Performance|Performance]]
