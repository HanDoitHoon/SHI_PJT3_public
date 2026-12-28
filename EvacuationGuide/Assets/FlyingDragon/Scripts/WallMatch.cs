using System;
using System.Collections.Generic;
using UnityEngine;

namespace FlyingDragon
{
    /// <summary>
    /// Where on the floor plan do these real wall pieces fit? Tries every spot within some meters of where the
    /// plan is drawn and says how well the best one fits and how well the next best, different spot does: in a
    /// plain corridor many spots fit alike (no answer), at a corner, a hall or in a room only one does.
    /// Works on plain data, so it can run off the main thread.
    /// </summary>
    public class WallMatch
    {
        /// <summary>A wall piece in plan coordinates (m) with the direction of its surface normal (radians).</summary>
        public struct Piece { public Vector2 p; public float angle, weight; }

        public struct Result
        {
            public Vector2 off;         // m, plan axes: add to the drawn position to get the fitting one
            public float best, next;    // share of the wall area that fits there / at the next best other spot
            public float drawn;         // ... where the plan is drawn now (give or take half a meter)
            public int pieces;
            /// <summary>The walls fit here and nowhere else. Furniture and doors keep even the right spot at 0.31-0.4
            /// (measured 2026-12-11), and with little scanned (200 pieces) a spot 10 m off fitted better.</summary>
            public bool Unique => pieces >= k_Enough && best >= k_Good && next <= best * k_Other;
            /// <summary>... by so much that the walls alone may decide (simulated: a plain corridor never gets
            /// below 0.92, with a corner or the corridor's end in the scan it is 0.73-0.84).</summary>
            public bool Alone => Unique && next <= best * k_Alone;
            /// <summary>The walls don't speak against where the plan is drawn (1 = nowhere better).</summary>
            public float DrawnShare => pieces >= 150 && best >= k_Good ? drawn / best : 0f;
        }

        public const int k_Enough = 350;
        public const float k_Good = 0.25f, k_Other = 0.87f, k_Alone = 0.8f, k_Apart = 1.5f;
        const float k_Grid = 0.1f, k_Near = 0.5f, k_Pad = 2f;
        const int k_Bins = 8;           // wall directions, 22.5 deg each (mod 180)

        readonly float[][] m_Near = new float[k_Bins][];    // 1 on a plan wall, 0 from half a meter away
        readonly int m_W, m_H;
        readonly Vector2 m_Min;
        readonly List<Vector4> m_Walls = new List<Vector4>();   // m
        readonly List<Rect> m_Rooms = new List<Rect>();

        public WallMatch(FloorPlan plan, float ppm)
        {
            var min = new Vector2(float.MaxValue, float.MaxValue); var max = -min;
            foreach (var wall in plan.Walls) foreach (var c in wall) { min = Vector2.Min(min, c / ppm); max = Vector2.Max(max, c / ppm); }
            m_Min = min - Vector2.one * k_Pad;
            m_W = Mathf.CeilToInt((max.x - min.x + 2f * k_Pad) / k_Grid); m_H = Mathf.CeilToInt((max.y - min.y + 2f * k_Pad) / k_Grid);
            for (int b = 0; b < k_Bins; b++) m_Near[b] = new float[m_W * m_H];
            int r = Mathf.CeilToInt(k_Near / k_Grid);
            foreach (var wall in plan.Walls)
                for (int i = 1; i < wall.Length; i++)
                {
                    Vector2 a = wall[i - 1] / ppm, d = wall[i] / ppm - a;
                    float len = d.magnitude;
                    if (len < 0.05f) continue;
                    m_Walls.Add(new Vector4(a.x, a.y, a.x + d.x, a.y + d.y));
                    int bin = Bin(Mathf.Atan2(d.x, -d.y));
                    int n = Mathf.CeilToInt(len / k_Grid);
                    for (int k = 0; k <= n; k++)
                    {
                        var q = (a + d * k / n - m_Min) / k_Grid;
                        int cx = Mathf.RoundToInt(q.x), cy = Mathf.RoundToInt(q.y);
                        for (int y = cy - r; y <= cy + r; y++)
                            for (int x = cx - r; x <= cx + r; x++)
                            {
                                if (x < 0 || y < 0 || x >= m_W || y >= m_H) continue;
                                float v = 1f - Mathf.Sqrt((x - q.x) * (x - q.x) + (y - q.y) * (y - q.y)) * k_Grid / k_Near;
                                if (v <= 0f) continue;
                                for (int e = -1; e <= 1; e++)
                                {
                                    var f = m_Near[(bin + e + k_Bins) % k_Bins];
                                    if (v > f[y * m_W + x]) f[y * m_W + x] = v;
                                }
                            }
                    }
                }
            foreach (var room in plan.Rooms) m_Rooms.Add(new Rect(room.Area.position / ppm, room.Area.size / ppm));
        }

        static int Bin(float angle) => Mathf.FloorToInt(Mathf.Repeat(angle + Mathf.PI / (2 * k_Bins), Mathf.PI) / Mathf.PI * k_Bins) % k_Bins;

        float Fit(Vector2[] at, int[] bins, float[] w, int step, Vector2 off)
        {
            float s = 0f, sum = 0f;
            var o = (off - m_Min) / k_Grid;
            for (int i = 0; i < at.Length; i += step)
            {
                sum += w[i];
                int x = (int)(at[i].x + o.x + 0.5f), y = (int)(at[i].y + o.y + 0.5f);
                if (x >= 0 && y >= 0 && x < m_W && y < m_H) s += w[i] * m_Near[bins[i]][y * m_W + x];
            }
            return sum > 0f ? s / sum : 0f;
        }

