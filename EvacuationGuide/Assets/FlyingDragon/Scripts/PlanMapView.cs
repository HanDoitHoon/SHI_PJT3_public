using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.XR.Interaction.Toolkit;

namespace FlyingDragon
{
    /// <summary>
    /// Points the wearer records, shown two ways:
    /// - in the room: a dot on the floor with a short post and a label, where they stood
    /// - on a 2D floor plan floating in front of them ("show map"), together with where they are,
    ///   which way they face and where the plan expects the calibration spots
    ///
    /// Points: "mark one" / "mark two" (calibration, from FloorGuide) and "mark here" (numbered
    /// pins). Pins are also appended to Application.persistentDataPath/Marks/marks.csv with their
    /// map coordinates.
    /// Pick mode ("기준점 추가"): the map waits for the wearer to point (hand ray + pinch, or the head
    /// gaze + pinch) at the spot where they stand; the tap snaps to a nearby plan spot (door front,
    /// corridor junction, exit, mark spot) and becomes a reference point (BuildingCalibration).
    /// Keys: N = mark here   V = 2D map on/off
    /// </summary>
    public class PlanMapView : MonoBehaviour
    {
        [SerializeField] FloorGuide m_Guide;
        [SerializeField] bool m_ShowMap;
        [Tooltip("Width/height of the 2D map in meters.")]
        [SerializeField] float m_MapSize = 0.5f;
        [SerializeField] float m_MapDistance = 1.1f;

        static readonly Color k_Mark1 = new Color(1f, 0.55f, 0.1f, 1f);
        static readonly Color k_Mark2 = new Color(1f, 0.85f, 0.15f, 1f);
        static readonly Color k_Pin = new Color(1f, 0.35f, 0.85f, 1f);
        static readonly Color k_Me = new Color(0.3f, 0.9f, 1f, 1f);
        static readonly Color k_Wall = new Color(0.6f, 0.85f, 1f, 0.9f);
        static readonly Color k_Exit = new Color(0.2f, 1f, 0.4f, 1f);
        static readonly Color k_Ref = new Color(1f, 1f, 0.3f, 1f);

        class Point
        {
            public string label;
            public Vector3 world;      // floor point
            public Color color;
            public Transform ar;       // dot + post + label in the room
            public Transform onMap;    // dot on the 2D map
        }

        readonly List<Point> m_Points = new List<Point>();
        Point m_Mark1, m_Mark2;
        int m_PinCount;
        Material m_Mat;
        Font m_Font;
        Texture2D m_DotTex;
        readonly List<Transform> m_Billboards = new List<Transform>();

        // 2D map
        Transform m_Map, m_MapStatic, m_Me;
        TextMesh m_MapTitle, m_MapFooter;
        string m_MapFloor;
        string m_ViewFloor;                    // null: automatic, the floor the wearer stands on
        int m_LastLevel = int.MinValue;

        /// <summary>Floor shown on the 2D map: null = automatic (the floor the wearer is on, follows floor changes).</summary>
        public string ViewFloor
        {
            get => m_ViewFloor;
            set { m_ViewFloor = string.IsNullOrEmpty(value) ? null : value; m_MapFloor = null; }
        }

        /// <summary>Plan drawn on the 2D map now.</summary>
        public FloorPlan ShownPlan
        {
            get
            {
                if (m_Picking || m_Guide == null) return FloorPlanData.Current;
                if (m_ViewFloor != null) { var f = FloorPlanData.Find(m_ViewFloor); if (f != null) return f; }
                return FloorPlanData.FindLevel(m_Guide.PhysicalLevel) ?? FloorPlanData.Current;
            }
        }
        Vector2 m_MapCenter;
        float m_MapScale;

        // pick mode
        bool m_Picking;
        Action<Vector2, string> m_OnPick;
        Transform m_PickLayer;
        BoxCollider m_PickCollider;
        XRSimpleInteractable m_PickInteractable;
        Vector2 m_MapSizePx;

        /// <summary>True while the map waits for "where are you standing?".</summary>
        public bool Picking => m_Picking;

