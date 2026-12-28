using System.Collections.Generic;
using UnityEngine;

namespace FlyingDragon
{
    /// <summary>
    /// One floor: walls, rooms and the evacuation route network, in map pixels (origin top-left,
    /// y down), read off the building's evacuation sign for that floor.
    /// </summary>
    public class FloorPlan
    {
        public struct Room
        {
            public string Name, English;
            public Rect Area;
            public int Entry;   // route node used to leave the room; -1 = nearest node (corridors)
            public bool Labeled;
            public Room(string name, string english, float x0, float y0, float x1, float y1, int entry, bool labeled = true)
            {
                Name = name; English = english; Area = Rect.MinMaxRect(x0, y0, x1, y1); Entry = entry; Labeled = labeled;
            }
        }

        public string Name;
        public int Level;                     // storey number (3 = 3F); 0 = lobby
        // A point that sits at the same place on every floor (the north-west corner of the
        // stair/WC core), so plans of different floors can be lined up with each other.
        public Vector2 Reference;
        public float PixelsPerMeter;          // map px per meter (FloorPlanData.MapPixelsPerMeter once fitted)
        public Vector2 StartPosition;         // where the wearer stands when the plan is anchored
        public float StartHeading;            // map heading they face then (deg clockwise from map up)
        public string StartNote;              // where that is, in words
        // Two-point calibration: two easy-to-find spots far apart (stand there, say "mark one/two").
        public Vector2 MarkA, MarkB;
        public string MarkANote, MarkBNote;
        public Vector2[][] Walls;
        public Room[] Rooms;                  // specific rooms first; corridors last
        public Vector2[] Nodes;
        public int[,] Edges;
        public int[] Exits;
        public string[] ExitNames;            // parallel to Exits

        // ---- fitting the sketch to the surveyed building outline ------------------------------------
        // Evacuation signs are not to scale. Each plan is traced in the sign's own pixels ("sketch px")
        // and then stretched onto the building's real outline (from the map), one axis at a time:
        // sketch x/y knots (the outline's corners on the sign) go to the outline's x/y in meters, and
        // straight-line in between. The sign's axes are kept, so rooms stay rectangles.
        // Map px after fitting = FloorPlanData.MapMargin + meters * FloorPlanData.MapPixelsPerMeter.
        public const int Version = 3;         // 3 = 로비 + 1F added, levels renumbered; 2 = fitted to the surveyed outline; 1 = raw sketch px
        public float[] SketchX, MetersX, SketchY, MetersY;

        static float Knot(float s, float[] k, float[] m)
        {
            if (k == null || k.Length < 2) return s;
            int i = 1;
            while (i < k.Length - 1 && s > k[i]) i++;
            return m[i - 1] + (s - k[i - 1]) * (m[i] - m[i - 1]) / (k[i] - k[i - 1]);
        }

        /// <summary>A point in the sign's own pixels (as traced; checklist files use these) on the fitted map.</summary>
        public Vector2 SketchToMap(Vector2 s)
        {
            if (SketchX == null) return s;
            return new Vector2(FloorPlanData.MapMargin + Knot(s.x, SketchX, MetersX) * FloorPlanData.MapPixelsPerMeter,
                               FloorPlanData.MapMargin + Knot(s.y, SketchY, MetersY) * FloorPlanData.MapPixelsPerMeter);
        }

        /// <summary>Stretch everything traced in sketch px onto the real outline (see above).</summary>
        public FloorPlan FitTo(Vector2[] outlineMeters, float[] sketchX, float[] metersX, float[] sketchY, float[] metersY)
        {
            SketchX = sketchX; MetersX = metersX; SketchY = sketchY; MetersY = metersY;
            Reference = SketchToMap(Reference);
            StartPosition = SketchToMap(StartPosition);
            MarkA = SketchToMap(MarkA);
            MarkB = SketchToMap(MarkB);
            for (int w = 0; w < Walls.Length; w++)
                for (int i = 0; i < Walls[w].Length; i++) Walls[w][i] = SketchToMap(Walls[w][i]);
            // The outer wall is the surveyed outline itself (the sign's outer line is hand-drawn).
            var outer = new Vector2[outlineMeters.Length + 1];
            for (int i = 0; i <= outlineMeters.Length; i++)
                outer[i] = Vector2.one * FloorPlanData.MapMargin + outlineMeters[i % outlineMeters.Length] * FloorPlanData.MapPixelsPerMeter;
            Walls[0] = outer;
            for (int r = 0; r < Rooms.Length; r++)
            {
                var a = SketchToMap(Rooms[r].Area.min);
                var b = SketchToMap(Rooms[r].Area.max);
                Rooms[r].Area = Rect.MinMaxRect(a.x, a.y, b.x, b.y);
            }
            for (int i = 0; i < Nodes.Length; i++) Nodes[i] = SketchToMap(Nodes[i]);
            PixelsPerMeter = FloorPlanData.MapPixelsPerMeter;
            return this;
        }

        /// <summary>Whether this floor has an evacuation route network (all floors have one now).</summary>
        public bool HasRoutes => Exits != null && Exits.Length > 0;

        /// <summary>Is a map point inside the building outline (Walls[0])?</summary>
        public bool InsideOutline(Vector2 p)
        {
            var o = Walls[0];
            bool c = false;
            for (int i = 0, j = o.Length - 1; i < o.Length; j = i++)
                if ((o[i].y > p.y) != (o[j].y > p.y) && p.x < (o[j].x - o[i].x) * (p.y - o[i].y) / (o[j].y - o[i].y) + o[i].x) c = !c;
            return c;
        }

