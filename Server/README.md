# HoloClassroom 서버 (노트북용 뼈대)

HoloLens(입출력) ↔ WebSocket ↔ Fast-Path / Agent ↔ SQLite

## 실행 (PowerShell, `Server` 폴더에서)

```powershell
py -3.12 -m venv .venv; .venv\Scripts\python -m pip install -r requirements.txt   # faster-whisper 포함
.venv\Scripts\python -m server.app --reset      # 서버 시작 (ws://0.0.0.0:8765), --reset = DB 초기화, --stt none = 음성 끄기
.venv\Scripts\python -m tools.sim_client         # 다른 창에서: 안경 흉내 클라이언트 (--demo = 자동 시나리오)
.venv\Scripts\python -m unittest -v              # 테스트 (test_stt는 Whisper 로드라 ~20초)
```

## 파일

| 파일 | 하는 일 |
|---|---|
| `server/protocol.py` | 메시지 형식. 요청: hello·touch·photo·utterance·audio·confirm_reply·near·pose·offline_log 등, 명령: status·highlight·card·ghost·arrow·confirm·move·say·fit·command |
| `server/app.py` | WebSocket, 요청별 30초 제한, 하트비트(10초 ping), 출력 큐, 호출어("홀로야"/"Hey Holo")·에코 차단 |
| `server/service.py` | 역 디지털트윈 로직 (터치 → 등록 정보, 재산표 → 대조, 자리 변경) |
| `server/fastpath.py` | 정해진 말 규칙 (`rules/commands.json`: "여기로 바꿔", "취소", "그만" 등). LLM 없이 바로 답 |
| `server/agent.py` | 에이전트 자리: `mock` 또는 `langgraph` (`--agent`) |
| `server/lg_agent.py` | LangGraph 에이전트 (분류 → DB 조회 → LLM → Guard → 도구 → 출력, 점검표는 읽기 → 판정 → 설명). LLM 없거나 느리면 템플릿 답 |
| `server/lg_guard.py` | 말 종류 분류 규칙, 말에 근거가 있을 때만 도구 실행 (Guard) |
| `server/lg_prompts.py` | LLM 프롬프트(`SYSTEM`)와 답 다듬기 |
| `server/tools.py` | 에이전트 도구 13개 (길 안내, 비상구, 장소 저장, 자리 변경, 정보, look, read_tag 등) |
| `server/checklist.py` | 음성 점검표: 답 읽기(규칙표) → 판정(코드: 정상/확인 필요/주의/위험), 점검 기록 |
| `server/nav.py` | 층 도면 길 안내 (문 = 노드, 복도 = 중심선), 현장에서 저장한 장소 |
| `server/vision.py` | 재산표 QR 판독(OpenCV), YOLO로 모니터 찾기·켜짐/꺼짐 |
| `server/camera.py` | 안경이 사진을 안 보낼 때 사진 출처 (폴더, 화면 캐스트) |
| `server/tag.py` · `server/ledger.py` | 재산번호와 재산 대장(CSV) |
| `server/db.py` | SQLite: slots / assets / changes / checks. `Rooms/<방>.objects.json`에서 PC 자동 등록 (기본 301호) |
| `server/english.py` | 영어 모드("Hey Holo"로 부르면 영어, "홀로야"로 부르면 한국어): 안경에 나가는 말만 `rules/english.json` 표로 영어로 바꾼다. 듣는 말은 규칙이 영어도 알고, DB와 보고서는 한국어 |
| `server/stt.py` | faster-whisper small int8 (CPU). VAD + 확신도 + 자막 환각 필터 + 교정표(`rules/stt_fix.json`). 한 문장 ≈ 2.5초 |
| `checklists/*.json` | 점검표 규칙표. `room`으로 장소별 점검표를 고른다: 301호 `dt_closing`, 307호 `room_307`, 3층 복도 `hall3_closing` (`dt_classroom`은 시설 점검·시험용) |

## 아직 비어 있는 곳

- **STT 속도**: 노트북 CPU로 문장당 ~2.5초. GPU 본체(CUDA)로 옮기면 0.3초 안쪽 예상 → `Transcriber(device="cuda", compute_type="float16")`.
- **"응" 한 글자**: Whisper가 "음"으로 들어서 확인으로 안 받음. 안내 문구는 "네 / 바꿔줘".
- **재산번호**: 대장(`--ledger`)이 없으면 데모 번호. 실제 대장 CSV를 받으면 `tools.ledger`로 등록.

## Unity 쪽 (Assets/Classroom/Runtime)

빌드 씬은 `Assets/Scenes/Glasses.unity` 하나 (안경 모드).

