using System.Collections.Generic;
using UnityEngine;

namespace FlyingDragon
{
    /// <summary>
    /// "보정 걷기": at the start of a session, walk the floors in a set order and mark each floor's two
    /// reference spots ("mark one" / "mark two") with the app telling where to stand next.
    ///
    /// Anchors marked in earlier sessions sit in HoloLens' map of that time: when the map changed or mixed up
    /// 3F and 4F they came back metres off and took minutes to be found (2026-12-15). Marked again in one go
    /// all anchors sit in the same map, and the test after that had no position jump at all.
    ///
    /// Order: the floor the wearer stands on first, then the others in k_Floors. Each "mark two" replaces that
    /// floor's saved points (BuildingCalibration.OnCalibrated); the distance walked between the two spots is
    /// checked against the plan, and a floor that is far off is asked again.
    /// </summary>
    public class CalibrationWalk : MonoBehaviour
    {
        public static CalibrationWalk Instance { get; private set; }

        static readonly string[] k_Floors = { "3F", "4F" };
        const float k_Good = 0.6f;      // m off between the two spots: fine
        const float k_Redo = 1.5f;      // m off: mark this floor again

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureInScene()
        {
            if (FindObjectOfType<CalibrationWalk>() == null && FindObjectOfType<FloorGuide>() != null)
                new GameObject("CalibrationWalk").AddComponent<CalibrationWalk>();
        }

        struct Result { public string floor; public float walked, plan; }

        FloorGuide m_Guide;
        PlanMapView m_Map;
        readonly List<string> m_Order = new List<string>();
        readonly List<Result> m_Results = new List<Result>();
        int m_Floor = -1;               // index into m_Order; -1 = not walking
        int m_Mark;                     // 1: waiting for mark one, 2: for mark two
        string m_Note = "";
        string m_SayKo, m_SayEn;
        float m_SayAt = -1f;

        public bool Active => m_Floor >= 0;

        /// <summary>Menu label: what to press / where the walk is.</summary>
        public string Label => !Active ? "▶ 보정 걷기\n(3F→4F 순서)"
            : string.Format("보정 걷기 {0}/{1}\n(누르면 그만)", m_Floor * 2 + m_Mark, m_Order.Count * 2);

        void Awake() { Instance = this; }
        void OnDestroy() { if (Instance == this) Instance = null; }

        void Start()
        {
            m_Guide = FindObjectOfType<FloorGuide>();
            m_Map = FindObjectOfType<PlanMapView>();
            if (m_Guide == null) return;
            m_Guide.MarkRecorded += OnMark;
            m_Guide.Calibrated += OnCalibrated;
        }

        public void Toggle() { if (Active) Stop(false); else Begin(); }

        public void Begin()
        {
            if (m_Guide == null) return;
            m_Order.Clear(); m_Results.Clear();
            var here = FloorPlanData.FindLevel(m_Guide.PhysicalLevel);
            if (here != null && System.Array.IndexOf(k_Floors, here.Name) >= 0) m_Order.Add(here.Name);
            foreach (var f in k_Floors) if (!m_Order.Contains(f) && FloorPlanData.Find(f) != null) m_Order.Add(f);
            m_Guide.StopGuide();
            m_Guide.ExitGuide = false;
            ContextRecorder.Log("calib_walk_start", "order", string.Join(">", m_Order.ToArray()));
            m_Floor = 0;
            Next(1, true);
        }

        void Stop(bool done)
        {
            if (!Active) return;
            m_Floor = -1;
            m_Guide.ShowCalibrationNote("");
            if (m_Map != null) m_Map.ViewFloor = null;
            if (done)
            {
                var lines = new List<string>();
                foreach (var r in m_Results) lines.Add(string.Format("{0} {1:0.0} m (도면 {2:0.0} m)", r.floor, r.walked, r.plan));
                m_Guide.ShowCalibrationNote("보정 걷기 끝 · " + string.Join(" · ", lines.ToArray()));
                Say("보정 걷기를 마쳤어요. 이제 층마다 오늘 찍은 기준점으로 도면을 놓아요.", "Calibration walk done.", 3.5f);
                ContextRecorder.Log("calib_walk_done", "floors", m_Results.Count);
            }
            else
            {
                Say("보정 걷기를 그만뒀어요.", "Calibration walk stopped.", 0f);
                ContextRecorder.Log("calib_walk_stop", "results", m_Results.Count);
            }
        }

        FloorPlan StepPlan => Active ? FloorPlanData.Find(m_Order[m_Floor]) : null;

