# IHubBase DIM — Unity 6 IL2CPP 실기 검증

- 작성: 2026-11-11
- 대상: `Source/DRPC.Shared/Interface/IHubBase.cs` 의 default interface method(DIM)
  — `void NotifyDisconnected(Exception? reason, Communication.Shared.Connection.DisconnectReason disconnectReason)`
- **판정: Unity 6 IL2CPP 에서 DIM 이 정상 동작한다. 추상 선언 전환은 불필요하다.**

## 왜 확인했나

`IHubBase` 는 사유 전달 오버로드를 **DIM 기본 구현**으로 제공해 기존 외부 구현체를 깨지 않는다(v2.9.0 설계).
C# 8 DIM 은 런타임 지원이 필요한데, IL2CPP 가 netstandard2.1 의 이 기능을 어떻게 처리하는지가 확인되지 않은 상태였다
(2026-11 감사 구조 검토 항목 9 — "확인 필요"). 지원하지 않는다면 major 버전에서 **추상 선언**으로 전환해야 한다.

## 실측 환경

| 항목 | 값 |
| --- | --- |
| Editor | `6000.0.83f1` (`dacc44548933`), `C:/Program Files/Unity/Hub/Editor/6000.0.83f1/Editor/Unity.exe` |
| Target | `StandaloneWindows64` + **Dedicated Server subtarget**, Scripting Backend = IL2CPP |
| API 수준 | .NET Standard 2.1 (`apiCompatibilityLevel: 6`) |
| Managed stripping | IL2CPP 기본(Minimal) — High 는 미검증 |
| 라이브러리 | `Source/*/bin/Release/netstandard2.1/` DLL + NuGet MessageProtocol 3.2.1·Communication.* 2.7.1·LiteNetLib 2.1.4·BouncyCastle 2.7.0 |

**환경 제약**: 이 머신의 Unity 6 에디터(6000.0.83f1·6000.3.14f1·6000.5.3f1)에는 Windows x64 **일반 플레이어** IL2CPP
variation 이 설치되어 있지 않다(`…/WindowsStandaloneSupport/Variations/` 에 `win64_player_*_mono` 만 존재).
그래서 설치되어 있는 `win64_server_nondevelopment_il2cpp` 로 빌드했다 — IL2CPP 변환기와 런타임(`GameAssembly.dll`)은
같고, 일반 플레이어 모듈을 설치하면 `BuildIl2Cpp.cs` 의 subtarget 두 줄만 지워 같은 프로브를 그대로 다시 돌릴 수 있다.

## 프로브가 확인한 것

프로브 소스는 저장소에 있다 — [`Test/Manual/Il2CppDimProbe/`](../../Test/Manual/Il2CppDimProbe/) (`DimProbe.cs`·`BuildIl2Cpp.cs`·`README.md`).

| 검사 | 무엇을 보는가 | 결과 |
| --- | --- | --- |
| `METADATA` | 리플렉션으로 2인자 `NotifyDisconnected` 가 추상이 아닌지(DIM 본문 보유) | `IsAbstract=False` |
| `BARE` | 1인자 멤버만 구현한 클래스를 `IHubBase` 로 캐스팅해 2인자 호출 → 기본 본문이 1인자로 포워딩되는지 | `oneArgCalls=1` |
| `HUB` | `HubBase` 파생 허브를 인터페이스로 호출 → 클래스 구현이 선택되고 사유가 기록되는지 | `LastDisconnectReason=FlowControl`, `IsDisconnected=True` |

## 증거 (2026-11-11 실행)

산출물은 `artifacts/production-audit/il2cpp-contract/` 에 있다(`artifacts/` 는 `.gitignore` 대상).
검증 대상 코드가 낡지 않았는지도 확인했다 — 마지막 `Source/` 변경은 `e680f90`(2026-11-11 17:37)이고 프로브 바이너리는
같은 날 20:10 에 빌드됐으므로, 이 실측은 **현재 제품 코드**에 대한 결과다. DIM 을 정의하는
`Source/DRPC.Shared/Interface/IHubBase.cs` 는 `7f5d2d9`(2026-09-22) 이후 변경이 없다.

