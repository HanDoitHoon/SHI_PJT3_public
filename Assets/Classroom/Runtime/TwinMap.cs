// 트윈 맵 → 피난 안내 길찾기: the evacuation guide (FloorGuide, jun's code) finds its way on the
// digital twin's map instead of the plain evacuation-sign plan.
//   - The twin (BuildingTwinSetup) is the sign's plan with every wall line moved to where the glasses
//     measured it (TwinCalibration): per axis, a straight-line stretch between measured lines. It saves
//     that stretch per floor in Resources/TwinMap/<floor>.json, so it ships with the app.
//   - Before the route search runs (TwinNav) the same stretch is applied to the guide's own floor
//     plans (FloorPlanData): walls, rooms, route network, exits, origin and ① ②, and the sketch fit the
//     door checklists go through. The guide's route search, arrows, room names and exits then all run
//     on the twin's geometry, without a change to its code.
//   - A floor without a file (not surveyed yet) stays as the sign drew it.
//   - Applied once per floor per run: the plans are static, so a second Enter does not stretch them again.
using System;
using System.Collections.Generic;
using FlyingDragon;
using UnityEngine;

namespace HoloClassroom
{
    [Serializable]
    public class TwinMapData
    {
        public string floor;
        public int planVersion;
        public int measuredLines;
        public float[] kx = new float[0], mx = new float[0];   // map px: plan x line -> measured x
        public float[] ky = new float[0], my = new float[0];   // map px: plan y line -> measured y
    }

    public static class TwinMap
    {
        public const string ResourceDir = "TwinMap";
        static readonly HashSet<string> applied = new HashSet<string>();

        /// <summary>A plan point (map px) where the twin has it.</summary>
        public static Vector2 Map(TwinMapData d, Vector2 p) => new Vector2(Knot(p.x, d.kx, d.mx), Knot(p.y, d.ky, d.my));

        /// <summary>The twin's stretch along one axis: straight-line between measured lines, shifted like the
        /// outermost one beyond them (the same rule TwinCalibration builds the twin with).</summary>
        public static float Knot(float v, float[] k, float[] m)
        {
            int n = k == null ? 0 : k.Length;
            if (n == 0) return v;
            if (v <= k[0]) return v + (m[0] - k[0]);
            if (v >= k[n - 1]) return v + (m[n - 1] - k[n - 1]);
            int i = 1;
            while (v > k[i]) i++;
            return m[i - 1] + (v - k[i - 1]) * (m[i] - m[i - 1]) / (k[i] - k[i - 1]);
        }

        public static TwinMapData Load(string floor)
        {
            var text = Resources.Load<TextAsset>(ResourceDir + "/" + floor);
            if (text == null) return null;
            try { return JsonUtility.FromJson<TwinMapData>(text.text); }
            catch (Exception e) { Debug.LogWarning($"[TwinMap] {floor}: unreadable ({e.Message})"); return null; }
        }

        /// <summary>Put every floor that has a twin map onto it. Returns a short note for the console.</summary>
        public static string ApplyAll()
        {
            var on = new List<string>();
            foreach (var plan in FloorPlanData.All)
            {
                FixDoors(plan);
                if (Apply(plan)) on.Add(plan.Name);
            }
            return on.Count > 0 ? "트윈 맵으로 길찾기: " + string.Join(", ", on) : "트윈 맵 없음: 안내도 도면으로 길찾기";
        }

        /// <summary>Stretch one floor plan onto the twin (once). False when the floor has no twin map.</summary>
        public static bool Apply(FloorPlan plan)
        {
            if (plan == null) return false;
            if (applied.Contains(plan.Name)) return true;
            var d = Load(plan.Name);
            if (d == null || d.kx.Length + d.ky.Length == 0) return false;
            if (d.planVersion != FloorPlan.Version)
            {
                Debug.LogWarning($"[TwinMap] {plan.Name}: made for plan version {d.planVersion}, the guide has {FloorPlan.Version}; left out");
                return false;
            }
            applied.Add(plan.Name);

            plan.Reference = Map(d, plan.Reference);
            plan.StartPosition = Map(d, plan.StartPosition);
            plan.MarkA = Map(d, plan.MarkA);
            plan.MarkB = Map(d, plan.MarkB);
            foreach (var line in plan.Walls)
                for (int i = 0; i < line.Length; i++) line[i] = Map(d, line[i]);
            for (int r = 0; r < plan.Rooms.Length; r++)
            {
                var a = Map(d, plan.Rooms[r].Area.min);
                var b = Map(d, plan.Rooms[r].Area.max);
                plan.Rooms[r].Area = Rect.MinMaxRect(a.x, a.y, b.x, b.y);
            }
            for (int i = 0; i < plan.Nodes.Length; i++) plan.Nodes[i] = Map(d, plan.Nodes[i]);

            // door checklists are in sketch px and go through the plan's sketch fit: fold the stretch into it
            if (plan.SketchX != null)
            {
                Compose(plan.SketchX, plan.MetersX, d.kx, d.mx, out var sx, out var mxs);
                Compose(plan.SketchY, plan.MetersY, d.ky, d.my, out var sy, out var mys);
                plan.SketchX = sx; plan.MetersX = mxs; plan.SketchY = sy; plan.MetersY = mys;
            }
            Debug.Log($"[TwinMap] {plan.Name}: the guide now uses the twin's map ({d.measuredLines} measured wall lines)");
            return true;
        }

        // ------------------------------------------------------------ doors the sign gets wrong
        static readonly HashSet<string> fixedDoors = new HashSet<string>();

        // 301호 back door height (sketch px): the lounge's door faces it across the west corridor
        const float BackDoorY = 580f + 970f * (205f / 1058.5f);