        /// <summary>Distance (map px) from a point to the building outline.</summary>
        public float OutlineDistance(Vector2 p)
        {
            var o = Walls[0];
            float best = float.MaxValue;
            for (int i = 1; i < o.Length; i++)
            {
                var ab = o[i] - o[i - 1];
                float t = Mathf.Clamp01(Vector2.Dot(p - o[i - 1], ab) / Mathf.Max(ab.sqrMagnitude, 1e-6f));
                best = Mathf.Min(best, Vector2.Distance(p, o[i - 1] + ab * t));
            }
            return best;
        }

        public string ExitName(int node)
        {
            for (int i = 0; i < Exits.Length; i++) if (Exits[i] == node) return ExitNames[i];
            return "";
        }

        /// <summary>Index of the room containing a map point, or -1.</summary>
        public int RoomAt(Vector2 map)
        {
            for (int i = 0; i < Rooms.Length; i++)
                if (Rooms[i].Area.Contains(map)) return i;
            return -1;
        }

        /// <summary>Route node for a map point: its room's entry node, else the nearest node.</summary>
        int NodeFor(Vector2 p)
        {
            int room = RoomAt(p);
            int n = room >= 0 ? Rooms[room].Entry : -1;
            if (n >= 0) return n;
            float best = float.MaxValue;
            for (int i = 0; i < Nodes.Length; i++)
            {
                float d = (Nodes[i] - p).sqrMagnitude;
                if (d < best) { best = d; n = i; }
            }
            return n;
        }

        /// <summary>A room's middle node (not a stair/exit): routes must not lead the wearer there to get out.</summary>
        bool InsideNode(int node)
        {
            if (Exits != null) foreach (int e in Exits) if (e == node) return false;
            foreach (var r in Rooms) if (r.Entry == node) return true;
            return false;
        }

        /// <summary>
        /// Nearest point on a route line (corridor lines first; lines into a room's middle only when nothing
        /// else exists). a/b are that line's ends; q the point on it.
        /// </summary>
        void Snap(Vector2 p, out int a, out int b, out Vector2 q)
        {
            a = b = -1; q = p;
            float best = float.MaxValue;
            for (int pass = 0; pass < 2 && a < 0; pass++)
                for (int e = 0; e < Edges.GetLength(0); e++)
                {
                    int u = Edges[e, 0], v = Edges[e, 1];
                    if (pass == 0 && (InsideNode(u) || InsideNode(v))) continue;
                    var ab = Nodes[v] - Nodes[u];
                    float t = Mathf.Clamp01(Vector2.Dot(p - Nodes[u], ab) / Mathf.Max(ab.sqrMagnitude, 1e-6f));
                    var c = Nodes[u] + ab * t;
                    float d = (c - p).sqrMagnitude;
                    if (d < best) { best = d; a = u; b = v; q = c; }
                }
        }

        // Shortest distances from point q on line a-b to every node.
        float[] Distances(int a, int b, Vector2 q, out int[] prev)
        {
            int n = Nodes.Length;
            var dist = new float[n];
            prev = new int[n];
            var done = new bool[n];
            for (int i = 0; i < n; i++) { dist[i] = float.MaxValue; prev[i] = -1; }
            dist[a] = (Nodes[a] - q).magnitude;
            dist[b] = Mathf.Min(dist[b], (Nodes[b] - q).magnitude);
            for (int iter = 0; iter < n; iter++)
            {
                int u = -1;
                for (int i = 0; i < n; i++) if (!done[i] && (u < 0 || dist[i] < dist[u])) u = i;
                if (u < 0 || dist[u] == float.MaxValue) break;
                done[u] = true;
                for (int e = 0; e < Edges.GetLength(0); e++)
                {
                    int x = Edges[e, 0], y = Edges[e, 1];
                    int v = x == u ? y : y == u ? x : -1;
                    if (v < 0) continue;
                    float nd = dist[u] + (Nodes[x] - Nodes[y]).magnitude;
                    if (nd < dist[v]) { dist[v] = nd; prev[v] = u; }
                }
            }
            return dist;
        }

        static void AddPoint(List<Vector2> route, Vector2 p)
        {
            if (route.Count == 0 || (route[route.Count - 1] - p).sqrMagnitude > 1f) route.Add(p);
        }

        static void AddNodes(List<Vector2> route, Vector2[] nodes, int[] prev, int last)
        {
            var list = new List<int>();
            for (int v = last; v >= 0; v = prev[v]) list.Insert(0, v);
            foreach (int v in list) AddPoint(route, nodes[v]);
        }

        /// <summary>
        /// Start of a route: the wearer's spot; inside a room also its door (the mapped door when known, else
        /// the plan's door spot next to the room's middle node); then the nearest point on a corridor line.
        /// </summary>
        void Begin(Vector2 from, Vector2? door, List<Vector2> route, out int a, out int b, out Vector2 q)
        {
            route.Add(from);
            var leave = from;
            int room = RoomAt(from);
            int entry = room >= 0 ? Rooms[room].Entry : -1;
            if (entry >= 0 && InsideNode(entry))
            {
                if (door.HasValue) leave = door.Value;
                else
                    for (int e = 0; e < Edges.GetLength(0); e++)
                    {
                        int x = Edges[e, 0], y = Edges[e, 1];
                        int v = x == entry ? y : y == entry ? x : -1;
                        if (v >= 0 && !InsideNode(v)) { leave = Nodes[v]; break; }
                    }
                AddPoint(route, leave);
            }
            Snap(leave, out a, out b, out q);
            AddPoint(route, q);
        }

