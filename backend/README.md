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

`backend/`에서 설치하고 빌드한다. Node.js와 .NET SDK 10이 필요하다. Windows는 Job Object, Linux는 위임된 cgroup v2를 실행 자원 제한으로 사용한다. [자원 설정](../docs/execution-resource-limits.md).

```sh
npm ci
npm run build
npm start
```

`npm start`는 `backend/.env`를 읽고 기존 DLL을 사용해 운영 API와 실행 관리를 시작한다. `npm run dev`는 빌드 후 실행하고 `npm test`는 .NET 검사를 수행한다. 브라우저 테스트에는 [독립 실행한 FE](../frontend/README.md)를 연결한다.

`COINHUNTER_BUILD_CONFIGURATION=Debug|Release`와 선택적인 `COINHUNTER_BUILD_ROOT`는 빌드와 시작에 같은 값을 사용한다. 기존 개발 데이터는 `.env.example`의 저장 경로 설정으로 연결할 수 있다. [빌드와 실행](../docs/build-and-run.md).

배포에는 `scripts/`, `node/`, `contracts/`, `shared/`, `samples/`, npm 실행 의존성, 세 서비스의 .NET DLL과 해당 출력 폴더의 파일을 포함한다. BE에서 계정·경기·지도·코드를 관리하며 FE는 자체 패키지에 배포한다.

## 프로젝트와 저장 경계

| 프로젝트                    | 역할                                                                        |
| --------------------------- | --------------------------------------------------------------------------- |
| `CoinHunter.Operations.Api` | Controller → 계정/세션/Google·맵·알고리즘·경기 업무 서비스 → 저장/실행 계약 |
| `CoinHunter.Execution.Host` | 수락 한도·엔진 프로세스·준비/시작/종료·결과 outbox·JSONL 조회/복구          |
| `CoinHunter.Contracts`      | 공개 API 목록, 내부 요청/결과, 버전 있는 프레임 DTO                         |
| `CoinHunter.Infrastructure` | 저장 인터페이스/파일 구현, 맵 검사, 설정/인증/상태 확인                     |
| `CoinHunter.Backend.Checks` | 외부 테스트 패키지 없는 C# 계약/저장/인증/복구 검사                         |

`CoinHunter.sln`을 Visual Studio에서 열어 각 서비스의 `Program.cs`와 `Controllers`, `Services`부터 확인할 수 있다. 각 서비스는 별도 진입점이다. `IAccountStore`, `ISourceStore`, `IMapStore`는 운영 데이터 저장을, `IGameRecordStore`는 실행 기록 저장을 담당한다. 운영 DB와 게임 DB는 각각 독립된 PostgreSQL 연결 또는 개발용 파일 어댑터를 선택한다.

| 기본 경로                                       | 보관 내용·작성자                                                   |
| ----------------------------------------------- | ------------------------------------------------------------------ |
| `data/operations/accounts/store.json`   | 계정/신원·알고리즘 메타데이터·경기 요약/반영 상태; 운영 API만 작성 |
| `data/operations/accounts/sources/*.js` | 알고리즘 원문·본인 이전 경기 사본; 불변 파일                       |
| `data/operations/maps/`                 | 사용자 맵 버전·registry·게시/표시 순서                             |
| `data/exchange/*.js`                    | 운영 → 실행 영역의 불변 코드 참조; sourceKey/길이/SHA-256 검증     |
| `data/execution/games/`                 | 실행 요청·게임별 코드 사본·최종 결과/확인 상태                     |
| `data/execution/journals/`              | 원본 JSONL·partial·완결 결과 receipt                               |
| `data/execution/game-record-store/`     | 파일 개발 어댑터의 경기 기록과 적재 확인 순번                     |

모두 Git에서 제외했다. 기본 샘플 맵과 프롬프트 규약은 빌드 시 기존 JS/문서에서 `contracts/generated/game-content.json`으로 생성한다. 수작업으로 수정하지 않는다. JSON/int[] 전송·대칭 랜덤 생성의 기존 브라우저 기능을 그대로 사용한다.

