# 게임 운영 서비스에서 PostgreSQL 사용하기

.NET 운영 API는 PostgreSQL에 계정, Google 신원, 관리자 권한, 알고리즘 메타데이터와 검사 결과, 경기 상태·결과·이력, 관리자 맵 리비전·게시 상태·표시 순서를 저장한다. FE는 운영 API를 호출한다. 알고리즘 원문과 재대결용 코드 사본은 운영 서비스의 파일 볼륨에 보관한다. 턴별 JSONL은 실행 서비스의 파일 볼륨에 보관한다.

## 로컬 설정

Windows 개발 환경의 테스트 DB 주소는 `127.0.0.1:5433`이고 데이터베이스 이름과 사용자 이름은 모두 `coinhunter_test`다. pgAdmin을 사용할 때도 같은 주소와 포트로 접속한다.

새 개발 DB를 준비할 때는 PostgreSQL에서 로그인 가능한 앱 계정과 전용 데이터베이스를 만들고 앱 계정을 DB 소유자로 지정한다. 연결 문자열에는 실제 서버 포트와 생성한 계정 정보를 사용한다.

1. [설정 예시](../backend/appsettings.dev.example.json)를 `backend/appsettings.dev.json`으로 복사하고 `ConnectionStrings:Operations`에 아래 형식으로 연결 문자열을 넣는다. 비밀번호는 로컬 DB 계정의 값으로 바꾼다. 실제 설정 파일은 Git에서 제외하며 `.NET Development` 환경에서 읽는다.

   ```json
   {
     "ConnectionStrings": {
       "Operations": "Host=127.0.0.1;Port=5433;Database=coinhunter_test;Username=coinhunter_test;Password=YOUR_LOCAL_DB_PASSWORD"
     }
   }
   ```

2. 저장소 루트에서 서비스를 빌드하고 연결할 DB에 스키마를 적용한다. 적용에 사용하는 DB 계정에는 스키마를 만들고 변경할 권한이 필요하다.

   ```powershell
   npm run build
   npm --prefix backend run maintenance -- postgres-status
   npm --prefix backend run maintenance -- migrate-postgres
   ```

3. `backend/.env`에 `Backend__OperationsStore=postgresql`을 추가한다. 기존 파일 데이터가 있으면 아래 이전 절차를 먼저 수행하고 루트에서 `npm start`를 실행한다. `npm start`의 FE·BE는 각각 `frontend/.env`, `backend/.env`를 읽는다. PowerShell에서 `$env:Backend__OperationsStore = 'postgresql'`로 지정한 값은 같은 이름의 파일 설정보다 우선한다.

`Backend__OperationsStore=file` 또는 설정이 비어 있으면 파일 모드로 시작한다. 기존 데이터의 PostgreSQL 전환에는 `migrate-operations`를 사용한다.

## 기존 PostgreSQL DB 업그레이드

- `postgres-status`는 현재 버전과 빌드가 요구하는 버전을 표시한다. 스키마가 비어 있으면 `v0`, 적용을 마쳤으면 `current`가 표시된다.
- 운영 API를 종료한 상태에서 새 빌드의 `migrate-postgres`를 실행한다. 빈 DB는 모든 버전을 순서대로 적용한다. 기존 DB는 열 형식과 필수 기본 키·외래 키·유일 인덱스를 확인한 뒤 새 버전을 적용한다. 기존 v1은 검증을 통과하면 적용 이력을 등록한다. `initialize-postgres`도 같은 명령으로 동작한다.
- 스키마 변경과 버전 기록은 같은 트랜잭션에서 처리한다. SQL 적용에 실패하면 이번 호출에서 실행한 변경이 롤백된다. 연결이 끊겨 적용 결과가 불확실하면 `postgres-status`로 확인한 뒤 다시 실행한다.
- 적용된 버전은 SQL 체크섬과 함께 기록한다. 새 스키마 변경은 `backend/src/CoinHunter.Infrastructure/Storage/PostgreSql/`에 다음 번호의 SQL 파일로 추가한다. v2는 알고리즘 소유자와 경기 이력 조회 인덱스를 추가하며, v3는 경기 이력 인덱스를 커서 조회 순서에 맞춘다. v4는 맵 리비전·게시 상태·표시 순서 테이블을 추가한다. v5는 활성 알고리즘 목록의 부분 인덱스를 추가한다. v6는 활성 대결 등록 ID의 고유 부분 인덱스를 추가한다. v7은 대회 운영 데이터, 차전별 실행 참조 및 공식 결과 통지 수신 기록을 추가한다. v8은 대회 종료 확인·임시 파일 정리 재시도 상태와 조회 인덱스를 추가하며 이전 종료 기록을 재처리한다. v9는 홈 배너의 단일 대회 연결·이미지 데이터를 저장하는 테이블을 추가한다. 대회의 모집 조건, 비공개 맵, 제출 영수증, 확정 상태는 v7의 대회별 JSONB 운영 레코드에 보관한다.
- 파일 모드와 PostgreSQL 모두 알고리즘 메타데이터에 UTC `deletedAt`을 기록한다. 기존 레코드는 삭제 시각이 없으면 활성 상태다. 삭제된 레코드의 원문 참조는 유지되므로 데이터 이전과 `reconcile`에서 원문 파일을 보존한다.

