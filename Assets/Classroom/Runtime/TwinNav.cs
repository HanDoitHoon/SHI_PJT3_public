// 길 안내 on the digital twin, with jun's route logic: where you stand is put on the twin's map, and
// the way is found by the evacuation guide's own route search (FloorPlan.RouteToExit, FlyingDragon)
// on that map. Nothing else of the guide runs: no plan drawing, panels, menus or QR.
//   - The map: FloorPlanData's 3F plan, as the twin has it (TwinMap.FixDoors: 301호's two doors;
//     TwinMap.Apply: walls where they were measured, once surveyed).
//   - Where you are, by itself: 301호 is measured to the centimetre (301.objects.json). As before,
//     the headset's spatial mesh is matched against its walls and desks (MeshScan + ScanMatch) while
//     you look around in 301호, and the fit is kept as a spatial anchor (RoomAnchor): from then on the
//     app knows where 301호 is on every start, and so where you are on the whole floor (301호's frame
//     is pinned to 301호 on the twin's map at true scale; its axes are the map's: x east, z north).
//   - Backup: stand on the 원점 facing 계단실-2 (north) and press [원점에서 맞추기] (then ② for the
//     direction); also kept as the anchor.
//   - Asking: "비상구 어디야" / "301호 가는 길" goes to the server, which only understands it and
//     answers with an `arrow` naming the place and no path; the path is found here, from where you
//     are, and kept up to date as you walk. An arrow with no place ("안내 꺼줘") stops it.
//   - Drawn as jun draws it: chevrons moving along the floor and a turn arrow low in view; gone on arrival.
//   - Floors (as jun's BuildingCalibration counts them): the storey you are on is 301호's floor plus
//     how many storey heights (3.6 m) your feet are above it, switched only past half a storey and a
//     margin so the stairs do not flicker. Every plan shares one map frame (FloorPlanData.MapBetween),
//     so another floor is the same frame lifted by whole storeys. A place on another floor ("4층
//     대강의장", "대강의장" when you are on 3F) is reached by the stairs: the arrows lead to the nearest
//     stair, you are told to go up or down, and the route goes on when you arrive on that floor.
using System.Collections;
using System.Collections.Generic;
using FlyingDragon;
using UnityEngine;

namespace HoloClassroom
{
    public class TwinNav : MonoBehaviour
    {
        public string floor = "3F";
        public float eyeHeight = 1.6f;
        public float arriveMeters = 1.2f;
        public float rerouteSec = 0.5f;

        public bool Aligned { get; private set; }
        /// <summary>Move the room by the walked trail on its own (off: it made the position worse in the field;
        /// "여기 복도야" still lines up when you say it).</summary>
        public bool walkFix = false;
        public string Note { get; private set; } = "원점에 서서 [원점에서 맞추기]";
        /// <summary>The plan of the storey you are on (3F where 301호 is, 4F after the stairs, ...).</summary>
        public FloorPlan Plan { get; private set; }
        FloorPlan home;                                    // 301호's floor: the room frame lives on it
        int level;                                         // the storey you are on (FloorPlan.Level)
        const float Spacing = 3.6f, SwitchMargin = 0.4f;   // jun's floor spacing and stair hysteresis
        FloorPlan goalPlan;                                // the target's floor (null: the one you are on)
        bool atStairs;                                     // at the stairs, waiting for the other floor

        // 301호's frame in the world (its model's frame: x east, z north, front wall at z = 0)
        Transform room;
        RoomAnchor anchor;
        MeshScan scan;
        Vector3 originWorld;       // where [원점에서 맞추기] was pressed (for ②)
        public bool Scanning { get; private set; }

        // 301.objects.json: 8.035 m wide (x -4.0175 .. 4.0175), 10.585 m deep (z 0 .. -10.585)
        const float RoomCentreZ = -5.2925f;
        const float MaxStretch = 0.15f, MinScore = 1.1f, MinMargin = 0.1f;
        string target;             // room name or "비상구"
        float nextRoute;
        ActionPresenter presenter;

        // drawing: jun's floor arrows and turn arrow (FloorGuide.UpdateArrows / UpdatePanel), as they are
        Transform line;                                   // parent of the floor arrows
        Transform panelArrow;                             // the chevron low in view, turned toward the route
        Material arrowMat;
        Material solidMat;                                 // the thick route chevrons (vertex-shaded, no texture)
        Mesh chevronMesh;
        readonly List<Transform> arrows = new List<Transform>();
        readonly List<MeshRenderer> arrowRenderers = new List<MeshRenderer>();
        MaterialPropertyBlock arrowProps;
        readonly List<Vector3> path = new List<Vector3>();
        readonly List<float> pathCum = new List<float>();
        float length;
        static readonly Color ArrowColor = new Color(0.2f, 1f, 0.45f, 0.9f);
        const float ArrowSpacing = 0.8f, ArrowSize = 0.4f, ArrowSpeed = 0.8f, ArrowRange = 12f;
        // HoloLens 2 shows little below the horizon: on the floor the arrows were out of view. They
        // float this far below the eyes instead, tilted up toward you so they are not seen edge-on.
        // HoloLens sees only ~15° above and below the eyes: arrows from 1.5 m ahead, a little under eye level
        const float ArrowDrop = 0.3f, ArrowTilt = 12f, ArrowStart = 1.5f;   // lying (12° raised toward you): standing ones read as a wall
        const float PanelDistance = 1.2f, PanelDrop = 0.15f, PanelFollow = 4f;

        static float Ppm => FloorPlanData.MapPixelsPerMeter;

        void OnDestroy() => OfflineChecklist.Updated -= ForgetSpots;
        void ForgetSpots() => spots = null;                // the server sent a newer checklist

        void Awake()
        {
            OfflineChecklist.Updated += ForgetSpots;
            presenter = GetComponent<ActionPresenter>();
            TwinMap.ApplyAll();                               // the twin's map (doors, measured walls)
            home = Plan = FloorPlanData.Find(floor);
            if (Plan == null) Note = floor + " 도면 없음";
            else level = Plan.Level;
            // named as the old classroom root, so the start position aligned and saved before (anchor
            // "room-Classroom" + its stretch, RoomAlign) is found again as it is
            room = new GameObject("Classroom").transform;
            LoadDoors();
            BuildMonitors();
            anchor = gameObject.AddComponent<RoomAnchor>();
            anchor.root = room;
            scan = gameObject.AddComponent<MeshScan>();
            gameObject.AddComponent<QrAlign>();              // position QR stickers (HCPOS|...) put 301호 right
        }

        // ------------------------------------------------------------ finding 301호 by itself
        IEnumerator Start()
        {
            if (Plan == null) yield break;
            // remoting connects some seconds after Play; then wait until the head is tracked
            float connect = Time.unscaledTime + 60f;
            while (!UnityEngine.XR.XRSettings.isDeviceActive && Time.unscaledTime < connect) yield return null;
            var cam = Camera.main;
            float until = Time.unscaledTime + 30f;
            while (Time.unscaledTime < until && (cam == null || cam.transform.localPosition == Vector3.zero))
            {
                yield return null;
                cam = Camera.main;
            }
            yield return new WaitForSeconds(0.5f);
            if (Aligned) yield break;
            bool restored = false;
            yield return anchor.Restore(ok => restored = ok);
            if (restored)
            {
                Aligned = true;
                Note = "위치: 지난번 맞춘 301호 기준";
                presenter?.Subtitle("지난번 위치로 맞췄어요", Color.white);
                yield break;
            }
            Locate();
        }

        /// Find 301호 from the spatial mesh (look around in 301호).
        public void Locate()
        {
            if (Scanning) return;
            if (!scan.Begin()) { Note = "공간 메쉬 없음: 원점에서 [원점에서 맞추기]"; return; }
            Aligned = false;                                  // found again from the scan
            StartCoroutine(ScanRun());
        }

        IEnumerator ScanRun()
        {
            Scanning = true;
            var model = Resources.Load<TextAsset>(TwinMap.ResourceDir + "/301.objects");
            if (model == null || !Samples(model.text, out var wall, out var desk))
            {
                Note = "301호 모델 없음: 원점에서 [원점에서 맞추기]";
                Scanning = false; scan.End(); yield break;
            }
            var centres = new List<Vector3>();
            var normals = new List<Vector3>();
            ScanMatch.Result? last = null;
            while (!Aligned)
            {
                Note = $"301호에서 벽과 책상을 천천히 둘러보세요 (스캔 {scan.Triangles / 1000}k)";
                yield return new WaitForSecondsRealtime(3f);
                scan.Snapshot(centres, normals);
                var c = centres.ToArray(); var n = normals.ToArray();
                var task = System.Threading.Tasks.Task.Run(() => ScanMatch.Fit(c, n, wall, desk, MaxStretch));
                while (!task.IsCompleted) yield return null;
                if (task.IsFaulted) { Debug.LogException(task.Exception); continue; }
                var r = task.Result;
                bool good = r.ok && r.score >= MinScore && r.score - r.runnerUp >= MinMargin;
                bool sure = good && r.score >= 1.25f && r.score - r.runnerUp >= 0.15f;
                bool same = sure || good && last.HasValue && Vector2.Distance(last.Value.position, r.position) < 0.25f &&
                            Mathf.Abs(Mathf.DeltaAngle(last.Value.yawDeg, r.yawDeg)) < 2f;
                last = good ? r : (ScanMatch.Result?)null;
                if (!same) continue;
                PlaceAt(new Vector3(r.position.x, r.floorY, r.position.y), Quaternion.Euler(0f, r.yawDeg, 0f));
                Note = $"위치: 301호 스캔으로 맞춤 (점수 {r.score:0.00})";
                presenter?.Subtitle("301호를 찾았어요. 이제 어디서든 길 안내가 돼요", Color.white);
            }
            Scanning = false;
            scan.End();
        }

