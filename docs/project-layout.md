# FE와 BE의 독립 패키지 구조

```text
coinhunter/
  package.json, build.mjs, start.mjs
                              로컬 통합 빌드와 실행 명령
  frontend/
    package.json, package-lock.json
    public/                     화면, 브라우저 모듈, 에셋, 빌드된 에디터
    server/                     독립 Node 웹서버와 운영 API 중계
    src/, scripts/              에디터 번들 입력과 빌드
  backend/
    package.json, package-lock.json
    CoinHunter.sln
    src/, tests/                .NET 운영 API, 실행 관리, 계약과 검사
    node/                       Node 게임 엔진, JS 실행기, 예제와 기본 맵
    scripts/                    BE 빌드, 실행, 관리자 및 유지보수
    contracts/                  실행 규약, 프롬프트 입력, 생성 데이터
    shared/                     백엔드에 포함되는 공용 규약
  integration/
    package.json, package-lock.json
    scripts/, test/             실제 FE/BE 연동, 브라우저 검사, 호환 실행과 측정
  shared/                       공용 JavaScript 규약의 편집 원본
  docs/                         설계, 계획, 검증 문서
```

FE와 BE는 상대 패키지나 저장소 루트에 설치한 Node 모듈을 사용하지 않고 각각 설치·빌드·기동한다. `shared/`와 일부 `docs/` 문서는 각 서비스가 필요한 범위만 패키지 안에 복사해 둔다. 원본 변경 후 루트에서 `npm --prefix integration run sync:shared`를 실행한다. 회귀 테스트에서 사본 동기화를 검증한다.

## 로컬 실행

터미널을 두 개 열고, 각각 저장소 루트에서 다음 명령을 실행한다.

```sh
npm --prefix backend ci
npm --prefix backend run build
npm --prefix backend start
```

```sh
npm --prefix frontend ci
npm --prefix frontend run build
npm --prefix frontend start
```

브라우저 주소는 `http://127.0.0.1:3000`이다. 저장소 루트에서는 `npm run build`로 두 패키지를 빌드하고 `npm start`로 함께 띄운다. 각 패키지 디렉터리의 명령은 해당 패키지에만 적용된다. 통합 검사와 과거 Node 경로의 검증은 `integration/`에서 실행한다. [빌드와 실행](build-and-run.md)

## 기존 데이터와 설정

새 BE 패키지의 기본 경로는 `backend/data/operations`, `backend/data/exchange`, `backend/data/execution`이다. 기존 개발 데이터가 있다면 `backend/.env`에서 각각 `../data/backend/operations`, `../data/backend/exchange`, `../data/backend/execution`으로 지정해 같은 데이터를 사용한다. 코드·맵·계정·경기 파일의 데이터 이전은 별도 절차다.

기존 루트 `.env`에 있던 Google·언어·운영 설정은 `backend/.env`로 이전한다. FE에는 공개 주소와 고정 내부 Operations URL 같은 연결 설정을 지정한다. 공용 실행 도구가 필요하면 `integration/`을 설치하되 서비스 배포 파일은 각 패키지에서 준비한다.
