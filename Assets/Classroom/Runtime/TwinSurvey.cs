// 트윈 실측 (building twin survey): while the evacuation guide (EvacMode) has the floor you stand on
// lined up by its two reference points (① ②), the real walls HoloLens sees are recorded for the
// building twin (HoloClassroom/Build Building Twin: BuildingTwinSetup + TwinCalibration).
//   - Holographic Remoting only (the editor): the app then runs on this PC, so the files land here,
//     where the twin is built. In an installed build this turns itself off (no way to get the files).
//   - One file per run: Application.persistentDataPath/TwinSurvey/survey_<yyyyMMdd_HHmmss>.json
//   - Per floor, in that floor's plan pixels at the true scale (1 m = plan.PixelsPerMeter px, with ①
//     = plan.MarkA held fixed): vertical surfaces 1.4-2.3 m above the floor (above desks and monitors,
//     below the ceiling) within 6 m of the wearer, pooled in 10 cm cells (area, and the area-weighted
//     direction of the surface normal as a doubled angle, so a wall's two faces agree), plus the path.
//   - Walls are placed with the guide's two-point fit only (FloorGuide.RigidWorldToMap): its live
//     nudging toward the walls (and its bend between extra reference points) is left out, so what the
//     plan gets wrong shows up here instead of being absorbed.
// The guide is jun's code (Assets/FlyingDragon, not edited from here): its private fit is read by
// reflection, the way EvacMode sets its fields.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using FlyingDragon;
using UnityEngine;

namespace HoloClassroom
{
    public class TwinSurvey : MonoBehaviour
    {
        public const string FolderName = "TwinSurvey";
        public const float CellMeters = 0.1f;
        const float BandLo = 1.4f, BandHi = 2.3f;       // m above the floor
        const float Reach = 6f;                         // m around the wearer
        const float MaxNormalY = 0.25f;                 // steeper than ~75 deg counts as a wall
        const float RereadSeconds = 8f;                 // a mesh piece is read again after this
        const int TrianglesPerFrame = 20000;
        const float SaveSeconds = 15f;
        const float PathStepMeters = 1f;

        [Serializable]
        public class Floor
        {
            public string floor;
            public int planVersion;
            public float ppm;                                   // plan px per real meter
            public float cell;                                  // cell size (m)
            public float markX, markY;                          // ① (plan.MarkA): where the frame is held
            public List<float> cells = new List<float>();       // 5 per cell: ix, iy, area m², area·cos 2θ, area·sin 2θ
            public List<float> path = new List<float>();        // 2 per point: plan x, y
        }

        [Serializable]
        public class Session
        {
            public string started;
            public List<Floor> floors = new List<Floor>();
        }

        public static string Folder => Path.Combine(Application.persistentDataPath, FolderName);
        public static TwinSurvey Instance { get; private set; }
        /// <summary>One line for the dev console.</summary>
        public string Note { get; private set; } = "";

        class Acc
        {
            public Floor saved;
            public readonly Dictionary<long, Vector3> cells = new Dictionary<long, Vector3>();   // area, Σcos, Σsin
            public Vector2 last;
            public bool hasLast;
            public float walked;
        }

        FloorGuide guide;
        SpatialMeshView meshView;
        Func<Vector3, Vector2> rigid;                   // FloorGuide.RigidWorldToMap
        FieldInfo ppmField, meshesField;                // FloorGuide.m_PixelsPerMeter, SpatialMeshView.m_Meshes
        readonly Dictionary<string, Acc> floors = new Dictionary<string, Acc>();
        readonly Dictionary<MeshFilter, float> readAt = new Dictionary<MeshFilter, float>();
        readonly List<MeshFilter> pieces = new List<MeshFilter>();
        readonly List<Vector3> v = new List<Vector3>();
        readonly List<int> t = new List<int>();
        int next;
        string file, started;
        bool dirty;
        float nextSave;

        // this frame's world (x, z) -> plan px: o + ex·x + ez·z (the guide's fit is a similarity)
        Vector2 o, ex, ez;

