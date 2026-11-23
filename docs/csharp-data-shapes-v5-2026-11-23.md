# C# 데이터 형식 확장 — v5

2026-11-23. 기본 값 tuple·필드 전용 struct·다차원/가변 배열을 분석기·컴파일 변환·실행 보호·게임 어댑터·프롬프트에 연결했다. 기존 사용자 클래스·생성자·속성·상속 검토는 분리한다. [프로필](../backend/contracts/csharp-bounded-profile-v5.json), [검증 집계](benchmarks/csharp-data-shapes-v5-2026-11-23.json).

## 지원 범위

| 형식          | 현재 지원                                                                                                                             |
| ------------- | ------------------------------------------------------------------------------------------------------------------------------------- |
| 기본 값 tuple | int·long·double·bool·char·string의 2~7요소. 이름/ItemN 접근, 반환·전달·분해·배열/컬렉션 요소                                          |
| 단순 struct   | 같은 파일의 전역 또는 Player 내부에 선언. 기본 타입 인스턴스 필드 1~32개. 기본 생성·객체 초기화·default·필드 읽기/쓰기                |
| 배열          | 승인된 기본 값·tuple·struct 요소. 최대 4차원, 가변 배열 중첩 8단계. 배열별 최대 1,048,576요소. Length·GetLength·인덱스·배열 foreach   |
| 컬렉션        | List<T>, Queue<T>, Dictionary<int,T>, PriorityQueue<T,int>. T는 승인된 기본 값·tuple·단순 struct. HashSet 요소·사전 키·우선순위는 int |

tuple 안에 배열·struct를 넣거나 struct 안에 배열·컬렉션·다른 struct를 넣는 중첩 데이터 모델은 이번 범위가 아니다. 사용자 정의 생성자·속성·메서드·연산자·이벤트·상속·제네릭 struct·추가 클래스는 허용하지 않는다. 직접·상호 재귀, 사용자 static, try/catch/finally, 비동기/병렬, 대기·파일·네트워크 등의 기존 금지도 유지한다.

비-int List/Queue 값의 Contains·IndexOf·Remove는 허용하지 않는다. 사용자 비교·해시 또는 boxing 기반 값 비교를 추가하지 않기 위한 범위다. 필드를 직접 비교하는 반복 탐색을 사용한다. List.RemoveAt, Queue.Dequeue/Peek, Dictionary<int,T>.ContainsKey/인덱서 읽기 등은 가능하다. Dictionary 인덱서 쓰기는 기존처럼 거절하며 Add를 사용한다.

```csharp
public class Player
{
    public struct Node { public int Position; public int First; }
    private System.Collections.Generic.Queue<Node> queue;
    private bool[,] visited;

    public void Initialize(int myNumber, int column, int row)
    {
        visited = new bool[row, column];
        queue = new System.Collections.Generic.Queue<Node>(column * row);
    }
    public string GetName() { return "데이터 형식 예제"; }
    public int MoveNext(int[] map, int myPosition, int[] items)
    {
        (int Position, int Direction) next = (myPosition, -1);
        queue.Clear();
        queue.Enqueue(new Node { Position = next.Position, First = next.Direction });
        return queue.Dequeue().First;
    }
}
```

실제로 코인을 탐색하는 [BFS 샘플](../backend/samples/csharp/structured-bfs.cs)은 tuple 위치·Step struct·Queue<Step>·bool[,] 방문 정보·int[][] 방향 정보를 함께 사용한다. 작업실에서 파일로 가져오거나 내용을 붙여 넣어 검사·테스트할 수 있다. 기존 기본 샘플 파일은 교체하지 않았다.

## 실행 보호