        /// <summary>path: where the wearer walked meanwhile (m, plan axes, as drawn), the last one being now.</summary>
        public Result Search(IList<Piece> pieces, IList<Vector2> path, float reach)
        {
            var res = new Result { pieces = pieces.Count };
            if (pieces.Count < 8 || path.Count == 0) return res;
            var at = new Vector2[pieces.Count]; var bins = new int[pieces.Count]; var w = new float[pieces.Count];
            for (int i = 0; i < at.Length; i++) { at[i] = pieces[i].p / k_Grid; bins[i] = Bin(pieces[i].angle); w[i] = Mathf.Min(pieces[i].weight, 0.1f); }
            Balance(bins, w);
            var here = path[path.Count - 1];

            const float coarse = 0.3f;
            int n = Mathf.CeilToInt(reach / coarse), step = Mathf.Max(1, at.Length / 160);
            var spots = new List<KeyValuePair<float, Vector2>>();
            for (int iy = -n; iy <= n; iy++)
                for (int ix = -n; ix <= n; ix++)
                {
                    var off = new Vector2(ix, iy) * coarse;
                    if (!Inside(here + off)) continue;
                    float v = Fit(at, bins, w, step, off);
                    if (v > 0.02f) spots.Add(new KeyValuePair<float, Vector2>(v, off));
                }
            spots.Sort((a, b) => b.Key.CompareTo(a.Key));

            // The best few spots that are really different, each refined; walking through walls counts against one.
            var top = new List<KeyValuePair<float, Vector2>>();
            foreach (var s in spots)
            {
                if (top.Exists(t => (t.Value - s.Value).magnitude < k_Apart)) continue;
                top.Add(new KeyValuePair<float, Vector2>(s.Key, s.Value));
                if (top.Count == 16) break;
            }
            for (int i = 0; i < top.Count; i++)
            {
                float v = Refine(at, bins, w, top[i].Value, 0.3f, out var off);
                top[i] = new KeyValuePair<float, Vector2>(v - 0.06f * Mathf.Min(6, Crossings(path, off)), off);
            }
            top.Sort((a, b) => b.Key.CompareTo(a.Key));
            res.drawn = Refine(at, bins, w, Vector2.zero, 0.5f, out _);
            if (top.Count == 0) return res;
            res.best = top[0].Key; res.off = top[0].Value;
            for (int i = 1; i < top.Count; i++)
                if ((top[i].Value - res.off).magnitude >= k_Apart * 0.7f) { res.next = Mathf.Max(0f, top[i].Key); break; }
            return res;
        }

        /// <summary>How well the pieces fit with this move (give or take half a meter: the plan is a sketch).</summary>
        public float FitAt(IList<Piece> pieces, Vector2 off)
        {
            if (pieces.Count < 8) return 0f;
            var at = new Vector2[pieces.Count]; var bins = new int[pieces.Count]; var w = new float[pieces.Count];
            for (int i = 0; i < at.Length; i++) { at[i] = pieces[i].p / k_Grid; bins[i] = Bin(pieces[i].angle); w[i] = Mathf.Min(pieces[i].weight, 0.1f); }
            Balance(bins, w);
            return Refine(at, bins, w, off, 0.5f, out _);
        }

        // Along a corridor nearly all the wall runs one way and says nothing about how far along: the few pieces
        // across it (its end, a corner) count more, up to four times.
        static void Balance(int[] bins, float[] w)
        {
            var sum = new float[k_Bins]; var n = new int[k_Bins]; float most = 0f;
            for (int i = 0; i < w.Length; i++) { sum[bins[i]] += w[i]; n[bins[i]]++; }
            foreach (var v in sum) most = Mathf.Max(most, v);
            for (int i = 0; i < w.Length; i++) if (n[bins[i]] >= 12) w[i] *= Mathf.Min(4f, most / sum[bins[i]]);
        }

        float Refine(Vector2[] at, int[] bins, float[] w, Vector2 around, float reach, out Vector2 off)
        {
            float best = -1f; off = around;
            int n = Mathf.RoundToInt(reach / k_Grid);
            for (int iy = -n; iy <= n; iy++)
                for (int ix = -n; ix <= n; ix++)
                {
                    var o = around + new Vector2(ix, iy) * k_Grid;
                    float v = Fit(at, bins, w, Mathf.Max(1, at.Length / 160), o) - 1e-4f * (ix * ix + iy * iy);
                    if (v > best) { best = v; off = o; }
                }
            return best;
        }

        bool Inside(Vector2 p) { foreach (var r in m_Rooms) if (r.Contains(p)) return true; return false; }

        int Crossings(IList<Vector2> path, Vector2 off)
        {
            int n = 0;
            for (int i = 1; i < path.Count; i++)
            {
                Vector2 p = path[i - 1] + off, r = path[i] - path[i - 1];
                foreach (var w in m_Walls)
                {
                    float sx = w.z - w.x, sy = w.w - w.y, den = r.x * sy - r.y * sx;
                    if (Mathf.Abs(den) < 1e-9f) continue;
                    float qx = w.x - p.x, qy = w.y - p.y;
                    float t = (qx * sy - qy * sx) / den, u = (qx * r.y - qy * r.x) / den;
                    if (t >= 0f && t < 1f && u >= 0f && u <= 1f) n++;
                }
            }
            return n;
        }
    }
}
