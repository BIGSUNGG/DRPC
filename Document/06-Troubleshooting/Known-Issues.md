---
project: DS_RPC
type: troubleshoot
status: stable
tags: [troubleshooting, known-issues, build]
updated: 2026-11-11
---

# Known-Issues — 재구축 2.0.0

알려 한계·함정·재현 안 되는 것. 설계 근거는 [[../05-Decisions/0002-async-only-delivery-and-payload|ADR-0002]].

## 사용자 함정

### `[RemoteProcedure(0)]` 은 methodId 가 아니라 Unreliable

`RemoteProcedure` 의 첫 positional 인자는 `RpcDeliveryMode mode` 다. `0` 은 열거형 첫 값 `Unreliable` 로 해석된다.
methodId 만 지정하려면 **명명 인자**를 쓴다: `[RemoteProcedure(methodId: 3)]`.
생성기가 예전 DRPCGEN004 로 명시 methodId 를 권고했던 이유도 이 모호성 때문이었다(현재는 암시 MethodId 가
이름 해시로 안정 할당되고 DRPCGEN004 는 폐기 — 이 함정만 남아 있다).

### 계약 메서드에서 `Task`/`Task<T>` 를 쓰면 DRPCGEN003

계약은 plain 반환 타입(`int Add(int a, int b)`)으로 선언한다. 호출측 표면은 `{Method}Async`(반환 `Task<T>`),
구현측은 `{Method}_Implementation`(반환 `Task<T>`)으로 생성기가 만든다.

### 오버로드는 지원 안 됨

같은 계약 인터페이스 안에서 메서드명이 겹치면 DRPCGEN003. 수신 디스패치가 메서드명 기반으로 생성되기 때문이다.
이름을 다르게 쓰거나 별도 계약 인터페이스로 나눈다.

### 매개변수 타입 지경

지원: 프리미티브·`string`(null 포함)·`enum`·`T?`(프리미티브/enum)·`byte[]`·1차원 배열·`List<T>`·MessageProtocol 메시지 타입.
미지원: `ref/out`·**선언 없는 일반 C# 제네릭 메서드**·`Dictionary`/`IEnumerable<T>`(List 이외)·`Span`·`Span` 계열.
예외 — **제네릭 프로시저(F12)는 지원된다**: `[GenericProcedure(...)]`(메시지 파라미터는 해당 메시지의 `[GenericMessage]` 구성 선언)로
타입 파라미터 슬롯별 허용 타입을 **사전 선언**한 메서드에 한해 제네릭 계약이 동작한다(선언된 타입 인자만 —
미선언 타입 인자는 컴파일 `DRPCGEN008`·런타임 스텁 throw, `where` 제약 미지원은 `DRPCGEN009`).
즉 막히는 것은 "제네릭 자체"가 아니라 **선언 없는 제네릭 호출**이다([[../01-Overview/Feature-Spec|Feature-Spec]] F12).
`byte[]`·배열·`List<T>` 는 **non-null** 이어야 한다(null 이면 NRE). `string` 은 예외다: 계약이 `string`(비-nullable)이면
피어가 보낸 길이 접두사 `-1`(null)을 생성된 리더가 `string.Empty` 로 정규화하므로 구현도 호출자도 절대 null 을 받지 않는다.
**반환값도 같다** — `__ReadReturn_*` 은 호출자 쪽에서 피어가 만든 응답 바이트를 읽으므로 같은 피어 공급 값이고, 배열·`List<T>`·`T?`
분기의 원소도 같은 규칙을 따른다. null 을 구분해야 하면 계약을 `string?` 로 선언한다(그때만 null 이 그대로 전달된다 —
반환도 동일). DTO 안의 필드는 MessageProtocol 규칙을 그대로 따른다.

### `MaxConcurrentIncoming` 은 처리 중에 바꾸지 않는다

실행 중 변경하면 기존 세마포어가 풀려나가 상한이 지켜지지 않는다. 연결 직후·유휴 시에만 설정(허브 XML 문서에도 명시).
재설정과 수신이 겹친 요청은 **게이트를 건너뛰고 정상 응답한다** — 그 요청 한 건에는 새 상한이 적용되지 않으며
응답이 나가는 것이 우선이다(과거에는 게이트 Dispose 경합으로 응답 없이 hang, one-way 는 조용히 폐기).

## 동작상 알려진 한계