        /// <summary>Route (map pixels) from one map point to another (a room or door), both ends included.</summary>
        public List<Vector2> RouteTo(Vector2 from, Vector2 to, Vector2? door = null)
        {
            var route = new List<Vector2>();
            if (Nodes == null || Nodes.Length == 0 || Edges == null) { route.Add(from); route.Add(to); return route; }
            if (RoomAt(from) >= 0 && RoomAt(from) == RoomAt(to)) { route.Add(from); route.Add(to); return route; }
            Begin(from, door, route, out int a, out int b, out Vector2 q);
            Snap(to, out int ga, out int gb, out Vector2 gq);
            bool sameLine = (a == ga && b == gb) || (a == gb && b == ga);
            if (!sameLine)
            {
                var dist = Distances(a, b, q, out var prev);
                float da = dist[ga] + (Nodes[ga] - gq).magnitude, db = dist[gb] + (Nodes[gb] - gq).magnitude;
                int last = da <= db ? ga : gb;
                if (dist[last] < float.MaxValue) AddNodes(route, Nodes, prev, last);
            }
            AddPoint(route, gq);
            AddPoint(route, to);
            if (route.Count < 2) route.Add(to);
            return route;
        }

        /// <summary>Route (map pixels) from a map point to the nearest exit, starting with the point itself.</summary>
        public List<Vector2> RouteToExit(Vector2 from, out int exitNode, Vector2? door = null)
        {
            var route = new List<Vector2>();
            Begin(from, door, route, out int a, out int b, out Vector2 q);
            var dist = Distances(a, b, q, out var prev);
            exitNode = -1;
            foreach (int e in Exits) if (exitNode < 0 || dist[e] < dist[exitNode]) exitNode = e;
            if (exitNode >= 0 && dist[exitNode] < float.MaxValue) AddNodes(route, Nodes, prev, exitNode);
            if (route.Count < 2 && exitNode >= 0) route.Add(Nodes[exitNode]);
            return route;
        }
    }

    /// <summary>
    /// The building's floor plans. FloorGuide selects one by name (Select); the static members
    /// below forward to the selected floor.
    /// </summary>
    public static class FloorPlanData
    {
        static Vector2 V(float x, float y) => new Vector2(x, y);

        // ---- the building: Samsung Heavy Industries DT Campus, Geoje (OSM way 395202884) ---------------
        // Outline measured from OpenStreetMap, in meters along the signs' own axes: x to the right,
        // y down the sign. Sign "up" faces compass bearing ~208° (SSW); the notch (top right on the
        // signs) is the 7.4 x 16 m cut-out corner. Declared before the floors (static init order).
        public const float MapPixelsPerMeter = 20f;
        public const float MapMargin = 20f;
        public const float SignUpBearing = 208.2f;
        static readonly Vector2[] Outline =
        {
            V(0f, 0f), V(24.5f, 0f), V(24.5f, 16.05f), V(31.9f, 16.05f), V(31.9f, 44.15f), V(0f, 44.15f),
        };
        static readonly float[] OutlineX = { 0f, 24.5f, 31.9f };    // sign's left side, notch, right side
        static readonly float[] OutlineY = { 0f, 16.05f, 44.15f };  // top, notch bottom, bottom

        // The core (stairs, shafts, toilets, lift) is the same on every storey. It is taken from the
        // 2F/3F sign, which draws it in most detail, and put on every floor, so stairs and lifts line
        // up exactly between floors. Meters on the fitted plan: x from the core's west wall to its east
        // wall (= the notch line), y = walls from north to south.
        static readonly float CoreX0 = 14.05f, CoreX1 = 24.5f;
        static readonly float[] CoreY = { 0f, 5.8f, 8.65f, 15.4f, 22.6f, 26.95f, 29.7f };
        // north stair | shafts | men's WC | women's WC | south stair | lift
        static readonly string[] CoreKo = { null, "EPS · PS", "화장실 (남)", "화장실 (여)", null, "엘리베이터" };
        static readonly string[] CoreEn = { null, "Shafts", "Men's WC", "Women's WC", null, "Elevator" };
        static readonly bool[] CoreLabeled = { true, false, true, true, true, false };

        static float Px(float meters) => MapMargin + meters * MapPixelsPerMeter;

        static Vector2[] OutlinePx()
        {
            var o = new Vector2[Outline.Length + 1];
            for (int i = 0; i <= Outline.Length; i++) o[i] = new Vector2(Px(Outline[i % Outline.Length].x), Px(Outline[i % Outline.Length].y));
            return o;
        }

        /// <summary>Compass word (북, 북동, ...) for a direction on the map (x right, y down).</summary>
        public static string Compass(Vector2 mapDir)
        {
            float bearing = SignUpBearing + Mathf.Atan2(mapDir.x, -mapDir.y) * Mathf.Rad2Deg;
            string[] w = { "북", "북동", "동", "남동", "남", "남서", "서", "북서" };
            return w[Mathf.RoundToInt(Mathf.Repeat(bearing, 360f) / 45f) % 8];
        }

        /// <summary>The outline's corners (map px) with a name to find them by, e.g. "남동쪽 바깥 모서리".</summary>
        public static List<KeyValuePair<Vector2, string>> OutlineCorners()
        {
            var list = new List<KeyValuePair<Vector2, string>>();
            var c = Vector2.zero;
            foreach (var v in Outline) c += v;
            c /= Outline.Length;
            int n = Outline.Length;
            for (int i = 0; i < n; i++)
            {
                Vector2 prev = Outline[(i + n - 1) % n], v = Outline[i], next = Outline[(i + 1) % n];
                var a = v - prev; var b = next - v;
                bool inner = a.x * b.y - a.y * b.x < 0f;      // the notch's inside corner (outline is clockwise on screen)
                string name = "모서리 " + (i + 1) + " · " + (inner ? "꺾인 안쪽 (" + Compass(v - c) + ")" : Compass(v - c) + "쪽");
                list.Add(new KeyValuePair<Vector2, string>(new Vector2(Px(v.x), Px(v.y)), name));
            }
            return list;
        }