```text
build.log:1670   Build Finished, Result: Success.
build.log:1683   BUILD_RESULT: Succeeded errors=0 output=…\Build\DRPC.Il2CppProbe.exe
Build/           GameAssembly.dll, UnityPlayer.dll, DRPC.Il2CppProbe.exe, *_BackUpThisFolder_ButDontShipItWithYourGame/il2cppOutput/*.cpp
player.log:4     Initialize engine version: 6000.0.83f1 (dacc44548933)
player.log:20    METADATA: two-arg NotifyDisconnected IsAbstract=False
player.log:21    BARE: oneArgCalls=1 reason=null
player.log:22    HUB: Disconnected raised, LastDisconnectReason=FlowControl
player.log:24    DIM_PROBE_RESULT: DIM_IMPLEMENTED=True BARE_DIM_FORWARDED=True HUBBASE_CAUSE_RECORDED=True
```

빌드 산출물에 `GameAssembly.dll` 과 `il2cppOutput/*.cpp` 가 있는 것이 Mono 가 아닌 **IL2CPP 빌드**의 증거이고,
`player.log` 는 그 빌드로 만든 플레이어를 실제로 실행한 결과다(Unity 로그 헤더가 남긴 `DimProbe:Run()` 스택 포함).

### 코드 수준 증거 — IL2CPP 가 DIM 본문을 실제로 생성했다

`il2cppOutput/DRPC.Shared.cpp:11793` 에 DIM 본문이 C++ 함수로 나와 있다(발취):

```cpp
void IHubBase_NotifyDisconnected_mDCF61665F74E75E88074D3D8F716DA9CAD1FA655(
        RuntimeObject* __this, Exception_t* ___0_reason, int32_t ___1_disconnectReason, const RuntimeMethod* method)
{
    …
    Exception_t* L_0 = ___0_reason;
    InterfaceActionInvoker1< Exception_t* >::Invoke(4, IHubBase_t…_il2cpp_TypeInfo_var, __this, L_0);
    return;
}
```

`InterfaceActionInvoker1::Invoke(4, …, __this, L_0)` 가 **1인자 `NotifyDisconnected` 슬롯으로의 포워딩**이다 — 소스의
`=> NotifyDisconnected(reason);` 과 같은 의미다. 즉 IL2CPP 변환기가 DIM 을 추상으로 남기지 않고 본문을 생성했고,
`il2cppOutput/Assembly-CSharp.cpp` 에는 프로브의 1인자 구현(`BareHub_NotifyDisconnected_…`, 38곳의 `DimProbe` 심볼)이 함께 생성됐다.

## 판정과 후속 조치

- **추상 선언으로 전환하지 않는다.** 근거: 위 3개 경로가 IL2CPP 실기에서 모두 통과했고, 전환은 외부 `IHubBase` 구현체에
  대한 파괴적 변경이다. 감사 구조 검토 항목 9("DIM 미지원 위험")는 **"미지원 아님"** 으로 종결한다.
- 실사용 경로(`HubBase` 파생 허브)는 2인자 멤버를 클래스에서 이미 구현하므로, DIM 본문은 **외부 구현체 폴백**으로만 쓰인다.
  `BARE` 검사가 그 폴백 경로까지 확인했다.
- 다음 조건이 생기면 이 검증을 다시 돌린다 — 판정이 뒤집히면 그때가 major 버전 전환 시점이다.
  1. Unity 메이저 업그레이드(6000 → 다음 메이저).
  2. `Managed Stripping Level` 을 High 로 올리는 릴리스.
  3. 일반 플레이어 IL2CPP 모듈 설치 후 같은 프로브 재실행(현재 미검증 조합).

## 한계 (미검증)

- 일반 Windows x64 플레이어 IL2CPP 빌드 — 모듈 미설치로 Dedicated Server subtarget 으로 대체 실측.
- Managed stripping High/Low 조합 — 기본(Minimal)만 확인.
- Unity 6000.3.14f1·6000.5.3f1 — x64 플레이어 IL2CPP variation 미설치로 미실행.
- ARM64 IL2CPP — variation 은 있으나 미실행. Android IL2CPP 는 실기 필요로 범위 밖.
- `IHubBase` 외 인터페이스 DIM — 이 어셈블리에 다른 DIM 은 없다(해당 없음).

## 관련 문서

- [[../03-Reference/Public-API|Public-API]] — `IHubBase`·`HubBase.NotifyDisconnected` 계약
- [[../03-Reference/Performance|Performance]] — 성능 기준선
- [[../00-AI/PENDING|PENDING]] — 후속 항목과 트리거
- [[../_meta/Changelog|Changelog]] — 2026-11-11 항목