빌드 후 스키마 전용 회귀 검사를 실행하려면 각 검사마다 별도의 빈 DB를 준비하고 연결 문자열을 `COINHUNTER_TEST_POSTGRESQL`에 설정한다. 저장소 루트에서 아래 명령의 마지막 인자를 `fresh` 또는 `upgrade`로 지정한다.

```powershell
$testBackendRoot = (Resolve-Path backend).Path
dotnet run --project backend/tests/CoinHunter.Backend.Checks --no-build -- $testBackendRoot postgresql-migrations fresh
```

## 기존 파일 운영 데이터를 PostgreSQL로 이전

1. 파일 모드에서 진행 경기를 마치고 결과 반영을 기다린 뒤 운영 API를 종료한다. 기존 `Backend:DataRoot`의 `accounts/store.json`, `accounts/sources/`, `maps/`와 같은 시점의 실행 볼륨을 함께 백업한다.
2. 같은 `Backend:DataRoot`를 유지하고 PostgreSQL 설정을 적용한다. `migrate-postgres`로 대상 DB 스키마를 준비한 뒤 사전 점검을 실행한다.

   ```powershell
   npm --prefix backend run maintenance -- migrate-operations
   npm --prefix backend run maintenance -- migrate-operations --apply
   ```

3. 사전 점검에서 계정·Google 신원·알고리즘·완료 경기·경기 이력·코드 파일과 맵 리비전 수를 확인한다. 진행 중 경기나 종료 확인 대기가 있으면 파일 모드에서 정리한 뒤 다시 점검한다. 적용 후에 운영 API를 PostgreSQL 모드로 시작하고 재로그인한다.

사용자 UUID·권한·Google 신원, 알고리즘 리비전, 완료 경기 결과와 로그 참조, 재대결용 코드, 맵의 게시 버전과 표시 순서를 보존한다. 파일 원문은 바이트와 SHA-256을 확인한 뒤 `accounts/postgresql-sources/`로 복사한다. 구형 인라인 원문은 파일로 변환한다. 세션은 새 로그인으로 발급하며, 실행 JSONL과 결과 영수증은 실행 볼륨을 계속 사용한다.

대상 DB는 비어 있거나 이전 데이터와 정확히 일치해야 한다. 맵을 먼저 이전했다면 파일의 맵 상태와 일치할 때 재사용한다. PostgreSQL에서 새 쓰기를 열기 전에 같은 명령으로 이전 결과를 대조할 수 있다. DB 반영에 실패하면 계정·경기·맵 변경이 함께 롤백된다. 이미 복사한 원문은 보존하고 재시도에서 내용이 일치하는 파일을 재사용한다. 파일 모드 데이터가 있고 PostgreSQL 운영 테이블이 비어 있으면 새 운영 API가 이전을 안내하며 기동을 중단한다.

## 맵만 PostgreSQL로 이전

