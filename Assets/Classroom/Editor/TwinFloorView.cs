// 층별 도면 보기: the building twin one storey at a time, from straight above, like a 2D floor plan.
//   menu: HoloClassroom/층 도면 보기  -> a small window with a button per storey (3F, 4F, ...)
// A storey button hides the other storeys (Scene view visibility only: the scene itself is not
// changed or marked dirty) and turns the Scene view to a top-down orthographic view framed on that
// storey, map "up" (the evacuation signs' up, +z) at the top. [전체 3D] shows every storey again
// and returns to a perspective view. In the plan view the Scene view's gizmos are off: the "T"
// icon and frame of every TextMeshPro label sat on top of the room names and looked like broken
// letters. [전체 3D] turns them back on.
// 내 위치: while the installed app is connected to the server, its pose (Server/data/pose.json,
// written by server/app.py) is drawn in the Scene view as a blue dot with the way you face.
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

public class TwinFloorView : EditorWindow
{
    const string RootName = "BuildingTwin";

    [MenuItem("HoloClassroom/층 도면 보기")]
    static void Open() => GetWindow<TwinFloorView>("층 도면").minSize = new Vector2(180, 60);

    void OnGUI()
    {
        var root = GameObject.Find(RootName);
        if (root == null)
        {
            EditorGUILayout.HelpBox("BuildingTwin 씬을 열어 주세요 (Assets/Scenes/BuildingTwin.unity)", MessageType.Info);
            return;
        }
        var floors = Floors(root.transform);
        EditorGUILayout.BeginHorizontal();
        foreach (var f in floors)
            if (GUILayout.Button(f.name, GUILayout.Height(28))) Show(root.transform, f);
        EditorGUILayout.EndHorizontal();
        if (GUILayout.Button("전체 3D")) ShowAll(root.transform);
        EditorGUILayout.LabelField(Live.Fresh ? $"안경: {Live.Pose.floor} {Live.Pose.room}" : "안경: 연결 없음", EditorStyles.miniLabel);
    }

    // ------------------------------------------------------------ the glasses, live
    [InitializeOnLoad]
    static class Live
    {
        [System.Serializable] public class P { public string floor, room; public float x, y, heading; public double t; }
        public static P Pose;
        public static bool Fresh => Pose != null && System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 - Pose.t < 5.0;
        static readonly string FilePath = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Server", "data", "pose.json"));
        static double next;
        static System.DateTime stamp;

        static Live()
        {
            EditorApplication.update += Poll;
            SceneView.duringSceneGui += Draw;
        }

        static void Poll()
        {
            if (EditorApplication.timeSinceStartup < next) return;
            next = EditorApplication.timeSinceStartup + 0.5;
            bool was = Fresh;
            try
            {
                var w = File.GetLastWriteTimeUtc(FilePath);
                if (File.Exists(FilePath) && w != stamp)
                {
                    stamp = w;
                    Pose = JsonUtility.FromJson<P>(File.ReadAllText(FilePath));
                }
            }
            catch (IOException) { }                        // being replaced right now: next time
            if (Fresh || was) SceneView.RepaintAll();
            if (Fresh != was) foreach (var v in Resources.FindObjectsOfTypeAll<TwinFloorView>()) v.Repaint();
        }

        static void Draw(SceneView view)
        {
            if (!Fresh) return;
            var root = GameObject.Find(RootName);
            var floor = root != null ? root.transform.Find(Pose.floor) : null;
            if (floor == null) return;
            // map px -> twin meters, as BuildingTwinSetup builds it
            var local = new Vector3((Pose.x - FlyingDragon.FloorPlanData.MapMargin) / FlyingDragon.FloorPlanData.MapPixelsPerMeter, 0.15f,
                                    -(Pose.y - FlyingDragon.FloorPlanData.MapMargin) / FlyingDragon.FloorPlanData.MapPixelsPerMeter);
            var at = floor.TransformPoint(local);
            var dir = Quaternion.Euler(0f, Pose.heading, 0f) * Vector3.forward;     // 0 = map up = +z
            float size = HandleUtility.GetHandleSize(at) * 0.18f;
            Handles.color = new Color(0.24f, 0.65f, 1f, 0.35f);
            Handles.DrawSolidDisc(at, Vector3.up, size * 1.8f);
            Handles.color = new Color(0.24f, 0.65f, 1f, 1f);
            Handles.DrawSolidDisc(at, Vector3.up, size);
            var side = Vector3.Cross(Vector3.up, dir) * size * 0.8f;
            Handles.DrawAAConvexPolygon(at + dir * size * 3.2f, at + dir * size * 1.1f + side, at + dir * size * 1.1f - side);
            Handles.Label(at + Vector3.right * size * 2f, "나", EditorStyles.boldLabel);
        }
    }

    static List<Transform> Floors(Transform root)
    {
        var l = new List<Transform>();
        foreach (Transform c in root) l.Add(c);
        l.Sort((a, b) => a.localPosition.y.CompareTo(b.localPosition.y));      // lower storey first
        return l;
    }

    static void Show(Transform root, Transform floor)
    {
        var vis = SceneVisibilityManager.instance;
        foreach (Transform f in root)
        {
            if (f == floor) vis.Show(f.gameObject, true);
            else vis.Hide(f.gameObject, true);
        }
        var view = SceneView.lastActiveSceneView ?? GetWindow<SceneView>();
        var slab = floor.Find("Slab");                     // the storey's outline: labels and route lines can stick out
        var b = Bounds(slab != null ? slab : floor);
        view.orthographic = true;
        view.drawGizmos = false;
        // straight down, +z (up on the signs) at the top of the view
        view.LookAt(new Vector3(b.center.x, b.max.y, b.center.z), Quaternion.Euler(90f, 0f, 0f),
                    Mathf.Max(b.size.x, b.size.z) * 0.62f, true, false);
        view.Repaint();
    }

    static void ShowAll(Transform root)
    {
        SceneVisibilityManager.instance.Show(root.gameObject, true);
        var view = SceneView.lastActiveSceneView;
        if (view == null) return;
        view.drawGizmos = true;
        var b = Bounds(root);
        view.LookAt(b.center, Quaternion.Euler(35f, -30f, 0f), b.extents.magnitude, false, false);
        view.Repaint();
    }

    static Bounds Bounds(Transform t)
    {
        var rs = t.GetComponentsInChildren<Renderer>(true);
        if (rs.Length == 0) return new Bounds(t.position, Vector3.one * 10f);
        var b = rs[0].bounds;
        foreach (var r in rs) b.Encapsulate(r.bounds);
        return b;
    }
}
