---
project: DS_RPC
type: decision
status: accepted
tags: [adr, harness, doc-sync, skills]
updated: 2026-09-30
---

# ADR 0005 — Source/ 기능 변경 시 소비자용 에이전트 스킬(skills/drpc/SKILL.md) 동기화 강제

- 날짜: 2026-09-30
- 상태: 승인(적용 완료)
- 관련: [[../00-AI/HARNESS|HARNESS]], [[0004-harness-switch-to-pi|ADR-0004]], `skills/drpc/SKILL.md`, `.pi/extensions/doc-guard.ts`

## 배경

`skills/drpc/SKILL.md`(2026-09-30 신설)는 라이브러리 소비자가 다른 프로젝트에서 DRPC를 쓸 때 에이전트가 읽는 사용서다. 문제는 이 파일이 기존 하네스의 어느 감시망에도 걸려 있지 않았다는 것:

1. doc-guard 훅의 `classify()`는 `skills/` 경로를 "코드"도 "문서"도 아닌 것으로 처리했다(`.md` 파일은 코드로 세지 않는 규칙이 SKILL.md에도 적용).
2. AGENTS.md 원칙 1과 doc-sync 스킬의 갱신 대상 표는 `Document/`와 `README.md`만을 거론했다.

결과적으로 `Source/` 기능이 바뀌어도 사용서가 조용히 stale해지는 경로가 열려 있었다. 실제로 스킬 작성 당시 README의 DRPCGEN004 stale 표기(폐기된 진단)와 소스 간 불일치가 확인된 바, 사용자 대상 문서가 소스를 따라가지 못하는 리스크는 실재한다.

## 검토한 대안

- **규칙만 추가(훅 수정 없음)** — AGENTS.md·doc-sync에 규칙만 명시. 가장 단순하지만 doc-guard가 `Document/`만 감시하므로 사용서 누락은 재촉 없이 통과한다. 규칙 준수가 세션 컨텍스트에 의존하게 된다.
- **규칙 + 세션 시작 시 스킬 읽기** — 동기화와 무관한 비용(모든 세션에서 사용서 로드). 기각.
- **Sandbox/·Test/ 변경도 트리거** — 사용서와 직접 관련 없는 변경이 많아 재촉 노이즈가 크다. 기각.

## 결정

1. **규칙 추가** — AGENTS.md 핵심 원칙 1에 "Skills 갱신" 불릿 신설: `Source/` 기능 추가·수정·제거 시 같은 세션에서 `skills/drpc/SKILL.md`에 반영(API 시그니처·동작·오류 모델·생성기 진단·예제). 반영 불필요하면 이유를 사용자에게 보고 — 기존 `Document/`·README 규칙과 동일한 패턴. doc-sync 스킬의 갱신 대상 표 기능 추가/수정/제거 행에도 동일하게 추가.
2. **훅 감시 확장** — `.pi/extensions/doc-guard.ts`: `classify()`가 `skills/` 경로를 별도 플래그로 분류하고, "코드 변경 + (`Document/` 또는 `skills/`) 미갱신" 상태를 기존과 같은 방식(대화형 세션 전용, 재촉 최대 2회)으로 경고·재촉한다. 재촉 메시지는 미갱신 항목별로 조립한다(`syncGap` 헬퍼).
3. **skills 재촉 트리거는 Source/ 만** — `classify()`가 `Source/` 내 변경을 별도 플래그(`drpcSource`)로 분류하고, skills/ 미갱신 재촉은 이 플래그가 설 때만 발동한다. Sandbox·Test 전용 변경은 skills 재촉을 유발하지 않는다. 단, Document/ 감시는 기존 “코드” 정의(무시 경로·마크다운 제외 전체)를 유지한다 — 문서 규칙은 코드 전반에 적용되고, 사용서 규칙만 Source/ 로 한정된다.

## 결과

- AGENTS.md·`.pi/skills/doc-sync/SKILL.md`·`.pi/extensions/doc-guard.ts`·`Document/00-AI/HARNESS.md` 수정, 본 ADR·Changelog 신설.
- skills/ 아래 스킬이 늘어도 같은 감시망에 걸린다(경로 접두사 기반 — 개별 스킬 하드코딩 없음).
- 훅은 세션 종료(agent_settled) 시점에만 git 상태를 보는 기존 설계를 유지 — 상시 감시·빌드 연계 등은 도입하지 않는다.
- 라운드 1 리뷰에서 드러난 구현-문서 불일치(훅이 Sandbox·Test 변경에도 재촉)는 결정 3의 방향(코드를 확정 설계에 맞춤)으로 수정 — classify()에 `drpcSource` 플래그 추가.
