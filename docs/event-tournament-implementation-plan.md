# 코인헌터 이벤트전 구현 계획

2026-12-20 · v1.0 · 구현 착수 전 · [HTML로 보기](event-tournament-implementation-plan.html) · [이벤트전 기획 확정본](event-tournament-plan.md)

첫 배포는 사내 로그인 사용자와 JavaScript·C# 출전본을 대상으로 한다. 첫 작업은 공식 호출시간 계측이다. 사용자 코드의 실행 속도가 판정에 쓰이는 지점부터 검증한 뒤, 운영 DB와 대진 편성을 연결한다.

## 서비스별 책임

운영 BE(.NET)는 모집·버전 고정·대진·판정·진출을 관리한다. 실행 호스트는 경기 예약과 복구를, Node.js 게임 엔진은 턴과 점수 집계를 맡는다. 언어별 실행기는 사용자 함수의 호출시간을 측정한다. FE는 운영 API와 경기 이벤트를 읽어 대진표·보드·리플레이를 그린다.

## 작업 순서

| 단계 | 산출물 | 선행 작업 |
| --- | --- | --- |
| 1 | 공식 호출시간을 두 언어에서 같은 경계로 측정 | 선행 없음 |
| 2 | 대회 데이터를 보관하고 공식 실행을 복구 | 1단계 계약 |
| 3 | 대회 설정·비공개 맵·참가 접수 | 2단계 |
| 4 | 예선 선발과 본선 대진 편성 | 2·3단계 |
| 5 | 본선 진행·결정전·다음 조 배정 | 1·2·4단계 |
| 6 | 대회 페이지·중계·리플레이 연결 | 3단계부터 화면 개발, 4·5단계 결과와 통합 |
| 7 | 대회 운영 리허설과 배포 검증 | 1~6단계 |

첫 검토 단위는 ① 두 실행기의 호출 경계 및 공통 계약, ② 엔진 집계와 기존 게임 호환 검증이다. 두 변경을 확인한 뒤 2단계의 저장 마이그레이션에 착수한다. 각 단계는 아래 완료 기준으로 개별 검토하며 마지막에는 실제 두 언어와 PostgreSQL을 함께 사용한다.

## 1단계 · 공식 호출시간을 두 언어에서 같은 경계로 측정

담당: 실행기 · Node 게임 엔진 / 의존: 선행 없음

### 구현할 내용

- JS는 QuickJS 내부에서 사용자 moveNext를 호출하는 자리, C#은 입력 배열 복사가 끝나고 MoveNext 대리자를 호출하는 자리에 신뢰할 수 있는 단조 시계를 연결한다. 기존 IPC 왕복시간·호출 예산 측정과 필드를 분리한다.
- 호출 직전과 반환·종료 직후의 차이를 공통 정수 단위(ns)로 전달한다. 시계 자체의 해상도도 남긴다. 타임아웃으로 종료 시각을 관측할 수 없으면 계측 누락으로 기록한다. 사용자 코드나 사용자 출력이 시간을 공급하지 않는다.
- 계약에 실행 시도·플레이어·턴·호출 식별자, 호출 여부, 종료 상태, 경과시간을 추가한다. 엔진은 중복 없는 호출 수와 계측 완료 수·합계를 보관한다. 경기 중 이동과 독립 턴, 500ms 제한을 유지한다.

### 완료 기준

- 동일한 가상 시계 사례로 두 언어의 성공·반환 -1·예외·시간 초과·무호출을 대조한다. 입력 준비와 결과 전송에만 넣은 지연은 합계에 들어가지 않아야 한다. 공식 경기에는 실행기 버전과 호스트 사양을 기록하고, 동시 경기 수를 바꿔 반복 측정한 편차를 리허설에서 확인한다.
- JS 대 C# 실제 한 경기에서 합계와 개별 기록을 대조한다. 시간 부재·0·중복을 구별하고, 과거 기록은 기존 게임에서 계속 읽힌다.

### 현재 저장소의 시작 지점

