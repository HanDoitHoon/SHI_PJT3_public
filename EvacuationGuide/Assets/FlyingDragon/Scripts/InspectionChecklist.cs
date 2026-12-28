using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.InputSystem;

namespace FlyingDragon
{
    /// <summary>
    /// Walk-around inspection checklist on the floor plan (first use: 4F door lock check; later the
    /// same thing with a ship's commissioning checklist).
    ///
    /// - The checklist is data: StreamingAssets/Checklists/&lt;file&gt;.json (items with a map position).
    /// - Each item gets a marker post at its spot on the plan, colored by status.
    /// - The guide panel points to the next item; standing within ArriveRadius selects that item.
    /// - The wearer records the result by voice (VoiceCommands) or keys; every action is appended to
    ///   a CSV in Application.persistentDataPath/Inspections right away, with the wearer's map
    ///   position and distance to the item as evidence of having been there.
    ///
    /// Keys: I = start/stop   1 = pass   2 = fail   3 = skip   Backspace = undo
    /// </summary>
    public class InspectionChecklist : MonoBehaviour
    {
        [SerializeField] FloorGuide m_Guide;
        [Tooltip("File in StreamingAssets/Checklists; {floor} is replaced by the guide's floor (3F, 4F...).")]
        [SerializeField] string m_ChecklistFile = "{floor}_door_lock.json";
        [SerializeField] bool m_StartActive;
        [Tooltip("Within this distance (m) of an item, it becomes the one being checked.")]
        [SerializeField] float m_ArriveRadius = 2.0f;

        [Header("Look")]
        [SerializeField] Color m_PendingColor = new Color(1f, 0.82f, 0.2f, 1f);
        [SerializeField] Color m_PassColor = new Color(0.25f, 1f, 0.45f, 1f);
        [SerializeField] Color m_FailColor = new Color(1f, 0.3f, 0.3f, 1f);
        [SerializeField] Color m_SkipColor = new Color(0.65f, 0.65f, 0.65f, 1f);

        public enum Status { Pending, Pass, Fail, Skipped }

        [Serializable] public class ItemData { public string id, title, check; public float x, y; }
        [Serializable] public class ChecklistData
        {
            public string id, title, titleEnglish, passLabel = "정상", failLabel = "이상";
            public ItemData[] items;
        }

        class Marker { public Transform root; public LineRenderer post; public TextMesh label; }

        ChecklistData m_Data;
        Status[] m_Status;
        Marker[] m_Markers;
        readonly List<int> m_History = new List<int>();
        bool m_Active;
        int m_Target = -1;
        bool m_TargetIsNear;
        float m_TargetDistance;
        string m_CsvPath;
        string m_LastAction = "";
        int m_BuiltPlanVersion = -1;
        Transform m_Root;
        Material m_Mat;
        Font m_Font;

        public bool Active => m_Active;
        /// <summary>Last recorded action, e.g. "304호 문 → 잠김" (for spoken feedback).</summary>
        public string LastAction => m_LastAction;
        /// <summary>Title of the item to check next, or null when done / not running.</summary>
        public string CurrentItemTitle => m_Active && m_Target >= 0 ? m_Data.items[m_Target].title : null;

        // Scenes with a FloorGuide get a checklist even if none was placed in the scene
        // (runs after Awake, before Start, so VoiceCommands finds it).
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureInScene()
        {
            if (FindObjectOfType<InspectionChecklist>() != null) return;
            var guide = FindObjectOfType<FloorGuide>();
            if (guide == null) return;
            new GameObject("InspectionChecklist").AddComponent<InspectionChecklist>().m_Guide = guide;
        }
        public string ResultFile => m_CsvPath;

        void Start()
        {
            if (m_Guide == null) m_Guide = FindObjectOfType<FloorGuide>();
            m_Mat = new Material(Shader.Find("Sprites/Default"));
            m_Font = Font.CreateDynamicFontFromOSFont(new[] { "Malgun Gothic", "맑은 고딕", "Segoe UI", "Arial" }, 64);
            Load();
            if (m_Guide != null) m_Guide.FloorChanged += OnFloorChanged;
            if (m_StartActive) StartInspection();
        }

        void OnFloorChanged()
        {
            StopInspection();
            Load();
        }