        [System.Serializable] class Obj { public string id, type; public V3 position, size; public float rotationY; }
        [System.Serializable] class V3 { public float x, y, z; }
        [System.Serializable] class Objs { public List<Obj> objects; public Layout layout; }
        [System.Serializable] class Layout { public float[] aisles; public float seatOffsetZ; }

        // 301호's PCs: id -> where you stand to use it (room x, z: in front of the screen)
        Dictionary<string, Vector2> seats;
        float[] aisles = { 0f };
        readonly List<Rect> doorways = new List<Rect>();   // room x, z

        Dictionary<string, Vector2> Seats
        {
            get
            {
                if (seats != null) return seats;
                seats = new Dictionary<string, Vector2>();
                var model = Resources.Load<TextAsset>(TwinMap.ResourceDir + "/301.objects");
                if (model == null) return seats;
                var all = JsonUtility.FromJson<Objs>(model.text);
                float offset = all.layout != null && all.layout.seatOffsetZ != 0f ? all.layout.seatOffsetZ : -0.85f;
                if (all.layout != null && all.layout.aisles != null && all.layout.aisles.Length > 0) aisles = all.layout.aisles;
                foreach (var o in all.objects)
                {
                    if (o.type == "PC") seats[o.id] = new Vector2(o.position.x, o.position.z + offset);
                    if (o.type != "DOOR") continue;
                    bool turned = Mathf.Abs(Mathf.DeltaAngle(o.rotationY, 90f)) < 45f || Mathf.Abs(Mathf.DeltaAngle(o.rotationY, 270f)) < 45f;
                    float sx = turned ? o.size.z : o.size.x, sz = turned ? o.size.x : o.size.z;
                    var r = new Rect(o.position.x - sx / 2, o.position.z - sz / 2, sx, sz);
                    doorways.Add(r);
                }
                return seats;
            }
        }

        // "301-PC-005", "5번 PC", "PC 5", "5번 컴퓨터", "5번 자리" -> "301-PC-005"
        string PcId(string to)
        {
            string t = to.Trim();
            foreach (var id in Seats.Keys) if (string.Equals(id, t, System.StringComparison.OrdinalIgnoreCase)) return id;
            string u = t.ToUpperInvariant();
            if (!(u.Contains("PC") || u.Contains("피씨") || u.Contains("컴퓨터") || u.Contains("번") || u.Contains("자리"))) return null;
            u = u.Replace("301호", "").Replace("301-", "").Replace("301 ", "");
            var m = System.Text.RegularExpressions.Regex.Match(u, @"\d+");
            if (!m.Success) return null;
            string id2 = $"301-PC-{int.Parse(m.Value):000}";
            return Seats.ContainsKey(id2) ? id2 : null;
        }

        static bool InRoom(Vector3 local) => Mathf.Abs(local.x) < 4.0f && local.z < -0.05f && local.z > -10.55f;

        // the classroom walk: straight from where you are (desks and other furniture ignored: you
        // see them and walk around them yourself). Room x, z.
        const float RoomDepth = 10.585f;

        List<Vector2> AislePath(Vector2 from, Vector2 to) =>
            (to - from).magnitude > 0.05f ? new List<Vector2> { from, to } : new List<Vector2> { from };

        // just inside the doorway nearest p (room x, z), or p itself
        Vector2 InsideDoor(Vector2 p, out Vector2 doorway)
        {
            doorway = p;
            _ = Seats;
            if (doorways.Count == 0) return p;
            var best = doorways[0];
            foreach (var d in doorways) if ((d.center - p).sqrMagnitude < (best.center - p).sqrMagnitude) best = d;
            doorway = best.center;
            var c = best.center;
            return best.width < best.height ? new Vector2(c.x - Mathf.Sign(c.x) * 0.4f, c.y)          // in a side wall
                                            : new Vector2(c.x, c.y - Mathf.Sign(c.y - (-RoomDepth / 2)) * 0.4f);
        }

        Vector2 RoomXZ(Vector2 map) { var l = MapToRoom(map); return new Vector2(l.x, l.z); }
        Vector2 MapOf(Vector2 roomXZ) => RoomToMap(new Vector3(roomXZ.x, 0f, roomXZ.y));

        // sample points (room x, z, 10 cm apart) along 301호's walls and over its desks, for ScanMatch
        static bool Samples(string json, out Vector2[] wall, out Vector2[] desk)
        {
            var w = new List<Vector2>(); var d = new List<Vector2>();
            foreach (var o in JsonUtility.FromJson<Objs>(json).objects)
            {
                bool isWall = o.type == "WALL", isDesk = o.type == "DESK";
                if (!isWall && !isDesk) continue;
                bool turned = Mathf.Abs(Mathf.DeltaAngle(o.rotationY, 90f)) < 45f || Mathf.Abs(Mathf.DeltaAngle(o.rotationY, 270f)) < 45f;
                float sx = turned ? o.size.z : o.size.x, sz = turned ? o.size.x : o.size.z;
                var lo = new Vector2(o.position.x - sx / 2, o.position.z - sz / 2);
                var hi = new Vector2(o.position.x + sx / 2, o.position.z + sz / 2);
                float step = ScanMatch.Cell;
                if (isWall)
                {
                    bool alongX = hi.x - lo.x > hi.y - lo.y;
                    float len = alongX ? hi.x - lo.x : hi.y - lo.y;
                    for (float a = 0; a <= len + 1e-4f; a += step)
                        w.Add(alongX ? new Vector2(lo.x + a, (lo.y + hi.y) * 0.5f) : new Vector2((lo.x + hi.x) * 0.5f, lo.y + a));
                }
                else
                    for (float x = lo.x; x <= hi.x + 1e-4f; x += step)
                        for (float z = lo.y; z <= hi.y + 1e-4f; z += step)
                            d.Add(new Vector2(x, z));
            }
            wall = w.ToArray(); desk = d.ToArray();
            return wall.Length > 20 && desk.Length > 20;
        }

        // ------------------------------------------------------------ map px <-> world
        // map px: x right (east on the signs), y down. 301호's frame is pinned at its middle to the
        // middle of 301호 on the map, at true scale (1 m = Ppm px).
        Vector2 RoomMid
        {
            get
            {
                Vector2 a = home.SketchToMap(new Vector2(225f, 580f)), b = home.SketchToMap(new Vector2(375f, 785f));
                return (a + b) * 0.5f;
            }
        }

        Vector3 MapToRoom(Vector2 map)
        {
            var d = (map - RoomMid) / Ppm;
            return new Vector3(d.x, 0f, RoomCentreZ - d.y);
        }

        Vector2 RoomToMap(Vector3 local) => RoomMid + new Vector2(local.x, -(local.z - RoomCentreZ)) * Ppm;

        Vector3 ToWorld(Vector2 map, float height = 0f) =>
            room.TransformPoint(MapToRoom(FloorPlanData.MapBetween(Plan, home, map))) + Vector3.up * (height + (level - home.Level) * Spacing);

        Vector2 ToMap(Vector3 world) => FloorPlanData.MapBetween(home, Plan, RoomToMap(room.InverseTransformPoint(world)));

        // ------------------------------------------------------------ which storey you are on
        static string FloorWord(FloorPlan p) => p.Name.EndsWith("F") ? p.Name.Substring(0, p.Name.Length - 1) + "층" : p.Name;

        void UpdateLevel()
        {
            var cam = Camera.main;
            if (home == null || cam == null) return;
            float feet = cam.transform.position.y - eyeHeight, baseY = room.position.y;    // room: 301호's floor
            if (Mathf.Abs(feet - (baseY + (level - home.Level) * Spacing)) <= Spacing * 0.5f + SwitchMargin) return;
            int n = home.Level + Mathf.RoundToInt((feet - baseY) / Spacing);
            var p = FloorPlanData.FindLevel(n);
            if (p == null || n == level) return;
            level = n;
            Plan = p;
            atStairs = false;
            nextRoute = 0f;
            presenter?.Subtitle(FloorWord(p) + "이에요", Color.white);
            if (target != null && goalPlan == p && target == FloorWord(p))   // the floor itself was the goal
            {
                presenter?.Subtitle(target + "에 도착했어요", Color.white);
                Stop();
            }
        }

        // "4층 대강의장" -> 4F; a room only another floor has ("대강의장" on 3F) -> that floor; else null
        static readonly System.Text.RegularExpressions.Regex FloorRe = new System.Text.RegularExpressions.Regex(@"(\d)\s*층\s*");
        static string NoFloor(string to) => FloorRe.Replace(to, "").Trim();

        FloorPlan FloorOf(string to)
        {
            var m = FloorRe.Match(to);
            if (m.Success) { var f = FloorPlanData.Find(m.Groups[1].Value + "F"); if (f != null) return f; }
            string t = NoFloor(to);
            if (PcId(t) != null || SpotAt(t, out _)) return home;
            if (IsExit(t) || IsCorridor(t) || Restrooms(t, Plan).Count > 0 || EntryOn(Plan, t) >= 0) return null;
            foreach (var p in FloorPlanData.All) if (p != Plan && p.Nodes != null && EntryOn(p, t) >= 0) return p;
            return null;
        }

