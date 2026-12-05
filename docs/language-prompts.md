# 지원 언어 설정과 언어별 알고리즘 프롬프트

2026-11-21. .NET 운영 API/실행 관리 서비스와 현재 작업실을 기준으로 한다. 현재 작성·검사·실행에 연결한 언어는 JavaScript와 Windows 로그인 사용자용 C# 베타다. Python/C++는 아직 지원하지 않는다.

## 서버 설정

로컬 `.env` 또는 양쪽 서비스의 `appsettings`/환경 변수에서 설정한다. `npm start`는 아래 환경 변수를 운영 API와 실행 서비스 모두에 전달한다. 설정 변경 후 서버를 재시작한다. 실제 사용자 `.env`나 C# 기본 비활성 설정은 이번 구현에서 변경하지 않았다.

```dotenv
Backend__Languages__JavaScriptEnabled=true
Backend__Languages__CSharpBetaEnabled=false
```

로컬 C# 테스트를 하려면 두 번째 값을 `true`로 변경한다. JavaScript를 `false`, C#을 `true`로 설정하면 로그인 사용자는 C#만 선택할 수 있고 새 작업실은 C# 빈 문서로 시작한다. C#은 Windows·로그인·실행 서비스 준비 조건까지 충족해야 한다. 두 값을 모두 false로 지정하면 새 알고리즘의 작성 규약 조회·저장·검사·게임 시작을 허용하지 않는다. C#만 활성화한 서버에서는 게스트가 사용할 언어가 없다.

별도 실행 시 두 서비스에 같은 설정을 적용한다. `Backend:Languages:JavaScriptEnabled`, `Backend:Languages:CSharpBetaEnabled`가 appsettings 키다. `npm start`는 빌드된 C# 호스트 DLL 경로도 자동 주입한다. 서비스별 수동 실행은 기존 C# 호스트 경로 설정이 추가로 필요하다.

지원 언어 옵션은 사용자가 제출하는 알고리즘의 허용 여부다. 게임 엔진의 내장 JavaScript 더미나 내부 후보 실험 기능을 제거하는 옵션은 아니다. 기존 경기의 정확히 같은 요청 재조회·취소·결과 복구도 언어 비활성화 때문에 차단하지 않는다.

## 작업실 흐름

1. 로그인 후 작업실에서 활성화된 언어를 선택한다.
2. 전략을 최대 3개 선택하고 우선순위와 추가 요청을 입력한다.
3. 프롬프트 생성을 누르면 현재 언어의 규약·전략·필수 골격·출력 형식을 함께 작성한다. 버튼을 누르기 전에는 자동 생성하지 않는다.
4. 복사해 외부 AI에 전달한다. 반환받은 코드를 편집기에 직접 붙여 넣고 검사·테스트·저장한다. 게임은 AI API를 호출하거나 생성 결과를 자동으로 가져오지 않는다.
5. 같은 AI 대화의 후속 요청은 규약 요약을 사용한다. 언어를 변경하면 미리보기를 지우고 새 대화 모드로 돌아간다. 다른 언어의 이전 대화에 규약 요약만 전달하지 않는다.

기존 코드 수정은 선택 언어의 빈 골격과 구분한다. 빈 골격을 수정 원문으로 첨부하지 않으며, 새 대화에서 수정하려면 실제 코드 원문이 필요하다. 언어 전환 중 이전 조회의 응답이 늦게 도착해도 현재 언어 규약을 덮어쓰지 않는다. 동일 언어 규약을 다시 확인하는 동안 복사를 막되, 재확인 자체를 코드 변경으로 취급하지 않는다.

## 언어별 규약

- JavaScript: [작성 규약](algorithm-authoring-rules.md), module.exports Player, initialize/getName/moveNext, QuickJS guest heap·500ms, 제공 built-in과 금지 기능, debug.print.
- C#: [작성 규약](algorithm-authoring-rules-csharp.md), public class Player, Initialize/GetName/MoveNext의 정확한 서명, 승인 타입·컬렉션·메서드 목록, 사용자 static·재귀·goto·try/catch/finally·비동기/Task·대기·네트워크 등 금지, Debug.Print와 v5 크기/할당 한도. 기본 값 tuple·필드 전용 struct·다차원/가변 배열도 지원한다.