        void Load()
        {
            var floor = m_Guide != null ? m_Guide.FloorName : "4F";
            var path = Path.Combine(Application.streamingAssetsPath, "Checklists", m_ChecklistFile.Replace("{floor}", floor));
            m_Data = null;
            try
            {
                m_Data = JsonUtility.FromJson<ChecklistData>(File.ReadAllText(path, Encoding.UTF8));
            }
            catch (Exception e) { Debug.LogWarning("Checklist not loaded (" + path + "): " + e.Message); }
            if (m_Data == null || m_Data.items == null) m_Data = new ChecklistData { title = "점검표 없음", items = new ItemData[0] };
            // Spots in the files are in the evacuation sign's own pixels: put them on the fitted plan.
            var plan = FloorPlanData.Find(floor);
            if (plan != null)
                foreach (var it in m_Data.items)
                {
                    var m = plan.SketchToMap(new Vector2(it.x, it.y));
                    it.x = m.x; it.y = m.y;
                }
            AddFoundDoors(floor);
            m_Status = new Status[m_Data.items.Length];
        }

        // Doors found by their sticker (DoorTagScanner) move their item to the measured spot, or are
        // added as new items (floors without a checklist file, doors missing from the file).
        void AddFoundDoors(string floor)
        {
            var scanner = DoorTagScanner.Instance;
            if (scanner == null) return;
            // Only doors whose asset sticker was read are inspected: the file's spots were drawn by hand
            // and doubled the doors found. A door tied to a file item keeps that item's id and check text.
            var file = m_Data.items;
            m_File = file;
            var list = new List<ItemData>();
            var used = new HashSet<string>();
            foreach (var d in scanner.DoorsOn(floor))
            {
                if (!d.tagged) continue;
                var src = string.IsNullOrEmpty(d.item) ? null : Array.Find(file, x => x.id == d.item);
                string id = src != null && !used.Contains(src.id) ? src.id : d.uid;
                used.Add(id);
                list.Add(new ItemData { id = id, title = d.name, check = src != null ? src.check : "문이 잠겼는지 확인", x = d.x, y = d.y });
            }
            m_Data.items = list.ToArray();
            if (string.IsNullOrEmpty(m_Data.id) || m_Data.title == "점검표 없음")
            {
                m_Data.id = floor + "_door_lock"; m_Data.title = floor + " 문잠금 점검"; m_Data.titleEnglish = floor + " door lock check";
                m_Data.passLabel = "잠김"; m_Data.failLabel = "열림";
            }
        }

        // The checklist file's own items (map px): door names come from these.
        ItemData[] m_File = new ItemData[0];
        public int FileCount => m_File.Length;
        public string FileId(int i) => m_File[i].id;
        public string FileTitle(int i) => m_File[i].title;
        public Vector2 FileMap(int i) => new Vector2(m_File[i].x, m_File[i].y);

        /// <summary>Item ids and map spots (doors are matched to these).</summary>
        public string ItemId(int i) => m_Data.items[i].id;
        public Vector2 ItemMap(int i) => new Vector2(m_Data.items[i].x, m_Data.items[i].y);

        /// <summary>The item a found door became (-1 when it is not on the list, e.g. its sticker was not read).</summary>
        public int IndexOfDoor(DoorTagScanner.Door d)
        {
            if (d == null || m_Data == null || m_Data.items == null) return -1;
            for (int i = 0; i < m_Data.items.Length; i++) if (m_Data.items[i].id == d.uid) return i;
            if (!string.IsNullOrEmpty(d.item))
                for (int i = 0; i < m_Data.items.Length; i++) if (m_Data.items[i].id == d.item) return i;
            return -1;
        }

        /// <summary>Reload after a door was found / changed, keeping the results recorded so far.</summary>
        public void RefreshDoors()
        {
            var kept = new Dictionary<string, Status>();
            if (m_Data != null && m_Status != null)
                for (int i = 0; i < m_Status.Length && i < m_Data.items.Length; i++) kept[m_Data.items[i].id] = m_Status[i];
            Load();
            for (int i = 0; i < m_Data.items.Length; i++)
                if (kept.TryGetValue(m_Data.items[i].id, out var s)) m_Status[i] = s;
            m_BuiltPlanVersion = -1;
        }

        // ---- commands (voice / keys) -----------------------------------------------------------------

        public void StartInspection()
        {
            if (m_Active) return;
            m_Active = true;
            for (int i = 0; i < m_Status.Length; i++) m_Status[i] = Status.Pending;
            m_History.Clear();
            m_LastAction = "";
            m_CsvPath = null;
            m_BuiltPlanVersion = -1;
            ContextRecorder.Log("checklist_start", "checklist", m_Data.title, "items", ItemCount);
        }

