using System.Collections.Generic;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.XR;

namespace FlyingDragon
{
    /// <summary>
    /// HoloLens spatial mapping: shows the room mesh the device has scanned (faint wireframe; its
    /// black fill is invisible on HoloLens but hides holograms behind real walls), and analyzes it
    /// to help the floor plan line up with the real room:
    ///  - floor height: the largest horizontal surface below the head
    ///  - wall direction: the dominant vertical-surface direction (mod 90 deg), used to snap the
    ///    plan's rotation once after anchoring (or on R)
    /// Uses the XR mesh subsystem directly (OpenXR "Mesh Extension" from Mixed Reality OpenXR).
    /// </summary>
    public class SpatialMeshView : MonoBehaviour
    {
        [SerializeField] FloorGuide m_Guide;
        [SerializeField] Material m_MeshMaterial;
        [SerializeField] bool m_ShowMesh = true;
        [SerializeField] float m_UpdateInterval = 1f;
        [SerializeField] float m_AnalyzeInterval = 2f;
        [Tooltip("Only mesh within this radius of the head is analyzed.")]
        [SerializeField] float m_AnalyzeRadius = 8f;
        [Tooltip("Minimum horizontal area (m²) before a floor height is trusted.")]
        [SerializeField] float m_MinFloorArea = 1.0f;
        [Tooltip("Minimum vertical area (m²) before the wall direction is trusted.")]
        [SerializeField] float m_MinWallArea = 3.0f;

        XRMeshSubsystem m_Subsystem;
        Transform m_Space;
        readonly Dictionary<MeshId, MeshFilter> m_Meshes = new Dictionary<MeshId, MeshFilter>();
        readonly List<MeshInfo> m_Infos = new List<MeshInfo>();
        readonly Queue<MeshId> m_ToGenerate = new Queue<MeshId>();
        readonly HashSet<MeshId> m_Queued = new HashSet<MeshId>();
        int m_InFlight;
        float m_NextUpdate, m_NextAnalyze;

        readonly float[] m_FloorBins = new float[80];   // 2.5 cm bins over 2 m
        readonly float[] m_WallBins = new float[90];    // 1 deg bins, mod 90
        readonly List<Vector3> m_V = new List<Vector3>();
        readonly List<int> m_T = new List<int>();

        string m_FloorNote = "바닥 스캔 중", m_WallNote = "벽 스캔 중";

        // Wall pieces for the live wall correction: vertical surfaces 0.9-2.1 m above the floor
        // (above desks, below the ceiling) within 6 m, pooled in 20 cm cells.
        const float k_CellSize = 0.2f, k_TrackRadius = 6f, k_MinCellArea = 0.04f;
        struct Cell { public float area, x, z, c2, s2; }
        readonly Dictionary<long, Cell> m_Cells = new Dictionary<long, Cell>();
        readonly List<Vector2> m_WallCenters = new List<Vector2>();
        readonly List<float> m_WallAngles = new List<float>();
        readonly List<float> m_WallAreas = new List<float>();

        /// <summary>Feed the wall pieces as if the mesh had produced them (editor tests).</summary>
        public static bool TrackWalls(FloorGuide guide, IList<Vector2> centers, IList<float> angles, IList<float> areas)
            => guide != null && guide.CorrectFromWalls(centers, angles, areas);