공통 게임 규칙은 1차원 맵·정수 위치·방향 매핑·아이템 순서/효과·독립 턴·현재 턴 패널티다. C# 규약에 QuickJS 메모리 한도나 JavaScript 내보내기를 적용하지 않는다. C# 한도 수치는 [v5 프로필](../backend/contracts/csharp-bounded-profile-v5.json)에서 생성 시 치환한다. API/허용 구문 변경 시 분석기와 C# 작성 규약을 함께 갱신하고 다시 빌드해야 한다. 규약은 검사기를 대체하지 않는다.

`GET /api/algorithm-assistant/contract?language=csharp`는 로그인·활성 언어를 검사한 뒤 C# 규약을 반환한다. language 생략 시 기존 JavaScript 계약을 유지한다. 미지원 언어는 400, 비활성 언어는 503이다. 잘못된 언어를 JavaScript로 조용히 대체하지 않는다. 빌드 시 `backend/contracts/generated/game-content.json`에 언어별 계약을 보관하며 본문·출력·전략·한도의 SHA-256 식별자로 변경 여부를 구분한다.

## 검증과 남은 관문

[검증 집계](benchmarks/language-prompts-2026-11-21.json)를 함께 보관한다.

- 별도 BE 빌드: 경고/오류 0개.
- Node 집중 검사 48건: 언어별 본문·후속 요청·정확한 원문 보존·버전/언어 혼동 방지와 기존 JavaScript 규약.
- 서버 컴포넌트 22건과 수락/복구 회귀 23건 통과.
- 브라우저 컴포넌트 13시나리오: C# 도우미·모바일 언어 툴바·파일/문서 보호·늦은 C# 응답 뒤 JavaScript 규약 유지. 운영 API는 테스트 대역이다.
- 실제 두 서비스/브라우저 통합: 인증·언어별 규약, C# 골격 36회 실행 검사, JavaScript 비활성 API 거절, C# 단독 작업실→프롬프트→검사→테스트 게임, C# 비활성 시 JS 유지, 전체 비활성 설정 확인. 외부 AI 응답은 검증된 샘플 코드로 대체했다.
- 기존 JavaScript 브라우저 검사: 18 UI 조합·큰 원문·규약/클립보드 경합·실패/복구·새 문서·데스크톱/모바일 흐름 통과.

재현 명령은 `node --test test/prompt-builder.test.js test/prompt-contract.test.js test/algorithm-languages.test.js test/language-prompts.test.js`, `node scripts/csharp-editor-component-smoke.js`, `node scripts/prompt-assistant-smoke.js`다. 실제 서비스 검사는 먼저 `COINHUNTER_BUILD_ROOT=artifacts/language-prompts-build` 환경 변수로 BE를 빌드한 뒤 `node scripts/language-prompts-smoke.js`를 실행한다. 서버·데이터·포트는 별도로 격리하며 사용자 설정은 건드리지 않는다. 실행 결과는 `artifacts/language-prompts-smoke.json`에 보관한다.

이 검증은 외부 AI의 실제 C# 출력 품질 평가나 C# 전체 최종 인수가 아니다. 기존 중간 R1(비정상 종료의 잠정 로그 정보 반영), 교차 언어/장애·포화 최종 인수, 엄격한 중단·Linux/운영 부하 관문은 남아 있다. C# 기본 설정은 계속 false다.

## 2026-12-05 컬렉션·타입 제한과 권장 사항 제거

C# 프롬프트와 작업실에서 지원 기능 목록과 권장 사항을 제거했다. 전체·후속 프롬프트에는 게임 입력, 필수 서명, 사용 금지 기능, 실행 한도와 실패 처리만 남긴다. `usageGuidance`는 사용 제한과 위반 시 실패 안내만 제공한다.

기본·확장 정책 모두 배열·컬렉션의 중첩, 참조형·값형 요소, int 이외의 키·우선순위, 컬렉션 초기화·순회와 일반 생성자·메서드를 허용한다. TryGetValue, TryDequeue, ToArray, Keys, Values, 정렬과 사전 인덱서 저장을 포함한다. tuple 요소 수, struct 필드 수·기본 타입 필드 제한, 배열 중첩 깊이와 4차원 제한을 제거했다. CLR 자체의 배열 차원 한도는 유지된다. 정책별 기존 구문 규칙과 외부 접근·비동기·리플렉션·unsafe 금지는 유지한다.