        /// <summary>Show the map and let the wearer tap where they stand; calls back with the (snapped) map point.</summary>
        public void BeginPick(Action<Vector2, string> onPicked)
        {
            m_OnPick = onPicked;
            MapVisible = true;
            m_Picking = true;
            if (m_MapStatic == null || m_MapFloor != ShownPlan.Name) BuildMapStatic();
            // Bigger while aiming, but the whole map (its corners too) must stay in HoloLens' view
            // (~29 degrees tall: ~0.5 m at the map's distance).
            m_Map.localScale = Vector3.one * Mathf.Min(k_PickZoom, k_PickHeight / Mathf.Max(0.05f, m_MapHeight));
            PlaceMapInFront();
            BuildPickLayer();
            m_PickInteractable.enabled = true;
        }

        const float k_PickZoom = 1.6f;
        const float k_PickHeight = 0.46f;   // m, map height while aiming
        float m_MapHeight = 0.5f;

        public void CancelPick()
        {
            m_Picking = false;
            if (m_Map != null) m_Map.localScale = Vector3.one;
            m_OnPick = null;
            if (m_PickInteractable != null) m_PickInteractable.enabled = false;
            if (m_PickLayer != null) m_PickLayer.gameObject.SetActive(false);
        }

        void BuildPickLayer()
        {
            if (m_PickLayer != null) Destroy(m_PickLayer.gameObject);
            m_PickLayer = new GameObject("PickTargets").transform;
            m_PickLayer.SetParent(m_Map, false);
            var bc = BuildingCalibration.Instance;
            if (bc == null) return;
            foreach (var t in bc.SnapTargets())
            {
                MakeQuad(m_PickLayer, "Target", MapLocal(t.map) + new Vector3(0f, 0f, -0.0012f), 0.026f, new Color(0.2f, 1f, 1f, 1f), m_DotTex);
                var label = MakeText(m_PickLayer, t.name, MapLocal(t.map) + new Vector3(0f, 0.011f, -0.0015f), 0.0105f, new Color(1f, 1f, 0.55f, 1f));
                label.anchor = TextAnchor.LowerCenter;
            }
        }

        void OnPickSelect(SelectEnterEventArgs args)
        {
            if (!m_Picking) return;
            var plane = new Plane(-m_Map.forward, m_Map.position);
            Vector3 hit;
            var interactor = args.interactorObject;
            if (interactor is XRRayInteractor ray)
            {
                if (ray.TryGetCurrent3DRaycastHit(out var rh) && rh.collider == m_PickCollider) hit = rh.point;
                else
                {
                    // the hand ray's own direction onto the map
                    var o = ray.rayOriginTransform != null ? ray.rayOriginTransform : ray.transform;
                    var r = new Ray(o.position, o.forward);
                    if (!plane.Raycast(r, out float d)) return;
                    hit = r.GetPoint(d);
                }
            }
            else if (interactor.GetType().Name.Contains("Poke"))
                hit = plane.ClosestPointOnPlane(interactor.GetAttachTransform(m_PickInteractable).position);
            else
            {
                // gaze + pinch: where the head points
                var cam = m_Guide.ViewCamera.transform;
                var r = new Ray(cam.position, cam.forward);
                if (!plane.Raycast(r, out float d)) return;
                hit = r.GetPoint(d);
            }
            PickAt(hit);
        }

        /// <summary>Pick the map point under a world position on the map (also used by tests).</summary>
        public void PickAt(Vector3 worldOnMap)
        {
            var local = m_Map.InverseTransformPoint(worldOnMap);
            var map = new Vector2(local.x / m_MapScale + m_MapCenter.x, -local.y / m_MapScale + m_MapCenter.y);
            PickMap(map);
        }

        public void PickMap(Vector2 map)
        {
            if (!m_Picking) return;
            string what = null;
            if (BuildingCalibration.Instance != null) map = BuildingCalibration.Instance.Snap(map, out what);
            var cb = m_OnPick;
            CancelPick();
            Debug.Log(string.Format("PlanMapView: picked {0} ({1})", map, what));
            cb?.Invoke(map, what);
        }