        /// <summary>
        /// First hit of a ray on the room mesh (no colliders: the triangles are tested directly, so only
        /// call this now and then, e.g. once per found door sticker).
        /// </summary>
        public bool Raycast(Vector3 origin, Vector3 dir, float maxDist, out Vector3 hit)
        {
            hit = default;
            dir.Normalize();
            var ray = new Ray(origin, dir);
            float best = maxDist;
            bool found = false;
            var v = new List<Vector3>();
            var t = new List<int>();
            foreach (var mf in m_Meshes.Values)
            {
                if (mf == null || mf.sharedMesh == null || mf.sharedMesh.vertexCount == 0) continue;
                var tr = mf.transform.localToWorldMatrix;
                var lb = mf.sharedMesh.bounds;
                var c = tr.MultiplyPoint3x4(lb.center);
                var e = lb.extents;
                var ext = new Vector3(
                    Mathf.Abs(tr.m00) * e.x + Mathf.Abs(tr.m01) * e.y + Mathf.Abs(tr.m02) * e.z,
                    Mathf.Abs(tr.m10) * e.x + Mathf.Abs(tr.m11) * e.y + Mathf.Abs(tr.m12) * e.z,
                    Mathf.Abs(tr.m20) * e.x + Mathf.Abs(tr.m21) * e.y + Mathf.Abs(tr.m22) * e.z);
                var wb = new Bounds(c, ext * 2f);
                if (!wb.IntersectRay(ray, out float enter) || enter > best) continue;
                mf.sharedMesh.GetVertices(v);
                mf.sharedMesh.GetTriangles(t, 0);
                for (int i = 0; i + 2 < t.Count; i += 3)
                {
                    var a = tr.MultiplyPoint3x4(v[t[i]]);
                    var e1 = tr.MultiplyPoint3x4(v[t[i + 1]]) - a;
                    var e2 = tr.MultiplyPoint3x4(v[t[i + 2]]) - a;
                    var p = Vector3.Cross(dir, e2);
                    float det = Vector3.Dot(e1, p);
                    if (Mathf.Abs(det) < 1e-8f) continue;
                    float inv = 1f / det;
                    var s = origin - a;
                    float u = Vector3.Dot(s, p) * inv;
                    if (u < 0f || u > 1f) continue;
                    var q = Vector3.Cross(s, e1);
                    float w = Vector3.Dot(dir, q) * inv;
                    if (w < 0f || u + w > 1f) continue;
                    float d = Vector3.Dot(e2, q) * inv;
                    if (d > 0.05f && d < best) { best = d; found = true; }
                }
            }
            if (found) hit = origin + dir * best;
            return found;
        }

        readonly List<Vector3> m_RayV = new List<Vector3>();
        readonly List<int> m_RayT = new List<int>();

        /// <summary>
        /// Several rays from one origin in one pass over the mesh (each mesh's triangles are read once for all
        /// rays whose path crosses its bounds). dist[i] gets the hit distance, or -1 when ray i hits nothing
        /// within maxDist. Returns how many triangles were tested (for keeping an eye on the cost).
        /// </summary>
        public int RaycastMany(Vector3 origin, Vector3[] dirs, int start, int count, float maxDist, float[] dist)
        {
            int tested = 0;
            for (int k = start; k < start + count; k++) dist[k] = -1f;
            foreach (var mf in m_Meshes.Values)
            {
                if (mf == null || mf.sharedMesh == null || mf.sharedMesh.vertexCount == 0) continue;
                var tr = mf.transform.localToWorldMatrix;
                var lb = mf.sharedMesh.bounds;
                var c = tr.MultiplyPoint3x4(lb.center);
                var e = lb.extents;
                var ext = new Vector3(
                    Mathf.Abs(tr.m00) * e.x + Mathf.Abs(tr.m01) * e.y + Mathf.Abs(tr.m02) * e.z,
                    Mathf.Abs(tr.m10) * e.x + Mathf.Abs(tr.m11) * e.y + Mathf.Abs(tr.m12) * e.z,
                    Mathf.Abs(tr.m20) * e.x + Mathf.Abs(tr.m21) * e.y + Mathf.Abs(tr.m22) * e.z);
                var wb = new Bounds(c, ext * 2f);
                bool any = false;
                for (int k = start; k < start + count && !any; k++)
                    if (wb.IntersectRay(new Ray(origin, dirs[k]), out float enter) && enter < maxDist) any = true;
                if (!any) continue;
                mf.sharedMesh.GetVertices(m_RayV);
                mf.sharedMesh.GetTriangles(m_RayT, 0);
                for (int i = 0; i + 2 < m_RayT.Count; i += 3)
                {
                    var a = tr.MultiplyPoint3x4(m_RayV[m_RayT[i]]);
                    var e1 = tr.MultiplyPoint3x4(m_RayV[m_RayT[i + 1]]) - a;
                    var e2 = tr.MultiplyPoint3x4(m_RayV[m_RayT[i + 2]]) - a;
                    var s = origin - a;
                    var q = Vector3.Cross(s, e1);
                    tested++;
                    for (int k = start; k < start + count; k++)
                    {
                        var dir = dirs[k];
                        var p = Vector3.Cross(dir, e2);
                        float det = Vector3.Dot(e1, p);
                        if (Mathf.Abs(det) < 1e-8f) continue;
                        float inv = 1f / det;
                        float u = Vector3.Dot(s, p) * inv;
                        if (u < 0f || u > 1f) continue;
                        float w = Vector3.Dot(dir, q) * inv;
                        if (w < 0f || u + w > 1f) continue;
                        float d = Vector3.Dot(e2, q) * inv;
                        float best = dist[k] < 0f ? maxDist : dist[k];
                        if (d > 0.05f && d < best) dist[k] = d;
                    }
                }
            }
            return tested;
        }