        // ---- 로비 (ground floor) -------------------------------------------------------------------------
        // Traced from the lobby sign photo, which is drawn upside down compared with the other signs:
        // coordinates are in the photo's crop turned 180 degrees (lobby_rot, 1080 x 1640). The ground
        // floor is shorter on the wing side (the wing ends ~36.7 m down; past it is open under the
        // upper floors) and the main entrance (방풍실-1) is in that corner. It is also the floor to mark
        // from outside the building (outline corners).
        public static readonly FloorPlan Lobby = WithCore(new FloorPlan
        {
            Name = "로비",
            Level = 1,
            Reference = V(460f, 15f),
            PixelsPerMeter = 34f,
            StartPosition = V(415f, 1200f),
            StartHeading = 0f,
            StartNote = "로비 (주 출입구 안쪽), 북쪽 계단 방향을 보고",
            MarkA = V(415, 875), MarkANote = "남쪽 계단 문 앞 복도 (로비)",
            MarkB = V(415, 115), MarkBNote = "북쪽 계단 문 앞 복도 (로비)",
            Walls = new[]
            {
                new[] { V(40, 15), V(755, 15), V(755, 555), V(1050, 555), V(1050, 1570), V(40, 1570), V(40, 15) }, // outer
                new[] { V(370, 15), V(370, 1570) },              // west rooms | corridor
                new[] { V(40, 158), V(370, 158) },               // 미화원실 | 상담실
                new[] { V(40, 283), V(370, 283) },               // 상담실 | 교무실
                new[] { V(40, 792), V(370, 792) },               // 교무실 | 행정실
                new[] { V(40, 948), V(370, 948) },               // 행정실 | 방풍실-2
                new[] { V(40, 1035), V(370, 1035) },             // 방풍실-2 | 설계교육장
                new[] { V(755, 1060), V(755, 1300), V(1050, 1300) }, // 탁구장 west + south walls (open past it)
                new[] { V(620, 1305), V(780, 1305), V(780, 1530), V(620, 1530) }, // 방풍실-1 (main entrance)
            },
            Rooms = new[]
            {
                new FloorPlan.Room("미화원실", "Cleaners' Room", 40, 15, 370, 158, 19),
                new FloorPlan.Room("상담실", "Counselling", 40, 158, 370, 283, 3),
                new FloorPlan.Room("교무실", "Staff Office", 40, 283, 370, 792, 5),
                new FloorPlan.Room("행정실", "Admin Office", 40, 792, 370, 948, 8),
                new FloorPlan.Room("방풍실-2 (출입구)", "Side Entrance", 40, 948, 370, 1035, 10),
                new FloorPlan.Room("설계교육장", "Design Training Room", 40, 1035, 370, 1570, 15),
                new FloorPlan.Room("탁구장", "Table Tennis", 755, 555, 1050, 1300, 14),
                new FloorPlan.Room("방풍실-1 (주 출입구)", "Main Entrance", 620, 1305, 780, 1530, 17),
                new FloorPlan.Room("로비", "Lobby", 370, 1060, 755, 1570, 12),
                new FloorPlan.Room("복도", "Corridor", 370, 15, 460, 1060, -1, false),
            },
            Nodes = new[]
            {
                V(560, 115),  // 0  exit: north stair
                V(415, 115),  // 1  corridor at north stair
                V(415, 220),  // 2  corridor at 상담실
                V(200, 220),  // 3  inside 상담실
                V(415, 540),  // 4  corridor at 교무실
                V(200, 540),  // 5  inside 교무실
                V(415, 875),  // 6  corridor at south stair
                V(560, 875),  // 7  exit: south stair
                V(200, 870),  // 8  inside 행정실
                V(415, 990),  // 9  corridor at 방풍실-2
                V(210, 990),  // 10 inside 방풍실-2
                V(45, 990),   // 11 exit: 방풍실-2 outer door
                V(415, 1200), // 12 lobby
                V(700, 1150), // 13 lobby at 탁구장 door
                V(900, 930),  // 14 inside 탁구장
                V(200, 1300), // 15 inside 설계교육장
                V(415, 1440), // 16 lobby south
                V(700, 1440), // 17 inside 방풍실-1
                V(790, 1440), // 18 exit: main entrance outer door
                V(200, 90),   // 19 inside 미화원실
            },
            Edges = new[,]
            {
                { 0, 1 }, { 1, 2 }, { 2, 3 }, { 2, 4 }, { 4, 5 }, { 4, 6 }, { 6, 7 }, { 6, 8 }, { 6, 9 },
                { 9, 10 }, { 10, 11 }, { 9, 12 }, { 12, 13 }, { 13, 14 }, { 12, 15 }, { 12, 16 }, { 16, 17 },
                { 17, 18 }, { 1, 19 },
            },
            Exits = new[] { 0, 7, 11, 18 },
            ExitNames = new[] { "북쪽 계단", "남쪽 계단", "방풍실-2 출입구", "주 출입구 (방풍실-1)" },
        }.FitTo(Outline, new[] { 40f, 755f, 1050f }, OutlineX, new[] { 15f, 555f, 1570f }, OutlineY),
            "계단 (북)", "Stair (north)", "계단 (남)", "Stair (south)", 0, 7,
            new[] { 13.4f, 17.2f }, new[] { "세미나실-5", "화장실 (남)", "화장실 (여)" },
            new[] { "Seminar Room 5", "Men's WC", "Women's WC" });

