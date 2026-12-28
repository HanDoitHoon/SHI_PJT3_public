// Lays the measured room model onto a spatial-mesh scan (see Server/tools/mesh_match.py,
// where it was worked out on a real scan of 301).
//
// The scan is flattened to two floor-plan grids: wall surfaces (vertical, 1.3-2.4 m up,
// above desks and monitors) and desk surfaces (vertical below 1.3 m, or desk tops). Sample
// points along the model's walls and over its desks are scored by how many land on scanned
// cells, for every heading (the walls' own heading + 0/90/180/270 deg, +-3 deg), every
// position, then a few floor-plan stretches. Walls alone fit a rectangle turned 180 deg just
// as well; the desk blocks are not symmetric, which tells the board end from the back.
//
// Pure arrays: runs on a worker thread.
using System;
using System.Collections.Generic;
using UnityEngine;

namespace HoloClassroom
{
    public static class ScanMatch
    {
        public const float Cell = 0.10f;

        public struct Result
        {
            public bool ok;
            public float score, runnerUp;       // best, and best with the room turned another way
            public float yawDeg, floorY;
            public Vector2 stretch;              // (x, z)
            public Vector2 position;             // world x, z of the model origin
            public string why;
        }

        /// centres/normals: scan triangles (world). wall/desk: model sample points (room-local x,z).
        public static Result Fit(Vector3[] centres, Vector3[] normals, Vector2[] wall, Vector2[] desk, float maxStretch)
        {
            var r = new Result();
            if (centres.Length < 2000) { r.why = "아직 스캔이 부족해요"; return r; }

            // floor: the biggest horizontal layer facing up (5 cm bins)
            var floorBins = new Dictionary<int, int>();
            for (int i = 0; i < centres.Length; i++)
                if (normals[i].y > 0.9f)
                {
                    int b = Mathf.FloorToInt(centres[i].y / 0.05f);
                    floorBins.TryGetValue(b, out var c);
                    floorBins[b] = c + 1;
                }
            if (floorBins.Count == 0) { r.why = "바닥이 아직 안 보여요"; return r; }
            // the lowest big layer, not the biggest: seated among desks the floor is mostly hidden
            // and the desk tops are the biggest layer (seen on site: floor taken 50 cm too high)
            int Near(int b) { int s = 0; for (int d = -1; d <= 1; d++) if (floorBins.TryGetValue(b + d, out var v)) s += v; return s; }
            int most = 0;
            foreach (var kv in floorBins) most = Math.Max(most, Near(kv.Key));
            int fb = int.MaxValue;
            foreach (var kv in floorBins) if (Near(kv.Key) >= most / 4 && kv.Key < fb) fb = kv.Key;
            // centre on the densest bin of that layer
            for (int d = 1; d <= 2; d++) if (floorBins.TryGetValue(fb + d, out var v) && floorBins.TryGetValue(fb, out var v0) && v > v0) fb += 1;
            float floor = (fb + 0.5f) * 0.05f;
            r.floorY = floor;

            // wall heading, mod 90 deg (mean on the 4x circle)
            double sx4 = 0, cx4 = 0;
            float minX = float.MaxValue, minZ = float.MaxValue, maxX = float.MinValue, maxZ = float.MinValue;
            for (int i = 0; i < centres.Length; i++)
            {
                var p = centres[i];
                minX = Math.Min(minX, p.x); maxX = Math.Max(maxX, p.x);
                minZ = Math.Min(minZ, p.z); maxZ = Math.Max(maxZ, p.z);
                float h = p.y - floor;
                if (Mathf.Abs(normals[i].y) < 0.3f && h > 1.3f && h < 2.4f)
                {
                    double a = 4 * Math.Atan2(normals[i].x, normals[i].z);
                    sx4 += Math.Sin(a); cx4 += Math.Cos(a);
                }
            }
            if (sx4 == 0 && cx4 == 0) { r.why = "벽이 아직 안 보여요"; return r; }
            double heading = Math.Atan2(sx4, cx4) / 4;

            // the two grids, with a cell of slack around every hit
            float ox = minX - 1f, oz = minZ - 1f;
            int W = (int)Math.Ceiling((maxX + 1f - ox) / Cell), H = (int)Math.Ceiling((maxZ + 1f - oz) / Cell);
            if ((long)W * H > 400 * 400) { r.why = "스캔 범위가 너무 넓어요"; return r; }
            var gw = new float[W * H];
            var gd = new float[W * H];
            for (int i = 0; i < centres.Length; i++)
            {
                var p = centres[i];
                float h = p.y - floor;
                bool vert = Mathf.Abs(normals[i].y) < 0.3f;
                float[] g = vert && h > 1.3f && h < 2.4f ? gw
                          : (vert && h > 0.1f && h < 1.3f) || (normals[i].y > 0.9f && h > 0.6f && h < 0.9f) ? gd
                          : null;
                if (g == null) continue;
                int gx = (int)((p.x - ox) / Cell), gz = (int)((p.z - oz) / Cell);
                for (int dx = -1; dx <= 1; dx++)
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        int x = gx + dx, z = gz + dz;
                        if (x >= 0 && x < W && z >= 0 && z < H) g[z * W + x] = 1f;
                    }
            }

