# 코인헌터 이벤트전 구현 계획

2026-12-24 · v1.5 · 1~7단계 로컬 구현·검증 완료 · [HTML로 보기](event-tournament-implementation-plan.html) · [이벤트전 기획 확정본](event-tournament-plan.md) · [운영 절차](event-tournament-operations-runbook.md)

첫 배포는 사내 로그인 사용자와 JavaScript·C# 출전본을 대상으로 한다. 첫 작업은 공식 호출시간 계측이다. 사용자 코드의 실행 속도가 판정에 쓰이는 지점부터 검증한 뒤, 독립 게임 DB에 호출·경기 데이터를 저장하고 운영 DB와 대진 편성을 연결한다.

## 서비스별 책임

운영 BE(.NET)는 모집·버전 고정·대진·판정·진출을 관리한다. 실행 호스트는 경기 예약과 복구를, Node.js 게임 엔진은 턴과 점수 집계를 맡는다. 언어별 실행기는 사용자 함수의 호출시간을 측정한다. 게임 DB는 Execution.Host가 소유하고 운영 DB는 Operations.Api가 소유한다. FE는 운영 API와 경기 이벤트를 읽어 대진표·보드·리플레이를 그린다.

## 작업 순서

| 단계 | 산출물 | 선행 작업 |
| --- | --- | --- |
| 1 | 공식 호출시간을 두 언어에서 같은 경계로 측정 | 선행 없음 |
| 2 | 독립 게임 DB 구축(2-A·2-B) → 대회 운영 DB와 공식 결과 연결(2-C) | 1단계 계약 |
| 3 | 대회 설정·비공개 맵·참가 접수 | 2단계 |
| 4 | 예선 선발과 본선 대진 편성 | 2·3단계 |
| 5 | 본선 진행·결정전·다음 조 배정 | 1·2·4단계 |
| 6 | 대회 페이지·중계·리플레이 연결 | 3단계부터 화면 개발, 4·5단계 결과와 통합 |
| 7 | 대회 운영 리허설과 배포 검증 | 1~6단계 |

1단계 계측 구현과 혼합 경기 검증, 2-A 게임 DB 기반 및 기존 경기 가져오기, 2-B 신규 경기의 비동기 적재·복구·조회·통지 조회, 2-C 대회 운영 데이터와 공식 결과 반영, 3단계 대회 설정·비공개 맵·참가 접수, 4단계 예선 선발과 본선 대진 편성, 5단계 본선 진행·결정전·다음 조 배정, 6단계 대회 페이지·중계·리플레이 연결, 7단계 관리자 운영 현황·복구 이력 및 로컬 리허설을 완료했다. 사내 실제 배포 환경의 최종 검증은 운영 서버 구성 이후 수행한다.

## 1단계 · 공식 호출시간을 두 언어에서 같은 경계로 측정

담당: 실행기 · Node 게임 엔진 / 의존: 선행 없음

### 구현할 내용

- JS는 QuickJS 내부에서 사용자 moveNext를 호출하는 자리, C#은 입력 배열 복사가 끝나고 MoveNext 대리자를 호출하는 자리에 신뢰할 수 있는 단조 시계를 연결한다. 기존 IPC 왕복시간·호출 예산 측정과 필드를 분리한다.
- 호출 직전과 반환·종료 직후의 차이를 공통 정수 단위(ns)로 전달한다. 시계 카운터의 초당 단위 수도 남긴다. 타임아웃으로 종료 시각을 관측할 수 없으면 계측 누락으로 기록한다. 사용자 코드나 사용자 출력이 시간을 공급하지 않는다.
- 계약에 실행 시도·플레이어·턴·호출 식별자, 호출 여부, 종료 상태, 경과시간을 추가한다. 엔진은 중복 없는 호출 수와 계측 완료 수·합계를 보관한다. 경기 중 이동과 독립 턴, 500ms 제한을 유지한다.

### 완료 기준

- 동일한 가상 시계 사례로 두 언어의 성공·반환 -1·예외·시간 초과·무호출을 대조한다. 입력 준비와 결과 전송에만 넣은 지연은 합계에 들어가지 않아야 한다. 2단계에서 공식 경기의 실행기 버전과 호스트 사양을 게임 DB에 기록하고, 동시 경기 수를 바꿔 반복 측정한 편차를 리허설에서 확인한다.
- JS 대 C# 실제 한 경기에서 합계와 개별 기록을 대조한다. 시간 부재·0·중복을 구별하고, 과거 기록은 기존 게임에서 계속 읽힌다.

### 현재 저장소의 시작 지점

- [backend/contracts/runner-contract-v1.json](../backend/contracts/runner-contract-v1.json)
- [backend/node/src/runtime/sandbox.js](../backend/node/src/runtime/sandbox.js)
- [backend/src/CoinHunter.CSharp.Analysis/CSharpCandidate.cs](../backend/src/CoinHunter.CSharp.Analysis/CSharpCandidate.cs)
- [backend/node/src/game/match.js](../backend/node/src/game/match.js)
- [integration/test/runner-contract.test.js](../integration/test/runner-contract.test.js)

## 2단계 · 독립 게임 DB와 대회 운영 데이터 저장·복구

담당: 실행 호스트 · 게임 저장소 · 운영 BE / 의존: 1단계 계약

### 저장소 구성

운영 DB와 게임 DB를 별도 PostgreSQL 데이터베이스로 구성한다. 로컬에서는 같은 PostgreSQL 인스턴스에 별도 데이터베이스(예: coinhunter_games)를 생성할 수 있다. 배포에서는 필요에 따라 별도 서버로 이동할 수 있도록 연결·마이그레이션·권한을 독립시킨다. 일반 플레이, 테스트 플레이, 공개 알고리즘 대결, 이벤트전과 향후 래더가 공통 게임 저장소를 사용한다.

| 저장소 | 보관 내용 |
| --- | --- |
| 운영 DB (.NET Operations) | 사용자·알고리즘 메타데이터·맵 관리, 대회 참가·조·차전·예약, 채택한 실행 시도 ID, 진출·순위·판정 근거. 기존 게임 기록 목록은 해당 사용자의 경기 참조·요약을 보관한다. |
| 게임 DB (.NET Execution.Host) | 실행 시도·참가자·맵/옵션 스냅샷 참조, 실행기 정보, 턴별 함수 호출 계측과 행동 결과, 참가자별 최종 점수·호출 합계, 기록 완료 여부·재처리 위치, 결과 통지 이력. 공식 실행 기록의 영속 저장소다. |
| 게임 저널·파일 | 모든 이벤트의 순서, 리플레이용 스냅샷·동작, 불변 알고리즘 원본과 실행 산출물. JSONL은 비동기 적재의 재처리 자료와 관전·리플레이 원본으로 사용한다. |

