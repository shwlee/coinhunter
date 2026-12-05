# Coin Hunter FE

`frontend/`는 독립 Node.js 패키지다. 웹서버가 브라우저 화면과 에셋을 제공하고 API 요청을 게임 운영 서비스로 중계한다.

## 로컬 실행

이 디렉터리에서 처음 한 번 설치하고 에디터를 빌드한다.

```sh
npm ci
npm run build
npm start
```

기본 공개 주소는 `http://127.0.0.1:3000`, 내부 운영 API는 `http://127.0.0.1:3101`이다. [BE](../backend/README.md)는 자기 터미널에서 시작한다. FE를 먼저 실행하면 로그인 페이지와 정적 파일을 확인할 수 있고, API 및 준비 상태는 BE가 연결될 때 사용할 수 있다. `npm run dev`는 빌드 후 실행한다.

## 별도 배포

빌드한 `public/` 전체와 `server/`, `package.json`, `package-lock.json`을 배포한다. 실행 환경에서 `npm ci --omit=dev` 후 `npm start`를 실행한다. 에디터 번들은 빌드 환경에서 생성한 `public/generated/`에 포함된다.

| 설정                                       | 용도                                                           |
| ------------------------------------------ | -------------------------------------------------------------- |
| `COINHUNTER_FE_HOST`, `COINHUNTER_FE_PORT` | FE 수신 주소와 포트. 기본은 `127.0.0.1:3000`                   |
| `COINHUNTER_PUBLIC_URL`                    | 브라우저에서 접속하는 HTTPS 공개 주소. 동일한 값을 BE에도 설정 |
| `COINHUNTER_OPERATIONS_URL`                | 고정된 내부 Operations API의 HTTP(S) 주소                      |

로컬 설정은 `.env.example`을 `.env`로 복사해 지정한다. 배포에서는 진입 프록시가 HTTPS를 종료하고, 공개 Host를 유지한 채 전달 헤더를 제거하여 FE에 연결한다. FE가 BE에 전달하는 헤더는 새로 생성한다. BE에는 FE의 실제 송신 IP를 신뢰 프록시로 등록한다. Google OAuth 비밀과 운영 저장 경로는 BE에서 관리한다.

`GET /health/live`는 FE 응답을, `GET /health/ready`는 내부 운영 API 연결을 확인한다. 점검 요청도 설정한 공개 Host를 사용한다. FE의 단독 재시작은 그 프로세스의 브라우저 연결을 끊는다. 재연결된 브라우저는 기존 BE의 세션과 경기 상태를 다시 가져올 수 있다.

`public/shared/`는 배포에 포함하는 공용 규약 사본이다. 공용 원본 변경 시 저장소 루트에서 `npm --prefix integration run sync:shared`를 실행한다.
