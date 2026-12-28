using System;
using System.Collections.Generic;
using System.IO;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.XR.ARSubsystems;
#if UNITY_WSA
using Microsoft.MixedReality.OpenXR;
#endif

namespace FlyingDragon
{
    /// <summary>
    /// QR code origin: a printed QR code ("FD-ORIGIN-3F") stuck on a wall at a floor's origin spot.
    ///  - Once: align the floor (stand on ★ origin, "여기가 원점", fine-tune if needed) while the QR
    ///    is in view, and the QR's place on the plan is learned ("QR 등록" re-learns it).
    ///  - Afterwards: whenever HoloLens sees the QR, that floor's plan is placed from it at once -
    ///    position and direction - with no button and no spatial anchors needed.
    /// The QR's spot and facing on the map are saved on the device (qr_origin.json).
    /// </summary>
    public class QrOrigin : MonoBehaviour
    {
        public const string Prefix = "FD-ORIGIN-";

        [SerializeField] float m_SettleSeconds = 0.8f;    // a newly seen code's pose settles first
        [SerializeField] float m_MinInterval = 3f;        // between re-placements while in view
        [SerializeField] float m_MoveMeters = 0.04f;      // re-place only if the code moved this much
        [SerializeField] float m_TurnDegrees = 1f;        // ... or turned this much

        public static QrOrigin Instance { get; private set; }

        /// <summary>Short status for the panel ("QR 3F √" ...), empty when nothing to say.</summary>
        public string Note { get; private set; } = "";

        [Serializable]
        class Link
        {
            public string text;
            public int level;
            public float mx, my;      // QR spot on the map (px)
            public float nx, ny;      // map direction of the QR's reference axis (unit)
            public float ppm;         // map px per meter
            public float h;           // QR center height above the floor (m)
            public bool floorMode;    // QR lies flat: the reference axis is its right edge, not its normal
        }

        [Serializable] class SavedLinks { public int planVersion; public List<Link> links = new List<Link>(); }

        class Seen
        {
            public string text = "";
            public Transform t;
            public float firstSeen, lastSeen;
            public float appliedAt = -100f;
            public Vector3 appliedPos;
            public Vector3 appliedDir;
            public bool announced;
        }

        FloorGuide m_Guide;
        readonly Dictionary<string, Link> m_Links = new Dictionary<string, Link>();
        readonly Dictionary<object, Seen> m_Seen = new Dictionary<object, Seen>();
#if UNITY_WSA
        ARMarkerManager m_Markers;
#endif

        string SavePath => Path.Combine(Application.persistentDataPath, "qr_origin.json");

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureInScene()
        {
            if (FindObjectOfType<QrOrigin>() == null && FindObjectOfType<FloorGuide>() != null)
                new GameObject("QrOrigin").AddComponent<QrOrigin>();
        }

        void Awake() { Instance = this; }

        /// <summary>
        /// QR tracking holds the photo camera; the door sticker scanner needs it. Paused, QR codes are not
        /// seen (the saved QR origin still works).
        /// </summary>
        public bool Paused
        {
            get => m_Paused;
            set
            {
                m_Paused = value;
#if UNITY_WSA
                if (m_Markers != null && m_Markers.enabled == value) m_Markers.enabled = !value;
#endif
            }
        }
        bool m_Paused;
        void OnDestroy() { if (Instance == this) Instance = null; }

        void Start()
        {
            m_Guide = FindObjectOfType<FloorGuide>();
            if (m_Guide == null) { enabled = false; return; }
            Load();
#if UNITY_WSA
            try
            {
                var origin = FindObjectOfType<XROrigin>();
                if (origin != null)
                {
                    m_Markers = origin.GetComponent<ARMarkerManager>();
                    if (m_Markers == null) m_Markers = origin.gameObject.AddComponent<ARMarkerManager>();
                    m_Markers.defaultTransformMode = TransformMode.Center;
                    m_Markers.markersChanged += OnMarkersChanged;
                }
            }
            catch (Exception e) { Debug.LogWarning("QR tracking unavailable: " + e.Message); m_Markers = null; }
#endif
        }

#if UNITY_WSA
        void OnMarkersChanged(ARMarkersChangedEventArgs args)
        {
            foreach (var m in args.added) See(m, m.transform, m.GetDecodedString());
            foreach (var m in args.updated)
                if (m.trackingState == TrackingState.Tracking)
                    See(m, m.transform, m_Seen.TryGetValue(m, out var s) && s.text.Length > 0 ? s.text : m.GetDecodedString());
            foreach (var m in args.removed) m_Seen.Remove(m);
        }
#endif