        /// <summary>Where you stand on the twin's map (map px), when lined up.</summary>
        // ------------------------------------------------------------ checklist spots (교탁, 창가, 앞문)
        [System.Serializable] class SpotDef { public string name; public float x, z, r; }
        [System.Serializable] class SpotsDef { public SpotDef[] spots; }
        SpotDef[] spots;
        SpotDef[] Spots
        {
            get
            {
                if (spots != null) return spots;
                var text = OfflineChecklist.LoadText();                              // spots: 301호 room x, z (m)
                spots = (text != null ? JsonUtility.FromJson<SpotsDef>(text)?.spots : null) ?? new SpotDef[0];
                return spots;
            }
        }

        bool SpotAt(string name, out Vector2 xz)
        {
            xz = default;
            if (string.IsNullOrWhiteSpace(name)) return false;
            foreach (var s in Spots)
                if (Norm(s.name) == Norm(name)) { xz = new Vector2(s.x, s.z); return true; }
            return false;
        }

        /// <summary>The room you are in on the plan ("302호"); null in a corridor or when not lined up.</summary>
        public string RoomHere()
        {
            if (!Aligned || Plan == null || !Here(out var map)) return null;
            int r = Plan.RoomAt(map);
            if (r < 0) return null;
            string n = Plan.Rooms[r].Name;
            return n.StartsWith("복도") ? null : n;
        }

        /// <summary>Where you are, by the name the checklists' "room" uses: "301호", "307호" (the 3F plan's
        /// 휴게실 · 강사대기실), "3층 복도"; null when not lined up or outside every area.</summary>
        public string PlaceHere()
        {
            if (!Aligned || Plan == null || !Here(out var map)) return null;
            if (Plan == home && Camera.main != null)
            {
                // On 3F the measured twin decides, not the evacuation sign: the sign draws 301호 10.4 m
                // wide (the room is 8.0 m), so the first 1.2 m of the corridor outside its doors was
                // "301호" and walking out never switched to the corridor's checklist.
                var l = room.InverseTransformPoint(Camera.main.transform.position);
                string twin = TwinPlace(l);
                if (twin != null) return twin;
                if (Mathf.Abs(l.x) < 4.6f && l.z < 0.6f && l.z > -11.2f) return null;   // in the doorway: the last place stays
            }
            int r = Plan.RoomAt(map);
            if (r < 0) return null;
            string n = Plan.Rooms[r].Name;
            if (n.StartsWith("복도"))
                return Plan.Name.EndsWith("F") ? $"{Plan.Name.Substring(0, Plan.Name.Length - 1)}층 복도" : "복도";
            if (Plan.Name == "3F" && Norm(n) == Norm("휴게실 · 강사대기실")) return "307호";
            return n;
        }

        // The 3F zones as measured (Data/Rooms/3F.floor.json, in 301호's frame): 301호 x ±4.02, z 0 .. -10.59;
        // 3층 복도 (HALL3) x -6.72 .. -4.22, z -11 .. 3.2; 307호 x -16.72 .. -6.92, z -11 .. 3.0. A 0.3 m band
        // at each wall belongs to neither, so standing in a doorway does not flip the place back and forth.
        static string TwinPlace(Vector3 l)
        {
            if (InRoom(l)) return "301호";
            if (l.x < -4.3f && l.x > -6.6f && l.z < 3.2f && l.z > -11f) return "3층 복도";
            if (l.x < -7.2f && l.x > -16.7f && l.z < 3f && l.z > -11f) return "307호";
            return null;
        }

        // ------------------------------------------------------------ 301호 · 3층 복도 · 307호 on the measured twin
        // The sign draws 301호's door in its north wall; the measured doors are in its west wall onto the
        // corridor (front z -2.6, back z -9.2), and 307호's door faces the back one. Routes between these
        // three went to the sign's door and then cut straight through 301호's front wall. Between them the
        // way is made here from the measured doors instead (301호's frame, x, z).
        const float HallX = -5.47f;                                         // the corridor's middle line
        struct TwinDoor { public Vector2 inside, doorway, hall; }
        static readonly TwinDoor[] Doors301 =
        {
            // 12/21 on site: both doors are 50 cm further to the front than first measured (-3.1, -9.7)
            new TwinDoor { inside = new Vector2(-3.6f, -2.6f), doorway = new Vector2(-4.12f, -2.6f), hall = new Vector2(HallX, -2.6f) },
            new TwinDoor { inside = new Vector2(-3.6f, -9.2f), doorway = new Vector2(-4.12f, -9.2f), hall = new Vector2(HallX, -9.2f) },
        };
        // [여기가 앞문] / [여기가 뒷문] (길 menu): where you stand becomes that door of 301호 (only z: the doors are in its west
        // wall). Kept on the device, so a door marked once stays marked.
        static TwinDoor Door301At(float z) =>
            new TwinDoor { inside = new Vector2(-3.6f, z), doorway = new Vector2(-4.12f, z), hall = new Vector2(HallX, z) };

        static void LoadDoors()
        {
            for (int i = 0; i < Doors301.Length; i++)
                if (PlayerPrefs.HasKey("door301_" + i)) Doors301[i] = Door301At(PlayerPrefs.GetFloat("door301_" + i));
        }

        public void SetDoor(string which)
        {
            if (!Aligned || Plan != home)
            {
                presenter?.Subtitle("먼저 위치를 맞춘 뒤에 문 앞에서 말해 주세요", UiColors.Amber);
                return;
            }
            var cam = Camera.main;
            if (cam == null) return;
            var l = room.InverseTransformPoint(cam.transform.position);
            int i = which == "뒷문" ? 1 : 0;
            Doors301[i] = Door301At(l.z);
            PlayerPrefs.SetFloat("door301_" + i, l.z);
            PlayerPrefs.Save();
            Debug.Log($"[TwinNav] 301호 {which} at z {l.z:0.00}");
            if (!string.IsNullOrEmpty(target)) nextRoute = 0f;              // the route on screen takes the new door
            presenter?.Subtitle($"301호 {(i == 0 ? "앞문" : "뒷문")}을 여기로 저장했어요", Color.white);
        }

        static readonly TwinDoor[] Doors307 =
        {
            new TwinDoor { inside = new Vector2(-7.3f, -9.7f), doorway = new Vector2(-6.82f, -9.7f), hall = new Vector2(HallX, -9.7f) },
        };

        // which measured zone a point is in, with no gap at the walls (for routing): 0 = 301호, 1 = 복도, 2 = 307호
        static int TwinZone(Vector2 p)
        {
            if (p.y < -11.2f || p.y > 3.3f) return -1;
            if (p.x > -4.17f) return p.x < 4.1f && p.y < 0.1f && p.y > -10.65f ? 0 : -1;
            if (p.x > -6.82f) return 1;
            return p.x > -16.8f && p.y < 3.1f ? 2 : -1;
        }

        bool TwinTarget(out Vector2 q, out int zone)
        {
            q = default; zone = -1;
            var pc = PcId(target);
            if (pc != null) { q = Seats[pc]; zone = 0; return true; }
            if (SpotAt(target, out q)) { zone = 0; return true; }
            string t = Norm(target);
            if (t == Norm("301호")) { q = new Vector2(0f, RoomCentreZ); zone = 0; return true; }
            if (t == Norm("307호") || t == Norm("휴게실 · 강사대기실")) { q = new Vector2(-11.82f, -6f); zone = 2; return true; }
            if (IsCorridor(target)) { zone = 1; return true; }               // q: the nearest corridor point
            return false;
        }

        bool TwinRoute(Vector2 hereMap, out List<Vector2> way)
        {
            way = null;
            var l = MapToRoom(hereMap);
            var p = new Vector2(l.x, l.z);
            int zp = TwinZone(p);
            if (zp < 0 || !TwinTarget(out var q, out int zq)) return false;
            if (zq == 1 && zp == 1) { presenter?.Subtitle("이미 복도에 있어요", Color.white); return true; }
            List<Vector2> best = null; float bestLen = float.MaxValue;
            if (zp == zq) best = new List<Vector2> { p, q };
            else
            {
                // out of where you are by one of its doors, along the corridor, in by one of the target's doors
                var outs = zp == 0 ? Doors301 : zp == 2 ? Doors307 : new TwinDoor[] { default };
                var ins = zq == 0 ? Doors301 : zq == 2 ? Doors307 : new TwinDoor[] { default };
                foreach (var a in outs)
                    foreach (var b in ins)
                    {
                        var w = new List<Vector2> { p };
                        if (zp != 1) w.AddRange(new[] { a.inside, a.doorway, a.hall });
                        if (zq != 1) w.AddRange(new[] { b.hall, b.doorway, b.inside, q });   // (to the corridor: ends at the door's corridor point)
                        float len = 0f;
                        for (int i = 1; i < w.Count; i++) len += (w[i] - w[i - 1]).magnitude;
                        if (len < bestLen) { bestLen = len; best = w; }
                    }
            }
            // drop repeated points (both doors on the same corridor spot)
            for (int i = best.Count - 1; i > 0; i--) if ((best[i] - best[i - 1]).sqrMagnitude < 1e-4f) best.RemoveAt(i);
            way = best.ConvertAll(MapOf);
            return true;
        }

        // ------------------------------------------------------------ 걸어온 길로 보정 (the walked trail)
        // The room was lined up once (원점 / QR); after that the glasses drift, or the lining-up was off.
        // The trail you walked says where you really are: nobody walks through a wall or stands outside
        // the building. Every few seconds the last ~30 m of the trail is tried at shifts of up to 5 m and
        // turns of up to 4°: the one that puts it all in 301호 / 3층 복도 / 307호 and through their real
        // doors (not through walls) wins, and the room is moved there when it beats the present one clearly.
        const float TrailStep = 0.25f, TrailMin = 8f, MatchEvery = 2f, MatchRange = 5f;
        static readonly float[] MatchTurns = { -4f, 0f, 4f };
        readonly List<Vector3> trail = new List<Vector3>();           // world, one point per TrailStep walked
        float trailLen, matchedLen, matchAt, savedAt = -100f;