1. 운영 API를 종료하고 기존 `Backend:DataRoot` 아래의 `maps/`를 백업한다. 같은 데이터 루트와 PostgreSQL 연결을 설정하고 `migrate-postgres`로 현재 빌드의 스키마를 적용한다.
2. 저장소 루트에서 사전 점검을 실행한다. 검사한 맵과 리비전 수를 확인한 뒤 `--apply`를 실행한다.

   ```powershell
   npm --prefix backend run maintenance -- migrate-maps
   npm --prefix backend run maintenance -- migrate-maps --apply
   ```

3. 운영 API를 시작하고 관리자 맵 목록에서 최신 초안·이전 리비전·게시 여부·표시 순서를 확인한다. 플레이 화면에서 기존 게시 맵을 선택해 실행한다.

가져오기는 기존 파일을 보존하며, 같은 데이터가 이미 DB에 있으면 재실행할 수 있다. 대상 DB에 다른 맵이나 표시 순서가 있으면 충돌을 반환한다. 기존 파일 맵이 있는데 DB에 맵과 표시 순서가 모두 비어 있으면 운영 API가 이전을 안내하고 기동을 중단한다.

맵 리비전과 최신 초안·게시 포인터는 같은 트랜잭션에서 반영한다. 기본 샘플의 내용은 빌드에 포함한 읽기 전용 맵을 사용하며, 관리자 맵과 함께 지정한 표시 순서는 DB에 저장한다.

## 연결과 저장 확인

1. `http://127.0.0.1:3101/health/ready`에서 `dependencies.operations-postgresql`이 `ready`인지 확인한다. 이 항목 없이 실행 서비스만 표시되면 `backend/.env`의 저장 모드와 서버 재시작 여부를 확인한다. PostgreSQL 모드에서는 시작과 준비 상태 확인 시 스키마 이력과 필수 테이블·열·제약을 함께 확인한다. 시작 전에 문제가 발견되면 운영 API가 종료되고, 실행 중 발견되면 준비 상태가 `503`으로 응답한다.
2. 게임에 로그인하고 알고리즘 하나를 저장한다. pgAdmin에서 `coinhunter_test → Schemas → coinhunter_operations → Tables`를 연다.
3. 아래 쿼리로 접속 대상과 저장 결과를 확인한다. 로그인 상태로 경기를 완료한 뒤 새 경기 이력도 확인할 수 있다.

   ```sql
   SELECT current_database() AS database_name, inet_server_port() AS server_port;

   SELECT
       (SELECT count(*) FROM coinhunter_operations.users) AS users,
       (SELECT count(*) FROM coinhunter_operations.algorithms) AS algorithms,
       (SELECT count(*) FROM coinhunter_operations.history) AS history;
   ```

PostgreSQL 모드의 알고리즘 원문은 `Backend:DataRoot` 아래 `accounts/postgresql-sources/`에 있다. 기본 데이터 루트는 `backend/data/operations`이며 `backend/.env`에 `Backend__DataRoot`를 지정하면 그 경로를 사용한다.

대결 상대 등록은 알고리즘 메타데이터 안에 저장한다. 등록 버전이 이전 원문을 가리킬 수 있으므로 전체 원문 디렉터리를 함께 백업한다. 파일 모드에서 PostgreSQL로 이전할 때도 현재 원문과 별도로 등록 버전의 바이트와 해시를 확인해 복사한다.

알고리즘 원문과 재대결용 코드 사본은 JavaScript를 `<GUID>.js`, C#을 `<GUID>.cs`로 저장한다. 기존 `.js` 이름으로 저장된 C# 파일도 언어 메타데이터를 기준으로 읽을 수 있다.

경기 결과 저장을 다시 시도할 때는 같은 경기의 코드 사본을 재사용한다. 사본의 해시와 크기가 실제 실행 요청의 원문 정보와 일치할 때 경기 이력에서 참조한다. 이력이 아직 확정되지 않은 경기의 사본이 손상되면 실행 교환 저장소의 원본 해시와 크기를 확인한 뒤 사본을 교체한다. 오프라인 정리 명령은 결과 반영을 기다리는 경기의 사본을 보존한다.

## 응용 기능에서 운영 데이터 조회

