using System;
using System.Collections.Generic;
using UnityEngine;
#if UNITY_EDITOR_WIN || UNITY_WSA
using UnityEngine.Windows.Speech;
#endif

namespace FlyingDragon
{
    /// <summary>
    /// Voice commands for the HoloLens, where there is no keyboard. Every command answers out loud
    /// (VoiceFeedback) and on the panel, so the wearer knows it was heard.
    /// English keywords: HoloLens speech recognition follows the device's (English) speech language.
    ///   "mark one" / "mark two" = two-point calibration at the floor's two marked spots (best)
    ///   "mark here" = drop a numbered pin   "clear pins" = remove the pins
    ///   "show map" / "hide map" = 2D floor plan with your position and the marks
    ///   "where am I" = say the floor and room
    ///   "reset" = re-anchor here (key C)       "align walls" = snap to walls (R)
    ///   "turn left/right" (+-2°), "turn left/right more" (+-10°)
    ///   "move forward/back" (20 cm), "move forward/back more" (1 m)
    ///   "bigger/smaller" = map scale            "floor up/down" = show next/previous floor
    ///   "show/hide plan", "show/hide mesh"
    ///   "second/third/fourth floor" = show that floor's plan, lined up above/below where you stand
    ///   ("reset" = you stand at the start spot of the floor whose plan is shown)
    ///   Checklist: "start/stop inspection", "pass" (= "locked"), "fail" (= "unlocked"), "skip", "undo"
    ///   "voice on" / "voice off" = spoken replies on/off
    ///
    /// English replies never contain a keyword, and anything heard while a reply is playing is
    /// ignored, so the app can't trigger itself.
    /// </summary>
    public class VoiceCommands : MonoBehaviour
    {
        [SerializeField] FloorGuide m_Guide;
        [SerializeField] SpatialMeshView m_Mesh;
        [SerializeField] InspectionChecklist m_Checklist;
        [SerializeField] PlanMapView m_Map;

        // A command runs and returns its reply (Korean, English).
        readonly Dictionary<string, Func<(string ko, string en)>> m_Commands = new Dictionary<string, Func<(string, string)>>();