        // ---- 1F -------------------------------------------------------------------------------------------
        // Traced from the 1F sign photo (crop f1_crop, 970 x 1430). Like 2F, but the south row is one
        // large lecture hall and 강의실-4, and the core has a hall (홀/복도) with doors out to the east
        // (the ground is higher on that side), so 1F has three ways out.
        public static readonly FloorPlan Floor1 = WithCore(new FloorPlan
        {
            Name = "1F",
            Level = 2,
            Reference = V(370f, 15f),
            PixelsPerMeter = 28f,
            StartPosition = V(335f, 900f),
            StartHeading = 0f,
            StartNote = "피난안내도(엘리베이터 앞 복도), 북쪽을 보고",
            MarkA = V(335, 770), MarkANote = "남쪽 계단(계단실-1) 문 앞 복도",
            MarkB = V(335, 100), MarkBNote = "북쪽 계단(계단실-2) 문 앞 복도",
            Walls = new[]
            {
                new[] { V(15, 15), V(645, 15), V(645, 470), V(920, 470), V(920, 1405), V(15, 1405), V(15, 15) }, // outer
                new[] { V(295, 15), V(295, 1040) },              // west classrooms | corridor
                new[] { V(15, 365), V(295, 365) },               // ① | ②
                new[] { V(15, 695), V(295, 695) },               // ② | ③
                new[] { V(15, 1040), V(920, 1040) },             // south row north wall
                new[] { V(640, 1040), V(640, 1405) },            // 대강의실 | 강의실-4
                new[] { V(650, 940), V(920, 940) },              // east classroom south wall
            },
            Rooms = new[]
            {
                new FloorPlan.Room("1F 강의실 ①", "Room 1", 15, 15, 295, 365, 12),
                new FloorPlan.Room("1F 강의실 ②", "Room 2", 15, 365, 295, 695, 13),
                new FloorPlan.Room("1F 강의실 ③", "Room 3", 15, 695, 295, 1040, 14),
                new FloorPlan.Room("1F 강의실 (동쪽)", "East Classroom", 650, 470, 920, 940, 18),
                new FloorPlan.Room("대강의실", "Lecture Hall", 15, 1040, 640, 1405, 16),
                new FloorPlan.Room("강의실-4", "Room 4", 640, 1040, 920, 1405, 17),
                new FloorPlan.Room("복도", "Corridor", 295, 15, 370, 1040, -1, false),
                new FloorPlan.Room("복도", "Corridor", 295, 940, 920, 1040, -1, false),
            },
            Nodes = new[]
            {
                V(420, 100),  // 0  exit: north stair (계단실-2)
                V(335, 100),  // 1  corridor at north stair
                V(335, 190),  // 2  corridor at ① door
                V(335, 340),  // 3  corridor at the hall
                V(480, 340),  // 4  hall
                V(640, 340),  // 5  exit: hall doors out (east)
                V(335, 530),  // 6  corridor at ② door
                V(335, 770),  // 7  corridor at south stair
                V(420, 770),  // 8  exit: south stair (계단실-1)
                V(335, 990),  // 9  corridor south end
                V(480, 990),  // 10 south corridor at 대강의실 door
                V(780, 990),  // 11 south corridor east
                V(150, 190),  // 12 inside ①
                V(150, 530),  // 13 inside ②
                V(150, 865),  // 14 inside ③
                V(335, 865),  // 15 corridor at ③ door
                V(330, 1220), // 16 inside 대강의실
                V(780, 1220), // 17 inside 강의실-4
                V(780, 700),  // 18 inside east classroom
            },
            Edges = new[,]
            {
                { 0, 1 }, { 1, 2 }, { 2, 3 }, { 3, 4 }, { 4, 5 }, { 3, 6 }, { 6, 7 }, { 7, 8 }, { 7, 15 },
                { 15, 9 }, { 9, 10 }, { 10, 11 }, { 12, 2 }, { 13, 6 }, { 14, 15 }, { 10, 16 }, { 11, 17 },
                { 11, 18 },
            },
            Exits = new[] { 0, 8, 5 },
            ExitNames = new[] { "계단실-2", "계단실-1", "홀 출입문 (밖)" },
        }.FitTo(Outline, new[] { 15f, 645f, 920f }, OutlineX, new[] { 15f, 470f, 1405f }, OutlineY),
            "계단실-2 (비상구)", "Stair 2 (Exit)", "계단실-1 (비상구)", "Stair 1 (Exit)", 0, 8,
            new[] { 13.6f, 17.6f }, new[] { "홀 · 복도", "화장실 (남)", "화장실 (여)" },
            new[] { "Hall", "Men's WC", "Women's WC" });