        void Walk()
        {
            var cam = Camera.main;
            if (cam == null) return;
            var w = cam.transform.position; w.y = room.position.y;
            if (trail.Count == 0 || (w - trail[trail.Count - 1]).sqrMagnitude >= TrailStep * TrailStep)
            {
                if (trail.Count > 0) trailLen += (w - trail[trail.Count - 1]).magnitude;
                trail.Add(w);
                if (trail.Count > 120) trail.RemoveAt(0);
            }
            if (Time.time - matchAt < MatchEvery || trailLen < TrailMin || trailLen - matchedLen < 1f) return;
            matchAt = Time.time; matchedLen = trailLen;
            Match();
        }

        // 301호's desks on a 10 cm grid (nobody's head is over a desk), from 301.objects.json
        const float DeskCell = 0.1f, DeskShrink = 0.15f;
        static bool[,] deskGrid;
        static void AddDesk(V3 pos, V3 size, float rotY)
        {
            if (deskGrid == null) deskGrid = new bool[Mathf.CeilToInt(8.2f / DeskCell), Mathf.CeilToInt(10.8f / DeskCell)];
            bool turned = Mathf.Abs(Mathf.DeltaAngle(rotY, 90f)) < 45f || Mathf.Abs(Mathf.DeltaAngle(rotY, 270f)) < 45f;
            float hx = (turned ? size.z : size.x) / 2 - DeskShrink, hz = (turned ? size.x : size.z) / 2 - DeskShrink;
            for (float x = pos.x - hx; x <= pos.x + hx; x += DeskCell / 2)
                for (float z = pos.z - hz; z <= pos.z + hz; z += DeskCell / 2)
                {
                    int i = Mathf.FloorToInt((x + 4.1f) / DeskCell), k = Mathf.FloorToInt(-z / DeskCell);
                    if (i >= 0 && k >= 0 && i < deskGrid.GetLength(0) && k < deskGrid.GetLength(1)) deskGrid[i, k] = true;
                }
        }
        static bool InDesk(Vector2 p)
        {
            if (deskGrid == null) return false;
            int i = Mathf.FloorToInt((p.x + 4.1f) / DeskCell), k = Mathf.FloorToInt(-p.y / DeskCell);
            return i >= 0 && k >= 0 && i < deskGrid.GetLength(0) && k < deskGrid.GetLength(1) && deskGrid[i, k];
        }

        // how badly a trail (room x, z) breaks the building: a point outside it or over a desk 1; in the
        // corridor, off its middle (people walk down the middle of a 2.5 m corridor); a step into another
        // room by how far from its real door, or 4 through a wall
        static float TrailCost(Vector2[] t)
        {
            float cost = 0f;
            int zp = -1;
            for (int i = 0; i < t.Length; i++)
            {
                int z = TwinZone(t[i]);
                if (z < 0) cost += 1f;
                else if (z == 0 && InDesk(t[i])) cost += 1f;
                else if (z == 1) cost += Mathf.Max(0f, Mathf.Abs(t[i].x - HallX) - 0.6f) * 0.5f;
                if (i > 0 && z >= 0 && zp >= 0 && z != zp)
                {
                    float at = (t[i].y + t[i - 1].y) * 0.5f;
                    float off = zp + z == 1 ? Mathf.Min(Mathf.Abs(at - Doors301[0].doorway.y), Mathf.Abs(at - Doors301[1].doorway.y))    // 301호 앞문 / 뒷문
                              : zp + z == 3 ? Mathf.Abs(at + 9.7f) : 9f;                               // 307호 문
                    cost += off < 1.5f ? off * 2f : 4f;
                }
                zp = z;
            }
            return cost;
        }

        // the trail in the room frame (x, z), oldest first; the last point is where you stand
        Vector2[] TrailLocal()
        {
            var cam = Camera.main;
            var pts = new List<Vector3>(trail);
            if (cam != null) { var w = cam.transform.position; w.y = room.position.y; pts.Add(w); }
            var local = new Vector2[pts.Count];
            for (int i = 0; i < pts.Count; i++) { var l = room.InverseTransformPoint(pts[i]); local[i] = new Vector2(l.x, l.z); }
            return local;
        }

        // Try the trail shifted (dx, dz) within `range` and turned about where you stand; the cost of each
        // (TrailCost + a little per metre / degree, so of two that fit as well the smaller fix wins).
        // mustBe >= 0: only shifts that put where you stand in that zone (0 301호, 1 복도, 2 307호).
        // Coarse 0.5 m first, then 0.25 m around the best. tried: every coarse candidate (dx, dz, turn, cost).
        static float FitTrail(Vector2[] local, float range, int mustBe, out Vector2 bestD, out float bestTurn, List<Vector4> tried)
        {
            int n = local.Length;
            var pivot = local[n - 1];
            var cand = new Vector2[n];
            float best = float.MaxValue; bestD = Vector2.zero; bestTurn = 0f;
            float Try(float dx, float dz, float turn, Quaternion r)
            {
                for (int i = 0; i < n; i++)
                {
                    var v = r * new Vector3(local[i].x - pivot.x, 0f, local[i].y - pivot.y);
                    cand[i] = new Vector2(v.x + pivot.x + dx, v.z + pivot.y + dz);
                }
                if (mustBe >= 0)
                {
                    var me = cand[n - 1];
                    if (TwinZone(me) != mustBe || (mustBe == 1 && Mathf.Abs(me.x - HallX) > 0.9f) || (mustBe == 0 && InDesk(me)))
                        return float.MaxValue;
                }
                return TrailCost(cand) + 0.3f * Mathf.Sqrt(dx * dx + dz * dz) + 0.05f * Mathf.Abs(turn);
            }
            foreach (float turn in MatchTurns)
            {
                var r = Quaternion.Euler(0f, -turn, 0f);                     // what turning the room by `turn` does to local points
                for (float dx = -range; dx <= range + 1e-3f; dx += 0.5f)
                    for (float dz = -range; dz <= range + 1e-3f; dz += 0.5f)
                    {
                        float c = Try(dx, dz, turn, r);
                        tried?.Add(new Vector4(dx, dz, turn, c));
                        if (c < best) { best = c; bestD = new Vector2(dx, dz); bestTurn = turn; }
                    }
            }
            if (best == float.MaxValue) return best;
            var coarse = bestD; var rb = Quaternion.Euler(0f, -bestTurn, 0f);
            for (float dx = coarse.x - 0.25f; dx <= coarse.x + 0.26f; dx += 0.25f)
                for (float dz = coarse.y - 0.25f; dz <= coarse.y + 0.26f; dz += 0.25f)
                {
                    float c = Try(dx, dz, bestTurn, rb);
                    if (c < best) { best = c; bestD = new Vector2(dx, dz); }
                }
            return best;
        }

        // move the room by that fix (turn about where you stand, then shift)
        void ApplyFix(Vector2 d, float turn)
        {
            var cam = Camera.main;
            var pivot = cam != null ? cam.transform.position : room.position; pivot.y = room.position.y;
            room.RotateAround(pivot, Vector3.up, turn);
            room.position -= room.rotation * new Vector3(d.x, 0f, d.y);
            nextRoute = 0.01f;                                               // route again from the fixed spot
            if (Time.time - savedAt > 10f) { savedAt = Time.time; anchor.Forget(); StartCoroutine(anchor.Save()); }
        }

        void Match()
        {
            var local = TrailLocal();
            int n = local.Length;
            float now = TrailCost(local);
            if (now == 0f) return;                                           // already fits
            var tried = new List<Vector4>();
            float best = FitTrail(local, MatchRange, -1, out var bestD, out float bestTurn, tried);
            if (now - best < 3f || best > n * 0.1f + 2f) return;              // not clearly better, or nothing fits
            // only when that place is the one place it fits: a short trail fits at several (left as it is)
            float rival = float.MaxValue;
            foreach (var c in tried)
                if (new Vector2(c.x - bestD.x, c.y - bestD.y).magnitude > 1.2f && c.w < rival) rival = c.w;
            if (rival - best < 1.5f) return;
            ApplyFix(bestD, bestTurn);
            Note = $"위치: 걸어온 길로 보정 ({bestD.magnitude:0.0} m, {bestTurn:0}°)";
            Debug.Log("[TwinNav] " + Note + $" cost {now:0} -> {best:0.0}");
            if (bestD.magnitude > 0.5f || Mathf.Abs(bestTurn) > 2f)
                presenter?.Subtitle($"걸어온 길로 위치를 보정했어요 · 지금 {PlaceHere() ?? "?"}", Color.white);
        }

