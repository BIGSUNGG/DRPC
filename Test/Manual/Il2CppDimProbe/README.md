# IL2CPP DIM 프로브 (수동 검증)

`IHubBase` 의 default interface method 가 Unity 6 IL2CPP 빌드에서 실제로 동작하는지 확인하는 일회성 프로브다.
CI 에 포함되지 않는다 — Unity 에디터가 필요하고, 판정 근거는 `Document/03-Reference/IL2CPP-Verification.md` 에 남겼다.

`artifacts/` 는 `.gitignore` 대상이라 측정 산출물(빌드 로그·플레이어 로그·`GameAssembly.dll`)은 저장소에 남지 않는다.
재실행이 필요할 때 이 두 파일을 Unity 프로젝트에 넣어 같은 증거를 다시 만들 수 있도록 소스만 여기에 둔다.

## 배치

| 파일 | Unity 프로젝트 안 위치 |
| --- | --- |
| `DimProbe.cs` | `Assets/Scripts/DimProbe.cs` (Assembly-CSharp) |
| `BuildIl2Cpp.cs` | `Assets/Editor/BuildIl2Cpp.cs` (Editor 전용) |

Unity 프로젝트에는 `Source/DRPC.Shared/bin/Release/netstandard2.1/` 의 `DRPC.Shared.dll`·`DRPC.Attribute.dll` 과
그 NuGet 의존성(MessageProtocol, Communication.Network.RUDP.*, Communication.Shared, LiteNetLib, BouncyCastle)을
`Assets/Plugins/DRPC/` 로 넣는다.

## 실행

```powershell
# 1) 라이브러리 DLL
dotnet build DRPC.slnx -c Release

# 2) 프로젝트 생성 (1회)
Unity.exe -batchmode -nographics -quit -createProject <probe-project> -logFile <dir>\create-project.log

# 3) IL2CPP 빌드 (BuildIl2Cpp.Build 가 출력 경로를 로그로 남긴다)
Unity.exe -batchmode -nographics -quit -projectPath <probe-project> `
  -executeMethod BuildIl2Cpp.Build -logFile <dir>\build.log

# 4) 빌드된 플레이어 실행
.\Build\DRPC.Il2CppProbe.exe -logFile <dir>\player.log -batchmode -nographics
```

성공 판정: `build.log` 에 `BUILD_RESULT: Succeeded errors=0`, `Build/GameAssembly.dll` 존재,
`player.log` 에 `DIM_PROBE_RESULT: DIM_IMPLEMENTED=True BARE_DIM_FORWARDED=True HUBBASE_CAUSE_RECORDED=True`.

## 주의

- 이 저장소를 개발한 머신에는 Windows x64 **일반 플레이어** IL2CPP variation 이 없어 `BuildIl2Cpp.cs` 가
  **Dedicated Server subtarget** 으로 빌드한다. 일반 플레이어 모듈을 설치했다면 `standaloneBuildSubtarget`
  대입과 `BuildPlayerOptions.subtarget` 두 줄을 지우면 그대로 일반 플레이어 빌드가 된다.
- `BuildIl2Cpp.cs` 의 출력 경로는 절대 경로 상수다 — 다른 위치에서 돌릴 때는 그 상수를 바꾼다.