        /// <summary>
        /// Replace a floor's own drawing of the core with the shared one. northExit / southExit: the
        /// route nodes inside the stairs; the corridor node joined to each is moved level with its door.
        /// </summary>
        static FloorPlan WithCore(FloorPlan p, string northKo, string northEn, string southKo, string southEn,
                                  int northExit, int southExit,
                                  float[] midY = null, string[] midKo = null, string[] midEn = null)
        {
            // Bands from north to south. The stairs, shafts and lift are the same on every floor; the
            // middle (toilets, or a hall / seminar room on the lower floors) may be split differently.
            var ys = new List<float> { CoreY[0], CoreY[1], CoreY[2] };
            var kos = new List<string> { northKo, CoreKo[1] };
            var ens = new List<string> { northEn, CoreEn[1] };
            var labs = new List<bool> { CoreLabeled[0], CoreLabeled[1] };
            if (midY == null) { ys.Add(CoreY[3]); kos.Add(CoreKo[2]); kos.Add(CoreKo[3]); ens.Add(CoreEn[2]); ens.Add(CoreEn[3]); labs.Add(true); labs.Add(true); }
            else
            {
                ys.AddRange(midY);
                kos.AddRange(midKo); ens.AddRange(midEn);
                foreach (var _ in midKo) labs.Add(true);
            }
            ys.Add(CoreY[4]); ys.Add(CoreY[5]); ys.Add(CoreY[6]);
            kos.Add(southKo); kos.Add(CoreKo[5]); ens.Add(southEn); ens.Add(CoreEn[5]); labs.Add(CoreLabeled[4]); labs.Add(CoreLabeled[5]);
            int south = ys.Count - 3;
            float x0 = Px(CoreX0), x1 = Px(CoreX1), y0 = Px(CoreY[0]), y1 = Px(CoreY[CoreY.Length - 1]);
            float slack = MapPixelsPerMeter;    // 1 m: the floor's own core lines are near these
            var core = Rect.MinMaxRect(x0 - slack, y0 - slack, x1 + slack, y1 + slack);

            var walls = new List<Vector2[]>();
            for (int w = 0; w < p.Walls.Length; w++)
            {
                bool inside = w > 0;            // [0] is the outline
                foreach (var v in p.Walls[w]) if (!core.Contains(v)) inside = false;
                if (!inside) walls.Add(p.Walls[w]);
            }
            walls.Add(new[] { V(x0, y0), V(x0, y1), V(x1, y1) });   // west + south (east = outline / room walls)
            walls.Add(new[] { V(x1, y0), V(x1, y1) });
            for (int i = 1; i < ys.Count - 1; i++) walls.Add(new[] { V(x0, Px(ys[i])), V(x1, Px(ys[i])) });
            p.Walls = walls.ToArray();

            var rooms = new List<FloorPlan.Room>();
            for (int i = 0; i < ys.Count - 1; i++)
            {
                int entry = i == 0 ? northExit : i == south ? southExit : -1;
                rooms.Add(new FloorPlan.Room(kos[i], ens[i], x0, Px(ys[i]), x1, Px(ys[i + 1]), entry, labs[i]));
            }
            foreach (var r in p.Rooms)
            {
                var c = r.Area.center;
                if (core.Contains(c) && !r.Name.StartsWith("복도")) continue;   // the floor's own core rooms
                var room = r;
                // Rooms east of the core start at its east wall.
                if (c.x > x1 && room.Area.xMin < x1 && room.Area.yMax > y0 && room.Area.yMin < y1)
                    room.Area = Rect.MinMaxRect(x1, room.Area.yMin, room.Area.xMax, room.Area.yMax);
                rooms.Add(room);
            }
            // Specific rooms first, corridors last.
            rooms.Sort((a, b) => (a.Name.StartsWith("복도") ? 1 : 0).CompareTo(b.Name.StartsWith("복도") ? 1 : 0));
            p.Rooms = rooms.ToArray();

            float northY = (Px(CoreY[0]) + Px(CoreY[1])) * 0.5f, southY = (Px(CoreY[4]) + Px(CoreY[5])) * 0.5f;
            float midX = (x0 + x1) * 0.5f;
            MoveExit(p, northExit, midX, northY);
            MoveExit(p, southExit, midX, southY);
            p.MarkA = new Vector2(p.MarkA.x, southY);
            p.MarkB = new Vector2(p.MarkB.x, northY);
            p.Reference = V(x0, y0);
            return p;
        }

        static void MoveExit(FloorPlan p, int exit, float x, float y)
        {
            p.Nodes[exit] = V(x - 2f * MapPixelsPerMeter, y);   // inside, near the door
            for (int e = 0; e < p.Edges.GetLength(0); e++)
            {
                int other = p.Edges[e, 0] == exit ? p.Edges[e, 1] : p.Edges[e, 1] == exit ? p.Edges[e, 0] : -1;
                if (other >= 0) p.Nodes[other] = new Vector2(p.Nodes[other].x, y);
            }
        }

        // ---- 4F (traced in pixels of Floor4EvacuationMap.png, 575x755; fitted to the outline) ------------
        public static readonly FloorPlan Floor4 = WithCore(new FloorPlan
        {
            Name = "4F",
            Level = 5,
            Reference = V(240f, 15f),
            PixelsPerMeter = 20f,
            StartPosition = V(160f, 650f),
            StartHeading = 90f,
            StartNote = "대강의장 서쪽, 동쪽을 보고",
            MarkA = V(205, 427), MarkANote = "계단 2 문 앞 복도",
            MarkB = V(208, 62), MarkBNote = "계단 1 문 앞 복도",
            Walls = new[]
            {
                new[] { V(25, 17), V(410, 15), V(400, 272), V(555, 272), V(540, 737), V(20, 737), V(22, 497), V(25, 17) }, // outer
                new[] { V(180, 17), V(178, 497) },               // classrooms / deck | corridor
                new[] { V(25, 205), V(180, 205) },               // SW 2 | SW 1
                new[] { V(25, 388), V(178, 388) },               // SW 1 | deck
                new[] { V(22, 497), V(178, 497) },               // deck | south wing
                new[] { V(100, 505), V(100, 612) },              // reception room east wall
                new[] { V(22, 612), V(105, 612) },               // reception | office
                new[] { V(135, 615), V(135, 737) },              // office east wall
                new[] { V(138, 737), V(138, 560), V(545, 560) }, // lecture hall west + north walls
                new[] { V(240, 15), V(238, 512), V(390, 512), V(398, 272) }, // core (stairs, lifts, WC)
                new[] { V(240, 100), V(405, 100) },              // stair 1
                new[] { V(238, 387), V(390, 387) },              // stair 2
                new[] { V(398, 515), V(552, 515) },              // AR/VR room south wall
            },
            Rooms = new[]
            {
                new FloorPlan.Room("계단 1 (비상구)", "Stair 1 (Exit)", 240, 15, 405, 100, 0),
                new FloorPlan.Room("계단 2 (비상구)", "Stair 2 (Exit)", 238, 387, 390, 512, 5),
                new FloorPlan.Room("SW 강의실 2", "SW Classroom 2", 25, 17, 180, 205, 12),
                new FloorPlan.Room("SW 강의실 1", "SW Classroom 1", 25, 205, 180, 388, 13),
                new FloorPlan.Room("야외데크", "Outdoor Deck", 22, 388, 178, 497, 14),
                new FloorPlan.Room("접견실", "Reception", 22, 497, 100, 612, 16),
                new FloorPlan.Room("사무실", "Office", 22, 612, 135, 737, 18),
                new FloorPlan.Room("대강의장", "Lecture Hall", 138, 560, 545, 737, 9),
                new FloorPlan.Room("AR / VR 교육장", "AR/VR Lab", 398, 272, 555, 515, 11),
                new FloorPlan.Room("코어 (EV · 화장실)", "Elevators / WC", 240, 100, 398, 387, -1),
                new FloorPlan.Room("복도", "Corridor", 178, 17, 240, 512, -1, false),
                new FloorPlan.Room("복도", "Corridor", 100, 497, 545, 560, -1, false),
            },
            Nodes = new[]
            {
                V(282, 62),  // 0  exit: stair 1
                V(208, 62),  // 1  corridor north end
                V(207, 120), // 2  corridor at SW 2 door
                V(205, 300), // 3  corridor at SW 1 door
                V(205, 427), // 4  corridor at stair 2
                V(268, 427), // 5  exit: stair 2
                V(205, 535), // 6  corridor south end
                V(313, 535), // 7  south corridor at lecture hall door
                V(313, 560), // 8  lecture hall door
                V(313, 600), // 9  inside lecture hall
                V(460, 535), // 10 south corridor east
                V(460, 480), // 11 inside AR/VR room
                V(140, 120), // 12 inside SW 2
                V(140, 300), // 13 inside SW 1
                V(140, 440), // 14 inside deck
                V(120, 535), // 15 corridor west
                V(60, 560),  // 16 inside reception
                V(92, 522),  // 17 reception door
                V(70, 680),  // 18 inside office
                V(115, 612), // 19 office door
            },
            Edges = new[,]
            {
                { 0, 1 }, { 1, 2 }, { 2, 3 }, { 3, 4 }, { 4, 5 }, { 4, 6 }, { 6, 7 }, { 7, 8 }, { 8, 9 },
                { 7, 10 }, { 10, 11 }, { 12, 2 }, { 13, 3 }, { 14, 4 }, { 6, 15 }, { 15, 17 }, { 17, 16 },
                { 15, 19 }, { 19, 18 },
            },
            Exits = new[] { 0, 5 },
            ExitNames = new[] { "계단 1", "계단 2" },
        }.FitTo(Outline, new[] { 22f, 405f, 548f }, OutlineX, new[] { 16f, 272f, 737f }, OutlineY),
            "계단 1 (비상구)", "Stair 1 (Exit)", "계단 2 (비상구)", "Stair 2 (Exit)", 0, 5);