        public void StopInspection()
        {
            if (!m_Active) return;
            m_Active = false;
            if (m_CsvPath != null) Append("", "", "", "", "중단", Summary());
            if (m_Root != null) Destroy(m_Root.gameObject);
            m_Root = null;
            if (m_Guide != null) { m_Guide.TaskTarget = null; m_Guide.TaskNote = ""; }
        }

        public void ToggleInspection() { if (m_Active) StopInspection(); else StartInspection(); }

        public void Pass() { Record(Status.Pass); }
        public void Fail() { Record(Status.Fail); }
        public void Skip() { Record(Status.Skipped); }

        public void Undo()
        {
            if (!m_Active || m_History.Count == 0) return;
            int i = m_History[m_History.Count - 1];
            m_History.RemoveAt(m_History.Count - 1);
            m_Status[i] = Status.Pending;
            var it = m_Data.items[i];
            Append(it.id, it.title, it.check, "취소", "", "");
            m_LastAction = "취소: " + it.title;
            if (m_Guide != null && m_Guide.Anchored) PickTarget();
        }

        const float k_HereMeters = 3.5f;      // "locked" is about a door this close
        const float k_HereDegrees = 45f;      // ... that the wearer faces, when not standing right at it

        /// <summary>Why the last voice / key result was not recorded (Korean, empty = it was).</summary>
        public string Refused { get; private set; } = "";

        // A spoken result is about the door the wearer is at, not simply the next one on the list: "locked" in
        // front of 301 went to 304 (2026-12-11). No door here, or the position is in doubt: ask, don't guess.
        void Record(Status s)
        {
            Refused = "";
            if (!m_Active) { Refused = "점검을 먼저 시작해 주세요."; return; }
            if (s == Status.Skipped && m_Target >= 0) { RecordAt(m_Target, s); return; }
            int i = DoorHere();
            if (i >= 0) { RecordAt(i, s); return; }
            Refused = PositionGuard.Instance != null && PositionGuard.Instance.Slipped
                ? "위치가 확실하지 않아서 기록하지 않았어요. 문 스티커를 보거나 점검표에서 문을 골라 주세요."
                : "어느 문인지 알 수 없어서 기록하지 않았어요. 문 앞에서 다시 말하거나 점검표에서 골라 주세요.";
            ContextRecorder.Log("check_refused", "result", StatusText(s), "next", CurrentItemTitle, "nextM", m_Target >= 0 ? HorizontalDistance(m_Target) : -1f);
        }

        /// <summary>The door the wearer stands at or faces from nearby, checked already or not; -1 = none.</summary>
        int DoorHere()
        {
            if (m_Guide == null || !m_Guide.Anchored || m_Guide.ViewCamera == null) return -1;
            if (PositionGuard.Instance != null && (PositionGuard.Instance.Slipped || PositionGuard.Instance.Settling)) return -1;
            var head = m_Guide.ViewCamera.transform;
            var fwd = Vector3.ProjectOnPlane(head.forward, Vector3.up);
            int found = -1; float best = float.MaxValue;
            for (int i = 0; i < m_Data.items.Length; i++)
            {
                float d = HorizontalDistance(i);
                if (!(d <= k_HereMeters)) continue;
                var to = Vector3.ProjectOnPlane(ItemWorld(i, 0f) - head.position, Vector3.up);
                bool facing = Vector3.Angle(fwd, to) <= k_HereDegrees;
                if (!facing && d > m_ArriveRadius) continue;
                float score = d + (facing ? 0f : 2f);
                if (score < best) { best = score; found = i; }
            }
            return found;
        }

        // ---- whole list (ChecklistBoard) ---------------------------------------------------------------

        public int ItemCount => m_Data != null && m_Data.items != null ? m_Data.items.Length : 0;
        public string ChecklistTitle => m_Data != null ? m_Data.title : "";
        public string PassLabel => m_Data != null ? m_Data.passLabel : "정상";
        public string FailLabel => m_Data != null ? m_Data.failLabel : "이상";
        public string ItemTitle(int i) => m_Data.items[i].title;
        public string ItemCheck(int i) => m_Data.items[i].check;
        /// <summary>The pending item the wearer stands at (-1 when none): the arrival card asks about it.</summary>
        public int NearTarget => m_Active && m_TargetIsNear && m_Target >= 0 ? m_Target : -1;
        public Status ItemStatus(int i) => m_Status != null && i < m_Status.Length ? m_Status[i] : Status.Pending;
        /// <summary>Item the guide points to (-1 when none / not running).</summary>
        public int TargetIndex => m_Active ? m_Target : -1;
        /// <summary>Meters from the wearer to an item (floor distance).</summary>
        public float DistanceTo(int i) => m_Guide != null && m_Guide.Anchored ? HorizontalDistance(i) : -1f;
        public int PassCount => Count(Status.Pass);
        public int FailCount => Count(Status.Fail);
        public int SkipCount => Count(Status.Skipped);
        public int PendingCount => Remaining();

