using System;
using System.Collections.Generic;
using MixedReality.Toolkit;
using MixedReality.Toolkit.SpatialManipulation;
using MixedReality.Toolkit.UX;
using UnityEngine;
using UnityEngine.InputSystem;

namespace FlyingDragon
{
    /// <summary>
    /// Hand menu: the voice commands as buttons. Press with a fingertip (poke) or point and pinch
    /// from afar (hand ray / air tap). Every button runs the same command as the spoken phrase
    /// (VoiceCommands.Simulate), so the panel and spoken replies are identical.
    /// The menu floats about 45 cm in front of you, a little below eye level, and only moves when you
    /// turn away or walk off, so it doesn't run from your finger. Tabs: 보정 / 조정 / 보기 / 점검.
    /// "메뉴 접기" folds it into one small button; voice "show menu" / "hide menu" too (key M).
    /// Top bar: grab "잡고 이동" (pinch or grab it) and drag the menu anywhere; it then stays there.
    /// "-" / "+" make the whole menu smaller / bigger (remembered). "내 앞으로" brings it back and
    /// lets it follow you again. Voice: "menu smaller", "menu bigger", "menu here".
    /// </summary>
    public class TouchMenu : MonoBehaviour
    {
        [SerializeField] float m_Distance = 0.45f;
        [SerializeField] float m_Drop = 0.06f;          // top row just below eye level (HoloLens view is only ~29° tall)
        [SerializeField] float m_FollowAngle = 40f;     // re-place when you turn more than this
        [SerializeField] float m_Scale = 0.6f;          // whole-menu size (1 = 7.8 cm buttons)

        const float k_MinScale = 0.35f, k_MaxScale = 1.3f, k_ScaleStep = 1.2f;
        const string k_ScaleKey = "TouchMenu.Scale";

        const float k_W = 0.078f, k_H = 0.042f, k_Gap = 0.007f, k_Depth = 0.012f;
        const int k_Cols = 4;

        static readonly Color k_Face = new Color(0.20f, 0.42f, 0.78f);
        static readonly Color k_Hover = new Color(0.35f, 0.65f, 1.00f);
        static readonly Color k_Press = new Color(1.00f, 0.80f, 0.30f);
        static readonly Color k_TabOn = new Color(1.00f, 0.62f, 0.15f);
        static readonly Color k_Danger = new Color(0.85f, 0.35f, 0.30f);
        static readonly Color k_Good = new Color(0.25f, 0.70f, 0.40f);

        class Button
        {
            public PressableButton press;
            public Renderer face;
            public TextMesh text;
            public Color color;
            public Func<string> label;      // null = fixed text
            public Func<bool> highlighted;  // tab on, toggle on
        }

        class Item
        {
            public string text; public Func<string> label; public Func<string> phrase; public Color color;
            public Action act;   // set: run this instead of a voice phrase
            public Item(string text, string phrase, Color? color = null) { this.text = text; this.phrase = () => phrase; this.color = color ?? k_Face; }
            public Item(Func<string> label, Func<string> phrase, Color? color = null) { this.label = label; this.phrase = phrase; this.color = color ?? k_Face; }
        }

        FloorGuide m_Guide;
        VoiceCommands m_Voice;
        SpatialMeshView m_Mesh;
        InspectionChecklist m_Checklist;
        PlanMapView m_Map;

        Transform m_Root, m_Open, m_Folded;
        readonly List<Button> m_Buttons = new List<Button>();
        readonly List<Transform> m_Pages = new List<Transform>();
        int m_Page;
        bool m_Visible = false;     // starts folded: the open menu covers a big part of HoloLens' view
        float m_LastUse;
        const float k_AutoFoldSeconds = 20f;
        const float k_OpenYaw = -12f;      // open menu sits left of straight ahead
        const float k_FoldedYaw = -20f;    // folded button: lower left corner of the view
        const float k_FoldedDrop = 0.10f;
        bool m_Placed;
        bool m_Pinned;              // moved by hand: stays where it was put
        ObjectManipulator m_Handle;
        Renderer m_HandleFace;
        Material m_Mat;
        Font m_Font;

        /// <summary>Menu size factor (0.35 - 1.3), saved between runs.</summary>
        public float Scale
        {
            get => m_Scale;
            set
            {
                m_Scale = Mathf.Clamp(value, k_MinScale, k_MaxScale);
                if (m_Root != null) m_Root.localScale = Vector3.one * m_Scale;
                PlayerPrefs.SetFloat(k_ScaleKey, m_Scale);
            }
        }

        public void Bigger() => Scale = m_Scale * k_ScaleStep;
        public void Smaller() => Scale = m_Scale / k_ScaleStep;

        /// <summary>Bring the menu back in front of you and let it follow again.</summary>
        public void BringHere()
        {
            m_Pinned = false;
            m_Following = false;
            m_Placed = false;
        }