        void Start()
        {
            if (m_Guide == null) m_Guide = FindObjectOfType<FloorGuide>();
            if (m_Mesh == null) m_Mesh = FindObjectOfType<SpatialMeshView>();
            if (m_Checklist == null) m_Checklist = FindObjectOfType<InspectionChecklist>();
            if (m_Map == null) m_Map = FindObjectOfType<PlanMapView>();
            if (m_Guide == null) return;

            // the glasses' memory (ContextRecorder)
            m_Commands["record status"] = RecordStatus;
            m_Commands["position okay"] = () => PositionGuard.Instance != null
                ? PositionGuard.Instance.Confirm() : ("위치 감시가 꺼져 있어요.", "Position guard is off.");

            // calibration
            m_Commands["mark one"] = () => m_Guide.MarkOne();
            m_Commands["mark two"] = () => m_Guide.MarkTwo();
            m_Commands["add point"] = AddPoint;
            m_Commands["origin here"] = () => BuildingCalibration.Instance != null
                ? BuildingCalibration.Instance.SetOriginHere() : ("원점 기능을 쓸 수 없어요.", "Origin setting is unavailable.");
            m_Commands["register code"] = () => QrOrigin.Instance != null
                ? QrOrigin.Instance.Register() : ("QR 기능을 쓸 수 없어요.", "QR codes are unavailable.");
            m_Commands["remove point"] = () => BuildingCalibration.Instance != null
                ? BuildingCalibration.Instance.RemoveLastPoint() : ("기준점 기능을 쓸 수 없어요.", "Reference points are unavailable.");
            m_Commands["forget calibration"] = () =>
            {
                if (BuildingCalibration.Instance != null) BuildingCalibration.Instance.ClearAll();
                return ("모든 층의 보정을 지웠어요. 기준점1부터 다시 찍어 주세요.", "Every floor's alignment was erased.");
            };
            m_Commands["reset"] = () => { m_Guide.Reanchor(); return ("지금 위치를 시작 지점으로 다시 맞췄어요.", "Plan re-anchored where you stand."); };
            m_Commands["auto walls on"] = () => { m_Guide.AutoWallCorrection = true; return ("벽 자동 보정을 켰어요. 걸으면서 주변 벽을 보면 위치를 조금씩 고쳐요.", "Wall tracking on."); };
            m_Commands["auto walls off"] = () => { m_Guide.AutoWallCorrection = false; return ("벽 자동 보정을 껐어요.", "Wall tracking off."); };
            m_Commands["align walls"] = () => { m_Guide.RequestWallAlign(); return ("벽 방향에 맞출게요.", "Snapping to the walls."); };
            m_Commands["turn left"] = () => { m_Guide.RotatePlan(-2f); return ("왼쪽으로 조금 돌렸어요.", "Rotated a little to the left."); };
            m_Commands["turn right"] = () => { m_Guide.RotatePlan(2f); return ("오른쪽으로 조금 돌렸어요.", "Rotated a little to the right."); };
            m_Commands["turn left more"] = () => { m_Guide.RotatePlan(-10f); return ("왼쪽으로 크게 돌렸어요.", "Rotated ten degrees to the left."); };
            m_Commands["turn right more"] = () => { m_Guide.RotatePlan(10f); return ("오른쪽으로 크게 돌렸어요.", "Rotated ten degrees to the right."); };
            m_Commands["move forward"] = () => { m_Guide.MovePlanForward(0.2f); return ("앞으로 20센티 옮겼어요.", "Shifted twenty centimeters ahead."); };
            m_Commands["move back"] = () => { m_Guide.MovePlanForward(-0.2f); return ("뒤로 20센티 옮겼어요.", "Shifted twenty centimeters backward."); };
            m_Commands["move forward more"] = () => { m_Guide.MovePlanForward(1f); return ("앞으로 1미터 옮겼어요.", "Shifted one meter ahead."); };
            m_Commands["move back more"] = () => { m_Guide.MovePlanForward(-1f); return ("뒤로 1미터 옮겼어요.", "Shifted one meter backward."); };
            m_Commands["bigger"] = () => { m_Guide.ScalePlan(1.05f); return ("도면을 조금 키웠어요.", "Plan enlarged."); };
            m_Commands["smaller"] = () => { m_Guide.ScalePlan(1f / 1.05f); return ("도면을 조금 줄였어요.", "Plan reduced."); };

            // floors
            m_Commands["floor up"] = () => FloorReply(() => m_Guide.ViewFloorStep(1));
            m_Commands["floor down"] = () => FloorReply(() => m_Guide.ViewFloorStep(-1));
            m_Commands["second floor"] = () => FloorReply(() => m_Guide.SelectFloor("2F"));
            m_Commands["third floor"] = () => FloorReply(() => m_Guide.SelectFloor("3F"));
            m_Commands["fourth floor"] = () => FloorReply(() => m_Guide.SelectFloor("4F"));
            m_Commands["first floor"] = () => FloorReply(() => m_Guide.SelectFloor("1F"));
            m_Commands["lobby"] = () => FloorReply(() => m_Guide.SelectFloor("로비"));
            m_Commands["ground floor"] = () => FloorReply(() => m_Guide.SelectFloor("로비"));
            // outside: stand at a corner of the building, pick it on the 2D map (the 로비 plan shows the corners)
            m_Commands["outside point"] = OutsidePoint;
            m_Commands["lock plan"] = () =>
            {
                if (BuildingCalibration.Instance == null) return ("도면 고정을 쓸 수 없어요.", "Lock unavailable.");
                BuildingCalibration.Instance.Locked = true;
                return ("도면을 지금 자리에 고정했어요.", "Plan locked.");
            };
            m_Commands["unlock plan"] = () =>
            {
                if (BuildingCalibration.Instance == null) return ("도면 고정을 쓸 수 없어요.", "Lock unavailable.");
                BuildingCalibration.Instance.Locked = false;
                return ("고정을 풀었어요. 저장된 기준점과 벽에 계속 맞춰요.", "Plan unlocked.");
            };
            m_Commands["which floor"] = m_Commands["select floor"] = () =>
            {
                var menu = FindObjectOfType<TouchMenu>();
                if (menu == null) return ("층 선택을 쓸 수 없어요.", "Floor picker unavailable.");
                menu.ShowFloorPicker(true);
                return ("지금 있는 층을 눌러 주세요.", "Tap the floor you are on.");
            };
            // while the map waits for a corner: say its number instead of pointing at it
            string[] nums = { "one", "two", "three", "four", "five", "six" };
            for (int i = 0; i < nums.Length; i++)
            {
                int k = i;
                m_Commands["corner " + nums[i]] = () => PickCorner(k);
            }
            m_Commands["show building"] = () => ShellReply(BuildingShell.Mode.Always, "건물 투시를 항상 켰어요.", "Building view always on.");
            m_Commands["hide building"] = () => ShellReply(BuildingShell.Mode.Off, "건물 투시를 껐어요.", "Building view off.");
            m_Commands["building auto"] = () => ShellReply(BuildingShell.Mode.Auto, "건물 밖에 있을 때만 건물 투시를 보여 줄게요.", "Building view shown outside only.");

            // display
            m_Commands["show plan"] = () => { m_Guide.PlanVisible = true; return ("도면을 켰어요.", "Plan on."); };
            m_Commands["hide plan"] = () => { m_Guide.PlanVisible = false; return ("도면을 껐어요.", "Plan off."); };
            m_Commands["show mesh"] = () => { if (m_Mesh != null) m_Mesh.ShowMesh = true; return ("공간 메시를 켰어요.", "Room mesh on."); };
            m_Commands["hide mesh"] = () => { if (m_Mesh != null) m_Mesh.ShowMesh = false; return ("공간 메시를 껐어요.", "Room mesh off."); };
            m_Commands["where am I"] = WhereAmI;
            m_Commands["simple view"] = () => { m_Guide.DetailView = false; return ("간단히 보기로 바꿨어요. 바닥 선과 짧은 이름만 보여요.", "Simple view."); };
            m_Commands["detailed view"] = () => { m_Guide.DetailView = true; return ("자세히 보기로 바꿨어요.", "Detailed view."); };

            // points and the 2D map
            if (m_Map != null)
            {
                m_Commands["mark here"] = () =>
                {
                    int n = m_Map.MarkHere();
                    return (string.Format("{0}번 점을 찍었어요.", n), string.Format("Pin {0} placed.", n));
                };
                m_Commands["clear pins"] = () => { m_Map.ClearPins(); return ("찍은 점을 모두 지웠어요.", "All pins removed."); };
                m_Commands["show map"] = () => { m_Map.MapVisible = true; return ("2D 도면을 띄웠어요.", "Floor map displayed."); };
                m_Commands["hide map"] = () => { m_Map.MapVisible = false; return ("2D 도면을 닫았어요.", "Floor map closed."); };
            }

            // inspection checklist
            if (m_Checklist != null)
            {
                m_Commands["start inspection"] = () =>
                {
                    m_Checklist.StartInspection();
                    return ("점검을 시작해요. 첫 번째 문으로 가 주세요.", "Inspection started. Head to the first door.");
                };
                m_Commands["stop inspection"] = () => { m_Checklist.StopInspection(); return ("점검을 마쳤어요.", "Inspection ended."); };
                Func<(string, string)> secured = () => { m_Checklist.Pass(); return Recorded("Recorded as secured."); };
                Func<(string, string)> open = () => { m_Checklist.Fail(); return Recorded("Recorded as open."); };
                m_Commands["pass"] = secured;
                m_Commands["locked"] = secured;
                m_Commands["fail"] = open;
                m_Commands["unlocked"] = open;
                m_Commands["show checklist"] = () =>
                {
                    if (ChecklistBoard.Instance == null) return ("점검표를 띄울 수 없어요.", "Checklist board unavailable.");
                    ChecklistBoard.Instance.Visible = true;
                    return (string.Format("{0} 점검표예요. 남은 문 {1}개.", m_Checklist.ChecklistTitle, m_Checklist.PendingCount), "Checklist opened.");
                };
                m_Commands["hide checklist"] = () => { if (ChecklistBoard.Instance != null) ChecklistBoard.Instance.Visible = false; return ("점검표를 닫았어요.", "Checklist closed."); };
                m_Commands["skip"] = () => { m_Checklist.Skip(); return Recorded("Item deferred."); };
                m_Commands["undo"] = () => { m_Checklist.Undo(); return Recorded("Last entry reverted.", false); };
            }

            // touch menu (TouchMenu adds itself after the scene loads, before Start)
            var menu = FindObjectOfType<TouchMenu>();
            if (menu != null)
            {
                m_Commands["show menu"] = () => { menu.Visible = true; return ("버튼 메뉴를 펼쳤어요.", "Button panel opened."); };
                m_Commands["hide menu"] = () => { menu.Visible = false; return ("버튼 메뉴를 접었어요.", "Button panel folded."); };
                m_Commands["menu bigger"] = () => { menu.Bigger(); return ("메뉴를 키웠어요.", "Panel enlarged."); };
                m_Commands["menu smaller"] = () => { menu.Smaller(); return ("메뉴를 줄였어요.", "Panel reduced."); };
                m_Commands["menu here"] = () => { menu.BringHere(); menu.Visible = true; return ("메뉴를 앞으로 가져왔어요.", "Panel brought in front of you."); };
            }

            m_Commands["voice off"] = () =>
            {
                if (VoiceFeedback.Instance != null) VoiceFeedback.Instance.Enabled = false;
                return ("", "");
            };
            m_Commands["voice on"] = () =>
            {
                if (VoiceFeedback.Instance != null) VoiceFeedback.Instance.Enabled = true;
                return ("음성 안내를 켰어요.", "Spoken replies on.");
            };
            // doors: found by the lock's asset sticker (camera), or the door being looked at
            m_Commands["scan doors"] = () =>
            {
                if (DoorTagScanner.Instance == null) return ("문 찾기를 쓸 수 없어요.", "Door scan unavailable.");
                if (LiveCamera.Instance != null) LiveCamera.Instance.On = false;   // both use the camera
                DoorTagScanner.Instance.Scanning = true;
                return ("문 스티커 찾기를 켰어요. 도어락 위 스티커를 1미터 안에서 잠깐 바라봐 주세요.", "Door scan on.");
            };
            m_Commands["stop scanning"] = () =>
            {
                if (DoorTagScanner.Instance != null) DoorTagScanner.Instance.Scanning = false;
                return ("문 스티커 찾기를 껐어요.", "Door scan off.");
            };
            // live check: pictures to the PC (live.py), every event spoken
            m_Commands["live on"] = () =>
            {
                if (LiveCamera.Instance == null) return ("실시간 분석을 쓸 수 없어요.", "Live check unavailable.");
                LiveCamera.Instance.On = true;
                return ("실시간 분석을 켰어요. 문 앞, 손잡이 잡음, 열림이나 잠김을 바로 알려 드려요.", "Live check on.");
            };
            m_Commands["live off"] = () =>
            {
                if (LiveCamera.Instance != null) LiveCamera.Instance.On = false;
                return ("실시간 분석을 껐어요.", "Live check off.");
            };
            m_Commands["door here"] = () => DoorTagScanner.Instance != null ? DoorTagScanner.Instance.DoorAhead() : ("문 찾기를 쓸 수 없어요.", "Unavailable.");
            m_Commands["other room"] = () => DoorTagScanner.Instance != null ? DoorTagScanner.Instance.OtherRoom() : ("문 찾기를 쓸 수 없어요.", "Unavailable.");
            m_Commands["remove door"] = () => DoorTagScanner.Instance != null ? DoorTagScanner.Instance.RemoveDoor() : ("문 찾기를 쓸 수 없어요.", "Unavailable.");
            m_Commands["door menu"] = () =>
            {
                var menu = FindObjectOfType<TouchMenu>();
                if (menu != null) menu.ShowDoorPage();
                return ("", "");
            };

            // checking that the microphone and speech work at all
            m_Commands["test voice"] = m_Commands["hello"] = () => ("음성 명령이 잘 들려요.", "I can hear you.");
            m_Commands["voice help"] = () =>
            {
                var menu = FindObjectOfType<TouchMenu>();
                if (menu != null) menu.ShowVoicePage();
                return ("메뉴에 말할 수 있는 명령을 띄웠어요.", "Voice commands listed on the menu.");
            };

            if (CommandsOn) StartRecognizer(); else Status = "꺼짐";
        }