        /// <summary>
        /// Record any item straight from the list, in any order (starts the inspection if needed).
        /// Pressing the item's current result again sets it back to pending.
        /// </summary>
        public void SetResult(int i, Status s)
        {
            if (i < 0 || i >= ItemCount) return;
            if (!m_Active) StartInspection();
            if (m_Status[i] == s && s != Status.Pending)
            {
                m_Status[i] = Status.Pending;
                m_History.Remove(i);
                var it = m_Data.items[i];
                Append(it.id, it.title, it.check, "취소", "목록", "");
                m_LastAction = "취소: " + it.title;
            }
            else RecordAt(i, s, "목록");
            if (m_Guide != null && m_Guide.Anchored) PickTarget();
        }

        /// <summary>Mark every item still pending as passed (e.g. all doors checked locked).</summary>
        public int PassAllRemaining()
        {
            if (!m_Active) StartInspection();
            int n = 0;
            for (int i = 0; i < m_Status.Length; i++)
                if (m_Status[i] == Status.Pending) { RecordAt(i, Status.Pass, "목록 일괄"); n++; }
            if (n > 0) m_LastAction = string.Format("남은 {0}개 → {1}", n, m_Data.passLabel);
            if (m_Guide != null && m_Guide.Anchored) PickTarget();
            return n;
        }

        void RecordAt(int i, Status s, string how = "")
        {
            m_Status[i] = s;
            m_History.Remove(i);
            m_History.Add(i);
            var it = m_Data.items[i];
            Append(it.id, it.title, it.check, StatusText(s), how, "");
            m_LastAction = it.title + " → " + StatusText(s);
            if (Remaining() == 0) Append("", "", "", "", "완료", Summary());
            if (m_Guide != null && m_Guide.Anchored) PickTarget();   // a second command in the same frame goes to the next item
        }

        // ---- update -----------------------------------------------------------------------------

        void Update()
        {
            HandleKeys();
            if (!m_Active || m_Guide == null || !m_Guide.Anchored) return;
            if (m_BuiltPlanVersion != m_Guide.PlanVersion) BuildMarkers();
            m_Root.gameObject.SetActive(m_Guide.PlanVisible);
            PickTarget();
            UpdateMarkers();
            UpdatePanel();
        }

        void HandleKeys()
        {
            var kb = Keyboard.current;
            if (kb == null) return;
            if (kb.iKey.wasPressedThisFrame) ToggleInspection();
            if (!m_Active) return;
            if (kb.digit1Key.wasPressedThisFrame) Pass();
            if (kb.digit2Key.wasPressedThisFrame) Fail();
            if (kb.digit3Key.wasPressedThisFrame) Skip();
            if (kb.backspaceKey.wasPressedThisFrame) Undo();
        }

        Vector3 ItemWorld(int i, float height) => m_Guide.MapToWorld(new Vector2(m_Data.items[i].x, m_Data.items[i].y), height);

        float HorizontalDistance(int i)
        {
            var a = ItemWorld(i, 0f);
            var b = m_Guide.ViewCamera.transform.position;
            a.y = b.y = 0f;
            return Vector3.Distance(a, b);
        }

        // The item being checked: a pending item the wearer stands at, else the next pending one in order.
        void PickTarget()
        {
            m_Target = -1; m_TargetIsNear = false;
            float best = float.MaxValue;
            for (int i = 0; i < m_Status.Length; i++)
            {
                if (m_Status[i] != Status.Pending) continue;
                float d = HorizontalDistance(i);
                if (d <= m_ArriveRadius && d < best && PositionGuard.TrustNow && m_Guide.Facing(ItemWorld(i, 0f)))
                { best = d; m_Target = i; m_TargetIsNear = true; }
            }
            if (m_Target < 0)
                for (int i = 0; i < m_Status.Length; i++)
                    if (m_Status[i] == Status.Pending) { m_Target = i; break; }
            m_TargetDistance = m_Target >= 0 ? HorizontalDistance(m_Target) : 0f;
        }

