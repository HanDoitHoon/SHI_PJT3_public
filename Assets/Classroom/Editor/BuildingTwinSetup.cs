// Digital twin of the DT Campus building, 3F and 4F, in its own scene (Assets/Scenes/BuildingTwin.unity).
// Built from the evacuation guide's floor plans (FlyingDragon.FloorPlanData, dev/jun) and its door-lock
// checklists (StreamingAssets/Checklists): both are only read here, never changed. The classroom app's
// own room data (Data/Rooms: 301 ... 307) is not used or touched.
//   menu:  HoloClassroom/Build Building Twin (3F · 4F)
//   batch: Unity -batchmode -projectPath . -executeMethod BuildingTwinSetup.BuildBatch [-twinPreview <dir>]
//          (-twinPreview: also save top and oblique pictures of the result in that folder)
//
// Frame: meters on the guide's map axes before it is anchored to a room: x = map x (right on the
// evacuation signs), z = -map y (up on the signs), origin at the outline's top-left corner;
// y = height above the lobby floor, storey n at (level - 1) x 3.6 m (the guide's floor spacing).
// Every room, door, exit and calibration spot is its own named object, e.g. 3F/Rooms/301호,
// 3F/Doors/D03 301호 앞문 (the id of that door in the door-lock checklist).
// 301호's two doors (west corridor) and their route links come from TwinMap.FixDoors, the same fix the
// glasses' guide gets. Each build also saves the twin's map per floor (Resources/TwinMap/<floor>.json):
// the evacuation guide then finds its way on the twin (TwinMap.Apply), not on the sign's plan.
//
// 실측 보정: a floor walked with the glasses (TwinSurvey, while remoting) is drawn where its walls were
// measured (TwinCalibration): measured wall lines are pale green, the path walked is purple, and the
// console gets each wall line's shift. -twinSurvey <dir> reads the surveys from another folder,
// -twinNoSave builds and takes the pictures without saving the scene (tests).
using System.Collections.Generic;
using System.IO;
using FlyingDragon;
using HoloClassroom;
using TMPro;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

public static class BuildingTwinSetup
{
    public const string ScenePath = "Assets/Scenes/BuildingTwin.unity";
    const string AssetDir = "Assets/Classroom/Twin";
    const string FontAssetPath = "Assets/Classroom/Fonts/MalgunGothic SDF.asset";
    static readonly string[] FloorNames = { "3F", "4F" };

    const float FloorSpacing = 3.6f;
    const float WallHeight = 2.7f, WallThickness = 0.12f, OuterThickness = 0.25f;
    const float DoorWidth = 1.0f, DoorHeight = 2.1f;
    const float SlabThickness = 0.2f;
    static readonly Color Ink = new Color(0.10f, 0.11f, 0.13f);
    static readonly Color Background = new Color(0.11f, 0.12f, 0.14f);

    [MenuItem("HoloClassroom/Build Building Twin (3F · 4F)")]
    public static void Build() => BuildScene();

    // pictures of the open twin scene (top view per storey, one oblique) in Captures/twin
    [MenuItem("HoloClassroom/Twin Pictures")]
    public static void Pictures()
    {
        var root = GameObject.Find("BuildingTwin");
        if (root == null) { Debug.LogError("[Twin] open the BuildingTwin scene first"); return; }
        RenderPreviews(root.transform, "Captures/twin");
        Debug.Log("[Twin] pictures saved: Captures/twin");
    }

    public static void BuildBatch()
    {
        bool ok = false;
        try
        {
            bool save = System.Array.IndexOf(System.Environment.GetCommandLineArgs(), "-twinNoSave") < 0;
            var root = BuildScene(save);
            var dir = Arg("-twinPreview");
            if (dir != null) RenderPreviews(root, dir);
            ok = !save || File.Exists(ScenePath);
        }
        catch (System.Exception e) { Debug.LogException(e); }
        EditorApplication.Exit(ok ? 0 : 1);
    }