        /// <summary>"여기 복도야": you say where you are; the room is moved (up to 7 m) the least it takes
        /// to put you there, the walked trail still fitting the building.</summary>
        public void HereIs(string place)
        {
            string p = Norm(place ?? "");
            int zone = p.Contains("307") ? 2 : p.Contains("301") ? 0 : p.Contains(Norm("복도")) ? 1 : -1;
            string name = zone == 2 ? "307호" : zone == 0 ? "301호" : "3층 복도";
            if (zone < 0) { presenter?.Subtitle("301호, 복도, 307호 중에 말해 주세요", Color.white); return; }
            if (!Aligned || Plan != home) { presenter?.Subtitle("먼저 위치 QR이나 [원점에서 맞추기]로 맞춰 주세요", UiColors.Amber); return; }
            var local = TrailLocal();
            var me = local[local.Length - 1];
            if (TwinZone(me) == zone && (zone != 1 || Mathf.Abs(me.x - HallX) < 0.9f))
            {
                presenter?.Subtitle($"이미 {name}로 알고 있어요", Color.white);
                return;
            }
            float best = FitTrail(local, 7f, zone, out var d, out float turn, null);
            if (best == float.MaxValue) { presenter?.Subtitle($"{name}로 맞출 수가 없어요 · 위치 QR을 봐 주세요", UiColors.Amber); return; }
            ApplyFix(d, turn);
            Note = $"위치: 말로 맞춤 ({name}, {d.magnitude:0.0} m)";
            Debug.Log("[TwinNav] " + Note);
            presenter?.Subtitle($"{name}로 위치를 맞췄어요 ({d.magnitude:0.0} m 옮김)", Color.white);
        }

        /// <summary>"내 위치 어디야": the place you are in and what you stand nearest to, for a card.
        /// False when not lined up (then nobody knows where you are).</summary>
        public bool Where(out string place, out string[] lines)
        {
            place = null; lines = null;
            if (!Aligned || Plan == null || !Here(out var map)) return false;
            place = PlaceHere();
            if (place == null)
            {
                int r = Plan.RoomAt(map);
                place = r < 0 ? $"{Plan.Name} 도면 밖"
                      : Plan == home && Plan.Rooms[r].Name == "301호" ? "301호 문 앞"     // the doorway band
                      : Plan.Rooms[r].Name;
            }
            var list = new List<string> { $"장소: {place} ({Plan.Name})" };
            if (Plan == home && Camera.main != null)
            {
                var l = room.InverseTransformPoint(Camera.main.transform.position);
                var p = new Vector2(l.x, l.z);
                string near = null; float bd = float.MaxValue;
                foreach (var kv in Seats)                                     // PCs (where you stand to use them)
                {
                    float d = (kv.Value - p).magnitude;
                    if (d < bd) { bd = d; near = $"{int.Parse(kv.Key.Substring(kv.Key.LastIndexOf('-') + 1))}번 PC"; }
                }
                foreach (var s in Spots)                                      // 교탁, 창가, 앞문 ...
                {
                    float d = (new Vector2(s.x, s.z) - p).magnitude;
                    if (d < bd) { bd = d; near = s.name; }
                }
                foreach (var d0 in doorways)                                  // 301호's doors
                {
                    float d = (d0.center - p).magnitude;
                    if (d < bd) { bd = d; near = d0.center.y > RoomCentreZ ? "301호 앞문" : "301호 뒷문"; }
                }
                if (near != null) list.Add($"가까운 곳: {near} ({bd:0.0}m)");
            }
            list.Add($"도면 좌표: {map.x:0}, {map.y:0}");
            lines = list.ToArray();
            return true;
        }

        /// <summary>The checklist spot you stand at in 301호 ("교탁"), or null.</summary>
        public string SpotHere()
        {
            if (!Aligned || Plan != home || !Here(out var map)) return null;
            var local = MapToRoom(map);
            if (!InRoom(local)) return null;
            var p = new Vector2(local.x, local.z);
            SpotDef best = null;
            float bd = float.MaxValue;
            foreach (var s in Spots)
            {
                float d = (new Vector2(s.x, s.z) - p).magnitude;
                if (d <= s.r && d < bd) { bd = d; best = s; }
            }
            return best?.name;
        }

        /// Where you are on the current plan (map px) and which way you face (degrees, 0 = map up,
        /// clockwise): for the live dot on the dashboard and in Unity's floor window.
        public bool Pose(out Vector2 map, out float heading)
        {
            heading = 0f;
            if (!Here(out map)) return false;
            var cam = Camera.main.transform;
            var fwd = Vector3.ProjectOnPlane(cam.forward, Vector3.up);
            if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.ProjectOnPlane(cam.up, Vector3.up);
            var d = ToMap(cam.position + fwd.normalized) - map;            // map y grows downward
            if (d.sqrMagnitude > 1e-6f) heading = Mathf.Atan2(d.x, -d.y) * Mathf.Rad2Deg;
            return true;
        }

        public bool Here(out Vector2 map)
        {
            map = default;
            var cam = Camera.main;
            if (!Aligned || cam == null) return false;
            map = ToMap(cam.transform.position);
            return true;
        }

        // ------------------------------------------------------------ lining up
        public void AlignOrigin()
        {
            var cam = Camera.main;
            if (home == null || cam == null) return;
            var head = cam.transform;
            originWorld = new Vector3(head.position.x, head.position.y - eyeHeight, head.position.z);
            Place(head.eulerAngles.y - home.StartHeading);
            Note = "원점 맞춤 √ · ②(" + home.MarkBNote + ")에서 [②에서 방향 맞추기]";
            presenter?.Subtitle("원점에 맞췄어요", Color.white);
        }

        public void AlignMark2()
        {
            var cam = Camera.main;
            if (home == null || cam == null) return;
            if (originWorld == Vector3.zero) { presenter?.Subtitle("원점에서 먼저 맞춰 주세요", Color.white); return; }
            var w = cam.transform.position - originWorld;
            var m = (home.MarkB - home.StartPosition) / Ppm;              // map: y down
            if (new Vector2(w.x, w.z).magnitude < 3f) { presenter?.Subtitle("②가 원점에서 너무 가까워요", Color.white); return; }
            Place(Mathf.Atan2(w.x, w.z) * Mathf.Rad2Deg - Mathf.Atan2(m.x, -m.y) * Mathf.Rad2Deg);
            Note = "원점 · ② 맞춤 √";
            presenter?.Subtitle("방향을 맞췄어요", Color.white);
        }

        // 301호's frame such that the 원점 on the map lands on originWorld, north at world yaw `yaw`
        void Place(float yaw)
        {
            StopScan();
            var rot = Quaternion.Euler(0f, yaw, 0f);
            PlaceAt(originWorld - rot * (MapToRoom(home.StartPosition) + PlaceShift), rot);   // the 원점 is on 301호's floor
        }

        void StopScan()
        {
            if (Scanning) { StopAllCoroutines(); Scanning = false; scan.End(); }
        }

        // 301호's frame here (true metres), on its floor; kept on the device (anchor) for next time
        // measured in the field (12/21): every lining-up put you 50 cm left of where you stood (facing the
        // front of 301호, x east): your position is moved that much east, i.e. the room 50 cm west
        static readonly Vector3 PlaceShift = new Vector3(0.5f, 0f, 0f);

        void PlaceAt(Vector3 pos, Quaternion rot)
        {
            anchor.Forget();
            room.localScale = Vector3.one;
            room.SetPositionAndRotation(pos, rot);
            Plan = home;
            level = home.Level;
            Aligned = true;
            trail.Clear(); trailLen = matchedLen = 0f;      // a new lining-up: the old trail was in the old frame
            nextRoute = 0f;
            StartCoroutine(anchor.Save());
        }

        // ------------------------------------------------------------ a position QR in view (QrAlign)
        /// <summary>A point given in a position QR's own frame, in 301호's frame: "R301" (room metres x, z)
        /// or this building's floor plan the room is on ("3F": map px). False for another floor.</summary>
        /// (A map heading, 0 = up and clockwise, is already the room yaw: 0 = +z.)
        public bool MarkToRoom(string frame, Vector2 at, out Vector3 local)
        {
            local = default;
            if (home == null) return false;
            if (frame == "R301") { local = new Vector3(at.x, 0f, at.y); return true; }
            if (frame != home.Name) return false;
            local = MapToRoom(at);
            local.y = 0f;
            return true;
        }

        /// <summary>Put 301호 where a position QR says: the code (centre, facing out of its wall) is seen at
        /// worldPos facing worldNormal, and should be at `local` facing yaw `face` in the room frame.
        /// moved / turned: how far the room was off (m, deg), -1 when it was not placed before.
        /// False (nothing changed) when it is off by less than minMove and minTurn.</summary>
        public bool PlaceFromMark(Vector3 worldPos, Vector3 worldNormal, Vector3 local, float face, out float moved, out float turned,
                                  float minMove = 0f, float minTurn = 0f)
        {
            moved = turned = -1f;
            if (room == null || home == null) return false;
            worldNormal.y = 0f;
            if (worldNormal.sqrMagnitude < 1e-4f) return false;
            float yaw = Mathf.Atan2(worldNormal.x, worldNormal.z) * Mathf.Rad2Deg - face;
            var rot = Quaternion.Euler(0f, yaw, 0f);
            var cam = Camera.main;
            float floorY = Aligned ? room.position.y : cam != null ? cam.transform.position.y - eyeHeight : room.position.y;
            var pos = worldPos - rot * (local + PlaceShift);
            pos.y = floorY;                                // the code's height says nothing about the floor
            if (Aligned)
            {
                moved = Vector2.Distance(new Vector2(room.position.x, room.position.z), new Vector2(pos.x, pos.z));
                turned = Mathf.Abs(Mathf.DeltaAngle(room.eulerAngles.y, yaw));
                if (moved < minMove && turned < minTurn) return false;     // already right: leave it (and its anchor)
            }
            StopScan();
            PlaceAt(pos, rot);
            Note = "위치: QR로 맞춤";
            return true;
        }

        // ------------------------------------------------------------ which monitor you look at
        // Every PC of 301호 (301.objects.json: 301-PC-001 .. 032) gets an invisible box at its monitor,
        // under the located room, so the monitor in front of you is known by its code. The asset tag
        // only says what kind of thing it is (the same 품목 코드 on every monitor); the monitor's code
        // says which one.
        public string LookedPc { get; private set; }
        public float lookMeters = 4f;
        readonly List<Collider> monitors = new List<Collider>();