        // ---- markers ----------------------------------------------------------------------------

        void BuildMarkers()
        {
            m_BuiltPlanVersion = m_Guide.PlanVersion;
            if (m_Root != null) Destroy(m_Root.gameObject);
            m_Root = new GameObject("Checklist " + m_Data.id).transform;
            m_Root.SetParent(transform, false);
            m_Markers = new Marker[m_Data.items.Length];
            for (int i = 0; i < m_Data.items.Length; i++)
            {
                var m = new Marker { root = new GameObject("Item " + m_Data.items[i].id).transform };
                m.root.SetParent(m_Root, false);
                m.root.position = ItemWorld(i, 0f);

                var post = new GameObject("Post");
                post.transform.SetParent(m.root, false);
                m.post = post.AddComponent<LineRenderer>();
                m.post.useWorldSpace = false;
                m.post.positionCount = 2;
                m.post.SetPositions(new[] { Vector3.zero, Vector3.up * 2.1f });
                m.post.sharedMaterial = m_Mat;
                m.post.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                m.post.receiveShadows = false;

                var lab = new GameObject("Label");
                lab.transform.SetParent(m.root, false);
                lab.transform.localPosition = Vector3.up * 2.35f;
                m.label = lab.AddComponent<TextMesh>();
                m.label.font = m_Font;
                m.label.fontSize = 64;
                m.label.characterSize = 0.2f * 10f / 64f;
                m.label.anchor = TextAnchor.MiddleCenter;
                m.label.alignment = TextAlignment.Center;
                lab.GetComponent<MeshRenderer>().sharedMaterial = m_Font.material;
                m_Markers[i] = m;
            }
        }

        void UpdateMarkers()
        {
            if (m_Markers == null || m_Status == null) return;   // not built yet (or lost in an editor script reload)
            var cam = m_Guide.ViewCamera.transform.position;
            float pulse = 0.55f + 0.45f * Mathf.Sin(Time.time * 5f);
            for (int i = 0; i < m_Markers.Length; i++)
            {
                var m = m_Markers[i];
                bool target = i == m_Target;
                var c = StatusColor(m_Status[i]);
                var pc = c; if (target) pc.a *= pulse;
                m.post.startColor = m.post.endColor = pc;
                m.post.widthMultiplier = target ? 0.06f : 0.03f;
                m.label.color = c;
                m.label.text = string.Format("{0}. {1}\n{2}", i + 1, m_Data.items[i].title,
                    m_Status[i] == Status.Pending ? (target ? "▶ 점검할 차례" : "대기") : StatusText(m_Status[i]));
                m.label.characterSize = (m_Guide.DetailView ? 0.2f : 0.14f) * 10f / 64f;
                var d = m.label.transform.position - cam; d.y = 0f;
                if (d.sqrMagnitude > 1e-4f) m.label.transform.rotation = Quaternion.LookRotation(d, Vector3.up);
            }
        }

        // ---- panel --------------------------------------------------------------------------------

        void UpdatePanel()
        {
            var sb = new StringBuilder();
            bool detail = m_Guide.DetailView;
            sb.AppendFormat("<color=#FFD040>{0}  {1}/{2}</color>", detail ? m_Data.title : "점검", Done(), m_Status.Length);
            int fails = Count(Status.Fail);
            if (fails > 0) sb.AppendFormat("  <color=#FF5050>{0} {1}</color>", m_Data.failLabel, fails);
            sb.Append('\n');

            if (m_Status.Length == 0)
            {
                sb.Append("<color=#FFB040>관리번호 스티커로 확인한 문이 없어요 · 문 찾기로 스티커를 먼저 봐 주세요</color>");
                m_Guide.TaskTarget = null;
            }
            else if (m_Target < 0)
            {
                sb.Append("<color=#40FF70>점검 완료 · 결과 저장됨</color>");
                m_Guide.TaskTarget = null;
            }
            else
            {
                var it = m_Data.items[m_Target];
                if (!detail)
                    sb.AppendFormat("{0}. {1} · {2}", m_Target + 1, it.title,
                        m_TargetIsNear ? "<color=#40FF70>도착</color>" : string.Format("{0:0} m", m_TargetDistance));
                else sb.AppendFormat("{0}. {1} · {2}\n", m_Target + 1, it.title, it.check);
                if (!detail) { }
                else if (m_TargetIsNear)
                    sb.AppendFormat("<color=#40FF70>도착</color> · {0}=\"pass\"  {1}=\"fail\"  건너뛰기=\"skip\"",
                        m_Data.passLabel, m_Data.failLabel);
                else
                    sb.AppendFormat("{0:0} m 앞 · 화살표 방향으로 이동", m_TargetDistance);
                m_Guide.TaskTarget = ItemWorld(m_Target, 0f);
            }
            if (detail && !string.IsNullOrEmpty(m_LastAction)) sb.Append("\n<size=40><color=#C0C0C0>최근: " + m_LastAction + "</color></size>");
            m_Guide.TaskNote = sb.ToString();
        }