        /// <summary>Full menu shown (true) or folded into one button (false).</summary>
        public bool Visible
        {
            get => m_Visible;
            set
            {
                m_Visible = value;
                m_LastUse = Time.time;
                if (m_Open != null) m_Open.gameObject.SetActive(value);
                if (m_Folded != null) m_Folded.gameObject.SetActive(!value);
                if (!m_Pinned) m_Placed = false;   // bring it back in front (unless it was put somewhere)
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureInScene()
        {
            if (FindObjectOfType<TouchMenu>() == null && FindObjectOfType<FloorGuide>() != null)
                new GameObject("TouchMenu").AddComponent<TouchMenu>();
        }

        void Start()
        {
            m_Guide = FindObjectOfType<FloorGuide>();
            m_Voice = FindObjectOfType<VoiceCommands>();
            m_Mesh = FindObjectOfType<SpatialMeshView>();
            m_Checklist = FindObjectOfType<InspectionChecklist>();
            m_Map = FindObjectOfType<PlanMapView>();
            if (m_Guide == null || m_Voice == null) { enabled = false; return; }

            // Button faces draw before all text: both are transparent and 1 mm apart, and sorting them
            // by distance flipped as the head moved (labels flickered or vanished behind their faces).
            m_Mat = new Material(Shader.Find("Sprites/Default")) { renderQueue = 2990 };
            m_Font = Font.CreateDynamicFontFromOSFont(new[] { "Malgun Gothic", "맑은 고딕", "Segoe UI", "Arial" }, 64);
            Build();
            Scale = PlayerPrefs.GetFloat(k_ScaleKey, m_Scale);
            Visible = m_Visible;
        }

        // ---- layout ------------------------------------------------------------------------------

        void Build()
        {
            m_Root = new GameObject("Menu").transform;
            m_Root.SetParent(transform, false);
            m_Open = new GameObject("Open").transform;
            m_Open.SetParent(m_Root, false);
            m_Folded = new GameObject("Folded").transform;
            m_Folded.SetParent(m_Root, false);

            var pages = new[]
            {
                ("보정", new[]
                {
                    new Item("★ 여기가 원점\n(① 자리, ② 쪽 보고)", "origin here", k_Good),
                    new Item("QR 다시 등록\n(QR 보면서)", "register code"),
                    new Item("① 기준점1\nmark one", "mark one", k_TabOn),
                    new Item("② 기준점2\nmark two", "mark two", k_TabOn),
                    new Item("+ 기준점 추가\n(도면에서 탭)", "add point", k_TabOn),
                    // While the position counts as slipped this button takes the warning back.
                    new Item(() => PositionGuard.Instance != null && PositionGuard.Instance.Slipped ? "위치 맞아요\n(경고 끄기)" : "기준점 빼기",
                             () => PositionGuard.Instance != null && PositionGuard.Instance.Slipped ? "position okay" : "remove point"),
                    new Item("건물 밖: 모서리\n기준점 (2곳)", "outside point", k_TabOn),
                    new Item(() => BuildingCalibration.Instance != null && BuildingCalibration.Instance.Locked ? "도면 고정 √\n(누르면 풀기)" : "도면 고정 꺼짐\n(누르면 고정)",
                             () => BuildingCalibration.Instance != null && BuildingCalibration.Instance.Locked ? "unlock plan" : "lock plan", k_Good),
                }),
                // ("조정" tab removed 2026-12-15: turn / move / bigger / smaller stay voice commands)
                ("보기", new[]
                {
                    new Item(() => m_Map != null && m_Map.MapVisible ? "2D 도면 닫기" : "2D 도면 보기",
                             () => m_Map != null && m_Map.MapVisible ? "hide map" : "show map", k_TabOn),
                    new Item(() => "층별 도면 ▶\n(" + MapFloorLabel() + ")", () => "") { act = () => ShowPage(m_MapFloorPage) },
                    new Item(() => m_Map != null && m_Map.ViewFloor != null ? "도면 자동\n(지금 층으로)" : "도면 자동 √\n(지금 층)", () => "") { act = () => SetMapFloor(null) },
                    new Item(() => m_Guide.PlanVisible ? "AR 도면 끄기" : "AR 도면 켜기",
                             () => m_Guide.PlanVisible ? "hide plan" : "show plan"),
                    new Item(() => m_Mesh != null && m_Mesh.ShowMesh ? "공간 메시 끄기" : "공간 메시 켜기",
                             () => m_Mesh != null && m_Mesh.ShowMesh ? "hide mesh" : "show mesh"),
                    new Item(() => VoiceFeedback.Instance != null && VoiceFeedback.Instance.Enabled ? "음성 답변 끄기" : "음성 답변 켜기",
                             () => VoiceFeedback.Instance != null && VoiceFeedback.Instance.Enabled ? "voice off" : "voice on"),
                    new Item(() => m_Guide.DetailView ? "간단히 보기" : "자세히 보기",
                             () => m_Guide.DetailView ? "simple view" : "detailed view", k_TabOn),
                    new Item(() => BuildingShell.Instance != null ? BuildingShell.Instance.ModeLabel : "건물 투시",
                             () => BuildingShell.Instance == null ? "building auto"
                                 : BuildingShell.Instance.ShellMode == BuildingShell.Mode.Auto ? "show building"
                                 : BuildingShell.Instance.ShellMode == BuildingShell.Mode.Always ? "hide building" : "building auto"),
                }),
                ("점검", new[]
                {
                    new Item(() => ChecklistBoard.Instance != null && ChecklistBoard.Instance.Visible ? "점검표 닫기" : "▤ 점검표\n한눈에 보기",
                             () => ChecklistBoard.Instance != null && ChecklistBoard.Instance.Visible ? "hide checklist" : "show checklist", k_Good),
                    new Item(() => m_Checklist != null && m_Checklist.Active ? "점검 종료" : "점검 시작",
                             () => m_Checklist != null && m_Checklist.Active ? "stop inspection" : "start inspection", k_TabOn),
                    new Item("잠김 √", "locked", k_Good),
                    new Item("열림 ×", "unlocked", k_Danger),
                    new Item("건너뛰기", "skip"),
                    new Item("되돌리기", "undo"),
                    new Item("여기 점 찍기", "mark here"),
                    new Item("문 찾기 ▶\n(스티커)", "door menu", k_Good),
                }),
            };

            float rowH = k_H + k_Gap, colW = k_W + k_Gap;
            float left = -(k_Cols - 1) * colW * 0.5f;

            // Header (above the tabs): drag handle, the floor I'm on (opens the floor picker), smaller / bigger.
            MakeHandle(m_Open, new Vector3(left, rowH, 0f), k_W);
            var floorBtn = MakeButton(m_Open, new Vector3(left + colW, rowH, 0f), "층 선택", k_Good, () => ShowFloorPicker(true));
            floorBtn.label = () => "지금 " + StandingFloorName() + "\n층 바꾸기";
            MakeButton(m_Open, new Vector3(left + 2 * colW, rowH, 0f), "- 작게", new Color(0.45f, 0.45f, 0.50f), () => { Smaller(); Say("메뉴를 줄였어요.", "Panel reduced."); });
            MakeButton(m_Open, new Vector3(left + 3 * colW, rowH, 0f), "+ 크게", new Color(0.45f, 0.45f, 0.50f), () => { Bigger(); Say("메뉴를 키웠어요.", "Panel enlarged."); });

            // Row 0: tabs + fold.  Rows 1-2: the page's buttons.
            for (int i = 0; i < pages.Length; i++)
            {
                int page = i;
                var b = MakeButton(m_Open, new Vector3(left + i * colW, 0f, 0f), pages[i].Item1, k_Face, () => ShowPage(page));
                b.highlighted = () => m_Page == page;
            }
            // The tab row's last slot: the calibration walk (3F -> 4F marks in order).
            var walkBtn = MakeButton(m_Open, new Vector3(left + pages.Length * colW, 0f, 0f), "▶ 보정 걷기", k_Good,
                () => { if (CalibrationWalk.Instance != null) CalibrationWalk.Instance.Toggle(); });
            walkBtn.label = () => CalibrationWalk.Instance != null ? CalibrationWalk.Instance.Label : "▶ 보정 걷기";
            walkBtn.highlighted = () => CalibrationWalk.Instance != null && CalibrationWalk.Instance.Active;

            for (int p = 0; p < pages.Length; p++)
            {
                var pageRoot = new GameObject("Page " + pages[p].Item1).transform;
                pageRoot.SetParent(m_Open, false);
                m_Pages.Add(pageRoot);
                var items = pages[p].Item2;
                for (int i = 0; i < items.Length; i++)
                {
                    var item = items[i];
                    var pos = new Vector3(left + (i % k_Cols) * colW, -(1 + i / k_Cols) * rowH - k_Gap, 0f);
                    var b = MakeButton(pageRoot, pos, item.label != null ? item.label() : item.text, item.color, () => { if (item.act != null) item.act(); else m_Voice.Simulate(item.phrase()); });
                    b.label = item.label;
                }
            }

            // Bottom row: bring here, fold.  Folded state: a single small button.
            MakeButton(m_Open, new Vector3(left + (k_Cols - 2) * colW, -3 * rowH - 2 * k_Gap, 0f), "내 앞으로", new Color(0.45f, 0.45f, 0.50f), BringHere);
            MakeButton(m_Open, new Vector3(left + (k_Cols - 1) * colW, -3 * rowH - 2 * k_Gap, 0f), "메뉴 접기", new Color(0.45f, 0.45f, 0.50f), () => Visible = false);
            // Voice: status on the button, opens the voice page (test, restart, on/off, what to say).
            var voiceBtn = MakeButton(m_Open, new Vector3(left, -3 * rowH - 2 * k_Gap, 0f), "음성 명령", new Color(0.30f, 0.45f, 0.75f),
                () => { if (m_Page == k_VoicePage) ShowPage(0); else ShowVoicePage(); });
            voiceBtn.label = VoiceButtonLabel;
            voiceBtn.highlighted = () => m_Page == k_VoicePage;
            BuildVoicePage(left, colW, rowH);
            BuildDoorPage(left, colW, rowH);
            BuildGuidePage(left, colW, rowH);
            BuildMapFloorPage(left, colW, rowH);
            var guideBtn = MakeButton(m_Open, new Vector3(left + colW, -3 * rowH - 2 * k_Gap, 0f), "길 안내", k_Good,
                () => { if (m_Page == k_GuidePage) ShowPage(0); else { m_GuideOffset = 0; ShowPage(k_GuidePage); } });
            guideBtn.label = () => m_Guide.Guiding ? "길 안내 중\n" + m_Guide.GuideName
                                 : m_Guide.ExitGuide ? "피난 안내 중\n(비상구)" : "길 안내\n(방·비상구)";
            guideBtn.highlighted = () => m_Page == k_GuidePage;

            var heard = MakeText(m_Open, "", new Vector3(left - k_W * 0.5f, -4 * rowH - 2 * k_Gap, -0.002f), 0.011f, Color.white);
            heard.anchor = TextAnchor.MiddleLeft;
            heard.alignment = TextAlignment.Left;
            m_Heard = heard;

            var folded = MakeButton(m_Folded, Vector3.zero, "메뉴", new Color(0.45f, 0.45f, 0.50f), () => Visible = true);
            folded.label = () => "메뉴 · " + StandingFloorName();

            ShowPage(0);
            BuildFloorPicker(left, colW, rowH);
            BuildArriveCard(left, colW, rowH);
        }

        // ---- arrival card: at an unchecked door, its result is one press away ----------------------------

        Transform m_CardRoot;
        TextMesh m_CardTitle;
        int m_CardIndex = -1, m_CardDismissed = -1;
        bool m_CardPlaced;

        void BuildArriveCard(float left, float colW, float rowH)
        {
            m_CardRoot = new GameObject("ArriveCard").transform;
            m_CardRoot.SetParent(transform, false);
            m_CardTitle = MakeText(m_CardRoot, "", new Vector3(0f, rowH * 1.25f, -0.001f), 0.014f, Color.white);
            var pass = MakeButton(m_CardRoot, new Vector3(left, 0f, 0f), "√ 잠김", k_Good, () => CardRecord(InspectionChecklist.Status.Pass));
            pass.label = () => "√ " + (m_Checklist != null ? m_Checklist.PassLabel : "정상");
            var fail = MakeButton(m_CardRoot, new Vector3(left + colW, 0f, 0f), "× 열림", k_Danger, () => CardRecord(InspectionChecklist.Status.Fail));
            fail.label = () => "× " + (m_Checklist != null ? m_Checklist.FailLabel : "이상");
            MakeButton(m_CardRoot, new Vector3(left + 2 * colW, 0f, 0f), "건너뛰기", new Color(0.45f, 0.45f, 0.50f), () => CardRecord(InspectionChecklist.Status.Skipped));
            MakeButton(m_CardRoot, new Vector3(left + 3 * colW, 0f, 0f), "나중에\n(카드 닫기)", new Color(0.35f, 0.35f, 0.40f), () =>
            {
                m_CardDismissed = m_CardIndex;
                Say("나중에 할게요. 이 문을 떠났다가 다시 오면 다시 물어볼게요.", "");
            });
            m_CardRoot.gameObject.SetActive(false);
        }

        void CardRecord(InspectionChecklist.Status s)
        {
            int i = m_CardIndex;
            if (i < 0 || m_Checklist == null || i >= m_Checklist.ItemCount) return;
            string title = m_Checklist.ItemTitle(i);
            string label = s == InspectionChecklist.Status.Pass ? m_Checklist.PassLabel : s == InspectionChecklist.Status.Fail ? m_Checklist.FailLabel : "건너뜀";
            m_Checklist.SetResult(i, s);
            m_CardIndex = -1;
            m_CardRoot.gameObject.SetActive(false);
            m_Guide.ShowHeard("√ " + title + " → " + label + " (기록됨)");
            Say(title + ", " + label + "으로 기록했어요.", "Recorded.");
        }

        // Shown while the wearer stands at a pending item (within the checklist's arrive radius).
        bool UpdateArriveCard()
        {
            if (m_CardRoot == null) return false;
            int i = m_Checklist != null ? m_Checklist.NearTarget : -1;
            if (i < 0) m_CardDismissed = -1;                 // walked away: ask again next time
            bool show = i >= 0 && i != m_CardDismissed && !m_PickVisible;
            if (m_CardRoot.gameObject.activeSelf != show) m_CardRoot.gameObject.SetActive(show);
            if (!show) { m_CardIndex = -1; return false; }
            if (m_CardIndex != i) { m_CardIndex = i; m_CardPlaced = false; }
            m_CardTitle.text = string.Format("도착 · {0}. {1}\n{2}  ({3}/{4} 남음)", i + 1, m_Checklist.ItemTitle(i), m_Checklist.ItemCheck(i),
                m_Checklist.PendingCount, m_Checklist.ItemCount);

            var cam = m_Guide.ViewCamera.transform;
            var fwd = Vector3.ProjectOnPlane(cam.forward, Vector3.up);
            if (fwd.sqrMagnitude < 1e-4f) return true;
            fwd.Normalize();
            var target = cam.position + fwd * (m_Distance + 0.05f) + Vector3.down * 0.06f;
            var to = Vector3.ProjectOnPlane(m_CardRoot.position - cam.position, Vector3.up);
            if (!m_CardPlaced || Vector3.Angle(to, fwd) > 40f || to.magnitude > 1.2f) { m_CardRoot.position = target; m_CardPlaced = true; }
            m_CardRoot.localScale = Vector3.one * m_Scale * 1.2f;
            var look = m_CardRoot.position - cam.position;
            if (look.sqrMagnitude > 1e-4f) m_CardRoot.rotation = Quaternion.LookRotation(look, Vector3.up);
            return true;
        }

        TextMesh m_Heard;

        // ---- voice page ----------------------------------------------------------------------------

        const int k_VoicePage = 3;
        TextMesh m_VoiceText;
        float m_VoiceTestAt = -100f;

        string VoiceButtonLabel()
        {
            if (!m_Voice.CommandsOn) return "음성 명령\n꺼짐";
            if (Application.isEditor) return "음성 명령\n(에디터)";
            return m_Voice.Listening ? "음성 명령\n√ 듣는 중" : "음성 명령\n※ 확인 필요";
        }

        public void ShowVoicePage()
        {
            if (!Visible) Visible = true;
            ShowFloorPicker(false);
            ShowPage(k_VoicePage);
        }

        void BuildVoicePage(float left, float colW, float rowH)
        {
            var root = new GameObject("Page 음성").transform;
            root.SetParent(m_Open, false);
            m_Pages.Add(root);
            float y = -rowH - k_Gap;
            MakeButton(root, new Vector3(left, y, 0f), "말해 보기\n\"test voice\"", k_Good, () =>
            {
                m_VoiceTestAt = Time.unscaledTime;
                if (!m_Voice.CommandsOn) m_Voice.CommandsOn = true;
                Say("지금 영어로 테스트 보이스 라고 말해 보세요.", "");
            });
            MakeButton(root, new Vector3(left + colW, y, 0f), "음성 다시 켜기", k_TabOn, () =>
            {
                m_Voice.Restart();
                Say("음성 인식을 다시 켰어요.", "");
            });
            var toggle = MakeButton(root, new Vector3(left + 2 * colW, y, 0f), "음성 명령 끄기", new Color(0.45f, 0.45f, 0.50f), () =>
            {
                m_Voice.CommandsOn = !m_Voice.CommandsOn;
                Say(m_Voice.CommandsOn ? "음성 명령을 켰어요." : "음성 명령을 껐어요. 버튼으로만 써요.", "");
            });
            toggle.label = () => m_Voice.CommandsOn ? "음성 명령 끄기" : "음성 명령 켜기";
            MakeButton(root, new Vector3(left + 3 * colW, y, 0f), "닫기", new Color(0.45f, 0.45f, 0.50f), () => ShowPage(0));

            m_VoiceText = MakeText(root, "", new Vector3(left - k_W * 0.5f, -2 * rowH - k_Gap, -0.002f), 0.0095f, Color.white);
            m_VoiceText.anchor = TextAnchor.MiddleLeft;
            m_VoiceText.alignment = TextAlignment.Left;
        }

        void UpdateVoicePage()
        {
            if (m_VoiceText == null || m_Page != k_VoicePage) return;
            string state = !m_Voice.CommandsOn ? "꺼짐 (버튼으로만 사용)"
                : Application.isEditor ? "에디터 (기기에서 확인)"
                : m_Voice.Listening ? "√ 듣는 중"
                : "※ " + (string.IsNullOrEmpty(m_Voice.Status) ? "멈춤 - 다시 켜기 누르기" : m_Voice.Status);
            string heard = m_Voice.LastHeardTime < 0f ? "아직 없음"
                : m_Voice.LastHeard + " (" + Mathf.RoundToInt(Time.unscaledTime - m_Voice.LastHeardTime) + "초 전)";
            bool passed = m_Voice.LastHeardTime >= m_VoiceTestAt && (m_Voice.LastHeard == "test voice" || m_Voice.LastHeard == "hello");
            string test = "";
            if (m_VoiceTestAt > 0f)
            {
                if (passed) test = "\n테스트 성공 √ 음성 명령이 들려요";
                else if (Time.unscaledTime - m_VoiceTestAt < 15f) test = "\n지금 \"test voice\" 라고 말해 보세요...";
                else test = "\n테스트 실패: 마이크 허용, 기기 음성 언어 English 확인";
            }
            m_VoiceText.text = "상태: " + state + "   마지막: " + heard + test
                + "\n영어로 말하기: lock plan · unlock plan · floor up · floor down"
                + "\nshow map · hide map · which floor · where am I · mark one · mark two"
                + "\noutside point · corner one~six · show menu · voice help";
        }

        // ---- door page (DoorTagScanner) -------------------------------------------------------------

        const int k_DoorPage = 4;
        TextMesh m_DoorText;

        public void ShowDoorPage()
        {
            if (!Visible) Visible = true;
            ShowFloorPicker(false);
            ShowPage(k_DoorPage);
        }

        void BuildDoorPage(float left, float colW, float rowH)
        {
            var root = new GameObject("Page 문").transform;
            root.SetParent(m_Open, false);
            m_Pages.Add(root);
            float y = -rowH - k_Gap;
            var scan = MakeButton(root, new Vector3(left, y, 0f), "스티커 찾기", k_Good, () =>
                m_Voice.Simulate(DoorTagScanner.Instance != null && DoorTagScanner.Instance.Scanning ? "stop scanning" : "scan doors"));
            scan.label = () => DoorTagScanner.Instance != null && DoorTagScanner.Instance.Scanning ? "스티커 찾기 √\n(누르면 끄기)" : "스티커 찾기 꺼짐\n(누르면 켜기)";
            MakeButton(root, new Vector3(left + colW, y, 0f), "보고 있는 문\n등록", k_TabOn, () => m_Voice.Simulate("door here"));
            MakeButton(root, new Vector3(left + 2 * colW, y, 0f), "다른 방이에요\n(이름 바꾸기)", new Color(0.45f, 0.45f, 0.50f), () => m_Voice.Simulate("other room"));
            MakeButton(root, new Vector3(left + 3 * colW, y, 0f), "마지막 문\n지우기", k_Danger, () => m_Voice.Simulate("remove door"));

            var live = MakeButton(root, new Vector3(left, -2 * rowH - 2 * k_Gap, 0f), "실시간 분석", k_Good, () =>
                m_Voice.Simulate(LiveCamera.Instance != null && LiveCamera.Instance.On ? "live off" : "live on"));
            live.label = () => LiveCamera.Instance != null && LiveCamera.Instance.On ? "실시간 분석 √\n(누르면 끄기)" : "실시간 분석 꺼짐\n(누르면 켜기)";
            m_DoorText = MakeText(root, "", new Vector3(left + colW - k_W * 0.5f, -2 * rowH - 2 * k_Gap, -0.002f), 0.0095f, Color.white);
            m_DoorText.anchor = TextAnchor.MiddleLeft;
            m_DoorText.alignment = TextAlignment.Left;
        }

        void UpdateDoorPage()
        {
            if (m_DoorText == null || m_Page != k_DoorPage) return;
            var s = DoorTagScanner.Instance;
            if (s == null) { m_DoorText.text = "문 찾기를 쓸 수 없어요"; return; }
            string floor = FloorPlanData.Current.Name;
            var lc = LiveCamera.Instance;
            m_DoorText.text = (lc != null ? "실시간: " + lc.Note + (lc.LastSaid.Length > 0 ? " · 마지막: " + lc.LastSaid : "") + "\n" : "")
                + "스티커: " + s.Note
                + "\n" + floor + " 찾은 문 " + s.Count(floor) + "개" + (s.Last != null ? " · 마지막: " + s.Last.name : "")
                + "\n도어락 위 관리번호 스티커(24K-039)를 1m 안에서 1~2초 바라보면 자동 등록"
                + "\n방 이름이 틀리면 \"다른 방이에요\" · 스티커가 없으면 문을 보고 \"보고 있는 문 등록\"";
        }

        // ---- route guidance: one button per mapped door (else per room on the plan) ---------------------

        const int k_GuidePage = 5;
        const int k_GuideSlots = 5;
        readonly List<Button> m_GuideButtons = new List<Button>();
        class GuideTarget { public string name, floor; public Vector2 map; }
        readonly List<GuideTarget> m_GuideTargets = new List<GuideTarget>();
        Button m_GuideMore;
        int m_GuideOffset;
        float m_GuideListAt = -10f;

        void BuildGuidePage(float left, float colW, float rowH)
        {
            var root = new GameObject("Page 길").transform;
            root.SetParent(m_Open, false);
            m_Pages.Add(root);
            for (int i = 0; i < k_GuideSlots; i++)
            {
                int slot = i;
                var pos = new Vector3(left + (i % k_Cols) * colW, -(1 + i / k_Cols) * rowH - k_Gap, 0f);
                var b = MakeButton(root, pos, "", k_Face, () => PickGuide(slot));
                b.label = () => GuideLabel(slot);
                b.highlighted = () => { int k = m_GuideOffset + slot; return k < m_GuideTargets.Count && m_Guide.Guiding && m_Guide.GuideName == m_GuideTargets[k].name && m_Guide.GuideFloor == m_GuideTargets[k].floor; };
                m_GuideButtons.Add(b);
            }
            var exitBtn = MakeButton(root, new Vector3(left + colW, -2 * rowH - k_Gap, 0f), "피난 안내\n(비상구)", k_TabOn, () =>
            {
                m_Guide.ExitGuide = !m_Guide.ExitGuide;
                if (m_Guide.ExitGuide && m_Map != null) m_Map.MapVisible = true;
                m_Guide.ShowHeard(m_Guide.ExitGuide ? "피난 안내 → 가장 가까운 비상구" : "피난 안내 끔");
                Say(m_Guide.ExitGuide ? "가장 가까운 비상구로 안내할게요. 바닥 화살표를 따라가세요." : "피난 안내를 껐어요.",
                    m_Guide.ExitGuide ? "Guiding to the nearest exit." : "Exit guidance off.");
            });
            exitBtn.label = () => m_Guide.ExitGuide ? "피난 안내 √\n(누르면 끄기)" : "피난 안내\n(비상구)";
            exitBtn.highlighted = () => m_Guide.ExitGuide;
            MakeButton(root, new Vector3(left + 2 * colW, -2 * rowH - k_Gap, 0f), "안내 끄기", k_Danger, () =>
            {
                if (!m_Guide.Guiding && !m_Guide.ExitGuide) return;
                m_Guide.StopGuide();
                m_Guide.ExitGuide = false;
                m_Guide.ShowHeard("안내 끔");
                Say("안내를 껐어요.", "Guidance off.");
            });
            m_GuideMore = MakeButton(root, new Vector3(left + 3 * colW, -2 * rowH - k_Gap, 0f), "다음 ▶", k_Face, () =>
            {
                m_GuideOffset += k_GuideSlots;
                if (m_GuideOffset >= m_GuideTargets.Count) m_GuideOffset = 0;
            });
            m_GuideMore.label = () => m_GuideTargets.Count > k_GuideSlots
                ? string.Format("다음 ▶\n({0}/{1})", m_GuideOffset / k_GuideSlots + 1, (m_GuideTargets.Count + k_GuideSlots - 1) / k_GuideSlots)
                : "-";
        }

        // ---- 2D map floor: automatic (the floor I'm on) or one picked floor ----

        int m_MapFloorPage = -1;

        string MapFloorLabel()
        {
            if (m_Map == null) return "-";
            return m_Map.ViewFloor == null ? "자동 · " + m_Map.ShownPlan.Name : m_Map.ViewFloor;
        }

        void SetMapFloor(string floor)
        {
            if (m_Map == null) return;
            m_Map.ViewFloor = floor;
            m_Map.MapVisible = true;
            string name = m_Map.ShownPlan.Name;
            m_Guide.ShowHeard(floor == null ? "도면 자동 → " + name : "도면 → " + name);
            Say(floor == null ? "지금 있는 층 도면을 보여줄게요. 층이 바뀌면 도면도 바뀌어요." : name + " 도면을 보여줄게요.",
                floor == null ? "Showing the floor you are on." : "Showing " + name + ".");
        }

        void BuildMapFloorPage(float left, float colW, float rowH)
        {
            var root = new GameObject("Page 층별 도면").transform;
            root.SetParent(m_Open, false);
            m_MapFloorPage = m_Pages.Count;
            m_Pages.Add(root);
            int n = 0;
            Vector3 Slot(int i) => new Vector3(left + (i % k_Cols) * colW, -(1 + i / k_Cols) * rowH - k_Gap, 0f);
            var auto = MakeButton(root, Slot(n++), "자동\n(지금 있는 층)", k_Good, () => SetMapFloor(null));
            auto.highlighted = () => m_Map != null && m_Map.ViewFloor == null;
            foreach (var plan in FloorPlanData.All)
            {
                var p = plan;
                var b = MakeButton(root, Slot(n++), p.Name, k_Face, () => SetMapFloor(p.Name));
                b.label = () => p.Name + (m_Guide.PhysicalLevel == p.Level ? "\n(지금 층)" : "");
                b.highlighted = () => m_Map != null && m_Map.ViewFloor == p.Name;
            }
            MakeButton(root, Slot(k_Cols * 2 - 1), "◀ 보기", new Color(0.45f, 0.45f, 0.50f), () => ShowPage(1));
        }

        string GuideLabel(int slot)
        {
            int k = m_GuideOffset + slot;
            if (k >= m_GuideTargets.Count) return slot == 0 && m_GuideTargets.Count == 0 ? "등록된 문 없음" : "";
            var g = m_GuideTargets[k];
            return g.floor == FloorPlanData.Current.Name ? g.name : g.floor + " · " + g.name;
        }

        /// <summary>
        /// Mapped doors (named, measured): this floor's first (none mapped yet: its rooms), then the other
        /// floors' from the nearest floor out (guided there via the stairs).
        /// </summary>
        void RefreshGuideTargets()
        {
            m_GuideTargets.Clear();
            var cur = FloorPlanData.Current;
            var s = DoorTagScanner.Instance;
            var here = new List<GuideTarget>();
            if (s != null)
                foreach (var d in s.DoorsOn(cur.Name))
                {
                    if (!d.Known || string.IsNullOrEmpty(d.name) || here.Exists(g => g.name == d.name)) continue;
                    here.Add(new GuideTarget { name = d.name, floor = cur.Name, map = new Vector2(d.x, d.y) });
                }
            if (here.Count == 0)
                foreach (var r in cur.Rooms)
                    if (r.Labeled && !string.IsNullOrEmpty(r.Name) && !here.Exists(g => g.name == r.Name))
                        here.Add(new GuideTarget { name = r.Name, floor = cur.Name, map = r.Area.center });
            here.Sort((a, b) => string.CompareOrdinal(a.name, b.name));
            m_GuideTargets.AddRange(here);

            if (s != null)
            {
                var floors = new List<FloorPlan>(FloorPlanData.All);
                floors.Sort((a, b) => Mathf.Abs(a.Level - cur.Level).CompareTo(Mathf.Abs(b.Level - cur.Level)) != 0
                    ? Mathf.Abs(a.Level - cur.Level).CompareTo(Mathf.Abs(b.Level - cur.Level)) : a.Level.CompareTo(b.Level));
                foreach (var p in floors)
                {
                    if (p == cur || !p.HasRoutes) continue;
                    var other = new List<GuideTarget>();
                    foreach (var d in s.DoorsOn(p.Name))
                    {
                        if (!d.Known || string.IsNullOrEmpty(d.name) || other.Exists(g => g.name == d.name)) continue;
                        other.Add(new GuideTarget { name = d.name, floor = p.Name, map = new Vector2(d.x, d.y) });
                    }
                    other.Sort((a, b) => string.CompareOrdinal(a.name, b.name));
                    m_GuideTargets.AddRange(other);
                }
            }
            if (m_GuideOffset >= m_GuideTargets.Count) m_GuideOffset = 0;
        }

        void PickGuide(int slot)
        {
            int k = m_GuideOffset + slot;
            if (k >= m_GuideTargets.Count) return;
            var t = m_GuideTargets[k];
            m_Guide.GuideTo(t.name, t.map, t.floor);
            if (m_Map != null) m_Map.MapVisible = true;   // route shown on the 2D plan too
            bool other = t.floor != FloorPlanData.Current.Name;
            m_Guide.ShowHeard("길 안내 → " + (other ? t.floor + " " : "") + t.name);
            if (other) Say(string.Format("{0} {1}까지 안내할게요. 먼저 계단으로 가요. 바닥 화살표를 따라가세요.", t.floor, t.name), "Guiding you via the stairs. Follow the arrows.");
            else Say(t.name + "까지 안내할게요. 바닥 화살표를 따라가세요.", "Guiding you. Follow the arrows.");
        }

        void UpdateGuidePage()
        {
            if (m_Page != k_GuidePage) return;
            if (Time.time - m_GuideListAt > 1f) { m_GuideListAt = Time.time; RefreshGuideTargets(); }
            for (int i = 0; i < m_GuideButtons.Count; i++)
            {
                bool on = m_GuideOffset + i < m_GuideTargets.Count || (i == 0 && m_GuideTargets.Count == 0);
                var go = m_GuideButtons[i].press.gameObject;
                if (go.activeSelf != on) go.SetActive(on);
            }
        }

        // ---- floor picker ("지금 몇 층에 있나요?"): shown at start, and from the menu / "which floor" ----

        Transform m_PickRoot;
        bool m_PickVisible = true;          // asked at every start: the app can be started on any floor
        float m_PickShownAt;
        bool m_PickPlaced;
        const float k_PickAutoClose = 90f;  // not answered: keep the automatic floor

        string StandingFloorName()
        {
            var bc = BuildingCalibration.Instance;
            var p = FloorPlanData.FindLevel(m_Guide.PhysicalLevel);
            if (p == null) return "?";
            return p.Name + (bc != null && bc.LevelDeclared ? "" : " (자동)");
        }

        public void ShowFloorPicker(bool show)
        {
            m_PickVisible = show;
            m_PickShownAt = Time.time;
            m_PickPlaced = false;
            if (m_PickRoot != null) m_PickRoot.gameObject.SetActive(show);
        }

        void BuildFloorPicker(float left, float colW, float rowH)
        {
            m_PickRoot = new GameObject("FloorPicker").transform;
            m_PickRoot.SetParent(transform, false);
            var title = MakeText(m_PickRoot, "지금 몇 층에 있나요?", new Vector3(0f, rowH * 1.1f, -0.001f), 0.016f, Color.white);
            var floors = FloorPlanData.All;
            for (int i = 0; i < floors.Length; i++)
            {
                var plan = floors[i];
                var pos = new Vector3(left + (i % k_Cols) * colW, -(i / k_Cols) * rowH, 0f);
                var b = MakeButton(m_PickRoot, pos, plan.Name, k_Face, () => PickFloor(plan));
                b.highlighted = () => m_Guide.PhysicalLevel == plan.Level;
            }
            int n = floors.Length;
            MakeButton(m_PickRoot, new Vector3(left + (n % k_Cols) * colW, -(n / k_Cols) * rowH, 0f), "자동\n(저장된 위치)", new Color(0.45f, 0.45f, 0.50f), () =>
            {
                if (BuildingCalibration.Instance != null) BuildingCalibration.Instance.ClearDeclaredLevel();
                ShowFloorPicker(false);
                Say("저장된 위치로 층을 자동으로 찾을게요.", "Floor found automatically.");
            });
            n++;
            MakeButton(m_PickRoot, new Vector3(left + (n % k_Cols) * colW, -(n / k_Cols) * rowH, 0f), "닫기", new Color(0.45f, 0.45f, 0.50f), () => ShowFloorPicker(false));
            m_PickRoot.localScale = Vector3.one * m_Scale;
            m_PickRoot.gameObject.SetActive(m_PickVisible);
            m_PickShownAt = Time.time;
        }

        void PickFloor(FloorPlan plan)
        {
            if (BuildingCalibration.Instance != null) BuildingCalibration.Instance.DeclareLevel(plan.Level);
            else m_Guide.SetStandingFloor(plan.Name);
            ShowFloorPicker(false);
            m_Guide.ShowHeard("층 선택 → " + plan.Name);
            Say(plan.Name + "에 있는 걸로 맞췄어요. 계단으로 오르내리면 층이 따라 바뀌어요.", "You are on " + plan.Name + ".");
        }

        void UpdateFloorPicker()
        {
            if (!m_PickVisible) return;
            if (Time.time - m_PickShownAt > k_PickAutoClose) { ShowFloorPicker(false); return; }
            var cam = m_Guide.ViewCamera.transform;
            var fwd = Vector3.ProjectOnPlane(cam.forward, Vector3.up);
            if (fwd.sqrMagnitude < 1e-4f) return;
            fwd.Normalize();
            var target = cam.position + fwd * (m_Distance + 0.1f) + Vector3.down * 0.02f;
            var to = Vector3.ProjectOnPlane(m_PickRoot.position - cam.position, Vector3.up);
            if (!m_PickPlaced || Vector3.Angle(to, fwd) > 35f || to.magnitude > 1.2f) { m_PickRoot.position = target; m_PickPlaced = true; }
            m_PickRoot.localScale = Vector3.one * m_Scale;
            var look = m_PickRoot.position - cam.position;
            if (look.sqrMagnitude > 1e-4f) m_PickRoot.rotation = Quaternion.LookRotation(look, Vector3.up);
        }

        static void Say(string ko, string en)
        {
            if (VoiceFeedback.Instance != null) VoiceFeedback.Instance.Say(ko, en);
        }

        // A bar you grab (near: pinch/grab it; far: point the hand ray and pinch) to move the menu.
        void MakeHandle(Transform parent, Vector3 pos, float width)
        {
            var go = new GameObject("Handle");
            go.transform.SetParent(parent, false);
            go.transform.localPosition = pos;
            var col = go.AddComponent<BoxCollider>();      // before the manipulator wakes up
            col.size = new Vector3(width, k_H, k_Depth);
            col.center = new Vector3(0f, 0f, k_Depth * 0.5f);

            var face = GameObject.CreatePrimitive(PrimitiveType.Quad);
            face.name = "Face";
            DestroyImmediate(face.GetComponent<Collider>());
            face.transform.SetParent(go.transform, false);
            face.transform.localScale = new Vector3(width, k_H, 1f);
            m_HandleFace = face.GetComponent<MeshRenderer>();
            m_HandleFace.material = m_Mat;
            m_HandleFace.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            MakeText(go.transform, "≡ 잡고 끌어서 이동 ≡", new Vector3(0f, 0f, -0.001f), 0.0125f, Color.white);

            m_Handle = go.AddComponent<ObjectManipulator>();
            m_Handle.HostTransform = m_Root;
            m_Handle.AllowedManipulations = TransformFlags.Move;
            m_Handle.selectEntered.AddListener(_ => { m_Pinned = true; m_Following = false; });
        }

        void ShowPage(int page)
        {
            m_Page = page;
            for (int i = 0; i < m_Pages.Count; i++) m_Pages[i].gameObject.SetActive(i == page);
        }

        Button MakeButton(Transform parent, Vector3 pos, string text, Color color, Action onClick)
        {
            var go = new GameObject("Button " + text.Replace("\n", " "));
            go.transform.SetParent(parent, false);
            go.transform.localPosition = pos;

            // The collider must exist before the interactable wakes up (it collects colliders then).
            // Local +z points away from the wearer: the front face is z = 0, a press pushes toward +z.
            var col = go.AddComponent<BoxCollider>();
            col.size = new Vector3(k_W, k_H, k_Depth);
            col.center = new Vector3(0f, 0f, k_Depth * 0.5f);

            var face = GameObject.CreatePrimitive(PrimitiveType.Quad);
            face.name = "Face";
            DestroyImmediate(face.GetComponent<Collider>());   // now, before the interactable collects colliders
            face.transform.SetParent(go.transform, false);
            face.transform.localScale = new Vector3(k_W, k_H, 1f);
            var mr = face.GetComponent<MeshRenderer>();
            mr.material = m_Mat;
            mr.material.color = color;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;

            var tm = MakeText(go.transform, text, new Vector3(0f, 0f, -0.001f), text.Contains("\n") ? 0.0105f : 0.0125f, Color.white);

            var press = go.AddComponent<PressableButton>();
            press.DistanceSpaceMode = PressableButton.SpaceMode.Local;   // follows the menu's size
            press.StartPushPlane = 0f;
            press.EndPushPlane = k_Depth;
            press.OnClicked.AddListener(() =>
            {
                Debug.Log("TouchMenu: " + tm.text.Replace("\n", " "));
                onClick();
            });

            var b = new Button { press = press, face = mr, text = tm, color = color };
            m_Buttons.Add(b);
            return b;
        }

        TextMesh MakeText(Transform parent, string text, Vector3 localPos, float height, Color color)
        {
            var go = new GameObject("Text");
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;
            var tm = go.AddComponent<TextMesh>();
            tm.font = m_Font;
            tm.text = text;
            tm.fontSize = 64;
            tm.characterSize = height * 10f / 64f;
            tm.anchor = TextAnchor.MiddleCenter;
            tm.alignment = TextAlignment.Center;
            tm.color = color;
            go.GetComponent<MeshRenderer>().sharedMaterial = m_Font.material;
            return tm;
        }

        // ---- per frame ---------------------------------------------------------------------------

        void Update()
        {
            var kb = Keyboard.current;
            if (kb != null && kb.mKey.wasPressedThisFrame) Visible = !Visible;
            if (m_Guide.ViewCamera == null) return;

            // While the 2D map waits for a tap, the menu would sit in front of it and catch the hand ray.
            // The checklist board replaces the menu while it is open.
            bool picking = (m_Map != null && m_Map.Picking) || (ChecklistBoard.Instance != null && ChecklistBoard.Instance.Visible);
            if (m_PickRoot != null && m_PickRoot.gameObject.activeSelf != (m_PickVisible && !picking)) m_PickRoot.gameObject.SetActive(m_PickVisible && !picking);
            bool card = !picking && UpdateArriveCard();
            if (picking && m_CardRoot != null && m_CardRoot.gameObject.activeSelf) m_CardRoot.gameObject.SetActive(false);
            bool hideMenu = picking || m_PickVisible || card;   // the floor picker / arrival card stand in for the menu
            if (m_Root.gameObject.activeSelf == hideMenu) m_Root.gameObject.SetActive(!hideMenu);
            if (picking) return;
            UpdateFloorPicker();
            UpdateVoicePage();
            UpdateDoorPage();
            UpdateGuidePage();

            Follow();

            if (m_HandleFace != null)
                m_HandleFace.material.color = m_Handle.isSelected ? k_Press
                    : m_Handle.isHovered ? k_Hover : new Color(0.30f, 0.30f, 0.36f);

            if (m_Handle != null && (m_Handle.isHovered || m_Handle.isSelected)) m_LastUse = Time.time;
            foreach (var b in m_Buttons)
            {
                if (!b.press.isActiveAndEnabled) continue;
                if (b.press.isHovered || b.press.isSelected) m_LastUse = Time.time;
                if (b.label != null)
                {
                    var t = b.label();
                    if (b.text.text != t) b.text.text = t;
                }
                float sel = b.press.GetSelectionProgress();
                Color c = b.highlighted != null && b.highlighted() ? k_TabOn : b.color;
                if (b.press.isHovered) c = Color.Lerp(c, k_Hover, 0.5f);
                if (sel > 0f) c = Color.Lerp(c, k_Press, sel);
                b.face.material.color = c;
                // Show the press depth: the face slides in with the fingertip.
                b.face.transform.localPosition = new Vector3(0f, 0f, sel * k_Depth * 0.6f);
            }

            // Not used for a while: fold it out of the way (unless it was put somewhere by hand).
            if (m_Visible && !m_Pinned && Time.time - m_LastUse > k_AutoFoldSeconds) Visible = false;

            if (m_Heard != null)
            {
                var h = m_Guide.HeardText;
                m_Heard.text = string.IsNullOrEmpty(h) ? "" : h.Split(new[] { " → " }, StringSplitOptions.None)[0];
            }
        }

        void Follow()
        {
            var cam = m_Guide.ViewCamera.transform;
            var fwd = Vector3.ProjectOnPlane(cam.forward, Vector3.up);
            if (fwd.sqrMagnitude < 1e-4f) return;
            fwd.Normalize();

            // Open: a little left of straight ahead. Folded: one small button in the lower left.
            var dir = Quaternion.Euler(0f, m_Visible ? k_OpenYaw : k_FoldedYaw, 0f) * fwd;
            var target = cam.position + dir * m_Distance + Vector3.down * (m_Visible ? m_Drop : k_FoldedDrop);
            if (m_Handle != null && m_Handle.isSelected) return;   // the hand is moving it
            if (m_Pinned) { }                                    // left where the hand put it
            else if (!m_Placed)
            {
                m_Root.position = target;
                m_Placed = true;
            }
            else
            {
                // Stay put while you use it; come back only when you turn away or walk off.
                var to = Vector3.ProjectOnPlane(m_Root.position - cam.position, Vector3.up);
                bool turned = to.sqrMagnitude > 1e-4f && Vector3.Angle(to, dir) > (m_Visible ? m_FollowAngle : 25f);
                bool far = to.magnitude > m_Distance * 2f || to.magnitude < m_Distance * 0.4f;
                bool heightOff = Mathf.Abs(m_Root.position.y - target.y) > 0.25f;
                if (turned || far || heightOff) m_Following = true;
                if (m_Following)
                {
                    m_Root.position = Vector3.Lerp(m_Root.position, target, 1f - Mathf.Exp(-4f * Time.deltaTime));
                    if (Vector3.Distance(m_Root.position, target) < 0.02f) m_Following = false;
                }
            }
            // Face the wearer, tilted back like a lectern.
            var look = m_Root.position - cam.position;
            if (look.sqrMagnitude > 1e-4f) m_Root.rotation = Quaternion.LookRotation(look, Vector3.up);
        }

        bool m_Following;
    }
}