        void BuildMonitors()
        {
            var model = Resources.Load<TextAsset>(TwinMap.ResourceDir + "/301.objects");
            if (model == null) return;
            foreach (var o in JsonUtility.FromJson<Objs>(model.text).objects)
            {
                if (o.type == "DESK") AddDesk(o.position, o.size, o.rotationY);
                if (o.type != "PC") continue;
                var go = new GameObject(o.id);
                go.transform.SetParent(room, false);
                // position: bottom centre of the screen; a little deeper than the screen so a glance counts
                go.transform.localPosition = new Vector3(o.position.x, o.position.y + o.size.y / 2f, o.position.z);
                go.transform.localRotation = Quaternion.Euler(0f, o.rotationY, 0f);
                var box = go.AddComponent<BoxCollider>();
                box.size = new Vector3(o.size.x + 0.1f, o.size.y + 0.1f, Mathf.Max(o.size.z, 0.3f));
                monitors.Add(box);
            }
        }

        void UpdateLooked()
        {
            var cam = Camera.main;
            if (cam == null || !Aligned || monitors.Count == 0) { LookedPc = null; return; }
            var ray = new Ray(cam.transform.position, cam.transform.forward);
            string best = null;
            float bestDist = lookMeters;
            foreach (var c in monitors)
                if (c.Raycast(ray, out var hit, bestDist)) { best = c.name; bestDist = hit.distance; }
            // kept a while after looking away (to the hand menu, to say it): the last monitor looked at
            if (best != null) { LookedPc = best; lookedAt = Time.time; }
            else if (Time.time - lookedAt > keepLookSec) LookedPc = null;
        }

        public float keepLookSec = 10f;
        float lookedAt = -100f;

        /// <summary>The PC whose monitor box is nearest this point (an asset-tag QR seen there), within
        /// maxMeters; null if the room is not placed yet or no PC is that close.</summary>
        public string NearestPc(Vector3 world, float maxMeters)
        {
            if (!Aligned) return null;
            string best = null;
            float bestDist = maxMeters;
            foreach (var c in monitors)
            {
                if (c == null) continue;
                float d = Vector3.Distance(c.ClosestPoint(world), world);
                if (d < bestDist) { bestDist = d; best = c.name; }
            }
            return best;
        }

        // ------------------------------------------------------------ asking
        /// <summary>An `arrow` action from the server: `to` names the place; none = stop.</summary>
        public void Go(string to)
        {
            if (string.IsNullOrWhiteSpace(to)) { Stop(); return; }
            if (Plan == null) return;
            var fp = FloorOf(to);
            string name = NoFloor(to);
            var on = fp ?? Plan;
            if (name.Length == 0 && fp != null)            // "4층 가고 싶어": just that floor, by the stairs
            {
                if (fp == Plan) { presenter?.Subtitle($"지금 {FloorWord(fp)}이에요", Color.white); return; }
                target = FloorWord(fp);
                goalPlan = fp;
                atStairs = false;
                if (!Aligned) { presenter?.Subtitle("원점에 서서 [원점에서 맞추기]를 먼저 눌러 주세요", Color.white); return; }
                nextRoute = 0f;
                return;
            }
            if (!IsExit(name) && !IsCorridor(name) && Restrooms(name, on).Count == 0 && EntryOn(on, name) < 0 && PcId(name) == null && !SpotAt(name, out _))
            {
                presenter?.Subtitle($"'{to}'은(는) 도면에 없어요", Color.white);
                return;
            }
            target = PcId(name) ?? name;
            goalPlan = fp;
            atStairs = false;
            if (!Aligned) { presenter?.Subtitle("원점에 서서 [원점에서 맞추기]를 먼저 눌러 주세요", Color.white); return; }
            nextRoute = 0f;
        }

        public void Stop()
        {
            target = null;
            goalPlan = null;
            atStairs = false;
            path.Clear();
            pathCum.Clear();
            if (line != null) line.gameObject.SetActive(false);
            if (panelArrow != null) panelArrow.gameObject.SetActive(false);
        }

        static bool IsExit(string t) => t.Contains("비상구") || t.Contains("출구") || t.Contains("대피") || t.Contains("피난");

        static bool IsCorridor(string t) => t.Trim().StartsWith("복도");

        // "화장실" -> both, "남자 화장실" / "화장실 남" -> 화장실 (남), "여자 화장실" -> 화장실 (여)
        List<int> Restrooms(string t) => Restrooms(t, Plan);

        List<int> Restrooms(string t, FloorPlan on)
        {
            var l = new List<int>();
            if (on == null || !t.Contains("화장실")) return l;
            var Plan = on;
            bool men = t.Contains("남"), women = t.Contains("여");
            for (int i = 0; i < Plan.Rooms.Length; i++)
            {
                var n = Plan.Rooms[i].Name;
                if (!n.StartsWith("화장실")) continue;
                if (men && !women && !n.Contains("남")) continue;
                if (women && !men && !n.Contains("여")) continue;
                l.Add(i);
            }
            return l;
        }

        // route nodes in a corridor (복도 areas of the plan)
        int[] CorridorNodes()
        {
            var l = new List<int>();
            for (int i = 0; i < Plan.Nodes.Length; i++)
            {
                int r = Plan.RoomAt(Plan.Nodes[i]);
                if (r >= 0 && Plan.Rooms[r].Name.StartsWith("복도")) l.Add(i);
            }
            return l.ToArray();
        }

        static string Norm(string s) => s.Replace(" ", "").Replace("(", "").Replace(")", "").Replace("·", "");

        // the route node of the room a phrase names ("301호", "301", "계단실 1")
        int Entry(string to) => EntryOn(Plan, to);

        static int EntryOn(FloorPlan Plan, string to)
        {
            if (Plan == null || Plan.Rooms == null) return -1;
            string t = Norm(to);
            if (t.Length == 0) return -1;
            // the sign's "휴게실 · 강사대기실" (west of the corridor, beside 301호) is 307호 (3F.floor.json)
            if (t.Replace("호", "") == "307") t = Norm("휴게실 · 강사대기실");
            foreach (var r in Plan.Rooms)
            {
                if (r.Entry < 0) continue;
                string n = Norm(r.Name);
                if (n == t || n.StartsWith(t) || t.StartsWith(n) || n.Replace("호", "") == t.Replace("호", "")) return r.Entry;
            }
            return -1;
        }

        // jun's route search, to the nearest exit or (the same search with that room as the only goal) to a room
        List<Vector2> Route(Vector2 here, out string say)
        {
            say = null;
            if (goalPlan != null && goalPlan != Plan)
            {
                // on another floor: to the nearest stairs first (the plans' exits are their stairs)
                var r = Leave(Search(here, out int stair), here);
                say = Plan.ExitName(stair);
                return r;
            }
            if (IsExit(target))
            {
                var r = Leave(Search(here, out int exit), here);
                say = Plan.ExitName(exit);
                return r;
            }
            var toilets = Restrooms(target);
            if (toilets.Count > 0)
            {
                // the plan has no door node for the restrooms: go to the corridor point nearest each,
                // then into the room
                var halls = CorridorNodes();
                if (halls.Length == 0) return null;
                var goals = new int[toilets.Count];
                for (int i = 0; i < toilets.Count; i++)
                {
                    var c = Plan.Rooms[toilets[i]].Area.center;
                    int best = halls[0];
                    foreach (int h in halls) if ((Plan.Nodes[h] - c).sqrMagnitude < (Plan.Nodes[best] - c).sqrMagnitude) best = h;
                    goals[i] = best;
                }
                var keepExits = Plan.Exits;
                Plan.Exits = goals;
                List<Vector2> way;
                int reached;
                try { way = Leave(Search(here, out reached), here); }
                finally { Plan.Exits = keepExits; }
                if (way == null) return null;
                int k = System.Array.IndexOf(goals, reached);
                for (int i = 0; i < goals.Length; i++)                 // Leave may have picked another door: go by where it ends
                    if ((Plan.Nodes[goals[i]] - way[way.Count - 1]).sqrMagnitude < 1e-4f) k = i;
                // the plan draws no door for them: in by the side of the room facing that corridor point
                // (along the corridor to across from it, then through the wall), not straight through a wall
                var area = Plan.Rooms[toilets[k < 0 ? 0 : k]].Area;
                var hall = way[way.Count - 1];
                var side = new Vector2(Mathf.Clamp(hall.x, area.xMin, area.xMax), Mathf.Clamp(hall.y, area.yMin, area.yMax));
                float mx = area.width * 0.2f, my = area.height * 0.2f;
                bool vertical = side.x == area.xMin || side.x == area.xMax;
                if (vertical) side.y = Mathf.Clamp(side.y, area.yMin + my, area.yMax - my);
                else side.x = Mathf.Clamp(side.x, area.xMin + mx, area.xMax - mx);
                way.Add(vertical ? new Vector2(hall.x, side.y) : new Vector2(side.x, hall.y));
                way.Add(side);
                way.Add(area.center);
                return way;
            }
            if (Plan == home && TwinRoute(here, out var twinWay)) return twinWay;
            if (IsCorridor(target))
            {
                // the nearest corridor point along the way: out of the room you are in, by its nearest door
                int at = Plan.RoomAt(here);
                if (at >= 0 && Plan.Rooms[at].Name.StartsWith("복도"))
                {
                    presenter?.Subtitle("이미 복도에 있어요", Color.white);
                    return null;
                }
                var halls = CorridorNodes();
                if (halls.Length == 0) return null;
                var keepExits = Plan.Exits;
                Plan.Exits = halls;
                try { return Leave(Search(here, out _), here); }
                finally { Plan.Exits = keepExits; }
            }
            var pc = PcId(target);
            bool isSpot = SpotAt(target, out var spotXZ);
            if (pc != null || isSpot)
            {
                // inside 301호: the aisle walk from here; outside: jun's search to 301호, then the aisle walk
                var seat = pc != null ? Seats[pc] : spotXZ;
                var local = MapToRoom(here);
                if (InRoom(local))
                    return AislePath(new Vector2(local.x, local.z), seat).ConvertAll(MapOf);
                int room = Entry("301호");
                if (room < 0) return null;
                var keep = Plan.Exits;
                Plan.Exits = new[] { room };
                List<Vector2> way;
                try { way = Leave(Search(here, out _), here); }
                finally { Plan.Exits = keep; }
                if (way == null || way.Count == 0) return null;
                // the search ends in the middle of 301호: stop at its door instead, then straight to the seat
                if (way.Count >= 3) way.RemoveAt(way.Count - 1);
                var inside = InsideDoor(RoomXZ(way[way.Count - 1]), out var doorway);
                way[way.Count - 1] = MapOf(doorway);
                var inner = AislePath(inside, seat);
                foreach (var q in inner) way.Add(MapOf(q));
                return way;
            }
            int goal = Entry(target);
            if (goal < 0) return null;
            var exits = Plan.Exits;
            Plan.Exits = new[] { goal };
            try { return Leave(Search(here, out _), here); }
            finally { Plan.Exits = exits; }
        }

