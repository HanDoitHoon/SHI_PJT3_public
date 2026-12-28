# HoloClassroom 팀 규칙

처음 받으면 **0번만 먼저** 하고, 나머지는 작업하면서 필요할 때 보면 된다.
기계가 막아주는 규칙은 ⛔, 사람이 지켜야 하는 규칙은 ✋.

## 0. 처음 한 번 (PC마다)

```powershell
git clone https://github.com/HanDoitHoon/HoloClassroom.git
cd HoloClassroom
powershell -ExecutionPolicy Bypass -File Tools\setup_git.ps1
```

`setup_git.ps1`이 하는 일: Unity 씬/프리팹 병합 도구(UnityYAMLMerge) 연결, 커밋 검사(아래 ⛔ 규칙) 켜기.
Unity는 **2022.3.62f3** 로 연다 (Unity Hub에서 이 버전 설치). 다른 버전으로 열면 프로젝트 전체가 바뀐다.

## 1. 브랜치

| 브랜치 | 들어가는 것 | 누가 |
|---|---|---|
| `main` | 모두가 쓰는 공용 자산: 실측 방 데이터(`Data/Rooms/`), XR/HoloLens 설정, 기본 씬 | PR로만 |
| `dev/<이름>` | 각자 작업: 앱 레이어(Runtime 스크립트), 서버, 실험 | 본인 |

- ⛔ `main`에 직접 push 금지. `dev/<이름>` → PR → 한 명 이상 확인 → merge. (GitHub 브랜치 보호로 설정)
- ✋ 하루 시작할 때 `main`을 내 브랜치로 가져온다: `git fetch; git merge origin/main`. 오래 안 가져올수록 충돌이 커진다.
- ✋ 공용으로 쓸 만한 것(모델, 재질, 설정)은 내 브랜치에 묵히지 말고 작게 PR로 `main`에 올린다.

## 2. Unity 충돌 막기 (제일 중요)

Unity 씬·프리팹은 텍스트지만 사람이 충돌을 풀기 거의 불가능하다. **같은 파일을 두 사람이 동시에 고치지 않는 것**이 유일한 해결책.

- ✋ **씬 잠금**: 공용 씬(`Assets/Scenes/Floor_3F.unity`, `Assets/Scenes/Zones/`)을 고칠 땐 단톡방에 "Floor_3F 잡음" → 끝나면 push 후 "놓음". 잡혀 있으면 기다린다.
- ✋ 실험은 내 씬에서: `Assets/Scenes/Dev_<이름>.unity` 로 복사해서 쓴다 (자기 씬은 자기만 고친다).
- ✋ 씬에 직접 배치하기보다 **프리팹**으로 만들어 프리팹 단위로 작업한다. 씬 충돌이 프리팹 하나로 줄어든다.
- ✋ 생성되는 씬(`Room_*.unity`, `DeskTest.unity`)은 손으로 고치지 않는다. 원본(spec)을 고치고 메뉴로 다시 만든다.
- ⛔ 에셋 파일과 `.meta` 는 항상 같이 커밋한다. `.meta`가 빠지면 다른 사람 PC에서 참조가 다 깨진다(분홍 재질, Missing Script).
- ✋ 파일 이동·이름 변경은 **Unity 안에서** 한다 (탐색기에서 하면 `.meta`가 따라오지 않음).
- ✋ `ProjectSettings/`, `Packages/manifest.json`(패키지 추가) 변경은 그것만 따로 커밋하고, PR에 이유를 적는다. 모두에게 영향이 간다.
- ⛔ `ProjectVersion.txt`(Unity 버전)는 팀 합의 없이 바꾸지 않는다.

## 3. 커밋에 절대 넣으면 안 되는 것 ⛔