    static string Arg(string name)
    {
        var args = System.Environment.GetCommandLineArgs();
        int i = System.Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    // where the glasses' surveys are: the editor's own data folder, the same one TwinSurvey writes to
    // while remoting (this PC)
    static string SurveyFolder => Arg("-twinSurvey") ?? TwinSurvey.Folder;

    static Transform BuildScene(bool save = true)
    {
        // NewScene unloads assets nothing uses: load the font only after it (loaded before, it came back
        // null, and TMP then quietly fell back to its Latin-only default font)
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        var font = AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(FontAssetPath);
        if (font == null)
            throw new System.InvalidOperationException("Korean font missing: run HoloClassroom/Build Glasses Scene first (" + FontAssetPath + ")");
        if (!AssetDatabase.IsValidFolder(AssetDir)) AssetDatabase.CreateFolder("Assets/Classroom", "Twin");
        var mats = new Mats();

        RenderSettings.ambientMode = AmbientMode.Flat;
        RenderSettings.ambientLight = new Color(0.55f, 0.57f, 0.60f);

        var root = new GameObject("BuildingTwin").transform;
        foreach (var name in FloorNames)
        {
            var plan = FloorPlanData.Find(name);
            if (plan == null) { Debug.LogError("[Twin] no floor plan named " + name); continue; }
            TwinMap.FixDoors(plan);
            BuildFloor(root, plan, mats, font);
        }
        AddLightAndCamera(BoundsOf(root));

        AssetDatabase.SaveAssets();
        if (!save) { Debug.Log("[Twin] building twin built (not saved)"); return root; }
        Directory.CreateDirectory(Path.GetDirectoryName(ScenePath));
        EditorSceneManager.SaveScene(scene, ScenePath);
        Debug.Log("[Twin] building twin saved: " + ScenePath);
        return root;
    }

    // ------------------------------------------------------------ one storey
    static void BuildFloor(Transform root, FloorPlan plan, Mats m, TMP_FontAsset font)
    {
        var floor = new GameObject(plan.Name).transform;
        floor.SetParent(root, false);
        floor.localPosition = new Vector3(0f, (plan.Level - 1) * FloorSpacing, 0f);

        // 실측 보정: every plan point goes where it was measured, if this floor was walked with the glasses
        var cal = TwinCalibration.For(plan, SurveyFolder);
        if (cal != null) Debug.Log(cal.Report());
        SaveTwinMap(plan, cal);
        Vector2 P(Vector2 map) => cal != null ? cal.Map(map) : map;

        // floor slab: the surveyed outline (Walls[0])
        var slab = new GameObject("Slab", typeof(MeshFilter), typeof(MeshRenderer));
        slab.transform.SetParent(floor, false);
        var outline = new Vector2[plan.Walls[0].Length];
        for (int i = 0; i < outline.Length; i++) outline[i] = P(plan.Walls[0][i]);
        var mesh = SlabMesh(outline, plan.Name);
        string meshPath = $"{AssetDir}/Slab_{plan.Name}.asset";
        AssetDatabase.DeleteAsset(meshPath);
        AssetDatabase.CreateAsset(mesh, meshPath);
        slab.GetComponent<MeshFilter>().sharedMesh = mesh;
        slab.GetComponent<MeshRenderer>().sharedMaterial = m.Slab;

        // the storey's name, outside the plan's top-left corner
        Label(floor, "Name", plan.Name, W(outline[0], 0.05f) + new Vector3(-2.5f, 0f, 2f),
              new Vector2(5f, 3f), 30f, font, new Color(0.85f, 0.88f, 0.92f));
        if (cal != null)
            Label(floor, "Survey", cal.Calibrated ? $"실측 보정 · 벽 {cal.MeasuredCount}줄" : "실측 기록 있음 · 맞춘 벽 없음",
                  W(outline[0], 0.05f) + new Vector3(-3.5f, 0f, 0.3f), new Vector2(6f, 1f), 6f, font, new Color(0.75f, 0.92f, 0.78f));

        // rooms: a tile on the floor each, named on top
        var rooms = Group(floor, "Rooms");
        var count = new Dictionary<string, int>();
        foreach (var r in plan.Rooms)
        {
            count.TryGetValue(r.Name, out int n);
            count[r.Name] = ++n;
            var area = cal != null ? cal.Map(r.Area) : r.Area;
            Vector3 lo = W(new Vector2(area.xMin, area.yMax), 0f), hi = W(new Vector2(area.xMax, area.yMin), 0f);
            var size = new Vector2(hi.x - lo.x, hi.z - lo.z);
            var room = new GameObject(n == 1 ? r.Name : $"{r.Name} ({n})").transform;
            room.SetParent(rooms, false);
            room.localPosition = new Vector3((lo.x + hi.x) * 0.5f, 0f, (lo.z + hi.z) * 0.5f);

            var tile = GameObject.CreatePrimitive(PrimitiveType.Quad);
            Strip(tile);
            tile.name = "Floor";
            tile.transform.SetParent(room, false);
            tile.transform.localPosition = new Vector3(0f, IsCorridor(r.Name) ? 0.01f : 0.02f, 0f);
            tile.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);       // quad faces up
            tile.transform.localScale = new Vector3(size.x, size.y, 1f);
            tile.GetComponent<MeshRenderer>().sharedMaterial = m.RoomFor(r.Name);

            if (r.Labeled)
            {
                // keep the name off the route line, which comes in from the door and ends at the room's
                // node (in a stairwell, at the exit mark): further from the door, and when the door is
                // at the side, also just below the line
                var toDoor = DoorDir(plan, r);
                float reach = Mathf.Abs(toDoor.x) * size.x + Mathf.Abs(toDoor.z) * size.y;
                var off = -toDoor * Mathf.Min(1.5f, 0.2f * reach);
                if (Mathf.Abs(toDoor.x) > Mathf.Abs(toDoor.z))
                {
                    float lineZ = W(P(plan.Nodes[r.Entry]), 0f).z - room.localPosition.z;
                    if (Mathf.Abs(lineZ - off.z) < 0.6f) off.z = lineZ - 0.6f;
                }
                var box = new Vector2(Mathf.Max(1f, size.x * 0.85f - Mathf.Abs(off.x) * 2f),
                                      Mathf.Max(1f, size.y * 0.85f - Mathf.Abs(off.z) * 2f));
                Label(room, "Label", r.Name, off + new Vector3(0f, 0.08f, 0f), box, 8f, font, Ink);
            }
        }

        // walls: one box per straight piece of each traced wall line
        var walls = Group(floor, "Walls");
        for (int w = 0; w < plan.Walls.Length; w++)
        {
            var line = plan.Walls[w];
            for (int i = 1; i < line.Length; i++)
            {
                Vector3 a = W(P(line[i - 1]), 0f), b = W(P(line[i]), 0f);
                float len = Vector3.Distance(a, b);
                if (len < 0.05f) continue;
                float t = w == 0 ? OuterThickness : WallThickness;
                bool measured = cal != null && cal.IsMeasured(line[i - 1], line[i]);
                var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
                Strip(go);
                go.name = (w == 0 ? $"Outer {i}" : $"Wall {w}.{i}") + (measured ? " (실측)" : "");
                go.transform.SetParent(walls, false);
                go.transform.localPosition = (a + b) * 0.5f + Vector3.up * (WallHeight * 0.5f);
                go.transform.localRotation = Quaternion.LookRotation((b - a) / len, Vector3.up);
                go.transform.localScale = new Vector3(t, WallHeight, len + t);   // + t: corners meet
                go.GetComponent<MeshRenderer>().sharedMaterial = measured ? m.Measured : w == 0 ? m.Outer : m.Wall;
            }
        }

        // doors: the door-lock checklist's items (orange = not checked yet), in the nearest wall
        var doors = Group(floor, "Doors");
        var list = Checklist(plan.Name);
        if (list != null && list.items != null)
            foreach (var it in list.items)
            {
                var plain = plan.SketchToMap(TwinMap.DoorAt(plan.Name, it.id, new Vector2(it.x, it.y)));   // sketch px
                var map = P(plain);
                var along = WallAlong(plan, plain);
                var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
                Strip(go);
                go.name = $"{it.id} {it.title}";
                go.transform.SetParent(doors, false);
                go.transform.localPosition = W(map, DoorHeight * 0.5f);
                go.transform.localRotation = Quaternion.LookRotation(along, Vector3.up);
                go.transform.localScale = new Vector3(WallThickness + 0.12f, DoorHeight, DoorWidth);
                go.GetComponent<MeshRenderer>().sharedMaterial = m.Door;
                // the id on the wall beside the door, clear of the route line through it
                Label(doors, it.id + " label", it.id, W(map, WallHeight + 0.06f) + along * (DoorWidth * 0.5f + 0.5f),
                      new Vector2(2f, 1f), 4f, font, Ink);
            }

        // ways out: the route network the guide walks, and its exits
        var route = Group(floor, "Route");
        for (int e = 0; e < plan.Edges.GetLength(0); e++)
        {
            int a = plan.Edges[e, 0], b = plan.Edges[e, 1];
            var go = new GameObject($"Edge {a}-{b}");
            go.transform.SetParent(route, false);
            var lr = go.AddComponent<LineRenderer>();
            lr.useWorldSpace = false;
            lr.positionCount = 2;
            lr.SetPosition(0, W(P(plan.Nodes[a]), 0.05f));
            lr.SetPosition(1, W(P(plan.Nodes[b]), 0.05f));
            lr.widthMultiplier = 0.12f;
            lr.sharedMaterial = m.Route;
            lr.shadowCastingMode = ShadowCastingMode.Off;
            lr.receiveShadows = false;
        }
        var exits = Group(floor, "Exits");
        for (int i = 0; i < plan.Exits.Length; i++)
            Spot(exits, "비상구 " + plan.ExitNames[i], P(plan.Nodes[plan.Exits[i]]), null, 0.9f, m.Exit, font);

        // where the guide is anchored on this storey: origin and the two reference spots
        var spots = Group(floor, "Calibration");
        Spot(spots, "원점", P(plan.StartPosition), "★ 원점", 0.5f, m.Spot, font);
        Spot(spots, "기준점 1", P(plan.MarkA), "①", 0.4f, m.Spot, font);
        Spot(spots, "기준점 2", P(plan.MarkB), "②", 0.4f, m.Spot, font);


        // the path walked while surveying (already where it was measured)
        if (cal == null) return;
        var walked = Group(floor, "Survey path");
        for (int n = 0; n < cal.Paths.Count; n++)
        {
            var path = cal.Paths[n];
            var go = new GameObject($"Walk {n + 1}");
            go.transform.SetParent(walked, false);
            var lr = go.AddComponent<LineRenderer>();
            lr.useWorldSpace = false;
            lr.positionCount = path.Length;
            for (int i = 0; i < path.Length; i++) lr.SetPosition(i, W(path[i], 0.07f));
            lr.widthMultiplier = 0.08f;
            lr.sharedMaterial = m.Walked;
            lr.shadowCastingMode = ShadowCastingMode.Off;
            lr.receiveShadows = false;
        }
    }