        void See(object key, Transform t, string text)
        {
            if (!m_Seen.TryGetValue(key, out var s))
            {
                s = new Seen { t = t, firstSeen = Time.time };
                m_Seen[key] = s;
            }
            // Out of view for a while: a new sighting (settle again, announce again).
            if (Time.time - s.lastSeen > 5f) { s.firstSeen = Time.time; s.announced = false; s.appliedAt = -100f; }
            s.lastSeen = Time.time;
            if (!string.IsNullOrEmpty(text)) s.text = text;
        }

        /// <summary>Editor test: a code with this text at this transform is in view.</summary>
        public void Simulate(string text, Transform t) => See(t, t, text);

        // Reference direction of a code (horizontal): its normal toward the viewer for a wall code,
        // its right edge for a code lying on the floor.
        bool Axis(Transform t, out Vector3 dir, out bool floorMode)
        {
            var fwd = t.forward;
            floorMode = Mathf.Abs(fwd.y) > 0.7f;
            dir = Vector3.ProjectOnPlane(floorMode ? t.right : fwd, Vector3.up);
            if (dir.sqrMagnitude < 1e-4f) return false;
            dir.Normalize();
            if (!floorMode)
            {
                var toViewer = m_Guide.ViewCamera.transform.position - t.position;
                if (Vector3.Dot(dir, toViewer) < 0f) dir = -dir;
            }
            return true;
        }

        static int LevelFromText(string text)
        {
            if (text == null || !text.StartsWith(Prefix)) return int.MinValue;
            var p = FloorPlanData.Find(text.Substring(Prefix.Length).Trim());
            return p != null ? p.Level : int.MinValue;
        }

        IEnumerable<Seen> Visible(float within)
        {
            foreach (var s in m_Seen.Values)
                if (s.t != null && s.text.Length > 0 && Time.time - s.lastSeen < within) yield return s;
        }

        /// <summary>
        /// Learn where the codes in view are on the plan, from the plan as it is placed now
        /// (call right after the plan was aligned). Returns how many were learned.
        /// </summary>
        public int LearnIfVisible(FloorPlan plan)
        {
            int n = 0;
            foreach (var s in Visible(3f))
            {
                int level = LevelFromText(s.text);
                if (level != int.MinValue && level != plan.Level) continue;   // another floor's code
                if (!Axis(s.t, out var dir, out bool floorMode)) continue;
                var pos = s.t.position;
                var m = m_Guide.WorldToMap(pos);
                var md = m_Guide.WorldToMap(pos + dir) - m;
                m_Links[s.text] = new Link
                {
                    text = s.text, level = plan.Level, mx = m.x, my = m.y,
                    nx = md.normalized.x, ny = md.normalized.y, ppm = md.magnitude,
                    h = pos.y - m_Guide.FloorY, floorMode = floorMode,
                };
                // The plan is already where this code says: don't re-place it right away.
                s.appliedAt = Time.time; s.appliedPos = pos; s.appliedDir = dir; s.announced = true;
                n++;
            }
            if (n > 0)
            {
                Save();
                m_Guide.ShowHeard(string.Format("QR 등록 √ ({0})", plan.Name));
            }
            return n;
        }

        FloorPlan m_LearnPlan;
        float m_LearnBy;

        /// <summary>
        /// A code is in view while the plan was just placed from the facing direction: learn it once the
        /// wall snap has turned the plan (or after a few seconds without one). False if no code is in view.
        /// </summary>
        public bool LearnAfterWallSnap(FloorPlan plan)
        {
            bool any = false;
            foreach (var s in Visible(3f)) { any = true; break; }
            if (!any) return false;
            m_LearnPlan = plan;
            m_LearnBy = Time.time + 6f;
            return true;
        }

        void PendingLearn()
        {
            if (m_LearnPlan == null) return;
            if (m_Guide.WallAlignPending && Time.time < m_LearnBy) return;
            var plan = m_LearnPlan;
            m_LearnPlan = null;
            if (FloorPlanData.Current != plan) return;
            if (LearnIfVisible(plan) > 0 && VoiceFeedback.Instance != null)
                VoiceFeedback.Instance.Say("QR 코드도 등록했어요.", "QR code registered.");
        }

        /// <summary>"QR 등록": learn the codes in view from the current plan.</summary>
        public (string ko, string en) Register()
        {
            var plan = FloorPlanData.Current;
            if (!m_Guide.Anchored) return ("먼저 도면을 맞춘 뒤 QR을 보면서 다시 눌러 주세요.", "Align the plan first.");
            int n = LearnIfVisible(plan);
            return n > 0
                ? (string.Format("QR 코드를 {0} 원점으로 등록했어요. 다음부터는 이 QR을 보면 자동으로 맞춰요.", plan.Name), "QR code registered.")
                : ("QR 코드가 안 보여요. QR을 1미터 안에서 정면으로 바라본 채 다시 눌러 주세요.", "No QR code in view. Look at it from within a meter and try again.");
        }