운영 API는 계정 단건 조회, 알고리즘 조회·저장·검사 결과 반영, 경기 단건 조회와 결과 확정에 업무별 C# 메서드를 사용한다. PostgreSQL 어댑터는 해당 행만 조회하고, 경기 결과와 이력을 같은 트랜잭션에서 확정한다. 파일 모드도 동일한 저장 계약을 사용한다.

`GET /api/algorithms`와 `GET /api/history`는 요청자의 데이터만 반환한다. 페이지당 최대 100개이며, 파라미터를 생략하면 전체 목록을 반환한다.

- 알고리즘 목록은 `?limit=50&offset=0`으로 시작하고, 응답의 `nextOffset`을 다음 요청에 사용한다.
- 경기 이력은 `?limit=50`으로 시작하고, 응답의 `nextCursor`를 다음 요청의 `cursor`로 보낸다. 경기 시각과 ID를 기준으로 읽으므로 페이지를 이동하는 사이 추가된 최신 이력은 목록을 갱신하면 표시된다.

마지막 페이지의 `nextOffset` 또는 `nextCursor`는 `null`이다. 작업실과 게임의 선택 목록은 페이지를 이어서 읽는다.

## 저장 계약 검증

같은 저장 계약 검사를 파일 모드와 PostgreSQL 모드에서 실행한다. 동시 덮어쓰기와 검사 결과의 버전 일치, 사용자별 접근 제한, 중복 경기 결과 반영, 경기 ID·소유자가 다른 이력의 저장 거부, 같은 시각의 경기 이력 페이지 순서를 검사한다. HTTP 통합 검사에서는 두 저장 요청의 응답과 원문 파일이 일치하고, 다른 사용자가 원문을 읽거나 덮어쓸 수 없는지도 확인한다.

```powershell
$testBackendRoot = (Resolve-Path backend).Path
dotnet run --project backend/tests/CoinHunter.Backend.Checks --no-build -- $testBackendRoot operations-storage file
```

PostgreSQL을 검증할 때는 빌드 후 `COINHUNTER_TEST_POSTGRESQL`에 별도의 빈 DB 연결 문자열을 설정하고 위 명령의 마지막 인자를 `postgresql`로 지정한다. GitHub Actions의 [Verify 워크플로](../.github/workflows/test.yml)는 푸시와 PR에서 양쪽 저장 계약과 PostgreSQL 신규 초기화·v1 업그레이드를 임시 PostgreSQL 18 서비스로 검증한다.

## 사내 배포 설정

- 운영 API 프로세스에 `Backend__OperationsStore=postgresql`과 `ConnectionStrings__Operations`를 주입한다. 연결 문자열에는 운영 DB 주소·이름·계정·TLS 설정을 사용한다. 로컬 `appsettings.dev.json`은 Development 환경 전용이다.
- 배포 시 Azure Key Vault 연동으로 같은 구성 키 `ConnectionStrings:Operations`에 값을 공급하도록 계획하고 있다. 현재 구현은 운영 API 프로세스에 전달된 환경 변수로 연결할 수 있다.
- `migrate-postgres`를 실행한 뒤 운영 API를 시작하고 준비 상태를 확인한다. 코드 원문과 경기 코드 사본을 재시작 후에도 읽을 수 있도록 운영 데이터 경로에 영구 볼륨을 연결한다. 백업·복원 시 DB와 원문 파일 볼륨의 시점을 함께 관리한다.

대결 등록까지 복원하려면 운영 쓰기를 중단하고 PostgreSQL 덤프와 `accounts/postgresql-sources/`를 같은 시점에 보관한다. 경기 기록에서 턴별 로그도 열어야 한다면 같은 시점의 실행 볼륨도 보관한다. 복원 환경의 운영 API를 시작하기 전에 빈 대상 DB에 덤프를 적용하고 원문 디렉터리를 복원한다. `maintenance inspect`로 등록 버전을 포함한 원문 참조를 확인하고, 작성자와 다른 계정으로 로그인해 등록된 버전이 상대 목록에 표시되고 경기를 준비할 수 있는지 확인한다.

실제 운영 전환, 백업 복원과 로그 운영은 [운영 DB와 로그 저장 계획](game-operations-database-plan.md)에서 확인할 수 있다.
