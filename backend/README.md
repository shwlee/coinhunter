# Coin Hunter 분리 백엔드

C# 사용자 연결: [1~4단계 구현·최종 검증 대기](../docs/csharp-user-support-plan.md). 공통 언어 capability·저장/검사·작업실·게임/기록 연결을 구현했다. 두 서비스의 `Backend:Languages:CSharpBetaEnabled`는 기본 false이며 최종 검증/베타 활성화는 수행하지 않았다. Windows·로그인 전용이고 C# 베타 게임 자원은 일반 JS와 분리한다.

최신 장시간 검증: [자동화 사용법](../docs/csharp-endurance-automation.md) · [실측 결과](../docs/csharp-endurance-2026-11-20.md). Windows 로컬에서 실제 두 게임(C# 4명·JS 2명)을 30분 3.986초 실행했고 C# 107,091회·GC 진입 복구 5회를 확인했다. 반복 시작/종료·엔진/실행기 강제 종료·장애 후 재실행·전량 로그 대조와 최종 자원 회수도 통과했다. 운영 사양·Linux 격리·엄격한 500ms 선점·공개 지원 관문은 남는다.

최신 GC 진입 후보: [압축·메모리 반환 1회 복구 v2](../docs/csharp-gc-entry-recovery-2026-11-20.md). 내부 `Backend:CSharpGameCandidate:GcEntryCollection=true`를 기존 GC 후보와 함께 켜는 시험 경로다. 기본값은 false이며 C# 공개 지원은 활성화하지 않는다. 같은 자원 한도의 반복 10,000회·실제 두 게임 180초 목표를 통과했고 진입 비용을 진행/왕복 시간에 그대로 기록한다.

최신 실제 게임 검증: [GC 연결·실행 정책·동시 부하](../docs/csharp-gc-actual-games-2026-11-20.md). 실제 Node 게임/JSONL/최종 결과 연결은 구현했지만 반복 실행에서 GC 예약 실패가 재현돼 기본 채택은 거절한다. 내부 `Backend:CSharpGameCandidate:ExperimentalGcWindow`는 기본 false이며 사용자 옵션이 아니다. 엔진/C# 한도 합산이 게임 예산을 넘으면 시작 전에 거절한다.

최신 GC 후보: [프로필 v4 사전 할당·게임 단위 admission](../docs/csharp-allocation-admission-2026-11-20.md). 일반 게임의 GC/메모리 기본 설정과 공개 C# 비활성을 유지한다.

GC 시험 후속: [누적 할당·GC 보호 구간 후보](../docs/csharp-gc-window-candidate-2026-11-20.md). 내부 전용 시험이며 일반 게임·코드 검사·사용자 메모리 규칙을 바꾸지 않았다. 정식 채택은 보류다.

최신 C# 후보: [직접 턴 IPC·프로필 v3·검증/운영 설정](../docs/csharp-readiness-2026-11-19.md). C#은 내부 opt-in 후보이며 공개 지원은 JavaScript 하나다. Linux/OS 격리·최종 부하 채택과 공개 제품 연결은 미완료다.

현재 폴더 배치: `src/`는 C# 서비스, `node/`는 Node 게임/실행기·샘플 알고리즘·기본 맵이다. 화면/에셋·정적 웹 중계는 루트 `frontend/`로, 공용 순수 JavaScript는 `shared/`로 이동했다. [전체 폴더 구조](../docs/project-layout.md). 기존 데이터/로컬 설정 경로는 유지한다.

BE 분리 1~9단계와 폴더 정리는 `1183977`로 커밋/푸시했다. 이후 실행기 1~3단계의 공통 계약·JS 어댑터/registry·엔진 수명/독립 진행을 구현했다. [최신 실행기 결과/검증](../docs/runner-stage3-results.md)은 리뷰 대기다. [BE 분리 결과·제한](../docs/backend-split-completion.md), [전환·복귀 절차](../docs/backend-cutover-runbook.md). 실제 데이터 전환·외부 배포는 별도다.

```text
브라우저 → Node 정적 웹/중계 :3000 → C# 운영 API :3101
                                     ↓ 내부 Bearer 인증
                                  C# 실행 관리 :3102
                                     ↓ 경기별 프레임 채널
                                  Node 게임 엔진
                                     ├─ 공통 registry → 플레이어별 JS 어댑터/QuickJS 실행기
                                     └─ 독립 수집 인터페이스 → JSONL/완결 receipt
```

Node 웹 계층은 계정·운영 저장소·게임 인스턴스를 만들지 않는다. 운영 API가 계정/인가와 운영 파일을 소유하고, 실행 관리 서비스가 경기별 엔진과 실행 기록을 소유한다. 알고리즘 호출은 엔진 안에서 완결하며 운영 HTTP를 매 턴 호출하지 않는다.

C# 후보의 [부모 관리 모듈](../docs/csharp-parent-manager.md)을 실행 서비스에 등록했다. 준비/실행 watchdog·자원 회수를 소유하지만 Node runner·공개 API 연결 전이므로 실제 지원 언어는 JavaScript 하나다. 감시/grace 값은 신뢰된 호출자가 명시해야 한다.

[C4-A 준비/산출물 모듈](../docs/csharp-preparation-c4a.md)은 별도 OS 제한 프로세스로 DLL을 준비하고 owner별 캐시·lease로 실행한다. 시험용 경로에서 검증했으며 운영 cache root나 공개 C# API를 자동으로 구성하지 않는다. 컴파일 성공과 실제 실행 검사 통과를 구분한다.

[C4-B 복구/검사 모듈](../docs/csharp-recovery-preflight-c4b.md)은 준비 작업의 소유권·실제 프로세스 수명을 확인해 회수하고, JS 공통 맵으로 DLL을 36회 검사한다. 결과는 별도 파일 어댑터로 보관하며 계정 revision·검사 worker·Node 연결은 후속이다. 검사 통과로 C# capability를 활성화하지 않는다.

[C4-C 계정 검사 연결](../docs/csharp-account-validation-c4c.md)은 언어/hash/revision CAS와 실행 서비스의 개발용 C# 검사 분기를 연결한다. 내부 요청의 `language`는 기본 `javascript`다. C# 후보 검사는 기본 비활성이며 신뢰된 HostAssembly 설정과 opt-in이 필요하다. 공개 저장·편집기·게임의 C# 언어 선택은 제공하지 않는다.

[C4-D Node 혼합 게임 후보](../docs/csharp-node-game-c4d.md)는 플레이어별 private pipe로 기존 .NET 부모 세션을 호출하며 게임 수명 동안 DLL/객체를 유지한다. 별도의 개발 opt-in과 내부 후보 경로에서만 실행한다. C#에는 현재 IPC 중계가 한 단계 더 있으므로 호출 비용/공정성과 정식 채택 관문이 남는다. 기본 공개 지원은 계속 JavaScript 하나다.

[C4 리뷰 수정](../docs/csharp-c4cd-review-fixes-2026-11-19.md): C# 호스트도 게임 부모 OS 자원 scope에 포함하며 전역 예산은 한 번만 예약한다. 검사 시도별 CAS로 결과 순서를 보호하고, 종료 후 private 파일 삭제 실패는 슬롯 반환과 분리해 재시도한다.

## 실행

Windows 로컬 검증: .NET SDK **10.0.401**, Node **18.20.2**. 외부 NuGet 패키지는 없다. 설치된 SDK/shared framework로 빌드한다. 배포 런타임/컨테이너는 후속 검증 대상이다.

실행 관리 서비스는 게임/검사에 OS 강제 자원 제한을 요구한다. Windows는 Job Object를 사용하며, Linux는 관리자가 위임한 cgroup v2 경로를 `Backend__Resources__CgroupRoot`에 설정해야 한다. 설정/권한/OS 기능이 부족하면 시작을 거부한다. [자원 설정·수명·검증·Linux 미검증 범위](../docs/execution-resource-limits.md)를 확인한다. Linux workflow 준비는 구현했지만 현재 Windows 환경에서 실행 검증하지 않았다.

```sh
npm ci
npm run build
npm start
```

`npm run build`는 에디터·규약/샘플·.NET 솔루션을 빌드한다. `npm start`는 루트의 무시된 `.env`를 읽은 뒤 기존 빌드 결과로 C# 두 서비스와 정적 웹 중계를 실행한다. restore·빌드·데이터 재생성은 하지 않는다. 빌드 후 바로 실행하는 개발용 명령은 `npm run dev`다. 기본 주소는 `http://127.0.0.1:3000`. Google 모드에서는 명시한 공개 주소가 없으면 `GOOGLE_REDIRECT_URI`의 origin을 사용한다. 내부 키가 없으면 임시 키를 생성해 두 C# 서비스에만 주입하며 출력·저장하지 않는다. 웹 중계·엔진·플레이어에는 전달하지 않는다.

```sh
node scripts/backend.js build
node scripts/backend.js test
node scripts/backend.js start
node scripts/backend.js web
node scripts/backend.js dev
```

직접 실행한 `backend.js`는 루트 `.env`를 읽지 않는다. `start`는 기존 DLL로 BE 두 개만, `web`은 에디터 번들을 포함한 기존 산출물로 화면까지 실행한다. `dev`는 BE를 빌드한 뒤 BE 두 개만 실행한다. `test`는 검증을 위해 명시적으로 빌드한다. 환경변수를 직접 주입하거나, 로컬 `.env`가 필요한 전체 실행은 `npm start`/`npm run dev`를 사용한다. Ctrl+C 또는 부모 stdin의 `shutdown`/EOF로 자체 생성한 서비스만 정상 종료한다. 실행 도구는 운영 서비스의 ready를 확인한 뒤 웹 포트를 연다. 관리자/유지보수 명령도 기존 DLL을 사용하므로 먼저 빌드해야 한다.

`COINHUNTER_BUILD_CONFIGURATION=Debug|Release`로 빌드/실행 구성을 선택한다. 기본은 Debug이며 빌드와 시작에 같은 값을 사용한다. 기존 `COINHUNTER_BUILD_ROOT`는 격리된 출력 루트를 선택한다. [전체 안내](../docs/build-and-run.md).

기존 서버는 `npm run start:legacy`로 명시적으로 실행할 수 있다. **구·신 서버를 같은 데이터의 작성자로 실행하지 않는다.** 새 기본 저장 경로는 기존 `data/accounts`, `data/maps`와 다르다. 자동으로 이전하거나 기존 계정을 이메일로 합치지 않는다.

## 프로젝트와 저장 경계

| 프로젝트                    | 역할                                                                        |
| --------------------------- | --------------------------------------------------------------------------- |
| `CoinHunter.Operations.Api` | Controller → 계정/세션/Google·맵·알고리즘·경기 업무 서비스 → 저장/실행 계약 |
| `CoinHunter.Execution.Host` | 수락 한도·엔진 프로세스·준비/시작/종료·결과 outbox·JSONL 조회/복구          |
| `CoinHunter.Contracts`      | 공개 API 목록, 내부 요청/결과, 버전 있는 프레임 DTO                         |
| `CoinHunter.Infrastructure` | 저장 인터페이스/파일 구현, 맵 검사, 설정/인증/상태 확인                     |
| `CoinHunter.Backend.Checks` | 외부 테스트 패키지 없는 C# 계약/저장/인증/복구 검사                         |

`CoinHunter.sln`을 Visual Studio에서 열어 각 서비스의 `Program.cs`와 `Controllers`, `Services`부터 확인할 수 있다. 각 서비스는 별도 진입점이다. `StorageSettings`, `IAccountStore`, `ISourceStore`, `IMapStore` 뒤에서 현재 파일 구현을 선택한다. DB 제품은 이번에 선택·설치하지 않았다.

| 기본 경로                                       | 보관 내용·작성자                                                   |
| ----------------------------------------------- | ------------------------------------------------------------------ |
| `data/backend/operations/accounts/store.json`   | 계정/신원·알고리즘 메타데이터·경기 요약/반영 상태; 운영 API만 작성 |
| `data/backend/operations/accounts/sources/*.js` | 알고리즘 원문·본인 이전 경기 사본; 불변 파일                       |
| `data/backend/operations/maps/`                 | 사용자 맵 버전·registry·게시/표시 순서                             |
| `data/backend/exchange/*.js`                    | 운영 → 실행 영역의 불변 코드 참조; sourceKey/길이/SHA-256 검증     |
| `data/backend/execution/games/`                 | 실행 요청·게임별 코드 사본·최종 결과/확인 상태                     |
| `data/backend/execution/journals/`              | 원본 JSONL·partial·완결 결과 receipt                               |

모두 Git에서 제외했다. 기본 샘플 맵과 프롬프트 규약은 빌드 시 기존 JS/문서에서 `contracts/generated/game-content.json`으로 생성한다. 수작업으로 수정하지 않는다. JSON/int[] 전송·대칭 랜덤 생성의 기존 브라우저 기능을 그대로 사용한다.

## 설정

| 환경변수                                                          | 용도/기본값                                                                     |
| ----------------------------------------------------------------- | ------------------------------------------------------------------------------- |
| `COINHUNTER_OPERATIONS_URL`                                       | 실행 도구의 운영 주소, `http://127.0.0.1:3101`                                  |
| `COINHUNTER_EXECUTION_URL`                                        | 실행 도구의 실행 관리 주소, `http://127.0.0.1:3102`                             |
| `COINHUNTER_PUBLIC_URL`                                           | 공개 origin. 기본 3000번, Google 모드에서는 callback origin                     |
| `PORT`                                                            | Google/공개 주소를 별도 지정하지 않았을 때 웹 포트                              |
| `COINHUNTER_INTERNAL_KEY`                                         | 32~256자 base64url. 두 BE에서 동일; 없으면 실행 도구가 임시 생성                |
| `Backend__RepositoryRoot`                                         | 저장소 절대 경로. 실행 도구가 설정                                              |
| `Backend__DataRoot` / `ExchangeRoot` / `ExecutionRoot`            | 위 세 저장 영역의 절대 경로 변경                                                |
| `Backend__NodeExecutable`                                         | Node 실행 파일, 기본 `node`                                                     |
| `Backend__TrustedProxies__0`                                      | 명시한 신뢰 proxy IP. 웹 실행 도구는 운영 API에만 `127.0.0.1` 설정              |
| `AUTH_MODE`                                                       | 로컬 Development의 기본 `mock`; `google`, `disabled` 지원. 운영 환경 mock 금지  |
| `GOOGLE_CLIENT_ID`, `GOOGLE_CLIENT_SECRET`, `GOOGLE_REDIRECT_URI` | Google 모드. callback은 공개 origin의 `/api/auth/google/callback`과 일치해야 함 |
| `GOOGLE_ALLOWED_DOMAINS`, `GOOGLE_ALLOWED_EMAILS`                 | 검증한 Google hd/이메일 허용 목록. HTTPS 운영에서는 설정 필수                   |

개별 IDE 실행은 `Backend:ListenUrl`, `PublicUrl`, `ExecutionUrl`과 같은 내부 키를 각 프로젝트의 무시된 `appsettings.Local.json` 또는 환경변수로 지정한다. 로컬 JSON은 publish에서 제외한다. launch profile은 Development만 선택하며 키를 담지 않는다. 이 로컬 구현의 내부 수신/연결은 loopback HTTP이며 원격 배치/TLS/키 교체는 실제 배포에서 별도로 검증한다.

인증 키/Google 토큰/코드 본문/OAuth query를 일반 요청 로그에 남기지 않는다. 세션은 운영 API의 메모리에서 12시간 보관하며 운영 API를 재시작하면 재로그인이 필요하다. Google state·브라우저 쿠키·PKCE·nonce·RSA 서명·issuer/audience/시간을 검증하고 email로 기존 계정에 자동 연결하지 않는다.

## 점검과 유지보수

- 두 서비스의 `/health/live`, `/health/ready`. ready는 `scope: business`, 실행 관리의 버전/업무 capability/내부 인증 연결을 확인하며 끊기면 운영 live 200, ready 503이다.
- Development의 운영 `GET /api/system/contracts`: 기존 공개 경로 목록. 실제 업무 경로를 501 placeholder로 처리하지 않는다.
- 동시 경기 4개, 경기당 1~4명, 동시 검사 2개/같은 소유자 1개, 동시 업로드 4개. SSE는 소유자 4개/전체 32개와 쓰기 기한으로 제한한다.
- 원문 파일 업로드의 제품 크기 상한은 두지 않는다. JSON 요청 64KiB/legacy source JSON 2MiB, 파일 스트리밍·디스크 여유 보호는 유지한다.
- 정상 턴 timeout은 500ms 실제 중단 후 같은 객체/프로세스로 계속한다. 엔진 준비/전체 종료 실패의 프로세스 정리와 구분한다.

운영 API를 종료한 뒤:

```sh
npm run admin:bootstrap -- <관리자 이메일> --provider google
npm run admin:grant -- <사용자 UUID>
npm run backend:maintenance -- inspect
npm run backend:maintenance -- reconcile
npm run backend:maintenance -- reconcile --apply
```

Google 관리자는 먼저 Google 로그인해 sub 신원을 등록한 계정이어야 한다. 빈 개발 저장소는 `--provider mock`으로 테스트 관리자를 만들 수 있다. 개인 이메일을 저장소에 넣지 않는다. `admin:*:legacy`는 구 Node 저장소용이다.

`reconcile`은 원문 참조 누락과 미참조 `.js`를 확인한다. `--apply`일 때만 미참조 원문을 삭제한다. 정상 저장에서 이전 원문을 즉시 삭제하지 않아 활성 읽기/사본과 경쟁하지 않으며 오프라인 정리로 회수한다. 실행 저널·완료 경기·exchange의 보유/계정 삭제 정책은 마지막 개인정보 운영 준비에서 확정하며 자동 만료를 약속하지 않는다.

검증 명령:

```sh
npm run backend:test
npm run backend:test:browser
npm run backend:test:motion
npm run backend:test:load
npm run engine:scheduling
node scripts/backend-launcher-smoke.js
node --test --test-concurrency=1 test
```

브라우저/부하 검사는 먼저 `backend:build`와 에디터 빌드가 필요하다. 테스트는 합성 계정·임시 디렉터리·임시 포트만 사용한다. 실제 Google 인증·사내 배포·DB 전환·컨테이너·개인정보 운영 준비는 [남은 작업](../docs/remaining-work.md)으로 구분한다.

턴 경계 끊김의 전달/표시 수정과 별도 빌드 검증은 [측정·적용 문서](../docs/game-motion-fix.md)를 참고한다. 개발 서버 실행 중에는 선택적 `COINHUNTER_BUILD_ROOT=artifacts/<별도 이름>`으로 빌드/테스트 출력을 분리할 수 있다. 실제 서비스 반영에는 서버 재시작이 필요하다.