## 설정

| 환경변수                                                          | 용도/기본값                                                                     |
| ----------------------------------------------------------------- | ------------------------------------------------------------------------------- |
| `COINHUNTER_OPERATIONS_URL`                                       | 실행 도구의 운영 주소, `http://127.0.0.1:3101`                                  |
| `COINHUNTER_EXECUTION_URL`                                        | 실행 도구의 실행 관리 주소, `http://127.0.0.1:3102`                             |
| `COINHUNTER_PUBLIC_URL`                                           | 공개 origin. 기본 3000번, Google 모드에서는 callback origin                     |
| `PORT`                                                            | Google/공개 주소를 별도 지정하지 않았을 때 웹 포트                              |
| `COINHUNTER_INTERNAL_KEY`                                         | 32~256자 base64url. 두 BE에서 동일; 없으면 실행 도구가 임시 생성                |
| `Backend__Root` | BE 패키지 절대 경로. 실행 도구가 설정 |
| `Backend__DataRoot` / `ExchangeRoot` / `ExecutionRoot`            | 위 세 저장 영역의 절대 경로 변경                                                |
| `Backend__NodeExecutable`                                         | Node 실행 파일, 기본 `node`                                                     |
| `Backend__ReplayIndexCacheBytes`                                  | 검증된 리플레이 인덱스 캐시 메모리 목표값, 기본 134217728바이트(128 MiB)          |
| `Backend__ReplayIndexBuildConcurrency`                            | 서로 다른 경기의 리플레이 인덱스 동시 생성 수, 기본 3                              |
| `Backend__TrustedProxies__0`                                      | 명시한 신뢰 proxy IP. 웹 실행 도구는 운영 API에만 `127.0.0.1` 설정              |
| `AUTH_MODE`                                                       | 로컬 Development의 기본 `mock`; `google`, `disabled` 지원. 운영 환경 mock 금지  |
| `GOOGLE_CLIENT_ID`, `GOOGLE_CLIENT_SECRET`, `GOOGLE_REDIRECT_URI` | Google 모드. callback은 공개 origin의 `/api/auth/google/callback`과 일치해야 함 |
| `GOOGLE_ALLOWED_DOMAINS`, `GOOGLE_ALLOWED_EMAILS`                 | 검증한 Google hd/이메일 허용 목록. HTTPS 운영에서는 설정 필수                   |

개별 IDE 실행은 각 프로젝트의 무시된 `appsettings.Local.json`이나 환경변수로 설정한다. 다른 호스트에 FE를 배치할 때는 `COINHUNTER_OPERATIONS_URL`을 내부 운영 주소로 정하고 `Backend__AllowRemoteOperations=true`와 `Backend__TrustedProxies__0`에 FE의 실제 송신 IP를 설정한다. 공개 진입점은 HTTPS를 사용하고 실행 관리 주소는 BE의 루프백을 사용한다.

인증 키/Google 토큰/코드 본문/OAuth query를 일반 요청 로그에 남기지 않는다. 세션은 운영 API의 메모리에서 12시간 보관하며 운영 API를 재시작하면 재로그인이 필요하다. Google state·브라우저 쿠키·PKCE·nonce·RSA 서명·issuer/audience/시간을 검증하고 email로 기존 계정에 자동 연결하지 않는다.

### 독립 게임 DB

게임 DB는 Execution.Host에서 사용하는 별도 PostgreSQL 데이터베이스다. 운영 DB와 스키마 적용 이력을 공유하지 않는다. 실행 요청의 맵 배열·설정 스냅샷, 참가자·소스 참조, 턴·개별 호출시간, 결과 버전별 점수·합계, 저널 적재 순번을 보관한다. 사용자 알고리즘 원본과 리플레이용 전체 이벤트는 파일에 보관한다.

