// 트윈 실측 보정 (building twin calibration): moves the twin's walls to where HoloLens saw them
// (TwinSurvey files: Application.persistentDataPath/TwinSurvey, written while remoting).
// The plan's walls run along the map axes, and the plan was made by stretching the evacuation sign
// onto the building outline one axis at a time (FloorPlan.FitTo). This refines it the same way: every
// straight wall line of the plan (the wall pieces on one x, or on one y) that was seen well enough
// gets the position it was measured at, and the plan is re-stretched per axis, straight-line in
// between (beyond the outermost measured line: shifted like it). Rooms stay rectangles; walls, rooms,
// doors, routes and exits move together.
//   1. each run is turned so its walls line up with the plan's axes (the two-point fit's heading is
//      off by a little; the walls' own direction settles it)
//   2. per wall line: the wall surfaces within 1 m of it (less where another wall is close) that face
//      across it; the strongest ±15 cm bunch is the wall (both faces pooled: the middle of the wall
//      when both sides were seen, a few cm off when only one was; outer walls are only seen from
//      inside, so their middle is taken half a wall further out)
//   3. a line counts once 0.3 m² of it was seen over at least a fifth of its length
// Self-test with a made-up survey that has known errors:
//   Unity -batchmode -executeMethod TwinCalibration.SelfTestBatch -twinSurvey <empty dir>
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using FlyingDragon;
using HoloClassroom;
using UnityEditor;
using UnityEngine;

public class TwinCalibration
{
    const float SearchMeters = 1.0f;        // a wall is looked for this far either side of its plan line
    const float BunchMeters = 0.15f;        // surfaces this close to the peak make up the wall
    const float StepMeters = 0.05f;         // histogram step
    const float MinArea = 0.3f;             // m² of the wall seen
    const float MinCoverage = 0.2f;         // share of the line's length seen
    const float MaxTurnDegrees = 8f;        // a run turned more than this from the plan is left out
    const float EndTrimMeters = 0.25f;      // corners: the ends of a wall piece are not used
    const float MinRunArea = 1f;            // m² of walls before a run's direction is trusted
    const float OuterHalfMeters = 0.125f;   // outer walls are only seen from inside: their middle is this far out

    public class Line
    {
        public bool vertical;                                        // runs along y, at a fixed x
        public float at;                                             // plan position (map px)
        public bool outer;
        public readonly List<Vector2> spans = new List<Vector2>();   // (from, to) along it, map px
        public float length;                                         // map px
        public bool measured;
        public float found, area, coverage;                          // measured position (map px), m², 0..1
        public string note = "";
    }

    struct Hit { public Vector2 p; public float area; public bool alongY; }   // alongY: wall runs along y (normal along x)

    public string Floor { get; private set; }
    public readonly List<Line> Lines = new List<Line>();
    public readonly List<Vector2[]> Paths = new List<Vector2[]>();       // where the wearer walked (measured frame)
    public int Runs { get; private set; }
    public float TurnDegrees { get; private set; }
    public float WalkedMeters { get; private set; }
    float ppm;
    float[] kx = new float[0], mx = new float[0], ky = new float[0], my = new float[0];

    public int MeasuredCount { get { int n = 0; foreach (var l in Lines) if (l.measured) n++; return n; } }
    public bool Calibrated => kx.Length + ky.Length > 0;

    /// <summary>A plan point (map px) where it was measured to be.</summary>
    public Vector2 Map(Vector2 p) => new Vector2(TwinMap.Knot(p.x, kx, mx), TwinMap.Knot(p.y, ky, my));

    /// <summary>The stretch, as the glasses' guide reads it (TwinMap).</summary>
    public TwinMapData Data() => new TwinMapData
    {
        floor = Floor, planVersion = FloorPlan.Version, measuredLines = MeasuredCount,
        kx = (float[])kx.Clone(), mx = (float[])mx.Clone(), ky = (float[])ky.Clone(), my = (float[])my.Clone(),
    };
    public Rect Map(Rect r) { var a = Map(r.min); var b = Map(r.max); return Rect.MinMaxRect(a.x, a.y, b.x, b.y); }

