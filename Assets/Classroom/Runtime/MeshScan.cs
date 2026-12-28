// Collects the headset's spatial mesh (walls, floor, desks it has seen) as triangle centres
// and normals in Unity world space. Works over Holographic Remoting: the mesh is streamed
// to the PC as you walk. Used by TwinNav to find 301호 (the measured room) in the real one.
using System.Collections.Generic;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.XR;

namespace HoloClassroom
{
    public class MeshScan : MonoBehaviour
    {
        [Tooltip("How often to ask the headset for new or changed mesh pieces (s).")]
        public float pollSeconds = 1f;

        XRMeshSubsystem meshes;
        Transform space;
        float nextPoll;
        int inFlight;
        readonly List<MeshInfo> infos = new List<MeshInfo>();
        readonly Queue<MeshId> todo = new Queue<MeshId>();
        readonly HashSet<MeshId> queued = new HashSet<MeshId>();
        readonly Dictionary<MeshId, (Vector3[] c, Vector3[] n)> pieces = new Dictionary<MeshId, (Vector3[], Vector3[])>();

        public bool Scanning { get; private set; }
        public int Triangles { get { int t = 0; foreach (var p in pieces.Values) t += p.c.Length; return t; } }

        public bool Begin()
        {
            if (meshes == null)
            {
                var all = new List<XRMeshSubsystem>();
                SubsystemManager.GetSubsystems(all);
                if (all.Count > 0) meshes = all[0];
            }
            if (meshes == null) { Debug.Log("[MeshScan] no spatial mesh on this device"); return false; }
            var origin = FindObjectOfType<XROrigin>();
            space = origin != null && origin.TrackablesParent != null ? origin.TrackablesParent
                  : Camera.main != null ? Camera.main.transform.parent : null;
            if (!meshes.running) meshes.Start();
            Scanning = true;
            return true;
        }

        public void End()
        {
            Scanning = false;
            // the mesh keeps the headset busy: stop it once the room is fitted
            if (meshes != null && meshes.running) meshes.Stop();
            pieces.Clear();
            todo.Clear();
            queued.Clear();
        }

        /// Everything seen so far (world space): triangle centres and unit normals.
        public void Snapshot(List<Vector3> centres, List<Vector3> normals)
        {
            centres.Clear(); normals.Clear();
            foreach (var p in pieces.Values) { centres.AddRange(p.c); normals.AddRange(p.n); }
        }

        void Update()
        {
            if (!Scanning || meshes == null || !meshes.running) return;
            if (Time.unscaledTime >= nextPoll)
            {
                nextPoll = Time.unscaledTime + pollSeconds;
                if (meshes.TryGetMeshInfos(infos))
                    foreach (var i in infos)
                    {
                        // kept when the headset drops a piece: it drops what is out of range, and the room
                        // does not move; a fit needs the far walls too
                        if (i.ChangeState == MeshChangeState.Removed) continue;
                        if (i.ChangeState == MeshChangeState.Unchanged && pieces.ContainsKey(i.MeshId)) continue;
                        if (queued.Add(i.MeshId)) todo.Enqueue(i.MeshId);
                    }
            }
            while (inFlight < 4 && todo.Count > 0)
            {
                var id = todo.Dequeue();
                queued.Remove(id);
                var mesh = new Mesh();
                inFlight++;
                meshes.GenerateMeshAsync(id, mesh, null, MeshVertexAttributes.None, r =>
                {
                    inFlight--;
                    if (r.Status == MeshGenerationStatus.Success && Scanning) Store(id, mesh);
                    Destroy(mesh);
                });
            }
        }

        void Store(MeshId id, Mesh mesh)
        {
            var v = mesh.vertices;
            var t = mesh.triangles;
            int n = t.Length / 3;
            var c = new Vector3[n];
            var nn = new Vector3[n];
            int k = 0;
            for (int i = 0; i < t.Length; i += 3)
            {
                Vector3 a = v[t[i]], b = v[t[i + 1]], d = v[t[i + 2]];
                var cr = Vector3.Cross(b - a, d - a);
                float len = cr.magnitude;
                if (len < 1e-9f) continue;
                var centre = (a + b + d) / 3f;
                var normal = cr / len;                     // checked on a scan: floor up, ceiling down
                if (space != null) { centre = space.TransformPoint(centre); normal = space.TransformDirection(normal); }
                c[k] = centre; nn[k] = normal; k++;
            }
            System.Array.Resize(ref c, k);
            System.Array.Resize(ref nn, k);
            pieces[id] = (c, nn);
        }
    }
}