        // ---- 2F / 3F (same layout, different room names) -------------------------------------------
        // Traced from the 2F/3F evacuation sign photo: map px = photo px - (1060, 390); ~17 px = 1 m
        // (corridor ~2.4 m wide, classrooms ~9 m deep; fine-tune at runtime with bigger/smaller).
        // Room order (numbers on the sketch): 1-4 west column north to south, 5-6 south row west to
        // east, 7 east of the core.
        public static readonly FloorPlan Floor3 = ClassroomFloor("3F", 4,
            new[] { "306호", "305호", "304호", "휴게실 · 강사대기실", "301호", "302호", "303호" },
            new[] { "Room 306", "Room 305", "Room 304", "Lounge / Instructors", "Room 301", "Room 302", "Room 303" });

        // 2F room names not known yet: numbered like the sketch.
        public static readonly FloorPlan Floor2 = ClassroomFloor("2F", 3,
            new[] { "2F 강의실 ①", "2F 강의실 ②", "2F 강의실 ③", "2F 강의실 ④", "2F 강의실 ⑤", "2F 강의실 ⑥", "2F 강의실 ⑦" },
            new[] { "Room 1", "Room 2", "Room 3", "Room 4", "Room 5", "Room 6", "Room 7" });

        static FloorPlan ClassroomFloor(string name, int level, string[] n, string[] e) => WithCore(new FloorPlan
        {
            Name = name,
            Level = level,
            Reference = V(215f, 20f),
            PixelsPerMeter = 17f,
            StartPosition = V(240f, 540f),
            StartHeading = 0f,
            StartNote = "피난안내도(엘리베이터 앞 복도), 북쪽(계단실-2 방향)을 보고",
            MarkA = V(195, 430), MarkANote = "계단실-1 문 앞 복도",
            MarkB = V(195, 65), MarkBNote = "계단실-2 문 앞 복도",
            Walls = new[]
            {
                new[] { V(20, 20), V(360, 20), V(360, 270), V(530, 270), V(530, 785), V(20, 785), V(20, 20) }, // outer
                new[] { V(175, 20), V(175, 785) },               // west classrooms | corridor
                new[] { V(20, 210), V(175, 210) },               // 306 | 305
                new[] { V(20, 395), V(175, 395) },               // 305 | 304
                new[] { V(20, 580), V(175, 580) },               // 304 | lounge
                new[] { V(215, 20), V(215, 520) },               // core west wall
                new[] { V(360, 270), V(360, 520) },              // core | 303
                new[] { V(215, 110), V(360, 110) },              // stair 2 south wall
                new[] { V(215, 155), V(360, 155) },              // EPS/PS | men's WC
                new[] { V(215, 260), V(360, 260) },              // men's | women's WC
                new[] { V(215, 390), V(360, 390) },              // women's WC | stair 1
                new[] { V(215, 470), V(360, 470) },              // stair 1 | lift
                new[] { V(215, 520), V(530, 520) },              // core + 303 south wall
                new[] { V(225, 580), V(530, 580), },             // 301/302 north wall
                new[] { V(225, 580), V(225, 785) },              // corridor | 301
                new[] { V(375, 580), V(375, 785) },              // 301 | 302
            },
            Rooms = new[]
            {
                new FloorPlan.Room("계단실-2 (비상구)", "Stair 2 (Exit)", 215, 20, 360, 110, 0),
                new FloorPlan.Room("계단실-1 (비상구)", "Stair 1 (Exit)", 215, 390, 360, 470, 5),
                new FloorPlan.Room(n[0], e[0], 20, 20, 175, 210, 13),
                new FloorPlan.Room(n[1], e[1], 20, 210, 175, 395, 14),
                new FloorPlan.Room(n[2], e[2], 20, 395, 175, 580, 15),
                new FloorPlan.Room(n[3], e[3], 20, 580, 175, 785, 17),
                new FloorPlan.Room(n[4], e[4], 225, 580, 375, 785, 11),
                new FloorPlan.Room(n[5], e[5], 375, 580, 530, 785, 12),
                new FloorPlan.Room(n[6], e[6], 360, 270, 530, 520, 10),
                new FloorPlan.Room("화장실 (남)", "Men's WC", 215, 155, 360, 260, -1),
                new FloorPlan.Room("화장실 (여)", "Women's WC", 215, 260, 360, 390, -1),
                new FloorPlan.Room("EPS · PS", "Shafts", 215, 110, 360, 155, -1, false),
                new FloorPlan.Room("엘리베이터", "Elevator", 215, 470, 360, 520, -1, false),
                new FloorPlan.Room("복도", "Corridor", 175, 20, 225, 785, -1, false),
                new FloorPlan.Room("복도", "Corridor", 215, 520, 530, 580, -1, false),
            },
            Nodes = new[]
            {
                V(250, 65),  // 0  exit: stair 2 (north)
                V(195, 65),  // 1  corridor at stair 2
                V(195, 115), // 2  corridor at 306 door
                V(195, 300), // 3  corridor at 305 door
                V(195, 430), // 4  corridor at stair 1
                V(250, 430), // 5  exit: stair 1
                V(195, 490), // 6  corridor at 304 door
                V(200, 550), // 7  corridor corner (south-west)
                V(300, 550), // 8  south corridor at 301 door
                V(450, 550), // 9  south corridor at 302 / 303 doors
                V(450, 420), // 10 inside 303
                V(300, 680), // 11 inside 301
                V(450, 680), // 12 inside 302
                V(100, 115), // 13 inside 306
                V(100, 300), // 14 inside 305
                V(100, 490), // 15 inside 304
                V(200, 680), // 16 corridor at lounge door
                V(100, 680), // 17 inside lounge
            },
            Edges = new[,]
            {
                { 0, 1 }, { 1, 2 }, { 2, 3 }, { 3, 4 }, { 4, 5 }, { 4, 6 }, { 6, 7 }, { 7, 8 }, { 8, 9 },
                { 9, 10 }, { 8, 11 }, { 9, 12 }, { 2, 13 }, { 3, 14 }, { 6, 15 }, { 7, 16 }, { 16, 17 },
            },
            Exits = new[] { 0, 5 },
            ExitNames = new[] { "계단실-2", "계단실-1" },
        }.FitTo(Outline, new[] { 20f, 360f, 530f }, OutlineX, new[] { 20f, 270f, 785f }, OutlineY),
            "계단실-2 (비상구)", "Stair 2 (Exit)", "계단실-1 (비상구)", "Stair 1 (Exit)", 0, 5);