        /// <summary>Show a reference point (floor dot with label) where the wearer stands.</summary>
        public void ShowReference(int n, Vector3 world) => Add("기준점 " + n, world, k_Ref);

        public bool MapVisible
        {
            get => m_ShowMap;
            set
            {
                m_ShowMap = value;
                if (!value && m_Picking) CancelPick();
                if (m_Map != null) m_Map.gameObject.SetActive(value);
                // The map sits where the guide panel is; its footer carries the panel's key lines.
                if (m_Guide != null) m_Guide.PanelHidden = value;
                if (value) PlaceMapInFront();
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureInScene()
        {
            if (FindObjectOfType<PlanMapView>() != null) return;
            var guide = FindObjectOfType<FloorGuide>();
            if (guide == null) return;
            new GameObject("PlanMapView").AddComponent<PlanMapView>().m_Guide = guide;
        }

        void Start()
        {
            if (m_Guide == null) m_Guide = FindObjectOfType<FloorGuide>();
            m_Mat = new Material(Shader.Find("Sprites/Default"));
            m_Font = Font.CreateDynamicFontFromOSFont(new[] { "Malgun Gothic", "맑은 고딕", "Segoe UI", "Arial" }, 64);
            m_DotTex = MakeDotTexture(64);
            if (m_Guide != null) m_Guide.MarkRecorded += OnMarkRecorded;
            CreateMap();
            MapVisible = m_ShowMap;
        }

        // ---- points -----------------------------------------------------------------------------

        void OnMarkRecorded(int which, Vector3 world)
        {
            if (which == 1)
            {
                Remove(m_Mark1); Remove(m_Mark2); m_Mark2 = null;   // a new "mark one" starts over
                m_Mark1 = Add("① mark one", world, k_Mark1);
            }
            else
            {
                Remove(m_Mark2);
                m_Mark2 = Add("② mark two", world, k_Mark2);
            }
        }

        /// <summary>Drop a numbered pin where the wearer stands. Returns its number.</summary>
        public int MarkHere()
        {
            m_PinCount++;
            var cam = m_Guide.ViewCamera.transform.position;
            var world = new Vector3(cam.x, m_Guide.FloorY, cam.z);
            Add("P" + m_PinCount, world, k_Pin);
            SavePin(m_PinCount, world);
            return m_PinCount;
        }

        public void ClearPins()
        {
            for (int i = m_Points.Count - 1; i >= 0; i--)
                if (m_Points[i] != m_Mark1 && m_Points[i] != m_Mark2) Remove(m_Points[i]);
            m_PinCount = 0;
        }

        /// <summary>Room name (current floor plan) under a recorded point, for spoken feedback.</summary>
        public string RoomName(Vector3 world)
        {
            int r = FloorPlanData.RoomAt(m_Guide.WorldToMap(world));
            return r >= 0 ? FloorPlanData.Rooms[r].Name : null;
        }

        Point Add(string label, Vector3 world, Color color)
        {
            var p = new Point { label = label, world = world, color = color };
            p.ar = MakeArPoint(p);
            p.onMap = MakeQuad(m_Map, "Point " + label, Vector3.zero, 0.018f, color, m_DotTex);
            // The label is a child of the 0.018 m dot: offset in dot units, scale undone.
            var t = MakeText(p.onMap, label, new Vector3(0f, 0.9f, -0.05f), 0.012f, color);
            t.transform.localScale = new Vector3(1f / 0.018f, 1f / 0.018f, 1f);
            m_Points.Add(p);
            return p;
        }

        static readonly Color k_Door = new Color(0.35f, 1f, 0.55f, 1f);
        readonly List<Point> m_DoorPoints = new List<Point>();

        /// <summary>Doors found by their sticker (DoorTagScanner): replaces the door points shown.</summary>
        public void SetDoors(IList<KeyValuePair<string, Vector3>> doors, bool inRoom = true)
        {
            foreach (var p in m_DoorPoints) Remove(p);
            m_DoorPoints.Clear();
            foreach (var d in doors)
            {
                var p = Add(d.Key, d.Value, k_Door);
                if (!inRoom && p.ar != null) p.ar.gameObject.SetActive(false);   // 2D map only
                m_DoorPoints.Add(p);
            }
        }

        void Remove(Point p)
        {
            if (p == null) return;
            if (p.ar != null) { m_Billboards.RemoveAll(b => b == null || b.IsChildOf(p.ar)); Destroy(p.ar.gameObject); }
            if (p.onMap != null) Destroy(p.onMap.gameObject);
            m_Points.Remove(p);
            if (p == m_Mark1) m_Mark1 = null;
            if (p == m_Mark2) m_Mark2 = null;
        }

        Transform MakeArPoint(Point p)
        {
            var root = new GameObject("Mark " + p.label).transform;
            root.SetParent(transform, false);
            root.position = p.world;

            var dot = MakeQuad(root, "Dot", new Vector3(0f, 0.015f, 0f), 0.45f, p.color, m_DotTex);
            dot.localRotation = Quaternion.Euler(90f, 0f, 0f);   // lie flat on the floor

            var post = new GameObject("Post").AddComponent<LineRenderer>();
            post.transform.SetParent(root, false);
            post.useWorldSpace = false;
            post.positionCount = 2;
            post.SetPositions(new[] { Vector3.zero, Vector3.up * 1.3f });
            post.sharedMaterial = m_Mat;
            post.startColor = post.endColor = p.color;
            post.widthMultiplier = 0.02f;
            post.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;

            var label = MakeText(root, p.label, Vector3.up * 1.45f, 0.16f, p.color);
            m_Billboards.Add(label.transform);
            return root;
        }

        void SavePin(int n, Vector3 world)
        {
            try
            {
                var dir = Path.Combine(Application.persistentDataPath, "Marks");
                Directory.CreateDirectory(dir);
                var path = Path.Combine(dir, "marks.csv");
                if (!File.Exists(path)) File.WriteAllText(path, "시각,층,번호,도면 x,도면 y,방,world x,world z\n", Encoding.UTF8);
                var map = m_Guide.WorldToMap(world);
                File.AppendAllText(path, string.Format("{0:yyyy-MM-dd HH:mm:ss},{1},P{2},{3:0},{4:0},\"{5}\",{6:0.00},{7:0.00}\n",
                    DateTime.Now, m_Guide.FloorName, n, map.x, map.y, RoomName(world) ?? "", world.x, world.z), Encoding.UTF8);
            }
            catch (Exception e) { Debug.LogWarning("Pin not saved: " + e.Message); }
        }

        // ---- 2D map -----------------------------------------------------------------------------

        void CreateMap()
        {
            m_Map = new GameObject("PlanMap2D").transform;
            m_Map.SetParent(transform, false);
            m_MapTitle = MakeText(m_Map, "", Vector3.zero, 0.022f, Color.white);
            m_MapFooter = MakeText(m_Map, "", Vector3.zero, 0.013f, new Color(1f, 0.75f, 0.35f, 1f));
            m_MapFooter.anchor = TextAnchor.UpperCenter;
            m_MapFooter.richText = true;
            m_Me = MakeQuad(m_Map, "Me", Vector3.zero, 0.022f, k_Me, MakeArrowTexture(64));

            // Tap surface for pick mode (collider first: the interactable collects colliders on wake).
            var surface = new GameObject("PickSurface");
            surface.transform.SetParent(m_Map, false);
            m_PickCollider = surface.AddComponent<BoxCollider>();
            m_PickCollider.size = new Vector3(m_MapSize, m_MapSize, 0.01f);
            m_PickInteractable = surface.AddComponent<XRSimpleInteractable>();
            m_PickInteractable.selectEntered.AddListener(OnPickSelect);
            m_PickInteractable.enabled = false;
        }

        // Static content (walls, rooms, exits, calibration spots) for the current floor.
        void BuildMapStatic()
        {
            var plan = ShownPlan;
            m_MapFloor = plan.Name;
            if (m_MapStatic != null) Destroy(m_MapStatic.gameObject);
            m_MapStatic = new GameObject("Static").transform;
            m_MapStatic.SetParent(m_Map, false);

            var min = new Vector2(float.MaxValue, float.MaxValue);
            var max = new Vector2(float.MinValue, float.MinValue);
            foreach (var wall in plan.Walls)
                foreach (var v in wall) { min = Vector2.Min(min, v); max = Vector2.Max(max, v); }
            m_MapCenter = (min + max) * 0.5f;
            var size = max - min;
            m_MapScale = m_MapSize / Mathf.Max(size.x, size.y);
            m_MapHeight = size.y * m_MapScale;

            // Dim backing so the lines read against the room (pure black would be invisible on HoloLens).
            if (m_PickCollider != null)
            {
                m_PickCollider.size = new Vector3(size.x * m_MapScale + 0.04f, size.y * m_MapScale + 0.04f, 0.01f);
                m_PickCollider.center = new Vector3(0f, 0f, 0.003f);
            }
            if (m_Picking) BuildPickLayer();
            var back = MakeQuad(m_MapStatic, "Back", new Vector3(0f, 0f, 0.002f), 1f, new Color(0.05f, 0.12f, 0.2f, 0.55f), null);
            back.localScale = new Vector3(size.x * m_MapScale + 0.04f, size.y * m_MapScale + 0.15f, 1f);
            back.localPosition = new Vector3(0f, -0.005f, 0.002f);
            back.GetComponent<Renderer>().material.renderQueue = 2980;   // behind lines, dots and labels

            foreach (var wall in plan.Walls)
            {
                var pts = new Vector3[wall.Length];
                for (int i = 0; i < wall.Length; i++) pts[i] = MapLocal(wall[i]);
                var lr = new GameObject("Wall").AddComponent<LineRenderer>();
                lr.transform.SetParent(m_MapStatic, false);
                lr.useWorldSpace = false;
                lr.positionCount = pts.Length;
                lr.SetPositions(pts);
                lr.sharedMaterial = m_Mat;
                lr.startColor = lr.endColor = k_Wall;
                lr.widthMultiplier = 0.002f;
                lr.alignment = LineAlignment.TransformZ;
                lr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            }
            foreach (var room in plan.Rooms)
                if (room.Labeled) MakeText(m_MapStatic, room.Name.Replace(" · ", "\n"), MapLocal(room.Area.center), 0.0135f, new Color(1f, 1f, 1f, 0.9f));
            if (plan.Exits != null)
                foreach (int e in plan.Exits)
                    MakeQuad(m_MapStatic, "Exit", MapLocal(plan.Nodes[e]), 0.014f, k_Exit, m_DotTex);

            if (plan.MarkANote != null)
            {
                MakeText(m_MapStatic, "★원점①", MapLocal(plan.MarkA) + new Vector3(0.03f, 0f, 0f), 0.012f, k_Mark1);
                MakeQuad(m_MapStatic, "Target A", MapLocal(plan.MarkA), 0.012f, new Color(k_Mark1.r, k_Mark1.g, k_Mark1.b, 0.45f), m_DotTex);
                MakeText(m_MapStatic, "②", MapLocal(plan.MarkB) + new Vector3(0.014f, 0f, 0f), 0.012f, k_Mark2);
                MakeQuad(m_MapStatic, "Target B", MapLocal(plan.MarkB), 0.012f, new Color(k_Mark2.r, k_Mark2.g, k_Mark2.b, 0.45f), m_DotTex);
            }
            m_MapTitle.transform.localPosition = new Vector3(0f, size.y * m_MapScale * 0.5f + 0.04f, -0.001f);
            m_MapFooter.transform.localPosition = new Vector3(0f, -size.y * m_MapScale * 0.5f - 0.012f, -0.001f);
        }

        LineRenderer m_RouteLine;

        // Room / exit guidance route on the plan, from the wearer's dot (same route as the floor arrows).
        void UpdateRouteLine()
        {
            var r = m_Guide.RouteMap;
            if (m_RouteLine == null)
            {
                m_RouteLine = new GameObject("Route").AddComponent<LineRenderer>();
                m_RouteLine.transform.SetParent(m_Map, false);
                m_RouteLine.useWorldSpace = false;
                m_RouteLine.sharedMaterial = m_Mat;
                m_RouteLine.startColor = m_RouteLine.endColor = new Color(0.25f, 1f, 0.45f, 0.95f);
                m_RouteLine.widthMultiplier = 0.004f;
                m_RouteLine.alignment = LineAlignment.TransformZ;
                m_RouteLine.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            }
            m_RouteLine.positionCount = r.Count;
            for (int i = 0; i < r.Count; i++) m_RouteLine.SetPosition(i, MapLocal(r[i]) + new Vector3(0f, 0f, -0.0005f));
        }

        Vector3 MapLocal(Vector2 map) =>
            new Vector3((map.x - m_MapCenter.x) * m_MapScale, -(map.y - m_MapCenter.y) * m_MapScale, -0.001f);

        void PlaceMapInFront()
        {
            if (m_Map == null || m_Guide == null || m_Guide.ViewCamera == null) return;
            var cam = m_Guide.ViewCamera.transform;
            var fwd = Vector3.ProjectOnPlane(cam.forward, Vector3.up);
            if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.forward;
            m_Map.position = cam.position + fwd.normalized * m_MapDistance + Vector3.up * 0.05f;
        }

        void UpdateMap()
        {
            // Automatic: the wearer's floor.  Picked another floor and then changed floors: follow the new one.
            int level = m_Guide.PhysicalLevel;
            if (m_LastLevel != int.MinValue && level != m_LastLevel) m_ViewFloor = null;
            m_LastLevel = level;
            var shown = ShownPlan;
            if (m_MapFloor != shown.Name || m_MapStatic == null) BuildMapStatic();
            var cam = m_Guide.ViewCamera.transform;

            // Lazy follow, like the guide panel but above it.
            var fwd = Vector3.ProjectOnPlane(cam.forward, Vector3.up);
            if (fwd.sqrMagnitude > 1e-4f && !m_Picking)   // hold still while the wearer aims at it
            {
                var target = cam.position + fwd.normalized * m_MapDistance + Vector3.up * 0.05f;
                m_Map.position = Vector3.Lerp(m_Map.position, target, 1f - Mathf.Exp(-3f * Time.deltaTime));
            }
            m_Map.rotation = Quaternion.LookRotation(m_Map.position - cam.position, Vector3.up);

            var current = FloorPlanData.Current;
            bool same = shown == current;              // route, pins and the dot are in this plan's frame
            bool mine = same || shown.Level == level;  // the wearer stands on the floor shown
            var here = m_Guide.CurrentMapPosition;
            if (!same) here = FloorPlanData.MapBetween(current, shown, here);
            m_Me.gameObject.SetActive(mine);
            m_Me.localPosition = MapLocal(here) + new Vector3(0f, 0f, -0.002f);
            UpdateRouteLine();
            if (!same) m_RouteLine.positionCount = 0;
            m_Me.localRotation = Quaternion.Euler(0f, 0f, -m_Guide.CurrentMapHeading);   // map heading: clockwise from up
            foreach (var p in m_Points)
            {
                p.onMap.gameObject.SetActive(same);
                p.onMap.localPosition = MapLocal(m_Guide.WorldToMap(p.world)) + new Vector3(0f, 0f, -0.0015f);
            }

            int room = mine ? shown.RoomAt(here) : -1;
            var standing = FloorPlanData.FindLevel(level);
            string where = room >= 0 ? shown.Rooms[room].Name : "도면 밖";
            m_MapTitle.text = m_Picking
                ? "지금 서 있는 곳을 가리키고 집으세요"
                : m_ViewFloor == null ? string.Format("{0} 도면 (자동) · 현재 {1}", shown.Name, where)
                : mine ? string.Format("{0} 도면 · 현재 {1}", shown.Name, where)
                : string.Format("{0} 도면 보기 · 지금 {1}에 있음", shown.Name, standing != null ? standing.Name : "?");
            var heard = m_Guide.HeardText;
            // The map is narrow (~0.33 m): break the long notes into short lines.
            m_MapFooter.text = (m_Guide.CalibrationNote ?? "").Replace(" · ", "\n").Replace(" → ", "\n→ ")
                + (string.IsNullOrEmpty(heard) ? "" : "\n<color=#80E0FF>들음: \"" + heard.Split(new[] { " → " }, StringSplitOptions.None)[0] + "\"</color>");
        }

        // ---- update -----------------------------------------------------------------------------

        void Update()
        {
            var kb = Keyboard.current;
            if (kb != null && m_Guide != null)
            {
                if (kb.nKey.wasPressedThisFrame) MarkHere();
                if (kb.vKey.wasPressedThisFrame) MapVisible = !MapVisible;
            }
            if (m_Guide == null || m_Guide.ViewCamera == null) return;
            if (m_ShowMap && m_Guide.Anchored) UpdateMap();

            // Recorded points sit on the floor: follow the (refined) floor height of this storey.
            if (m_Guide.Anchored)
                foreach (var p in m_Points)
                {
                    if (p.ar == null) continue;
                    float dy = p.ar.position.y - m_Guide.FloorY;
                    if (Mathf.Abs(dy) < 0.5f && Mathf.Abs(dy) > 0.005f)
                        p.ar.position = new Vector3(p.ar.position.x, m_Guide.FloorY, p.ar.position.z);
                }
        }

        void LateUpdate()
        {
            if (m_Guide == null || m_Guide.ViewCamera == null) return;
            var cam = m_Guide.ViewCamera.transform.position;
            foreach (var t in m_Billboards)
            {
                if (t == null) continue;
                var d = t.position - cam; d.y = 0f;
                if (d.sqrMagnitude > 1e-4f) t.rotation = Quaternion.LookRotation(d, Vector3.up);
            }
        }

        // ---- primitives -------------------------------------------------------------------------

        Transform MakeQuad(Transform parent, string name, Vector3 localPos, float size, Color color, Texture2D tex)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Quad);
            go.name = name;
            Destroy(go.GetComponent<Collider>());
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;
            go.transform.localScale = new Vector3(size, size, 1f);
            var mr = go.GetComponent<MeshRenderer>();
            mr.material = m_Mat;
            if (tex != null) mr.material.mainTexture = tex;
            mr.material.color = color;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            return go.transform;
        }