- [backend/contracts/runner-contract-v1.json](../backend/contracts/runner-contract-v1.json)
- [backend/node/src/runtime/sandbox.js](../backend/node/src/runtime/sandbox.js)
- [backend/src/CoinHunter.CSharp.Analysis/CSharpCandidate.cs](../backend/src/CoinHunter.CSharp.Analysis/CSharpCandidate.cs)
- [backend/node/src/game/match.js](../backend/node/src/game/match.js)
- [integration/test/runner-contract.test.js](../integration/test/runner-contract.test.js)

## 2단계 · 대회 데이터를 보관하고 공식 실행을 복구

담당: 운영 BE · 실행 호스트 · 저장소 / 의존: 1단계 계약

### 구현할 내용

- 대회, 참가·출전본, 라운드·조·차전·진출 슬롯, 맵 배정, 실행 시도, 확정 결과, 판정 근거를 운영 저장소에 추가한다. 파일 어댑터와 PostgreSQL 마이그레이션에 같은 제약을 적용한다. 출전본 원문은 변경 불가 파일로 보관하고 DB에는 버전 참조를 둔다.
- 공식 차전과 실행 시도를 구분한다. 실행 호스트가 종료 기록에 점수·시간 집계·마지막 저널 순번을 영속화하고, 운영 BE가 한 트랜잭션에서 유효 결과 및 후속 슬롯을 반영한다. 각 턴의 상세 기록은 기존 JSONL 수집 경로에 남긴다.
- 복구 시 영속 결과와 저널부터 대조한다. 실행이 살아 있으면 재연결하고, 중단 확인 후 이전 시도의 권한을 회수한 뒤 같은 조건으로 재실행한다. 계측 복구가 실패하면 기획에 지정된 차전만 대체한다.

### 완료 기준

- 종료 기록 저장 직후·운영 DB 반영 직후 각각 재기동하고 동일 종료 통지를 두 번 보내도 한 번만 진출한다. 중단 시도의 늦은 응답은 배제한다.
- 파일·PostgreSQL 양쪽에서 재개한 결과가 같고, 기존 개인 코드의 편집·삭제와 서비스 재시작 이후에도 고정된 출전본과 맵이 남는다.

### 현재 저장소의 시작 지점

- [backend/src/CoinHunter.Infrastructure/Storage/OperationsRecords.cs](../backend/src/CoinHunter.Infrastructure/Storage/OperationsRecords.cs)
- [backend/src/CoinHunter.Infrastructure/Storage/PostgreSqlMigrations.cs](../backend/src/CoinHunter.Infrastructure/Storage/PostgreSqlMigrations.cs)
- [backend/src/CoinHunter.Execution.Host/Services/JournalRecovery.cs](../backend/src/CoinHunter.Execution.Host/Services/JournalRecovery.cs)
- [backend/node/src/execution/jsonl-collector.js](../backend/node/src/execution/jsonl-collector.js)
- [integration/test/execution-collector.test.js](../integration/test/execution-collector.test.js)

## 3단계 · 대회 설정·비공개 맵·참가 접수

담당: 운영 BE · 관리자 · 로그인 / 의존: 2단계

### 구현할 내용

- 관리자가 대회, 일정, 차전별 맵·옵션, 결정전 맵 풀, 홈 배너를 구성한다. 대회 전용 맵과 테스트 실행은 일반 맵 목록·정적 다운로드·공식 결과에서 분리한다. 배너 게시와 대회 자체의 공개 상태를 따로 관리한다.
- 기존 계정으로 검사를 통과한 본인 JS/C# 버전을 제출한다. 서버 기준 마감, 조기 확정, 제출 요청 재시도, 대회별 접수 순번과 최종 버전 고정을 구현한다. 마감 이후 실제 확정 인원만 편성에 넘긴다.
- 이벤트 직접 주소의 로그인 복귀와 관리자 전용 테스트를 연결한다. 관전자·참가자의 로그아웃과 공식 경기 소유권을 분리한다.

### 완료 기준

