# 데스크톱 Claude에게: Ollama 준비 인수인계

> 사용법: 이 파일과 `ollama_desktop_setup.ps1` 을 데스크톱의 아무 폴더에 넣고,
> 그 폴더에서 Claude Code를 열어 "ollama_desktop_claude.md 읽고 그대로 해줘" 라고 말한다.

## 무엇을 하려는가

팀 프로젝트 **HoloClassroom**: HoloLens 2로 강의실 PC 자산을 관리하는 "역 디지털 트윈".
홀로렌즈 ↔ **노트북**(Python WebSocket 서버, Unity, IP `10.0.0.172`) ↔ **이 데스크톱**(GPU, LLM).

노트북 서버의 LangGraph 에이전트가 자막용 한국어 답을 만들 때 **이 데스크톱의 Ollama**를 부른다.
이 PC에서 할 일은 **Ollama를 같은 LAN에 열고 모델을 준비하는 것뿐**이다. 코드는 노트북에 다 있고, 여기서 고칠 코드는 없다.

노트북 쪽에서 Ollama를 부르는 설정 (참고, 바꿀 필요 없음):
`ChatOllama(model, base_url=http://<이 PC>:11434, temperature=0.2, num_predict=160, num_ctx=4096, keep_alive="30m", reasoning=False)`, 연결 제한 3초, 답 20초 넘으면 템플릿 답으로 대체.

## 해야 할 일 (순서대로)

`ollama_desktop_setup.ps1` 이 아래 1~7을 전부 한다. **관리자 PowerShell** 에서:
```powershell
powershell -ExecutionPolicy Bypass -File .\ollama_desktop_setup.ps1                  # VRAM 8GB 이상
powershell -ExecutionPolicy Bypass -File .\ollama_desktop_setup.ps1 -Model exaone3.5:2.4b  # VRAM 6GB 이하
```
Claude가 관리자 권한 셸이 아니면, 사용자에게 관리자 PowerShell에서 직접 실행해 달라고 하고 출력을 받아 확인한다.
스크립트가 없거나 실패하면 수동으로:

1. GPU/VRAM 확인: `nvidia-smi --query-gpu=name,memory.total --format=csv` → 8GB 이상 `exaone3.5:7.8b`, 이하 `exaone3.5:2.4b`. NVIDIA가 없으면 CPU라 느리니 2.4b.
2. 설치: `winget install --id Ollama.Ollama -e` (이미 있으면 건너뜀)
3. 사용자 환경변수: `OLLAMA_HOST=0.0.0.0:11434`, `OLLAMA_KEEP_ALIVE=30m`
4. 방화벽(관리자): `New-NetFirewallRule -DisplayName "Ollama (HoloClassroom)" -Direction Inbound -Protocol TCP -LocalPort 11434 -Action Allow -Profile Private`
5. **Ollama 재시작** (트레이 아이콘 Quit → 다시 실행). 환경변수는 시작할 때만 읽는다.
6. `ollama pull <모델>` → `ollama run <모델> "한 문장으로 자기소개해줘"` 로 한국어 답 확인
7. IP 확인: `ipconfig` → 노트북과 같은 대역(`10.0.0.x`)이어야 한다.

## 확인할 것 (하나라도 아니면 고친다)

- [ ] `Get-NetTCPConnection -LocalPort 11434 -State Listen` 의 주소가 `0.0.0.0` 또는 `::` (127.0.0.1만이면 5번을 안 한 것)
- [ ] `Get-NetConnectionProfile` 의 NetworkCategory 가 `Private` (Public이면 방화벽 규칙이 안 먹음 → 사용자에게 설정 > 네트워크에서 "개인"으로 바꿔 달라고 함)
- [ ] 이 PC IP가 `10.0.0.x`
- [ ] 같은 질문 두 번째 답이 몇 초인지 (첫 번째는 모델 로딩 포함이라 느림). 4초 안쪽이면 좋음, 20초 넘으면 3b로 바꿈

## 하지 말 것

- 방화벽을 Public 프로필로 열지 않는다 (공용 Wi-Fi에서 LLM이 외부에 노출됨).
- 사용자 대신 비밀번호·계정을 입력하지 않는다.
- 이 PC에 HoloClassroom 저장소를 받거나 코드를 고칠 필요 없다 (서버는 노트북에서 돈다).

## 끝나면 사용자에게 이렇게 보고

```
모델: exaone3.5:7.8b   (VRAM: __GB)
데스크톱 IP: 10.0.0.__
두 번째 답 시간: __초
듣는 주소: 0.0.0.0:11434 / 네트워크: Private

노트북 Server 폴더에서:
  .venv\Scripts\python -m tools.check_llm --url http://10.0.0.__:11434 --model exaone3.5:7.8b
  .venv\Scripts\python -m server.app --llm ollama:exaone3.5:7.8b --llm-url http://10.0.0.__:11434
```
