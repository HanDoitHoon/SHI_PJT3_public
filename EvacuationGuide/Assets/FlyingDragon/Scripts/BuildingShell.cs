using System.Collections.Generic;
using UnityEngine;

namespace FlyingDragon
{
    /// <summary>
    /// The whole building seen from outside, as an x-ray wireframe: every storey's outline stacked at
    /// its height (로비 up to the roof), the shared core (stairs / lift / toilets) on each floor, the two
    /// stair shafts as green columns, and floor labels on the corner nearest the wearer.
    /// Shown by default while the wearer stands outside the outline ("자동"), or always / never.
    /// It uses the guide's current placement, so it lines up as soon as any floor is calibrated
    /// (from outside: two outline corners on the 로비 plan).
    /// </summary>
    public class BuildingShell : MonoBehaviour
    {
        public enum Mode { Auto = 0, Always = 1, Off = 2 }

        const string k_ModeKey = "BuildingShell.Mode";
        static readonly Color k_Outline = new Color(0.35f, 0.85f, 1f, 0.9f);
        static readonly Color k_Core = new Color(1f, 0.75f, 0.3f, 0.8f);
        static readonly Color k_Stair = new Color(0.3f, 1f, 0.45f, 0.95f);

        public static BuildingShell Instance { get; private set; }

        FloorGuide m_Guide;
        Transform m_Root;
        Material m_Mat;
        Font m_Font;
        readonly List<LineRenderer> m_Lines = new List<LineRenderer>();
        readonly List<TextMesh> m_Labels = new List<TextMesh>();
        int m_UsedLines, m_UsedLabels;
        float m_NextUpdate;
        Mode m_Mode;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureInScene()
        {
            if (FindObjectOfType<BuildingShell>() == null && FindObjectOfType<FloorGuide>() != null)
                new GameObject("BuildingShell").AddComponent<BuildingShell>();
        }

        void Awake()
        {
            Instance = this;
            m_Mode = (Mode)Mathf.Clamp(PlayerPrefs.GetInt(k_ModeKey, 0), 0, 2);
        }

        void OnDestroy() { if (Instance == this) Instance = null; }

        void Start()
        {
            m_Guide = FindObjectOfType<FloorGuide>();
            m_Root = new GameObject("Shell").transform;
            m_Root.SetParent(transform, false);
            m_Mat = new Material(Shader.Find("Sprites/Default"));
            m_Font = Font.CreateDynamicFontFromOSFont(new[] { "Malgun Gothic", "맑은 고딕", "Segoe UI", "Arial" }, 64);
        }

        public Mode ShellMode
        {
            get => m_Mode;
            set { m_Mode = value; PlayerPrefs.SetInt(k_ModeKey, (int)value); m_NextUpdate = 0f; }
        }

        public string ModeLabel => m_Mode == Mode.Auto ? "건물 투시\n자동(밖에서)" : m_Mode == Mode.Always ? "건물 투시\n항상 켜짐" : "건물 투시\n꺼짐";

        public void NextMode() => ShellMode = (Mode)(((int)m_Mode + 1) % 3);

        /// <summary>Whether the wireframe is on screen now.</summary>
        public bool Showing { get; private set; }

        void Update()
        {
            if (m_Guide == null || m_Root == null) return;
            var cam = m_Guide.ViewCamera;
            if (cam != null)
                foreach (var t in m_Labels)
                    if (t.gameObject.activeSelf)
                        t.transform.rotation = Quaternion.LookRotation(t.transform.position - cam.transform.position, Vector3.up);
            if (Time.time < m_NextUpdate) return;
            m_NextUpdate = Time.time + 0.25f;

            bool show = m_Guide.Anchored && m_Guide.PlanVisible && cam != null
                        && (m_Mode == Mode.Always || (m_Mode == Mode.Auto && m_Guide.WearerOutside));
            Showing = show;
            m_Root.gameObject.SetActive(show);
            if (show) Rebuild(cam.transform.position);
        }

        // World point of a map point on storey `level`, `height` above that storey's floor.
        Vector3 At(Vector2 map, int level, float height)
            => m_Guide.MapToWorld(map, height + (level - m_Guide.ViewedLevel) * m_Guide.FloorSpacing);