- 두 동시 제출, 마감 직전 교체·직후 거부, 조기 확정 후 변경 거부를 확인한다. 같은 제출 재시도에는 같은 접수 순번이 남는다.
- 관리자 테스트 후에도 공개 전 맵·로그·리플레이가 일반 사용자에게 보이지 않는다. 배너 교체 후에도 기존 대회 주소와 로그인 복귀가 동작한다.

### 현재 저장소의 시작 지점

- [backend/src/CoinHunter.Operations.Api/Services/GoogleAuthentication.cs](../backend/src/CoinHunter.Operations.Api/Services/GoogleAuthentication.cs)
- [backend/src/CoinHunter.Operations.Api/Services/MatchService.cs](../backend/src/CoinHunter.Operations.Api/Services/MatchService.cs)
- [frontend/public/entry.js](../frontend/public/entry.js)
- [frontend/public/home.html](../frontend/public/home.html)

## 4단계 · 예선 선발과 본선 대진 편성

담당: 운영 BE · 경기 예약 / 의존: 2·3단계

### 구현할 내용

- 마감 인원을 기준으로 미개최·본선 직행·전원 예선을 선택한다. 예선은 동일한 맵·옵션·봇 3개 버전·자리·시드를 고정하고 실행 호스트의 동시 실행 한도에 따라 예약한다.
- 전원 완료 후 실참가자 점수로 상위 64명을 선발한다. 경계 동점 집단만 유효 시간 합과 접수 순번으로 가른다. 기록 보완으로 점수가 바뀌면 선발표를 다시 계산한다.
- 최종 인원 기준 조별 실참가자·봇·진출자 수와 다음 조 슬롯을 관리자가 미리 본다. 빈 슬롯·중복 진출·결승 인원·차전별 맵 수량 및 중복을 검사하고 대진을 확정한다.

### 완료 기준

- 7·8·9·15·17·64·65명으로 편성한다. 65명에서 한 명당 예선이 한 번만 유효하고, 64위에서 점수·시간 모두 동률인 두 명은 접수 순서로 갈린다.
- 65명 이상 분할 실행·중간 재시작에서도 동일한 설정을 사용한다. 탈락권 동률에는 추가 경기가 없고 예선 미확정 중에는 본선을 시작하지 않는다.

### 현재 저장소의 시작 지점

- [backend/src/CoinHunter.Execution.Host/Services/ExecutionManager.cs](../backend/src/CoinHunter.Execution.Host/Services/ExecutionManager.cs)
- [backend/src/CoinHunter.Operations.Api/Services/MatchService.cs](../backend/src/CoinHunter.Operations.Api/Services/MatchService.cs)

## 5단계 · 본선 진행·결정전·다음 조 배정

담당: 운영 BE · 규칙 및 판정 / 의존: 1·2·4단계

### 구현할 내용

- 조마다 16강 1차전, 8강 2차전, 4강·결승 3차전을 편성하고 실참가자의 합산 점수로 진출권을 배정한다. 결승 외 빈자리는 봇으로 채운다. 같은 라운드·차전은 같은 맵, 다른 차전과 각 결정전은 고유 맵 버전을 쓴다.
- 진출선 또는 다음 자리 배정에 영향을 주는 동점자만 결정전 한 번을 치른다. 결정전 점수, 해당 결정전의 유효 호출시간 합, 최종 버전 접수 순서로 필요한 자리만 채운다.
- 판정 결과에 실제 사용한 근거와 유효 시도를 보관한다. 기록 누락은 동률로 간주하지 않는다. 장애 재실행은 같은 차전의 대체 시도로 처리한다.

### 완료 기준

- 100·80·80·60점에서 80점 두 사람과 봇 두 개만 결정전에 들어간다. 3·4인 동점, 봇이 1위인 경우, 결승 1:1 및 접수 순번까지 쓰는 결승을 검증한다.
- 결승 3차전 장애 시 1·2차전은 보존된다. 시간 비교가 필요 없는 조는 즉시 확정되고 계측 누락·결정전 대기·확정이 구별된다.

### 현재 저장소의 시작 지점