개발에서는 `backend/appsettings.dev.json`의 `ConnectionStrings:Games`에 게임 전용 연결 문자열을 지정한다. 이 파일은 Git에서 제외한다. 배포에서는 실행 호스트의 `ConnectionStrings__Games` 환경변수에 운영 비밀 저장소에서 주입한 값을 사용한다. `Backend__GameStore=file`은 기본 개발 설정이며, `Backend__GameStore=postgresql`을 지정하면 실행 호스트 시작 시 연결과 스키마를 검증한다.

로컬 PostgreSQL 인스턴스에 별도 데이터베이스와 소유자를 준비한 뒤 다음 명령을 저장소 루트에서 실행한다. 스키마 변경이나 가져오기 동안 Execution.Host를 종료해둔다.

```powershell
npm --prefix backend run maintenance -- games-status
npm --prefix backend run maintenance -- migrate-games
$env:Backend__GameStore = "postgresql"
npm --prefix backend run maintenance -- import-games
```

`games-status`는 게임 DB 스키마 버전, `migrate-games`는 누락된 마이그레이션, `import-games`는 실시간 수집 도입 이전의 실행 요청 및 JSONL·결과 파일을 선택된 저장소에 적재한다. 가져오기는 원본 파일을 수정하지 않으며 동일한 기록을 다시 가져오면 중복 적재 없이 확인한다. 예전 경기의 공식 계측값·호스트 환경·절대 시작 및 종료 시각이 없으면 NULL로 보존하고, 당시 저널의 상대 이벤트 시간을 별도로 유지한다. 가져온 결과는 imported 상태로 저장한다.

신규 경기는 자동 적재된다. 실행 호스트의 데이터 경로 아래 `private-journals`에 모든 참가자의 비공개 JSONL 및 종료 receipt를 보관한다. 기존 `journals`는 사용자에게 제공되는 기록이며 공개 대결 상대의 진단 및 계측을 제한한다. 배포 시 비공개 저널과 실행 요청·상태 파일 경로도 영속 볼륨에 두어야 DB 장애 및 재기동 후 적재를 재개할 수 있다.

실행 환경에는 엔진 패키지 버전, Node.js 버전, OS 및 호스트 사양을 기록한다. 배포 버전 ID를 기록하려면 실행 호스트의 `Backend__EngineVersion`을 설정한다.

게임 DB 트랜잭션은 `GameRecordIngestion`에서 처리한다. 엔진이 디스크 동기화한 순번을 넘으면 해당 순번까지 배치 적재하고, 종료 receipt·완료된 턴의 점수·참가자별 시간 집계가 일치하면 verified 결과를 확정한다. 미검증 기록은 imported 상태와 내부 적재 상태를 통해 확인할 수 있다. DB 미응답 시 저널에 기록된 내용을 재처리한다.

게임 DB 스키마 v3은 적재 상태, 오류 사유, 마지막 갱신 시각과 완결 기록 식별 정보를 영속화한다. 기존 v2 게임 DB는 실행 호스트를 종료한 후 `npm --prefix backend run maintenance -- migrate-games`로 올린다. 기존 검증 결과는 새 검증 기준으로 한 번 재확인하며, 확인 전 또는 충돌 상태의 통지는 보류한다. 과거 복구 실패로 정상 완료된 경기가 실패 결과로 기록된 경우 원래 버전을 보존하고 검증된 복구 결과에 새 버전을 할당한다.

개별 호출의 중복과 턴 상태 전이는 배치 구성 전에 검증한다. 종료 상태 파일 저장 실패 시에도 DB 적재 서비스에는 종료가 전달되며 상태 파일은 별도로 재시도한다. 재기동 시 사용자용 기록이 손상된 게임은 비공개 receipt 또는 영속 최종 점수 이벤트로 복구하고, 복구할 수 없는 실행 요청은 ID 단위로 격리한다. 완결 상태·DB 순번·종료 receipt와 파일 보관 정보가 일치하는 경기에서는 적재를 다시 수행하지 않는다. DB 장애 중에는 로컬 적재 상태 파일을 사용하고 연결 복구 후 DB 상태를 갱신한다.

