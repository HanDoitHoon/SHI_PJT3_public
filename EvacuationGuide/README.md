# EvacuationGuide (FlyingDragon) — HoloLens 2 피난 안내 · 점검 앱

HoloClassroom과 별개인 Unity 프로젝트입니다. 이 폴더(`EvacuationGuide/`)를 Unity Hub에서 **프로젝트로 따로** 엽니다.

- Unity **2022.3.62f3**, MRTK3, OpenXR (Mixed Reality OpenXR 1.11.2), AR Foundation 5.2
- 빌드 대상: UWP ARM64 (HoloLens 2), 씬 `Assets/FlyingDragon/Scenes/Main.unity`
- 스크립트: `Assets/FlyingDragon/Scripts/`

## 기능

- 층 도면(로비·1F·2F·3F·4F, 도면 v3)을 실제 복도에 AR로 겹쳐 보여 주고, 가장 가까운 비상구까지 경로를 안내
- 위치 맞추기
  - **★ 여기가 원점**: 각 층 ① 자리(남쪽 계단 문 앞)에 서서 ② 쪽을 보고 누르기
  - **QR 자동 원점**: 원점 옆 벽에 `FD-ORIGIN-3F` / `FD-ORIGIN-4F` QR을 붙여 두면, 한 번 등록한 뒤로는 QR을 보기만 해도 자동으로 맞춤 (`QrOrigin.cs`)
  - 기준점 ①·② 및 추가 기준점(최소제곱 맞춤), 공간 앵커로 저장 (`BuildingCalibration.cs`)
  - 층끼리는 남·북 두 계단 위치로 맞춤 (`FloorPlanData.MapBetween`)
  - 저장된 위치 복원: 앵커가 실제로 추적될 때만 사용하고 8초 안정화 뒤 고정, 25초 안에 못 찾으면 안내 표시
- 문 관리번호 스티커 인식 (`DoorTagScanner.cs`)
  - 카메라 사진을 Windows OCR로 읽어 `24K-039` 같은 관리번호(또는 GATEMAN/ABLOY)가 보이면 문으로 확인
  - 위치는 공간 메시/도면 벽과의 교차로 구하고 가장 가까운 벽면에 맞춤, 어느 방 문인지는 도면과 대조해 자동 이름 붙임
  - 같은 문은 새로 찍지 않고 위치를 갱신(중복 병합), `doors.json`에 저장
  - 손 메뉴 '문 찾기' 페이지: 스티커 찾기 켜기/끄기, 보고 있는 문 등록, 다른 방이에요, 마지막 문 지우기
- 문 잠김 점검 체크리스트 (`InspectionChecklist.cs`, `StreamingAssets/Checklists/`)
  - 스티커로 확인한 문만 점검 항목으로 표시 (점검표 파일은 이름·점검 문구용)
  - 문 앞에 도착하면 잠김/열림/건너뛰기/나중에 카드가 앞에 뜸
  - 점검표 한눈에 보기 보드 (`ChecklistBoard.cs`)
- 건물 외곽 X-ray 와이어프레임: 밖에서 볼 때 층별 외곽·계단 표시 (`BuildingShell.cs`)
- 손 메뉴(터치 버튼) + 음성 명령 (`TouchMenu.cs`, `VoiceCommands.cs`), 음성 명령 확인 페이지

## 처음 열 때

1. UWP 서명 인증서는 저장소에 없습니다(개인 키). Player Settings > Publishing Settings > Certificate > **Create** 로 각자 만듭니다.
2. 메뉴 **FlyingDragon > Configure HoloLens 2** 로 XR/OpenXR 설정을 맞춥니다.
3. 에디터에서 시뮬레이터로 Play하려면 **FlyingDragon > Play Mode Remoting Off (simulator)**.

## QR 인쇄

`Docs/qr_origin_print.html` 을 열어 A4로 인쇄 (한 장에 한 층, 16 cm). `Docs/make_qr.py` 가 QR 생성기입니다(외부 라이브러리 없음).

## 변경 기록

- **1.0.31** 저장된 위치 복원 수정 (추적 중인 앵커만 사용, 안정화 대기, 위치가 맞기 전에는 문 찾기 카메라를 켜지 않아 QR 복원 방해 방지)
- **1.0.25–1.0.30** 음성 명령 페이지, 문 관리번호 스티커 인식·벽면 보정·중복 병합, 스티커로 확인한 문만 점검, 도착 체크 카드
- **도면 v3** 로비·1F 추가(5개 층), 건물 외곽 와이어프레임, 점검표 보드