    // the twin's map for the glasses' guide: written when the floor is calibrated, removed when it is not
    static void SaveTwinMap(FloorPlan plan, TwinCalibration cal)
    {
        const string dir = "Assets/Classroom/Resources/" + TwinMap.ResourceDir;
        string path = $"{dir}/{plan.Name}.json";
        if (cal == null || !cal.Calibrated)
        {
            if (AssetDatabase.LoadAssetAtPath<TextAsset>(path) != null) AssetDatabase.DeleteAsset(path);
            return;
        }
        Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonUtility.ToJson(cal.Data(), true));
        AssetDatabase.ImportAsset(path);
        Debug.Log($"[Twin] {plan.Name}: twin map for the guide saved ({path})");
    }

    // ------------------------------------------------------------ helpers
    // map px (fitted plan) -> twin meters; y = height above the storey's floor
    static Vector3 W(Vector2 map, float y) =>
        new Vector3((map.x - FloorPlanData.MapMargin) / FloorPlanData.MapPixelsPerMeter, y,
                    -(map.y - FloorPlanData.MapMargin) / FloorPlanData.MapPixelsPerMeter);

    static bool IsCorridor(string name) => name.StartsWith("복도");

    // unit direction (twin frame) from a room's route node toward the node it leaves by (its door),
    // or zero for rooms without one (corridors, toilets)
    static Vector3 DoorDir(FloorPlan plan, FloorPlan.Room r)
    {
        if (r.Entry < 0 || r.Entry >= plan.Nodes.Length) return Vector3.zero;
        for (int e = 0; e < plan.Edges.GetLength(0); e++)
        {
            int a = plan.Edges[e, 0], b = plan.Edges[e, 1];
            int other = a == r.Entry ? b : b == r.Entry ? a : -1;
            if (other < 0) continue;
            var d = plan.Nodes[other] - plan.Nodes[r.Entry];
            if (d.sqrMagnitude > 1e-6f) return new Vector3(d.x, 0f, -d.y).normalized;
        }
        return Vector3.zero;
    }

    // direction (twin frame) of the wall a door sits in: the nearest straight wall piece on the plan
    static Vector3 WallAlong(FloorPlan plan, Vector2 map)
    {
        float best = float.MaxValue;
        var dir = Vector2.right;
        foreach (var line in plan.Walls)
            for (int i = 1; i < line.Length; i++)
            {
                Vector2 a = line[i - 1], ab = line[i] - a;
                float l2 = ab.sqrMagnitude;
                if (l2 < 1e-6f) continue;
                float t = Mathf.Clamp01(Vector2.Dot(map - a, ab) / l2);
                float d = (a + ab * t - map).sqrMagnitude;
                if (d < best) { best = d; dir = ab; }
            }
        return new Vector3(dir.x, 0f, -dir.y).normalized;
    }

    static void Spot(Transform parent, string name, Vector2 map, string text, float size, Material mat, TMP_FontAsset font)
    {
        var spot = new GameObject(name).transform;
        spot.SetParent(parent, false);
        spot.localPosition = W(map, 0f);
        var disc = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
        Strip(disc);
        disc.name = "Mark";
        disc.transform.SetParent(spot, false);
        disc.transform.localPosition = new Vector3(0f, 0.04f, 0f);
        disc.transform.localScale = new Vector3(size, 0.02f, size);
        disc.GetComponent<MeshRenderer>().sharedMaterial = mat;
        if (text == null) return;
        // up and to the right of the mark: on 3F and 4F no route line runs there
        var t = Label(spot, "Label", text, new Vector3(size * 0.5f + 0.15f + 1.5f, 0.08f, 0.45f), new Vector2(3f, 1f), 5f, font, Ink);
        t.alignment = TextAlignmentOptions.Left;
        t.ForceMeshUpdate();
    }

    static TextMeshPro Label(Transform parent, string name, string text, Vector3 localPos, Vector2 box,
                             float maxSize, TMP_FontAsset font, Color color)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        go.transform.localPosition = localPos;
        go.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);            // lies flat, read from above
        var t = go.AddComponent<TextMeshPro>();
        t.font = font;
        t.text = text;
        t.color = color;
        t.alignment = TextAlignmentOptions.Center;
        t.enableWordWrapping = false;                                         // one line, shrunk to fit:
        t.enableAutoSizing = true;                                            // Korean wraps mid-word
        t.fontSizeMin = 1f;
        t.fontSizeMax = maxSize;                                              // TextMeshPro: fontSize 10 = 1 m
        t.rectTransform.sizeDelta = box;
        t.ForceMeshUpdate();
        return t;
    }

    static Transform Group(Transform parent, string name)
    {
        var t = new GameObject(name).transform;
        t.SetParent(parent, false);
        return t;
    }

    static void Strip(GameObject go) => Object.DestroyImmediate(go.GetComponent<Collider>());

    static Bounds BoundsOf(Transform root)
    {
        var rs = root.GetComponentsInChildren<MeshRenderer>();
        var b = rs.Length > 0 ? rs[0].bounds : new Bounds(Vector3.zero, Vector3.one);
        foreach (var r in rs) b.Encapsulate(r.bounds);
        return b;
    }

    [System.Serializable] public class DoorList { public string id, title; public DoorItem[] items; }
    [System.Serializable] public class DoorItem { public string id, title, check; public float x, y; }

    static DoorList Checklist(string floor)
    {
        var path = Path.Combine(Application.streamingAssetsPath, "Checklists", floor + "_door_lock.json");
        if (!File.Exists(path)) { Debug.LogWarning("[Twin] no door checklist: " + path); return null; }
        return JsonUtility.FromJson<DoorList>(File.ReadAllText(path));
    }

    // ------------------------------------------------------------ slab mesh (outline polygon, extruded down)
    static Mesh SlabMesh(Vector2[] outline, string name)
    {
        var pts = new List<Vector2>();
        foreach (var p in outline)
        {
            var w = W(p, 0f);
            var q = new Vector2(w.x, w.z);
            if (pts.Count == 0 || (pts[pts.Count - 1] - q).sqrMagnitude > 1e-6f) pts.Add(q);
        }
        if (pts.Count > 1 && (pts[0] - pts[pts.Count - 1]).sqrMagnitude < 1e-6f) pts.RemoveAt(pts.Count - 1);

        var v = new List<Vector3>();
        var t = new List<int>();
        var tris = Triangulate(pts);
        for (int i = 0; i + 2 < tris.Count; i += 3)
        {
            Vector2 a = pts[tris[i]], b = pts[tris[i + 1]], c = pts[tris[i + 2]];
            Tri(v, t, new Vector3(a.x, 0f, a.y), new Vector3(b.x, 0f, b.y), new Vector3(c.x, 0f, c.y), Vector3.up);
            Tri(v, t, new Vector3(a.x, -SlabThickness, a.y), new Vector3(b.x, -SlabThickness, b.y),
                new Vector3(c.x, -SlabThickness, c.y), Vector3.down);
        }
        bool ccw = SignedArea(pts) > 0f;
        for (int i = 0; i < pts.Count; i++)
        {
            Vector2 a = pts[i], b = pts[(i + 1) % pts.Count];
            var d = (b - a).normalized;
            var out2 = ccw ? new Vector2(d.y, -d.x) : new Vector2(-d.y, d.x);   // right of a->b is outside for ccw
            var n = new Vector3(out2.x, 0f, out2.y);
            Vector3 at = new Vector3(a.x, 0f, a.y), bt = new Vector3(b.x, 0f, b.y);
            Vector3 ab = at + Vector3.down * SlabThickness, bb = bt + Vector3.down * SlabThickness;
            Tri(v, t, at, bt, bb, n);
            Tri(v, t, at, bb, ab, n);
        }
        var mesh = new Mesh { name = "Slab " + name };
        mesh.SetVertices(v);
        mesh.SetTriangles(t, 0);
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();
        return mesh;
    }

    // one triangle, wound so that it faces n
    static void Tri(List<Vector3> v, List<int> t, Vector3 a, Vector3 b, Vector3 c, Vector3 n)
    {
        if (Vector3.Dot(Vector3.Cross(b - a, c - a), n) < 0f) { var x = b; b = c; c = x; }
        int i = v.Count;
        v.Add(a); v.Add(b); v.Add(c);
        t.Add(i); t.Add(i + 1); t.Add(i + 2);
    }

    static float SignedArea(List<Vector2> p)
    {
        float s = 0f;
        for (int i = 0; i < p.Count; i++) { var a = p[i]; var b = p[(i + 1) % p.Count]; s += a.x * b.y - b.x * a.y; }
        return s * 0.5f;
    }

    // ear clipping (simple polygon, either winding): triangle indices into p
    static List<int> Triangulate(List<Vector2> p)
    {
        var idx = new List<int>();
        for (int i = 0; i < p.Count; i++) idx.Add(i);
        bool ccw = SignedArea(p) > 0f;
        var tris = new List<int>();
        for (int guard = 0; idx.Count > 3 && guard < 10000; guard++)
        {
            bool clipped = false;
            for (int i = 0; i < idx.Count && !clipped; i++)
            {
                int i0 = idx[(i + idx.Count - 1) % idx.Count], i1 = idx[i], i2 = idx[(i + 1) % idx.Count];
                Vector2 a = p[i0], b = p[i1], c = p[i2];
                float cross = Cross(a, b, c);
                if (ccw ? cross <= 1e-6f : cross >= -1e-6f) continue;          // reflex or flat corner
                bool inside = false;
                foreach (int j in idx)
                    if (j != i0 && j != i1 && j != i2 && InTriangle(p[j], a, b, c)) { inside = true; break; }
                if (inside) continue;
                tris.Add(i0); tris.Add(i1); tris.Add(i2);
                idx.RemoveAt(i);
                clipped = true;
            }
            if (!clipped) break;
        }
        if (idx.Count == 3) { tris.Add(idx[0]); tris.Add(idx[1]); tris.Add(idx[2]); }
        return tris;
    }

    static float Cross(Vector2 a, Vector2 b, Vector2 c) => (b.x - a.x) * (c.y - a.y) - (b.y - a.y) * (c.x - a.x);

    static bool InTriangle(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
    {
        float d1 = Cross(a, b, p), d2 = Cross(b, c, p), d3 = Cross(c, a, p);
        bool neg = d1 < 0f || d2 < 0f || d3 < 0f, pos = d1 > 0f || d2 > 0f || d3 > 0f;
        return !(neg && pos);
    }

    // ------------------------------------------------------------ materials (Assets/Classroom/Twin)
    class Mats
    {
        public readonly Material Slab = Mat("TwinSlab", new Color(0.74f, 0.75f, 0.77f));
        public readonly Material Wall = Mat("TwinWall", new Color(0.93f, 0.93f, 0.91f));
        public readonly Material Outer = Mat("TwinOuterWall", new Color(0.70f, 0.73f, 0.78f));
        public readonly Material Room = Mat("TwinRoom", new Color(0.62f, 0.76f, 0.93f));
        public readonly Material Stair = Mat("TwinStair", new Color(0.50f, 0.82f, 0.55f));
        public readonly Material Core = Mat("TwinCore", new Color(0.72f, 0.72f, 0.74f));
        public readonly Material Corridor = Mat("TwinCorridor", new Color(0.95f, 0.92f, 0.83f));
        public readonly Material Deck = Mat("TwinDeck", new Color(0.80f, 0.68f, 0.50f));
        public readonly Material Door = Mat("TwinDoor", new Color(1.00f, 0.60f, 0.15f));
        public readonly Material Exit = Mat("TwinExit", new Color(0.10f, 0.85f, 0.35f), true);
        public readonly Material Route = Mat("TwinRoute", new Color(0.10f, 0.70f, 0.75f), true);
        public readonly Material Spot = Mat("TwinCalibration", new Color(1.00f, 0.82f, 0.10f), true);
        public readonly Material Measured = Mat("TwinWallMeasured", new Color(0.74f, 0.93f, 0.76f));
        public readonly Material Walked = Mat("TwinPath", new Color(0.78f, 0.32f, 0.80f), true);

        public Material RoomFor(string n) =>
            n.Contains("계단") ? Stair : IsCorridor(n) ? Corridor : n.Contains("데크") ? Deck :
            n.Contains("화장실") || n.Contains("엘리베이터") || n.Contains("EPS") || n.Contains("코어") ? Core : Room;
    }

    static Material Mat(string name, Color color, bool unlit = false)
    {
        var shader = Shader.Find(unlit ? "Universal Render Pipeline/Unlit" : "Universal Render Pipeline/Lit");
        string path = $"{AssetDir}/{name}.mat";
        var m = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (m == null) { m = new Material(shader); AssetDatabase.CreateAsset(m, path); }
        else m.shader = shader;
        m.SetColor("_BaseColor", color);
        if (!unlit) m.SetFloat("_Smoothness", 0.1f);
        EditorUtility.SetDirty(m);
        return m;
    }

    // ------------------------------------------------------------ light, camera, previews
    static void AddLightAndCamera(Bounds b)
    {
        var sun = new GameObject("Directional Light").AddComponent<Light>();
        sun.type = LightType.Directional;
        sun.intensity = 1.1f;
        sun.shadows = LightShadows.Soft;
        sun.transform.rotation = Quaternion.Euler(55f, -35f, 0f);

        var cam = new GameObject("Main Camera").AddComponent<Camera>();
        cam.tag = "MainCamera";
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = Background;
        cam.fieldOfView = 45f;
        cam.farClipPlane = 500f;
        Aim(cam.transform, b);
    }

    // from above the plan's bottom-left, looking at the middle of the building
    static void Aim(Transform cam, Bounds b)
    {
        cam.position = b.center + new Vector3(-0.45f, 0.6f, -0.65f).normalized * (b.extents.magnitude * 2.2f);
        cam.LookAt(b.center);
    }

    static void RenderPreviews(Transform root, string dir)
    {
        Directory.CreateDirectory(dir);
        var b = BoundsOf(root);
        var cam = new GameObject("Preview Camera").AddComponent<Camera>();
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = Background;
        const int w = 1200, h = 1600;
        foreach (Transform floor in root)
        {
            foreach (Transform f in root) f.gameObject.SetActive(f == floor);
            cam.orthographic = true;
            cam.orthographicSize = Mathf.Max(b.extents.z, b.extents.x * h / w) + 1f;
            cam.transform.position = new Vector3(b.center.x, floor.position.y + 30f, b.center.z);
            cam.transform.rotation = Quaternion.LookRotation(Vector3.down, Vector3.forward);
            cam.nearClipPlane = 1f;
            cam.farClipPlane = 60f;
            Shot(cam, w, h, Path.Combine(dir, $"twin_{floor.name}_top.png"));
        }
        foreach (Transform f in root) f.gameObject.SetActive(true);
        cam.orthographic = false;
        cam.fieldOfView = 45f;
        cam.nearClipPlane = 0.3f;
        cam.farClipPlane = 500f;
        Aim(cam.transform, b);
        Shot(cam, 1600, 1000, Path.Combine(dir, "twin_oblique.png"));
        Object.DestroyImmediate(cam.gameObject);
    }

    static void Shot(Camera cam, int w, int h, string path)
    {
        var rt = new RenderTexture(w, h, 24, RenderTextureFormat.ARGB32);
        var prev = RenderTexture.active;
        cam.targetTexture = rt;
        cam.aspect = (float)w / h;
        cam.Render();
        RenderTexture.active = rt;
        var tex = new Texture2D(w, h, TextureFormat.RGB24, false);
        tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
        tex.Apply();
        RenderTexture.active = prev;
        cam.targetTexture = null;
        File.WriteAllBytes(path, tex.EncodeToPNG());
        Object.DestroyImmediate(tex);
        rt.Release();
        Object.DestroyImmediate(rt);
        Debug.Log("[Twin] preview " + path);
    }
}