- **`RpcErrorCode.Timeout`/`Disconnected` 는 와이어로 전송되지 않는다.** 타임아웃은 호출 측 `TimeoutException`,
  끊김은 호출 측 `InvalidOperationException` 으로만 관찰된다(코드는 계약 안정성을 위해 정의만 유지).
- **응답 지연 시 만료 스캔은 1초 단위**다(허브 공용 타이머 1개). `RpcTimeout` 을 1초 미만으로 놓으면 실제 만료가 최대 1초 늦어진다.
- **수신 요청의 실행 순서는 보장하지 않는다.** 수신 디스패치는 fire-and-forget 이다 — 요청마다 독립 Task 가 시작되고
  (`HubBase.OnReceiveRPCRequestMessage` → `_ = ProcessRequestAsync(...)`, 처리 큐 없음), 전송이 `ReliableOrdered` 로 배달 순서를
  지켜도 핸들러가 `await` 하는 지점에서 두 건이 **인터리브 실행**되어 완료 순서가 뒤집힐 수 있다(전송 순서 ≠ 실행 순서).
  순차 실행·상호 배제가 필요하면 응용 계층에서 직접 직렬화한다(허브 내 단일 `SemaphoreSlim`, 소비자 1개 `Channel<T>` 등).
  `MaxConcurrentIncoming = 1` 은 실행을 한 번에 하나로 줄이지만 **초과분을 큐잉하지 않고** non-one-way 는 `Overloaded` 오류로
  거부하고 one-way 는 drop 하므로 큐 대체물이 아니다.
- **수신 슬롯은 핸들러 `await` 너머 유지된다 — 상한이 얇으면 중첩 호출이 재시도 가능한 `Overloaded` 로 즉시 거절된다.** `MaxConcurrentIncoming` 슬롯은
  권한 검사(`AuthorizeRequestAsync`)부터 `_Implementation` 이 반환할 때까지 잡혀 있다(응답 전송 단계에서 반납). 따라서 A 허브의 핸들러가
  B 허브로 호출하고 B 의 핸들러가 다시 A 로 호출하면, 그 중첩 요청은 **A 의 슬롯을 하나 더** 요구한다. 상한에 여유가 없으면(A 의 실행 중 핸들러가
  상한을 채운 상태) 중첩 요청은 **수신 즉시** `gate.WaitAsync(0)` 실패로 **재시도 가능한 `Overloaded`(5)** 로 거절된다 — 서로 슬롯을 기다리며 멈추지
  않는다(교착 아님, `RpcTimeout` 만료도 아니다). 호출자는 `RpcFaultException`(`ErrorCode = Overloaded`)을 받고, one-way 중첩 호출은 응답 채널이
  없어 수신 측에서 조용하에 폐기된다. 회피: 중첩 깊이 + 동시 호출 수보다 `MaxConcurrentIncoming` 을 크게 둔다
  ([[../04-Guides/Production-Hardening|Production-Hardening]] §11). 슬롯을 `await` 이전에 반납하면 상한이 "동시 실행"이 아니라
  "동시 진입"을 세게 되어 문서화된 의미가 바뀌고, 재진입 감지는 새 옵션을 요구하므로 코드는 종전 동작을 유지한다 —
  `HubBaseTests.Incoming_SlotIsHeldAcrossTheHandlerAwait` 가 이 경계를 고정한다.
- **진행 중인 수신 구현의 종료를 기다리지 않는다 — `Dispose` 기본 동작.** in-flight 목록은 이제 있지만(`HubBase.DrainAsync`),
  `RpcListenHandle.Dispose()`/`ListenTask` 완료(= `RpcHost.Stop`: 리스너 정지 + 피어 허브 `Dispose()`)는 종전대로 즉시 정지하고
  이미 실행 중인 `_Implementation` 의 완료를 기다리지 않는다(종전 동작 유지 — 드레인은 옵트인). 종료 시 정리할 자원
  (파일·DB 트랜잭션 등)이 있으면 `await handle.DrainAsync(timeout)` 로 먼저 기다린 뒤 `Dispose()` 한다
  ([[../04-Guides/Production-Hardening|Production-Hardening]] §10). **끊김·Dispose 는 in-flight 수신 토큰을 취소한다**(기다리지 않고 알리기만 함):
  협상한 쌍에서 수신 `RpcCallContext.CancellationToken` 은 원격 cancel·예산 만료·세션 끊김으로 취소되므로, 자원 정리가 필요한 구현은
  토큰을 관찰해야 한다. 토큰을 무시하는 구현은 종전대로 끝까지 실행된다(강제 중단은 없다 — Feature-Spec F2·3.8 확장).
  **일방 호출(id 0)은 in-flight 등록을 하지 않으므로**(v3.8.1 PERF) 그 핸들러의 토큰은 `CancellationToken.None` 이다 — 끊김은 `IsDisconnected`/`Disconnected` 로 관찰한다.
  V1(미협상) 쌍에는 cancel 메시지가 없어 호출측 취소가 수신 구현에 전달되지 않는다.