- [backend/node/src/game/match.js](../backend/node/src/game/match.js)
- [backend/src/CoinHunter.Operations.Api/Controllers/MatchesController.cs](../backend/src/CoinHunter.Operations.Api/Controllers/MatchesController.cs)
- [integration/test/match-lifecycle.test.js](../integration/test/match-lifecycle.test.js)

## 6단계 · 대회 페이지·중계·리플레이 연결

담당: FE · 운영 조회 API / 의존: 3단계부터 화면 개발, 4·5단계 결과와 통합

### 구현할 내용

- 홈 배너 → 대회 전용 페이지에서 모집·미개최·예선 진행/결과·본선·종료 상태에 맞는 행동을 제공한다. 대진표에 내 경로, 봇, 차전별 점수, 다음 자리와 판정 근거를 표시한다.
- 진행 중·종료 경기 목록을 분리한다. 진행 중엔 현재 보드·점수를 구독하고, 종료 후에는 유효 시도의 저널과 스냅샷으로 타임라인 탐색·재생을 제공한다. 공통 중계·리플레이 기능은 래더 출시와 별도로 구현·재사용한다.
- 조회 응답은 닉네임·표시 이름·언어·공식 상태 및 결과만 필요한 범위로 구성한다. 맵은 해당 라운드·차전의 첫 공식 시작 이후 실제 관전에서 보인다. 소스·디버그 출력·관리자 시험 기록은 공개 응답에서 제외한다.

### 완료 기준

- 참가자와 관람자가 ‘65명 중 48명 완료’에서 예선 결과, 내 대진, 결승 리플레이로 이동한다. 휴대폰에서도 각 조와 진출 근거를 확인할 수 있다.
- 라이브 재접속 시 현재 경기로 복귀한다. 완료 리플레이의 처음·중간·끝으로 이동해 점수와 보드가 일치하는지 확인한다. 미래 차전 데이터는 페이지와 응답에 없어야 한다.

### 현재 저장소의 시작 지점

- [frontend/public/home.html](../frontend/public/home.html)
- [frontend/public/entry.js](../frontend/public/entry.js)
- [backend/node/src/execution/engine-host.js](../backend/node/src/execution/engine-host.js)
- [integration/scripts/backend-browser-smoke.js](../integration/scripts/backend-browser-smoke.js)

## 7단계 · 대회 운영 리허설과 배포 검증

담당: 관리자 · 통합 검증 / 의존: 1~6단계

### 구현할 내용

- 관리 화면에서 대기열, 마지막 완료 차전, 계측 누락, 재연결·기술 재실행과 판정 사유를 확인한다. 복구 작업과 결과 변경 이력을 남긴다.
- 파일 모드와 로컬 PostgreSQL에서 마이그레이션과 종전 데이터 보존을 점검한다. DB, 출전본, 맵, 경기 저널을 함께 복원해 종료한 경기 리플레이까지 대조한다.
- JS/C# 혼합 8명 대회와 동시 실행 한도를 넘는 65명 대회를 모집부터 폐회까지 리허설한다. 운영 동시 경기 수는 이때 측정한 호스트 용량으로 정한다.

### 완료 기준

- 배너 게시 → 참가 → 마감 → 예선/본선 → 장애 복구 → 우승 확정 → 리플레이를 일반·관리자 계정 양쪽에서 재현한다.
- 운영자에게 개최 전 점검표와 복구 절차, 마이그레이션·복원 결과를 인계한다. 모든 공식 차전에 유효 결과가 한 건이며 리플레이 점수와 최종 대진표가 일치한다.

### 현재 저장소의 시작 지점

- [backend/tests/CoinHunter.Backend.Checks/PostgreSqlMigrationChecks.cs](../backend/tests/CoinHunter.Backend.Checks/PostgreSqlMigrationChecks.cs)
- [integration/scripts/backend-browser-smoke.js](../integration/scripts/backend-browser-smoke.js)
- [integration/test/execution-collector.test.js](../integration/test/execution-collector.test.js)