    /// <summary>Is this plan wall piece on a wall line that was measured?</summary>
    public bool IsMeasured(Vector2 a, Vector2 b)
    {
        float tol = 0.15f * ppm, straight = 0.05f * ppm;
        bool alongY = Mathf.Abs(a.x - b.x) <= straight, alongX = Mathf.Abs(a.y - b.y) <= straight;
        foreach (var l in Lines)
        {
            if (!l.measured) continue;
            if (l.vertical && alongY && Mathf.Abs((a.x + b.x) * 0.5f - l.at) <= tol) return true;
            if (!l.vertical && alongX && Mathf.Abs((a.y + b.y) * 0.5f - l.at) <= tol) return true;
        }
        return false;
    }

    /// <summary>The survey of this floor in that folder, solved; null when there is none.</summary>
    public static TwinCalibration For(FloorPlan plan, string folder)
    {
        var cal = new TwinCalibration { Floor = plan.Name, ppm = plan.PixelsPerMeter };
        var hits = new List<Hit>();
        double turnSum = 0, turnWeight = 0;
        foreach (var run in ReadRuns(folder))
            foreach (var f in run.floors)
            {
                if (f == null || f.floor != plan.Name || f.cells == null || f.cells.Count < 5) continue;
                if (f.planVersion != FloorPlan.Version || Mathf.Abs(f.ppm - plan.PixelsPerMeter) > 0.01f)
                {
                    Debug.LogWarning($"[Twin] {plan.Name}: a survey made on another plan version ({f.planVersion}) is left out");
                    continue;
                }
                if (cal.AddRun(f, plan.MarkA, hits, out float turn, out float weight)) { turnSum += turn * weight; turnWeight += weight; }
            }
        if (cal.Runs == 0) return null;
        cal.TurnDegrees = (float)(turnSum / Math.Max(turnWeight, 1e-9));
        cal.FindLines(plan);
        cal.Measure(plan, hits);
        cal.Knots(true, out cal.kx, out cal.mx);
        cal.Knots(false, out cal.ky, out cal.my);
        return cal;
    }

