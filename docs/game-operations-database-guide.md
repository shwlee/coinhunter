# 게임 운영 서비스에서 PostgreSQL 사용하기

.NET 운영 API는 PostgreSQL에 계정, Google 신원, 관리자 권한, 알고리즘 메타데이터와 검사 결과, 경기 상태·결과·이력을 저장한다. FE는 운영 API를 호출한다. 알고리즘 원문과 재대결용 코드 사본은 운영 서비스의 파일 볼륨에 보관한다. 맵 설정과 게임 엔진의 턴별 JSONL도 각 서비스의 파일 저장소에 보관한다.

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

2. 저장소 루트에서 서비스를 빌드하고 연결할 DB의 스키마를 초기화한다. 초기화에 사용하는 DB 계정에는 스키마를 생성할 권한이 필요하다. 같은 버전의 초기화 명령을 다시 실행할 수 있다.

   ```powershell
   npm run build
   npm --prefix backend run maintenance -- initialize-postgres
   ```

3. `backend/.env`에 `Backend__OperationsStore=postgresql`을 추가하고 루트에서 `npm start`를 실행한다. `npm start`의 FE·BE는 각각 `frontend/.env`, `backend/.env`를 읽는다. PowerShell에서 `$env:Backend__OperationsStore = 'postgresql'`로 지정한 값은 같은 이름의 파일 설정보다 우선한다.

`Backend__OperationsStore=file` 또는 설정이 비어 있으면 파일 모드로 시작한다. 빈 DB로 전환한 뒤에는 기존 파일 모드에서 작성한 알고리즘과 경기 이력을 별도 이전해야 한다.

## 연결과 저장 확인

1. `http://127.0.0.1:3101/health/ready`에서 `dependencies.operations-postgresql`이 `ready`인지 확인한다. 이 항목 없이 실행 서비스만 표시되면 `backend/.env`의 저장 모드와 서버 재시작 여부를 확인한다. PostgreSQL 모드에서 접속 또는 스키마 확인에 실패하면 운영 API가 종료된다.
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

알고리즘 원문과 재대결용 코드 사본은 JavaScript를 `<GUID>.js`, C#을 `<GUID>.cs`로 저장한다. 기존 `.js` 이름으로 저장된 C# 파일도 언어 메타데이터를 기준으로 읽을 수 있다.

## 사내 배포 설정

- 운영 API 프로세스에 `Backend__OperationsStore=postgresql`과 `ConnectionStrings__Operations`를 주입한다. 연결 문자열에는 운영 DB 주소·이름·계정·TLS 설정을 사용한다. 로컬 `appsettings.dev.json`은 Development 환경 전용이다.
- 배포 시 Azure Key Vault 연동으로 같은 구성 키 `ConnectionStrings:Operations`에 값을 공급하도록 계획하고 있다. 현재 구현은 운영 API 프로세스에 전달된 환경 변수로 연결할 수 있다.
- 스키마를 먼저 초기화한 뒤 운영 API를 실행하고 준비 상태를 확인한다. 코드 원문과 경기 코드 사본을 재시작 후에도 읽을 수 있도록 운영 데이터 경로에 영구 볼륨을 연결한다. 백업·복원 시 DB와 원문 파일 볼륨의 시점을 함께 관리한다.

배포 네트워크, 데이터 이전, 맵 저장 전환은 [운영 DB와 로그 저장 계획](game-operations-database-plan.md)에서 확인할 수 있다.