Execution.Host의 서비스 인증이 필요한 내부 조회 API는 다음과 같다.

| 경로 (GET) | 용도 |
| --- | --- |
| `/internal/v1/game-records?state=finished&offset=0&limit=100` | 실행 상태별 목록과 적재 상태 |
| `/internal/v1/game-records/{id}` | 참가자·실행 환경·마지막 적재 순번 |
| `/internal/v1/game-records/{id}/calls?playerId=0&afterCall=0` | 개별 MoveNext 호출 기록. callId로 단일 호출 조회 가능 |
| `/internal/v1/game-records/{id}/turns?playerId=0&afterTurn=0` | 턴별 행동·점수 기록 |
| `/internal/v1/game-records/{id}/results?version=1` | 지정 버전의 결과와 검증·적재 상태. version 생략 시 최신 결과 |
| `/internal/v1/game-records/notifications?tournamentOnly=true` | 수신 확인이 없는 결과 통지. tournamentOnly 생략 시 전체 경기 |

운영 서비스의 `TournamentCoordinator`는 대회 경기 통지를 조회하고, 정확한 결과 버전·실행 요청을 대조하여 운영 DB에 채택한 후 `POST /internal/v1/game-records/notifications/ack`에 조회한 통지 객체를 보내 수신을 확인한다. 동일한 확인을 재전송해도 결과 및 통지 ID는 보존된다. 시간이 누락되더라도 영속 종료 이벤트와 턴 기록으로 점수가 검증된 경기에는 `ScoreVerified`를 기록한다.

공식 리플레이는 게임 DB에 적재한 이벤트별 SHA-256과 `private-journals`의 원본 기록을 대조한 후 제한된 공개 프레임을 제공한다. 인덱스는 메모리 사용량을 기준으로 관리하고 경기별로 공유하며, 일시적인 읽기 오류가 발생하면 후속 요청에서 재생성을 시도한다. 공식 리플레이를 제공하는 기간에는 게임 DB와 비공개 저널을 함께 보관해야 한다. 일반 플레이, 실시간 관전, 리플레이는 각각 독립된 HTTP 연결 한도를 사용하며 같은 경기의 실시간 관전 상태는 관전자 간에 공유한다.

대회 운영 스키마 v7은 `tournaments`, `tournament_execution_refs`, `tournament_notice_receipts`를 추가한다. v8은 `finalization_pending`과 조회 인덱스를 추가하여 이전에 종료된 실행의 종료 확인 및 임시 코드 정리를 복구한다. v9는 대회 홈 배너를 관리하며 v10은 반복 제출 요청 ID를 `tournament_submission_aliases`에 분리한다. v11은 출전본 제출 이력을 `tournament_submission_history`에 저장하고 대회 본체에 현재 출전 수신증과 마지막 접수 순번을 유지한다. 경기 복구·결과 변경 이력은 기존 대회 레코드에 보관한다. `npm --prefix backend run maintenance -- migrate-postgres`로 적용하며 게임 DB 스키마는 v3이다. 고정 출전 파일은 운영 데이터 경로 아래 `tournament-sources`에서 관리하므로 운영 DB와 원문 보관 경로를 함께 백업한다. 대회별 메모리·CPU·프로세스 그룹은 `Backend:Tournaments:GameMemoryMiB`(4096), `GameCpuRate`(10000), `GameProcesses`(Windows 5/Linux 640) 설정을 적용한다. `Backend:Tournaments:AutomaticRecoveryRetries`의 기본값은 1이다. 개최·복구 및 백업·복원 절차는 [이벤트전 운영 절차](../docs/event-tournament-operations-runbook.md)를 참고한다.