        // what is read from jun's guide (private there)
        const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        static MethodInfo RigidMethod => typeof(FloorGuide).GetMethod("RigidWorldToMap", Hidden, null, new[] { typeof(Vector3) }, null);
        static FieldInfo PpmField => typeof(FloorGuide).GetField("m_PixelsPerMeter", Hidden);
        static FieldInfo MeshesField => typeof(SpatialMeshView).GetField("m_Meshes", Hidden);

        /// <summary>Null while the guide still has what the survey reads; else the missing piece (check after syncing jun's code).</summary>
        public static string MissingFromGuide()
        {
            var m = RigidMethod;
            if (m == null || m.ReturnType != typeof(Vector2)) return "FloorGuide.RigidWorldToMap(Vector3)";
            if (PpmField == null || PpmField.FieldType != typeof(float)) return "FloorGuide.m_PixelsPerMeter";
            if (MeshesField == null || !typeof(IDictionary).IsAssignableFrom(MeshesField.FieldType)) return "SpatialMeshView.m_Meshes";
            return null;
        }

        void Awake() { Instance = this; }

        void Start()
        {
#if UNITY_EDITOR
            guide = FindObjectOfType<FloorGuide>();
            meshView = FindObjectOfType<SpatialMeshView>();
            string missing = MissingFromGuide();
            if (guide == null || meshView == null || missing != null)
            {
                Note = "트윈 실측 불가: " + (missing ?? "피난 안내가 안 켜짐");
                Debug.LogWarning("[TwinSurvey] " + Note);
                enabled = false;
                return;
            }
            rigid = (Func<Vector3, Vector2>)Delegate.CreateDelegate(typeof(Func<Vector3, Vector2>), guide, RigidMethod);
            ppmField = PpmField;
            meshesField = MeshesField;
#else
            enabled = false;
#endif
        }

        void Update()
        {
            var cam = guide.ViewCamera;
            if (cam == null || !guide.Anchored || !guide.TwoPointCalibrated || guide.FloorOffset != 0)
            {
                Note = "트윈 실측: 서 있는 층의 ①② 맞추면 기록 시작";
                return;
            }
            var plan = FloorPlanData.Current;
            var acc = For(plan);

            // the guide's fit, rescaled about ① from its measured px-per-meter to the plan's own
            float k = plan.PixelsPerMeter / Mathf.Max(1e-3f, (float)ppmField.GetValue(guide));
            var r0 = rigid(Vector3.zero);
            o = plan.MarkA + (r0 - plan.MarkA) * k;
            ex = (rigid(Vector3.right) - r0) * k;
            ez = (rigid(Vector3.forward) - r0) * k;

            var head = cam.transform.position;
            Walk(acc, plan, head);
            Read(acc, plan, head);
            Note = string.Format("트윈 실측 중: {0} 벽 {1}칸 · 걸은 길 {2:0} m", plan.Name, acc.cells.Count, acc.walked);
            if (dirty && Time.unscaledTime >= nextSave) Save();
        }

        Vector2 ToMap(Vector3 w) => o + ex * w.x + ez * w.z;

        Acc For(FloorPlan plan)
        {
            if (!floors.TryGetValue(plan.Name, out var acc))
            {
                acc = new Acc
                {
                    saved = new Floor
                    {
                        floor = plan.Name, planVersion = FloorPlan.Version, ppm = plan.PixelsPerMeter,
                        cell = CellMeters, markX = plan.MarkA.x, markY = plan.MarkA.y,
                    }
                };
                floors[plan.Name] = acc;
            }
            return acc;
        }

        void Walk(Acc acc, FloorPlan plan, Vector3 head)
        {
            var p = ToMap(head);
            float step = (p - acc.last).magnitude / plan.PixelsPerMeter;
            if (acc.hasLast && step < PathStepMeters) return;
            if (acc.hasLast) acc.walked += step;
            acc.last = p;
            acc.hasLast = true;
            acc.saved.path.Add(p.x);
            acc.saved.path.Add(p.y);
            dirty = true;
        }