        TextMesh MakeText(Transform parent, string text, Vector3 localPos, float height, Color color)
        {
            var go = new GameObject("Text");
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;
            var tm = go.AddComponent<TextMesh>();
            tm.font = m_Font;
            tm.text = text;
            tm.fontSize = 64;
            tm.characterSize = height * 10f / 64f;
            tm.anchor = TextAnchor.MiddleCenter;
            tm.alignment = TextAlignment.Center;
            tm.color = color;
            go.GetComponent<MeshRenderer>().sharedMaterial = m_Font.material;
            return tm;
        }

        static Texture2D MakeDotTexture(int size)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
            float r = size * 0.5f;
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float d = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), new Vector2(r, r));
                // filled disc with a brighter rim
                float a = Mathf.Clamp01(r - d);
                float rim = Mathf.Clamp01(1f - Mathf.Abs(d - (r - 3f)) / 2f);
                tex.SetPixel(x, y, new Color(1f, 1f, 1f, Mathf.Max(a * 0.6f, rim)));
            }
            tex.Apply();
            return tex;
        }

        static Texture2D MakeArrowTexture(int size)
        {
            // triangle pointing to the texture top (= the wearer's facing on the map)
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float v = (y + 0.5f) / size, u = Mathf.Abs((x + 0.5f) / size - 0.5f);
                bool inside = v > 0.1f && v < 0.95f && u < (0.95f - v) * 0.5f;
                tex.SetPixel(x, y, new Color(1f, 1f, 1f, inside ? 1f : 0f));
            }
            tex.Apply();
            return tex;
        }

        void OnDestroy()
        {
            if (m_Guide != null) m_Guide.MarkRecorded -= OnMarkRecorded;
            if (m_Mat != null) Destroy(m_Mat);
        }
    }
}