            // coarse: every heading, unstretched, with a thinned model
            var wallC = Thin(wall, 2); var deskC = Thin(desk, 2);
            var score = new float[W * H];
            float best = -1, bestYaw = 0; int bestT = 0;
            var perTurn = new float[4];
            for (int k = 0; k < 4; k++)
            {
                perTurn[k] = -1;
                for (int d = -3; d <= 3; d++)
                {
                    float yaw = (float)(heading + k * Math.PI / 2 + d * Math.PI / 180);
                    Score(score, W, H, gw, gd, wallC, deskC, yaw, Vector2.one);
                    int t = ArgMax(score, out var s);
                    if (s > perTurn[k]) perTurn[k] = s;
                    if (s > best) { best = s; bestYaw = yaw; bestT = t; }
                }
            }
            int bestTurn = 0;
            for (int k = 1; k < 4; k++) if (perTurn[k] > perTurn[bestTurn]) bestTurn = k;
            float runner = -1;
            for (int k = 0; k < 4; k++) if (k != bestTurn) runner = Math.Max(runner, perTurn[k]);

            // fine: around the best, with stretch, full model
            Vector2 bestS = Vector2.one;
            float fineBest = -1;
            for (int d = -2; d <= 2; d++)
                foreach (var st in Stretches(maxStretch))
                {
                    float yaw = bestYaw + d * 0.5f * Mathf.Deg2Rad;
                    Score(score, W, H, gw, gd, wall, desk, yaw, st);
                    int t = ArgMax(score, out var s);
                    if (s > fineBest) { fineBest = s; bestT = t; bestYaw = yaw; bestS = st; }
                }

            r.ok = true;
            r.score = fineBest;
            r.runnerUp = runner;
            r.yawDeg = bestYaw * Mathf.Rad2Deg;
            r.stretch = bestS;
            // translation cell t: model origin sits at the cell's corner offset
            r.position = new Vector2(ox + (bestT % W) * Cell, oz + (bestT / W) * Cell);
            return r;
        }

        static IEnumerable<Vector2> Stretches(float max)
        {
            for (float a = -0.04f; a <= 0.0401f; a += 0.02f)
                for (float b = -0.04f; b <= 0.0401f; b += 0.02f)
                    if (Mathf.Abs(a) <= max && Mathf.Abs(b) <= max) yield return new Vector2(1 + a, 1 + b);
        }

        static Vector2[] Thin(Vector2[] pts, int every)
        {
            var o = new List<Vector2>();
            for (int i = 0; i < pts.Length; i += every) o.Add(pts[i]);
            return o.ToArray();
        }

        // score[t] = sum over samples of grid[t + sample offset], walls and desks weighted equally
        static void Score(float[] score, int W, int H, float[] gw, float[] gd, Vector2[] wall, Vector2[] desk,
                          float yaw, Vector2 st)
        {
            Array.Clear(score, 0, score.Length);
            float c = Mathf.Cos(yaw), s = Mathf.Sin(yaw);
            Add(score, W, H, gw, wall, c, s, st, 1f / wall.Length);
            Add(score, W, H, gd, desk, c, s, st, 1f / desk.Length);
        }

        static void Add(float[] score, int W, int H, float[] g, Vector2[] pts, float c, float s, Vector2 st, float w)
        {
            foreach (var p in pts)
            {
                float x = p.x * st.x, z = p.y * st.y;
                // Unity yaw: (x, z) -> (x c + z s, -x s + z c)
                int di = Mathf.RoundToInt((x * c + z * s) / Cell), dj = Mathf.RoundToInt((-x * s + z * c) / Cell);
                int i0 = Math.Max(0, -di), i1 = Math.Min(W, W - di), j0 = Math.Max(0, -dj), j1 = Math.Min(H, H - dj);
                for (int j = j0; j < j1; j++)
                {
                    int row = j * W, src = (j + dj) * W + di;
                    for (int i = i0; i < i1; i++)
                        if (g[src + i] > 0) score[row + i] += w;
                }
            }
        }

        static int ArgMax(float[] a, out float v)
        {
            int b = 0; v = a[0];
            for (int i = 1; i < a.Length; i++) if (a[i] > v) { v = a[i]; b = i; }
            return b;
        }
    }
}