- **one-way 수신 실패는 조용하다.** one-way 은 대기표가 없어 전송 실패·처리 예외가 호출측에 되돌아오지 않는다
  (처리 예외는 `Trace` 로만 남는다). 전달이 필요하면 one-way 를 쓰지 말 것.
- **페이로드 와이어 포맷은 버전 간 호환을 보장하지 않는다.** DRPC 고유 flat 인코딩(ADR-0002 결정 4). 양쪽을 같은 버전으로 빌드한다.

### 생성기의 컴파일 의존 단계는 무관한 파일 1줄 수정에도 다시 돈다

각 파이프라인은 **선언 단위 후보 단계 + 컴파일 의존 단계**로 나뉜다. 후보 단계는 그 선언이 담긴 파일이 그대로면
캐시된다 — `drpc-hub-candidates`(허브 구문 후보)·`drpc-declaration-candidates`(`ForAttributeWithMetadataName("DRPC.RemoteProcedure")`
속성 매칭)·`drpc-stub-calls`(`{Method}Async` 구문 후보). `Test/DRPC.CodeGenerator.Tests/IncrementalPipelineCachingTests` 가
무관한 파일 1줄 수정 후 이 단계들의 출력이 `Cached` 또는 `Unchanged` 임을 단언한다.

반면 **컴파일이 바뀌면 항상 다시 도는 단계**가 남는다: 선언 심볼 바인딩·`TryResolveHub` 확인(`drpc-hub-symbols`),
허브 방출(`DeclarationsMetadata` 재구성 + 소스 생성), 선언 payload 검사(DRPCGEN003), `{Method}Async` 호출부 검사
(DRPCGEN008). 심볼·semantic model 을 읽으므로 컴파일에 종속되며, 비용은 후보 수에 비례할 뿐 정확성 문제는 아니다
(진단·생성 결과는 동일). 컴파일당 `AttributeReferences` 1회(`drpc-references`)와 `DRPC.Attribute` 미참조 프로젝트의
조기 반환은 그대로다. 선언 후보는 `ForAttributeWithMetadataName` 덕분에 이제 **속성이 붙은 선언만** 방문한다(과거에는
속성이 붙은 모든 메서드를 방문해 심볼을 확인했다).

## 빌드·환경

### CLI 로 `Debug` 빌드 시 생성기 DLL 복사 실패 (MSB3021/MSB3027)

Roslyn 언어 서버(`CSharpLanguageServer`)가 `Source/DRPC.CodeGenerator/bin/Debug/netstandard2.0/DRPC.CodeGenerator.dll`
을 analyzer 로 로드해 점유한다. 증상은 "다른 프로세스에 의해 사용 중".
**해결**: CLI 빌드·테스트는 `-c Release` 를 쓴다(`dotnet build DRPC.slnx -c Release`). 이미 IDE 가 연 경우 Debug 재빌드 전에 IDE 를 닫거나 Restart 한다.

### 언어 서버가 새 프로젝트에서 참조를 못 푸는 현상

csproj 를 방금 만든 직후에는 restore 자산이 없어 LSP 진단이 "`Xunit`/`Microsoft.CodeAnalysis` 를 찾을 수 없음" 류의
**가짜 오류**를 낸다. `dotnet restore DRPC.slnx` 후 실제 빌드/테스트 결과을 기준으로 판단한다.

### 생성 산출물 확인에 `EmitCompilerGeneratedFiles` 를 전역 플래그로 쓰지 말 것

`dotnet build … -p:EmitCompilerGeneratedFiles=true -p:CompilerGeneratedFilesOutputPath=obj/genR` 는
**참조 프로젝트까지 건드린다**(전역 프로퍼티로 전파). 발생 증상:

- `DRPC.Shared` 등 형제 프로젝트의 obj 에 MessageProtocol 생성 코드가 덤프되고, 그 덤프가 기본 컴파일 글롭에 잡혀
  `CS0102 (MessageId 이미 정의)`·`CS0111 (Serialize/Deserialize 이미 정의)` 이 쏟아진다.