        // ---- results file -------------------------------------------------------------------------

        void Append(string id, string title, string check, string result, string eventText, string note)
        {
            // The same action goes to the glasses' memory (ContextRecorder) as a typed event.
            string type = !string.IsNullOrEmpty(result) ? "check_result"
                : eventText == "완료" ? "checklist_done" : eventText == "중단" ? "checklist_stop" : "checklist";
            int at = -1;
            if (!string.IsNullOrEmpty(id)) for (int i = 0; i < m_Data.items.Length; i++) if (m_Data.items[i].id == id) { at = i; break; }
            ContextRecorder.Log(type, "checklist", m_Data.title, "item", id, "title", title, "result", result,
                "how", string.IsNullOrEmpty(eventText) ? "음성/키" : eventText,
                "distM", at >= 0 && m_Guide != null && m_Guide.Anchored ? HorizontalDistance(at) : -1f,
                "summary", note, "pending", Remaining());
            try
            {
                if (m_CsvPath == null)
                {
                    var dir = Path.Combine(Application.persistentDataPath, "Inspections");
                    Directory.CreateDirectory(dir);
                    m_CsvPath = Path.Combine(dir, string.Format("{0}_{1:yyyyMMdd_HHmmss}.csv", m_Data.id, DateTime.Now));
                    // Encoding.UTF8 writes a BOM, so Excel opens the Korean text correctly.
                    File.WriteAllText(m_CsvPath, "시각,점검표,번호,항목,점검 내용,결과,이벤트,착용자 도면 좌표,항목까지 거리(m),비고\n", Encoding.UTF8);
                }
                var here = m_Guide != null ? m_Guide.CurrentMapPosition : Vector2.zero;
                string dist = "";
                if (!string.IsNullOrEmpty(id) && m_Guide != null)
                    for (int i = 0; i < m_Data.items.Length; i++)
                        if (m_Data.items[i].id == id) { dist = HorizontalDistance(i).ToString("0.0"); break; }
                var row = string.Join(",", new[]
                {
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), Csv(m_Data.title), id, Csv(title), Csv(check),
                    result, eventText, Csv(string.Format("{0:0} {1:0}", here.x, here.y)), dist, Csv(note),
                });
                File.AppendAllText(m_CsvPath, row + "\n", Encoding.UTF8);
            }
            catch (Exception e) { Debug.LogWarning("Checklist result not saved: " + e.Message); }
        }

        static string Csv(string s) => string.IsNullOrEmpty(s) ? "" : "\"" + s.Replace("\"", "\"\"") + "\"";

        // ---- helpers ------------------------------------------------------------------------------

        string StatusText(Status s) =>
            s == Status.Pass ? m_Data.passLabel : s == Status.Fail ? m_Data.failLabel : s == Status.Skipped ? "건너뜀" : "대기";

        Color StatusColor(Status s) =>
            s == Status.Pass ? m_PassColor : s == Status.Fail ? m_FailColor : s == Status.Skipped ? m_SkipColor : m_PendingColor;

        int Count(Status s) { int n = 0; foreach (var x in m_Status) if (x == s) n++; return n; }
        int Remaining() => Count(Status.Pending);
        int Done() => m_Status.Length - Remaining();

        string Summary() => string.Format("{0} {1} / {2} {3} / 건너뜀 {4} / 대기 {5}",
            m_Data.passLabel, Count(Status.Pass), m_Data.failLabel, Count(Status.Fail), Count(Status.Skipped), Remaining());

        void OnDestroy()
        {
            if (m_Guide != null) m_Guide.FloorChanged -= OnFloorChanged;
            if (m_Active && m_CsvPath != null) Append("", "", "", "", "종료", Summary());
            if (m_Mat != null) Destroy(m_Mat);
        }
    }
}