        /// <summary>Door-lock checklist doors drawn somewhere else than the sign shows (sketch px), by
        /// "floor/id". The checklist files (StreamingAssets, the evacuation guide's) are left as they are.</summary>
        public static readonly Dictionary<string, Vector2> MovedDoors = new Dictionary<string, Vector2>
        {
            { "3F/D02", new Vector2(175f, BackDoorY) },        // 휴게실 · 강사대기실: across from 301호 뒷문
        };

        public static Vector2 DoorAt(string floor, string id, Vector2 sketch) =>
            MovedDoors.TryGetValue(floor + "/" + id, out var p) ? p : sketch;

        /// <summary>301호 has two doors, both on the west corridor (classroom.spec.json: 앞문 260-360 cm and
        /// 뒷문 880-1060 cm from the front wall, room 1058.5 cm deep), not the one on the south corridor the
        /// sign shows. The twin and the guide's route network get both, before anything else uses the plan.
        /// The lounge (휴게실 · 강사대기실) door is moved down to face 301호's back door.
        /// Sketch px: 301호 is x 225-375, y 580 (front) - 785 (windows); the west corridor runs at x 200.</summary>
        public static void FixDoors(FloorPlan plan)
        {
            if (plan == null || plan.Name != "3F" || !fixedDoors.Add(plan.Name)) return;
            int inside = -1;
            foreach (var r in plan.Rooms) if (r.Name == "301호") inside = r.Entry;
            if (inside < 0) { Debug.LogWarning("[TwinMap] 3F: no 301호 in the plan, doors left as drawn"); return; }

            const float Front = 580f, Deep = 205f / 1058.5f;          // sketch px per cm, front -> back
            float frontDoor = Front + 310f * Deep, backDoor = Front + 970f * Deep;   // door middles

            var nodes = new List<Vector2>(plan.Nodes);
            int Add(float x, float y) { nodes.Add(plan.SketchToMap(new Vector2(x, y))); return nodes.Count - 1; }
            int frontHall = Add(200f, frontDoor), frontIn = Add(250f, frontDoor);
            int backHall = Add(200f, backDoor), backIn = Add(250f, backDoor);
            int hallCorner = Nearest(plan, 200f, 550f), lounge = Nearest(plan, 200f, 680f), southDoor = Nearest(plan, 300f, 550f);

            var edges = new List<(int, int)>();
            for (int e = 0; e < plan.Edges.GetLength(0); e++)
            {
                int a = plan.Edges[e, 0], b = plan.Edges[e, 1];
                if (Is(a, b, southDoor, inside) || Is(a, b, hallCorner, lounge)) continue;   // no south door; corridor re-split
                edges.Add((a, b));
            }
            // the lounge's door is across from 301호's back door: it leaves the corridor there
            // (its corridor node becomes the point just inside that door)
            nodes[lounge] = plan.SketchToMap(new Vector2(150f, backDoor));
            edges.Add((hallCorner, frontHall)); edges.Add((frontHall, backHall)); edges.Add((backHall, lounge));
            edges.Add((frontHall, frontIn)); edges.Add((frontIn, inside));
            edges.Add((backHall, backIn)); edges.Add((backIn, inside));

            plan.Nodes = nodes.ToArray();
            plan.Edges = new int[edges.Count, 2];
            for (int e = 0; e < edges.Count; e++) { plan.Edges[e, 0] = edges[e].Item1; plan.Edges[e, 1] = edges[e].Item2; }
            Debug.Log("[TwinMap] 3F: 301호 앞문 · 뒷문 (west corridor)");
        }

        static bool Is(int a, int b, int x, int y) => (a == x && b == y) || (a == y && b == x);

        static int Nearest(FloorPlan plan, float sx, float sy)
        {
            var p = plan.SketchToMap(new Vector2(sx, sy));
            int best = 0;
            for (int i = 1; i < plan.Nodes.Length; i++)
                if ((plan.Nodes[i] - p).sqrMagnitude < (plan.Nodes[best] - p).sqrMagnitude) best = i;
            return best;
        }

        // sketch -> meters (the plan's fit, extended straight past its ends) followed by the twin's stretch
        // (in map px), as one sketch -> meters fit: knots where either bends, plus far guards so the plan's
        // own straight extension past the last knot stays right
        static void Compose(float[] sk, float[] me, float[] k, float[] m, out float[] outS, out float[] outM)
        {
            float margin = FloorPlanData.MapMargin, ppm = FloorPlanData.MapPixelsPerMeter;
            var s = new List<float>(sk);
            foreach (var px in k) s.Add(Lin((px - margin) / ppm, me, sk));   // the sketch x of a measured line
            s.Sort();
            s.Insert(0, s[0] - 1000f);
            s.Add(s[s.Count - 1] + 1000f);
            var keep = new List<float>();
            foreach (var v in s) if (keep.Count == 0 || v - keep[keep.Count - 1] > 1e-3f) keep.Add(v);
            outS = keep.ToArray();
            outM = new float[outS.Length];
            for (int i = 0; i < outS.Length; i++)
            {
                float mapPx = margin + Lin(outS[i], sk, me) * ppm;
                outM[i] = (Knot(mapPx, k, m) - margin) / ppm;
            }
        }

        // FloorPlan's own piecewise-straight fit (straight past the ends along the end piece)
        static float Lin(float v, float[] k, float[] m)
        {
            if (k == null || k.Length < 2) return v;
            int i = 1;
            while (i < k.Length - 1 && v > k[i]) i++;
            return m[i - 1] + (v - k[i - 1]) * (m[i] - m[i - 1]) / (k[i] - k[i - 1]);
        }
    }
}