        // jun's search leaves a room from its route node (301호's is the middle of the room), so a
        // route from a seat went to the middle first and only then to the door, and the door was
        // the one nearest the middle. Go to a door directly instead: in 301호 straight from where you are,
        // trying each door (the search's own neighbours of that node) and keeping the shorter walk
        // from where you are; elsewhere straight to the next point.
        List<Vector2> Leave(List<Vector2> way, Vector2 here)
        {
            if (way == null || way.Count < 3) return way;
            int room = Plan.RoomAt(here);
            if (room < 0) return way;
            int entry = Plan.Rooms[room].Entry;
            if (entry < 0 || (way[1] - Plan.Nodes[entry]).sqrMagnitude > 1e-4f) return way;
            var local = MapToRoom(here);
            if (Plan != home || !InRoom(local))
            {
                // straight to the next point unless that cuts a wall: then by the door the plan's edge goes through
                if (Blocked(here, way[2]) && DoorOn(way[1], way[2], out var door)) way[1] = door;
                else way.RemoveAt(1);
                return way;
            }
            var from = new Vector2(local.x, local.z);
            List<Vector2> best = null;
            float bestLen = float.MaxValue;
            for (int e = 0; e < Plan.Edges.GetLength(0); e++)
            {
                int a = Plan.Edges[e, 0], b = Plan.Edges[e, 1];
                int door = a == entry ? b : b == entry ? a : -1;
                if (door < 0) continue;
                List<Vector2> w;
                Plan.Rooms[room].Entry = door;                     // leave by this door
                try { w = Plan.RouteToExit(here, out _); }
                finally { Plan.Rooms[room].Entry = entry; }
                if (w == null || w.Count < 2 || (w[1] - Plan.Nodes[door]).sqrMagnitude > 1e-4f) continue;   // no way on
                var inside = InsideDoor(RoomXZ(w[1]), out var doorway);
                var walk = AislePath(from, inside).ConvertAll(MapOf);
                walk.Add(MapOf(doorway));                          // through the doorway itself
                w.RemoveRange(0, w.Count > 2 ? 2 : 1);             // here and the plan's door point (inside the room)
                walk.AddRange(w);
                float len = 0f;
                for (int i = 1; i < walk.Count; i++) len += (walk[i] - walk[i - 1]).magnitude;
                if (len < bestLen) { bestLen = len; best = walk; }
            }
            return best ?? way;
        }

        // ------------------------------------------------------------ walls
        // The plan's walls are whole lines: its doors are where its own edges cross them. A straight
        // line may cross a wall only there (DoorReach of a door).
        const float DoorReach = 14f;                           // map px (0.7 m): half a door and a bit
        FloorPlan doorsOf;
        Vector2[][] doorsWalls;
        readonly List<Vector2> doors = new List<Vector2>();

        List<Vector2> Doors()
        {
            if (doorsOf == Plan && doorsWalls == Plan.Walls) return doors;
            doorsOf = Plan; doorsWalls = Plan.Walls;
            doors.Clear();
            for (int e = 0; e < Plan.Edges.GetLength(0); e++)
                foreach (var x in WallHits(Plan.Nodes[Plan.Edges[e, 0]], Plan.Nodes[Plan.Edges[e, 1]])) doors.Add(x);
            return doors;
        }

        // where a-b crosses the plan's walls (into one list kept for this: wall checks run every reroute)
        readonly List<Vector2> hits = new List<Vector2>();

        List<Vector2> WallHits(Vector2 a, Vector2 b)
        {
            hits.Clear();
            if (Plan?.Walls == null) return hits;
            foreach (var wall in Plan.Walls)
                for (int i = 0; i + 1 < wall.Length; i++)
                    if (Cross(a, b, wall[i], wall[i + 1], out var x)) hits.Add(x);
            return hits;
        }

        static bool Cross(Vector2 a, Vector2 b, Vector2 c, Vector2 d, out Vector2 x)
        {
            x = default;
            Vector2 r = b - a, q = d - c;
            float den = r.x * q.y - r.y * q.x;
            if (Mathf.Abs(den) < 1e-6f) return false;
            float t = ((c.x - a.x) * q.y - (c.y - a.y) * q.x) / den;
            float u = ((c.x - a.x) * r.y - (c.y - a.y) * r.x) / den;
            if (t <= 1e-4f || t >= 1f - 1e-4f || u < 0f || u > 1f) return false;
            x = a + t * r;
            return true;
        }

        // a-b goes through a wall somewhere other than a door
        bool Blocked(Vector2 a, Vector2 b)
        {
            var ds = Doors();
            foreach (var x in WallHits(a, b))
            {
                bool atDoor = false;
                foreach (var d in ds) if ((d - x).sqrMagnitude <= DoorReach * DoorReach) { atDoor = true; break; }
                if (!atDoor) return true;
            }
            return false;
        }

        // the door on the plan's edge a-b (where it crosses a wall)
        bool DoorOn(Vector2 a, Vector2 b, out Vector2 door)
        {
            var h = WallHits(a, b);
            door = h.Count > 0 ? h[0] : default;
            return h.Count > 0;
        }

        // jun's search starts at the room's node, or (in a corridor, or a room without one) at the nearest
        // node, which can be behind a wall (a point just inside 301호's door while you walk past it
        // outside): start then from the nearest node in sight
        List<Vector2> Search(Vector2 here, out int exit)
        {
            var w = Plan.RouteToExit(here, out exit);
            if (w == null || w.Count < 2 || !Blocked(w[0], w[1])) return w;
            int best = -1;
            for (int i = 0; i < Plan.Nodes.Length; i++)
                if ((best < 0 || (Plan.Nodes[i] - here).sqrMagnitude < (Plan.Nodes[best] - here).sqrMagnitude) && !Blocked(here, Plan.Nodes[i]))
                    best = i;
            if (best < 0) return w;
            var v = Plan.RouteToExit(Plan.Nodes[best], out exit);
            var r = new List<Vector2> { here };
            foreach (var p in v) if ((p - r[r.Count - 1]).sqrMagnitude > 1e-4f) r.Add(p);
            return r;
        }

        // the plan's route starts at its nearest node, which can be behind you: drop every point you
        // would have to walk back to (the way turns back on itself there), so the line starts from you
        List<Vector2> SkipBehind(List<Vector2> w)
        {
            if (w == null) return null;
            while (w.Count >= 3 && Vector2.Dot(w[1] - w[0], w[2] - w[1]) < 0f && !Blocked(w[0], w[2])) w.RemoveAt(1);
            if (w.Count >= 3 && (w[1] - w[0]).sqrMagnitude < 1e-4f) w.RemoveAt(1);
            return w;
        }

        // ------------------------------------------------------------ every frame
        void Update()
        {
            UpdateLooked();
            if (Aligned) UpdateLevel();
            if (walkFix && Aligned && Plan == home && !Scanning) Walk();
            if (target == null || !Aligned || !Here(out var here)) return;
            bool otherFloor = goalPlan != null && goalPlan != Plan;
            if (atStairs && otherFloor) return;                // waiting until you are on that floor
            if (Time.time >= nextRoute)
            {
                bool first = nextRoute == 0f;
                nextRoute = Time.time + rerouteSec;
                var r = SkipBehind(Route(here, out var exitName));
                if (r == null || r.Count < 2) { Stop(); return; }
                Draw(r);
                if (first && otherFloor)
                    presenter?.Subtitle((target == FloorWord(goalPlan) ? "" : $"{target}은(는) {FloorWord(goalPlan)}이에요 · ") +
                                        $"먼저 {exitName}까지 {length:0} m, 화살표를 따라가세요", Color.white);
                else if (first)
                    presenter?.Subtitle((exitName != null ? exitName + " (비상구)" : target) + $"까지 {length:0} m, 초록 화살표를 따라가세요", Color.white);
            }
            if (path.Count >= 2)
            {
                var feet = Camera.main.transform.position; feet.y = path[path.Count - 1].y;
                if (Vector3.Distance(feet, path[path.Count - 1]) < arriveMeters)
                {
                    if (otherFloor)
                    {
                        // at the stairs: up or down, then the route goes on from that floor
                        atStairs = true;
                        path.Clear();
                        if (line != null) line.gameObject.SetActive(false);
                        if (panelArrow != null) panelArrow.gameObject.SetActive(false);
                        presenter?.Subtitle($"계단으로 {FloorWord(goalPlan)}까지 {(goalPlan.Level > Plan.Level ? "올라" : "내려")}가세요", Color.white);
                        return;
                    }
                    presenter?.Subtitle(target + "에 도착했어요", Color.white);
                    Stop();
                    return;
                }
                UpdateArrows();
                UpdatePanelArrow();
            }
        }

