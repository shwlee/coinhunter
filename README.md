# Coin Hunter

FE와 BE는 각각의 npm 패키지와 실행 진입점을 사용합니다. 서비스 사용·설정 안내는 [HTML 도식](docs/service-guide.html)과 [Markdown](docs/service-guide.md)으로 제공됩니다. [폴더 구조](docs/project-layout.md) · [빌드와 실행](docs/build-and-run.md) · [기존 데이터 전환·복귀](docs/backend-cutover-runbook.md)

사용자 알고리즘으로 코인을 수집하는 웹 게임. **전략·프롬프트 생성 → 외부 AI에서 코드 작성 → 가져오기·검사·테스트 → 저장·경기**와 직접 JavaScript 파일 업로드 플레이를 제공합니다. 게임 내 직접 AI API 연결은 제거했습니다.

소스는 **`frontend/`(화면·에셋·웹 중계), `backend/`(C# 서비스·Node 엔진), `shared/`(공용 규약)**로 구분합니다. [폴더 구조와 경로 변경](docs/project-layout.md).

## 시작

로컬에서 FE와 BE를 함께 띄우려면 저장소 루트에서 실행합니다. `Ctrl+C`로 함께 종료합니다.

```sh
npm start
```

처음에는 각 패키지의 의존성을 설치한 뒤 루트에서 `npm run build`로 FE와 BE를 함께 빌드합니다. 소스 변경 후에는 빌드 명령만 다시 실행합니다.

```sh
npm --prefix backend ci
npm --prefix frontend ci
npm run build
```

브라우저에서 <http://127.0.0.1:3000>을 열면 실제 플레이 영상이 있는 로그인 화면으로 이동합니다. 로컬 개발용 계정으로 로그인하면 홈 화면에서 **알고리즘 작성** 또는 **게임 플레이**를 선택할 수 있습니다. 게스트는 로그인 화면에서 게임으로 바로 진입할 수 있습니다. 게임 화면의 **샘플 알고리즘 내려받기**로 받은 파일이나 `backend/node/examples/nearest-coin.js`를 업로드해 플레이할 수 있습니다.

FE만 띄우려면 `npm start -- --fe`, BE만 띄우려면 `npm start -- --be`를 사용합니다. 호스트와 포트는 [실행 주소 설정](docs/build-and-run.md#호스트와-포트)에서 확인할 수 있습니다.

PostgreSQL로 게임 운영 데이터를 저장하려면 [운영 DB 사용 설명서](docs/game-operations-database-guide.md)를 참고하세요.

- [지원 언어·언어별 프롬프트 설정](docs/language-prompts.md): `backend/.env`의 `Backend__Languages__JavaScriptEnabled`와 `Backend__Languages__CSharpBetaEnabled`로 선택 가능한 언어를 관리합니다. 기본값은 JavaScript 활성/C# 비활성이며, C#은 Windows·로그인 베타입니다. 작업실 프롬프트는 선택 언어의 규약을 포함합니다.
- C#의 생성자·속성·보조 클래스·동기 콜백·예외 처리와 실패 후 리셋을 시험하려면 운영/실행 서비스 모두 `Backend__Languages__CSharpBetaEnabled=true`, `Backend__Languages__CSharpPolicyEnabled=true`로 설정하고 다시 빌드·시작합니다. 새 정책은 경고가 있는 샘플 호출도 실행할 수 있지만 초기화/필수 규약/지원 미완료/격리 오류는 차단합니다. 기존 원문은 유지하고 실행 직전에 현재 정책으로 재검사합니다. 두 옵션의 기본값은 false이며 실제 사용자 `.env`는 자동 변경하지 않습니다.
- 로컬 기본 수신 주소는 `127.0.0.1`입니다. 사내 분리 배포 시 FE 공개 주소와 운영 API 내부 주소·신뢰 프록시를 설정합니다.
- 로컬 검증 환경: Windows, Node.js 18.20.2, npm 10.9.0. CI 구성은 Node.js 22 기준이며 원격 CI 실행 여부는 별도 확인이 필요합니다.

## 구현된 기능

- [BE](backend/README.md): C# 운영 API·실행 관리와 경기별 Node 엔진, 전량 JSONL·결과 복구. `npm --prefix backend start`와 `npm --prefix backend test`로 독립 실행·검증합니다. 실제 Google·사내 배포·운영 DB 전환은 별도입니다.

- [로컬 알고리즘 작업실](docs/local-authoring.md): `/editor`에서 프롬프트 생성·코드 가져오기·편집·검사·계정별 저장·테스트 플레이. 기본 인증은 로컬 목업이며 Google OAuth도 지원합니다. 프롬프트 생성에는 외부 AI 연결이나 API 키가 필요하지 않습니다.
- [Google OAuth 설정](docs/google-auth-setup.md): `backend/.env`에 웹 클라이언트 설정을 입력하고 Google 로그인을 활성화합니다. 실제 Google 로그인 확인과 운영 네트워크 연결은 별도 검증합니다.
- [레거시 Node 계정 저장 어댑터](docs/storage-adapters.md): 기존 계정 파일과 코드 원문을 불러오는 데 참고할 저장 구조.

- 플레이어별 프로세스·QuickJS 인스턴스를 경기 동안 유지
- 턴마다 500ms 실행 제한, 시간 초과 후 같은 인스턴스로 계속 진행
- 독립 턴, 현재 턴만 적용되는 제자리 패널티
- JSON 파일 기반 대칭 맵, 최대 4인, 코인·점수·HurryUp
- 샘플·관리자 맵 저장 경로 분리, 임시 저장·게시·비활성화·버전 관리 및 관리 CLI
- 신발·망치·x2·랜덤점프 기본 규칙과 개발용 연출
- BlackMatter·벽 파괴 개별 옵션
- 파일 업로드, `debug.print`, 실시간 경기 화면, 새로고침 후 재연결
- 게스트 세션별 경기 접근 구분

## 검증

FE·BE 연동과 Node 회귀 검증은 `integration/`에서 실행합니다.

```sh
cd integration
npm ci
npm test
npm run verify:runtime
npm run demo
npm run test:browser
npm run test:authoring
npm run test:google-auth
```

브라우저 검증은 설치된 Edge/Chrome/Chromium을 사용합니다. 자동으로 찾지 못하면 `COINHUNTER_BROWSER`에 실행 파일 경로를 지정합니다. 별도 브라우저 다운로드는 하지 않습니다. 스크린샷은 Git에서 제외한 `artifacts/`에 생성됩니다.

로그인 화면의 플레이 영상과 포스터는 서로 다른 두 맵의 실제 게스트 경기를 브라우저에서 녹화한 에셋입니다. 게임 화면이 바뀌면 브라우저와 FFmpeg가 설치된 환경에서 `npm run capture:login`으로 다시 생성할 수 있습니다. FFmpeg가 PATH에 없다면 `COINHUNTER_FFMPEG`에 실행 파일 경로를 지정합니다.

`verify:runtime`은 같은 PID에서 정상 → 무한 루프 → 정상 호출의 상태·시간·반환값을 출력합니다. `demo`는 화면 없이 4인 경기를 실행합니다.

## 배포 전 남은 작업

다른 사용자 알고리즘과의 대결, 이벤트전 접수·경기·관전·리플레이는 로컬에서 사용할 수 있습니다. 운영 환경의 Google OAuth와 DB 연결, 컨테이너·사내 배포 및 배포 전 마지막 필수 개인정보 운영 준비가 남아 있습니다. [이벤트전 운영 절차](docs/event-tournament-operations-runbook.md) · [개인정보 운영 준비](docs/privacy-operations-plan.md)

## 문서

- [전체 작업 계획](docs/implementation-plan.md)
- [프롬프트 중심 작성 후속 계획](docs/prompt-authoring-improvement-plan.md)
- [아키텍처](docs/architecture.md)
- [FE 웹서버·BE 서버 분리 작업 계획](docs/frontend-backend-separation-plan.md)
- 고도화 이후 서비스 구조: [Markdown](docs/service-architecture-target.md), [HTML](docs/service-architecture-target.html)
- [작업 체크리스트](docs/work-checklist.md)
- [게임 규칙 및 첫 구현 결정](docs/game-rules.md)
- [알고리즘 API](docs/algorithm-api.md)
- [데이터와 통신](docs/data-and-api.md)
- [맵 파일 형식과 관리 명령](docs/map-files.md)
- [실행 환경 검증 결과](docs/runtime-verification.md)
