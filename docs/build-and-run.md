# 빌드와 실행 분리

2026-11-23. .NET 운영 API·실행 서비스와 Node FE 중계의 로컬 실행 명령을 분리했다. C# 사용자 코드의 준비/컴파일 수명과는 별개로 서비스 자체의 빌드 절차를 다룬다.

## 명령

| 명령                                                                   | 수행 내용                                                                                |
| ---------------------------------------------------------------------- | ---------------------------------------------------------------------------------------- |
| `npm run build`                                                        | 에디터 번들 → 게임 규약/샘플/검사 데이터 생성 → .NET restore/build. 서버는 시작하지 않음 |
| `npm start`                                                            | 기존 DLL·생성 데이터·에디터 번들 확인 → BE 두 개와 FE 중계 실행. 빌드하지 않음           |
| `npm run dev`                                                          | 전체 build 후 전체 서비스 실행                                                           |
| `npm run backend:build`                                                | BE 생성 데이터와 .NET 솔루션 빌드                                                        |
| `npm run backend:start`                                                | 기존 산출물로 BE 두 개만 실행                                                            |
| `npm run backend:web`                                                  | 기존 산출물로 BE 두 개와 FE 중계 실행                                                    |
| `npm run backend:dev`                                                  | BE 빌드 후 BE 두 개 실행                                                                 |
| `npm run build:editor`                                                 | 에디터 번들만 빌드                                                                       |
| `npm run backend:test`                                                 | 검증을 위해 BE 빌드 후 테스트 실행                                                       |
| `npm run backend:maintenance -- ...`, `admin:bootstrap`, `admin:grant` | 기존 운영 DLL로 유지보수 수행. 자동 빌드 없음                                            |

처음 설치하거나 FE/BE/규약 소스를 변경했다면 다음 순서로 실행한다.

```sh
npm ci
npm run build
npm start
```

개발 중에는 `npm run dev`로 빌드와 실행을 한 번에 수행할 수 있다. 이미 빌드된 서버를 재시작하기만 할 때는 `npm start`를 사용한다. 시작 명령에 숨은 `prestart` 빌드 단계는 없다.

전체 build/start/dev는 루트 `.env`를 읽고 기존 셸 변수를 우선한다. 직접 실행하는 `scripts/backend.js`와 `backend:*`는 기존처럼 `.env`를 자동으로 읽지 않으므로 필요한 변수를 셸에서 전달한다. 관리자/유지보수 명령은 기존처럼 `.env`를 읽는다.

## 산출물과 설정

기본 .NET 출력은 `backend/src/<서비스>/bin/Debug/net10.0`이다. 다음 환경 변수를 빌드와 실행 양쪽에 동일하게 설정할 수 있다.

| 변수                             | 의미                                                                                   |
| -------------------------------- | -------------------------------------------------------------------------------------- |
| `COINHUNTER_BUILD_CONFIGURATION` | `Debug`(기본) 또는 `Release`. 다른 값은 시작 전에 거절                                 |
| `COINHUNTER_BUILD_ROOT`          | 선택적 격리 출력 루트. 서비스 DLL은 `<root>/bin/<서비스>/debug 또는 release/`에서 선택 |

PowerShell에서 Release로 실행하는 예:

```powershell
$env:COINHUNTER_BUILD_CONFIGURATION = 'Release'
npm run build
npm start
```

`COINHUNTER_BUILD_CONFIGURATION`는 무시된 로컬 `.env`에 둘 수도 있다. Debug/Release는 컴파일 구성이다. 현재 로컬 launcher의 Development/loopback 정책을 운영 배포 정책으로 전환하는 설정은 아니다.

시작 전에는 서비스 DLL과 deps/runtimeconfig, 생성된 game-content/preflight JSON을 확인하고, FE를 포함하면 에디터 번들도 확인한다. 파일이 없으면 서비스를 띄우거나 데이터를 만들기 전에 필요한 build/dev 명령을 안내한다. 명시한 C# 호스트 경로는 기존처럼 존중한다. 존재하는 산출물을 소스와 자동 비교해 갱신하지 않으므로 소스 수정 후 재빌드는 사용자가 명시적으로 수행한다.

실행 경로에서 빌드 전용 Prettier·esbuild·콘텐츠 생성 모듈을 로딩하지 않도록 동적 import를 빌드 함수 안으로 옮겼다. 빌드 환경에서는 개발 의존성이 필요하다. 실제 운영 패키지의 런타임 의존성·볼륨·설정 주입·publish 디렉터리 구성은 컨테이너/배포 단계에서 별도로 확정한다.

## 검증

`npm run test:build-start`는 임시 build/data/포트와 빈 테스트 `.env`로 실제 명령을 실행한다. 누락 산출물 안내, build와 dev, Debug/Release, FE/BE 독립 시작, 유지보수와 정상 종료를 확인한다. 시작/유지보수 때 빌드 모듈의 import를 금지하고 DLL·생성 데이터·에디터 번들의 해시와 수정 시각이 변하지 않는지 검사한다.

로컬 검증 11건과 기존 launcher 검사를 통과했다. [검증 집계](benchmarks/build-and-run-2026-11-23.json)를 보관한다.

원래 개발 서버·사용자 계정·실제 `.env`를 바꾸지 않는다. 결과는 `artifacts/build-start-smoke.json`에 보관한다. 기존 `scripts/backend-launcher-smoke.js`도 사전에 빌드한 산출물로 실행하도록 설명과 격리 설정 전달을 갱신했다.

배포는 빌드 환경에서 산출물을 준비하고 실행 환경에서 이를 기동하는 순서로 연결한다. 이번 작업은 로컬 명령의 분리이며 컨테이너 생성이나 실제 사내 배포를 수행한 것은 아니다.
