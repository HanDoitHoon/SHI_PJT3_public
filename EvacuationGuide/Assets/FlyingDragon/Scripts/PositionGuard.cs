using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.XR;
using UnityEngine.XR.ARFoundation;

namespace FlyingDragon
{
    /// <summary>
    /// Keeps the plan on the real building when HoloLens' coordinates move.
    ///
    /// After "mark two" the plan is locked in HoloLens' own coordinates. When HoloLens loses its place and
    /// finds it again those coordinates can move by many meters (2026-12-10: 12 m; 2026-12-11: 20 m there and
    /// back) and the plan is suddenly wrong while everything still looks calibrated. The head then moves
    /// farther between two frames than anyone can walk.
    ///
    /// The same jump, done to the plan, puts it back. But a jump can also be HoloLens finding the right place
    /// after the camera was covered, so both readings are kept as guesses (Guesses): the plan moved along, and
    /// the plan left alone. While the wearer walks, a guess that takes them through the plan's walls loses. A
    /// sticker of a door whose spot is known settles it at once.
    ///
    /// Neither reading is right when the wearer walked with the cameras covered (2026-12-11: 7 m off along the
    /// corridor and called fixed). Then the building itself has to say where the plan belongs, and only two
    /// things that agree count: the anchors left along the way (PlaceMemory), the real walls around (WallMatch:
    /// one spot on the plan they fit, at two places on the way), a sticker, the marks.
    ///  - clear winner: the plan is put there by itself ("Auto", until a sticker or a mark confirms it);
    ///  - no clear winner yet: the position counts as not placed (Slipped): the records say so, no new doors
    ///    are registered, and the wearer is asked to look at a door sticker or to mark again.
    /// </summary>
    [DefaultExecutionOrder(1000)]   // after the head pose and the plan are up to date
    public class PositionGuard : MonoBehaviour
    {
        public static PositionGuard Instance { get; private set; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureInScene()
        {
            if (FindObjectOfType<PositionGuard>() == null && FindObjectOfType<FloorGuide>() != null)
                new GameObject("PositionGuard").AddComponent<PositionGuard>();
        }

        // ---- plain logic (no scene needed) ------------------------------------------------------------

        /// <summary>A turn about the vertical and a move: old HoloLens coordinates to new ones.</summary>
        public struct Shift
        {
            public float yaw;       // degrees, clockwise from above (like Transform.eulerAngles.y)
            public Vector2 t;       // x, z
            public float dy;

            public static Vector2 Turn(Vector2 v, float yaw)
            {
                float a = yaw * Mathf.Deg2Rad, c = Mathf.Cos(a), s = Mathf.Sin(a);
                return new Vector2(v.x * c + v.y * s, -v.x * s + v.y * c);
            }

            public Vector2 Apply(Vector2 p) => Turn(p, yaw) + t;
            public Shift Inverse => new Shift { yaw = -yaw, t = -Turn(t, -yaw), dy = -dy };
            /// <summary>First the other one, then this one.</summary>
            public Shift After(Shift first) => new Shift { yaw = yaw + first.yaw, t = Turn(first.t, yaw) + t, dy = dy + first.dy };
            /// <summary>How far it moves things at p (m).</summary>
            public float At(Vector2 p) => (Apply(p) - p).magnitude;
            /// <summary>The shift that takes a head at p0 (looking toward yaw0) to p1 (yaw0 + turn).</summary>
            public static Shift Between(Vector2 p0, Vector2 p1, float turn, float dy) => new Shift { yaw = turn, t = p1 - Turn(p0, turn), dy = dy };
        }

        public struct Jump
        {
            public Shift shift;
            public float meters;        // how far the head moved in one go
            public float blind;         // s HoloLens had been without a real position just before (0 = none)
            public bool suspect;        // came right after such a loss, or after standing still for long
        }

        /// <summary>Finds jumps in the stream of head poses.</summary>
        public class JumpFinder
        {
            const float k_Step = 0.7f;          // m: more than this at once is not a step
            const float k_Walk = 2f;            // m/s allowed on top for a hitch
            const float k_Settle = 1f;          // s without another jump before judging (single bad frames go back)
            const float k_Frozen = 0.0002f;     // m: a worn head never holds this still; a lost one does
            const float k_FrozenFor = 1f;       // s
            const float k_After = 6f;           // s after a loss in which HoloLens may still be finding its place
            const float k_Still = 4f;           // s in one spot that may have been a loss nobody reported

            bool m_Has;
            Vector3 m_Last, m_StillAt;
            float m_LastYaw, m_TurnRate, m_SeenAt, m_LastAt, m_FrozenSince = -1f, m_StillSince, m_LossEndedAt = -100f, m_JumpAt;
            readonly List<Jump> m_Open = new List<Jump>();

            /// <summary>Something jumped less than a second ago: wait before believing the position.</summary>
            public bool Settling => m_Open.Count > 0;
            /// <summary>Seconds without a real position before the last sample.</summary>
            public float Gap { get; private set; }
            /// <summary>... and HoloLens had said so (a pair lying on a table just stops moving).</summary>
            public bool Reported { get; private set; }
            bool m_Loss;
            /// <summary>HoloLens reports losses itself: standing still is then just standing still.</summary>
            public bool TrustReports;

            public void Reset() { m_Has = m_Loss = Reported = false; m_Open.Clear(); m_FrozenSince = -1f; Gap = 0f; m_LossEndedAt = -100f; }

            /// <summary>The plan fits from here on (the last pose stays known).</summary>
            public void Forget() { m_Open.Clear(); }

            /// <summary>One head pose; live = HoloLens says it knows where it is. True: judged holds the jumps that stayed.</summary>
            public bool Feed(Vector3 p, float yaw, float now, bool live, List<Jump> judged)
            {
                judged.Clear();
                Gap = 0f; Reported = false;
                if (!live) { m_Loss = true; return false; }    // m_SeenAt stays: the loss is measured from there
                if (!m_Has) { m_Has = true; m_Last = m_StillAt = p; m_LastYaw = yaw; m_SeenAt = m_LastAt = m_StillSince = now; m_TurnRate = 0f; return false; }

                float dt = Mathf.Max(1e-3f, now - m_LastAt);
                if ((p - m_Last).magnitude < k_Frozen)
                {
                    if (m_FrozenSince < 0f) m_FrozenSince = now;
                    if (now - m_FrozenSince > k_FrozenFor) { m_LastAt = now; m_LastYaw = yaw; return Judge(p, now, judged); }   // m_SeenAt stays
                }
                else m_FrozenSince = -1f;

                Gap = now - m_SeenAt; Reported = m_Loss; m_Loss = false;
                var from = new Vector2(m_Last.x, m_Last.z); var to = new Vector2(p.x, p.z);
                float step = (to - from).magnitude;
                float turn = Mathf.DeltaAngle(m_LastYaw, yaw);
                bool lost = Gap >= 1f;
                float still = now - m_StillSince;
                if (step > k_Step + k_Walk * Mathf.Min(Gap, 0.5f))
                {
                    float off = lost || dt > 0.1f ? 0f : turn - m_TurnRate * dt;   // the part the head did not turn itself
                    if (Mathf.Abs(off) < 3f) off = 0f;
                    m_Open.Add(new Jump
                    {
                        shift = Shift.Between(from, to, off, lost || dt > 0.1f ? 0f : p.y - m_Last.y),
                        meters = step,
                        blind = lost ? Gap : 0f,
                        suspect = now - m_LossEndedAt < k_After || (!TrustReports && !lost && still > k_Still),
                    });
                    m_JumpAt = now;
                    m_TurnRate = 0f;
                }
                else m_TurnRate = Mathf.Lerp(m_TurnRate, Mathf.Clamp(turn / dt, -400f, 400f), 0.5f);
                if (lost) m_LossEndedAt = now;
                if ((p - m_StillAt).magnitude > 0.4f) { m_StillAt = p; m_StillSince = now; }
                m_Last = p; m_LastYaw = yaw; m_SeenAt = m_LastAt = now;
                return Judge(p, now, judged);
            }

            bool Judge(Vector3 p, float now, List<Jump> judged)
            {
                if (m_Open.Count == 0 || now - m_JumpAt < k_Settle) return false;
                // There and back (a bad frame): both go.
                var here = new Vector2(p.x, p.z);
                for (int i = 0; i < m_Open.Count; i++)
                {
                    var sum = default(Shift);
                    for (int j = i; j < m_Open.Count; j++)
                    {
                        sum = m_Open[j].shift.After(sum);
                        if (j == i || sum.Inverse.At(here) >= 1f) continue;
                        m_Open.RemoveRange(i, j - i + 1);
                        i--;
                        break;
                    }
                }
                foreach (var j in m_Open) if (j.meters >= 1f || j.shift.yaw != 0f) judged.Add(j);
                m_Open.Clear();
                return judged.Count > 0;
            }
        }

        /// <summary>Where the plan may belong, as shifts of the plan as it is drawn now, each with a cost.</summary>
        public class Guesses
        {
            public class Guess
            {
                public Shift shift; public float cost;
                public int walls;           // times the real walls fitted here and nowhere else
                public int alone;           // ... so clearly that they need no other witness
                public bool anchors;        // the anchors moved here together
            }
            public const float Clear = 3f;       // cost lead that counts as certain
            const float k_MaxCost = 9f;

            public readonly List<Guess> list = new List<Guess>();

            public Guesses() { Reset(); }
            public void Reset() { list.Clear(); list.Add(new Guess()); }
            public bool Open => list.Count > 1;
            public Guess Best => list[0];
            /// <summary>How far the runner-up is behind.</summary>
            public float Lead => list.Count > 1 ? list[1].cost - list[0].cost : k_MaxCost;

            /// <summary>The head jumped: for every guess, the plan goes along with the jump, or stays.</summary>
            public void Add(Jump j, Vector2 here)
            {
                float along, stay;
                if (j.blind > 0f)
                {
                    bool walkable = j.meters <= 1.6f * j.blind + 1f;
                    if (walkable) { stay = 0f; along = j.meters < 2.5f ? Clear : 2f; }   // walked there with the camera covered
                    else { along = 0f; stay = 2f; }
                }
                else { along = 0f; stay = j.suspect ? 1f : Clear; }

                var next = new List<Guess>();
                foreach (var g in list)
                {
                    next.Add(new Guess { shift = j.shift.After(g.shift), cost = g.cost + along });
                    next.Add(new Guess { shift = g.shift, cost = g.cost + stay });
                }
                list.Clear(); list.AddRange(next);
                Tidy(here);
            }

            // Cheapest first; guesses that put the wearer at the same spot become one; the best four stay.
            public void Tidy(Vector2 here)
            {
                list.Sort((a, b) => a.cost.CompareTo(b.cost));
                for (int i = 0; i < list.Count; i++)
                    for (int k = list.Count - 1; k > i; k--)
                        if ((list[i].shift.Inverse.Apply(here) - list[k].shift.Inverse.Apply(here)).magnitude < 0.7f
                            && Mathf.Abs(Mathf.DeltaAngle(list[i].shift.yaw, list[k].shift.yaw)) < 5f)
                        {
                            list[i].walls = Mathf.Max(list[i].walls, list[k].walls); list[i].anchors |= list[k].anchors;
                            list[i].alone = Mathf.Max(list[i].alone, list[k].alone);
                            list.RemoveAt(k);
                        }
                if (list.Count > 5) list.RemoveRange(5, list.Count - 5);
                float least = list[0].cost;
                foreach (var g in list) g.cost = Mathf.Min(k_MaxCost, g.cost - least);
            }

            /// <summary>Something says the plan belongs here: the guess for it (a new one if need be); the others get dearer.</summary>
            public Guess Support(Shift s, Vector2 here, float weight)
            {
                Guess pick = null; float near = 1f;
                foreach (var g in list)
                {
                    float d = (g.shift.Inverse.Apply(here) - s.Inverse.Apply(here)).magnitude;
                    if (d < near && Mathf.Abs(Mathf.DeltaAngle(g.shift.yaw, s.yaw)) < 6f) { near = d; pick = g; }
                }
                if (pick == null) { pick = new Guess { shift = s, cost = Mathf.Min(1f, list[list.Count - 1].cost) }; list.Add(pick); }
                foreach (var g in list) if (g != pick) g.cost += weight;
                return pick;
            }

            /// <summary>One of the guesses already puts the plan where this shift does.</summary>
            public bool Near(Shift s, Vector2 here)
            {
                foreach (var g in list)
                    if ((g.shift.Inverse.Apply(here) - s.Inverse.Apply(here)).magnitude < 1f && Mathf.Abs(Mathf.DeltaAngle(g.shift.yaw, s.yaw)) < 6f)
                        return true;
                return false;
            }

            /// <summary>The plan was redrawn by this shift: the guesses are counted from there.</summary>
            public void Rebase(Shift moved) { var back = moved.Inverse; foreach (var g in list) g.shift = g.shift.After(back); }

            /// <summary>The wearer walked from a to b (world): guesses that go through plan walls get dearer.</summary>
            public void Walk(Vector2 a, Vector2 b, Func<Vector2, Vector2> toMap, FloorPlan plan)
            {
                foreach (var g in list)
                {
                    var back = g.shift.Inverse;
                    var ma = toMap(back.Apply(a)); var mb = toMap(back.Apply(b));
                    g.cost += Mathf.Min(2, Crossings(plan, ma, mb));
                    if (plan.RoomAt(mb) < 0) g.cost += 0.2f;
                }
                Tidy(b);
            }

            public static int Crossings(FloorPlan plan, Vector2 p, Vector2 p2)
            {
                int n = 0;
                foreach (var wall in plan.Walls)
                    for (int i = 1; i < wall.Length; i++)
                    {
                        var q = wall[i - 1];
                        var r = p2 - p; var s = wall[i] - q; var qp = q - p;
                        float den = r.x * s.y - r.y * s.x;
                        if (Mathf.Abs(den) < 1e-6f) continue;
                        float t = (qp.x * s.y - qp.y * s.x) / den, u = (qp.x * r.y - qp.y * r.x) / den;
                        if (t >= 0f && t < 1f && u >= 0f && u <= 1f) n++;
                    }
                return n;
            }
        }

        // ---- in the app -------------------------------------------------------------------------------

        const float k_WalkStep = 0.25f;         // m between two looks at the walls
        const float k_Switch = 1.5f;            // cost lead before the plan is redrawn at another guess
        const float k_Believe = 40f;            // m walked with a clear winner: forget the others
        const float k_DoorMeters = 2f;          // a sticker this close to a known door is that door
        const float k_LongGap = 5f;             // s without tracking worth a word even if nothing jumped
        const float k_RemindEvery = 40f;
        const int k_Reminders = 3;

        readonly JumpFinder m_Jumps = new JumpFinder();
        readonly Guesses m_Guesses = new Guesses();
        readonly List<Jump> m_Judged = new List<Jump>();
        FloorGuide m_Guide;
        bool m_SeenTracked, m_WasTracked = true;
        float m_SlipMeters;
        float m_RemindAt;
        int m_Reminded;
        bool m_HasWalk;
        Vector2 m_WalkFrom;
        float m_Walked;                         // m since the last jump

        /// <summary>It is not clear where the plan belongs: don't trust the position.</summary>
        public bool Slipped { get; private set; }
        /// <summary>The plan was put back by itself and nothing has confirmed it yet.</summary>
        public bool Auto { get; private set; }
        /// <summary>How far apart the two likeliest positions are (m), 0 when not slipped.</summary>
        public float SlipMeters => Slipped ? m_SlipMeters : 0f;
        /// <summary>Something jumped within the last second.</summary>
        public bool Settling => m_Jumps.Settling;

        float m_TrackedSince;
        /// <summary>Position good enough to tell the wearer they are at a door: tracked for 5 s, not slipped, not jumping.</summary>
        public bool Trusted => m_WasTracked && !Slipped && !Settling && Time.unscaledTime - m_TrackedSince >= 5f;
        /// <summary>Trusted, or no guard in the scene.</summary>
        public static bool TrustNow => Instance == null || Instance.Trusted;

        void Awake() { Instance = this; }
        void Start() { m_Guide = FindObjectOfType<FloorGuide>(); m_Mesh = FindObjectOfType<SpatialMeshView>(); }
        void OnDestroy() { if (Instance == this) Instance = null; m_Memory.Clear(); }

        /// <summary>A new calibration (marks, origin, QR): start over.</summary>
        public void Clear()
        {
            bool was = Slipped || Auto;
            Slipped = Auto = false; m_SlipMeters = 0f;
            m_Jumps.Forget(); m_Guesses.Reset();
            m_HasWalk = m_Rough = m_LiveJump = false; m_Say = null;
            m_Memory.Clear(); Forget();
            if (was && m_Guide != null) m_Guide.ShowCalibrationNote("");
        }

        /// <summary>"position okay": the wearer sees that the plan fits.</summary>
        public (string ko, string en) Confirm()
        {
            if (!Slipped && !Auto) return ("위치는 이미 정상으로 보고 있어요.", "The position is already fine.");
            ContextRecorder.Log("position_confirmed", "by", "wearer", "meters", m_SlipMeters);
            Clear();
            return ("지금 위치가 맞는 것으로 할게요.", "Keeping the current position.");
        }

        void LateUpdate()
        {
            if (m_Guide == null || m_Guide.ViewCamera == null) return;
            var head = m_Guide.ViewCamera.transform;
            var f = head.forward;
            float now = Time.realtimeSinceStartup;
            bool live = Tracked(now);
            Worn(head.position, now);
            Step(head.position, Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg, now, live);
            Speak(now);
        }

        // One head pose.
        void Step(Vector3 p, float yaw, float now, bool live)
        {
            var calibration = BuildingCalibration.Instance;
            // Nothing to lose before the first mark; unlocked, the plan follows the anchors by itself.
            if (!m_Guide.MarkPending && (calibration == null || !calibration.PoseSet || calibration.FollowsAnchors))
            {
                if (Slipped || Auto || m_Guesses.Open) Clear();
                m_Jumps.Reset();
                return;
            }
            var here = new Vector2(p.x, p.z);
            bool jumped = m_Jumps.Feed(p, yaw, now, live, m_Judged);
            if (m_Jumps.Reported && m_Jumps.Gap > k_LongGap)
            {
                ContextRecorder.Log("tracking_gap", "seconds", m_Jumps.Gap);
                if (!jumped && !m_Jumps.Settling && !Slipped) Doubt(now);
            }
            if (jumped) { OnJumps(here, now); return; }
            if (!live || m_Jumps.Settling || m_Guide.FloorOffset != 0) { m_HasWalk = false; return; }
            Evidence(p, here, now);
            if (!m_Guesses.Open && !m_Rough) return;

            if (!m_HasWalk) { m_HasWalk = true; m_WalkFrom = here; return; }
            float d = (here - m_WalkFrom).magnitude;
            if (d < k_WalkStep) return;
            m_Walked += d;
            m_Guesses.Walk(m_WalkFrom, here, ToMap, FloorPlanData.Current);
            m_WalkFrom = here;
            Decide(here, now, "walls");
            if (!Slipped && !m_Rough && m_Walked > k_Believe) m_Guesses.Reset();   // Auto stays until a sticker or a mark
        }

        Vector2 ToMap(Vector2 w) => m_Guide.WorldToMap(new Vector3(w.x, m_Guide.FloorY, w.y));

        void OnJumps(Vector2 here, float now)
        {
            bool fresh = !m_Guesses.Open && !m_Rough;
            bool live = true;
            foreach (var j in m_Judged) if (j.blind > 0f) live = false;
            m_LiveJump = (fresh || m_LiveJump) && live;
            m_HasWalk = false; m_Walked = 0f;
            // Point one was measured in the old coordinates: the pair would give a wrong plan.
            // Tracked jumps of a few meters are HoloLens correcting its drift: point one (taken before) still
            // holds (2026-12-15: dropped four times walking from 1 to 2 on 3F). Only a loss or a big jump drops it.
            bool drop = false;
            foreach (var j in m_Judged) if (j.blind > 0f || j.meters >= 5f) drop = true;
            bool markLost = drop && m_Guide.DropPendingMark();
            Forget();                           // walls and path seen so far are in the old coordinates
            if (m_Mesh != null) m_Mesh.Renew();
            foreach (var j in m_Judged)
            {
                if (j.blind > 0f || j.suspect) m_Rough = true;
                if (j.blind <= 0f && BuildingCalibration.Instance != null) BuildingCalibration.Instance.HeightJumped(j.shift.dy);
                m_Guesses.Add(j, here);
                ContextRecorder.Log("position_jump", "meters", j.meters, "by", "head", "turn", j.shift.yaw, "heightM", j.shift.dy,
                    "blindS", j.blind, "suspect", j.suspect, "guesses", m_Guesses.list.Count, "lead", m_Guesses.Lead, "markLost", markLost);
                Debug.LogWarning(string.Format("PositionGuard: jumped {0:0.0} m, blind {1:0.0} s, {2} guesses, lead {3:0.0}", j.meters, j.blind, m_Guesses.list.Count, m_Guesses.Lead));
            }
            if (BuildingCalibration.Instance == null || !BuildingCalibration.Instance.PoseSet)
            {
                // Only point one existed so far.
                m_Guesses.Reset(); m_Rough = false;
                if (markLost) { m_Guide.ShowCalibrationNote("위치가 튀었어요 → 기준점1부터 다시 찍어 주세요"); Say(now, "위치가 튀어서 첫 번째 지점을 지웠어요. 기준점 1부터 다시 찍어 주세요.", "Tracking jumped. Please mark point one again."); }
                return;
            }
            Decide(here, now, "jump");
        }

        // Draw the plan at the likeliest guess and say how sure that is.
        void Decide(Vector2 here, float now, string by)
        {
            var best = m_Guesses.Best;
            float moved = best.shift.Inverse.At(here);
            bool elsewhere = moved > 0.3f || Mathf.Abs(best.shift.yaw) > 1f;
            if (elsewhere && !m_Guide.MarkPending && (by == "jump" || m_Guesses.Lead >= k_Switch)) { Apply(best.shift); elsewhere = false; }
            best = m_Guesses.Best;
            bool proven = best.alone >= 2 || (best.walls >= 1 && best.anchors) || (best.anchors && m_FitHere >= 0.8f && m_View.agree >= 3 && m_Walked >= 10f)
                          || (best.anchors && m_LiveJump && m_View.agree >= 3);   // tracked jump, three anchors stayed put
            bool sure = !elsewhere && m_Guesses.Lead >= Guesses.Clear && (!m_Rough || proven);
            if (sure && m_Rough) by = best.walls == 0 ? "anchors" : best.anchors ? "anchors+walls" : "wall shape";
            if (m_Guesses.Open) m_SlipMeters = (m_Guesses.list[0].shift.Inverse.Apply(here) - m_Guesses.list[1].shift.Inverse.Apply(here)).magnitude;

            if (!sure)
            {
                if (Slipped) return;
                Slipped = true; Auto = false;
                m_Reminded = 0; m_RemindAt = now + k_RemindEvery;
                Tell(now, true);
                return;
            }
            if (Auto && by != "jump" && moved <= 0.3f) return;   // nothing new
            bool was = Slipped;
            Slipped = false; Auto = true;
            if (m_Rough) { m_Rough = false; m_Guesses.Reset(); Agree(here); moved = Mathf.Max(moved, m_Redrawn); }
            if (!was && by != "jump" && moved <= 0.3f) return;
            ContextRecorder.Log("position_fixed", "by", by, "meters", moved, "walkedM", m_Walked);
            m_Guide.ShowCalibrationNote("위치 자동 보정됨 · 어긋나 보이면 가까운 문 스티커를 봐 주세요");
            if (was) Say(now, "주변 벽을 보고 위치를 다시 맞췄어요. 계속하셔도 돼요.", "Position fixed. You can go on.");
            else Say(now, "위치가 튀어서 자동으로 맞췄어요. 어긋나 보이면 가까운 문 스티커를 봐 주세요.", "Tracking jumped. I put the plan back.");
        }

        void Apply(Shift s)
        {
            var eye = m_Guide.ViewCamera.transform.position;
            m_Redrawn = s.Inverse.At(new Vector2(eye.x, eye.z));
            m_Guide.ShiftWorld(s.yaw, s.t, s.dy);
            m_Guesses.Rebase(s);
            m_HasWalk = false;
            m_Drawn++; m_FitHere = 0f;
        }

        // ---- the building itself: anchors and walls ---------------------------------------------------------

        const float k_LookEvery = 1f;           // s between two looks at the anchors
        const float k_WallsEvery = 1.5f, k_WallsIdle = 30f;     // s between two wall searches, in doubt / else
        const float k_Keep = 60f;               // s walls and path are kept while all is well
        const float k_Drift = 0.5f, k_DriftMax = 3f, k_DriftFor = 3f;   // anchors off by this much for so long: follow them
        const float k_WallCell = 0.2f;

        struct Seen { public Vector2 p; public float angle, area, at; }

        readonly PlaceMemory m_Memory = new PlaceMemory();
        readonly Dictionary<long, Seen> m_Seen = new Dictionary<long, Seen>();
        readonly List<KeyValuePair<float, Vector2>> m_Path = new List<KeyValuePair<float, Vector2>>();
        readonly Dictionary<string, WallMatch> m_Plans = new Dictionary<string, WallMatch>();
        SpatialMeshView m_Mesh;
        ARAnchorManager m_Anchors;
        bool m_Rough;                           // how far the wearer walked unseen is not known: only the building can tell
        float m_Redrawn, m_FitHere, m_NextLook, m_NextWalls, m_DriftSince = -1f, m_CountedAt, m_NextCheck;
        int m_Drawn;                            // redraws so far: a wall search of an older drawing is void
        bool m_AnchorsCounted, m_Searched;
        bool m_LiveJump;                        // the doubt comes only from jumps while HoloLens kept tracking
        Vector2 m_CheckedAt;
        PlaceMemory.View m_View;
        System.Threading.Tasks.Task<WallMatch.Result> m_Search;
        int m_SearchDrawn; Shift m_SearchBase; Vector2 m_SearchHere, m_SearchMap;

        /// <summary>Editor tests: no anchor subsystem and no second thread there.</summary>
        public bool TestMode;

        void Forget()
        {
            m_Seen.Clear(); m_Path.Clear();
            m_Drawn++; m_FitHere = 0f; m_CountedAt = -100f; m_AnchorsCounted = false; m_DriftSince = -1f;
            m_NextWalls = 0f; m_Searched = false;
        }

        /// <summary>Wall pieces around the wearer, just scanned (world x, z; direction of the normal; m²).</summary>
        public void SeeWalls(IList<Vector2> centers, IList<float> angles, IList<float> areas, float now)
        {
            if (m_Jumps.Settling || !m_WasTracked) return;
            for (int i = 0; i < centers.Count; i++)
            {
                long key = ((long)Mathf.FloorToInt(centers[i].x / k_WallCell) << 32) ^ (uint)Mathf.FloorToInt(centers[i].y / k_WallCell);
                m_Seen[key] = new Seen { p = centers[i], angle = angles[i], area = areas[i], at = now };
            }
        }

        void Evidence(Vector3 p, Vector2 here, float now)
        {
            if (m_Guide.MarkPending) return;
            if (m_Path.Count == 0 || (m_Path[m_Path.Count - 1].Value - here).magnitude > 0.5f) m_Path.Add(new KeyValuePair<float, Vector2>(now, here));
            bool doubt = m_Rough || m_Guesses.Open;
            if (!doubt) while (m_Path.Count > 1 && now - m_Path[0].Key > k_Keep) m_Path.RemoveAt(0);

            if (now >= m_NextLook)
            {
                m_NextLook = now + k_LookEvery;
                m_View = m_Memory.Look(here, m_Guide);
                bool together = m_View.agree >= 2 && m_View.agree * 2 > m_View.tracked;
                if (!doubt)
                {
                    if (!together || m_View.meters <= k_Drift) { m_DriftSince = -1f; m_Memory.Keep(); Remember(p); }
                    else if (m_DriftSince < 0f) m_DriftSince = now;
                    else if (now - m_DriftSince >= k_DriftFor)
                    {
                        m_DriftSince = -1f;
                        if (m_View.meters <= k_DriftMax)
                        {
                            // The coordinates crept: the plan goes along with the building.
                            ContextRecorder.Log("position_fixed", "by", "anchors", "meters", m_View.meters, "anchors", m_View.agree, "walkedM", m_Walked);
                            Apply(m_View.shift); Forget(); m_Memory.Keep();
                        }
                        else
                        {
                            m_Walked = 0f; m_Rough = true;
                            m_Guesses.Support(m_View.shift, here, 0f).anchors = true; m_AnchorsCounted = true;
                            m_Guesses.Tidy(here);
                            Check(here);
                            Decide(here, now, "anchors");
                        }
                    }
                }
                else if (together && m_View.moved >= 1f)
                {
                    // Anchors that stayed put say little (they also do when HoloLens is wrong about the place);
                    // anchors that all moved the same way were recognised again.
                    m_Guesses.Support(m_View.shift, here, m_AnchorsCounted ? 0f : 4f).anchors = true;
                    m_AnchorsCounted = true;
                    m_Guesses.Tidy(here);
                    Decide(here, now, "anchors");
                }
                else if (together && m_LiveJump && !m_AnchorsCounted && m_View.meters >= 0.7f && m_Guesses.Near(m_View.shift, here))
                {
                    // The head jumped 1-3 m while HoloLens kept tracking, and the anchors around stayed where they
                    // were: HoloLens corrected its own drift and the plan should not have gone along (2026-12-15, 3F
                    // corridor: the anchors were off by exactly the jump, the sticker later moved the plan back
                    // by the sum of the jumps; going along added up to 12 m). Back the guess they point to.
                    m_Guesses.Support(m_View.shift, here, 4f).anchors = true;
                    m_AnchorsCounted = true;
                    m_Guesses.Tidy(here);
                    Decide(here, now, "anchors");
                }
            }
            Walls(here, now);
            if (m_Rough && now >= m_NextCheck && (here - m_CheckedAt).magnitude > 2f) Check(here);
        }

        void Remember(Vector3 p)
        {
            if (!TestMode)
            {
                if (m_Anchors == null) { m_Anchors = FindObjectOfType<ARAnchorManager>(); if (m_Anchors == null) return; }
                if (m_Anchors.subsystem == null || !m_Anchors.subsystem.running) return;
            }
            m_Memory.Walk(new Vector3(p.x, m_Guide.FloorY, p.z), m_Guide, Auto, go =>
            {
                if (TestMode) return null;
                try { return go.AddComponent<ARAnchor>(); }
                catch (Exception e) { Debug.LogWarning("PositionGuard: no anchor: " + e.Message); return null; }
            });
        }

        // The place is settled: anchors that say otherwise were left in the wrong spot.
        void Agree(Vector2 here)
        {
            var v = m_Memory.Look(here, m_Guide);
            if (v.agree >= 1 && v.meters > k_Drift) m_Memory.Clear(); else { m_Memory.Settle(true); m_Memory.Keep(); }
        }

        void Walls(Vector2 here, float now)
        {
            if (m_Search != null)
            {
                if (!m_Search.IsCompleted) return;
                var done = m_Search; m_Search = null;
                if (done.IsFaulted) { Debug.LogWarning("PositionGuard: wall search: " + done.Exception); return; }
                if (m_SearchDrawn == m_Drawn) OnWalls(done.Result, here, now);
                return;
            }
            if (now < m_NextWalls || (m_Searched && (here - m_SearchHere).magnitude < 0.5f)) return;     // standing still shows nothing new
            bool doubt = m_Rough || m_Guesses.Open;
            m_NextWalls = now + (doubt ? k_WallsEvery : k_WallsIdle);
            if (!doubt)
            {
                var old = new List<long>();
                foreach (var kv in m_Seen) if (now - kv.Value.at > k_Keep) old.Add(kv.Key);
                foreach (var k in old) m_Seen.Remove(k);
            }
            if (m_Seen.Count < 15) return;
            m_Searched = true;

            // Everything into plan meters, as the likeliest guess has it.
            m_SearchBase = m_Guesses.Best.shift; m_SearchHere = here; m_SearchDrawn = m_Drawn;
            var back = m_SearchBase.Inverse; float ppm = FloorPlanData.MapPixelsPerMeter;
            var pieces = new List<WallMatch.Piece>();
            int every = Mathf.Max(1, m_Seen.Count / 400), i = 0;
            foreach (var s in m_Seen.Values)
            {
                if (i++ % every != 0) continue;
                var a = ToMap(back.Apply(s.p)); var b = ToMap(back.Apply(s.p + new Vector2(Mathf.Cos(s.angle), Mathf.Sin(s.angle))));
                pieces.Add(new WallMatch.Piece { p = a / ppm, angle = Mathf.Atan2(b.y - a.y, b.x - a.x), weight = s.area });
            }
            var path = new List<Vector2>();
            foreach (var q in m_Path) path.Add(ToMap(back.Apply(q.Value)) / ppm);
            m_SearchMap = ToMap(back.Apply(here)); path.Add(m_SearchMap / ppm);
            var plan = FloorPlanData.Current;
            m_Plans.TryGetValue(plan.Name, out var match);
            Func<WallMatch.Result> work = () =>
            {
                var mm = match ?? new WallMatch(plan, ppm);
                lock (m_Plans) m_Plans[plan.Name] = mm;
                return mm.Search(pieces, path, 15f);
            };
            m_Search = TestMode ? System.Threading.Tasks.Task.FromResult(work()) : System.Threading.Tasks.Task.Run(work);
        }

        void OnWalls(WallMatch.Result r, Vector2 here, float now)
        {
            m_Found = r;
            m_FitHere = r.DrawnShare;
            if (!m_Rough && !m_Guesses.Open) { Check(here); return; }     // all is well: only written down, to learn how good this is
            if (!r.Unique || m_Walked - m_CountedAt < 4f) return;
            m_CountedAt = m_Walked;
            // The plan spot the walls fit, as a shift: that spot comes to be where the wearer was.
            var spot = m_Guide.MapToWorld(m_SearchMap + r.off * FloorPlanData.MapPixelsPerMeter, 0f);
            var shift = new Shift { yaw = m_SearchBase.yaw, dy = m_SearchBase.dy, t = m_SearchHere - Shift.Turn(new Vector2(spot.x, spot.z), m_SearchBase.yaw) };
            var g = m_Guesses.Support(shift, here, r.Alone ? 2f : 0.5f);
            g.walls++;
            if (r.Alone) g.alone++;
            m_Guesses.Tidy(here);
            Check(here);
            Decide(here, now, "wall shape");
        }

        WallMatch.Result m_Found;

        // What the anchors and the walls say, for the records.
        void Check(Vector2 here)
        {
            m_NextCheck = Time.realtimeSinceStartup + 5f; m_CheckedAt = here;
            if (TestMode) m_NextCheck = float.MaxValue;
            ContextRecorder.Log("position_check", "spots", m_Memory.spots.Count, "tracked", m_View.tracked, "agree", m_View.agree,
                "anchorOffM", m_View.meters, "anchorMovedM", m_View.moved, "pieces", m_Found.pieces, "fit", m_Found.best, "next", m_Found.next,
                "drawnFit", m_Found.drawn, "wallOffM", m_Found.off.magnitude, "offX", m_Found.off.x, "offY", m_Found.off.y,
                "guesses", m_Guesses.list.Count, "lead", m_Guesses.Lead, "walkedM", m_Walked);
        }

        /// <summary>
        /// A door sticker was seen at this spot (world). While the position is in doubt it settles where the
        /// plan belongs. True: it was used (or the position is too unsure to register the door it belongs to).
        /// </summary>
        public bool OnSticker(Vector3 spot)
        {
            if (m_Guide == null) return false;
            if (!Slipped && !Auto) { Nudge(spot); return false; }
            if (m_Jumps.Settling || m_Guide.MarkPending || m_Guide.FloorOffset != 0 || DoorTagScanner.Instance == null) return Slipped;
            float ppm = FloorPlanData.MapPixelsPerMeter;
            var at = new Vector2(spot.x, spot.z);
            Guesses.Guess pick = null; DoorTagScanner.Door door = null; float pickScore = float.MaxValue;
            foreach (var g in m_Guesses.list)
            {
                var m = ToMap(g.shift.Inverse.Apply(at));
                foreach (var d in DoorTagScanner.Instance.DoorsOn(FloorPlanData.Current.Name))
                {
                    if (!d.tagged || !d.Known) continue;
                    float off = Vector2.Distance(m, new Vector2(d.x, d.y)) / ppm;
                    if (off > k_DoorMeters) continue;
                    float score = g.cost + off;
                    if (score < pickScore) { pickScore = score; pick = g; door = d; }
                }
            }
            if (pick == null)
            {
                if (Slipped) m_Guide.ShowHeard("어느 문인지 아직 몰라요 · 조금 더 걷거나 기준점1부터 다시");
                return Slipped;
            }
            var here = new Vector2(m_Guide.ViewCamera.transform.position.x, m_Guide.ViewCamera.transform.position.z);
            float moved = pick.shift.Inverse.At(here);
            if (moved > 0.3f) m_Guide.ShiftWorld(pick.shift.yaw, pick.shift.t, pick.shift.dy);
            // The rest of the way: the door's known spot onto the sticker (a few tenths of a meter is measuring noise).
            var known = m_Guide.MapToWorld(new Vector2(door.x, door.y), 0f);
            var rest = at - new Vector2(known.x, known.z);
            if (rest.magnitude > 0.4f) { m_Guide.ShiftWorld(0f, rest, 0f); moved = Mathf.Max(moved, rest.magnitude); }
            ContextRecorder.Log("position_fixed", "by", "sticker", "door", door.name, "doorId", door.uid, "meters", moved, "offM", rest.magnitude);
            Slipped = Auto = m_Rough = false; m_SlipMeters = 0f;
            m_Guesses.Reset(); Forget(); Agree(here);
            m_HasWalk = false; m_Say = null;
            m_Guide.ShowCalibrationNote("");
            m_Guide.ShowHeard(door.name + " 스티커로 위치를 맞췄어요");
            Say(Time.realtimeSinceStartup, door.name + " 스티커로 위치를 확인했어요. 계속하셔도 돼요.", "Position confirmed by the door sticker.");
            return true;
        }

        /// <summary>
        /// All is well, and a sticker of a known door is in sight: put the door's spot on the sticker anyway
        /// (the anchors are tied to HoloLens' map, which drifts and mixes up 3F and 4F; a sticker is fixed to
        /// the building). The anchors left so far are dropped when they disagree (Agree): new ones follow.
        /// </summary>
        void Nudge(Vector3 spot)
        {
            if (m_Jumps.Settling || m_Guide.MarkPending || m_Guide.FloorOffset != 0 || DoorTagScanner.Instance == null) return;
            float ppm = FloorPlanData.MapPixelsPerMeter;
            var at = new Vector2(spot.x, spot.z);
            var m = ToMap(at);
            DoorTagScanner.Door door = null; float best = k_DoorMeters;
            foreach (var d in DoorTagScanner.Instance.DoorsOn(FloorPlanData.Current.Name))
            {
                if (!d.tagged || !d.Known) continue;
                float off = Vector2.Distance(m, new Vector2(d.x, d.y)) / ppm;
                if (off < best) { best = off; door = d; }
            }
            if (door == null) return;
            var known = m_Guide.MapToWorld(new Vector2(door.x, door.y), 0f);
            var rest = at - new Vector2(known.x, known.z);
            if (rest.magnitude <= 0.4f) return;   // measuring noise
            m_Guide.ShiftWorld(0f, rest, 0f);
            var here = new Vector2(m_Guide.ViewCamera.transform.position.x, m_Guide.ViewCamera.transform.position.z);
            Forget(); Agree(here);
            ContextRecorder.Log("position_fixed", "by", "sticker", "door", door.name, "doorId", door.uid, "meters", rest.magnitude, "offM", rest.magnitude, "always", true);
            m_Guide.ShowHeard(string.Format("{0} 스티커로 {1:0.0} m 맞춤", door.name, rest.magnitude));
        }

        // A plate sits beside its door, and its spot is only a guess from its size in the picture (no depth):
        // a door this far off or less is left alone. Rooms are several meters apart, so the wrong room still gets fixed.
        const float k_PlateFix = 2f;

        /// <summary>
        /// The PC read a room plate (number, e.g. "305") at about this spot (world). The door named after it
        /// (one the wearer set up, with a measured spot) goes onto it when it is more than k_PlateFix away:
        /// the plate says which door it is, unlike a sticker (nearest door). True: the position was moved.
        /// </summary>
        public bool OnPlate(string number, Vector3 spot)
        {
            if (m_Guide == null || string.IsNullOrEmpty(number) || DoorTagScanner.Instance == null) return false;
            if (m_Jumps.Settling || m_Guide.MarkPending || m_Guide.FloorOffset != 0) return false;
            var floor = FloorPlanData.Current.Name;
            DoorTagScanner.Door door = null;
            foreach (var d in DoorTagScanner.Instance.DoorsOn(floor))
                if (d.Known && PlateOf(d.name) == number) { door = d; break; }
            if (door == null)
            {
                ContextRecorder.Log("plate_unknown", "number", number, "floor", floor);
                return false;
            }
            var at = new Vector2(spot.x, spot.z);
            var known = m_Guide.MapToWorld(new Vector2(door.x, door.y), 0f);
            var rest = at - new Vector2(known.x, known.z);
            ContextRecorder.Log("plate_seen", "number", number, "door", door.name, "offM", rest.magnitude);
            if (rest.magnitude <= k_PlateFix) return false;
            m_Guide.ShiftWorld(0f, rest, 0f);
            var here = new Vector2(m_Guide.ViewCamera.transform.position.x, m_Guide.ViewCamera.transform.position.z);
            ContextRecorder.Log("position_fixed", "by", "plate", "door", door.name, "doorId", door.uid, "meters", rest.magnitude, "offM", rest.magnitude);
            Slipped = Auto = m_Rough = false; m_SlipMeters = 0f;
            m_Guesses.Reset(); Forget(); Agree(here);
            m_HasWalk = false; m_Say = null;
            m_Guide.ShowCalibrationNote("");
            m_Guide.ShowHeard(string.Format("{0} 번호판으로 {1:0.0} m 맞춤", door.name, rest.magnitude));
            Say(Time.realtimeSinceStartup, door.name + " 번호판으로 위치를 맞췄어요.", "Position set by the room plate.");
            return true;
        }

        // "305호 문" / "305호" / "305" -> "305" (first three-digit number in the name), else "".
        static string PlateOf(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            var m = System.Text.RegularExpressions.Regex.Match(name, @"(?<!\d)([1-9]\d{2})(?!\d)");
            return m.Success ? m.Groups[1].Value : "";
        }

        // ---- telling the wearer -------------------------------------------------------------------------

        // Under this much doubt the wearer is not told (the walls / anchors / stickers still settle it
        // quietly): a 1 m note stayed on screen through a whole demo recording (2026-12-15 23:02).
        const float k_QuietSlip = 2f;

        void Tell(float now, bool first)
        {
            if (m_SlipMeters < k_QuietSlip) return;
            var plan = FloorPlanData.Current;
            m_Guide.ShowCalibrationNote(string.Format("위치 확인 필요 (약 {0:0} m 차이) → 가까운 문 스티커를 보거나 {1}에서 기준점1부터", Mathf.Max(1f, m_SlipMeters), plan.MarkANote));
            if (first)
                Say(now, "위치가 튀어서 확인이 필요해요. 가까운 문 스티커를 바라봐 주세요. 그냥 걸으셔도 주변 벽을 보고 맞춰 볼게요.",
                    "The position jumped. Please look at a door sticker, or keep walking.");
            else
                Say(now, string.Format("아직 위치가 확실하지 않아요. 문 스티커를 바라보거나, {0}에서 기준점 1부터 찍어 주세요.", plan.MarkANote),
                    "Still not sure where we are. Look at a door sticker or calibrate again.");
        }

        // Tracking was gone for a while but nothing jumped.
        void Doubt(float now)
        {
            m_Guide.ShowHeard("위치를 잠시 놓쳤어요 · 도면이 어긋나 보이면 기준점1부터 다시");
            Say(now, "위치를 잠시 놓쳤다가 다시 찾았어요. 도면이 어긋나 보이면 기준점 1부터 다시 찍어 주세요.",
                "Tracking was lost for a while. If the plan looks off, calibrate again.");
        }

        // Taking the glasses off covers the cameras and makes the position jump too. Speak only once they have
        // been moving like a worn pair for a moment after the jump; lying on a table they stay quiet.
        const float k_SayAfter = 1.5f, k_WornPath = 0.02f;
        string m_Say, m_SayEn;
        float m_SayAt, m_Moved, m_MovedAt;
        Vector3 m_WornLast;
        bool m_IsWorn = true;

        void Say(float now, string ko, string en) { m_Say = ko; m_SayEn = en; m_SayAt = now + k_SayAfter; }

        void Worn(Vector3 p, float now)
        {
            float d = (p - m_WornLast).magnitude;
            m_WornLast = p;
            if (d < 0.5f) m_Moved += d;
            if (now - m_MovedAt < 1.5f) return;
            m_IsWorn = m_Moved > k_WornPath && Present();
            m_Moved = 0f; m_MovedAt = now;
        }

        void Speak(float now)
        {
            if (Slipped && m_IsWorn && m_Say == null && now >= m_RemindAt && m_Reminded < k_Reminders && !m_Guide.MarkPending)
            {
                m_Reminded++;
                m_RemindAt = now + k_RemindEvery;
                Tell(now, false);
            }
            if (m_Say == null || now < m_SayAt || !m_IsWorn) return;
            if (VoiceFeedback.Instance != null) VoiceFeedback.Instance.Say(m_Say, m_SayEn);
            m_Say = null;
        }

        static bool Present()
        {
            var head = InputDevices.GetDeviceAtXRNode(XRNode.Head);
            return !head.isValid || !head.TryGetFeatureValue(CommonUsages.userPresence, out bool here) || here;
        }

        // ---- tracking -----------------------------------------------------------------------------------

        string m_Why = "";

        bool Tracked(float now)
        {
            bool tracked = true;
            string why = "";
            var head = InputDevices.GetDeviceAtXRNode(XRNode.CenterEye);
            if (!head.isValid) head = InputDevices.GetDeviceAtXRNode(XRNode.Head);
            if (head.isValid && head.TryGetFeatureValue(CommonUsages.trackingState, out InputTrackingState state))
            {
                bool position = (state & InputTrackingState.Position) != 0;
                if (position) m_SeenTracked = true;
                // A runtime that never reports the flag must not switch the guard off.
                if (m_SeenTracked && !position) { tracked = false; why = "no position"; }
            }
            // Lost tracking can also show up as a head exactly at the origin.
            if (head.isValid && m_Guide.ViewCamera.transform.localPosition == Vector3.zero) { tracked = false; why = "origin"; }
            if (!Located(now)) { tracked = false; why = m_Located; }
            if (tracked != m_WasTracked)
            {
                m_WasTracked = tracked;
                if (!tracked) { m_Why = why; ContextRecorder.Log("tracking_lost", "why", why); }
                else { m_TrackedSince = Time.unscaledTime; ContextRecorder.Log("tracking_back", "after", m_Why); }
            }
            return tracked;
        }

        // What Windows itself says: OpenXR kept reporting a position while the cameras were covered (2026-12-11).
        string m_Located = "";
#if ENABLE_WINMD_SUPPORT
        Windows.Perception.Spatial.SpatialLocator m_Locator;
        bool m_LocatorTried, m_WasLocated, m_LocatedOk = true;
        float m_NextLocate;
        bool Located(float now)
        {
            if (now < m_NextLocate) return m_LocatedOk;
            m_NextLocate = now + 0.1f;
            try
            {
                if (!m_LocatorTried) { m_LocatorTried = true; m_Locator = Windows.Perception.Spatial.SpatialLocator.GetDefault(); }
                if (m_Locator == null) return m_LocatedOk = true;
                var l = m_Locator.Locatability;
                m_Located = l.ToString();
                bool active = l == Windows.Perception.Spatial.SpatialLocatability.PositionalTrackingActive;
                if (active) m_WasLocated = m_Jumps.TrustReports = true;
                m_LocatedOk = active || !m_WasLocated;
            }
            catch (Exception e) { m_Locator = null; m_LocatedOk = true; Debug.LogWarning("PositionGuard: no locator: " + e.Message); }
            return m_LocatedOk;
        }
#else
        bool Located(float now) => true;
#endif
    }
}