### 데이터 흐름

```mermaid
flowchart LR
    A[언어별 실행기] --> B[게임 엔진]
    B --> C[비동기 이벤트 수집기]
    C --> D[영속 JSONL 저널]
    D --> E[실행 호스트 적재 작업]
    E --> F[(게임 DB)]
    F --> G[확정 결과 버전 / 완료 통지]
    G --> H[운영 BE]
    H --> I[(운영 DB)]
    D --> J[리플레이 조회]
```

### 게임 DB 데이터 모델

아래는 구현 시 사용할 논리 테이블 구성이다. 기본 조회는 실행 ID, 참가자 ID, 경기 상태 및 시작·종료 시각을 기준으로 인덱스를 구성한다. 호출별 시간값과 집계값은 정수 BIGINT로 저장한다. 운영 DB와 게임 DB 간에는 안정적인 ID 참조를 사용한다.

| 테이블 | 주요 필드 | 책임 |
| --- | --- | --- |
| executions | execution_id PK, scope, request_id, mode, map 버전과 설정·시드, 요청 fingerprint, 상태, 시작·종료 시각, 실행 환경/엔진 버전 | 한 번의 실제 실행마다 하나. 현재 엔진의 matchId를 실행 ID로 사용하며 공식 차전 ID는 운영 DB에서 연결한다. |
| execution_participants | (execution_id, player_id) PK, run_id, language, source·artifact 참조, 런타임 버전, 봇 여부, 시작 위치 | 실행기 교체 시에도 같은 참가자·run으로 집계한다. 코드 본문은 파일로 관리한다. |
| game_turns | (execution_id, player_id, turn) PK, call_id nullable, 행동 유형, 위치, 획득 점수, 완료 상태/시각, 관련 저널 순번 | 랜덤점프·일반 이동·망치·제자리 같은 실제 턴과 수행 여부를 조회한다. |
| move_calls | (execution_id, run_id, call_id) PK, player_id, turn, instance_id, outcome, invoked nullable, elapsed_ns nullable BIGINT, clock_frequency_hz, 저널 순번 | 호출별 관측값을 보관한다. 미확인·미측정·실제 0을 구분하고 중복·늦은 결과의 동일 호출을 한 건으로 기록한다. |
| execution_results | (execution_id, result_version) PK, outcome, reason, verification, 기록 완료 여부, 최종 저널 순번, 확정 시각 | 정상 종료·중단·실패를 보존하고, DB 적재가 완료된 실행 결과에 버전과 기록 완결성을 부여한다. |
| participant_results | (execution_id, result_version, player_id) PK, score, invoked, measured, unknown, measured_ns, total_ns nullable BIGINT | 판정 및 기록 조회에 사용한다. 총시간은 개별 호출의 DB 집계와 엔진 결과가 일치하며 측정이 완전할 때만 채운다. |
| journal_checkpoints / result_outbox | checkpoint: execution_id PK, 마지막 적재 순번 / journal_entries: (execution_id, seq) PK, 이벤트 종류·SHA-256 / outbox: (execution_id, result_version) PK, 통지 ID·상태 | 재시작 후 누락 이벤트부터 적재한다. 완료 통지 재시도와 운영 DB의 멱등 반영을 지원한다. |

### 세부 작업 순서

#### 2-A. 게임 DB 기반과 저장 모듈 · 완료

- Execution.Host의 게임 기록 인터페이스(예: IGameRecordStore)를 구현한다. 파일 기반 개발 어댑터와 PostgreSQL 어댑터가 같은 기록·조회·완결 계약을 제공한다. 운영 DB의 스키마 버전 및 마이그레이션은 게임 DB와 독립 관리한다.
- 설정은 Backend:GameStore(file/postgresql) 및 ConnectionStrings:Games를 사용한다. 개발용 appsettings.dev.json에는 별도 Games 필드를 두고, 운영은 별도 Key Vault 비밀/관리 ID 기반 연결을 적용할 수 있게 한다. 연결 문자열은 Execution.Host에만 전달한다. 사용자 알고리즘 프로세스와 FE에는 전달하지 않는다.
- 로컬에서 빈 게임 DB를 생성하고 초기 마이그레이션·상태 확인 명령을 제공한다. PostgreSQL 모드의 초기 연결·스키마 검증이 실패하면 오류를 표시하고 파일 모드로 자동 전환하지 않는다. 기존 파일 데이터의 가져오기는 명시적인 유지관리 명령으로 제공한다.

게임 DB 스키마 v2와 기존 기록의 오프라인 적재를 구현했다. 실행 환경·난수 시드·산출물 참조 및 dispatch 기록이 없는 실패를 수용하는 스키마를 제공한다. 기존 공개 저널에서 비공개 참가자의 호출 식별자나 계측값을 추정하지 않는다. 로컬 파일과 PostgreSQL의 계약·중복 방지·결과 버전 조회를 검증했다.

#### 2-B. 경기 기록 적재·조회·장애 복구 · 구현 완료

- 공식 계측과 턴 결과는 모든 플레이 유형의 참가자에 대해 백엔드 전용 기록 스트림에서 수집한다. 현재 public-duel의 공개 저널에는 상대 진단·계측 정보가 제한되어 있으므로 DB 적재용 원본 스트림과 사용자용 조회/다운로드 투영을 분리하고 비공개 로그와 소스 참조의 접근 권한을 검증한다.
- 엔진은 현재와 같이 이벤트를 비동기 저널 수집기에 전달한다. 엔진은 저널 fsync 성공 직후 증가한 영속 순번을 실행 호스트의 버전 있는 recording-status 메시지로 전달한다. 실행 호스트의 독립 적재 작업은 확인된 영속 순번까지만 읽어 게임 DB에 배치 적재한다. 재시작 시 읽을 수 있는 완전한 저널 기록을 검증·동기화한 뒤 복구 순번을 확정한다. 턴 시작이나 이동 완료 경로에서 DB 왕복을 기다리지 않는다. 실행 예정/진행/종료 상태와 개별 호출을 ID로 조회할 수 있는 내부 API를 제공한다.
- 한 DB 트랜잭션에서 동일 이벤트의 기록과 마지막 적재 순번을 전진시킨다. 호출 키나 저널 순번이 중복되면 기존 기록과 동일한 경우만 재시도로 인정하고, 내용 충돌은 기록 오류로 표시한다. 늦은 결과는 실제 실행 ID·run·call에 묶어 기록하며 다른 시도를 변경할 수 없다.
- 엔진 최종 receipt와 마지막 저널 순번까지 적재한 뒤 호출별 합계와 엔진 집계를 대조한다. 점수·참가자별 집계·결과 버전·통지 레코드를 게임 DB 트랜잭션으로 확정한다. 결과와 참가자 집계는 실행 ID와 결과 버전을 키로 불변 저장하고 같은 결과 버전의 내용을 덮어쓸 수 없다. 가져온 결과의 검증 상태를 전환할 때에도 결과 본문은 보존하며 outbox는 정확한 결과 버전을 참조한다. DB 장애 동안 내구성이 확인된 저널을 적재 대기 자료로 사용한다. 저장 한계 또는 수집 오류는 명시적인 기록 실패로 처리한다. 완료된 게임 DB 레코드는 판정용 조회가 가능하며 기록 미확인 실행은 따로 표시한다.
- 재기동 시 게임 DB의 적재 순번과 영속 저널·종료 receipt부터 대조해 이어서 처리한다. DB 확정 후 통지 실패는 같은 결과 버전으로 재전송한다. 기존 기록에 공식 계측값이 없으면 미측정으로 유지한다. JSONL을 읽거나 적재하는 작업의 용량·지연과 재처리 시간은 리허설에서 확인한다.