        const string k_OnKey = "Voice.Commands";
        /// <summary>Last command heard (or almost heard) and when; shown on the menu's voice page.</summary>
        public string LastHeard { get; private set; } = "";
        public float LastHeardTime { get; private set; } = -1f;
        void Heard(string text) { LastHeard = text; LastHeardTime = Time.unscaledTime; }

        /// <summary>Voice commands listening on/off (saved). Off stops the microphone recognizer.</summary>
        public bool CommandsOn
        {
            get => PlayerPrefs.GetInt(k_OnKey, 1) == 1;
            set
            {
                PlayerPrefs.SetInt(k_OnKey, value ? 1 : 0);
                PlayerPrefs.Save();
                if (value) Restart(); else StopRecognizer();
            }
        }

        int m_RefCount;

        // Open the 2D map and wait for the wearer to tap where they stand; the result is spoken then.
        (string, string) AddPoint()
        {
            var bc = BuildingCalibration.Instance;
            if (m_Map == null || bc == null) return ("기준점 기능을 쓸 수 없어요.", "Reference points are unavailable.");
            m_Map.BeginPick((map, what) =>
            {
                var world = m_Guide.FloorUnderWearer();
                var (ko, en) = bc.AddPoint(map, what);
                m_Map.ShowReference(++m_RefCount, world);
                m_Guide.ShowHeard("기준점 추가 → " + ko);
                if (VoiceFeedback.Instance != null) VoiceFeedback.Instance.Say(ko, en);
            });
            return ("문턱이나 기준점 위에 서서, 2D 도면의 하늘색 점 중 지금 서 있는 곳을 가리키고 손가락을 집어 주세요.", "Stand on a door threshold, point at it on the floor map and pinch.");
        }