대회 준비 요청은 실행 ID를 영속 등록한 직후 202와 현재 상태를 반환한다. 운영 서비스는 상태 조회로 준비 완료를 확인한 뒤 시작을 요청한다. 대회 전체 준비에 대한 20초/120초 고정 기한은 제거했으며 컴파일·개별 실행기 및 호출의 자원 제한과 감시, 명시적 중단 및 서비스 종료는 적용된다. 일반 경기 준비의 기존 API 경로는 JS 20초/C# 120초 기한을 사용한다. 공식 결과 수신 확인과 실행 종료 확인·임시 코드 정리는 별도 재시도로 처리한다. 영구적인 준비 오류는 입력 또는 자원 설정 확인이 필요한 상태로 기록하며, 종료가 확인된 실행의 교환 파일을 정리한다.

이벤트전 운영 스키마 v9부터 홈 배너 선택을 `tournament_home_banner`에 저장한다. 운영 대회 JSONB에 모집 설정, 전용 맵, 제출 영수증, 조기·마감 확정 상태를 보관한다. `/admin/tournaments`의 관리자 API에서만 전용 맵·시험 경기 기록을 제공한다. `/events/{id}`는 사용자 인증 후 모집 정보와 본인의 확정 출전본 메타데이터에 접근한다. 동시 제출은 운영 DB 트랜잭션에서 순번을 배정하고 마감 시 선택된 버전을 잠근다. 대회 배너 및 시험 실행 경로도 기존 인증을 사용한다.

2-A의 SQL 조회 예시는 다음과 같다.

```sql
SELECT execution_id, mode, state, created_at FROM coinhunter_games.executions ORDER BY created_at DESC;
SELECT player_id, turn, call_id, outcome, invoked, elapsed_ns
FROM coinhunter_games.move_calls WHERE execution_id = '<execution UUID>' ORDER BY player_id, call_id;
SELECT player_id, score, measured, unknown, total_ns
FROM coinhunter_games.participant_results WHERE execution_id = '<execution UUID>' AND result_version = 1;
```

신규 경기의 지속적인 비동기 DB 적재와 내부 조회 API는 이벤트전 2-B에서 연결한다. 자세한 작업 범위는 [이벤트전 구현 계획](../docs/event-tournament-implementation-plan.md)에 정리했다.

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
npm run maintenance -- inspect
npm run maintenance -- reconcile
npm run maintenance -- reconcile --apply
```

Google 관리자는 먼저 Google 로그인해 sub 신원을 등록한 계정이어야 한다. 빈 개발 저장소는 `--provider mock`으로 테스트 관리자를 만들 수 있다. 개인 이메일을 저장소에 넣지 않는다. `admin:*:legacy`는 구 Node 저장소용이다.

`reconcile`은 원문 참조 누락과 미참조 `.js`를 확인한다. `--apply`일 때만 미참조 원문을 삭제한다. 정상 저장에서 이전 원문을 즉시 삭제하지 않아 활성 읽기/사본과 경쟁하지 않으며 오프라인 정리로 회수한다. 실행 저널·완료 경기·exchange의 보유/계정 삭제 정책은 마지막 개인정보 운영 준비에서 확정하며 자동 만료를 약속하지 않는다.

BE 검증은 `npm test`로 실행한다. 두 서비스를 함께 검증할 때는 저장소 루트에서 실행한다.

```sh
npm --prefix integration run backend:test
npm --prefix integration run backend:test:browser
npm --prefix integration run test:split
```

브라우저/부하 검사는 먼저 `backend:build`와 에디터 빌드가 필요하다. 테스트는 합성 계정·임시 디렉터리·임시 포트만 사용한다. 실제 Google 인증·사내 배포·DB 전환·컨테이너·개인정보 운영 준비는 [남은 작업](../docs/remaining-work.md)으로 구분한다.

턴 경계 끊김의 전달/표시 수정과 별도 빌드 검증은 [측정·적용 문서](../docs/game-motion-fix.md)를 참고한다. 개발 서버 실행 중에는 선택적 `COINHUNTER_BUILD_ROOT=artifacts/<별도 이름>`으로 빌드/테스트 출력을 분리할 수 있다. 실제 서비스 반영에는 서버 재시작이 필요하다.