구현에서는 실행마다 관리용 `private-journals` 스트림과 기존 사용자용 저널을 생성한다. `GameRecordIngestion` 백그라운드 서비스가 영속 순번과 저장소 체크포인트를 기준으로 호출·턴을 등록한다. 정상 종료 receipt, 마지막 점수 이벤트와 호출 합계를 검증한 결과에만 verified 상태와 결과 통지 ID가 부여된다. 통지 조회와 수신 확인은 내부 API에서 같은 ID로 재시도할 수 있다. 계측 누락으로 합계를 사용할 수 없는 경우 totalNs는 NULL로 남는다. DB 스키마 v3을 사용하며 대회 운영 DB 연동 및 공식 차전 채택은 2-C에서 구현한다.

적대적 리뷰 후 배치 내부 중복 호출·턴 상태 검증, 비공개 종료 정보 기반 복구, 종료 상태 파일 저장 재시도, 개별 경기 오류 격리를 보완했다. 적재 상태와 오류 사유를 DB에 보관하며 연결 장애 중에는 로컬 상태 파일에 기록한다. 기존 검증 결과는 한 번 재검증하고 인증 상태를 확인하기 전 통지를 보류한다. 완결 결과와 적재 순번·receipt 식별 정보·저널 보관 정보가 일치하면 이후 재기동에서 반복 적재를 건너뛴다. 정상 종료가 잘못 실패로 저장되었던 실행은 원래 결과 버전을 보존하며 복구 결과를 새 버전으로 기록한다.

검증은 파일 저장소와 별도 PostgreSQL 18 테스트 DB에서 실시했다. 커밋 응답 유실, 재기동 후 부분 저널 복구, 수신 확인 재전송, 실제 JavaScript·C# 혼합 경기의 적재 및 공개 대결의 상대 정보 보호를 확인했다. 저장소 장애를 모사한 상태에서도 게임을 끝까지 실행한 뒤 저장소가 재개되면 기존 경기 ID로 기록을 확정했다. 서비스 인증 및 내부 목록·상세·호출·턴·결과·통지 조회도 확인했다.

#### 2-C. 대회 운영 DB와 공식 결과 반영 · 구현 완료

- 운영 DB에 대회·참가·고정 출전본·라운드·조·차전·진출 슬롯·맵 배정·실행 시도 참조·판정 근거를 추가한다. 공식 차전과 물리 실행 ID를 분리한다. 경기 DB에는 대회 규칙이나 진출 결정을 넣지 않고 운영 계정의 관련 ID만 연결한다.
- 운영 BE는 실행 호스트 내부 API/완료 통지에서 경기 DB에 확정된 결과 버전과 판정용 집계를 받아 운영 DB의 단일 트랜잭션으로 채택한 시도 및 후속 슬롯을 기록한다. 두 DB에 걸친 분산 트랜잭션을 사용하지 않는다. 결과 ID·버전으로 멱등성을 검증하고 오래된 실행의 결과는 공식 판정에서 제외한다.
- 장애 시 경기 DB에서 실행 종료와 기록 완결성을 확인하고 저널에서 미적재 기록을 복구한다. 점수만으로 판정되는 결과와 호출시간이 필요한 판정을 구별한다. 실행이 살아 있으면 재연결하고, 중단 확인 및 이전 시도 접수 종료 후 대체 실행 ID를 발급한다. 계측이 복원 불가능하면 기획에 지정된 범위에서만 재실행한다.

운영 DB 스키마 v7에 `tournaments`(대회별 구성·판정 JSONB), `tournament_execution_refs`(차전별 실행 시도·상태), `tournament_notice_receipts`(결과 통지 수신 확인)를 추가했다. 파일 개발 모드도 같은 `ITournamentStore`를 사용한다. 고정 출전 원본은 운영 데이터 경로의 `tournament-sources`에 언어별 확장자로 보관하며, 실행 시 해시와 크기를 검증하여 복사한다. 맵 리비전, 옵션, 난수 시드를 실행 요청에 고정하고 게임 DB의 요청·저널에 대회 ID, 차전 ID, 시도 번호, 참가 슬롯을 보존한다.

`TournamentCoordinator`는 예약을 영속화한 후 실행 호스트에 준비와 시작을 요청한다. 기록이 확정된 점수와 호출시간을 조회해 공식 결과, 판정 근거 및 점수로 결정된 진출 슬롯을 한 운영 DB 트랜잭션으로 채택한다. 계측 누락은 별도로 보존하며 시간 판정이 필요한 조와 예선은 이후 단계의 판정 대상으로 남긴다. 운영 DB 커밋 확인 후 결과 통지를 확인한다. 관리자 시험, 취소된 실행, 이전 결과 버전은 공식 차전의 진출을 변경하지 않는다. 실행 장애가 확정되면 기본 1회 새 실행 ID로 같은 조건을 재시도하며 이후 운영 확인이 필요한 상태로 둔다.

대회 경기 전체에는 참가 언어 구성에 관계없이 동일한 자원 그룹 설정을 적용한다. 기본 메모리 예약 4096MiB, CPU 상한 100%, 프로세스 한도 Windows 5/Linux 640이며 `Backend:Tournaments:GameMemoryMiB`, `GameCpuRate`, `GameProcesses`로 설정한다. 실제 호스트 자원 및 언어별 측정 편차는 배포 리허설에서 확인한다.

