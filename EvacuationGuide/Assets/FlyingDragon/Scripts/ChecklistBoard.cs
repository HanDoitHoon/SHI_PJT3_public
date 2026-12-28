using System;
using System.Collections.Generic;
using MixedReality.Toolkit;
using MixedReality.Toolkit.SpatialManipulation;
using MixedReality.Toolkit.UX;
using UnityEngine;

namespace FlyingDragon
{
    /// <summary>
    /// The whole door-lock checklist on one board: every door with its result, how far it is, and
    /// "잠김" / "열림" buttons on each row, so any door can be recorded in any order without walking the
    /// list one by one. Pressing a row's current result again sets it back to pending.
    /// "남은 문 모두 잠김" records every pending door as locked (press twice to confirm).
    /// Opened from the menu (점검 → 점검표 한눈에 보기) or voice "show checklist" / "hide checklist".
    /// It opens a little left of straight ahead, can be dragged by its top bar, and folds the
    /// touch menu while it is open so only one panel is in front of you.
    /// </summary>
    public class ChecklistBoard : MonoBehaviour
    {
        public static ChecklistBoard Instance { get; private set; }

        const int k_Rows = 7;                         // items per page
        const float k_RowH = 0.026f, k_BtnW = 0.046f, k_BtnH = 0.021f, k_Depth = 0.01f;
        const float k_Width = 0.33f;
        const float k_Distance = 0.6f, k_Yaw = -10f, k_Lift = 0.12f;

        static readonly Color k_Back = new Color(0.05f, 0.07f, 0.10f, 0.82f);
        static readonly Color k_Bar = new Color(0.30f, 0.30f, 0.36f);
        static readonly Color k_Lock = new Color(0.22f, 0.62f, 0.36f);
        static readonly Color k_Open = new Color(0.78f, 0.30f, 0.26f);
        static readonly Color k_Grey = new Color(0.42f, 0.42f, 0.48f);
        static readonly Color k_Hover = new Color(0.35f, 0.65f, 1.00f);
        static readonly Color k_Press = new Color(1.00f, 0.80f, 0.30f);
        static readonly Color k_On = new Color(1.00f, 0.62f, 0.15f);

        class Btn { public PressableButton press; public Renderer face; public TextMesh text; public Func<Color> color; }
        class Row { public Transform root; public TextMesh title, state; public Renderer back; }

        InspectionChecklist m_List;
        FloorGuide m_Guide;
        TouchMenu m_Menu;
        Transform m_Root;
        TextMesh m_Header, m_Footer;
        Btn m_AllBtn;
        readonly List<Btn> m_Buttons = new List<Btn>();
        readonly List<Row> m_RowsUi = new List<Row>();
        Material m_Mat;
        Font m_Font;
        ObjectManipulator m_Handle;
        Renderer m_HandleFace;
        int m_Page;
        bool m_Visible, m_Placed, m_Pinned, m_Following;
        float m_ConfirmUntil;

