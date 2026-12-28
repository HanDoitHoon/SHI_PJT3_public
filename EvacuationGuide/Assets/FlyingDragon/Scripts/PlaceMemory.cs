using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.XR.ARFoundation;
using UnityEngine.XR.ARSubsystems;

namespace FlyingDragon
{
    /// <summary>
    /// Spots on the real floor HoloLens is asked to remember while the plan fits (a spatial anchor every few
    /// meters of the walk), each with its place on the plan. When the coordinates move, HoloLens moves the
    /// anchors it recognises with the building, so together they say where the plan belongs.
    /// For this session only: nothing is stored on the device.
    /// </summary>
    public class PlaceMemory
    {
        public class Spot
        {
            public Transform t; public ARAnchor ar;
            public int level;
            public Vector2 map, ahead;      // its plan spot, and that of a point 1 m along its forward
            public float height;            // above the plan's floor
            public Vector3 home;            // where it was while the plan last fitted
            public bool unsure;             // left while the position was only corrected automatically
            public bool Tracked => t != null && (ar == null || (!ar.pending && ar.trackingState == TrackingState.Tracking));
        }

        public struct View
        {
            public int tracked, agree;              // recognised nearby / of those, telling the same story
            public PositionGuard.Shift shift;       // takes the plan as drawn to where they say it belongs
            public float meters;                    // ... how far that is where the wearer stands
            public float moved;                     // how far they moved since the plan last fitted
        }

        const float k_Every = 4f, k_Near = 10f, k_Same = 0.7f;
        const int k_Max = 40;
        public readonly List<Spot> spots = new List<Spot>();

        public void Clear() { foreach (var s in spots) Drop(s); spots.Clear(); }
        static void Drop(Spot s) { if (s.t != null) { if (Application.isPlaying) UnityEngine.Object.Destroy(s.t.gameObject); else UnityEngine.Object.DestroyImmediate(s.t.gameObject); } }

        /// <summary>A door sticker confirmed the place (or showed that the last spots were left in the wrong one).</summary>
        public void Settle(bool wereRight)
        {
            if (!wereRight) { foreach (var s in spots) if (s.unsure) Drop(s); spots.RemoveAll(s => s.unsure); }
            foreach (var s in spots) s.unsure = false;
        }

        /// <summary>The plan fits here: remember this spot unless one is close by.</summary>
        public void Walk(Vector3 feet, FloorGuide guide, bool unsure, Func<GameObject, ARAnchor> anchor)
        {
            foreach (var s in spots)
                if (s.t != null && s.level == FloorPlanData.Current.Level && new Vector2(s.t.position.x - feet.x, s.t.position.z - feet.z).sqrMagnitude < k_Every * k_Every) return;
            var go = new GameObject("PlaceMemory");
            go.transform.SetPositionAndRotation(feet, Quaternion.identity);
            var ar = anchor(go);
            spots.Add(new Spot
            {
                t = go.transform, ar = ar, level = FloorPlanData.Current.Level, home = feet, unsure = unsure, height = feet.y - guide.FloorY,
                map = guide.WorldToMap(feet), ahead = guide.WorldToMap(feet + Vector3.forward),
            });
            if (spots.Count > k_Max) { Drop(spots[0]); spots.RemoveAt(0); }
        }

        /// <summary>The plan fits: where the spots are now is where they belong.</summary>
        public void Keep() { foreach (var s in spots) if (s.Tracked) s.home = s.t.position; }

        public View Look(Vector2 here, FloorGuide guide)
        {
            var v = new View();
            var was = new List<Vector2>(); var now = new List<Vector2>(); var yaws = new List<float>(); var says = new List<Vector2>(); var who = new List<Spot>();
            foreach (var s in spots)
            {
                if (!s.Tracked || s.level != FloorPlanData.Current.Level) continue;
                var p = new Vector2(s.t.position.x, s.t.position.z);
                if ((p - here).sqrMagnitude > k_Near * k_Near) continue;
                Vector3 a3 = guide.MapToWorld(s.map, 0f), b3 = guide.MapToWorld(s.ahead, 0f);
                var a = new Vector2(a3.x, a3.z);
                float yaw = Mathf.DeltaAngle(Mathf.Atan2(b3.x - a3.x, b3.z - a3.z) * Mathf.Rad2Deg, s.t.eulerAngles.y);
                was.Add(a); now.Add(p); yaws.Add(yaw); who.Add(s);
                says.Add(PositionGuard.Shift.Turn(here - p, -yaw) + a);     // where the wearer is in the plan as drawn
            }
            v.tracked = who.Count;
            if (who.Count == 0) return v;
            int pick = 0;
            for (int i = 0; i < says.Count; i++)
            {
                int n = 0;
                foreach (var q in says) if ((q - says[i]).magnitude < k_Same) n++;
                if (n > v.agree) { v.agree = n; pick = i; }
            }
            Vector2 wa = Vector2.zero, na = Vector2.zero; float sx = 0f, sy = 0f, dy = 0f;
            for (int i = 0; i < says.Count; i++)
            {
                if ((says[i] - says[pick]).magnitude >= k_Same) continue;
                wa += was[i]; na += now[i]; sx += Mathf.Cos(yaws[i] * Mathf.Deg2Rad); sy += Mathf.Sin(yaws[i] * Mathf.Deg2Rad);
                dy += who[i].t.position.y - guide.FloorY - who[i].height;
                v.moved += (who[i].t.position - who[i].home).magnitude;
            }
            float m = v.agree, turn = Mathf.Atan2(sy, sx) * Mathf.Rad2Deg;
            if (Mathf.Abs(turn) < 2f) turn = 0f;
            v.moved /= m; dy /= m;
            v.shift = new PositionGuard.Shift { yaw = turn, t = na / m - PositionGuard.Shift.Turn(wa / m, turn), dy = Mathf.Abs(dy) > 0.15f ? dy : 0f };
            v.meters = v.shift.Inverse.At(here);
            return v;
        }
    }
}