        // Show and say where to stand for the next mark.
        void Next(int mark, bool speak, float delay = 0f, string before = "")
        {
            m_Mark = mark;
            var plan = StepPlan;
            if (plan == null) { Stop(false); return; }
            string spot = mark == 1 ? plan.MarkANote : plan.MarkBNote;
            string btn = mark == 1 ? "① 기준점1" : "② 기준점2";
            m_Note = string.Format("보정 걷기 {0}/{1} · {2} {3}에 서서 [{4}]", m_Floor * 2 + mark, m_Order.Count * 2, plan.Name, spot, btn);
            if (m_Map != null) { m_Map.ViewFloor = plan.Name; m_Map.MapVisible = true; }
            if (!speak) return;
            bool there = OnFloor(plan);
            string ko = before + (there
                ? string.Format("{0} {1}에 서서 {2}을 눌러 주세요.", plan.Name, spot, btn)
                : string.Format("계단으로 {0}에 가서 {1}에 서 주세요. 도착하면 {2}을 눌러 주세요.", plan.Name, spot, btn));
            Say(ko, "Stand at the marked spot on " + plan.Name + " and press mark " + mark + ".", delay);
        }

        bool OnFloor(FloorPlan plan) => m_Guide.PhysicalLevel == plan.Level && FloorPlanData.Current == plan;

        void OnMark(int which, Vector3 world)
        {
            if (!Active || which != 1) return;
            var plan = StepPlan;
            if (plan != null && FloorPlanData.Current != plan)
            {
                // Marked on another floor: that would place the wrong floor's plan.
                Say(string.Format("지금 {0}로 되어 있어요. {1}로 가서 다시 찍어 주세요. 층 버튼이 {1}인지도 봐 주세요.", FloorPlanData.Current.Name, plan.Name),
                    "Wrong floor.", 0f);
                return;
            }
            Next(2, false);   // FloorGuide says where to go for mark two itself
        }

        void OnCalibrated(FloorPlan plan, Vector3 a, Vector3 b, float ppm, float eye)
        {
            if (!Active) return;
            var step = StepPlan;
            float walked = Vector2.Distance(new Vector2(a.x, a.z), new Vector2(b.x, b.z));
            float planM = Vector2.Distance(plan.MarkA, plan.MarkB) / plan.PixelsPerMeter;
            float off = Mathf.Abs(walked - planM);
            ContextRecorder.Log("calib_walk_floor", "floor", plan.Name, "walkedM", walked, "planM", planM, "offM", off);
            if (step == null || plan != step)
            {
                Say(string.Format("{0}을 찍었어요. 보정 걷기는 {1} 차례예요.", plan.Name, step != null ? step.Name : "-"), "Marked another floor.", 3.5f);
                return;
            }
            if (off > k_Redo)
            {
                Next(1, true, 3.5f, string.Format("{0} 두 점 사이가 도면보다 {1:0.0} 미터 달라요. 다시 찍을게요. ", plan.Name, off));
                return;
            }
            m_Results.Add(new Result { floor = plan.Name, walked = walked, plan = planM });
            string verdict = off <= k_Good ? "정상" : "조금 차이 남";
            m_Guide.ShowHeard(string.Format("{0} 보정 {1:0.0} m (도면 {2:0.0} m) · {3}", plan.Name, walked, planM, verdict));
            m_Floor++;
            if (m_Floor >= m_Order.Count) { m_Floor = m_Order.Count - 1; Stop(true); return; }
            Next(1, true, 3.5f, string.Format("{0} 끝, {1}. ", plan.Name, verdict));
        }

        void Say(string ko, string en, float delay)
        {
            m_SayKo = ko; m_SayEn = en; m_SayAt = Time.time + delay;
        }

        void Update()
        {
            if (m_SayAt >= 0f && Time.time >= m_SayAt)
            {
                m_SayAt = -1f;
                if (VoiceFeedback.Instance != null) VoiceFeedback.Instance.Say(m_SayKo, m_SayEn);
            }
            if (!Active || m_Guide == null) return;
            // Keep the step on the panel (other notes may replace it), and say so when the floor is reached.
            var plan = StepPlan;
            string note = m_Note + (plan != null && !OnFloor(plan) ? string.Format(" · 지금 {0} → {1}로 이동", FloorPlanData.Current.Name, plan.Name) : "");
            if (m_Guide.CalibrationNote != note) m_Guide.ShowCalibrationNote(note);
            bool there = plan != null && OnFloor(plan);
            if (there && !m_WasThere && m_Mark == 1 && m_SayAt < 0f)
                Say(string.Format("{0}예요. {1}에 서서 ① 기준점1을 눌러 주세요.", plan.Name, plan.MarkANote), "You are on " + plan.Name + ".", 0.5f);
            m_WasThere = there;
        }

        bool m_WasThere = true;
    }
}