        // A few mesh pieces near the wearer per frame, each at most once every RereadSeconds.
        void Read(Acc acc, FloorPlan plan, Vector3 head)
        {
            if (!(meshesField.GetValue(meshView) is IDictionary meshes) || meshes.Count == 0) return;
            pieces.Clear();
            foreach (var item in meshes.Values)
                if (item is MeshFilter mf && mf != null && mf.sharedMesh != null && mf.sharedMesh.vertexCount > 0) pieces.Add(mf);
            if (pieces.Count == 0) return;

            float floorY = guide.FloorY, lo = floorY + BandLo, hi = floorY + BandHi, r2 = Reach * Reach;
            float cellPx = CellMeters * plan.PixelsPerMeter;
            int budget = TrianglesPerFrame;
            for (int n = 0; n < pieces.Count && budget > 0; n++)
            {
                var mf = pieces[(next + n) % pieces.Count];
                if (readAt.TryGetValue(mf, out float at) && Time.unscaledTime - at < RereadSeconds) continue;
                var mr = mf.GetComponent<MeshRenderer>();
                if (mr != null)
                {
                    var b = mr.bounds;
                    if (b.SqrDistance(new Vector3(head.x, Mathf.Clamp(head.y, b.min.y, b.max.y), head.z)) > r2) continue;
                }
                readAt[mf] = Time.unscaledTime;

                var tr = mf.transform;
                mf.sharedMesh.GetVertices(v);
                mf.sharedMesh.GetTriangles(t, 0);
                budget -= t.Count / 3;
                for (int i = 0; i < v.Count; i++) v[i] = tr.TransformPoint(v[i]);
                for (int i = 0; i + 2 < t.Count; i += 3)
                {
                    Vector3 a = v[t[i]], b = v[t[i + 1]], c = v[t[i + 2]];
                    var nrm = Vector3.Cross(b - a, c - a);
                    float twice = nrm.magnitude;
                    if (twice < 1e-6f) continue;
                    nrm /= twice;
                    if (Mathf.Abs(nrm.y) > MaxNormalY) continue;
                    var ctr = (a + b + c) / 3f;
                    if (ctr.y < lo || ctr.y > hi) continue;
                    float dx = ctr.x - head.x, dz = ctr.z - head.z;
                    if (dx * dx + dz * dz > r2) continue;

                    var p = ToMap(ctr);
                    var d = ex * nrm.x + ez * nrm.z;                    // the normal's direction on the plan
                    float ang = 2f * Mathf.Atan2(d.y, d.x);             // doubled: a wall's two faces agree
                    float area = twice * 0.5f;
                    long key = ((long)Mathf.FloorToInt(p.x / cellPx) << 32) ^ (uint)Mathf.FloorToInt(p.y / cellPx);
                    acc.cells.TryGetValue(key, out var s);
                    acc.cells[key] = new Vector3(s.x + area, s.y + area * Mathf.Cos(ang), s.z + area * Mathf.Sin(ang));
                    dirty = true;
                }
            }
            next = (next + 1) % pieces.Count;
        }

        void Save()
        {
            dirty = false;
            nextSave = Time.unscaledTime + SaveSeconds;
            try
            {
                Directory.CreateDirectory(Folder);
                if (file == null)
                {
                    started = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                    file = Path.Combine(Folder, "survey_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".json");
                }
                var session = new Session { started = started };
                foreach (var acc in floors.Values)
                {
                    var f = acc.saved;
                    f.cells.Clear();
                    foreach (var kv in acc.cells)
                    {
                        f.cells.Add((int)(kv.Key >> 32));
                        f.cells.Add((int)(uint)(kv.Key & 0xffffffffL));
                        f.cells.Add(kv.Value.x);
                        f.cells.Add(kv.Value.y);
                        f.cells.Add(kv.Value.z);
                    }
                    session.floors.Add(f);
                }
                File.WriteAllText(file, JsonUtility.ToJson(session));
            }
            catch (Exception e) { Debug.LogWarning("[TwinSurvey] not saved: " + e.Message); }
        }

        void OnDestroy()
        {
            if (dirty) Save();
            if (Instance == this) Instance = null;
        }
    }
}