파일 모드와 서로 독립된 PostgreSQL 테스트 DB에서 실제 HTTP 내부 API, JS·C# 혼합 경기, C# 참가자 4명, 커밋 응답 유실, 통지 재시도, 기존 실행 중단 후 대체 경기, 늦은 결과의 배제, 시험 경기 분리, 미측정 결과 보관과 재실행을 검증했다. 운영 DB의 v1→v7 승격·롤백·재실행 검사도 수행했다. 이후 대회 모집 및 비공개 맵의 접근 정책은 3단계, 예선 순위와 본선 대진은 4단계, 동점 판정과 본선 자동 진행은 5단계에서 완성한다.

2-C 적대적 리뷰 보완에서는 게임 DB에 이미 확정된 점수 증거를 실행 요청 파일의 손상과 분리해 보존하고, 동일 동점자의 예약·진행·완료된 결정전을 확인한다. 시험 경기의 맵·옵션·출전본을 독립 스냅샷으로 고정하여 관리자 편집과 분리한다. 대회 준비는 영속 접수 후 비동기 처리하며 전체 준비의 고정 기한을 제거한다. 공식 결과 통지, 실행 종료 확인, 임시 교환 파일 삭제는 서로 재시도 가능하다. 복구 불가능한 입력·자원 설정 오류는 실행 종료 확인을 거쳐 관리자 확인 대상으로 기록한다. 비정상 응답은 대회 처리 단위에서 격리하고, 운영 DB v8에서 종료 정리 대기 상태·인덱스를 추가하고 필수 컬럼·PK·FK·고유 제약·검사 제약·인덱스 구조를 검증한다.

### 완료 기준

- 별도 PostgreSQL 게임 DB와 기존 운영 DB를 구성해 일반·혼합 언어 경기의 각 호출과 턴, 참가자별 점수·공식 시간 합계를 SQL 및 내부 API에서 조회한다. 무호출·0ns·시간 누락·예외·타임아웃·리셋·늦은 응답이 정확히 구별되며 DB 합계가 엔진 집계와 일치한다.
- DB 적재를 일시 중지하거나 지연시켜도 경기 진행에 직접적인 DB 대기 시간이 추가되지 않는다. 재시작 또는 DB 재접속 후 같은 순번을 다시 처리해도 중복 호출이 생기지 않고, 미적재 결과가 공식 확정됐다고 표시되지 않는다.
- 게임 DB의 최종 결과 커밋 직후·통지 직후·운영 DB 진출 반영 직후 각각 장애를 재현한다. 결과 통지를 여러 번 받아도 공식 차전은 한 번만 확정하며 중단된 다른 시도를 채택하지 않는다.
- 게임 DB와 운영 DB의 독립 마이그레이션, 파일 개발 모드, 기존 경기 가져오기 및 복원 후 조회를 검증한다. 예전 계측 누락을 0으로 변환하지 않는다. 일반 사용자는 공개 전 대회 맵과 타인의 비공개 호출·로그·실행 원본에 접근할 수 없다.

### 현재 저장소의 시작 지점

- [backend/src/CoinHunter.Execution.Host/Services/ExecutionManager.cs](../backend/src/CoinHunter.Execution.Host/Services/ExecutionManager.cs)
- [backend/src/CoinHunter.Execution.Host/Services/JournalRecovery.cs](../backend/src/CoinHunter.Execution.Host/Services/JournalRecovery.cs)
- [backend/src/CoinHunter.Execution.Host/Program.cs](../backend/src/CoinHunter.Execution.Host/Program.cs)
- [backend/node/src/game/match.js](../backend/node/src/game/match.js)
- [backend/node/src/execution/jsonl-collector.js](../backend/node/src/execution/jsonl-collector.js)
- [backend/node/src/execution/engine-host.js](../backend/node/src/execution/engine-host.js)
- [backend/scripts/backend.js](../backend/scripts/backend.js)
- [backend/src/CoinHunter.Infrastructure/Storage/OperationsRecords.cs](../backend/src/CoinHunter.Infrastructure/Storage/OperationsRecords.cs)
- [backend/src/CoinHunter.Infrastructure/Storage/PostgreSqlMigrations.cs](../backend/src/CoinHunter.Infrastructure/Storage/PostgreSqlMigrations.cs)
- [integration/test/execution-collector.test.js](../integration/test/execution-collector.test.js)
- [backend/tests/CoinHunter.Backend.Checks/PostgreSqlMigrationChecks.cs](../backend/tests/CoinHunter.Backend.Checks/PostgreSqlMigrationChecks.cs)

## 3단계 · 대회 설정·비공개 맵·참가 접수 · 구현 완료

담당: 운영 BE · 관리자 · 로그인 / 의존: 2단계

### 구현할 내용

- 관리자가 대회, 일정, 차전별 맵·옵션, 결정전 맵 풀, 홈 배너를 구성한다. 대회 전용 맵과 테스트 실행은 일반 맵 목록·정적 다운로드·공식 결과에서 분리한다. 배너 게시와 대회 자체의 공개 상태를 따로 관리한다.
- 기존 계정으로 검사를 통과한 본인 JS/C# 버전을 제출한다. 서버 기준 마감, 조기 확정, 제출 요청 재시도, 대회별 접수 순번과 최종 버전 고정을 구현한다. 마감 이후 실제 확정 인원만 편성에 넘긴다.
- 이벤트 직접 주소의 로그인 복귀와 관리자 전용 테스트를 연결한다. 관전자·참가자의 로그아웃과 공식 경기 소유권을 분리한다.

### 완료 기준

- 두 동시 제출, 마감 직전 교체·직후 거부, 조기 확정 후 변경 거부를 확인한다. 같은 제출 재시도에는 같은 접수 순번이 남는다.
- 관리자 테스트 후에도 공개 전 맵·로그·리플레이가 일반 사용자에게 보이지 않는다. 배너 교체 후에도 기존 대회 주소와 로그인 복귀가 동작한다.

관리자 페이지의 이벤트전 메뉴에서 대회 일정·소개·정원, 게시 상태, 홈 배너, 전용 맵과 차전별 옵션을 설정한다. 전용 맵은 기존 편집기를 대회 경로에 연결해 저장하고 일반 맵 저장소와 분리한다. 선택된 맵 버전·옵션·시드를 `TournamentPlan.Maps`에 고정하며 예선, 정규 차전 및 라운드별 결정전 맵 풀을 설정할 수 있다. 대회 게시 상태와 홈 배너 연결은 독립적으로 관리한다. 운영 스키마 v9에 단일 홈 배너 연결 레코드 `tournament_home_banner`를 추가했고 이미지 데이터는 크기 제한이 적용된 PNG/JPEG/WebP 데이터로 저장한다.