        public bool ShowMesh
        {
            get => m_ShowMesh;
            set { m_ShowMesh = value; foreach (var mf in m_Meshes.Values) if (mf != null) mf.GetComponent<MeshRenderer>().enabled = value; }
        }

        // After the coordinates moved, the meshes on hand still lie where they were. Ask for all of them again, and
        // take as evidence of the place only those HoloLens has scanned anew since (the others are its memory of
        // where it believes to be).
        readonly Dictionary<MeshId, float> m_ScannedAt = new Dictionary<MeshId, float>();
        float m_RenewedAt = -1f;

        public void Renew()
        {
            m_RenewedAt = Time.time;
            foreach (var id in m_Meshes.Keys) if (m_Queued.Add(id)) m_ToGenerate.Enqueue(id);
        }

        void Start()
        {
            if (m_Guide == null) m_Guide = FindObjectOfType<FloorGuide>();
            if (m_MeshMaterial == null)
            {
                var shader = Shader.Find("Graphics Tools/Wireframe");
                m_MeshMaterial = new Material(shader);
                m_MeshMaterial.SetColor("_BaseColor", Color.black);
                m_MeshMaterial.SetColor("_WireColor", new Color(0.3f, 0.55f, 0.7f, 1f));
                m_MeshMaterial.SetFloat("_WireThickness", 300f);
            }
        }

        bool EnsureSubsystem()
        {
            if (m_Subsystem != null && m_Subsystem.running) return true;
            var list = new List<XRMeshSubsystem>();
            SubsystemManager.GetInstances(list);
            if (list.Count == 0) return false;
            m_Subsystem = list[0];
            if (!m_Subsystem.running) m_Subsystem.Start();

            // Mesh vertices are in session space = the XR Origin's trackables space.
            var origin = FindObjectOfType<XROrigin>();
            m_Space = origin != null && origin.TrackablesParent != null ? origin.TrackablesParent
                    : origin != null ? origin.transform : null;
            return m_Subsystem.running;
        }

        void Update()
        {
            var kb = Keyboard.current;
            if (kb != null && kb.mKey.wasPressedThisFrame) ShowMesh = !ShowMesh;

            if (!EnsureSubsystem())
            {
                if (m_Guide != null) m_Guide.SensingNote = "공간 인식 사용 불가 · no spatial mesh";
                return;
            }

            if (Time.time >= m_NextUpdate)
            {
                m_NextUpdate = Time.time + m_UpdateInterval;
                PollMeshes();
            }
            // A few generations at a time keeps frame time steady.
            while (m_InFlight < 4 && m_ToGenerate.Count > 0) Generate(m_ToGenerate.Dequeue());

            if (Time.time >= m_NextAnalyze)
            {
                m_NextAnalyze = Time.time + m_AnalyzeInterval;
                Analyze();
            }
        }

        void PollMeshes()
        {
            m_Infos.Clear();
            if (!m_Subsystem.TryGetMeshInfos(m_Infos)) return;
            foreach (var info in m_Infos)
            {
                if (info.ChangeState == MeshChangeState.Removed)
                {
                    if (m_Meshes.TryGetValue(info.MeshId, out var mf))
                    {
                        if (mf != null) Destroy(mf.gameObject);
                        m_Meshes.Remove(info.MeshId);
                        m_ScannedAt.Remove(info.MeshId);
                    }
                    continue;
                }
                if (info.ChangeState == MeshChangeState.Added || info.ChangeState == MeshChangeState.Updated) m_ScannedAt[info.MeshId] = Time.time;
                if ((info.ChangeState == MeshChangeState.Added || info.ChangeState == MeshChangeState.Updated
                     || !m_Meshes.ContainsKey(info.MeshId)) && m_Queued.Add(info.MeshId))
                    m_ToGenerate.Enqueue(info.MeshId);
            }
        }

        void Generate(MeshId id)
        {
            if (!m_Meshes.TryGetValue(id, out var mf) || mf == null)
            {
                var go = new GameObject("SpatialMesh " + id);
                go.transform.SetParent(m_Space != null ? m_Space : transform, false);
                mf = go.AddComponent<MeshFilter>();
                mf.sharedMesh = new Mesh { indexFormat = UnityEngine.Rendering.IndexFormat.UInt32 };
                var mr = go.AddComponent<MeshRenderer>();
                mr.sharedMaterial = m_MeshMaterial;
                mr.enabled = m_ShowMesh;
                mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                mr.receiveShadows = false;
                m_Meshes[id] = mf;
            }
            m_InFlight++;
            m_Subsystem.GenerateMeshAsync(id, mf.sharedMesh, null, MeshVertexAttributes.Normals, OnGenerated);
        }