        /// <summary>Forget every learned code.</summary>
        public void Forget() { m_Links.Clear(); Save(); }

        void Update()
        {
            if (m_Guide == null || m_Guide.ViewCamera == null) return;
            PendingLearn();
            string note = "";
            foreach (var s in Visible(1f))
            {
                if (!m_Links.TryGetValue(s.text, out var link))
                {
                    note = "QR 미등록";
                    if (!s.announced && Time.time - s.firstSeen > m_SettleSeconds)
                    {
                        s.announced = true;
                        m_Guide.ShowHeard("QR 인식 · 아직 등록 안 됨 → 원점에 서서 \"★ 여기가 원점\"");
                        if (VoiceFeedback.Instance != null)
                            VoiceFeedback.Instance.Say("QR 코드를 찾았어요. 원점에 서서 여기가 원점을 누르면 등록돼요.", "QR code found, not registered yet.");
                    }
                    continue;
                }
                var plan = FloorPlanData.FindLevel(link.level);
                if (plan == null) continue;
                note = "QR " + plan.Name + " √";
                if (Time.time - s.firstSeen < m_SettleSeconds) continue;
                if (m_LearnPlan != null) continue;   // being re-learned from a fresh alignment
                if (BuildingCalibration.Instance == null || !Axis(s.t, out var dir, out _)) continue;
                var pos = s.t.position;
                bool first = s.appliedAt < 0f;
                if (!first)
                {
                    if (Time.time - s.appliedAt < m_MinInterval) continue;
                    if (Vector3.Distance(pos, s.appliedPos) < m_MoveMeters && Vector3.Angle(dir, s.appliedDir) < m_TurnDegrees) continue;
                }
                Apply(link, plan, pos, dir);
                s.appliedAt = Time.time; s.appliedPos = pos; s.appliedDir = dir;
                if (!s.announced)
                {
                    s.announced = true;
                    m_Guide.ShowHeard(plan.Name + " QR로 원점 맞춤 √");
                    if (VoiceFeedback.Instance != null)
                        VoiceFeedback.Instance.Say(string.Format("QR로 {0} 위치를 맞췄어요.", plan.Name), "Aligned from the QR code.");
                }
            }
            Note = note;
        }

        void Apply(Link link, FloorPlan plan, Vector3 pos, Vector3 dir)
        {
            var w1 = new Vector3(pos.x, pos.y - link.h, pos.z);
            var m1 = new Vector2(link.mx, link.my);
            var w2 = w1 + dir * 2f;
            var m2 = m1 + new Vector2(link.nx, link.ny) * link.ppm * 2f;
            BuildingCalibration.Instance.PlaceFloor(plan, w1, m1, w2, m2);
            Debug.Log(string.Format("QrOrigin: {0} placed from '{1}'", plan.Name, link.text));
        }

        void Load()
        {
            try
            {
                if (!File.Exists(SavePath)) return;
                var all = JsonUtility.FromJson<SavedLinks>(File.ReadAllText(SavePath));
                if (all == null) return;
                bool old = all.planVersion < FloorPlan.Version;
                foreach (var l in all.links)
                {
                    var plan = all.planVersion < 3 ? FloorPlanData.FromOldLevel(l.level) : FloorPlanData.FindLevel(l.level);
                    if (plan == null) continue;
                    l.level = plan.Level;
                    if (all.planVersion < 2)
                    {
                        // Learned on the unscaled sign: move the spot and its direction onto the fitted plan.
                        var m0 = new Vector2(l.mx, l.my);
                        var a = plan.SketchToMap(m0);
                        var d = plan.SketchToMap(m0 + new Vector2(l.nx, l.ny)) - a;
                        l.mx = a.x; l.my = a.y;
                        if (d.sqrMagnitude > 1e-8f) { l.ppm *= d.magnitude; d.Normalize(); l.nx = d.x; l.ny = d.y; }
                    }
                    m_Links[l.text] = l;
                }
                if (old) Save();
            }
            catch (Exception e) { Debug.LogWarning("QR links: " + e.Message); }
        }

        void Save()
        {
            try
            {
                var all = new SavedLinks { planVersion = FloorPlan.Version };
                all.links.AddRange(m_Links.Values);
                File.WriteAllText(SavePath, JsonUtility.ToJson(all, true));
            }
            catch (Exception e) { Debug.LogWarning("QR links not saved: " + e.Message); }
        }
    }
}