`/events`와 `/events/{id}`는 기존 로그인 및 Google OAuth 복귀 대상에 등록한다. 참가 신청에서 검사를 통과한 본인 코드의 리비전과 해시를 확인하고 원본을 고정한다. 접수 트랜잭션마다 대회별 순번을 부여해 동시 제출과 요청 ID 재시도를 처리한다. 참가자는 마감 전 교체·조기 확정할 수 있으며 마감 시 현재 제출 버전은 자동 확정한다. 8명 미만은 미개최 상태로 표시한다. 관리자 시험 경기는 별도 실행 ID·맵·코드 스냅샷으로 예약하고 화면에서 진행 상태·보드·점수와 종료 기록의 타임라인 재생을 확인한다. 관리자 인증이 필요한 시험 기록 및 전용 맵 API를 제공하고 일반 사용자용 대회 상세에는 모집 정보와 본인 출전 정보만 투영한다.

파일 모드와 독립 PostgreSQL 테스트 DB에서 3단계 검증을 각각 14건, 기존 대회 검증을 각각 31건 통과했다. 관리자/일반 계정 HTTP 인증, JS·C# 제출의 동시성, 교체 및 확정, 마감, 미개최, 전용 맵 리비전 보존, 배너 교체, 비공개 시험 실행·기록 조회를 확인했다. 실제 브라우저에서 전용 맵 제작, 사용자 이미지 배너 게시, 직접 주소 로그인 복귀, 참가 신청·확정 및 관리자 시험 경기 재생을 검증했다. 운영 DB v9 마이그레이션 검증과 로컬 v8→v9 적용을 완료했다.

3단계 적대적 리뷰의 높음 지적 사항 5건을 보완했다. 대회 API의 인증을 JSON 읽기보다 먼저 수행하며 일반 JSON 요청은 64KiB, 배너 요청은 기존 이미지 크기를 고려한 2MiB+4KiB로 제한한다. 동일한 현재 출전 버전의 재제출은 기존 접수 시각과 순번을 유지하고, 맵 크기와 타일 배치가 같은 맵의 차전 간 중복 배정을 거부한다. 시험 경기 새로고침은 설정 편집 리비전을 변경하지 않는다. 저장소의 대회별 읽기 오류 및 모집 마감 처리 오류를 격리하고 복구 가능한 실행은 재시도한다. 파일 모드와 독립 PostgreSQL 테스트 DB에서 3단계 검증을 각각 28건, 기존 대회 검증을 각각 31건 통과했으며 실제 브라우저에서 관리자 동시 편집 충돌을 확인했다. DB 스키마는 v9를 사용한다.

### 현재 저장소의 시작 지점

- [backend/src/CoinHunter.Operations.Api/Services/GoogleAuthentication.cs](../backend/src/CoinHunter.Operations.Api/Services/GoogleAuthentication.cs)
- [backend/src/CoinHunter.Operations.Api/Services/MatchService.cs](../backend/src/CoinHunter.Operations.Api/Services/MatchService.cs)
- [frontend/public/entry.js](../frontend/public/entry.js)
- [frontend/public/home.html](../frontend/public/home.html)

## 4단계 · 예선 선발과 본선 대진 편성 · 구현 완료

담당: 운영 BE · 경기 예약 / 의존: 2·3단계

### 구현할 내용

- 마감 인원을 기준으로 미개최·본선 직행·전원 예선을 선택한다. 예선은 동일한 맵·옵션·봇 3개 버전·자리·시드를 고정하고 실행 호스트의 동시 실행 한도에 따라 예약한다.
- 전원 완료 후 실참가자 점수로 상위 64명을 선발한다. 경계 동점 집단만 유효 시간 합과 접수 순번으로 가른다. 기록 보완으로 점수가 바뀌면 선발표를 다시 계산한다.
- 최종 인원 기준 조별 실참가자·봇·진출자 수와 다음 조 슬롯을 관리자가 미리 본다. 빈 슬롯·중복 진출·결승 인원·차전별 맵 수량 및 중복을 검사하고 대진을 확정한다.

### 완료 기준

- 7·8·9·15·17·64·65명으로 편성한다. 65명에서 한 명당 예선이 한 번만 유효하고, 64위에서 점수·시간 모두 동률인 두 명은 접수 순서로 갈린다.
- 65명 이상 분할 실행·중간 재시작에서도 동일한 설정을 사용한다. 탈락권 동률에는 추가 경기가 없고 예선 미확정 중에는 본선을 시작하지 않는다.

### 구현 내용

모집 마감 후 확정 인원에 따라 다음 편성 기준을 적용한다. 최초 조의 실참가자 수 차이는 최대 1명이고 결승 외 빈자리는 고정 봇으로 채운다. 관리자에게는 난수 시드가 고정된 대진 미리보기와 재편성 기능을 제공하며, 미리 본 대진의 운영 데이터 리비전을 검사하여 확정한다.

| 확정 인원 | 최초 라운드 | 최초 조 수 | 조별 진출 인원 | 다음 라운드 |
| --- | --- | --- | --- | --- |
| 7명 이하 | 미개최 | 0 | 0 | — |
| 8명 | 8강 | 2 | 2 | 4강 4명 |
| 9~16명 | 8강 | 4 | 1 | 4강 4명 |
| 17~32명 | 16강 | 8 | 1 | 8강 8명 |
| 33~64명 | 16강 | 16 | 1 | 8강 16명 |
| 65명 이상 | 전원 예선 | 참가자별 독립 경기 | 종합 상위 64명 | 16강 64명 |

8강을 8명이 치르면 2개 조에서 각 2명, 16명이 치르면 4개 조에서 각 1명이 4강에 진출한다. 4강 1개 조의 상위 2명이 결승에 진출하며 대각선 시작 위치를 사용한다. 동일한 라운드·차전의 모든 조는 동일한 전용 맵 스냅샷을 참조한다. 각 조에 최대 한 번의 결정전이 발생할 수 있으므로 사용 라운드별 조 수만큼 결정전 맵 풀을 준비한다. 예선 시작 전에 필요한 맵을 모두 배정하여 예선 실행 이후의 설정 잠금과 충돌하지 않도록 한다.

게임 실행 호스트의 기존 경기 수 한도와 자원 예약 정책에 따라 예선을 분할 예약한다. 각 참가자의 고정 출전본, 봇 3개, 시작 위치, 맵·옵션·시드는 운영 DB에 묶는다. 장애 복구 및 접수 재시도에도 동일한 차전 ID를 유지한다. 완료 결과를 운영 DB에 채택한 뒤 전원 완료 시 상위 64명을 선발한다. 진출선에 걸친 동점 집단에만 시간 비교를 수행하고, 시간 동률이 진출권을 가르는 경우 접수 순번을 사용한다. 판정에 필요한 시간 기록이 누락된 경기와 실행 종료가 확인된 실패 경기는 관리자가 재실행할 수 있다.