- 분석기는 구문뿐 아니라 해석된 타입·필드·호출 대상과 분해 변수 타입을 검사한다. object/참조 요소 tuple, 생성자·속성을 가진 struct, 승인되지 않은 컬렉션 키/비교는 거절한다.
- 다차원 크기 식은 원래 순서대로 각각 한 번만 평가한다. 차원별 길이와 곱을 제한한 뒤 할당한다. 길이 0을 포함한 비정상적으로 큰 형상도 CLR 내부 오류가 나기 전에 차단하도록 0이 아닌 차원의 곱을 제한한다.
- 배열/초기화/컬렉션의 실제 요소 저장 크기는 신뢰된 호스트의 Unsafe.SizeOf<T>로 산정한다. 사용자가 Unsafe API를 호출할 수 있게 한 것은 아니다. 배열 메타데이터와 컬렉션 성장에는 보수적인 여유를 포함하고, 생성 전 할당 예산과 기존 개수 한도를 검사한다.
- 가변 배열은 바깥 참조 배열과 각 내부 배열의 할당을 따로 검사한다. 할당량은 호출 전체에서 누적 관찰한다. 복합 값 컬렉션의 생성·성장에도 같은 보호를 적용한다.
- 기존 메서드·반복문 시간 확인과 500ms 판정은 유지한다. 정상 timeout은 같은 인스턴스와 중단 전 필드 상태를 유지한다. 할당/operation-limit·일반 예외는 기존 정책대로 종료될 수 있다. 모든 native/JIT/GC 경계를 정확한 500ms에 선점한다는 보장은 추가하지 않았다.

## 버전과 작성 도우미

프로필은 `csharp-restricted-c1-v5`, 분석기는 `c1-6`, guard는 `c2-poll-bounded-v5`다. 운영 검사 버전·호스트 준비 신원·Node 게임 어댑터를 함께 갱신했다. 이전 v4의 DLL/검사 결과를 v5 결과로 재사용하지 않으며 재준비·재검사가 필요하다. 이전 원문을 지우거나 바꾸지 않는다.

[전체 작성 규약](algorithm-authoring-rules-csharp.md)과 후속 요청 요약에 새 형식을 반영했다. 기본 골격과 게임 함수 입력은 그대로며 map/items는 여전히 1차원 int[]다. 내부 자료구조만 필요에 따라 변환해 사용한다. 규약의 tuple/struct/배열 범위는 v5 JSON에서 치환하며 프롬프트 식별자도 갱신된다.

## 검증

- 별도 빌드 `artifacts/csharp-values-build`: 경고/오류 0개.
- 정적 분석 회귀 66건, 새 데이터 형식 68건. 새 검사에는 실제 컴파일·값 연산·다차원/가변/초기화·복합 컬렉션·차원 곱/overflow·할당 전 예산·금지 타입/분해·동일 인스턴스 timeout 복구와 BFS 탐색이 포함된다. 실행은 별도 OS 제한 프로세스에서 수행했다.
- 기존 시간/인스턴스 검사 293건, 계정 검사 44건, 혼합 게임·중지·장애 검사 39건, 사용자 연결 컴포넌트 22건 통과.
- Node 프롬프트/어댑터 집중 검사 57건, 브라우저 컴포넌트 13시나리오 통과.
- 실제 두 서비스와 브라우저에서 새 BFS 샘플을 검사하고 게임에서 코인 점수를 획득하는 경로를 확인했다. 외부 AI 출력은 샘플로 대체했으며 API 키나 외부 AI는 사용하지 않았다.

재현: `COINHUNTER_BUILD_ROOT=artifacts/csharp-values-build`로 BE 빌드 후 .NET 체크 실행 파일에 저장소 루트와 `csharp-values`를 전달한다. 실제 서비스 검사는 같은 build root와 `COINHUNTER_CSHARP_TEST_SOURCE=backend/samples/csharp/structured-bfs.cs`, `COINHUNTER_LANGUAGE_PROMPTS_REPORT=artifacts/csharp-values-browser.json` 환경 변수로 `node scripts/language-prompts-smoke.js`를 실행한다. 사용자 .env·실제 데이터·정상 개발 서버 설정은 변경하지 않는다.

이번 확장은 C# 기본 활성화·전체 최종 인수·장시간 부하 재승인·Linux 격리·엄격한 정지 보장을 뜻하지 않는다. 기존 R1(비정상 종료의 잠정 결과 반영)은 수정하지 않았다. 사용자 클래스 확장과 나머지 관문은 [남은 작업](remaining-work.md)에 유지한다.