        (string, string) PickCorner(int k)
        {
            var corners = FloorPlanData.OutlineCorners();
            if (m_Map == null || !m_Map.Picking || FloorPlanData.Current != FloorPlanData.Lobby || k >= corners.Count)
                return ("먼저 '아웃사이드 포인트'로 모서리 찍기를 시작해 주세요.", "Say \"outside point\" first.");
            m_Map.PickMap(corners[k].Key);
            return (corners[k].Value + " 을(를) 찍었어요.", "Corner " + (k + 1) + " picked.");
        }

        (string, string) ShellReply(BuildingShell.Mode mode, string ko, string en)
        {
            if (BuildingShell.Instance == null) return ("건물 투시를 쓸 수 없어요.", "Building view unavailable.");
            BuildingShell.Instance.ShellMode = mode;
            return (ko, en);
        }

        // From outside: switch to the 로비 plan (outline corners) and pick the corner the wearer stands at.
        (string, string) OutsidePoint()
        {
            if (FloorPlanData.Current != FloorPlanData.Lobby) m_Guide.SelectFloor("로비");
            if (m_Map != null) m_Map.MapVisible = true;
            AddPoint();
            return ("건물 모서리에 바짝 붙어 서서, 2D 도면에서 그 모서리 근처를 가리키고 손가락을 집거나 '코너 원'처럼 번호를 말해 주세요. 두 모서리를 찍으면 건물 전체가 맞춰져요.",
                    "Stand right at a corner of the building, point at it on the map and pinch. Two corners place the whole building.");
        }

