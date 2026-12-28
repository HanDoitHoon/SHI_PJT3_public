using System;
using System.Collections.Generic;
using System.IO;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.XR.ARFoundation;
using UnityEngine.XR.ARSubsystems;
#if UNITY_WSA
using Microsoft.MixedReality.OpenXR;
#endif

namespace FlyingDragon
{
    /// <summary>
    /// Whole-building calibration.
    ///  - Each floor has its own reference points: "mark one" / "mark two", plus any number added
    ///    with "기준점 추가" (stand somewhere, tap that spot on the 2D map). The plan is fitted to all
    ///    of them at once (least squares: position, direction and scale), so one badly placed point
    ///    matters less, and the remaining error is reported in meters.
    ///  - Every reference point is a HoloLens spatial anchor. Anchors move with HoloLens' tracking
    ///    corrections (stairs, long corridors), and the plan is re-fitted from their current poses.
    ///  - Anchors and points are saved on the device, so a marked floor lines up again by itself
    ///    after restarting the app, once HoloLens recognises the place.
    ///  - Hand corrections (turn / move / scale / align walls) are kept per floor on top of the fit
    ///    instead of being overwritten; adding a point or re-marking starts that floor's fit fresh.
    ///  - The floor height is refined from the spatial mesh while standing on that floor, so points
    ///    and the plan sit on the floor.
    ///  - The floor you stand on is picked from your head height (with hysteresis for stairs). A floor
    ///    without points is shown estimated from a marked one (plans lined up through their Reference
    ///    points).
    /// Without an anchor subsystem (editor) the same logic runs on plain world points.
    /// </summary>
    public class BuildingCalibration : MonoBehaviour
    {
        [SerializeField] float m_DefaultFloorSpacing = 3.6f;   // until two floors are marked
        [SerializeField] float m_SwitchMargin = 0.4f;          // past half a storey, before switching floors
        [SerializeField] float m_SnapPixels = 25f;             // tap on the 2D map snaps to a plan spot this close

        [Serializable]
        class SavedPoint { public string name; public float mx, my; public bool outside; }   // outside: a building corner, stood on outdoor ground

        [Serializable]
        class SavedFloor
        {
            public int level;
            public string floor;
            public float eye = 1.6f;
            public string time;
            public int nextId = 1;
            public float yOffset;                       // spatial-mesh floor height correction
            public List<SavedPoint> points = new List<SavedPoint>();
        }

        // Hand correction of one floor's map: map' = a * map + b (complex numbers = rotate + scale + shift).
        [Serializable]
        class Correction { public int level; public float ar = 1f, ai, br, bi; }

        [Serializable]
        class SavedAll
        {
            public int planVersion;                     // FloorPlan.Version the map points are in
            public List<SavedFloor> floors = new List<SavedFloor>();
            public List<Correction> corrections = new List<Correction>();
        }

        class Point
        {
            public SavedPoint saved;
            public Transform t;
            public ARAnchor ar;
            public TrackableId id = TrackableId.invalidId;   // requested from the store
            public Vector2 Map => new Vector2(saved.mx, saved.my);
            public bool Ready => t != null;
        }

        class Floor
        {
            public SavedFloor saved;
            public readonly List<Point> points = new List<Point>();
            public int ReadyCount { get { int n = 0; foreach (var p in points) if (p.Ready) n++; return n; } }
        }

        struct Fit
        {
            public Vector3 w0;      // world centroid
            public Vector2 m0;      // its map point
            public float heading;   // map angle = world angle + heading (degrees, clockwise)
            public float ppm;
            public float rms;       // meters

            public Vector2 ToMap(Vector3 w)
            {
                var d = new Vector2(w.x - w0.x, w.z - w0.z);
                float th = (Mathf.Atan2(d.x, d.y) * Mathf.Rad2Deg + heading) * Mathf.Deg2Rad;
                return m0 + d.magnitude * ppm * new Vector2(Mathf.Sin(th), -Mathf.Cos(th));
            }
        }

        public static BuildingCalibration Instance { get; private set; }

        FloorGuide m_Guide;
        ARAnchorManager m_Manager;
        readonly Dictionary<int, Floor> m_Floors = new Dictionary<int, Floor>();
        readonly Dictionary<int, Correction> m_Corr = new Dictionary<int, Correction>();
        int m_Level = int.MinValue;     // storey the wearer is on
        float m_Eye = 1.6f;
        string m_StoreNote = "";
        float m_StoreAskedAt = -1f;
        bool m_Applying;                // our own ApplyPair is not a hand correction
        float m_SaveAt = -1f;
#if UNITY_WSA
        XRAnchorStore m_Store;
#endif

        string SavePath => Path.Combine(Application.persistentDataPath, "floor_calibration.json");