선발표와 공식 결과 버전 참조 및 확정 대진은 기존 대회 운영 레코드에 보관한다. 확정 본선에 실제 실행이 시작되기 전 예선 점수 보정이 도착하면 선발표를 재계산하고 본선 대진을 다시 확정하도록 한다. 본선 실행에 이미 사용된 대진은 유지하며 후속 판정 변경은 관리자 확인 상태로 기록한다. 현재 운영 DB 스키마 v9의 대회 JSONB 레코드를 사용한다.

파일 모드와 독립 PostgreSQL 테스트 DB에서 4단계 검증 각각 125건 및 기존 대회 검증 각각 59건을 통과했다. 7·8·9·15·17·64명 대진, 65명 전원 예선 예약·결과 채택·64위 판정·재실행·결과 보정, 67명 탈락권 동률 유지와 관리자 재실행은 경기 DB 결과 형식의 검증용 기록으로 확인했다. 실제 브라우저와 실행 호스트에서는 8명 대진 미리보기·확정, 65명 예선의 자동 예약과 일부 실제 경기 종료, 운영 BE 재시작 후 완료 결과 보존과 다음 예선 경기 진행을 검증했다.

### 현재 저장소의 시작 지점

- [backend/src/CoinHunter.Infrastructure/Storage/TournamentCompetition.cs](../backend/src/CoinHunter.Infrastructure/Storage/TournamentCompetition.cs)
- [backend/src/CoinHunter.Operations.Api/Services/TournamentCoordinator.cs](../backend/src/CoinHunter.Operations.Api/Services/TournamentCoordinator.cs)
- [frontend/public/tournament-admin.js](../frontend/public/tournament-admin.js)
- [backend/src/CoinHunter.Execution.Host/Services/ExecutionManager.cs](../backend/src/CoinHunter.Execution.Host/Services/ExecutionManager.cs)
- [backend/src/CoinHunter.Operations.Api/Services/MatchService.cs](../backend/src/CoinHunter.Operations.Api/Services/MatchService.cs)

## 5단계 · 본선 진행·결정전·다음 조 배정 · 구현 완료

담당: 운영 BE · 규칙 및 판정 / 의존: 1·2·4단계

### 구현할 내용

- 조마다 16강 1차전, 8강 2차전, 4강·결승 3차전을 편성하고 실참가자의 합산 점수로 진출권을 배정한다. 결승 외 빈자리는 봇으로 채운다. 같은 라운드·차전은 같은 맵, 다른 차전과 각 결정전은 고유 맵 버전을 쓴다.
- 진출선 또는 다음 자리 배정에 영향을 주는 동점자만 결정전 한 번을 치른다. 결정전 점수, 해당 결정전의 유효 호출시간 합, 최종 버전 접수 순서로 필요한 자리만 채운다.
- 판정 결과에 실제 사용한 근거와 유효 시도를 보관한다. 기록 누락은 동률로 간주하지 않는다. 장애 재실행은 같은 차전의 대체 시도로 처리한다.

### 완료 기준

- 100·80·80·60점에서 80점 두 사람과 봇 두 개만 결정전에 들어간다. 3·4인 동점, 봇이 1위인 경우, 결승 1:1 및 접수 순번까지 쓰는 결승을 검증한다.
- 결승 3차전 장애 시 1·2차전은 보존된다. 시간 비교가 필요 없는 조는 즉시 확정되고 계측 누락·결정전 대기·확정이 구별된다.

### 구현 내용

본선 대진이 확정된 대회는 지정된 시작 시각 이후 자동 예약한다. 같은 라운드의 조별 경기는 실행 호스트의 기존 경기 수·자원 한도 안에서 독립적으로 진행한다. 조별로 이전 정규 차전의 결과가 확정되면 다음 차전을 예약하며, 해당 라운드의 모든 조 결과가 확정되면 다음 라운드의 경기를 시작한다. 차전 ID와 맵·옵션·난수 시드·고정 출전본은 유지하고 물리 실행 ID로 장애 대체 시도를 구분한다.

정규 차전의 실참가자 점수를 합산하고 진출 위치에 걸친 동점 집단을 식별한다. 결정전은 해당 집단의 출전 자리와 아직 사용되지 않은 라운드별 전용 맵을 연결해 한 번 예약한다. 결승 외의 결정전 빈자리는 고정 봇으로 채우며 1:1 결승은 대각선 두 자리를 사용한다. 결정전 참가자의 점수로 먼저 판정하고, 필요한 순위에서 여전히 동점이면 결정전의 유효 호출시간 합, 이어 최종 출전본 접수 순번으로 순위를 결정한다. 진출권과 무관한 동점에는 추가 경기나 시간 판정을 적용하지 않는다.

조의 누계 점수·판정 근거·채택한 물리 실행 및 결과 버전과 다음 조 슬롯을 한 운영 DB 트랜잭션에서 확정한다. 결정전의 판단에 필요한 호출시간이 누락되면 관리자 확인 상태로 남기고 기록 보완 또는 동일 조건의 재실행을 허용한다. 재실행 시 기존 시도는 무효화되고 이미 채택한 다른 차전들은 유지된다. 확정된 본선 기록과 후속 게임 DB 정정 기록이 충돌하면 기존 판정 증거를 보관하고 해당 대회를 관리자 확인 상태로 둔다.

관리자 대회 화면에서 조별 정규 차전 완료 수, 결정전 상태, 참가자·봇의 차전별 점수, 진출자, 실제 사용한 판정 근거 및 재실행을 확인한다. 참가자 페이지에는 본선 조별 결과 확정 건수와 우승자 요약을 표시한다. 저장 데이터는 기존 운영 DB v9의 대회 레코드와 실행 참조를 사용한다.

파일 모드와 독립 PostgreSQL 테스트 DB에서 5단계 검증 각각 35건과 기존 대회 검증 각각 184건을 통과했다. 검증용 공식 경기 결과 기록으로 2·3·4인 결정전, 봇 1위 상황, 탈락권 동점, 호출시간 누락·재실행, 결승 3차전 장애 복구, 접수 순번 판정, 라운드 간 예약 제한, 확정 판정에 뒤늦게 도착한 정정 기록의 격리를 확인했다. 실제 브라우저 및 실행 호스트에서는 검증용 출전 명단과 실제 검사를 통과한 고정 코드를 사용해 8인 본선을 8강부터 결승까지 실행하고 우승자 표시를 검증했다.