        void Draw(List<Vector2> map)
        {
            if (line == null) Build();
            line.gameObject.SetActive(true);
            path.Clear();
            pathCum.Clear();
            foreach (var p in map)
            {
                var w = ToWorld(p, 0.02f);
                pathCum.Add(path.Count == 0 ? 0f : pathCum[pathCum.Count - 1] + Vector3.Distance(w, path[path.Count - 1]));
                path.Add(w);
            }
            length = pathCum[pathCum.Count - 1];
        }

        void Build()
        {
            line = new GameObject("Twin Nav Arrows").transform;
            line.SetParent(transform, false);
            arrowMat = new Material(Shader.Find("Sprites/Default")) { mainTexture = MakeChevronTexture(64) };
            var arrow = GameObject.CreatePrimitive(PrimitiveType.Quad);
            arrow.name = "TurnArrow";
            Destroy(arrow.GetComponent<Collider>());
            arrow.transform.SetParent(transform, false);
            arrow.transform.localScale = Vector3.one * 0.09f;
            var mr = arrow.GetComponent<MeshRenderer>();
            mr.sharedMaterial = arrowMat;
            mr.material.color = ArrowColor;
            panelArrow = arrow.transform;
            var cam = Camera.main;
            if (cam != null) panelArrow.position = cam.transform.position + cam.transform.forward * PanelDistance;
        }

        // ---- jun's FloorGuide code from here (PointAt, DirectionAt, UpdateArrows, MakeArrow, turn arrow, chevron)
        Vector3 PointAt(float s)
        {
            for (int i = 1; i < path.Count; i++)
            {
                if (s <= pathCum[i])
                {
                    float seg = pathCum[i] - pathCum[i - 1];
                    return Vector3.Lerp(path[i - 1], path[i], seg > 1e-4f ? (s - pathCum[i - 1]) / seg : 0f);
                }
            }
            return path[path.Count - 1];
        }

        Vector3 DirectionAt(float s)
        {
            for (int i = 1; i < path.Count; i++)
                if (s <= pathCum[i]) return (path[i] - path[i - 1]).normalized;
            return path.Count >= 2 ? (path[path.Count - 1] - path[path.Count - 2]).normalized : Vector3.forward;
        }

        void UpdateArrows()
        {
            int used = 0;
            if (path.Count >= 2)
            {
                float total = Mathf.Min(length, ArrowRange);
                float phase = Mathf.Repeat(Time.time * ArrowSpeed, ArrowSpacing);
                for (float s = ArrowStart + phase; s < total - 0.2f; s += ArrowSpacing)
                {
                    if (used >= arrows.Count) arrows.Add(MakeArrow());
                    int idx = used++;
                    var t = arrows[idx];
                    t.gameObject.SetActive(true);
                    var dir = DirectionAt(s); dir.y = 0f;
                    if (dir.sqrMagnitude < 1e-6f) dir = Vector3.forward;
                    dir.Normalize();
                    var p = PointAt(s);
                    p.y = Camera.main.transform.position.y - ArrowDrop;
                    float th = ArrowTilt * Mathf.Deg2Rad;
                    var tip = dir * Mathf.Cos(th) + Vector3.up * Mathf.Sin(th);       // the chevron's point
                    var face = -dir * Mathf.Sin(th) + Vector3.up * Mathf.Cos(th);     // faces up and back at you
                    t.SetPositionAndRotation(p, Quaternion.LookRotation(-face, tip));
                    float a = Mathf.Clamp01((s - ArrowStart) / 0.8f) * Mathf.Clamp01((total - s) / 2f);
                    var c = ArrowColor; c.a *= Mathf.Lerp(0.25f, 1f, a);
                    if (arrowProps == null) arrowProps = new MaterialPropertyBlock();
                    arrowProps.SetColor("_Color", c);
                    arrowRenderers[idx].SetPropertyBlock(arrowProps);
                }
            }
            for (int i = used; i < arrows.Count; i++) arrows[i].gameObject.SetActive(false);
        }

        Transform MakeArrow()
        {
            // a solid chevron with thickness (a flat one vanishes when seen edge-on, straight ahead)
            if (chevronMesh == null) chevronMesh = MakeChevronMesh(0.14f);
            if (solidMat == null) solidMat = new Material(Shader.Find("Sprites/Default"));
            var go = new GameObject("RouteArrow", typeof(MeshFilter), typeof(MeshRenderer));
            go.GetComponent<MeshFilter>().sharedMesh = chevronMesh;
            go.transform.SetParent(line, false);
            go.transform.localScale = Vector3.one * ArrowSize;
            var mr = go.GetComponent<MeshRenderer>();
            mr.sharedMaterial = solidMat;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            arrowRenderers.Add(mr);
            return go.transform;
        }

        // the chevron low in view: drifts after the head, points up = straight ahead, tilts toward the
        // route ~2 m ahead, points down when it is behind
        void UpdatePanelArrow()
        {
            var cam = Camera.main;
            if (panelArrow == null || cam == null || path.Count < 2) return;
            panelArrow.gameObject.SetActive(true);
            var head = cam.transform;
            var fwd = Vector3.ProjectOnPlane(head.forward, Vector3.up);
            if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.ProjectOnPlane(head.up, Vector3.up);
            fwd.Normalize();
            var goal = head.position + fwd * PanelDistance + Vector3.down * PanelDrop;
            panelArrow.position = Vector3.Lerp(panelArrow.position, goal, 1f - Mathf.Exp(-PanelFollow * Time.deltaTime));
            var look = Quaternion.LookRotation(panelArrow.position - head.position, Vector3.up);
            var to = PointAt(Mathf.Min(2f, length)) - head.position; to.y = 0f;
            float turn = to.sqrMagnitude > 0.01f ? Vector3.SignedAngle(fwd, to, Vector3.up) : 0f;
            float a = Mathf.Abs(turn) > 140f ? 180f : Mathf.Clamp(turn, -120f, 120f);
            panelArrow.rotation = look * Quaternion.Euler(0f, 0f, -a);
        }

        // "^" as two slanted bars, tip at +Y, `depth` thick along Z; the faces get brightness by direction
        // (front/back full, sides darker) through vertex colours, so its edges read as depth without lights
        static Mesh MakeChevronMesh(float depth)
        {
            var arms = new[]
            {
                new[] { new Vector2(-0.5f, -0.15f), new Vector2(0f, 0.35f), new Vector2(0f, 0.08f), new Vector2(-0.5f, -0.42f) },
                new[] { new Vector2(0f, 0.35f), new Vector2(0.5f, -0.15f), new Vector2(0.5f, -0.42f), new Vector2(0f, 0.08f) },
            };
            var v = new List<Vector3>(); var c = new List<Color>(); var t = new List<int>();
            float z = depth * 0.5f;
            void Face(Vector3 a, Vector3 b, Vector3 d, Vector3 e, float shade)
            {
                int i = v.Count;
                v.Add(a); v.Add(b); v.Add(d); v.Add(e);
                for (int k = 0; k < 4; k++) c.Add(new Color(shade, shade, shade, 1f));
                t.AddRange(new[] { i, i + 1, i + 2, i, i + 2, i + 3, i, i + 2, i + 1, i, i + 3, i + 2 });   // both sides
            }
            foreach (var q in arms)
            {
                Vector3 F(int k) => new Vector3(q[k].x, q[k].y, -z);
                Vector3 B(int k) => new Vector3(q[k].x, q[k].y, z);
                Face(F(0), F(1), F(2), F(3), 1f);
                Face(B(0), B(1), B(2), B(3), 0.9f);
                for (int k = 0; k < 4; k++)
                {
                    int n = (k + 1) % 4;
                    var edge = q[n] - q[k];
                    float shade = edge.x > 0.01f ? 0.8f : 0.55f;           // upper edges lighter than the lower
                    Face(F(k), F(n), B(n), B(k), shade);
                }
            }
            var m = new Mesh { name = "Chevron3D" };
            m.SetVertices(v); m.SetColors(c); m.SetTriangles(t, 0);
            m.RecalculateBounds();
            return m;
        }

        static Texture2D MakeChevronTexture(int size)
        {
            // "^" chevron pointing to the texture top.
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
            var apex = new Vector2(size * 0.5f, size * 0.85f);
            var left = new Vector2(size * 0.08f, size * 0.35f);
            var right = new Vector2(size * 0.92f, size * 0.35f);
            float half = size * 0.09f;
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                var p = new Vector2(x + 0.5f, y + 0.5f);
                float d = Mathf.Min(SegDist(p, left, apex), SegDist(p, right, apex));
                tex.SetPixel(x, y, new Color(1f, 1f, 1f, Mathf.Clamp01(half - d + 0.5f)));
            }
            tex.Apply();
            return tex;
        }

        static float SegDist(Vector2 p, Vector2 a, Vector2 b)
        {
            var ab = b - a;
            float t = Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude);
            return Vector2.Distance(p, a + ab * t);
        }
    }
}