        (string, string) FloorReply(Action change)
        {
            var before = m_Guide.FloorName;
            change();
            if (m_Guide.FloorName == before)
                return ("그 층 도면은 아직 없어요.", "There is no plan for that level yet.");
            int level = m_Guide.ViewedLevel;
            return m_Guide.FloorOffset == 0
                ? (string.Format("{0}층 도면으로 돌아왔어요.", level), string.Format("Back to the level {0} plan.", level))
                : (string.Format("{0}층 도면을 {1} 보여 줄게요.", level, m_Guide.FloorOffset > 0 ? "위에" : "아래에"),
                   string.Format("Showing the level {0} plan {1} you.", level, m_Guide.FloorOffset > 0 ? "above" : "below"));
        }

        (string, string) WhereAmI()
        {
            var here = m_Guide.CurrentMapPosition;
            int r = FloorPlanData.RoomAt(here);
            var room = r >= 0 ? FloorPlanData.Rooms[r] : default;
            return r >= 0
                ? (string.Format("{0}층 {1}에 있어요.", m_Guide.PhysicalLevel, room.Name), string.Format("Level {0}, {1}.", m_Guide.PhysicalLevel, room.English))
                : ("도면 밖이에요. 위치를 다시 맞춰 주세요.", "You are outside the plan. Please calibrate again.");
        }