### 현재 저장소의 시작 지점

- [backend/src/CoinHunter.Infrastructure/Storage/TournamentMainRounds.cs](../backend/src/CoinHunter.Infrastructure/Storage/TournamentMainRounds.cs)
- [backend/src/CoinHunter.Infrastructure/Storage/TournamentTransitions.cs](../backend/src/CoinHunter.Infrastructure/Storage/TournamentTransitions.cs)
- [backend/src/CoinHunter.Operations.Api/Services/TournamentCoordinator.cs](../backend/src/CoinHunter.Operations.Api/Services/TournamentCoordinator.cs)
- [frontend/public/tournament-admin.js](../frontend/public/tournament-admin.js)
- [backend/node/src/game/match.js](../backend/node/src/game/match.js)
- [backend/src/CoinHunter.Operations.Api/Controllers/MatchesController.cs](../backend/src/CoinHunter.Operations.Api/Controllers/MatchesController.cs)
- [integration/test/match-lifecycle.test.js](../integration/test/match-lifecycle.test.js)

## 6단계 · 대회 페이지·중계·리플레이 연결 · 구현 완료

담당: FE · 운영 조회 API / 의존: 3단계부터 화면 개발, 4·5단계 결과와 통합

### 구현할 내용

- 홈 배너 → 대회 전용 페이지에서 모집·미개최·예선 진행/결과·본선·종료 상태에 맞는 행동을 제공한다. 대진표에 내 경로, 봇, 차전별 점수, 다음 자리와 판정 근거를 표시한다.
- 진행 중·종료 경기 목록을 분리한다. 진행 중엔 현재 보드·점수를 구독하고, 종료 후에는 유효 시도의 저널과 스냅샷으로 타임라인 탐색·재생을 제공한다. 공통 중계·리플레이 기능은 래더 출시와 별도로 구현·재사용한다.
- 조회 응답은 닉네임·표시 이름·언어·공식 상태 및 결과만 필요한 범위로 구성한다. 맵은 해당 라운드·차전의 첫 공식 시작 이후 실제 관전에서 보인다. 소스·디버그 출력·관리자 시험 기록은 공개 응답에서 제외한다.

### 완료 기준

- 참가자와 관람자가 ‘65명 중 48명 완료’에서 예선 결과, 내 대진, 결승 리플레이로 이동한다. 휴대폰에서도 각 조와 진출 근거를 확인할 수 있다.
- 라이브 재접속 시 현재 경기로 복귀한다. 완료 리플레이의 처음·중간·끝으로 이동해 점수와 보드가 일치하는지 확인한다. 미래 차전 데이터는 페이지와 응답에 없어야 한다.

### 구현 내용

이벤트 상세 페이지에서는 예선 참가자와 선발 결과, 라운드별 본선 대진표, 조별 실참가자·봇·점수·진출 순위와 판정 근거를 조회한다. 로그인 계정이 포함된 조와 출전 자리를 강조하고 다음 조의 배정 위치를 연결한다. 예선 명단과 진행 중인 경기 및 완료된 경기 목록은 각각 10건 단위로 페이징한다. 대진표의 경기 링크와 목록은 고유 관전 주소 `/events/{대회 ID}/games/{실행 ID}`로 연결되며 직접 주소의 로그인 복귀를 지원한다.

실시간 관전은 운영 BE의 인증·대회 게시·공식 실행 소속 검사를 통과한 연결에서 SSE로 최신 보드를 받는다. 실행 호스트의 실제 시작 이후 생성된 보드만 전달하며, 스트림에서 계정과 대회 상태를 주기적으로 재검사한다. 준비 중 맵, 관리자 시험 실행, 무효 경기, 사용자 코드·디버그 로그·실행 프로세스 정보는 공용 응답에 포함하지 않는다. 관전과 일반 게임 플레이는 동일한 캐릭터·코인·보드 렌더러를 사용한다.

완료된 공용 리플레이는 운영 DB가 채택한 공식 실행 ID 및 결과 버전을 확인하고 게임 DB의 공식 실행 등록 정보와 최종 점수를 대조한다. 실행 호스트는 기존 경기 JSONL에서 시작·행동 시작·정산·게임판 변경·종료 시점의 오프셋 인덱스를 생성한다. 최초 인덱스 생성은 브라우저 연결에 의존하지 않으며, 필요한 프레임을 한 번에 최대 40개씩 시간 또는 프레임 위치로 읽는다. 사용자는 재생·일시정지·처음·마지막·타임라인 이동을 사용할 수 있다. 관전 중에는 되감기 기능이 노출되지 않는다. 실행 호스트의 파일 기반 경기 저널과 운영 DB의 공식 채택 참조를 이용하며 DB 스키마 v9를 사용한다.

파일 모드와 독립 PostgreSQL 테스트 DB에서 대회 검증 각각 222건을 통과했다. 실제 혼합 언어 경기의 처음·중간·종료 리플레이 프레임과 채택된 최종 점수를 대조했으며 비공개 시험 경기의 관전·기록 요청을 거부하는 것을 검증했다. 브라우저에서는 실제 8인 본선 경기와 실시간 관전 재접속, 결승 리플레이의 타임라인 이동·최종 점수, 모바일 대진표, 관전 주소 로그인 복귀 및 65인 예선 진행 중 참가자 목록의 10건 단위 페이징을 확인했다. 재생 구간·표시 시각·정적 파일 단위 검증 7건과 기존 일반 게임 두 맵의 모션 브라우저 검증도 통과했다.

### 현재 저장소의 시작 지점

- [backend/src/CoinHunter.Operations.Api/Controllers/TournamentSpectatingController.cs](../backend/src/CoinHunter.Operations.Api/Controllers/TournamentSpectatingController.cs)
- [backend/src/CoinHunter.Operations.Api/Services/TournamentSpectatingService.cs](../backend/src/CoinHunter.Operations.Api/Services/TournamentSpectatingService.cs)
- [backend/src/CoinHunter.Execution.Host/Services/GameReplayReader.cs](../backend/src/CoinHunter.Execution.Host/Services/GameReplayReader.cs)
- [frontend/public/tournament-watch.js](../frontend/public/tournament-watch.js)
- [frontend/public/replay-player.js](../frontend/public/replay-player.js)
- [frontend/public/board-renderer.js](../frontend/public/board-renderer.js)
- [frontend/public/home.html](../frontend/public/home.html)
- [frontend/public/entry.js](../frontend/public/entry.js)
- [backend/node/src/execution/engine-host.js](../backend/node/src/execution/engine-host.js)
- [integration/scripts/backend-browser-smoke.js](../integration/scripts/backend-browser-smoke.js)