실행 보호는 제네릭 컬렉션 래퍼와 문장별 검사 지점으로 확장했다. 배열과 주요 컬렉션 증가의 할당 전 검사는 유지하고, 다른 프레임워크 연산은 제어가 돌아왔을 때 실제 할당량을 확인한다. 중간에 나눌 수 없는 프레임워크 연산은 OS 메모리 제한과 별도 감시자가 보완한다. 정확히 500ms에 물리적으로 선점한다는 의미는 아니다. 원문 파일은 계속 별도로 보관하며 변환된 코드는 파생 산출물이다.

분석기는 c1-10, 실행 보호 버전은 c2-poll-collections-v6 / c2-policy-foundations-v2 / c2-policy-reset-v2다. 도구·산출물 식별자가 바뀌므로 이전 DLL을 새 검사 결과로 재사용하지 않는다. 언어 활성화 옵션과 실제 계정 설정은 변경하지 않았다. 새 규약을 반영하려면 서비스를 빌드·재시작하고 프롬프트를 다시 생성한다.

별도 출력 경로에서 BE 빌드, 컬렉션·타입·자원 검사 91건, 기존 분석 66건·자료구조 65건·실행 예산 290건, 확장 정책 승인·복구 31건, 프롬프트 50건과 브라우저 컴포넌트 16시나리오를 통과했다. 브라우저 검사는 운영 API 대역을 사용하며 실제 실행은 별도 BE 검사로 확인했다. 컬렉션 검사는 Checks 실행 파일에 저장소 경로와 `csharp-collections`를 전달해 재현한다. 현재 PC에는 지정 SDK 10.0.401이 없어 10.0.400의 MSBuild를 사용했으며, 저장소 SDK 고정값은 변경하지 않았다.

## 2026-11-23 새 C# 정책 연결

위 내용은 v5 당시 기록이다. 이후 `Backend__Languages__CSharpPolicyEnabled=true`와 `Backend__Languages__CSharpBetaEnabled=true`를 **운영·실행 서비스에 동일하게** 적용하면 `csharp-policy-reset-v1`을 사용한다. 두 옵션은 기본 false이며 실제 `.env`는 변경하지 않았다. `npm run build` 후 `npm start`로 실행하고 작업실의 C# 선택/작성 규약에서 활성 프로필을 확인한다. 둘 중 한 서비스의 프로필이 다르면 capability를 닫고 실행 검사/경기 입장에서도 차단한다.

새 프롬프트의 기준은 [정책 정의](../backend/contracts/csharp-policy-reset-v1.json)의 authoringRules다. 같은 내용으로 신규/후속 프롬프트와 작업실 작성 규약을 생성한다. 생성자·자동/계산 속성·비상속 보조 클래스·동기 람다/지역 함수·재귀/goto·선택 예외 처리를 사용할 수 있으며, 기존 v5 규약과 혼용하지 않는다. 상속·가상 호출·사용자 비교/해시·임의 BCL API·비동기/외부 접근은 허용하지 않는다.

샘플 MoveNext의 예외/시간 초과/잘못된 방향/할당 강제 한도는 확인된 중단·회수 뒤 경고로 보고 실행을 허가한다. 초기화/이름 조회 실패, 컴파일/필수 규약/지원 미완료, 감시 종료나 회수 미확인은 차단한다. 경고 상세에는 예외 종류·안전한 수정 안내·디버그 출력·마지막 검사 위치를 표시한다. 검사 상태는 저장 성공과 별개이며 경고 상태도 계정에서 보관·복원한다.

원문 파일은 계속 편집·다운로드의 기준이다. 소스 응답 헤더에는 작은 메타데이터만 싣고 큰 진단은 revision/hash가 같은 별도 JSON에서 읽는다. 정책 변경 시 저장된 실행 허가는 stale로 전환하며 새 검사를 거친다. [전체 단계 결과](csharp-execution-policy-reset-plan.md)와 [검증 집계](benchmarks/csharp-policy-completion-2026-11-23.json)를 참고한다. R1의 후속 수정은 [재리뷰 문서](csharp-user-support-fixes-rereview-2026-11-21.md)에 추가했다. 운영 격리·엄격한 물리적 500ms 중단·배포 사양 승인·개인정보 운영 준비는 별도 관문이다.