        public bool Visible
        {
            get => m_Visible;
            set
            {
                m_Visible = value;
                if (m_Root == null) return;
                m_Root.gameObject.SetActive(value);
                if (value)
                {
                    if (!m_Pinned) m_Placed = false;
                    if (m_Menu != null) m_Menu.Visible = false;   // one panel in front at a time
                    if (m_List != null && m_List.TargetIndex >= 0) m_Page = m_List.TargetIndex / k_Rows;
                }
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureInScene()
        {
            if (FindObjectOfType<ChecklistBoard>() == null && FindObjectOfType<FloorGuide>() != null)
                new GameObject("ChecklistBoard").AddComponent<ChecklistBoard>();
        }

        void Awake() { Instance = this; }
        void OnDestroy() { if (Instance == this) Instance = null; }

        void Start()
        {
            m_List = FindObjectOfType<InspectionChecklist>();
            m_Guide = FindObjectOfType<FloorGuide>();
            m_Menu = FindObjectOfType<TouchMenu>();
            if (m_List == null || m_Guide == null) { enabled = false; return; }
            m_Mat = new Material(Shader.Find("Sprites/Default")) { renderQueue = 2990 };   // panels before their text
            m_Font = Font.CreateDynamicFontFromOSFont(new[] { "Malgun Gothic", "맑은 고딕", "Segoe UI", "Arial" }, 64);
            Build();
            Visible = m_Visible;
        }

        // ---- layout --------------------------------------------------------------------------------

        void Build()
        {
            m_Root = new GameObject("Checklist board").transform;
            m_Root.SetParent(transform, false);

            float left = -k_Width * 0.5f;
            float top = 0f;
            int lines = k_Rows + 3;   // header bar, summary, rows, footer
            float height = lines * k_RowH + 0.01f;

            // background (slightly behind the buttons)
            Quad(m_Root, new Vector3(0f, top - height * 0.5f + k_RowH * 0.5f, 0.004f), new Vector2(k_Width + 0.01f, height), k_Back, 0);

            // top bar: drag handle + close
            MakeHandle(new Vector3(left + (k_Width - k_BtnW - 0.005f) * 0.5f, top, 0f), k_Width - k_BtnW - 0.01f);
            MakeButton(m_Root, new Vector3(left + k_Width - k_BtnW * 0.5f, top, 0f), "닫기 ×", () => k_Grey, () => Visible = false);

            // summary line
            m_Header = Text(m_Root, "", new Vector3(left + 0.004f, top - k_RowH, -0.001f), 0.011f, Color.white, TextAnchor.MiddleLeft);

            // item rows
            for (int r = 0; r < k_Rows; r++)
            {
                int row = r;
                float y = top - (2 + r) * k_RowH;
                var ui = new Row { root = new GameObject("Row " + r).transform };
                ui.root.SetParent(m_Root, false);
                ui.root.localPosition = new Vector3(0f, y, 0f);
                ui.back = Quad(ui.root, new Vector3(0f, 0f, 0.002f), new Vector2(k_Width, k_RowH - 0.003f), new Color(1f, 1f, 1f, 0.06f), 1);
                ui.title = Text(ui.root, "", new Vector3(left + 0.004f, 0f, -0.001f), 0.0105f, Color.white, TextAnchor.MiddleLeft);
                ui.state = Text(ui.root, "", new Vector3(left + 0.175f, 0f, -0.001f), 0.0095f, Color.white, TextAnchor.MiddleCenter);
                MakeButton(ui.root, new Vector3(left + k_Width - 1.5f * k_BtnW - 0.004f, 0f, 0f), "잠김 √",
                    () => StatusAt(row) == InspectionChecklist.Status.Pass ? k_On : k_Lock,
                    () => Press(row, InspectionChecklist.Status.Pass));
                MakeButton(ui.root, new Vector3(left + k_Width - 0.5f * k_BtnW, 0f, 0f), "열림 ×",
                    () => StatusAt(row) == InspectionChecklist.Status.Fail ? k_On : k_Open,
                    () => Press(row, InspectionChecklist.Status.Fail));
                m_RowsUi.Add(ui);
            }

            // footer: all remaining locked (confirm), undo, pages
            float fy = top - (2 + k_Rows) * k_RowH - 0.004f;
            m_AllBtn = MakeButton(m_Root, new Vector3(left + k_BtnW * 1.05f, fy, 0f), "남은 문 모두 잠김",
                () => Time.time < m_ConfirmUntil ? k_On : k_Lock, AllLocked, 2.1f);
            MakeButton(m_Root, new Vector3(left + k_BtnW * 2.75f, fy, 0f), "되돌리기", () => k_Grey, () =>
            {
                m_List.Undo();
                Say("되돌렸어요.", "Undone.");
            });
            MakeButton(m_Root, new Vector3(left + k_Width - 1.5f * k_BtnW - 0.004f, fy, 0f), "◀", () => k_Grey, () => Page(-1));
            MakeButton(m_Root, new Vector3(left + k_Width - 0.5f * k_BtnW, fy, 0f), "▶", () => k_Grey, () => Page(1));
            m_Footer = Text(m_Root, "", new Vector3(left + k_BtnW * 3.5f, fy, -0.001f), 0.009f, new Color(0.8f, 0.8f, 0.8f), TextAnchor.MiddleLeft);
        }

        InspectionChecklist.Status StatusAt(int row)
        {
            int i = m_Page * k_Rows + row;
            return i < m_List.ItemCount ? m_List.ItemStatus(i) : InspectionChecklist.Status.Pending;
        }

        void Press(int row, InspectionChecklist.Status s)
        {
            int i = m_Page * k_Rows + row;
            if (i >= m_List.ItemCount) return;
            m_List.SetResult(i, s);
            var now = m_List.ItemStatus(i);
            string what = now == InspectionChecklist.Status.Pending ? "대기로 되돌렸어요" : (now == InspectionChecklist.Status.Pass ? m_List.PassLabel : m_List.FailLabel) + "으로 기록했어요";
            m_Guide.ShowHeard(m_List.ItemTitle(i) + " → " + what);
            Say(m_List.ItemTitle(i) + " " + what + ".", now == InspectionChecklist.Status.Pending ? "Set back to pending." : "Recorded.");
        }

        void AllLocked()
        {
            if (m_List.PendingCount == 0) { Say("남은 문이 없어요.", "Nothing left."); return; }
            if (Time.time >= m_ConfirmUntil)
            {
                m_ConfirmUntil = Time.time + 4f;
                Say(string.Format("남은 문 {0}개를 모두 잠김으로 기록하려면 한 번 더 누르세요.", m_List.PendingCount), "Press again to confirm.");
                return;
            }
            m_ConfirmUntil = 0f;
            int n = m_List.PassAllRemaining();
            m_Guide.ShowHeard(string.Format("남은 {0}개 → {1}", n, m_List.PassLabel));
            Say(string.Format("남은 문 {0}개를 모두 {1}으로 기록했어요.", n, m_List.PassLabel), "All remaining recorded.");
        }

        void Page(int step)
        {
            int pages = Mathf.Max(1, (m_List.ItemCount + k_Rows - 1) / k_Rows);
            m_Page = (m_Page + step + pages) % pages;
        }

        static void Say(string ko, string en)
        {
            if (VoiceFeedback.Instance != null) VoiceFeedback.Instance.Say(ko, en);
        }

        // ---- per frame -------------------------------------------------------------------------------

        void Update()
        {
            if (!m_Visible || m_Root == null || m_Guide.ViewCamera == null) return;
            Follow();
            Refresh();

            if (m_HandleFace != null)
                m_HandleFace.material.color = m_Handle.isSelected ? k_Press : m_Handle.isHovered ? k_Hover : k_Bar;
            foreach (var b in m_Buttons)
            {
                if (!b.press.isActiveAndEnabled) continue;
                float sel = b.press.GetSelectionProgress();
                var c = b.color();
                if (b.press.isHovered) c = Color.Lerp(c, k_Hover, 0.5f);
                if (sel > 0f) c = Color.Lerp(c, k_Press, sel);
                b.face.material.color = c;
                b.face.transform.localPosition = new Vector3(0f, 0f, sel * k_Depth * 0.6f);
            }
            m_AllBtn.text.text = Time.time < m_ConfirmUntil ? "한 번 더 누르면 확정" : "남은 문 모두 잠김";
        }

        void Refresh()
        {
            int n = m_List.ItemCount;
            int pages = Mathf.Max(1, (n + k_Rows - 1) / k_Rows);
            if (m_Page >= pages) m_Page = 0;
            m_Header.text = string.Format("<b>{0}</b>   <color=#60FF90>{1} {2}</color> · <color=#FF7060>{3} {4}</color> · 건너뜀 {5} · <color=#FFD040>남음 {6}</color>{7}",
                n == 0 ? "이 층 점검표 없음" : m_List.ChecklistTitle, m_List.PassLabel, m_List.PassCount, m_List.FailLabel, m_List.FailCount,
                m_List.SkipCount, m_List.PendingCount, m_List.Active ? "" : "  (아직 시작 전)");
            m_Footer.text = pages > 1 ? string.Format("{0}/{1}쪽", m_Page + 1, pages) : "";
            int target = m_List.TargetIndex;
            for (int r = 0; r < k_Rows; r++)
            {
                int i = m_Page * k_Rows + r;
                var ui = m_RowsUi[r];
                bool show = i < n;
                if (ui.root.gameObject.activeSelf != show) ui.root.gameObject.SetActive(show);
                if (!show) continue;
                var s = m_List.ItemStatus(i);
                float d = m_List.DistanceTo(i);
                ui.title.text = (i == target ? "▶ " : "") + (i + 1) + ". " + m_List.ItemTitle(i);
                ui.state.text = StateText(s) + (s == InspectionChecklist.Status.Pending && d >= 0f ? string.Format(" <color=#A0A0A0>{0:0}m</color>", d) : "");
                ui.state.color = StateColor(s);
                ui.back.material.color = i == target ? new Color(1f, 0.8f, 0.2f, 0.16f) : new Color(1f, 1f, 1f, r % 2 == 0 ? 0.06f : 0.02f);
            }
        }

        string StateText(InspectionChecklist.Status s) =>
            s == InspectionChecklist.Status.Pass ? "√ " + m_List.PassLabel :
            s == InspectionChecklist.Status.Fail ? "× " + m_List.FailLabel :
            s == InspectionChecklist.Status.Skipped ? "- 건너뜀" : "○ 대기";

        static Color StateColor(InspectionChecklist.Status s) =>
            s == InspectionChecklist.Status.Pass ? new Color(0.4f, 1f, 0.55f) :
            s == InspectionChecklist.Status.Fail ? new Color(1f, 0.45f, 0.4f) :
            s == InspectionChecklist.Status.Skipped ? new Color(0.7f, 0.7f, 0.7f) : new Color(1f, 0.85f, 0.3f);

        void Follow()
        {
            var cam = m_Guide.ViewCamera.transform;
            var fwd = Vector3.ProjectOnPlane(cam.forward, Vector3.up);
            if (fwd.sqrMagnitude < 1e-4f) return;
            fwd.Normalize();
            var dir = Quaternion.Euler(0f, k_Yaw, 0f) * fwd;
            var target = cam.position + dir * k_Distance + Vector3.up * k_Lift;   // top bar above eye level, so the board fills the view top to bottom only when looked at
            if (m_Handle != null && m_Handle.isSelected) { }
            else if (m_Pinned) { }
            else if (!m_Placed) { m_Root.position = target; m_Placed = true; }
            else
            {
                var to = Vector3.ProjectOnPlane(m_Root.position - cam.position, Vector3.up);
                bool turned = to.sqrMagnitude > 1e-4f && Vector3.Angle(to, dir) > 45f;
                bool far = to.magnitude > k_Distance * 2f || to.magnitude < k_Distance * 0.4f;
                if (turned || far) m_Following = true;
                if (m_Following)
                {
                    m_Root.position = Vector3.Lerp(m_Root.position, target, 1f - Mathf.Exp(-4f * Time.deltaTime));
                    if (Vector3.Distance(m_Root.position, target) < 0.02f) m_Following = false;
                }
            }
            var look = m_Root.position - cam.position;
            if (look.sqrMagnitude > 1e-4f) m_Root.rotation = Quaternion.LookRotation(look, Vector3.up);
        }

        // ---- building blocks -----------------------------------------------------------------------

        // Draw order (all transparent, so distance sorting would hide text behind the background):
        // background 0, row stripes 1, button faces 2, text 4.
        Renderer Quad(Transform parent, Vector3 pos, Vector2 size, Color color, int order = 2)
        {
            var q = GameObject.CreatePrimitive(PrimitiveType.Quad);
            DestroyImmediate(q.GetComponent<Collider>());
            q.transform.SetParent(parent, false);
            q.transform.localPosition = pos;
            q.transform.localScale = new Vector3(size.x, size.y, 1f);
            var r = q.GetComponent<MeshRenderer>();
            r.material = m_Mat;
            r.material.color = color;
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            r.sortingOrder = order;
            return r;
        }

        TextMesh Text(Transform parent, string text, Vector3 pos, float height, Color color, TextAnchor anchor)
        {
            var go = new GameObject("Text");
            go.transform.SetParent(parent, false);
            go.transform.localPosition = pos;
            var tm = go.AddComponent<TextMesh>();
            tm.font = m_Font;
            tm.text = text;
            tm.fontSize = 64;
            tm.characterSize = height * 10f / 64f;
            tm.anchor = anchor;
            tm.alignment = anchor == TextAnchor.MiddleLeft ? TextAlignment.Left : TextAlignment.Center;
            tm.color = color;
            tm.richText = true;
            var mr = go.GetComponent<MeshRenderer>();
            mr.sharedMaterial = m_Font.material;
            mr.sortingOrder = 4;
            return tm;
        }

        void MakeHandle(Vector3 pos, float width)
        {
            var go = new GameObject("Handle");
            go.transform.SetParent(m_Root, false);
            go.transform.localPosition = pos;
            var col = go.AddComponent<BoxCollider>();      // before the manipulator wakes up
            col.size = new Vector3(width, k_BtnH, k_Depth);
            col.center = new Vector3(0f, 0f, k_Depth * 0.5f);
            m_HandleFace = Quad(go.transform, Vector3.zero, new Vector2(width, k_BtnH), k_Bar);
            Text(go.transform, "≡ 점검표 한눈에 · 잡고 끌어서 이동 ≡", new Vector3(0f, 0f, -0.001f), 0.0095f, Color.white, TextAnchor.MiddleCenter);
            m_Handle = go.AddComponent<ObjectManipulator>();
            m_Handle.HostTransform = m_Root;
            m_Handle.AllowedManipulations = TransformFlags.Move;
            m_Handle.selectEntered.AddListener(_ => { m_Pinned = true; m_Following = false; });
        }

        Btn MakeButton(Transform parent, Vector3 pos, string text, Func<Color> color, Action onClick, float widthScale = 1f)
        {
            float w = k_BtnW * widthScale;
            var go = new GameObject("Button " + text);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = pos;
            var col = go.AddComponent<BoxCollider>();      // must exist before the interactable wakes up
            col.size = new Vector3(w, k_BtnH, k_Depth);
            col.center = new Vector3(0f, 0f, k_Depth * 0.5f);
            var face = Quad(go.transform, Vector3.zero, new Vector2(w, k_BtnH), color());
            var tm = Text(go.transform, text, new Vector3(0f, 0f, -0.001f), 0.0095f, Color.white, TextAnchor.MiddleCenter);
            var press = go.AddComponent<PressableButton>();
            press.DistanceSpaceMode = PressableButton.SpaceMode.Local;
            press.StartPushPlane = 0f;
            press.EndPushPlane = k_Depth;
            press.OnClicked.AddListener(() => { Debug.Log("ChecklistBoard: " + text); onClick(); });
            var b = new Btn { press = press, face = face, text = tm, color = color };
            m_Buttons.Add(b);
            return b;
        }
    }
}
