using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.InputSystem;
#if ENABLE_WINMD_SUPPORT
using UnityEngine.Windows.WebCam;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
#endif

namespace FlyingDragon
{
    /// <summary>
    /// Finds doors by the asset sticker on their lock ("관리번호 24K-039", the same on every door lock,
    /// with the Gateman / ASSA ABLOY print right under it) and works out which door it is from where it is.
    ///
    /// - While scanning, the photo camera takes a picture every couple of seconds and Windows OCR reads it.
    /// - A sticker found: its pixel becomes a ray from the camera's pose at that moment; the ray's hit on
    ///   the room mesh (else on a plan wall, else 1.2 m out) is the door's spot.
    /// - The spot goes onto the locked plan: the room behind the door (or the inspection item nearby)
    ///   names it. Seen again later, the same door is averaged, not added twice.
    /// - Found doors are saved per floor (persistentDataPath/doors.json), shown on the 2D map / in AR,
    ///   and move or add the door items of the inspection checklist.
    /// - "door here" registers the door being looked at by hand, the same way (no camera needed).
    ///
    /// Keys (editor): T = the door being looked at, as if its sticker had been read.
    /// </summary>
    public class DoorTagScanner : MonoBehaviour
    {
        public static DoorTagScanner Instance { get; private set; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureInScene()
        {
            if (FindObjectOfType<DoorTagScanner>() != null) return;
            if (FindObjectOfType<FloorGuide>() == null) return;
            new GameObject("DoorTagScanner").AddComponent<DoorTagScanner>();
        }

        // The asset tag (24K-039 on every lock; other years / numbers count too) or the lock maker's print.
        static readonly Regex k_Tag = new Regex(@"\d{2}K-?\d{3}", RegexOptions.IgnoreCase);
        static readonly Regex k_Maker = new Regex(@"GATEMAN|ABLOY", RegexOptions.IgnoreCase);

        const string k_ScanKey = "Doors.Scan";
        const float k_Interval = 0.3f;          // s between photos (one at a time: the next as soon as one is read)
        const float k_SameDoor = 2.0f;          // m: closer than this to a saved door = that door
        const float k_StillHere = 20f;          // s: a sticker seen again this soon near the last door = that door
        const float k_SameRoomDoor = 3.5f;      // m: the same room's door this close = that door
        const float k_WallSnap = 2.0f;          // m: the door spot moves onto a plan wall this close
        const int k_CropW = 2000, k_CropH = 1400; // px of the photo's middle that OCR reads (smaller = faster)
        const float k_MaxReach = 4.5f;          // m: stickers farther than this are ignored (can't be read anyway)

        [Serializable] public class Door
        {
            public string floor, name, item, source, time;
            public string uid;                  // stable id (checklist item id when the door has no file item)
            public bool tagged;                 // its asset sticker was read (only these are inspected)
            public float x, y;                  // map px on that floor's plan
            public int seen;
            /// <summary>Its spot was really measured (not missing, not just taken from the checklist file).</summary>
            public bool Known => Valid && seen > 0;
            public bool Valid => !float.IsNaN(x) && !float.IsNaN(y) && !float.IsInfinity(x) && !float.IsInfinity(y);
        }
        [Serializable] class Saved { public int planVersion; public int nextId = 1; public List<Door> doors = new List<Door>(); }

        Saved m_Saved = new Saved();
        string m_Path;
        FloorGuide m_Guide;
        SpatialMeshView m_Mesh;
        PlanMapView m_Map;
        InspectionChecklist m_Checklist;

        /// <summary>Last thing the scanner did, for the menu's door page.</summary>
        public string Note { get; private set; } = "";
        /// <summary>The door found / registered last (the one "other room" and "remove door" act on).</summary>
        public Door Last { get; private set; }
        readonly List<KeyValuePair<string, string>> m_Candidates = new List<KeyValuePair<string, string>>();   // name, item id
        int m_Candidate;
        float m_LastSaid = -100f, m_LastFoundAt = -100f;

        public int Count(string floor) { int n = 0; foreach (var d in m_Saved.doors) if (d.floor == floor) n++; return n; }
        public IEnumerable<Door> DoorsOn(string floor) { foreach (var d in m_Saved.doors) if (d.floor == floor) yield return d; }
        public int CandidateCount => m_Candidates.Count;

        public bool Scanning
        {
            get => PlayerPrefs.GetInt(k_ScanKey, 1) == 1;
            set
            {
                PlayerPrefs.SetInt(k_ScanKey, value ? 1 : 0);
                PlayerPrefs.Save();
                if (!value) StopCamera(); else Note = "위치를 맞추면 카메라를 켜요";
            }
        }

        void Awake()
        {
            Instance = this;
            m_Path = Path.Combine(Application.persistentDataPath, "doors.json");
            Load();
        }

        void Start()
        {
            m_Guide = FindObjectOfType<FloorGuide>();
            m_Mesh = FindObjectOfType<SpatialMeshView>();
            m_Map = FindObjectOfType<PlanMapView>();
            m_Checklist = FindObjectOfType<InspectionChecklist>();
            if (m_Guide != null) m_Guide.FloorChanged += ShowDoors;
            Note = Scanning ? "위치를 맞추면 카메라를 켜요" : "꺼짐";
        }

        void OnDestroy()
        {
            if (m_Guide != null) m_Guide.FloorChanged -= ShowDoors;
            StopCamera();
            if (Instance == this) Instance = null;
        }

        // ---- per frame ------------------------------------------------------------------------------

        bool m_Shown, m_ShownForInspection;
        int m_ShownVersion = -1;
        float m_ShowAgainAt;

        void Update()
        {
            if (m_Guide == null) return;
            if (!m_Shown && m_Guide.Anchored) { m_Shown = true; ShowDoors(); }
            if (m_Shown && m_Checklist != null && m_Checklist.Active != m_ShownForInspection) ShowDoors();
            // the plan moved (calibrated again, put back after a jump): so do the marks in the room
            if (m_Shown && m_ShownVersion != m_Guide.PlanVersion && Time.time >= m_ShowAgainAt) { m_ShowAgainAt = Time.time + 0.5f; ShowDoors(); }
            var kb = Keyboard.current;
            if (kb != null && kb.tKey.wasPressedThisFrame) DoorAhead("시험");
            UpdateCamera();
            m_Guide.ScanNote = Scanning ? Note : "";
        }

        // ---- the door being looked at (by hand, or the editor's T key) --------------------------------

        /// <summary>Register the door straight ahead (gaze ray). Returns the spoken reply.</summary>
        public (string ko, string en) DoorAhead(string source = "직접")
        {
            if (m_Guide == null || !m_Guide.Anchored || m_Guide.ViewCamera == null)
                return ("먼저 위치를 맞춰 주세요.", "Align the plan first.");
            var cam = m_Guide.ViewCamera.transform;
            return Found(cam.position, cam.forward, source);
        }

        // ---- a sticker (or a door) seen along a ray -------------------------------------------------

        (string, string) Found(Vector3 origin, Vector3 dir, string source)
        {
            if (!SpotOnRay(origin, dir, out var spot, out string how))
            {
                Note = "문 위치를 못 찾았어요 (너무 멀어요)";
                ContextRecorder.Log("door_miss", "via", source, "why", "too_far");
                return ("문이 너무 멀어요. 조금 더 가까이 가서 다시 해 주세요.", "Too far away.");
            }
            // While the position is in doubt a sticker tells where the plan belongs, not where a door is.
            if (source == "스티커" && PositionGuard.Instance != null && PositionGuard.Instance.OnSticker(spot)) { Note = "스티커로 위치 확인"; return ("", ""); }
            var plan = FloorPlanData.Current;
            var map = m_Guide.WorldToMap(spot);
            if (float.IsNaN(map.x) || float.IsNaN(map.y) || float.IsInfinity(map.x) || float.IsInfinity(map.y))
            {
                ContextRecorder.Log("door_miss", "via", source, "why", "no_spot");
                return ("", "");
            }
            var dirH = new Vector3(dir.x, 0f, dir.z);
            var mapDir = dirH.sqrMagnitude > 1e-6f ? (m_Guide.WorldToMap(spot + dirH.normalized) - map).normalized : Vector2.zero;

            // The sticker sits on the door, the door in a wall: put the spot on the nearest plan wall
            // (the one facing the wearer), which also makes two sightings of one door land together.
            if (SnapToWall(plan, map, mapDir, out var onWall)) { map = onWall; how += " → 벽에 맞춤"; }
            return Place(plan, map, mapDir, source, how);
        }

        /// <summary>
        /// A door the PC's video analysis saw (round.py): the floor, the wearer's spot on that floor's plan and
        /// the direction to the door on the plan at that moment. The door's spot is the first plan wall along that
        /// direction (within 4.5 m); with no wall there nothing is added. A door already on the list keeps
        /// its spot (the video's guess is rougher than a sticker read); a new one is added.
        /// </summary>
        public void FromVideo(string floor, Vector2 from, Vector2 dir, Vector2? hit = null)
        {
            var plan = FloorPlanData.Find(floor);
            if (plan == null || dir.sqrMagnitude < 1e-6f) { ContextRecorder.Log("door_miss", "via", "영상", "why", "no_plan"); return; }
            dir.Normalize();
            float ppm = FloorPlanData.MapPixelsPerMeter;
            if (hit.HasValue)
            {
                // Where the room mesh actually was in that direction at that moment (recorded on the glasses).
                // A door sits in a wall: snap onto the nearest plan wall when one is this close, else keep the hit.
                var h = hit.Value;
                if (Vector2.Distance(from, h) > k_MaxReach * ppm) { ContextRecorder.Log("door_miss", "via", "영상 · 깊이", "why", "far"); return; }
                Vector2 snap = h; float snapD = k_DepthSnap * ppm;
                foreach (var wall in plan.Walls)
                    for (int i = 1; i < wall.Length; i++)
                    {
                        var p = Closest(wall[i - 1], wall[i], h);
                        float dd = Vector2.Distance(p, h);
                        if (dd < snapD) { snapD = dd; snap = p; }
                    }
                var said2 = Place(plan, snap, (h - from).normalized, "영상", snap == h ? "영상 · 깊이" : "영상 · 깊이 + 도면 벽");
                if (!string.IsNullOrEmpty(said2.Item1) && VoiceFeedback.Instance != null) VoiceFeedback.Instance.Say(said2.Item1, said2.Item2);
                return;
            }
            var far = from + dir * k_MaxReach * ppm;
            float bestT = 2f;
            foreach (var wall in plan.Walls)
                for (int i = 1; i < wall.Length; i++)
                    if (Segments(from, far, wall[i - 1], wall[i], out float t) && t < bestT && t > 0.02f) bestT = t;
            Vector2 map; string how;
            // No plan wall within reach along that direction: the video and the position record disagree
            // (or the door is far): adding a guess would put a door where there is none.
            if (bestT > 1f) { ContextRecorder.Log("door_miss", "via", "영상", "why", "no_wall"); return; }
            map = from + (far - from) * bestT; how = "영상 · 도면 벽";
            var said = Place(plan, map, dir, "영상", how);
            if (!string.IsNullOrEmpty(said.Item1) && VoiceFeedback.Instance != null) VoiceFeedback.Instance.Say(said.Item1, said.Item2);
        }

        const float k_DepthSnap = 0.8f;         // m: a depth hit this close to a plan wall goes onto that wall

        static Vector2 Closest(Vector2 a, Vector2 b, Vector2 p)
        {
            var ab = b - a; float l = ab.sqrMagnitude;
            if (l < 1e-6f) return a;
            return a + ab * Mathf.Clamp01(Vector2.Dot(p - a, ab) / l);
        }

        (string, string) Place(FloorPlan plan, Vector2 map, Vector2 mapDir, string source, string how)
        {
            float ppm = FloorPlanData.MapPixelsPerMeter;
            // Same door as one already found: update its spot, keep its name. "Same" = within 1.5 m,
            // or the same room's door within 3.5 m (a detection that landed a little off).
            Identify(plan, map, mapDir, null);   // null: every nearby checklist door counts, taken or not
            Door door = null; float best = k_SameDoor * ppm;
            // Still standing at the door just found (the first sightings from afar land off): that door.
            if (Last != null && Last.floor == plan.Name && Time.time - m_LastFoundAt < k_StillHere
                && Vector2.Distance(map, new Vector2(Last.x, Last.y)) < k_SameRoomDoor * ppm) door = Last;
            if (door == null)
            foreach (var d in m_Saved.doors)
            {
                if (d.floor != plan.Name) continue;
                float dd = Vector2.Distance(map, new Vector2(d.x, d.y));
                if (dd < best) { best = dd; door = d; }
            }
            if (door == null)
            {
                best = k_SameRoomDoor * ppm;
                foreach (var d in m_Saved.doors)
                {
                    if (d.floor != plan.Name) continue;
                    bool same = m_Candidates.Exists(c => c.Key == d.name || (!string.IsNullOrEmpty(c.Value) && c.Value == d.item));
                    if (!same) continue;
                    float dd = Vector2.Distance(map, new Vector2(d.x, d.y));
                    if (dd < best) { best = dd; door = d; }
                }
            }
            bool isNew = door == null;
            if (isNew)
            {
                door = new Door { floor = plan.Name, x = map.x, y = map.y, source = source, uid = "T" + (m_Saved.nextId++).ToString("000") };
                m_Saved.doors.Add(door);
                Identify(plan, map, mapDir, door);
                door.name = m_Candidates[0].Key;
                door.item = m_Candidates[0].Value;
                m_Candidate = 0;
            }
            else if (source == "영상") { }   // keep the spot: the video's guess is rougher
            else
            {
                // Later sightings count more (the first ones were often from farther away).
                int w = Mathf.Min(door.seen, 2);
                door.x = (door.x * w + map.x) / (w + 1);
                door.y = (door.y * w + map.y) / (w + 1);
                Identify(plan, new Vector2(door.x, door.y), mapDir, door);
                m_Candidate = Mathf.Max(0, m_Candidates.FindIndex(c => c.Key == door.name));
            }
            m_LastFoundAt = Time.time;
            if (source == "스티커") door.tagged = true;
            door.seen++;
            door.time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            bool changed = Last != door;
            Last = door;
            Save();
            Refresh();

            Note = string.Format("{0} {1} ({2}, {3}번 확인)", isNew ? "새 문:" : "확인:", door.name, how, door.seen);
            Debug.Log("DoorTag: " + Note + " map " + map.ToString("F0") + " via " + source);
            ContextRecorder.Log("door_seen", "door", door.name, "doorId", door.uid, "item", door.item, "new", isNew,
                "tagged", door.tagged, "via", source, "seen", door.seen, "doorMap", new Vector2(door.x, door.y),
                "otherNames", m_Candidates.Count - 1);
            m_Guide.ShowHeard((isNew ? "문 찾음: " : "문 확인: ") + door.name + (m_Candidates.Count > 1 ? " · 다르면 \"다른 방\"" : ""));
            if (isNew || (changed && Time.time - m_LastSaid > 20f))
            {
                m_LastSaid = Time.time;
                return (door.name + (isNew ? "을 찾았어요." : "이에요."), "Door found.");
            }
            return ("", "");
        }

        // The spot on the door: the room mesh where the ray hits it; else the first plan wall; else 1.2 m out.
        bool SpotOnRay(Vector3 origin, Vector3 dir, out Vector3 spot, out string how)
        {
            dir.Normalize();
            if (m_Mesh != null && m_Mesh.Raycast(origin, dir, k_MaxReach, out spot)) { how = "공간 메시"; return true; }
            if (WallOnRay(origin, dir, out spot)) { how = "도면 벽"; return true; }
            spot = origin + dir * 1.2f;
            how = "추정 1.2 m";
            return true;
        }

        // Nearest point on a plan wall within k_WallSnap. Walls running along the view direction (side
        // walls) count as farther, so the wall the wearer faces wins.
        bool SnapToWall(FloorPlan plan, Vector2 map, Vector2 mapDir, out Vector2 onWall)
        {
            onWall = map;
            float ppm = FloorPlanData.MapPixelsPerMeter, best = float.MaxValue;
            foreach (var wall in plan.Walls)
                for (int i = 1; i < wall.Length; i++)
                {
                    var a = wall[i - 1]; var ab = wall[i] - a;
                    float len2 = ab.sqrMagnitude;
                    if (len2 < 1e-4f) continue;
                    float t = Mathf.Clamp01(Vector2.Dot(map - a, ab) / len2);
                    var q = a + ab * t;
                    float d = Vector2.Distance(map, q);
                    if (d > k_WallSnap * ppm) continue;
                    float along = mapDir.sqrMagnitude > 0.5f ? Mathf.Abs(Vector2.Dot(ab / Mathf.Sqrt(len2), mapDir)) : 0f;
                    float score = d + (along > 0.7f ? 1.0f * ppm : 0f);
                    if (score < best) { best = score; onWall = q; }
                }
            return best < float.MaxValue;
        }

        bool WallOnRay(Vector3 origin, Vector3 dir, out Vector3 spot)
        {
            spot = default;
            var flat = new Vector3(dir.x, 0f, dir.z);
            if (flat.sqrMagnitude < 0.05f) return false;   // looking at the floor / ceiling
            var plan = FloorPlanData.Current;
            var a = m_Guide.WorldToMap(origin);
            var b = m_Guide.WorldToMap(origin + flat.normalized * k_MaxReach);
            float bestT = 2f;
            foreach (var wall in plan.Walls)
                for (int i = 1; i < wall.Length; i++)
                    if (Segments(a, b, wall[i - 1], wall[i], out float t) && t < bestT && t > 0.02f) bestT = t;
            if (bestT > 1f) return false;
            float along = bestT * k_MaxReach;            // horizontal meters to the wall
            spot = origin + dir * (along / flat.magnitude);
            return true;
        }

        static bool Segments(Vector2 p, Vector2 p2, Vector2 q, Vector2 q2, out float t)
        {
            t = 0f;
            var r = p2 - p; var s = q2 - q;
            float den = r.x * s.y - r.y * s.x;
            if (Mathf.Abs(den) < 1e-6f) return false;
            var qp = q - p;
            t = (qp.x * s.y - qp.y * s.x) / den;
            float u = (qp.x * r.y - qp.y * r.x) / den;
            return t >= 0f && t <= 1f && u >= 0f && u <= 1f;
        }

        // ---- which door is it ------------------------------------------------------------------------

        static bool RealRoom(FloorPlan.Room r) => r.Labeled && !r.Name.Contains("복도") && !r.Name.Contains("코어");

        static float RectDistance(Rect r, Vector2 p)
        {
            float dx = Mathf.Max(r.xMin - p.x, 0f, p.x - r.xMax);
            float dy = Mathf.Max(r.yMin - p.y, 0f, p.y - r.yMax);
            return Mathf.Sqrt(dx * dx + dy * dy);
        }

        // Candidates for a door spot, best first: the checklist door nearby; the room behind the door
        // (beyond the sticker, seen from the corridor); the room the wearer is in (door seen from inside);
        // other rooms within 3 m.
        void Identify(FloorPlan plan, Vector2 map, Vector2 mapDir, Door self)
        {
            m_Candidates.Clear();
            float ppm = FloorPlanData.MapPixelsPerMeter;
            void Add(string name, string item)
            {
                if (string.IsNullOrEmpty(name)) return;
                foreach (var c in m_Candidates) if (c.Key == name) return;
                m_Candidates.Add(new KeyValuePair<string, string>(name, item));
            }

            if (m_Checklist != null && m_Guide.FloorName == plan.Name)
            {
                int bestI = -1; float best = 3f * ppm;
                for (int i = 0; i < m_Checklist.FileCount; i++)
                {
                    float d = Vector2.Distance(map, m_Checklist.FileMap(i));
                    bool taken = false;
                    foreach (var o in m_Saved.doors) if (self != null && o != self && o.floor == plan.Name && o.item == m_Checklist.FileId(i)) taken = true;
                    if (!taken && d < best) { best = d; bestI = i; }
                }
                if (bestI >= 0) Add(m_Checklist.FileTitle(bestI), m_Checklist.FileId(bestI));
            }

            int ahead = plan.RoomAt(map + mapDir * 0.7f * ppm);
            if (ahead >= 0 && RealRoom(plan.Rooms[ahead])) Add(plan.Rooms[ahead].Name + " 문", null);
            int behind = plan.RoomAt(map - mapDir * 0.7f * ppm);
            if (behind >= 0 && RealRoom(plan.Rooms[behind])) Add(plan.Rooms[behind].Name + " 문", null);

            var near = new List<KeyValuePair<float, string>>();
            foreach (var r in plan.Rooms)
            {
                if (!RealRoom(r)) continue;
                float d = RectDistance(r.Area, map);
                if (d < 3f * ppm) near.Add(new KeyValuePair<float, string>(d, r.Name + " 문"));
            }
            near.Sort((x, y) => x.Key.CompareTo(y.Key));
            foreach (var n in near) Add(n.Value, null);

            if (m_Candidates.Count == 0) Add(string.Format("{0} 문 {1}", plan.Name, Count(plan.Name) + 1), null);
        }

        /// <summary>The last door is another room's: the next candidate.</summary>
        public (string ko, string en) OtherRoom()
        {
            if (Last == null || m_Candidates.Count == 0) return ("먼저 문을 찾아 주세요.", "No door yet.");
            if (m_Candidates.Count < 2) return ("근처에 다른 방이 없어요.", "No other room nearby.");
            m_Candidate = (m_Candidate + 1) % m_Candidates.Count;
            Last.name = m_Candidates[m_Candidate].Key;
            Last.item = m_Candidates[m_Candidate].Value;
            Save();
            Refresh();
            Note = "바꿈: " + Last.name;
            return (Last.name + "으로 바꿨어요.", "Renamed.");
        }

        /// <summary>Forget the last door (or the nearest one within 3 m).</summary>
        public (string ko, string en) RemoveDoor()
        {
            var d = Last;
            if (d == null && m_Guide != null && m_Guide.Anchored)
            {
                var here = m_Guide.CurrentMapPosition; float best = 3f * FloorPlanData.MapPixelsPerMeter;
                foreach (var o in m_Saved.doors)
                    if (o.floor == FloorPlanData.Current.Name && Vector2.Distance(here, new Vector2(o.x, o.y)) < best) { best = Vector2.Distance(here, new Vector2(o.x, o.y)); d = o; }
            }
            if (d == null) return ("지울 문이 없어요.", "No door to remove.");
            m_Saved.doors.Remove(d);
            Last = null;
            m_Candidates.Clear();
            Save();
            Refresh();
            Note = "지움: " + d.name;
            return (d.name + "을 지웠어요.", "Door removed.");
        }

        // ---- showing / saving -------------------------------------------------------------------------

        void Refresh()
        {
            ShowDoors();
            if (m_Checklist != null) m_Checklist.RefreshDoors();
        }

        void ShowDoors()
        {
            if (m_Map == null || m_Guide == null || !m_Guide.Anchored) return;
            var list = new List<KeyValuePair<string, Vector3>>();
            foreach (var d in DoorsOn(FloorPlanData.Current.Name))
                if (d.Valid) list.Add(new KeyValuePair<string, Vector3>((d.tagged ? "문 √ " : "문 ? ") + d.name, m_Guide.MapToWorld(new Vector2(d.x, d.y), 0f)));
            // During an inspection the checklist's own posts mark the doors: no second mark in the room.
            m_ShownForInspection = m_Checklist != null && m_Checklist.Active;
            m_ShownVersion = m_Guide.PlanVersion;
            m_Map.SetDoors(list, !m_ShownForInspection);
        }

        void Load()
        {
            try
            {
                if (!File.Exists(m_Path)) return;
                var s = JsonUtility.FromJson<Saved>(File.ReadAllText(m_Path, Encoding.UTF8));
                if (s == null || s.doors == null) return;
                if (s.planVersion != FloorPlan.Version) { Debug.LogWarning("DoorTag: saved doors are for plan v" + s.planVersion + ", dropped"); return; }
                m_Saved = s;
                foreach (var d in m_Saved.doors)
                {
                    if (d.source == "스티커") d.tagged = true;
                    if (string.IsNullOrEmpty(d.uid)) d.uid = "T" + (m_Saved.nextId++).ToString("000");
                }
                MendSpots();
                MergeDuplicates();
            }
            catch (Exception e) { Debug.LogWarning("DoorTag: not loaded: " + e.Message); }
        }

        [Serializable] class FileItem { public string id; public float x, y; }
        [Serializable] class FileItems { public FileItem[] items; }

        // A door saved without a usable spot (304호, 2026-12-11: no distance, never found again, always next on the
        // list): put it where the checklist file has it and count it as never measured, so the next time its
        // sticker is read the real spot replaces this one. Without a file spot it has to be found again.
        void MendSpots()
        {
            bool mended = false;
            for (int i = m_Saved.doors.Count - 1; i >= 0; i--)
            {
                var d = m_Saved.doors[i];
                if (d.Valid) continue;
                mended = true;
                var plan = FloorPlanData.Find(d.floor);
                FileItem at = null;
                try
                {
                    var path = Path.Combine(Application.streamingAssetsPath, "Checklists", d.floor + "_door_lock.json");
                    if (plan != null && !string.IsNullOrEmpty(d.item) && File.Exists(path))
                        at = Array.Find(JsonUtility.FromJson<FileItems>(File.ReadAllText(path, Encoding.UTF8)).items, x => x.id == d.item);
                }
                catch (Exception e) { Debug.LogWarning("DoorTag: " + e.Message); }
                Debug.LogWarning("DoorTag: " + d.name + " had no spot, " + (at != null ? "taken from the checklist file" : "dropped"));
                if (at == null) { m_Saved.doors.RemoveAt(i); continue; }
                var map = plan.SketchToMap(new Vector2(at.x, at.y));
                d.x = map.x; d.y = map.y; d.seen = 0;
            }
            if (mended) Save();
        }

        // Doors found twice before same-door matching was this good: one per door, the later spot wins a bit.
        void MergeDuplicates()
        {
            float ppm = FloorPlanData.MapPixelsPerMeter;
            int merged = 0;
            for (int i = 0; i < m_Saved.doors.Count; i++)
                for (int j = m_Saved.doors.Count - 1; j > i; j--)
                {
                    var a = m_Saved.doors[i]; var b = m_Saved.doors[j];
                    if (a.floor != b.floor) continue;
                    float d = Vector2.Distance(new Vector2(a.x, a.y), new Vector2(b.x, b.y));
                    bool sameName = a.name == b.name || (!string.IsNullOrEmpty(a.item) && a.item == b.item);
                    if (d > k_SameDoor * ppm && !(sameName && d < k_SameRoomDoor * ppm)) continue;
                    int wa = Mathf.Max(1, a.seen), wb = Mathf.Max(1, b.seen);
                    a.x = (a.x * wa + b.x * wb) / (wa + wb);
                    a.y = (a.y * wa + b.y * wb) / (wa + wb);
                    a.seen = wa + wb;
                    if (string.IsNullOrEmpty(a.item)) a.item = b.item;
                    a.tagged |= b.tagged;
                    m_Saved.doors.RemoveAt(j);
                    merged++;
                }
            if (merged > 0) { Debug.Log("DoorTag: merged " + merged + " doubled doors"); Save(); }
        }

        void Save()
        {
            try
            {
                m_Saved.planVersion = FloorPlan.Version;
                var tmp = m_Path + ".tmp";
                File.WriteAllText(tmp, JsonUtility.ToJson(m_Saved, true), Encoding.UTF8);
                if (File.Exists(m_Path)) File.Replace(tmp, m_Path, null); else File.Move(tmp, m_Path);
            }
            catch (Exception e) { Debug.LogWarning("DoorTag: not saved: " + e.Message); }
        }

        // ---- camera + OCR (HoloLens only) ---------------------------------------------------------------

#if ENABLE_WINMD_SUPPORT
        PhotoCapture m_Capture;
        bool m_Starting, m_PhotoMode, m_Busy;
        float m_Next;
        Resolution m_Res;
        OcrEngine m_Ocr;
        Vector3 m_HeadPos; Quaternion m_HeadRot;
        int m_Photos, m_Tries;
        float m_BusySince;
        float m_RetryAt;
        string m_LastText = "";

        // OCR reads results on the thread pool: hand them back to Update.
        readonly object m_Lock = new object();
        bool m_HasResult;
        Vector3 m_ResOrigin, m_ResDir;

        void StartCamera()
        {
            if (m_Capture != null || m_Starting || Time.unscaledTime < m_RetryAt) return;
            m_Starting = true;
            m_Tries++;
            // QR tracking keeps the photo camera busy: pause it while scanning for stickers.
            if (QrOrigin.Instance != null) QrOrigin.Instance.Paused = true;
            Note = "카메라 켜는 중 (" + m_Tries + "번째)";
            Debug.Log("DoorTag: opening the photo camera, try " + m_Tries);
            PhotoCapture.CreateAsync(false, capture =>
            {
                m_Capture = capture;
                if (capture == null)
                {
                    m_Starting = false; m_RetryAt = Time.unscaledTime + 8f;
                    Note = "카메라를 열 수 없어요 · 8초 뒤 다시 (" + m_Tries + "번째) · 카메라 권한 확인";
                    Debug.LogWarning("DoorTag: PhotoCapture.CreateAsync gave null");
                    return;
                }
                // The largest photo (the sticker's number is small); OCR gets its middle (≤ 2600 px, see Read).
                m_Res = default;
                foreach (var r in PhotoCapture.SupportedResolutions)
                    if (r.width * r.height > m_Res.width * m_Res.height) m_Res = r;
                var p = new CameraParameters
                {
                    hologramOpacity = 0f,
                    cameraResolutionWidth = m_Res.width,
                    cameraResolutionHeight = m_Res.height,
                    pixelFormat = CapturePixelFormat.BGRA32,
                };
                capture.StartPhotoModeAsync(p, result =>
                {
                    m_Starting = false;
                    m_PhotoMode = result.success;
                    Debug.Log("DoorTag: photo mode " + result.success + " hr 0x" + result.hResult.ToString("X") + " " + m_Res.width + "x" + m_Res.height);
                    if (result.success) Note = "켜짐 (" + m_Res.width + "×" + m_Res.height + ") · 스티커를 바라봐 주세요";
                    else
                    {
                        Note = "카메라 시작 실패 0x" + result.hResult.ToString("X") + " · 8초 뒤 다시";
                        var c = m_Capture; m_Capture = null; m_RetryAt = Time.unscaledTime + 8f;
                        if (c != null) c.Dispose();
                        return;
                    }
                    if (!Scanning) StopCamera();
                });
            });
        }

        void StopCamera()
        {
            if (m_Capture == null) { if (QrOrigin.Instance != null) QrOrigin.Instance.Paused = false; Note = "꺼짐"; return; }
            var c = m_Capture;
            m_Capture = null; m_PhotoMode = false;
            try { c.StopPhotoModeAsync(_ => c.Dispose()); } catch (Exception) { c.Dispose(); }
            if (QrOrigin.Instance != null) QrOrigin.Instance.Paused = false;
            Note = "꺼짐";
        }

        void UpdateCamera()
        {
            lock (m_Lock)
            {
                if (m_HasResult)
                {
                    m_HasResult = false;
                    var (ko, en) = Found(m_ResOrigin, m_ResDir, "스티커");
                    if (!string.IsNullOrEmpty(ko) && VoiceFeedback.Instance != null) VoiceFeedback.Instance.Say(ko, en);
                }
            }
            // Only once the plan really has a pose: before that QR codes may be needed to place it
            // (scanning pauses QR tracking).
            // In doubt after a jump the camera stays on: a known door's sticker settles it.
            bool placed = m_Guide.Anchored && (BuildingCalibration.Instance == null || BuildingCalibration.Instance.PoseSet);
            if (!Scanning || !placed)
            {
                if (m_Capture != null && !placed) StopCamera();
                if (Scanning && !placed) Note = "위치를 맞추면 카메라를 켜요";
                return;
            }
            if (m_Capture == null && !m_Starting) { StartCamera(); return; }
            // A photo that never comes back (camera taken away): start over.
            if (m_Busy && Time.unscaledTime - m_BusySince > 15f)
            {
                m_Busy = false; StopCamera(); m_RetryAt = Time.unscaledTime + 3f;
                Note = "카메라 응답 없음 · 다시 켜는 중";
                return;
            }
            if (!m_PhotoMode || m_Busy || Time.unscaledTime < m_Next) return;
            m_Next = Time.unscaledTime + k_Interval;
            m_Busy = true;
            m_BusySince = Time.unscaledTime;
            m_HeadPos = m_Guide.ViewCamera.transform.position;
            m_HeadRot = m_Guide.ViewCamera.transform.rotation;
            try { m_Capture.TakePhotoAsync(OnPhoto); }
            catch (Exception e) { m_Busy = false; Note = "사진 실패: " + e.Message; }
        }

        void OnPhoto(PhotoCapture.PhotoCaptureResult result, PhotoCaptureFrame frame)
        {
            if (!result.success || frame == null)
            {
                m_Busy = false; frame?.Dispose();
                Note = "사진 실패 0x" + result.hResult.ToString("X");
                return;
            }
            m_Photos++;
            var bytes = new List<byte>();
            frame.CopyRawImageDataIntoBuffer(bytes);
            bool posed = frame.hasLocationData
                && frame.TryGetCameraToWorldMatrix(out var c2w)
                && frame.TryGetProjectionMatrix(out var proj)
                && Sane(c2w);
            Matrix4x4 camToWorld = Matrix4x4.identity, projection = Matrix4x4.identity;
            if (posed) { frame.TryGetCameraToWorldMatrix(out camToWorld); frame.TryGetProjectionMatrix(out projection); }
            frame.Dispose();
            Read(bytes.ToArray(), m_Res.width, m_Res.height, posed, camToWorld, projection, m_HeadPos, m_HeadRot);
        }

        // The photo camera's pose must be near the head (OpenXR builds can report it in another space).
        bool Sane(Matrix4x4 c2w)
        {
            var pos = (Vector3)c2w.GetColumn(3);
            var fwd = -(Vector3)c2w.GetColumn(2);
            return Vector3.Distance(pos, m_HeadPos) < 0.3f && Vector3.Angle(fwd, m_HeadRot * Vector3.forward) < 25f;
        }

        async void Read(byte[] bytes, int w, int h, bool posed, Matrix4x4 c2w, Matrix4x4 proj, Vector3 headPos, Quaternion headRot)
        {
            try
            {
                if (m_Ocr == null)
                    m_Ocr = OcrEngine.TryCreateFromLanguage(new Windows.Globalization.Language("en-US")) ?? OcrEngine.TryCreateFromUserProfileLanguages();
                if (m_Ocr == null) { Note = "글자 인식(OCR)을 쓸 수 없어요"; return; }
                // OCR takes at most OcrEngine.MaxImageDimension (2600) px a side: the middle of the photo.
                int max = (int)OcrEngine.MaxImageDimension;
                int cw = Math.Min(w, Math.Min(max, k_CropW)), ch = Math.Min(h, Math.Min(max, k_CropH)), cx = (w - cw) / 2, cy = (h - ch) / 2;
                // The raw image may come bottom-up: try both ways until one reads text, then keep that way.
                OcrResult ocr = null; bool flipped = false;
                for (int pass = 0; pass < 2; pass++)
                {
                    bool flip = m_Flip == 1 || (m_Flip < 0 && pass == 1);
                    if (pass == 1 && m_Flip >= 0) break;
                    var crop = Crop(bytes, w, h, cx, cy, cw, ch, flip);
                    var bmp = SoftwareBitmap.CreateCopyFromBuffer(crop.AsBuffer(), BitmapPixelFormat.Bgra8, cw, ch);
                    ocr = await m_Ocr.RecognizeAsync(bmp);
                    bmp.Dispose();
                    flipped = flip;
                    if (ocr.Lines.Count >= 2) { if (m_Flip < 0) { m_Flip = flip ? 1 : 0; Debug.Log("DoorTag: photo rows " + (flip ? "bottom-up" : "top-down")); } break; }
                }

                // The tag (24K-039) first; the lock's print (Gateman / ASSA ABLOY) if the tag is too small to read.
                Windows.Foundation.Rect? box = null; string what = null;
                foreach (var line in ocr.Lines)
                {
                    var text = line.Text.Replace(" ", "").Replace('O', '0').Replace('o', '0').Replace('—', '-').Replace('–', '-');
                    if (!k_Tag.IsMatch(text)) continue;
                    box = Union(line); what = "관리번호";
                    break;
                }
                if (box == null)
                    foreach (var line in ocr.Lines)
                        if (k_Maker.IsMatch(line.Text.Replace(" ", ""))) { box = Union(line); what = "도어락 글씨"; break; }
                var all = ocr.Text ?? "";
                if (all.Length > 0) m_LastText = all.Length > 24 ? all.Substring(0, 24) + "…" : all;
                if (box == null)
                {
                    Note = "사진 " + m_Photos + "장 · 스티커 안 보임" + (all.Length > 0 ? " · 읽은 글자: " + m_LastText.Replace("\n", " ") : " · 글자 없음");
                    return;
                }

                var r = box.Value;
                double ry = r.Y + r.Height * 0.5;   // the crop is already turned upright
                float u = (float)(cx + r.X + r.Width * 0.5) / w, v = (float)(cy + ry) / h;
                Vector3 origin, dir;
                if (posed)
                {
                    var ndc = new Vector3(u * 2f - 1f, (1f - v) * 2f - 1f, 1f);
                    var camSpace = UnProject(proj, ndc);
                    origin = c2w.GetColumn(3);
                    dir = c2w.MultiplyVector(camSpace).normalized;
                }
                else
                {
                    // No usable camera pose: the photo camera sits on the head and looks the same way
                    // (about 64° x 38° field of view for 16:9).
                    float hx = Mathf.Tan(32.3f * Mathf.Deg2Rad), hy = Mathf.Tan(19.2f * Mathf.Deg2Rad);
                    origin = headPos;
                    dir = headRot * new Vector3((u * 2f - 1f) * hx, (1f - v * 2f) * hy, 1f).normalized;
                }
                Note = "스티커 보임 (" + what + ")";
                lock (m_Lock) { m_ResOrigin = origin; m_ResDir = dir; m_HasResult = true; }
            }
            catch (Exception e) { Note = "글자 인식 오류: " + e.Message; }
            finally { m_Busy = false; }
        }

        int m_Flip = -1;   // -1 unknown, 0 top-down rows, 1 bottom-up rows

        static byte[] Crop(byte[] src, int w, int h, int x0, int y0, int cw, int ch, bool flip)
        {
            var dst = new byte[cw * ch * 4];
            for (int y = 0; y < ch; y++)
            {
                int sy = flip ? (h - 1 - (y0 + y)) : (y0 + y);
                Buffer.BlockCopy(src, (sy * w + x0) * 4, dst, y * cw * 4, cw * 4);
            }
            return dst;
        }

        static Windows.Foundation.Rect Union(OcrLine line)
        {
            double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
            foreach (var word in line.Words)
            {
                var b = word.BoundingRect;
                x0 = Math.Min(x0, b.X); y0 = Math.Min(y0, b.Y);
                x1 = Math.Max(x1, b.X + b.Width); y1 = Math.Max(y1, b.Y + b.Height);
            }
            return new Windows.Foundation.Rect(x0, y0, x1 - x0, y1 - y0);
        }

        // Locatable camera: image point (projection space) to a camera-space direction.
        static Vector3 UnProject(Matrix4x4 proj, Vector3 to)
        {
            var from = Vector3.zero;
            var ax = proj.GetRow(0); var ay = proj.GetRow(1); var az = proj.GetRow(2);
            from.z = to.z / az.z;
            from.y = (to.y - from.z * ay.z) / ay.y;
            from.x = (to.x - from.z * ax.z) / ax.x;
            return from;
        }
#else
        void StopCamera() { Note = "꺼짐"; }
        void UpdateCamera() { if (Scanning) Note = "에디터: 카메라 없음 (T 키 = 보고 있는 문)"; }
#endif
    }
}