    static IEnumerable<TwinSurvey.Session> ReadRuns(string folder)
    {
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) yield break;
        foreach (var file in Directory.GetFiles(folder, "survey_*.json"))
        {
            TwinSurvey.Session s = null;
            try { s = JsonUtility.FromJson<TwinSurvey.Session>(File.ReadAllText(file)); }
            catch (Exception e) { Debug.LogWarning("[Twin] unreadable survey " + file + ": " + e.Message); }
            if (s != null && s.floors != null) yield return s;
        }
    }

    // One run of one floor: its turn against the plan's axes, then its wall pieces turned back about ①.
    // ① is put back where the sign's plan has it: a run made while the guide already used the twin's map
    // held ① where the twin has it (TwinMap), and the twin is always worked out from the sign's plan.
    bool AddRun(TwinSurvey.Floor f, Vector2 home, List<Hit> hits, out float turnDegrees, out float weight)
    {
        turnDegrees = 0f; weight = 0f;
        int n = f.cells.Count / 5;
        double c4 = 0, s4 = 0, total = 0;
        for (int i = 0; i < n; i++)
        {
            if (!Cell(f, i, out _, out float area, out float a2)) continue;
            c4 += area * Math.Cos(2 * a2); s4 += area * Math.Sin(2 * a2); total += area;   // 4θ: mod 90°
        }
        if (total < MinRunArea) return false;
        float turn = (float)(Math.Atan2(s4, c4) / 4.0);
        turnDegrees = turn * Mathf.Rad2Deg;
        if (Mathf.Abs(turnDegrees) > MaxTurnDegrees)
        {
            Debug.LogWarning($"[Twin] {f.floor}: a survey turned {turnDegrees:0.0}° from the plan is left out (①② marked badly?)");
            return false;
        }
        weight = (float)total;

        var mark = new Vector2(f.markX, f.markY);
        float cs = Mathf.Cos(-turn), sn = Mathf.Sin(-turn);
        Vector2 Back(Vector2 p) { var d = p - mark; return new Vector2(cs * d.x - sn * d.y, sn * d.x + cs * d.y) + home; }
        for (int i = 0; i < n; i++)
        {
            if (!Cell(f, i, out var p, out float area, out float a2)) continue;
            float c = Mathf.Cos(a2 - 2f * turn);                                 // 2θ after turning back
            if (c > 0.8f) hits.Add(new Hit { p = Back(p), area = area, alongY = true });
            else if (c < -0.8f) hits.Add(new Hit { p = Back(p), area = area, alongY = false });
        }
        if (f.path != null && f.path.Count >= 4)
        {
            var path = new Vector2[f.path.Count / 2];
            for (int i = 0; i < path.Length; i++) path[i] = Back(new Vector2(f.path[2 * i], f.path[2 * i + 1]));
            for (int i = 1; i < path.Length; i++) WalkedMeters += (path[i] - path[i - 1]).magnitude / ppm;
            Paths.Add(path);
        }
        Runs++;
        return true;
    }

    // cell i of a run: middle (map px), area (m²), doubled normal angle; false when its surfaces point many ways
    static bool Cell(TwinSurvey.Floor f, int i, out Vector2 p, out float area, out float a2)
    {
        float cellPx = f.cell * f.ppm;
        p = new Vector2((f.cells[5 * i] + 0.5f) * cellPx, (f.cells[5 * i + 1] + 0.5f) * cellPx);
        area = f.cells[5 * i + 2];
        float c = f.cells[5 * i + 3], s = f.cells[5 * i + 4];
        a2 = Mathf.Atan2(s, c);
        return area > 0f && c * c + s * s >= 0.25f * area * area;
    }

    // The plan's straight wall lines: axis-parallel wall pieces of at least 0.5 m, pooled by position.
    void FindLines(FloorPlan plan)
    {
        float tol = 0.15f * ppm, minLen = 0.5f * ppm, straight = 0.05f * ppm;
        for (int w = 0; w < plan.Walls.Length; w++)
        {
            var wall = plan.Walls[w];
            for (int i = 1; i < wall.Length; i++)
            {
                Vector2 a = wall[i - 1], b = wall[i];
                bool alongY = Mathf.Abs(a.x - b.x) <= straight && Mathf.Abs(a.y - b.y) >= minLen;
                bool alongX = Mathf.Abs(a.y - b.y) <= straight && Mathf.Abs(a.x - b.x) >= minLen;
                if (!alongY && !alongX) continue;
                float at = alongY ? (a.x + b.x) * 0.5f : (a.y + b.y) * 0.5f;
                var span = alongY ? new Vector2(Mathf.Min(a.y, b.y), Mathf.Max(a.y, b.y))
                                  : new Vector2(Mathf.Min(a.x, b.x), Mathf.Max(a.x, b.x));
                Line line = null;
                foreach (var l in Lines) if (l.vertical == alongY && Mathf.Abs(l.at - at) <= tol) { line = l; break; }
                if (line == null) { line = new Line { vertical = alongY, at = at }; Lines.Add(line); }
                float len = span.y - span.x;
                line.at = (line.at * line.length + at * len) / (line.length + len);
                line.length += len;
                line.outer |= w == 0;
                line.spans.Add(span);
            }
        }
        // the shared core is drawn on top of the floor's own walls: pieces may overlap
        foreach (var l in Lines)
        {
            l.spans.Sort((a, b) => a.x.CompareTo(b.x));
            for (int i = 1; i < l.spans.Count;)
            {
                if (l.spans[i].x > l.spans[i - 1].y) { i++; continue; }
                l.spans[i - 1] = new Vector2(l.spans[i - 1].x, Mathf.Max(l.spans[i - 1].y, l.spans[i].y));
                l.spans.RemoveAt(i);
            }
            l.length = 0f;
            foreach (var s in l.spans) l.length += s.y - s.x;
        }
    }

    void Measure(FloorPlan plan, List<Hit> hits)
    {
        float search = SearchMeters * ppm, bunch = BunchMeters * ppm, step = StepMeters * ppm;
        float trim = EndTrimMeters * ppm, bin = 0.5f * ppm;
        foreach (var l in Lines)
        {
            float half = search;                                                // narrower where a parallel wall is close
            foreach (var o in Lines)
                if (o != l && o.vertical == l.vertical && Overlap(l, o)) half = Mathf.Min(half, 0.45f * Mathf.Abs(o.at - l.at));

            var offs = new List<float>(); var areas = new List<float>(); var along = new List<float>(); var span = new List<int>();
            foreach (var h in hits)
            {
                if (h.alongY != l.vertical) continue;
                float off = (l.vertical ? h.p.x : h.p.y) - l.at, al = l.vertical ? h.p.y : h.p.x;
                if (Mathf.Abs(off) > half) continue;
                int s = OnSpan(l, al, trim);
                if (s < 0) continue;
                offs.Add(off); areas.Add(h.area); along.Add(al); span.Add(s);
            }
            if (offs.Count == 0) { l.note = "안 보임"; continue; }

            // the strongest bunch
            int nb = Mathf.Max(1, Mathf.CeilToInt(2f * half / step)), win = Mathf.Max(1, Mathf.RoundToInt(bunch / step));
            var hist = new float[nb];
            for (int i = 0; i < offs.Count; i++) hist[Mathf.Clamp((int)((offs[i] + half) / step), 0, nb - 1)] += areas[i];
            int best = 0; float bestSum = -1f;
            for (int b = 0; b < nb; b++)
            {
                float sum = 0f;
                for (int j = Mathf.Max(0, b - win); j <= Mathf.Min(nb - 1, b + win); j++) sum += hist[j];
                if (sum > bestSum) { bestSum = sum; best = b; }
            }
            float center = -half + (best + 0.5f) * step;
            double sw = 0, so = 0;
            var covered = new HashSet<long>();
            for (int i = 0; i < offs.Count; i++)
            {
                if (Mathf.Abs(offs[i] - center) > bunch) continue;
                sw += areas[i]; so += areas[i] * offs[i];
                covered.Add(((long)span[i] << 32) | (uint)Mathf.FloorToInt((along[i] - l.spans[span[i]].x) / bin));
            }
            int bins = 0;
            foreach (var s in l.spans) bins += Mathf.Max(1, Mathf.CeilToInt((s.y - s.x) / bin));
            float mean = (float)(so / Math.Max(sw, 1e-9));
            l.found = l.at + mean + (l.outer ? Outward(plan, l) * OuterHalfMeters * ppm : 0f);
            l.area = (float)sw;
            l.coverage = Mathf.Clamp01(covered.Count / (float)bins);
            if (l.area < MinArea) l.note = "덜 보임 (면적)";
            else if (l.coverage < MinCoverage) l.note = "덜 보임 (길이)";
            else if (Mathf.Abs(mean) > half - bunch) l.note = "찾는 범위 끝 (다른 벽일 수 있음)";
            else l.measured = true;
        }
    }

    // +1 / -1: which way across an outer wall line is outdoors
    static float Outward(FloorPlan plan, Line l)
    {
        var s = l.spans[0];
        foreach (var t in l.spans) if (t.y - t.x > s.y - s.x) s = t;
        float mid = (s.x + s.y) * 0.5f, d = 0.5f * plan.PixelsPerMeter;
        var plus = l.vertical ? new Vector2(l.at + d, mid) : new Vector2(mid, l.at + d);
        return plan.InsideOutline(plus) ? -1f : 1f;
    }

    static bool Overlap(Line a, Line b)
    {
        foreach (var s in a.spans) foreach (var t in b.spans) if (s.x < t.y && t.x < s.y) return true;
        return false;
    }

    // index of the wall piece this point lies along (ends trimmed), or -1
    static int OnSpan(Line l, float al, float trim)
    {
        for (int i = 0; i < l.spans.Count; i++)
        {
            var s = l.spans[i];
            float cut = Mathf.Min(trim, 0.2f * (s.y - s.x));
            if (al >= s.x + cut && al <= s.y - cut) return i;
        }
        return -1;
    }

    // Measured lines of one axis, in order; a pair that would swap or squeeze below half its gap loses
    // its weaker line.
    void Knots(bool vertical, out float[] k, out float[] m)
    {
        var use = Lines.FindAll(l => l.measured && l.vertical == vertical);
        use.Sort((a, b) => a.at.CompareTo(b.at));
        for (bool again = true; again;)
        {
            again = false;
            for (int i = 1; i < use.Count && !again; i++)
            {
                if (use[i].found - use[i - 1].found >= 0.5f * (use[i].at - use[i - 1].at)) continue;
                var weak = use[i].area < use[i - 1].area ? use[i] : use[i - 1];
                weak.measured = false;
                weak.note = "옆 벽과 순서가 안 맞음";
                use.Remove(weak);
                again = true;
            }
        }
        k = new float[use.Count];
        m = new float[use.Count];
        for (int i = 0; i < use.Count; i++) { k[i] = use[i].at; m[i] = use[i].found; }
    }

    public string Report()
    {
        var sb = new StringBuilder();
        sb.AppendFormat("[Twin] {0} 실측 보정: 기록 {1}번 · 걸은 길 {2:0} m · 방향 {3:+0.0;-0.0;0.0}° 바로잡음 · 벽 줄 {4}개 중 {5}개 맞춤\n",
            Floor, Runs, WalkedMeters, TurnDegrees, Lines.Count, MeasuredCount);
        foreach (var l in Lines)
        {
            sb.AppendFormat("  {0} {1} {2:0.00} m{3}: ", l.vertical ? "세로 벽" : "가로 벽", l.vertical ? "x" : "y",
                (l.at - FloorPlanData.MapMargin) / ppm, l.outer ? " (외벽)" : "");
            if (l.measured) sb.AppendFormat("{0:+0.00;-0.00} m 옮김 (본 면적 {1:0.0} m², 길이 {2:0%})\n", (l.found - l.at) / ppm, l.area, l.coverage);
            else if (l.area > 0f) sb.AppendFormat("그대로, {0} ({1:+0.00;-0.00} m, {2:0.0} m², {3:0%})\n", l.note, (l.found - l.at) / ppm, l.area, l.coverage);
            else sb.AppendFormat("그대로, {0}\n", l.note);
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------ self-test (made-up survey, known errors)
    public static void SelfTestBatch()
    {
        bool ok = false;
        try
        {
            var args = Environment.GetCommandLineArgs();
            int i = Array.IndexOf(args, "-twinSurvey");
            ok = SelfTest(i >= 0 && i + 1 < args.Length ? args[i + 1] : Path.Combine(Path.GetTempPath(), "TwinSurveySelfTest"));
        }
        catch (Exception e) { Debug.LogException(e); }
        EditorApplication.Exit(ok ? 0 : 1);
    }

    static bool SelfTest(string dir)
    {
        var plan = FloorPlanData.Find("3F");
        float ppm = plan.PixelsPerMeter;
        var probe = new TwinCalibration { Floor = plan.Name, ppm = ppm };
        probe.FindLines(plan);

        // truth: the longest inner vertical wall and the two longest inner horizontal ones are off;
        // the run's heading is off by 1.2°; 3 cm noise; 60% of every wall seen, in 1 m pieces;
        // clutter everywhere and cupboards in front of some walls
        var inner = probe.Lines.FindAll(l => !l.outer);
        inner.Sort((a, b) => b.length.CompareTo(a.length));
        var truth = new Dictionary<Line, float>();
        foreach (var l in inner)
        {
            if (l.vertical && !truth.ContainsValue(0.40f)) truth[l] = 0.40f;
            else if (!l.vertical && !truth.ContainsValue(-0.50f)) truth[l] = -0.50f;
            else if (!l.vertical && !truth.ContainsValue(0.30f)) truth[l] = 0.30f;
        }
        float turn = 1.2f * Mathf.Deg2Rad;
        var rnd = new System.Random(7);
        float Gauss() => (float)(Math.Sqrt(-2.0 * Math.Log(1.0 - rnd.NextDouble())) * Math.Cos(2.0 * Math.PI * rnd.NextDouble()));
        var mark = plan.MarkA;
        float cellPx = TwinSurvey.CellMeters * ppm;
        var cells = new Dictionary<long, Vector3>();
        void Add(Vector2 p, float area, float theta)
        {
            var d = p - mark;                                                    // seen turned by +turn about ①
            var q = new Vector2(Mathf.Cos(turn) * d.x - Mathf.Sin(turn) * d.y, Mathf.Sin(turn) * d.x + Mathf.Cos(turn) * d.y) + mark;
            float a2 = 2f * (theta + turn);
            long key = ((long)Mathf.FloorToInt(q.x / cellPx) << 32) ^ (uint)Mathf.FloorToInt(q.y / cellPx);
            cells.TryGetValue(key, out var s);
            cells[key] = new Vector3(s.x + area, s.y + area * Mathf.Cos(a2), s.z + area * Mathf.Sin(a2));
        }
        foreach (var l in probe.Lines)
        {
            truth.TryGetValue(l, out float shift);
            float h = (l.outer ? 0.125f : 0.06f) * ppm;
            float theta = l.vertical ? 0f : Mathf.PI * 0.5f;
            foreach (var s in l.spans)
                for (float from = s.x; from < s.y; from += ppm)
                {
                    if (rnd.NextDouble() > 0.6) continue;                       // this meter not seen
                    bool bothSides = !l.outer && rnd.NextDouble() < 0.5;
                    int side = rnd.NextDouble() < 0.5 ? -1 : 1;
                    for (float al = from; al < Mathf.Min(from + ppm, s.y); al += 0.1f * ppm)
                        for (int face = -1; face <= 1; face += 2)
                        {
                            float across = l.at + shift * ppm + face * h;
                            var p = l.vertical ? new Vector2(across, al) : new Vector2(al, across);
                            if (l.outer ? !plan.InsideOutline(p) : !bothSides && face != side) continue;
                            p += (l.vertical ? Vector2.right : Vector2.up) * (Gauss() * 0.03f * ppm);
                            Add(p, 0.02f, theta + Gauss() * 0.05f);
                        }
                    if (rnd.NextDouble() < 0.15)                                // a cupboard 0.4-0.8 m in front
                    {
                        float off = (0.4f + 0.4f * (float)rnd.NextDouble()) * (rnd.NextDouble() < 0.5 ? -1 : 1) * ppm;
                        for (float al = from; al < Mathf.Min(from + ppm, s.y); al += 0.1f * ppm)
                        {
                            float across = l.at + shift * ppm + off;
                            Add(l.vertical ? new Vector2(across, al) : new Vector2(al, across), 0.01f, theta);
                        }
                    }
                }
        }
        var box = new Rect(plan.Walls[0][0], Vector2.zero);
        foreach (var p in plan.Walls[0]) { box.xMin = Mathf.Min(box.xMin, p.x); box.xMax = Mathf.Max(box.xMax, p.x); box.yMin = Mathf.Min(box.yMin, p.y); box.yMax = Mathf.Max(box.yMax, p.y); }
        for (int i = 0; i < 3000; i++)                                          // people, chairs, plants
        {
            var p = new Vector2(Mathf.Lerp(box.xMin, box.xMax, (float)rnd.NextDouble()), Mathf.Lerp(box.yMin, box.yMax, (float)rnd.NextDouble()));
            if (plan.InsideOutline(p)) Add(p, 0.01f, (float)(rnd.NextDouble() * Math.PI));
        }

        var floor = new TwinSurvey.Floor
        {
            floor = plan.Name, planVersion = FloorPlan.Version, ppm = ppm, cell = TwinSurvey.CellMeters, markX = mark.x, markY = mark.y,
        };
        foreach (var kv in cells)
        {
            floor.cells.Add((int)(kv.Key >> 32)); floor.cells.Add((int)(uint)(kv.Key & 0xffffffffL));
            floor.cells.Add(kv.Value.x); floor.cells.Add(kv.Value.y); floor.cells.Add(kv.Value.z);
        }
        Directory.CreateDirectory(dir);
        foreach (var old in Directory.GetFiles(dir, "survey_*.json")) File.Delete(old);
        var session = new TwinSurvey.Session { started = "self-test" };
        session.floors.Add(floor);
        File.WriteAllText(Path.Combine(dir, "survey_selftest.json"), JsonUtility.ToJson(session));

        // solve and compare
        var cal = For(plan, dir);
        if (cal == null) { Debug.LogError("[Twin] self-test: no survey read back"); return false; }
        Debug.Log(cal.Report());
        bool ok = Mathf.Abs(cal.TurnDegrees - 1.2f) < 0.2f;
        int seen = 0, wrong = 0;
        var sb = new StringBuilder();
        sb.AppendFormat("[Twin] self-test: heading {0:0.00}° (made 1.20°)\n", cal.TurnDegrees);
        foreach (var l in cal.Lines)
        {
            Line twin = null;
            foreach (var t in truth.Keys) if (t.vertical == l.vertical && Mathf.Abs(t.at - l.at) < 0.01f) twin = t;
            float want = twin != null ? truth[twin] : 0f;
            if (!l.measured) { if (twin != null) { wrong++; sb.AppendFormat("  moved line at {0:0.0} not found ({1})\n", l.at, l.note); } continue; }
            seen++;
            float got = (l.found - l.at) / ppm, err = got - want;
            bool good = Mathf.Abs(err) <= 0.08f;
            if (!good) wrong++;
            if (twin != null || !good) sb.AppendFormat("  {0} at {1:0.0}: made {2:+0.00;-0.00} m, found {3:+0.00;-0.00} m {4}\n",
                l.vertical ? "vertical" : "horizontal", l.at, want, got, good ? "ok" : "WRONG");
        }
        // the remap: a point on each moved line lands on the moved line
        foreach (var kv in truth)
        {
            var p = kv.Key.vertical ? new Vector2(kv.Key.at, (kv.Key.spans[0].x + kv.Key.spans[0].y) * 0.5f)
                                    : new Vector2((kv.Key.spans[0].x + kv.Key.spans[0].y) * 0.5f, kv.Key.at);
            var q = cal.Map(p);
            float moved = ((kv.Key.vertical ? q.x - p.x : q.y - p.y)) / ppm;
            bool good = Mathf.Abs(moved - kv.Value) <= 0.08f;
            if (!good) wrong++;
            sb.AppendFormat("  map: point on the {0:+0.00;-0.00} m line moved {1:+0.00;-0.00} m {2}\n", kv.Value, moved, good ? "ok" : "WRONG");
        }
        // what the glasses' survey reads from jun's guide is still there
        string missing = TwinSurvey.MissingFromGuide();
        if (missing != null) { wrong++; sb.AppendFormat("  the survey cannot read {0} any more\n", missing); }
        ok &= wrong == 0 && seen >= cal.Lines.Count * 0.6f;
        sb.AppendFormat("[Twin] self-test {0}: {1}/{2} lines measured, {3} wrong", ok ? "PASS" : "FAIL", seen, cal.Lines.Count, wrong);
        Debug.Log(sb.ToString());
        return ok;
    }
}