- 상대 경로 `obj/genR` 은 프로젝트 기준이 아니라 뒤섞인 위치에 생성되어 `Source/DRPC.Attribute/Sandbox/…` 같은 이상한 디렉터리를 만든다.

**해결**: 이미 오염됐으면 `bin`·`obj` 를 전부 지우고 재빌드한다(재생성 산출물이라 안전).

```powershell
find Source Test Sandbox -type d \( -name bin -o -name obj \) -prune -exec rm -rf {} +
dotnet build DRPC.slnx -c Release
```

생성 코드 자체를 눈으로 봐야 하면 단일 프로젝트에 한해 절대 경로를 지정한다
(`-p:CompilerGeneratedFilesOutputPath=C:\\tmp\\drpc-gen`). **항상 검사해야 하는 생성 형태**(Async 전용·sync 스텁 없음·접속/리스닝 시그니처·
구현 후킹 배치)는 파일 grep 이 아니라 리플렉션 테스트로 본다 → `Test/DRPC.E2E.Tests/GeneratedShapeTests.cs`.

## 회귀 방지를 위해 남아 있는 테스트

| 위험 | 테스트 |
| ------ | -------- |
| DRPC↔RUDP 열거형 대응 어긋남 | `DRPC.Shared.Tests.HubBaseTests.RpcDeliveryMap_CoversEveryMode` |
| one-way 신호(CallId 0) 후퇴 | `…Incoming_OneWay_IsNotAnswered`, E2E `OneWay_call_reaches_peer_without_response` |
| 지연/중복 응답이 다른 호출을 오염 | `UnexpectedResponseOrError_IsIgnoredWithoutFaultingOthers` |
| NonId 와 그룹 다형성의 직렬화 경로 뒤바뀜 | 생성기 `NonId_message_argument_uses_typed_serializer`, `Group_root_argument_keeps_runtime_type_over_the_wire`, E2E `Group_message_keeps_runtime_type_over_the_wire` |
| sync 스텁 부활(회귀) | 생성기 `Outgoing_generates_async_only_stub`(`[global::System.Obsolete` 금지) + E2E `GeneratedShapeTests.Every_contract_method_has_an_async_stub_and_no_sync_stub`(실제 어셈블리 리플렉션) |
| 접속/리스닝 팩토리 서명 후퇴 | E2E `GeneratedShapeTests.Connection_factories_are_generated_with_connectionkey_overloads` |
| 구현 후킹이 반대 편에 생성됨 | E2E `GeneratedShapeTests.Incoming_contract_methods_get_implementation_hooks_on_the_owning_side` |
| 다중 peer 간 응답 교차(세션 상태 공유·단일 peer 가정) | E2E `Concurrent_peers_on_one_listener_each_get_only_their_own_results` |
| 접속/해제 churn 후 세션 미회수(`ActiveConnectionCount` 0 미복귀) | E2E `Repeated_connect_disconnect_churn_reclaims_every_session` |

## 게시(NuGet)에서 알려진 것

- **푸시 직후에는 검색이 안 된다.** `dotnet nuget push` 성공·run success 와 무관하게 flatcontainer·azuresearch 는 몇 분간 구버전을
  보여준다(유입 지연). 판정은 `registration5-gz-semver2/<id>/index.json` 의 `upper` 또는 버전별 nupkg HTTP 200 으로 한다.
- **`DRPC.CodeGenerator` pack 의 `NU5128` 경고는 정상**이다(analyzer 전용이라 `lib/netstandard2.0` 이 없음).
  패키지 내용은 `analyzers/dotnet/cs/DRPC.CodeGenerator.dll` 하나면 맞다.
- 워크플로는 `.nupkg` 가 하나도 없으면 명시적으로 실패한다(빈 푸시로 성공처럼 보이지 않음).

## 범위 밖 (이번 재구축에서 미구현)

- TemplateSource(F10) 스캐폴드 템플릿.
- F10 `TemplateSource/` 스캐폴드 템플릿.
- 페이로드 이중 직렬화·버퍼 풀링 최적화(측정 후 결정, ADR-0001 Legacy 유지).

## 관련

- [[../01-Overview/Feature-Spec|Feature-Spec]] · [[../03-Reference/Public-API|Public-API]] · [[../04-Guides/Getting-Started|Getting-Started]]