        (string, string) Recorded(string en, bool checkRefused = true)
        {
            if (checkRefused && m_Checklist.Refused.Length > 0) return (m_Checklist.Refused, "Not recorded. Which door?");
            var last = m_Checklist.LastAction;
            var next = m_Checklist.CurrentItemTitle;
            var ko = string.IsNullOrEmpty(last) ? "기록할 항목이 없어요." : last.Replace("→", ",") + " 기록했어요.";
            if (m_Checklist.Active && next == null) ko += " 모든 항목을 마쳤어요.";
            else if (next != null) ko += " 다음은 " + next + "이에요.";
            return (ko, en);
        }

        void Run(string phrase)
        {
            if (!m_Commands.TryGetValue(phrase, out var command)) return;
            Debug.Log("Voice: " + phrase);
            Heard(phrase);
            var (ko, en) = command();
            ContextRecorder.Log("voice_command", "phrase", phrase, "reply", ko);
            m_Guide.ShowHeard(string.IsNullOrEmpty(ko) ? phrase : phrase + " → " + ko);
            if (VoiceFeedback.Instance != null) VoiceFeedback.Instance.Say(ko, en);
        }

        (string, string) RecordStatus()
        {
            var r = ContextRecorder.Instance;
            if (r == null) return ("기록 기능이 꺼져 있어요.", "Recording is off.");
            return (string.Format("지금까지 {0}건 기록했어요. {1}.", r.Count, r.Link),
                    string.Format("{0} events recorded.", r.Count));
        }

        /// <summary>Run a command as if it had been spoken (editor testing).</summary>
        public void Simulate(string phrase) => Run(phrase);

#if UNITY_EDITOR_WIN || UNITY_WSA
        KeywordRecognizer m_Recognizer;
        float m_NextCheck;
        int m_Restarts;
        string m_LastError = "";

        /// <summary>Speech recognizer state, shown on the panel (empty when it is listening normally).</summary>
        public string Status { get; private set; } = "";

        /// <summary>True while the microphone recognizer is running.</summary>
        public bool Listening => m_Recognizer != null && m_Recognizer.IsRunning && PhraseRecognitionSystem.Status == SpeechSystemStatus.Running;

        /// <summary>Start listening again from scratch (menu button "음성 다시 켜기").</summary>
        public void Restart()
        {
            if (!CommandsOn) return;
            m_LastError = "";
            try { if (PhraseRecognitionSystem.Status != SpeechSystemStatus.Running) PhraseRecognitionSystem.Restart(); }
            catch (Exception e) { Debug.LogWarning("Voice: restart " + e.Message); }
            StartRecognizer();
            m_NextCheck = Time.unscaledTime + 3f;
        }

        void StopRecognizer()
        {
            if (m_Recognizer != null)
            {
                m_Recognizer.OnPhraseRecognized -= OnPhrase;
                if (m_Recognizer.IsRunning) m_Recognizer.Stop();
                m_Recognizer.Dispose();
                m_Recognizer = null;
            }
            Status = "꺼짐";
        }