## 7단계 · 대회 운영 리허설과 배포 검증 · 로컬 완료

담당: 관리자 · 통합 검증 / 의존: 1~6단계

### 구현할 내용

- 관리 화면에서 대기열, 마지막 완료 차전, 계측 누락, 재연결·기술 재실행과 판정 사유를 확인한다. 복구 작업과 결과 변경 이력을 남긴다.
- 파일 개발 모드와 로컬의 독립 운영·게임 PostgreSQL DB에서 마이그레이션과 종전 데이터 보존을 점검한다. 두 DB, 출전본, 맵, 경기 저널을 함께 복원해 종료한 경기 리플레이까지 대조한다.
- JS/C# 혼합 8명 대회와 동시 실행 한도를 넘는 65명 대회를 모집부터 폐회까지 리허설한다. 운영 동시 경기 수는 이때 측정한 호스트 용량으로 정한다.

### 완료 기준

- 배너 게시 → 참가 → 마감 → 예선/본선 → 장애 복구 → 우승 확정 → 리플레이를 일반·관리자 계정 양쪽에서 재현한다.
- 운영자에게 개최 전 점검표와 복구 절차, 마이그레이션·복원 결과를 인계한다. 모든 공식 차전에 유효 결과가 한 건이며 리플레이 점수와 최종 대진표가 일치한다.

### 구현 내용

관리자 대회 화면에 경기 실행 및 복구·결과 이력을 추가했다. 공식 경기의 대기·준비·실행·기록 확정·종료 확인·재연결·계측 누락·완료·정리 대기 건수와 최근 완료 차전을 조회하며, 상세 목록은 10건씩 조회한다. 기술 재실행은 원래 실행과 대체 실행의 관계, 원인, 요청한 관리자를 보존한다. 종료가 확인되지 않은 실행은 동일한 실행 식별자로 종료 재확인을 요청한다. 기존 스케줄러는 종료를 확인한 후에만 재실행을 허용한다. 공식 결과 변경과 수신 통지 이력도 기존 대회 레코드에 보관한다. 운영 DB v9 및 게임 DB v3의 기존 저장 구조를 사용한다.

새 경기 저널의 액션 시작 이벤트에는 캐릭터 진행 방향을 포함한다. 따라서 벽 충돌로 인한 제자리 액션도 실제 경기와 일치하게 재생할 수 있다. 이전 형식의 기록은 기존에 보관된 방향 및 이동 정보로 재생한다.

[운영 절차](event-tournament-operations-runbook.md)에 개최 전 점검표, 장애 복구, 독립 DB 마이그레이션, 두 DB와 파일의 백업·복원, 반복 가능한 로컬 리허설 명령 및 자원 설정 기준을 보관했다.

### 검증 결과

| 시나리오 | 결과 |
| --- | --- |
| 파일 저장소, 8명 JS/C# 혼합 대회 | 공식 경기 11개, 실행 시도 12개. 경기 도중 실행 호스트 재시작 후 이전 완료 결과를 유지하고 결승까지 진행했다. 별도 파일 경로에 복원한 뒤 전체 공식 리플레이를 다시 검증했다. |
| PostgreSQL 18, 8명 JS/C# 혼합 대회 | 공식 경기 10개, 실행 시도 11개. 실행 호스트 재시작 및 대체 실행을 거쳐 결승까지 완료했다. |
| PostgreSQL 18, 65명 JS/C# 혼합 대회 | 실제 합성 계정 로그인·코드 저장·제출·확정 65명, 예선 65경기, 본선·결정전 49경기. 공식 경기 114개, 실행 시도 114개. 예선 순위 65건, 진출자 64명, 공식 결과와 점수 및 판정에 사용한 계측값 대조 불일치 0건. |
| PostgreSQL 백업·복원 | 별도 운영 DB·게임 DB와 파일 경로에 복원한 뒤 두 대회의 공식 경기 124개에 대해 리플레이의 시작·끝, 결과 버전 및 점수, 전체 대진표, 진출·우승, 복구 이력과 고정 출전본 파일 해시를 검증했다. |
| DB 마이그레이션 | 운영 DB v1 → v9 데이터 보존·트랜잭션 실패 복구·체크섬 검증 통과. 게임 DB v1 → v3은 실제 완료 경기의 실행·참가자·턴·호출·저널 해시·결과·통지 등 9개 테이블의 종전 데이터 일치 확인. 신규 게임 DB 검증 34건 통과. |
| 회귀 검사 | 파일 및 PostgreSQL 대회 검사 각 231건, 엔진·저널·액션 관련 Node 검사 51건, 관리자/일반 사용자 실제 브라우저 통합 테스트 통과. 종료 재확인 중복 요청 방지, 이미 완료한 게임의 재확인 거부, 관리자 권한, 캐릭터 방향 기록 확인을 포함한다. |

65명 리허설 중 테스트 환경의 예기치 않은 재시작이 있었다. 이미 확정한 65명의 출전본과 이전 완료 경기, 진행 중인 대회를 기존 운영·게임 DB 및 영속 파일에서 복구하여 이어서 수행했다. 재개한 뒤 남은 대회를 완료하고 리플레이를 검증하는 데 614초가 걸렸다. 이후 별도 백업·복원에서도 공식 결과가 일치했다.

로컬 호스트에서 관측한 최대 자원 예약은 4,864 MiB 및 7개 프로세스이며, 대회 예선 예약 창에서 최대 4개 경기, 실제 동시 진행에서 최대 1개 경기를 확인했다. 111개 완료 경기의 종료 자원 관측치 중 최대 경기 메모리는 약 371 MiB(Windows private commit)였다. 호스트는 논리 CPU 16개 및 약 31.9 GiB RAM이다. 현재 구성의 로컬 검증 기준은 동시 공식 경기 1개다. 실제 배포 호스트에서 일반 게임, 대회, 관전 및 코드 검사를 함께 부하 시험한 후 운영 값을 확정한다.

실제 Azure VPN, 운영 PostgreSQL 및 영속 볼륨, Key Vault, Google OAuth 운영 환경과 개인정보 운영 정책은 사내 배포 준비에서 별도로 검증한다.

### 현재 저장소의 시작 지점

- [backend/tests/CoinHunter.Backend.Checks/PostgreSqlMigrationChecks.cs](../backend/tests/CoinHunter.Backend.Checks/PostgreSqlMigrationChecks.cs)
- [integration/scripts/backend-browser-smoke.js](../integration/scripts/backend-browser-smoke.js)
- [integration/test/execution-collector.test.js](../integration/test/execution-collector.test.js)