        // Anchor events go to a file on the device, so anchor problems can be looked at afterwards.
        static void Log(string what)
        {
            Debug.Log("BuildingCalibration: " + what);
            try
            {
                File.AppendAllText(Path.Combine(Application.persistentDataPath, "anchor_log.txt"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + what + "\n");
            }
            catch (Exception) { }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureInScene()
        {
            if (FindObjectOfType<BuildingCalibration>() == null && FindObjectOfType<FloorGuide>() != null)
                new GameObject("BuildingCalibration").AddComponent<BuildingCalibration>();
        }

        void Awake() { Instance = this; }

        void Start()
        {
            m_Guide = FindObjectOfType<FloorGuide>();
            if (m_Guide == null) { enabled = false; return; }
            m_Guide.Calibrated += OnCalibrated;
            m_Guide.ManualAdjust += OnManualAdjust;
            m_Guide.FloorMeasured += OnFloorMeasured;
            LoadSaved();
            SetUpAnchors();
        }

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
            if (m_Manager != null) m_Manager.anchorsChanged -= OnAnchorsChanged;
        }

        // ---- anchors ------------------------------------------------------------------------------

        void SetUpAnchors()
        {
            try
            {
                var origin = FindObjectOfType<XROrigin>();
                if (origin == null) return;
                m_Manager = origin.GetComponent<ARAnchorManager>();
                if (m_Manager == null) m_Manager = origin.gameObject.AddComponent<ARAnchorManager>();
                m_Manager.anchorsChanged += OnAnchorsChanged;
                LoadStore();
            }
            catch (Exception e) { Debug.LogWarning("Anchors unavailable: " + e.Message); m_Manager = null; }
        }

        bool AnchorsAvailable => m_Manager != null && m_Manager.subsystem != null && m_Manager.subsystem.running;

        async void LoadStore()
        {
#if UNITY_WSA
            // The subsystem starts a frame or two after the manager is enabled.
            for (int i = 0; i < 300 && !AnchorsAvailable; i++) await System.Threading.Tasks.Task.Delay(100);
            if (!AnchorsAvailable) { m_StoreNote = "공간 앵커 없음"; Log("anchor subsystem not running"); return; }
            Log("anchor subsystem running");
            try
            {
                m_Store = await XRAnchorStore.LoadAnchorStoreAsync(m_Manager.subsystem);
                if (m_Store == null) { m_StoreNote = "앵커 저장소 없음"; Log("anchor store null"); return; }
                var names = new HashSet<string>(m_Store.PersistedAnchorNames);
                foreach (var f in m_Floors.Values)
                    foreach (var p in f.points)
                        if (!p.Ready && names.Contains(p.saved.name)) p.id = m_Store.LoadAnchor(p.saved.name);
                Log("anchor store has " + names.Count + ": " + string.Join(", ", names));
                int asked = 0;
                foreach (var f in m_Floors.Values) foreach (var p in f.points) if (p.id != TrackableId.invalidId) asked++;
                m_StoreNote = asked > 0 ? "저장된 위치 찾는 중" : "";
                m_StoreAskedAt = Time.time;
            }
            catch (Exception e) { Log("anchor store error: " + e.Message); m_StoreNote = "앵커 저장소 오류"; }
#else
            await System.Threading.Tasks.Task.Yield();
#endif
        }

        void OnAnchorsChanged(ARAnchorsChangedEventArgs args)
        {
            foreach (var anchor in args.added) Adopt(anchor);
            foreach (var anchor in args.updated) Adopt(anchor);
        }

        // A saved point's anchor was located again.
        void Adopt(ARAnchor anchor)
        {
            foreach (var f in m_Floors.Values)
                foreach (var p in f.points)
                    if (!p.Ready && p.id != TrackableId.invalidId && anchor.trackableId == p.id)
                    {
                        // Restored anchors come in before HoloLens has found them again (pose not real yet):
                        // only a tracked one counts, its "updated" event comes once it is found.
                        if (anchor.trackingState != TrackingState.Tracking) { Log("waiting for " + p.saved.name + " (" + anchor.trackingState + ")"); continue; }
                        p.ar = anchor;
                        p.t = anchor.transform;
                        if (f.ReadyCount == 2)
                        {
                            // Place it from the restored anchors (unless marked by hand this session), and follow
                            // them a few seconds while HoloLens settles them before the lock holds the pose.
                            if (!m_MarkedThisSession) { m_PlacedOnce = false; m_SettleUntil = Time.time + 8f; }
                            Log("restored " + f.saved.floor);
                            m_Level = int.MinValue;
                            m_StoreNote = "";
                            m_Guide.ShowHeard(f.saved.floor + " 저장된 위치 불러옴");
                            if (VoiceFeedback.Instance != null)
                                VoiceFeedback.Instance.Say(string.Format("저장된 {0} 위치를 불러왔어요.", f.saved.floor), "Saved alignment restored.");
                        }
                    }
        }

        Point MakePoint(Floor f, Vector2 map, Vector3 world)
        {
            var p = new Point { saved = new SavedPoint { name = string.Format("fd_{0}_{1}", f.saved.nextId++, Guid.NewGuid().ToString("N").Substring(0, 12)), mx = map.x, my = map.y } };
            var go = new GameObject(f.saved.floor + " ref " + p.saved.name);
            go.transform.SetPositionAndRotation(world, Quaternion.identity);
            if (AnchorsAvailable)
            {
                try { p.ar = go.AddComponent<ARAnchor>(); }
                catch (Exception e) { Debug.LogWarning("Anchor not created: " + e.Message); }
            }
            p.t = go.transform;
            f.points.Add(p);
            Persist(p);
            return p;
        }

        void DropPoint(Point p)
        {
            if (p.t != null) Destroy(p.t.gameObject);
#if UNITY_WSA
            if (m_Store != null) try { m_Store.UnpersistAnchor(p.saved.name); } catch (Exception) { }
#endif
        }

        async void Persist(Point p)
        {
#if UNITY_WSA
            if (m_Store == null || p.ar == null) return;
            for (int i = 0; i < 100 && p.ar != null && p.ar.pending; i++) await System.Threading.Tasks.Task.Delay(100);
            try
            {
                if (p.ar == null) return;
                m_Store.UnpersistAnchor(p.saved.name);
                bool ok = m_Store.TryPersistAnchor(p.ar.trackableId, p.saved.name);
                Log((ok ? "saved " : "NOT saved ") + p.saved.name);
                if (!ok) m_StoreNote = "앵커 저장 실패";
            }
            catch (Exception e) { Log("anchor save error: " + e.Message); m_StoreNote = "앵커 저장 오류"; }
#else
            await System.Threading.Tasks.Task.Yield();
#endif
        }

        // ---- reference points --------------------------------------------------------------------

        Floor GetOrCreate(FloorPlan plan)
        {
            if (!m_Floors.TryGetValue(plan.Level, out var f))
            {
                f = new Floor { saved = new SavedFloor { level = plan.Level, floor = plan.Name } };
                m_Floors[plan.Level] = f;
            }
            return f;
        }

        void ClearFloor(Floor f)
        {
            foreach (var p in f.points) DropPoint(p);
            f.points.Clear();
            f.saved.points.Clear();
        }

        // "mark two" finished: the floor starts over from its two marks.
        void OnCalibrated(FloorPlan plan, Vector3 a, Vector3 b, float ppm, float eye)
        {
            var f = GetOrCreate(plan);
            ClearFloor(f);
            f.saved.time = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            f.saved.yOffset = 0f;
            if (eye > 1.0f && eye < 2.1f) f.saved.eye = m_Eye = eye;
            MakePoint(f, plan.MarkA, a);
            MakePoint(f, plan.MarkB, b);
            m_Corr.Remove(plan.Level); Unhold();
            m_Level = plan.Level;
            Save();
            LockHere();   // FloorGuide already placed it from the two marks
        }

        [Serializable] class DoorFile { public DoorItem[] items; }
        [Serializable] class DoorItem { public string title; public float x, y; }

        /// <summary>A spot the wearer can stand on exactly: the two mark spots and every door threshold.</summary>
        public struct Target { public Vector2 map; public string name; }

        readonly Dictionary<string, List<Target>> m_Targets = new Dictionary<string, List<Target>>();

        /// <summary>Reference spots of the current floor (shown and snapped to in the 2D map's pick mode).</summary>
        public List<Target> SnapTargets()
        {
            var plan = FloorPlanData.Current;
            if (m_Targets.TryGetValue(plan.Name, out var list)) return list;
            list = new List<Target>();
            list.Add(new Target { map = plan.MarkA, name = "① " + plan.MarkANote });
            list.Add(new Target { map = plan.MarkB, name = "② " + plan.MarkBNote });
            if (plan == FloorPlanData.Lobby)
            {
                // Ground floor / outside: the building's outer corners (stand right at the corner).
                // Corner 5 (end of the wing) is where the upper floors end; the ground floor stops short.
                int i = 0;
                foreach (var c in FloorPlanData.OutlineCorners())
                    list.Add(new Target { map = c.Key, name = c.Value + (i++ == 4 ? " (위층 끝 · 1층 지상은 비어 있음)" : "") });
            }
            try
            {
                var path = Path.Combine(Application.streamingAssetsPath, "Checklists", plan.Name + "_door_lock.json");
                if (File.Exists(path))
                    foreach (var d in JsonUtility.FromJson<DoorFile>(File.ReadAllText(path)).items)
                        list.Add(new Target { map = plan.SketchToMap(new Vector2(d.x, d.y)), name = d.title.Replace(" 문", "") + " 문턱" });
            }
            catch (Exception e) { Debug.LogWarning("Door spots: " + e.Message); }
            m_Targets[plan.Name] = list;
            return list;
        }

        /// <summary>Nearest reference spot to a tap on the 2D map (or the tap itself if none is close).</summary>
        // Aiming at a small dot on a floating map is hard (outdoors especially): a tap within this many
        // meters of a dot takes the nearest dot.
        const float k_PickSnapMeters = 5f;

        public Vector2 Snap(Vector2 map, out string what)
        {
            what = null;
            float best = Mathf.Max(m_SnapPixels, k_PickSnapMeters * FloorPlanData.MapPixelsPerMeter);
            Vector2 result = map;
            foreach (var t in SnapTargets())
            {
                float d = Vector2.Distance(t.map, map);
                if (d < best) { best = d; result = t.map; what = t.name; }
            }
            return result;
        }

        /// <summary>
        /// "I am standing here" at a map point of the floor whose plan is shown: adds a reference point
        /// (anchored where the wearer stands) and re-fits that floor. Returns the spoken reply.
        /// </summary>
        public (string ko, string en) AddPoint(Vector2 map, string what)
        {
            var plan = FloorPlanData.Current;
            var f = GetOrCreate(plan);
            var world = m_Guide.FloorUnderWearer();
            // How far the plan was off right here, before this point pins it.
            float offBy = -1f;
            if (m_Guide.Anchored && m_Guide.FloorOffset == 0 && m_Guide.ViewedLevel == plan.Level)
            {
                var was = m_Guide.MapToWorld(map, 0f);
                offBy = new Vector2(was.x - world.x, was.z - world.z).magnitude;
            }
            var made = MakePoint(f, map, world);
            made.saved.outside = what != null && what.StartsWith("모서리");
            if (LevelDeclared && !made.saved.outside) DeclareLevel(plan.Level);
            f.saved.time = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            m_RefLevel = plan.Level;
            m_Corr.Remove(plan.Level); Unhold();           // the new fit replaces hand corrections
            m_Level = plan.Level;
            Save();
            // The wearer stands on this floor (maybe while another floor's plan was in view, e.g. 1F
            // picked from outside): place it now, which also makes it the floor the wearer is on.
            if (f.ReadyCount >= 2 && Placement(plan.Level, out var pl, out var a1, out var b1, out var a2, out var b2, out var fy))
            {
                m_Applying = true;
                m_Guide.ApplyPair(pl, a1, b1, a2, b2, fy);
                m_Applying = false;
                UpdateWarp();
                LockHere();
            }
            string where = string.IsNullOrEmpty(what) ? "" : what + " · ";
            if (f.ReadyCount < 2)
                return (string.Format("{0}기준점을 저장했어요. 다른 곳에서 하나 더 추가해 주세요.", where), "Point saved. Add one more somewhere else.");
            var fit = FitFloor(f);
            string off = offBy >= 0f ? string.Format(" · 여기서 {0:0.0} m 어긋나 있었음", offBy) : "";
            if (f.ReadyCount >= 3)
            {
                // The plan now bends to every point, so each marked spot is exact.
                m_Guide.ShowHeard(string.Format("기준점 {0}개 · 점마다 맞춤{1} · 도면 휘어짐 {2:0.0} m", f.ReadyCount, off, fit.rms));
                return (string.Format("{0}기준점 {1}개로 맞췄어요.{2} 이제 찍은 자리마다 도면이 딱 맞아요.", where, f.ReadyCount,
                            offBy >= 0f ? string.Format(" 여기서는 {0:0.0} 미터 어긋나 있었어요.", offBy) : ""),
                        string.Format("Aligned to {0} points; the plan now matches every marked spot.", f.ReadyCount));
            }
            m_Guide.ShowHeard(string.Format("기준점 {0}개 · 평균 오차 {1:0.00} m{2}", f.ReadyCount, fit.rms, off));
            return (string.Format("{0}기준점 {1}개로 다시 맞췄어요. 하나 더 찍으면 점마다 정확히 맞춰요.", where, f.ReadyCount),
                    string.Format("Aligned to {0} points. Add one more to match every spot.", f.ReadyCount));
        }

        /// <summary>
        /// "I am standing on this floor's origin (the ① spot)": the plan's origin is put exactly under
        /// the wearer and the floor starts over from it. If this floor's direction is already known in
        /// this session (anchors restored or calibrated), only the position moves; otherwise the
        /// direction comes from where the wearer looks (toward ②), then snaps to the walls.
        /// </summary>
        public (string ko, string en) SetOriginHere()
        {
            var plan = FloorPlanData.Current;
            var cam = m_Guide.ViewCamera.transform;
            var feet = new Vector3(cam.position.x, cam.position.y - m_Eye, cam.position.z);
            Vector3 toB;
            bool keepDirection = m_Guide.Anchored && m_Guide.TwoPointCalibrated && m_Guide.FloorOffset == 0
                                 && m_Guide.ViewedLevel == plan.Level && Usable(plan.Level) != null;
            if (keepDirection)
            {
                toB = m_Guide.MapToWorld(plan.MarkB, 0f) - m_Guide.MapToWorld(plan.MarkA, 0f);
            }
            else
            {
                var fwd = Vector3.ProjectOnPlane(cam.forward, Vector3.up);
                if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.ProjectOnPlane(cam.up, Vector3.up);
                float ppm = plan.PixelsPerMeter;
                var own = Usable(plan.Level);
                if (own != null) ppm = FitFloor(own).ppm;
                toB = fwd.normalized * (Vector2.Distance(plan.MarkA, plan.MarkB) / ppm);
            }
            toB.y = 0f;

            PlaceFloor(plan, feet, plan.MarkA, feet + toB, plan.MarkB);
            Log("origin set " + plan.Name + (keepDirection ? " (kept direction)" : " (facing)"));
            // With the facing direction, the walls still turn the plan a little: learn the QR after that.
            bool qr = QrOrigin.Instance != null && (keepDirection
                ? QrOrigin.Instance.LearnIfVisible(plan) > 0
                : QrOrigin.Instance.LearnAfterWallSnap(plan));
            string qrKo = !qr ? "" : keepDirection ? " 보이는 QR 코드도 등록했어요." : " 벽 맞춤이 끝나면 보이는 QR 코드도 등록할게요.";
            if (keepDirection)
            {
                m_Guide.ShowHeard(plan.Name + " 원점 맞춤 √ (방향 유지)" + (qr ? " · QR 등록 √" : ""));
                return (string.Format("{0} 원점을 여기로 맞췄어요. 방향은 그대로 두었어요.{1}", plan.Name, qrKo),
                        "Origin set here. Direction kept.");
            }
            m_Guide.RequestWallAlign();   // small (≤20°) snap of the facing direction to the real walls
            m_Guide.ShowHeard(plan.Name + " 원점 맞춤 √ (바라보는 방향)" + (qr ? " · QR은 벽 맞춤 후 등록" : ""));
            return (string.Format("{0} 원점을 여기로 맞췄어요. 방향은 바라보는 쪽으로 맞추고 벽에 맞춰 다듬을게요.{1}", plan.Name, qrKo),
                    "Origin set here, facing where you look.");
        }

        /// <summary>
        /// Start a floor over from two world points (on its floor) and their map points: both become
        /// anchored reference points, hand corrections are dropped, and the plan is placed at once.
        /// </summary>
        public void PlaceFloor(FloorPlan plan, Vector3 w1, Vector2 m1, Vector3 w2, Vector2 m2)
        {
            var f = GetOrCreate(plan);
            ClearFloor(f);
            f.saved.time = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            f.saved.yOffset = 0f;
            w2.y = w1.y;
            MakePoint(f, m1, w1);
            MakePoint(f, m2, w2);
            m_RefLevel = plan.Level;
            m_Corr.Remove(plan.Level); Unhold();
            m_Level = plan.Level;
            Save();
            Unhold();
            if (Placement(plan.Level, out var p, out var a1, out var b1, out var a2, out var b2, out var floorY))
            {
                m_Applying = true;
                m_Guide.ApplyPair(p, a1, b1, a2, b2, floorY);
                m_Applying = false;
                LockHere();
            }
        }

        /// <summary>Remove the most recently added reference point of the current floor.</summary>
        public (string ko, string en) RemoveLastPoint()
        {
            if (!m_Floors.TryGetValue(FloorPlanData.Current.Level, out var f) || f.points.Count == 0)
                return ("지울 기준점이 없어요.", "There is no point to remove.");
            var p = f.points[f.points.Count - 1];
            DropPoint(p);
            f.points.RemoveAt(f.points.Count - 1);
            m_Corr.Remove(f.saved.level); Unhold();
            Save();
            return f.ReadyCount >= 2
                ? (string.Format("마지막 기준점을 지웠어요. 남은 기준점은 {0}개예요.", f.ReadyCount), "Last point removed.")
                : ("마지막 기준점을 지웠어요. 기준점이 하나 더 필요해요.", "Last point removed. One more point is needed.");
        }

        /// <summary>Forget every floor's calibration (and its saved anchors).</summary>
        public void ClearAll()
        {
            foreach (var f in m_Floors.Values) ClearFloor(f);
            m_Floors.Clear();
            m_Corr.Clear();
            Save();
            m_Level = int.MinValue;
        }

        // Least-squares similarity (rotation, scale, shift) from world (x, z) to map pixels.
        static Fit FitFloor(Floor f)
        {
            var fit = new Fit();
            int n = 0;
            foreach (var p in f.points) if (p.Ready) { fit.w0 += p.t.position; fit.m0 += p.Map; n++; }
            fit.w0 /= n; fit.m0 /= n;
            float sx = 0f, sy = 0f, ww = 0f;
            foreach (var p in f.points)
            {
                if (!p.Ready) continue;
                var dw = new Vector2(p.t.position.x - fit.w0.x, p.t.position.z - fit.w0.z);
                var dm = p.Map - fit.m0;
                float wgt = dw.magnitude * dm.magnitude;
                float delta = (Mathf.Atan2(dm.x, -dm.y) - Mathf.Atan2(dw.x, dw.y));
                sx += wgt * Mathf.Cos(delta); sy += wgt * Mathf.Sin(delta);
                ww += dw.sqrMagnitude;
            }
            fit.heading = Mathf.Atan2(sy, sx) * Mathf.Rad2Deg;
            fit.ppm = Mathf.Sqrt(sx * sx + sy * sy) / Mathf.Max(ww, 1e-6f);
            float e2 = 0f;
            foreach (var p in f.points) if (p.Ready) e2 += (fit.ToMap(p.t.position) - p.Map).sqrMagnitude;
            fit.rms = Mathf.Sqrt(e2 / n) / Mathf.Max(fit.ppm, 1e-3f);
            return fit;
        }

        // ---- hand corrections ----------------------------------------------------------------------

        static Vector2 Mul(Vector2 a, Vector2 b) => new Vector2(a.x * b.x - a.y * b.y, a.x * b.y + a.y * b.x);
        static Vector2 Div(Vector2 a, Vector2 b) { float d = b.sqrMagnitude; return new Vector2((a.x * b.x + a.y * b.y) / d, (a.y * b.x - a.x * b.y) / d); }

        Vector2 Corrected(int level, Vector2 map)
        {
            if (!m_Corr.TryGetValue(level, out var c)) return map;
            return Mul(new Vector2(c.ar, c.ai), map) + new Vector2(c.br, c.bi);
        }

        // The guide's plan was turned / moved / scaled by hand: keep that as this floor's correction.
        void OnManualAdjust()
        {
            if (m_Applying || m_Level == int.MinValue || !Placement(m_Level, out var plan, out var w1, out var u1, out var w2, out var u2, out _, false)) return;
            var v1 = m_Guide.WorldToMap(w1);
            var v2 = m_Guide.WorldToMap(w2);
            var a = Div(v2 - v1, u2 - u1);
            var b = v1 - Mul(a, u1);
            m_Corr[m_Level] = new Correction { level = m_Level, ar = a.x, ai = a.y, br = b.x, bi = b.y }; Unhold();
            Save();
        }

        // ---- floor height --------------------------------------------------------------------------

        float BaseY(Floor f)
        {
            // Outdoor corner points stand on the ground outside, which slopes (1F has doors out to the
            // ground on the east side): they give the floor's height only until it is marked inside.
            float y = 0f; int n = 0;
            foreach (var p in f.points) if (p.Ready && !p.saved.outside) { y += p.t.position.y; n++; }
            if (n == 0) foreach (var p in f.points) if (p.Ready) { y += p.t.position.y; n++; }
            return n > 0 ? y / n : 0f;
        }

        float FloorY(Floor f) => BaseY(f) + f.saved.yOffset;

        void OnFloorMeasured(float y)
        {
            var f = Usable(m_Level);
            if (f == null) return;
            float err = y - FloorY(f);
            if (Mathf.Abs(err) > 0.3f) return;   // stairs / another surface
            f.saved.yOffset += err * 0.2f;
            if (Mathf.Abs(err) > 0.02f && m_SaveAt < 0f) m_SaveAt = Time.time + 10f;
        }

        // ---- persistence ---------------------------------------------------------------------------

        void LoadSaved()
        {
            try
            {
                if (!File.Exists(SavePath)) return;
                var all = JsonUtility.FromJson<SavedAll>(File.ReadAllText(SavePath));
                if (all == null) return;
                bool old = all.planVersion < FloorPlan.Version;
                foreach (var s in all.floors)
                {
                    var plan = all.planVersion < 3 ? FloorPlanData.FromOldLevel(s.level) : FloorPlanData.FindLevel(s.level);
                    if (plan == null) continue;
                    s.level = plan.Level; s.floor = plan.Name;
                    if (all.planVersion < 2)
                        foreach (var sp in s.points)
                        {
                            // Saved on the unscaled sign: move the point onto the fitted plan.
                            var m = plan.SketchToMap(new Vector2(sp.mx, sp.my));
                            sp.mx = m.x; sp.my = m.y;
                        }
                    var f = new Floor { saved = s };
                    foreach (var sp in s.points) f.points.Add(new Point { saved = sp });   // wait for their anchors
                    m_Floors[s.level] = f;
                    if (s.eye > 1.0f && s.eye < 2.1f) m_Eye = s.eye;
                }
                // 1.0.21 named new anchors by level, so a new floor could reuse an older floor's anchor
                // name (both then load the same anchor). Keep a shared name only on the floor marked last.
                var owner = new Dictionary<string, Floor>();
                var shared = new HashSet<string>();
                foreach (var f in m_Floors.Values)
                    foreach (var p in f.points)
                    {
                        if (owner.TryGetValue(p.saved.name, out var o))
                        {
                            shared.Add(p.saved.name);
                            if (string.CompareOrdinal(f.saved.time, o.saved.time) > 0) owner[p.saved.name] = f;
                        }
                        else owner[p.saved.name] = f;
                    }
                foreach (var f in m_Floors.Values)
                {
                    int before = f.points.Count;
                    f.points.RemoveAll(p => shared.Contains(p.saved.name) && owner[p.saved.name] != f);
                    f.saved.points.RemoveAll(sp => shared.Contains(sp.name) && owner[sp.name] != f);
                    if (f.points.Count != before) { Log("dropped " + (before - f.points.Count) + " points of " + f.saved.floor + " (anchor shared with another floor)"); m_SaveAt = Time.time + 1f; }
                }
                // Hand corrections were made against the unscaled sign: they no longer apply.
                if (!old) foreach (var c in all.corrections) m_Corr[c.level] = c;
                if (old) { Log("calibration moved onto the fitted plans (v" + FloorPlan.Version + ")"); m_SaveAt = Time.time + 1f; }
            }
            catch (Exception e) { Debug.LogWarning("Calibration file: " + e.Message); }
        }

        void Save()
        {
            m_SaveAt = -1f;
            try
            {
                var all = new SavedAll { planVersion = FloorPlan.Version };
                foreach (var f in m_Floors.Values)
                {
                    f.saved.points.Clear();
                    foreach (var p in f.points) f.saved.points.Add(p.saved);
                    all.floors.Add(f.saved);
                }
                all.corrections.AddRange(m_Corr.Values);
                File.WriteAllText(SavePath, JsonUtility.ToJson(all, true));
            }
            catch (Exception e) { Debug.LogWarning("Calibration not saved: " + e.Message); }
        }

        // ---- which floor, and placing it --------------------------------------------------------------

        Floor Usable(int level) => m_Floors.TryGetValue(level, out var f) && f.ReadyCount >= 2 && Trusted(f) ? f : null;

        int m_RefLevel = int.MinValue;   // floor marked in this session: the others' heights are checked against it

        // ---- lock ("도면 고정") -----------------------------------------------------------------------
        // Re-placing the plan every frame from the anchors (which HoloLens keeps refining), nudging it to
        // the walls and bending it through 3+ points made the 3D lines twist after a good mark. Locked:
        // the building stays exactly where the last mark put it; walking to another floor switches the plan
        // to that floor's own marks if it has any, else keeps the pose (that floor's height). On by default;
        // every new mark re-locks.
        const string k_LockKey = "Plan.Locked";
        bool m_PlacedOnce;               // this session's pose exists (lock keeps it)

        public bool Locked
        {
            get => PlayerPrefs.GetInt(k_LockKey, 1) == 1;
            set { PlayerPrefs.SetInt(k_LockKey, value ? 1 : 0); if (!value) Unhold(); }
        }

        bool LockActive => Locked && m_PlacedOnce && m_Guide != null && m_Guide.Anchored && Time.time >= m_SettleUntil;
        bool m_MarkedThisSession;        // marked / QR'd by hand in this session: restored anchors don't move it
        float m_SettleUntil;

        /// <summary>The plan has a real pose (marked, QR, or restored from saved anchors), not just the start guess.</summary>
        public bool Placed => PoseSet && (PositionGuard.Instance == null || !PositionGuard.Instance.Slipped);

        /// <summary>The plan was given a real pose this session, whether or not it has slipped since (PositionGuard).</summary>
        public bool PoseSet => m_PlacedOnce && m_Guide != null && m_Guide.Anchored;

        /// <summary>Not locked: the plan is re-placed from the saved anchors all the time.</summary>
        public bool FollowsAnchors => !LockActive && Usable(m_Level) != null;

        // Just marked: the plan is where the wearer put it. Keep it there.
        void LockHere()
        {
            m_PlacedOnce = true;
            m_MarkedThisSession = true;
            if (PositionGuard.Instance != null) PositionGuard.Instance.Clear();
            m_SettleUntil = 0f;
            Locked = true;
        }

        // Locked: only follow the wearer to another floor (same building pose).
        void KeepLocked(float spacing)
        {
            var p = FloorPlanData.FindLevel(m_Level);
            if (p == null || (FloorPlanData.Current == p && m_Guide.PhysicalLevel == m_Level)) return;
            // This floor has its own marks: put it where they are (2026-12-15: marked 3F and 4F, back on 3F the
            // plan kept 4F's pose and had to be turned and moved by hand). Its anchors place it once; then it
            // stays locked until the next floor change.
            if (Usable(m_Level) != null && Placement(m_Level, out var ownPlan, out var w1, out var m1, out var w2, out var m2, out var ownY))
            {
                Steady(ownPlan, ref w1, ref m1, ref w2, ref m2, ref ownY);
                m_Applying = true;
                m_Guide.ApplyPair(ownPlan, w1, m1, w2, m2, ownY);
                m_Applying = false;
                if (PositionGuard.Instance != null) PositionGuard.Instance.Clear();
                Log("locked: " + ownPlan.Name + " placed from its own marks");
                return;
            }
            float y = m_Guide.FloorY + (m_Level - m_Guide.PhysicalLevel) * spacing;
            if (m_DeclaredLevel != int.MinValue) y = DeclaredFloorY(m_Level, spacing);
            else if (Usable(m_Level) is Floor own) y = FloorY(own);
            m_Guide.SetStandingFloor(p.Name, y);
        }

        // "I am on this floor" (floor picker): floors are then counted up / down from here by height,
        // whatever the saved anchors say about heights (the lobby is taller than the other storeys, and
        // anchors from other sessions can come back at the wrong height).
        int m_DeclaredLevel = int.MinValue;
        float m_DeclaredFeet;

        /// <summary>The wearer says which floor they stand on now.</summary>
        public void DeclareLevel(int level)
        {
            if (m_Guide == null || m_Guide.ViewCamera == null) return;
            m_DeclaredLevel = level;
            m_DeclaredFeet = m_Guide.ViewCamera.transform.position.y - m_Eye;
            m_Level = level;
            m_AnnouncedLevel = level;
            Unhold();
            var plan = FloorPlanData.FindLevel(level);
            if (plan != null) m_Guide.SetStandingFloor(plan.Name);
            Log("declared " + (plan != null ? plan.Name : level.ToString()));
        }

        /// <summary>Back to automatic: the floor follows the saved anchors' heights.</summary>
        public void ClearDeclaredLevel() { m_DeclaredLevel = int.MinValue; m_Level = int.MinValue; Unhold(); }

        public bool LevelDeclared => m_DeclaredLevel != int.MinValue;

        float DeclaredFloorY(int level, float spacing) => m_DeclaredFeet + (level - m_DeclaredLevel) * spacing;

        // A single bad head height (HoloLens finding its place again) must not change the floor: that closed the
        // inspection and dropped its results (2026-12-11). Believe another floor only after it held for a while.
        const float k_FloorSeconds = 2f;
        int m_WantLevel = int.MinValue;
        float m_WantSince;
        // ---- floor mix-ups -------------------------------------------------------------------------------
        // 3F and 4F look alike: HoloLens sometimes snaps into the other floor's part of its map, the head
        // then jumps 10-12 m and 3.5-4.7 m up or down in one frame (2026-12-15 22:13 and 22:14), and the
        // height said "another floor" while the wearer stood in a room. Real floor changes go through the
        // stairs (or the lift) and the height changes gradually. After such a jump away from the stairs the
        // floor is held until the wearer is at the stairs / lift again or the height agrees with it again.
        int m_HeldFloor = int.MinValue;

        /// <summary>PositionGuard: the head jumped by dy (m) in height while HoloLens kept tracking.</summary>
        public void HeightJumped(float dy)
        {
            if (Mathf.Abs(dy) < 2f || m_Level == int.MinValue || AtStairs()) return;
            if (m_HeldFloor == int.MinValue) m_HeldFloor = m_Level;
            Log(string.Format("height jump {0:0.0} m away from the stairs: floor held at {1}", dy, m_HeldFloor));
            ContextRecorder.Log("floor_held", "dy", dy, "level", m_HeldFloor);
        }

        /// <summary>The wearer is in a stairwell or the lift, or within 4 m of a staircase (plan of this floor).</summary>
        bool AtStairs()
        {
            if (m_Guide == null) return true;
            var plan = FloorPlanData.Current;
            var here = m_Guide.CurrentMapPosition;
            int r = plan.RoomAt(here);
            if (r >= 0 && (plan.Rooms[r].Name.Contains("계단") || plan.Rooms[r].Name.Contains("엘리베이터"))) return true;
            if (plan.Exits != null)
                for (int i = 0; i < plan.Exits.Length; i++)
                    if (plan.ExitNames[i].Contains("계단") && (plan.Nodes[plan.Exits[i]] - here).magnitude < 4f * FloorPlanData.MapPixelsPerMeter) return true;
            return false;
        }

        int HeldLevel(int want)
        {
            want = ClampLevel(want);
            if (want == m_Level) { m_WantLevel = int.MinValue; if (m_HeldFloor == m_Level) m_HeldFloor = int.MinValue; return m_Level; }
            if (m_HeldFloor != int.MinValue)
            {
                if (want == m_HeldFloor || AtStairs()) { m_HeldFloor = int.MinValue; Log("floor hold released"); }
                else { m_WantLevel = int.MinValue; return m_Level; }
            }
            if (want != m_WantLevel || (PositionGuard.Instance != null && PositionGuard.Instance.Settling)) { m_WantLevel = want; m_WantSince = Time.time; }
            return Time.time - m_WantSince >= k_FloorSeconds ? want : m_Level;
        }

        int ClampLevel(int level)
        {
            int lo = int.MaxValue, hi = int.MinValue;
            foreach (var p in FloorPlanData.All) { lo = Mathf.Min(lo, p.Level); hi = Mathf.Max(hi, p.Level); }
            return Mathf.Clamp(level, lo, hi);
        }

        int m_AnnouncedLevel = int.MinValue;

        // Walked to another floor: say so (the plan has switched under the wearer).
        void AnnounceLevel()
        {
            if (m_Level == m_AnnouncedLevel || m_Level == int.MinValue) return;
            bool first = m_AnnouncedLevel == int.MinValue;
            m_AnnouncedLevel = m_Level;
            if (first) return;
            var p = FloorPlanData.FindLevel(m_Level);
            if (p == null) return;
            m_Guide.ShowHeard(p.Name + " 도착 → 도면을 " + p.Name + "(으)로 바꿨어요");
            if (VoiceFeedback.Instance != null) VoiceFeedback.Instance.Say(p.Name + " 도면으로 바꿨어요.", "Now on " + p.Name + ".");
        }

        // The floor the others' heights are checked against: marked this session, else the latest marked.
        Floor Reference()
        {
            if (m_RefLevel != int.MinValue && m_Floors.TryGetValue(m_RefLevel, out var r) && r.ReadyCount >= 2) return r;
            Floor best = null;
            foreach (var f in m_Floors.Values)
                if (f.ReadyCount >= 2 && (best == null || string.CompareOrdinal(f.saved.time, best.saved.time) > 0)) best = f;
            return best;
        }

        // A floor whose saved anchors came back at a height that doesn't fit the reference floor (stale
        // anchors, or two floors on one anchor) would put the wearer on the wrong floor: ignore it.
        bool Trusted(Floor f)
        {
            if (f.ReadyCount < 2) return false;
            var r = Reference();
            if (r == null || r == f || r.saved.level == f.saved.level) return true;
            float perLevel = (FloorY(f) - FloorY(r)) / (f.saved.level - r.saved.level);
            return perLevel > 2.5f && perLevel < 6f;
        }

        float Spacing()
        {
            Floor lo = null, hi = null;
            foreach (var f in m_Floors.Values)
            {
                if (!Trusted(f)) continue;
                if (lo == null || f.saved.level < lo.saved.level) lo = f;
                if (hi == null || f.saved.level > hi.saved.level) hi = f;
            }
            if (lo != null && hi != lo)
            {
                float s = (FloorY(hi) - FloorY(lo)) / (hi.saved.level - lo.saved.level);
                if (s > 2.5f && s < 6f) return s;
            }
            return m_DefaultFloorSpacing;
        }

        Floor Nearest(int level)
        {
            Floor best = null;
            foreach (var f in m_Floors.Values)
            {
                if (!Trusted(f)) continue;
                if (best == null || Mathf.Abs(f.saved.level - level) < Mathf.Abs(best.saved.level - level)) best = f;
            }
            return best;
        }

        float FloorYOf(int level, Floor near, float spacing)
        {
            var own = Usable(level);
            return own != null ? FloorY(own) : FloorY(near) + (level - near.saved.level) * spacing;
        }

        // Two world points of a level and their map points (fit, then the floor's hand correction).
        bool Placement(int level, out FloorPlan plan, out Vector3 w1, out Vector2 m1, out Vector3 w2, out Vector2 m2, out float floorY, bool corrected = true)
        {
            plan = FloorPlanData.FindLevel(level);
            w1 = w2 = Vector3.zero; m1 = m2 = Vector2.zero; floorY = 0f;
            var near = Nearest(level);
            if (plan == null || near == null) return false;
            var fit = FitFloor(near);
            w1 = fit.w0;
            w2 = fit.w0 + new Vector3(4f, 0f, 0f);
            m1 = fit.ToMap(w1);
            m2 = fit.ToMap(w2);
            if (near.saved.level != level)
            {
                // Estimated from another floor: line the plans up through their stair spots.
                var from = FloorPlanData.FindLevel(near.saved.level);
                m1 = FloorPlanData.MapBetween(from, plan, m1);
                m2 = FloorPlanData.MapBetween(from, plan, m2);
            }
            if (corrected) { m1 = Corrected(level, m1); m2 = Corrected(level, m2); }
            floorY = FloorYOf(level, near, Spacing());
            return true;
        }

        void Update()
        {
            if (m_SaveAt > 0f && Time.time > m_SaveAt) Save();
            if (AnchorsAvailable)
                foreach (var f in m_Floors.Values)
                    foreach (var p in f.points)
                        if (p.t != null && p.ar == null)
                        {
                            try { p.ar = p.t.gameObject.AddComponent<ARAnchor>(); Persist(p); }
                            catch (Exception e) { Log("late anchor: " + e.Message); }
                        }
            if (m_Guide == null || m_Guide.ViewCamera == null) return;
            if (m_StoreNote == "저장된 위치 찾는 중" && m_StoreAskedAt > 0f && Time.time - m_StoreAskedAt > 25f)
            {
                m_StoreNote = "저장된 위치를 아직 못 찾음 · 처음 찍은 곳 근처를 천천히 둘러보기 (안 되면 다시 찍기)";
                Log("saved anchors not found after 25 s");
            }
            UpdateNote();
            if (m_DeclaredLevel != int.MinValue) { UpdateDeclared(); return; }
            var anyFloor = Nearest(m_Level == int.MinValue ? m_Guide.PhysicalLevel : m_Level);
            if (anyFloor == null) { m_Guide.ClearWarp(); return; }   // nothing marked (yet): FloorGuide's own placement

            float spacing = Spacing();
            float feet = m_Guide.ViewCamera.transform.position.y - m_Eye;
            float baseY = FloorY(anyFloor);

            // Floor under the wearer, with hysteresis so the plan doesn't flicker on the stairs.
            if (m_Level == int.MinValue) m_Level = anyFloor.saved.level + Mathf.RoundToInt((feet - baseY) / spacing);
            if (Mathf.Abs(feet - FloorYOf(m_Level, anyFloor, spacing)) > spacing * 0.5f + m_SwitchMargin)
                m_Level = HeldLevel(anyFloor.saved.level + Mathf.RoundToInt((feet - baseY) / spacing));
            else m_WantLevel = int.MinValue;

            m_Level = ClampLevel(m_Level);
            AnnounceLevel();
            m_Guide.PoseLocked = LockActive;

            // The wearer is looking at another floor ("floor up"): leave it.
            if (m_Guide.FloorOffset != 0) return;
            if (LockActive) { KeepLocked(spacing); return; }
            if (!Placement(m_Level, out var plan, out var w1, out var m1, out var w2, out var m2, out var floorY)) return;
            Steady(plan, ref w1, ref m1, ref w2, ref m2, ref floorY);
            m_Applying = true;
            m_Guide.ApplyPair(plan, w1, m1, w2, m2, floorY);
            m_Applying = false;
            UpdateWarp();
            m_PlacedOnce = true;
        }

        // The floor was picked by hand: count storeys from that height.
        void UpdateDeclared()
        {
            float spacing = Spacing();
            float feet = m_Guide.ViewCamera.transform.position.y - m_Eye;
            if (m_Level == int.MinValue) m_Level = m_DeclaredLevel;
            if (Mathf.Abs(feet - DeclaredFloorY(m_Level, spacing)) > spacing * 0.5f + m_SwitchMargin)
                m_Level = HeldLevel(m_DeclaredLevel + Mathf.RoundToInt((feet - m_DeclaredFeet) / spacing));
            else m_WantLevel = int.MinValue;
            AnnounceLevel();
            m_Guide.PoseLocked = LockActive;
            if (m_Guide.FloorOffset != 0) return;   // looking at another floor
            if (LockActive) { KeepLocked(spacing); return; }

            if (Nearest(m_Level) == null)
            {
                // Nothing marked yet: keep FloorGuide's own placement, just show the right floor.
                var p = FloorPlanData.FindLevel(m_Level);
                if (p != null && (m_Guide.PhysicalLevel != m_Level || FloorPlanData.Current != p)) m_Guide.SetStandingFloor(p.Name);
                m_Guide.ClearWarp();
                return;
            }
            if (!Placement(m_Level, out var plan, out var w1, out var m1, out var w2, out var m2, out var floorY)) return;
            float est = DeclaredFloorY(m_Level, spacing);
            if (Mathf.Abs(floorY - est) > 0.8f) floorY = est;   // anchors' height doesn't fit: use the counted one
            Steady(plan, ref w1, ref m1, ref w2, ref m2, ref floorY);
            m_Applying = true;
            m_Guide.ApplyPair(plan, w1, m1, w2, m2, floorY);
            m_Applying = false;
            UpdateWarp();
            m_PlacedOnce = true;
        }

        // ---- steadiness ----------------------------------------------------------------------------
        // Anchor poses wobble by a few centimeters as HoloLens refines its map (more for an anchor far
        // away), and the mesh floor height by a few millimeters. Following that every frame made the plan
        // shake. Instead: hold the plan where it is while the anchors stay within a few cm of the held
        // pose, and when they really moved, glide there over about a second. A big jump (relocalized,
        // re-marked, hand-corrected) is taken at once.
        const float k_HoldMeters = 0.04f;    // anchor wobble smaller than this is ignored
        const float k_HoldHeight = 0.025f;
        const float k_JumpMeters = 0.5f;     // bigger moves are applied at once
        const float k_GlideSeconds = 0.5f;
        bool m_Held;
        int m_HeldLevel = int.MinValue;
        Vector3 m_GoalA, m_GoalB, m_ShownA, m_ShownB;
        float m_GoalY, m_ShownY;

        /// <summary>Drop the held pose: the next placement is applied at once.</summary>
        void Unhold()
        {
            m_Held = false;
            if (m_Guide != null) m_Guide.ResetLiveCorrection();   // the walls' nudge starts over from the new calibration
        }

        // Replace the placement (two world/map pairs) by the steadied one, expressed at the floor's two
        // fixed spots (MarkA, MarkB) so it doesn't depend on how the fit picked its points.
        void Steady(FloorPlan plan, ref Vector3 w1, ref Vector2 m1, ref Vector3 w2, ref Vector2 m2, ref float floorY)
        {
            var a = PairToWorld(w1, m1, w2, m2, plan.MarkA);
            var b = PairToWorld(w1, m1, w2, m2, plan.MarkB);
            float move = Mathf.Max(Vector3.Distance(a, m_GoalA), Vector3.Distance(b, m_GoalB));
            if (!m_Held || m_HeldLevel != plan.Level || move > k_JumpMeters)
            {
                m_GoalA = m_ShownA = a; m_GoalB = m_ShownB = b; m_GoalY = m_ShownY = floorY;
                m_HeldLevel = plan.Level;
                m_Held = true;
            }
            else
            {
                if (move > k_HoldMeters) { m_GoalA = a; m_GoalB = b; }
                if (Mathf.Abs(floorY - m_GoalY) > k_HoldHeight) m_GoalY = floorY;
                float k = 1f - Mathf.Exp(-Time.deltaTime / k_GlideSeconds);
                m_ShownA = Vector3.Lerp(m_ShownA, m_GoalA, k);
                m_ShownB = Vector3.Lerp(m_ShownB, m_GoalB, k);
                m_ShownY = Mathf.Lerp(m_ShownY, m_GoalY, k);
                // close enough: land exactly, so the plan stops rebuilding
                if ((m_ShownA - m_GoalA).sqrMagnitude < 1e-6f && (m_ShownB - m_GoalB).sqrMagnitude < 1e-6f) { m_ShownA = m_GoalA; m_ShownB = m_GoalB; }
                if (Mathf.Abs(m_ShownY - m_GoalY) < 1e-3f) m_ShownY = m_GoalY;
            }
            w1 = m_ShownA; m1 = plan.MarkA;
            w2 = m_ShownB; m2 = plan.MarkB;
            floorY = m_ShownY;
        }

        // World (x, z) of map point p under the similarity that takes m1 to w1 and m2 to w2
        // (map y points down, hence the flip).
        static Vector3 PairToWorld(Vector3 w1, Vector2 m1, Vector3 w2, Vector2 m2, Vector2 p)
        {
            float mx = m2.x - m1.x, my = -(m2.y - m1.y);
            float wx = w2.x - w1.x, wz = w2.z - w1.z;
            float d = mx * mx + my * my;
            if (d < 1e-8f) return w1;
            float ar = (wx * mx + wz * my) / d, ai = (wz * mx - wx * my) / d;   // a = w / m
            float px = p.x - m1.x, py = -(p.y - m1.y);
            return new Vector3(w1.x + ar * px - ai * py, w1.y, w1.z + ar * py + ai * px);
        }

        readonly List<Vector2> m_WarpMap = new List<Vector2>();
        readonly List<Vector3> m_WarpWorld = new List<Vector3>();

        // 3+ points on the floor the wearer stands on: bend the plan to all of them.
        void UpdateWarp()
        {
            var own = Usable(m_Level);
            if (own == null || own.ReadyCount < 3) { m_Guide.ClearWarp(); return; }
            m_WarpMap.Clear(); m_WarpWorld.Clear();
            foreach (var p in own.points)
                if (p.Ready) { m_WarpMap.Add(p.Map); m_WarpWorld.Add(p.t.position); }
            m_Guide.SetWarp(m_Level, m_WarpMap, m_WarpWorld);
        }

        float m_NextNote;

        void UpdateNote()
        {
            if (Time.time < m_NextNote) return;
            m_NextNote = Time.time + 0.5f;
            var parts = new List<string>();
            foreach (var p in FloorPlanData.All)
            {
                string state;
                if (m_Floors.TryGetValue(p.Level, out var f) && f.ReadyCount >= 2 && !Trusted(f)) state = "※높이 안 맞음 (다시 찍기)";
                else if (f != null && f.ReadyCount >= 2)
                {
                    int anchored = 0;
                    foreach (var pt in f.points) if (pt.ar != null && pt.ar.trackingState != TrackingState.None) anchored++;
                    state = f.ReadyCount >= 3
                        ? string.Format("√{0}점 점마다 맞춤 앵커{1}", f.ReadyCount, anchored)
                        : string.Format("√{0}점 ±{1:0.0}m 앵커{2}", f.ReadyCount, FitFloor(f).rms, anchored);
                }
                else if (f != null && f.points.Count > f.ReadyCount) state = "찾는 중";
                else state = "추정";
                if (m_Corr.ContainsKey(p.Level)) state += "·수동";
                parts.Add(p.Name + " " + state);
            }
            bool estimated = m_Level != int.MinValue && FloorPlanData.FindLevel(m_Level) != null && Usable(m_Level) == null && Nearest(m_Level) != null;
            m_Guide.BuildingNote = "층별 보정: " + string.Join("  ", parts)
                + (estimated ? string.Format(" · {0}층은 기준점1·2를 찍으면 정확해져요", m_Level) : "")
                + (LockActive ? " · 도면 고정됨" : Locked ? "" : " · 고정 풀림 (계속 맞춤)")
                + (string.IsNullOrEmpty(m_StoreNote) ? "" : " · " + m_StoreNote)
                + (QrOrigin.Instance != null && QrOrigin.Instance.Note.Length > 0 ? " · " + QrOrigin.Instance.Note : "");
        }

        /// <summary>Floor the wearer is on (from head height), or the guide's level before any mark.</summary>
        public int CurrentLevel => m_Level == int.MinValue ? m_Guide.PhysicalLevel : m_Level;
        public bool IsMarked(int level) => Usable(level) != null;
    }
}