| 무엇 | 이유 | 대신 |
|---|---|---|
| `Assets/Classroom/Fonts/MalgunGothic*` | 맑은 고딕은 재배포 불가 | 각 PC에서 메뉴가 `C:\Windows\Fonts`로 다시 만든다. 커밋할 폰트는 Noto Sans KR(OFL) |
| `*.pfx` (UWP 인증서) | 개인 키가 들어 있음 | Player Settings > Publishing > Certificate > Create 로 각자 만든다 |
| 비밀번호, 토큰, Device Portal 계정 | 공개 저장소에 남으면 지워도 기록에 남는다 | 환경변수 (`HC_DP_USER`, `HC_DP_PASS`) |
| `Library/`, `Temp/`, `Logs/`, `UserSettings/`, `*.csproj`, `*.sln` | Unity가 PC마다 다시 만든다 | — |
| `Server/.venv/`, `Server/data/*.db` | PC마다 다르고, DB는 각자 데이터 | `pip install -r requirements.txt` |
| 50MB 넘는 파일 | GitHub 한도(100MB), 저장소가 무거워짐 | 링크로 공유, 꼭 필요하면 Git LFS |

실수로 비밀번호를 push했으면: 바로 **비밀번호부터 바꾸고** 팀에 알린다. 커밋을 지우는 걸로는 부족하다.

## 4. 커밋 · PR

- ✋ 커밋 하나 = 한 가지 변경. "이것저것 수정"은 나중에 되돌릴 수가 없다.
- ✋ 메시지: 첫 줄에 **무엇을 왜** 했는지 한 줄 (한국어/영어 상관없음). 필요하면 빈 줄 뒤에 설명.
  - 좋음: `재산표 OCR: 화면 가운데부터 읽어서 0.3초로 단축`
  - 나쁨: `수정`, `ㅇㅇ`, `final_진짜최종`
- ✋ push 전에: Unity에서 **Save Project**(Ctrl+S 만으로는 프리팹/설정이 저장 안 될 수 있음), 콘솔 빨간 에러 없음 확인.
- ✋ 서버를 고쳤으면 테스트 통과 후 push:
  ```powershell
  cd Server; .venv\Scripts\python -m unittest discover -s tests
  ```
- ✋ PR 설명에: 무엇을 바꿨는지, 어떻게 확인했는지(에디터/홀로렌즈/테스트), 스크린샷 한 장.

## 5. 서버 ↔ 홀로렌즈 약속 (프로토콜)

- ✋ 메시지 형식은 두 곳에 있다: `Server/server/protocol.py` 와 `Assets/Classroom/Runtime/Protocol.cs`. **한쪽만 바꾸면 안경과 서버가 말이 안 통한다.** 항상 같은 커밋에서 둘 다.
- ✋ 필드는 추가만 하고, 지우거나 이름 바꾸는 건 팀에 먼저 말한다 (다른 사람 브랜치가 깨진다).

## 6. 데이터

- ✋ 강의실 배치는 `Assets/Classroom/Data/Rooms/<room>.spec.json`(실측값)이 원본. `*.objects.json`과 `Floor_*.unity`·`Zones/`는 생성물이라 손으로 고치지 않는다.
  ```powershell
  cd Server; .venv\Scripts\python -m tools.build_room ..\Assets\Classroom\Data\Rooms\classroom.spec.json --strict
  ```
- ✋ 서버를 `--reset` 으로 켜면 저장된 자리 보정이 지워진다. 테스트는 따로 DB로: `--db data/test.db --reset`.
- ✋ 실제 재산번호·자산 목록은 학교 자료다. 저장소가 공개라면 올리기 전에 팀·담당자와 확인한다.

## 7. AI 도구 (Claude, ChatGPT, Copilot 등)

- ✋ 써도 된다. 대신 **내가 이해하고 직접 돌려본 코드만** 커밋한다. "AI가 짠 거라 모름"은 리뷰에서 반려.
- ✋ AI에 비밀번호·계정·학교 내부 자료를 붙여넣지 않는다.
- ✋ AI가 크게 만든 부분은 PR 설명에 적는다 (리뷰할 때 더 꼼꼼히 보도록).

## 8. 막혔을 때

- 충돌이 났는데 씬/프리팹이면: 혼자 풀지 말고 **멈추고** 단톡에 올린다. `git merge --abort` 로 merge 전 상태로 돌아갈 수 있다.
- "내 PC에선 되는데": `Library/` 지우고 Unity 다시 열기 → 그래도 안 되면 Unity 버전, `.meta` 누락부터 의심.
- 커밋 검사(⛔)가 막았는데 정말 필요한 경우: 이유를 팀에 말하고 같이 판단한다. `--no-verify` 로 혼자 넘기지 않는다.