| 파일 | 하는 일 |
|---|---|
| `HoloApp.cs` | 안경 앱 본체: 마이크·서버 연결·화면 표시를 묶고 서버 명령(재산표 읽기, 취소, 듣기 끄기 등)을 실행 |
| `HoloClient.cs` | WebSocket (백그라운드 수신 → ConcurrentQueue → 메인 스레드), 송신 큐 하나, 자동 재연결, ping/RTT |
| `Protocol.cs` | 서버 `protocol.py`와 같은 메시지 형식 |
| `ActionPresenter.cs` | 서버 명령 → 화면 (자막, 카드, 확인 팝업, 상태 줄) |
| `VoiceCapture.cs` | 마이크 → 에너지 VAD → PCM16 스트림. 항상 듣기, 말한 구간만 보냄 |
| `Lang.cs` | 한국어/영어 화면 글자 |
| `HoloConsole.cs` · `PanelMover.cs` · `PalmSummon.cs` · `GrabOutline.cs` | 손으로 누르는 개발자 콘솔, 패널 옮기기, 손바닥 메뉴, 잡는 영역 테두리 |
| `TwinNav.cs` · `TwinMap.cs` | 건물 트윈 위 길 안내 (피난 안내 앱의 길찾기 사용), 지금 있는 방·장소 |
| `QrAlign.cs` · `RoomAnchor.cs` · `ScanMatch.cs` · `MeshScan.cs` | 위치 맞추기: QR 위치 스티커, 공간 앵커 저장, 공간 메시와 실측 모델 맞춤 |
| `TwinSurvey.cs` | 건물 트윈 실측 (Remoting 전용) |
| `OfflineChecklist.cs` | 서버 끊김 점검: 지금 있는 장소(301호·307호·3층 복도)의 점검표를 버튼으로 답하고 기기에 저장, 연결되면 전송 |
| `AppPhoto.cs` | 앱이 직접 찍는 재산표 사진 (홀로렌즈 카메라) |
| `HeadTrackingFix.cs` | MRTK 머리 추적 상태 바인딩 보정 |

안경이 끊김 점검에 쓰는 점검표는 `Assets/Classroom/Resources/Checklists`에 있는 복사본이다. `Server/checklists`를 고치면 같이 복사한다 (`tests/test_offline.py`가 다르면 실패).

Remoting/에디터에서는 Unity와 서버가 같은 PC → `ws://127.0.0.1:8765` 그대로. 기기에 빌드할 땐 HoloApp의 Server Url을 노트북 IP로.

### 음성 프로토콜
`audio_start {reqId, sampleRate, gazeId, userPos}` → 바이너리 프레임(PCM16 LE mono) 여러 개 → `audio_end {reqId, cancel}`.
`audio_start`에 `serverEnd: true`를 넣으면 서버가 Silero VAD로 말의 끝을 찾아 `audio_stop {reqId, cancel}`을 보낸다 (말이 0.6초 멈추면, 또는 10초 동안 말이 없으면 `cancel: true`). 이때 `audio_end`는 필요 없다. 시끄러운 곳에서는 소리 크기로 끝을 알 수 없기 때문.
답은 audio_start의 reqId로 `actions` + `transcript`(들은 말) + `sttMs`.

### 음성 메모
"홀로야, 기록해줘" → 말하는 대로 받아 적음(호출어 없이, 쉬어도 안 끊김) → "기록 종료". 2분 동안 말이 없으면 저장하고 닫는다.
문장마다 바로 방 DB(`data/301.objects.db`)의 `memos`(시각·방·위치)와 `memo_lines`(문장)에 저장한다. 소리는 저장하지 않는다.
대시보드 `/inspect`의 "음성 메모"와 그날의 `/report`에 나온다. 여닫는 말은 `rules/commands.json`의 `memo_start`·`memo_end`. 서버에 연결돼 있어야 한다.

## LLM (Ollama, 데스크톱 GPU)

모델은 LG **EXAONE 3.5 (7.8B)**. 같은 문장 48개로 Gemma 3 4B·Llama 3.2 3B와 비교해 가장 정확해서 골랐다 (`tools.eval_pipeline`).
서버는 노트북, 모델은 데스크톱에서 돌린다. 같은 Wi-Fi/LAN 또는 Tailscale이면 된다.

1. **데스크톱** (관리자 PowerShell): 이 저장소의 `Server\tools\ollama_desktop_setup.ps1` 실행
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\ollama_desktop_setup.ps1                 # exaone3.5:7.8b (VRAM 8GB+)
   powershell -ExecutionPolicy Bypass -File .\ollama_desktop_setup.ps1 -Model exaone3.5:2.4b   # VRAM 6GB 이하
   ```
   Ollama 설치 → LAN에 열기(`OLLAMA_HOST=0.0.0.0`) → 방화벽 11434(개인 네트워크만) → 모델 받기 → 한국어 시험 답 → 노트북에서 칠 명령 출력.
2. **노트북**: 연결·모델·답변 속도 점검 → 서버 시작
   ```powershell
   .venv\Scripts\python -m tools.check_llm --url http://<데스크톱IP>:11434 --model exaone3.5:7.8b
   .venv\Scripts\python -m server.app --llm ollama:exaone3.5:7.8b --llm-url http://<데스크톱IP>:11434
   ```
   환경변수로도 된다: `HC_LLM=ollama:exaone3.5:7.8b`, `HC_LLM_URL=http://<IP>:11434`. `--llm`을 주면 `--agent langgraph`가 자동.

안전장치 (시연이 LLM 때문에 멈추지 않게):
- 답이 20초 넘게 안 오면 그 질문은 템플릿 답. 데스크톱이 꺼져 있으면(연결 실패) 60초 동안은 LLM을 건너뛰고 바로 템플릿 답, 그 뒤 다시 시도.
- 카드·하이라이트는 DB에서 만들고 LLM은 말(자막)만 만든다. 모델이 숫자를 지어내도 카드 내용은 정확.
- "여기로 바꿔", "재산표 읽어줘" 같은 정해진 말은 Fast-Path라 LLM을 거치지 않는다.
- 생각하는 모델의 `<think>` 부분은 잘라낸다.

모델 바꾸기는 `--llm` 한 곳. 프롬프트는 `lg_prompts.SYSTEM`, 길이·온도는 `lg_agent.get_llm`.
