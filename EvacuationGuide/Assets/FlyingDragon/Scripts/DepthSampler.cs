using System.Diagnostics;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace FlyingDragon
{
    /// <summary>
    /// Depth for the PC's video analysis. About once a second (while the wearer moves or turns) a 9 x 4 grid of
    /// rays across the photo/video camera's view is cast onto the room mesh, and each hit is logged as a plan
    /// spot plus its height above the floor ("depth" event). Later, when YOLO finds a door part at some spot
    /// of a video frame, the PC takes the grid cell under it and knows where that part really was, instead of
    /// guessing from the plan's walls; a "door part" far off any wall or at a sign's height can be dropped.
    /// The rays are spread over a few frames so the headset never stalls.
    /// </summary>
    public class DepthSampler : MonoBehaviour
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureInScene()
        {
            if (FindObjectOfType<DepthSampler>() == null && FindObjectOfType<FloorGuide>() != null)
                new GameObject("DepthSampler").AddComponent<DepthSampler>();
        }

        public const int Cols = 9, Rows = 4;
        // Same picture as the 1280x720 video: 64 deg across, so about 38.7 deg up-down.
        const float k_HFov = 64f, k_VFov = 38.7f;
        static readonly float[] k_RowV = { 0.3f, 0.5f, 0.7f, 0.9f };   // 0 = top of the picture
        const float k_MaxDist = 6f;            // m
        const int k_RaysPerFrame = 6;
        const float k_MinGap = 1f, k_Heartbeat = 5f;     // s
        const float k_MoveM = 0.15f, k_TurnDeg = 4f;

        FloorGuide m_Guide;
        SpatialMeshView m_Mesh;
        readonly Vector3[] m_Dirs = new Vector3[Cols * Rows];
        readonly float[] m_Dist = new float[Cols * Rows];
        Vector3 m_Origin, m_LastPos;
        Quaternion m_LastRot;
        int m_Next = -1;                       // next ray to cast; -1 = idle
        float m_LastFan = -999f;
        int m_Tris;
        readonly Stopwatch m_Watch = new Stopwatch();

        public static int Fans { get; private set; }

        void Update()
        {
            if (m_Guide == null) m_Guide = FindObjectOfType<FloorGuide>();
            if (m_Mesh == null) m_Mesh = FindObjectOfType<SpatialMeshView>();
            if (m_Guide == null || m_Mesh == null || ContextRecorder.Instance == null || !m_Guide.Anchored) { m_Next = -1; return; }
            var cam = m_Guide.ViewCamera;
            if (cam == null) return;

            if (m_Next < 0)
            {
                float now = Time.unscaledTime;
                if (now - m_LastFan < k_MinGap) return;
                var t = cam.transform;
                bool due = now - m_LastFan >= k_Heartbeat
                    || Vector3.Distance(t.position, m_LastPos) >= k_MoveM
                    || Quaternion.Angle(t.rotation, m_LastRot) >= k_TurnDeg;
                if (!due) return;
                Begin(t);
                m_LastFan = now;
            }

            m_Watch.Start();
            int n = Mathf.Min(k_RaysPerFrame, m_Dirs.Length - m_Next);
            m_Tris += m_Mesh.RaycastMany(m_Origin, m_Dirs, m_Next, n, k_MaxDist, m_Dist);
            m_Next += n;
            m_Watch.Stop();
            if (m_Next >= m_Dirs.Length) Finish();
        }

        void Begin(Transform t)
        {
            m_Origin = t.position; m_LastPos = t.position; m_LastRot = t.rotation;
            float tx = Mathf.Tan(k_HFov * 0.5f * Mathf.Deg2Rad), ty = Mathf.Tan(k_VFov * 0.5f * Mathf.Deg2Rad);
            for (int r = 0; r < Rows; r++)
                for (int c = 0; c < Cols; c++)
                {
                    float u = (c + 0.5f) / Cols, v = k_RowV[r];
                    var local = new Vector3((u - 0.5f) * 2f * tx, -(v - 0.5f) * 2f * ty, 1f);
                    m_Dirs[r * Cols + c] = (t.rotation * local).normalized;
                }
            m_Next = 0; m_Tris = 0; m_Watch.Reset();
        }

        void Finish()
        {
            m_Next = -1;
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder(Cols * Rows * 12);
            int hits = 0;
            for (int i = 0; i < m_Dirs.Length; i++)
            {
                if (i > 0) sb.Append(';');
                if (m_Dist[i] < 0f) { sb.Append('-'); continue; }
                var p = m_Origin + m_Dirs[i] * m_Dist[i];
                var map = m_Guide.WorldToMap(p);
                float up = p.y - m_Guide.MapToWorld(map, 0f).y;          // m above this floor
                sb.Append(Mathf.RoundToInt(map.x).ToString(inv)).Append(',')
                  .Append(Mathf.RoundToInt(map.y).ToString(inv)).Append(',')
                  .Append(Mathf.RoundToInt(up * 10f).ToString(inv));   // dm
                hits++;
            }
            Fans++;
            // "hits": row by row from the top of the picture, left to right; "x,y,dm" or "-" for no mesh there.
            ContextRecorder.Log("depth", "grid", Cols + "x" + Rows, "hits", sb.ToString(), "n", hits,
                "ms", (float)m_Watch.Elapsed.TotalMilliseconds, "tris", m_Tris);
        }
    }
}