        void Rebuild(Vector3 eye)
        {
            m_UsedLines = m_UsedLabels = 0;
            int lo = int.MaxValue, hi = int.MinValue;
            foreach (var p in FloorPlanData.All) { lo = Mathf.Min(lo, p.Level); hi = Mathf.Max(hi, p.Level); }
            int roof = hi + 1;
            var outline = FloorPlanData.FindLevel(lo).Walls[0];

            // Storey outlines (and the roof), the core and the stairs of each floor.
            for (int level = lo; level <= roof; level++)
            {
                var pts = new Vector3[outline.Length];
                for (int i = 0; i < outline.Length; i++) pts[i] = At(outline[i], level, 0.02f);
                Line(pts, k_Outline, level == lo || level == roof ? 0.04f : 0.025f);
                var plan = FloorPlanData.FindLevel(level);
                if (plan == null) continue;
                foreach (var r in plan.Rooms)
                {
                    bool stair = r.Name.Contains("계단");
                    if (!stair && !IsCore(r)) continue;
                    Rect(r.Area, level, stair ? k_Stair : k_Core, stair ? 0.03f : 0.015f);
                }
            }

            // Corner posts from the ground to the roof.
            for (int i = 0; i < outline.Length - 1; i++)
                Line(new[] { At(outline[i], lo, 0f), At(outline[i], roof, 0f) }, k_Outline, 0.02f);

            // Stair shafts: green columns through the stairwells, labelled at the top and bottom.
            var top = FloorPlanData.FindLevel(hi);
            foreach (var r in top.Rooms)
            {
                if (!r.Name.Contains("계단")) continue;
                var c = r.Area.center;
                Line(new[] { At(c, lo, 0f), At(c, roof, 0.5f) }, k_Stair, 0.06f);
                Label("계단", At(c, roof, 1.0f), k_Stair, 0.45f);
                Label("계단", At(c, lo, 2.2f), k_Stair, 0.3f);
            }

            // Floor names on the corner nearest the wearer, pushed out a little from the wall.
            Vector2 center = Vector2.zero;
            for (int i = 0; i < outline.Length - 1; i++) center += outline[i];
            center /= outline.Length - 1;
            int best = 0; float bestD = float.MaxValue;
            for (int i = 0; i < outline.Length - 1; i++)
            {
                float d = Vector3.Distance(At(outline[i], lo, 1.5f), eye);
                if (d < bestD) { bestD = d; best = i; }
            }
            var corner = outline[best] + (outline[best] - center).normalized * 0.8f * FloorPlanData.MapPixelsPerMeter;
            foreach (var p in FloorPlanData.All)
                Label(p.Name + (p.HasRoutes ? "" : " (도면 없음)"), At(corner, p.Level, 1.5f), k_Outline, 0.35f);

            for (int i = m_UsedLines; i < m_Lines.Count; i++) m_Lines[i].gameObject.SetActive(false);
            for (int i = m_UsedLabels; i < m_Labels.Count; i++) m_Labels[i].gameObject.SetActive(false);
        }

        static bool IsCore(FloorPlan.Room r)
            => r.Name.Contains("화장실") || r.Name.Contains("엘리베이터") || r.Name.Contains("EPS") || r.Name.Contains("코어");

        void Rect(UnityEngine.Rect a, int level, Color color, float width)
        {
            Line(new[]
            {
                At(new Vector2(a.xMin, a.yMin), level, 0.03f), At(new Vector2(a.xMax, a.yMin), level, 0.03f),
                At(new Vector2(a.xMax, a.yMax), level, 0.03f), At(new Vector2(a.xMin, a.yMax), level, 0.03f),
                At(new Vector2(a.xMin, a.yMin), level, 0.03f),
            }, color, width);
        }

        void Line(Vector3[] pts, Color color, float width)
        {
            LineRenderer lr;
            if (m_UsedLines < m_Lines.Count) lr = m_Lines[m_UsedLines];
            else
            {
                var go = new GameObject("ShellLine");
                go.transform.SetParent(m_Root, false);
                lr = go.AddComponent<LineRenderer>();
                lr.useWorldSpace = true;
                lr.sharedMaterial = m_Mat;
                lr.numCornerVertices = 2;
                lr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                lr.receiveShadows = false;
                m_Lines.Add(lr);
            }
            m_UsedLines++;
            lr.gameObject.SetActive(true);
            lr.positionCount = pts.Length;
            lr.SetPositions(pts);
            lr.startColor = lr.endColor = color;
            lr.widthMultiplier = width;
        }

        void Label(string text, Vector3 pos, Color color, float height)
        {
            TextMesh tm;
            if (m_UsedLabels < m_Labels.Count) tm = m_Labels[m_UsedLabels];
            else
            {
                var go = new GameObject("ShellLabel");
                go.transform.SetParent(m_Root, false);
                tm = go.AddComponent<TextMesh>();
                tm.font = m_Font;
                tm.fontSize = 64;
                tm.anchor = TextAnchor.MiddleCenter;
                tm.alignment = TextAlignment.Center;
                go.GetComponent<MeshRenderer>().sharedMaterial = m_Font.material;
                m_Labels.Add(tm);
            }
            m_UsedLabels++;
            tm.gameObject.SetActive(true);
            tm.transform.position = pos;
            tm.text = text;
            tm.characterSize = height * 10f / 64f;
            tm.color = color;
        }
    }
}
