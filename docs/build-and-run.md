# 빌드와 실행

FE와 BE는 각각의 `package.json`과 `package-lock.json`으로 설치한다. `npm run build`는 해당 패키지의 산출물을 만들고, `npm start`는 산출물을 사용한다. `npm run dev`는 빌드 후 실행한다.

| 위치 | 빌드 산출물 | 실행 프로세스 |
| --- | --- | --- |
| `frontend/` | `public/generated/code-editor.js` | FE 웹서버. 기본 포트 3000 |
| `backend/` | 생성된 게임 규약과 검사 데이터, .NET 솔루션 DLL | .NET 운영 API 3101과 실행 관리 3102. 경기마다 Node 엔진을 실행 |
| `integration/` | 통합 실행·검증 도구 | 기본 통합 명령에서 FE와 BE를 같이 실행하고 비교 시험 |

두 패키지의 의존성을 설치한 뒤 저장소 루트에서 `npm run build`로 FE와 BE를 함께 빌드한다. `npm start`로 기존 산출물을 실행하고 `Ctrl+C`로 세 서비스의 수신 포트를 정리한다. FE만 실행하려면 `npm start -- --fe`, BE만 실행하려면 `npm start -- --be`를 사용한다. 개별 빌드와 실행은 각 패키지에서 `npm run build`와 `npm start`를 실행한다.

## 호스트와 포트

| 파일 | 값 | 기본값과 역할 |
| --- | --- | --- |
| `frontend/.env` | `COINHUNTER_FE_HOST`, `COINHUNTER_FE_PORT` | `127.0.0.1`, `3000`. FE가 실제로 수신하는 주소와 포트 |
| `frontend/.env` | `COINHUNTER_OPERATIONS_URL` | `http://127.0.0.1:3101`. FE가 접속할 운영 API 주소 |
| `backend/.env` | `COINHUNTER_OPERATIONS_URL`, `COINHUNTER_EXECUTION_URL` | `http://127.0.0.1:3101`, `http://127.0.0.1:3102`. .NET 운영 API와 실행 관리 주소 |
| 양쪽 `.env` | `COINHUNTER_PUBLIC_URL` | `http://127.0.0.1:3000`. 브라우저가 접속하는 주소. Google OAuth 콜백도 이 주소를 사용 |

별도 호스트에서는 FE의 운영 API 주소를 BE의 사설 주소로 지정한다. `backend/.env`에 `Backend__AllowRemoteOperations=true`와 `Backend__TrustedProxies__0=<FE 송신 IP>`를 설정한다. 실행 관리 포트는 BE의 루프백에 둔다. [FE 배포 설정](../frontend/.env.example) · [BE 배포 설정](../backend/.env.example)

## BE 산출물과 설정

기본 .NET 출력 경로는 `backend/src/<서비스>/bin/Debug/net10.0`이다. `COINHUNTER_BUILD_CONFIGURATION`으로 `Debug` 또는 `Release`를 선택한다. 별도 출력은 `COINHUNTER_BUILD_ROOT`로 지정한다. 빌드와 실행은 같은 설정으로 실행한다.

`npm --prefix backend run maintenance -- inspect`, `admin:bootstrap`, `admin:grant`는 기존 DLL을 사용한다. 독립 BE 명령은 `backend/.env`를 읽으며 셸 변수에 우선순위를 둔다. FE는 자기 `.env`의 공개 주소·내부 API 주소·수신 주소를 사용한다.

## 검증

```sh
npm --prefix integration ci
npm --prefix integration test
npm --prefix integration run backend:test
npm --prefix integration run test:split
npm --prefix integration run test:local
```

`test:split`은 별도의 배포용 디렉터리에 FE 파일, BE 런타임과 DLL을 준비해 각각 시작한다. FE가 먼저 시작했을 때의 정적 파일과 준비 상태, 목업 로그인, 코드 업로드, SSE, FE 재시작 중 BE 세션과 경기 유지를 확인한다. 독립 배포 패키지에는 통합 테스트 도구가 필요하지 않다.