        void OnGenerated(MeshGenerationResult result)
        {
            m_InFlight = Mathf.Max(0, m_InFlight - 1);
            m_Queued.Remove(result.MeshId);
            if (result.Status != MeshGenerationStatus.Success) return;
            if (m_Meshes.TryGetValue(result.MeshId, out var mf) && mf != null)
            {
                mf.transform.localPosition = result.Position;
                mf.transform.localRotation = result.Rotation;
                mf.transform.localScale = result.Scale;
            }
        }

        // ---- analysis ------------------------------------------------------------------------------

        void Analyze()
        {
            var cam = Camera.main != null ? Camera.main.transform.position : Vector3.zero;
            // Floor is 1.05-3.05 m below the head: desks and tables (~0.7-1.0 m below a standing
            // head) stay out, a seated wearer (~1.2 m) is still covered.
            float floorTop = cam.y - 1.05f, floorBottom = floorTop - 2f;
            System.Array.Clear(m_FloorBins, 0, m_FloorBins.Length);
            System.Array.Clear(m_WallBins, 0, m_WallBins.Length);
            float wallArea = 0f, r2 = m_AnalyzeRadius * m_AnalyzeRadius;
            m_Cells.Clear();
            float bandFloor = m_Guide != null && m_Guide.Anchored ? m_Guide.FloorY : cam.y - 1.6f;
            float bandLo = bandFloor + 0.9f, bandHi = bandFloor + 2.1f, tr2 = k_TrackRadius * k_TrackRadius;

            foreach (var kv in m_Meshes)
            {
                var mf = kv.Value;
                if (mf == null || mf.sharedMesh == null || mf.sharedMesh.vertexCount == 0) continue;
                bool anew = m_RenewedAt < 0f || (m_ScannedAt.TryGetValue(kv.Key, out float at) && at > m_RenewedAt + 1f && !m_Queued.Contains(kv.Key));
                var tr = mf.transform;
                m_V.Clear(); m_T.Clear();
                mf.sharedMesh.GetVertices(m_V);
                mf.sharedMesh.GetTriangles(m_T, 0);
                for (int i = 0; i < m_V.Count; i++) m_V[i] = tr.TransformPoint(m_V[i]);

                for (int i = 0; i + 2 < m_T.Count; i += 3)
                {
                    Vector3 a = m_V[m_T[i]], b = m_V[m_T[i + 1]], c = m_V[m_T[i + 2]];
                    var center = (a + b + c) / 3f;
                    float dx = center.x - cam.x, dz = center.z - cam.z;
                    if (dx * dx + dz * dz > r2) continue;
                    var n = Vector3.Cross(b - a, c - a);
                    float area = n.magnitude * 0.5f;
                    if (area < 1e-6f) continue;
                    n /= area * 2f;

                    if (Mathf.Abs(n.y) > 0.9f)
                    {
                        // Horizontal: candidate floor below the head.
                        if (center.y < floorTop && center.y > floorBottom)
                        {
                            int bin = (int)((center.y - floorBottom) / 0.025f);
                            if (bin >= 0 && bin < m_FloorBins.Length) m_FloorBins[bin] += area;
                        }
                    }
                    else if (Mathf.Abs(n.y) < 0.2f)
                    {
                        // Vertical: wall direction modulo 90.
                        float yaw = Mathf.Repeat(Mathf.Atan2(n.x, n.z) * Mathf.Rad2Deg, 90f);
                        m_WallBins[(int)yaw % 90] += area;
                        wallArea += area;
                        if (anew && center.y > bandLo && center.y < bandHi && dx * dx + dz * dz < tr2)
                        {
                            // Normal direction mod 180 (both faces of a wall agree): doubled angle.
                            float ang = Mathf.Atan2(n.z, n.x) * 2f;
                            long key = ((long)Mathf.FloorToInt(center.x / k_CellSize) << 32) ^ (uint)Mathf.FloorToInt(center.z / k_CellSize);
                            m_Cells.TryGetValue(key, out var cell);
                            cell.area += area; cell.x += center.x * area; cell.z += center.z * area;
                            cell.c2 += Mathf.Cos(ang) * area; cell.s2 += Mathf.Sin(ang) * area;
                            m_Cells[key] = cell;
                        }
                    }
                }
            }

            // Floor: the lowest strong peak (furniture tops are above it, so prefer the lowest
            // bin that holds at least half the strongest peak's area).
            int best = -1; float bestArea = 0f;
            for (int i = 0; i < m_FloorBins.Length; i++)
            {
                float s = m_FloorBins[i] + (i > 0 ? m_FloorBins[i - 1] : 0f) + (i + 1 < m_FloorBins.Length ? m_FloorBins[i + 1] : 0f);
                if (s > bestArea) { bestArea = s; best = i; }
            }
            if (best >= 0 && bestArea >= m_MinFloorArea)
            {
                int pick = best;
                for (int i = 0; i < best; i++)
                {
                    float s = m_FloorBins[i] + (i > 0 ? m_FloorBins[i - 1] : 0f) + m_FloorBins[i + 1];
                    if (s >= bestArea * 0.5f && s >= m_MinFloorArea) { pick = i; break; }
                }
                // Area-weighted mean height around the picked bin.
                float sum = 0f, w = 0f;
                for (int i = Mathf.Max(0, pick - 1); i <= Mathf.Min(m_FloorBins.Length - 1, pick + 1); i++)
                {
                    sum += (floorBottom + (i + 0.5f) * 0.025f) * m_FloorBins[i];
                    w += m_FloorBins[i];
                }
                float floorY = sum / Mathf.Max(w, 1e-6f);
                if (m_Guide != null) m_Guide.SetMeasuredFloor(floorY);
                m_FloorNote = string.Format("바닥 √ (눈높이 {0:0.00} m)", cam.y - floorY);
            }
            else m_FloorNote = "바닥 스캔 중 · look at the floor";

            // Walls: circular smoothing over ±3 deg, then the peak.
            if (wallArea >= m_MinWallArea)
            {
                int peak = 0; float peakVal = 0f;
                for (int i = 0; i < 90; i++)
                {
                    float s = 0f;
                    for (int k = -3; k <= 3; k++) s += m_WallBins[(i + k + 90) % 90];
                    if (s > peakVal) { peakVal = s; peak = i; }
                }
                // Refine with a weighted circular mean around the peak.
                float sum = 0f, w = 0f;
                for (int k = -3; k <= 3; k++)
                {
                    float v = m_WallBins[(peak + k + 90) % 90];
                    sum += (peak + k + 0.5f) * v; w += v;
                }
                float wallYaw = Mathf.Repeat(sum / Mathf.Max(w, 1e-6f), 90f);
                float share = peakVal / wallArea;
                if (share > 0.3f)
                {
                    if (m_Guide != null && m_Guide.WallAlignPending)
                        m_WallNote = m_Guide.AlignToWalls(wallYaw) ? "벽 방향 정렬 √" : "벽 방향 차이 큼 · C로 다시 맞추기";
                    else if (!m_WallNote.StartsWith("벽 방향")) m_WallNote = "벽 인식 √ (R: 정렬)";
                }
                else m_WallNote = "벽 방향 불분명";
            }
            else m_WallNote = "벽 스캔 중 · look around";

            // Live correction: nudge the plan onto the walls seen around the wearer.
            m_WallCenters.Clear(); m_WallAngles.Clear(); m_WallAreas.Clear();
            foreach (var cell in m_Cells.Values)
            {
                if (cell.area < k_MinCellArea) continue;
                float coherence = Mathf.Sqrt(cell.c2 * cell.c2 + cell.s2 * cell.s2) / cell.area;
                if (coherence < 0.7f) continue;   // a corner or clutter, not one flat wall
                m_WallCenters.Add(new Vector2(cell.x / cell.area, cell.z / cell.area));
                m_WallAngles.Add(Mathf.Atan2(cell.s2, cell.c2) * 0.5f);
                m_WallAreas.Add(cell.area);
            }
            if (m_Guide != null)
            {
                TrackWalls(m_Guide, m_WallCenters, m_WallAngles, m_WallAreas);
                if (PositionGuard.Instance != null) PositionGuard.Instance.SeeWalls(m_WallCenters, m_WallAngles, m_WallAreas, Time.realtimeSinceStartup);
                var track = m_Guide.WallTrackNote;
                m_Guide.SensingNote = m_FloorNote + "  ·  " + m_WallNote + (string.IsNullOrEmpty(track) ? "" : "\n" + track);
            }
        }
    }
}