        void StartRecognizer()
        {
            try
            {
                if (m_Recognizer != null) { m_Recognizer.OnPhraseRecognized -= OnPhrase; m_Recognizer.Dispose(); m_Recognizer = null; }
                // Low is heard too, but only Medium and up run a command (Low let ordinary talk trigger
                // "reset" / "turn left"); a Low one is shown so the wearer knows it was almost heard.
                m_Recognizer = new KeywordRecognizer(new List<string>(m_Commands.Keys).ToArray(), ConfidenceLevel.Low);
                m_Recognizer.OnPhraseRecognized += OnPhrase;
                m_Recognizer.Start();
                PhraseRecognitionSystem.OnError -= OnSpeechError;
                PhraseRecognitionSystem.OnError += OnSpeechError;
                Status = m_Recognizer.IsRunning ? "" : "음성 인식이 시작되지 않았어요";
                Debug.Log("Voice: listening for " + m_Commands.Count + " commands, system " + PhraseRecognitionSystem.Status);
            }
            catch (Exception e)
            {
                Status = "사용 불가 · 음성 언어 English, 마이크 허용 확인 (" + e.Message + ")";
                Debug.LogWarning("Voice commands unavailable: " + e.Message);
            }
        }

        void OnSpeechError(SpeechError code)
        {
            m_LastError = code.ToString();
            Status = "음성 인식 오류: " + m_LastError;
            Debug.LogWarning("Voice: speech system error " + code);
        }

        // The recognizer stops when the app is suspended, the microphone is taken, or the speech system
        // fails; it used to stay stopped for good. Check every few seconds and start it again.
        void Update()
        {
            if (m_Guide != null) m_Guide.VoiceNote = CommandsOn ? Status : "";
            if (!CommandsOn || m_Recognizer == null || Time.unscaledTime < m_NextCheck) return;
            m_NextCheck = Time.unscaledTime + 3f;
            if (m_Recognizer.IsRunning && PhraseRecognitionSystem.Status == SpeechSystemStatus.Running) return;
            m_Restarts++;
            Debug.LogWarning("Voice: recognizer stopped (" + PhraseRecognitionSystem.Status + " " + m_LastError + "), restart " + m_Restarts);
            try
            {
                if (PhraseRecognitionSystem.Status != SpeechSystemStatus.Running) PhraseRecognitionSystem.Restart();
                StartRecognizer();
            }
            catch (Exception e) { Status = "음성 인식 재시작 실패: " + e.Message; }
        }

        void OnApplicationFocus(bool focus) { if (focus) m_NextCheck = 0f; }

        void OnPhrase(PhraseRecognizedEventArgs args)
        {
            Debug.Log("Voice heard: " + args.text + " (" + args.confidence + ")");
            bool low = args.confidence == ConfidenceLevel.Low || args.confidence == ConfidenceLevel.Rejected;
            bool echo = !low && VoiceFeedback.Instance != null && VoiceFeedback.Instance.IsSpeaking;
            ContextRecorder.Log("voice_heard", "text", args.text, "confidence", args.confidence.ToString(),
                "used", !low && !echo, "why", low ? "low_confidence" : echo ? "own_voice_playing" : "");
            if (low)
            {
                Heard(args.text + " (작게 들림)");
                m_Guide.ShowHeard("들린 것 같아요: \"" + args.text + "\" - 조금 더 또렷하게 다시 말해 주세요");
                return;
            }
            // Ignore what we hear while our own (English) reply is playing.
            if (VoiceFeedback.Instance != null && VoiceFeedback.Instance.IsSpeaking)
            {
                m_Guide.ShowHeard("\"" + args.text + "\" - 안내 음성 중이라 무시했어요. 끝나면 다시 말해 주세요");
                return;
            }
            Run(args.text);
        }

        void OnDestroy()
        {
            PhraseRecognitionSystem.OnError -= OnSpeechError;
            if (m_Recognizer == null) return;
            if (m_Recognizer.IsRunning) m_Recognizer.Stop();
            m_Recognizer.Dispose();
        }
#else
        public string Status { get; private set; } = "";
        public bool Listening => false;
        public void Restart() { }
        void StartRecognizer() { }
        void StopRecognizer() { }
#endif
    }
}