        public static readonly FloorPlan[] All = { Lobby, Floor1, Floor2, Floor3, Floor4 };

        /// <summary>
        /// The floor that saved data from before plan version 3 meant by its level: 2F/3F/4F were levels
        /// 2-4 then (now 3-5). Levels 1 and 5 were outline-only placeholders: null (drop that data).
        /// </summary>
        public static FloorPlan FromOldLevel(int level) => level >= 2 && level <= 4 ? FindLevel(level + 1) : null;

        public static FloorPlan Current { get; private set; } = Floor4;

        public static FloorPlan Find(string name)
        {
            foreach (var p in All) if (p.Name == name) return p;
            return null;
        }

        /// <summary>
        /// The same spot of the building on another floor's plan. The plans are sketches with their own
        /// scales, so they are lined up through the two stair-door spots (MarkA = south stair, MarkB =
        /// north stair on every floor): the stair shafts are at the same place on every storey.
        /// </summary>
        public static Vector2 MapBetween(FloorPlan from, FloorPlan to, Vector2 p)
        {
            // Since plan version 2 every floor is fitted to the same surveyed outline: one map frame for
            // the whole building. Lining floors up through their stair spots (which sit at slightly
            // different spots on each sign) only shifted the building by ~0.4 m between floors.
            if (from == to || (from.PixelsPerMeter == MapPixelsPerMeter && to.PixelsPerMeter == MapPixelsPerMeter)) return p;
            Vector2 df = from.MarkB - from.MarkA, dt = to.MarkB - to.MarkA;
            float d = df.sqrMagnitude;
            if (d < 1e-4f) return to.MarkA + (p - from.MarkA);
            // complex a = dt / df; p' = to.MarkA + a * (p - from.MarkA)
            var a = new Vector2((dt.x * df.x + dt.y * df.y) / d, (dt.y * df.x - dt.x * df.y) / d);
            var q = p - from.MarkA;
            return to.MarkA + new Vector2(a.x * q.x - a.y * q.y, a.x * q.y + a.y * q.x);
        }

        public static FloorPlan FindLevel(int level)
        {
            foreach (var p in All) if (p.Level == level) return p;
            return null;
        }

        /// <summary>Select the floor plan by name ("3F", "4F"); unknown names keep the current one.</summary>
        public static FloorPlan Select(string name)
        {
            var p = Find(name);
            if (p != null) Current = p;
            return Current;
        }

        // Forwarders to the selected floor.
        public static Vector2[][] Walls => Current.Walls;
        public static FloorPlan.Room[] Rooms => Current.Rooms;
        public static Vector2[] Nodes => Current.Nodes;
        public static int[] Exits => Current.Exits;
        public static string ExitName(int node) => Current.ExitName(node);
        public static int RoomAt(Vector2 map) => Current.RoomAt(map);
        public static List<Vector2> RouteToExit(Vector2 from, out int exitNode, Vector2? door = null) => Current.RouteToExit(from, out exitNode, door);
    }
}
