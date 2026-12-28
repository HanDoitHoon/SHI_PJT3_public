using System.Collections.Generic;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.XR;

namespace FlyingDragon
{
    /// <summary>
    /// HoloLens 2 evacuation guide. Draws the 4F floor plan into the room at real scale (walls as
    /// semi-transparent dashed lines, room names, exits), lays animated arrows on the floor along the
    /// evacuation route to the nearest exit, and keeps a small panel in view (current room, distance
    /// to the exit, which way to turn).
    ///
    /// HoloLens does the tracking, gravity and floor height; this only needs the map <-> room
    /// relation: where the wearer stands on the map and which way they face when it is anchored.
    /// Editor/keyboard controls (hand menu / voice / QR come later):
    ///   C = re-anchor here (start position)   Left/Right = rotate plan   Up/Down = move plan
    ///   [ ] = map scale   PageUp/PageDown = show plan one floor up/down   P = plan on/off
    ///   R = snap plan rotation to the room's walls (spatial mesh)   M = spatial mesh on/off
    /// </summary>
    public class FloorGuide : MonoBehaviour
    {
        [SerializeField] Camera m_Camera;

        [Header("Calibration")]
        [Tooltip("Where the wearer stands on the map (pixels of Floor4EvacuationMap.png) when the plan is anchored.")]
        [SerializeField] Vector2 m_StartMapPosition = new Vector2(160f, 650f);
        [Tooltip("Direction the wearer faces on the map then, degrees clockwise from map up (90 = east).")]
        [SerializeField] float m_StartMapHeading = 90f;
        [Tooltip("Map pixels per real meter.")]
        [SerializeField] float m_PixelsPerMeter = 20f;
        [Tooltip("Eye height above the floor, used only when the tracking origin is not the floor.")]
        [SerializeField] float m_EyeHeight = 1.6f;

        [Header("Plan")]
        [SerializeField] string m_FloorName = "4F";
        [SerializeField] float m_WallHeight = 2.6f;
        [SerializeField] float m_FloorSpacing = 3.6f;
        [Tooltip("0 = draw the plan on this floor; 1 = one floor up (e.g. checking 4F from 3F).")]
        [SerializeField] int m_FloorOffset;

        [Header("Look (HoloLens: black is transparent, keep colors bright)")]
        [SerializeField] Color m_WallColor = new Color(0.45f, 0.85f, 1f, 0.6f);
        [SerializeField] Color m_LabelColor = new Color(1f, 1f, 1f, 0.9f);
        [SerializeField] Color m_ArrowColor = new Color(0.2f, 1f, 0.45f, 0.9f);
        [SerializeField] Color m_ExitColor = new Color(0.15f, 1f, 0.35f, 1f);
        [SerializeField] float m_DashesPerMeter = 4f;
        [SerializeField] float m_LineWidth = 0.02f;
        [SerializeField] float m_ArrowSpacing = 0.8f;
        [SerializeField] float m_ArrowSize = 0.4f;
        [SerializeField] float m_ArrowSpeed = 0.8f;
        [SerializeField] float m_ArrowRange = 25f;

        [Header("Guide panel")]
        [SerializeField] float m_PanelDistance = 1.3f;
        [SerializeField] float m_PanelDrop = 0.28f;
        [SerializeField] float m_PanelFollow = 4f;

        // map <-> world
        bool m_Anchored;
        Vector3 m_AnchorWorld;   // floor point under the wearer when anchored
        float m_AnchorYaw;       // wearer yaw then (deg)
        Vector2 m_MapOrigin;     // map pixel of m_AnchorWorld
        float m_MapHeading;      // map heading matching m_AnchorYaw
        float m_FloorY;
        int m_Version, m_BuiltVersion = -1;
        float m_AnchorDelay = 1f;

        // view
        Transform m_Root;
        readonly List<Transform> m_Billboards = new List<Transform>();
        readonly List<Transform> m_ArrowPool = new List<Transform>();
        readonly List<Vector3> m_Path = new List<Vector3>();
        readonly List<float> m_PathCum = new List<float>();
        Material m_DashMat, m_SolidMat, m_ArrowMat;
        Font m_Font;
        bool m_Visible = true;
        float m_NextRoute;

        // guide panel
        Transform m_Panel, m_PanelArrow;
        TextMesh m_PanelText;
        string m_RoomLine = "", m_ExitLine = "";

        // ---- simple / detailed view ------------------------------------------------------------------
        // The full view (wall posts and tops up to the ceiling, bilingual labels at eye height, every
        // status line on the panel) covered too much of HoloLens' small view and was confusing. The
        // simple view (default) draws walls on the floor only, puts short room names above head height
        // and fades them out when far or very near, and keeps the panel to two lines.
        const string k_DetailKey = "FloorGuide.Detail";
        bool m_Detail;
        bool m_DetailLoaded;

        struct Fading { public TextMesh text; public Color color; public float near, far; }
        readonly List<Fading> m_Fading = new List<Fading>();

        /// <summary>Full view (true) or simple view (false, default). Remembered between runs.</summary>
        public bool DetailView
        {
            get { LoadDetail(); return m_Detail; }
            set
            {
                LoadDetail();
                if (m_Detail == value) return;
                m_Detail = value;
                PlayerPrefs.SetInt(k_DetailKey, value ? 1 : 0);
                m_Version++;
            }
        }

        void LoadDetail()
        {
            if (m_DetailLoaded) return;
            m_DetailLoaded = true;
            m_Detail = PlayerPrefs.GetInt(k_DetailKey, 0) == 1;
        }

        const float k_SimplePanelDrop = 0.32f;   // a little lower than before, under the line of sight
        const float k_SimpleArrowRange = 12f;
        float m_TurnAngle;

        public Vector2 CurrentMapPosition => m_Anchored ? WorldToMap(m_Camera.transform.position) : m_StartMapPosition;
        public float CurrentMapHeading => m_Anchored ? Yaw(m_Camera.transform) + m_MapHeading - m_AnchorYaw : m_StartMapHeading;

        void Start()
        {
            if (m_Camera == null) m_Camera = Camera.main;
            ApplyFloorPlan(m_FloorName);
            CalibrationNote = string.Format("위치 맞추기: {0}에서 \"mark one\"", FloorPlanData.Current.MarkANote);
            m_DashMat = new Material(Shader.Find("Sprites/Default")) { mainTexture = MakeDashTexture() };
            m_SolidMat = new Material(Shader.Find("Sprites/Default"));
            m_ArrowMat = new Material(Shader.Find("Sprites/Default")) { mainTexture = MakeChevronTexture(64) };
            // Malgun Gothic covers Hangul on Windows; every label also has an English line in case
            // the device lacks a Korean font.
            m_Font = Font.CreateDynamicFontFromOSFont(new[] { "Malgun Gothic", "맑은 고딕", "Segoe UI", "Arial" }, 64);
            CreatePanel();
        }

        // ---- calibration --------------------------------------------------------------------------

        static float Yaw(Transform t)
        {
            var f = t.forward;
            return Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg;
        }

        // ---- spatial sensing (SpatialMeshView) --------------------------------------------------------

        bool m_HasMeasuredFloor;
        float m_MeasuredFloorY;
        bool m_WallAlignPending = true;   // snap to the room's walls once after each anchoring

        /// <summary>One-line status from the spatial mesh (shown on the panel).</summary>
        public string SensingNote { get; set; } = "";

        // ---- task guidance (InspectionChecklist) ----------------------------------------------------

        /// <summary>
        /// While set, the panel guides to this point instead of the exit: the panel arrow points at it,
        /// the floor arrows to the exit are hidden and TaskNote replaces the exit line.
        /// </summary>
        public Vector3? TaskTarget { get; set; }

        // ---- route guidance to a chosen room / door (touch menu "길 안내") ----------------------------
        Vector2 m_GuideMap;
        string m_GuideFloor;
        const float k_GuideArrive = 1.5f;   // m: closer than this = arrived

        /// <summary>Name of the room / door being guided to ("" = none).</summary>
        public string GuideName { get; private set; } = "";
        /// <summary>Guiding now: a target is set (on this floor, or on another one: then via the stairs).</summary>
        public bool Guiding => !string.IsNullOrEmpty(GuideName);
        /// <summary>Floor of the target being guided to.</summary>
        public string GuideFloor => m_GuideFloor;
        /// <summary>The target is on another floor: the route goes to the stairs first.</summary>
        public bool GuideOtherFloor => Guiding && m_GuideFloor != FloorPlanData.Current.Name;
        string m_StairSaid;                 // "floor|stair" already announced at the stairs
        bool m_GuideWasHere;                // the wearer was on the target's floor at the last route update

        bool m_ExitGuide;
        float m_GuideNearSince = -1f;

        /// <summary>The guidance route on the 2D plan (map px, starts at the wearer's plan spot); empty when off.</summary>
        public readonly List<Vector2> RouteMap = new List<Vector2>();

        /// <summary>Evacuation route to the nearest exit: shown only after the wearer asks (menu button).</summary>
        public bool ExitGuide
        {
            get => m_ExitGuide;
            set
            {
                if (m_ExitGuide == value) return;
                if (value) StopGuide();
                m_ExitGuide = value;
                m_NextRoute = 0f;
                ContextRecorder.Log(value ? "exit_guide_on" : "exit_guide_off", "floor", FloorPlanData.Current.Name);
            }
        }

        /// <summary>
        /// The mapped door of the room the wearer stands in (map px), or null: a found door inside that room's
        /// area grown by 1.2 m (doors sit on the wall), the one nearest the wearer.
        /// </summary>
        Vector2? RoomDoor(Vector2 here)
        {
            var plan = FloorPlanData.Current;
            int room = plan.RoomAt(here);
            if (room < 0 || DoorTagScanner.Instance == null) return null;
            var a = plan.Rooms[room].Area;
            float m = 1.2f * m_PixelsPerMeter;
            var grown = Rect.MinMaxRect(a.xMin - m, a.yMin - m, a.xMax + m, a.yMax + m);
            Vector2? best = null; float bd = float.MaxValue;
            foreach (var d in DoorTagScanner.Instance.DoorsOn(plan.Name))
            {
                if (!d.Known) continue;
                var p = new Vector2(d.x, d.y);
                if (!grown.Contains(p)) continue;
                float dist = (p - here).sqrMagnitude;
                if (dist < bd) { bd = dist; best = p; }
            }
            return best;
        }

        /// <summary>True when the wearer faces a world point (within the angle) or stands right at it.</summary>
        public bool Facing(Vector3 world, float maxAngle = 75f)
        {
            var cam = m_Camera.transform;
            var to = Vector3.ProjectOnPlane(world - cam.position, Vector3.up);
            if (to.magnitude < 0.6f) return true;
            var fwd = Vector3.ProjectOnPlane(cam.forward, Vector3.up);
            return fwd.sqrMagnitude > 1e-4f && Vector3.Angle(fwd, to) <= maxAngle;
        }

        /// <summary>Show the way (floor arrows + panel arrow) to a map point; another floor's: via the stairs.</summary>
        public void GuideTo(string name, Vector2 map, string floor = null)
        {
            ExitGuide = false;
            m_GuideNearSince = -1f;
            GuideName = name;
            m_GuideMap = map;
            m_GuideFloor = FloorPlanData.Find(floor ?? "") != null ? floor : FloorPlanData.Current.Name;
            m_StairSaid = null;
            m_GuideWasHere = m_GuideFloor == FloorPlanData.Current.Name;
            m_NextRoute = 0f;
            ContextRecorder.Log("guide_start", "target", name, "floor", m_GuideFloor);
        }

        public void StopGuide(bool arrived = false)
        {
            if (string.IsNullOrEmpty(GuideName)) return;
            ContextRecorder.Log(arrived ? "guide_arrived" : "guide_stop", "target", GuideName, "floor", m_GuideFloor);
            GuideName = "";
            m_NextRoute = 0f;
        }
        /// <summary>Changes whenever the plan moves (anchoring, rotate, move, scale, floor).</summary>
        public int PlanVersion => m_Version;
        public bool Anchored => m_Anchored;
        public Camera ViewCamera => m_Camera;
        public string TaskNote { get; set; } = "";

        /// <summary>Floor height measured from the spatial mesh; replaces the eye-height guess.</summary>
        public void SetMeasuredFloor(float y)
        {
            // Only floors near the head count (stairs and other storeys give other heights).
            if (m_Anchored && Mathf.Abs(y - m_FloorY) > 0.5f) return;
            FloorMeasured?.Invoke(y);
            m_HasMeasuredFloor = true;
            m_MeasuredFloorY = y;
            // A two-point calibration sits on spatial anchors: its height is already right, and
            // re-measuring it on stairs would make the plan bob up and down.
            if (m_TwoPoint) return;
            if (m_Anchored && Mathf.Abs(y - m_FloorY) > 0.03f)
            {
                m_FloorY = y;
                m_AnchorWorld.y = y;
                m_Version++;
            }
        }

        /// <summary>
        /// Dominant wall direction of the real room (degrees, modulo 90). The plan's walls run along
        /// the map axes, so the plan is turned by the smallest amount that lines its axes up with the
        /// room's. Only applied automatically once per anchoring (or with R), and only for small
        /// corrections: a big difference means the anchoring heading itself is off.
        /// </summary>
        public bool AlignToWalls(float wallYawMod90, bool force = false)
        {
            if (!m_Anchored || (!force && !m_WallAlignPending)) return false;
            float planYaw = m_AnchorYaw - m_MapHeading;
            float delta = Mathf.Repeat(wallYawMod90 - planYaw + 45f, 90f) - 45f;
            m_WallAlignPending = false;
            if (Mathf.Abs(delta) > 20f) return false;
            RotatePlan(delta);
            return true;
        }

        /// <summary>Request a wall snap on the next mesh analysis (key R).</summary>
        public void RequestWallAlign() { m_WallAlignPending = true; }
        public bool WallAlignPending => m_WallAlignPending;

        float DetectFloorY()
        {
            if (m_HasMeasuredFloor) return m_MeasuredFloorY;
            var origin = FindObjectOfType<XROrigin>();
            if (origin != null && origin.CurrentTrackingOriginMode == TrackingOriginModeFlags.Floor)
                return origin.transform.position.y;
            return m_Camera.transform.position.y - m_EyeHeight;
        }

        /// <summary>"I am standing at this map point, facing this map heading" - anchors the plan to the room.</summary>
        public void SetMyPosition(Vector2 mapPosition, float mapHeading)
        {
            m_FloorY = DetectFloorY();
            var cam = m_Camera.transform.position;
            m_AnchorWorld = new Vector3(cam.x, m_FloorY, cam.z);
            m_AnchorYaw = Yaw(m_Camera.transform);
            m_MapOrigin = mapPosition;
            m_MapHeading = mapHeading;
            // Anchoring means "I am standing on the floor whose plan is shown".
            m_PhysicalLevel = FloorPlanData.Current.Level;
            m_FloorOffset = 0;
            m_Anchored = true;
            m_TwoPoint = false;
            m_WallAlignPending = true;
            ResetLiveCorrection();
            m_Version++;
        }

        /// <summary>Rotate the plan around the wearer (fine alignment).</summary>
        public void RotatePlan(float degrees) { ResetLiveCorrection(); m_MapHeading -= degrees; RecenterOnWearer(); ManualAdjust?.Invoke(); }

        /// <summary>Slide the plan in the room (meters, world space).</summary>
        public void MovePlan(Vector3 delta) { ResetLiveCorrection(); m_AnchorWorld += new Vector3(delta.x, 0f, delta.z); m_Version++; ManualAdjust?.Invoke(); }

        /// <summary>
        /// HoloLens' coordinates moved (turn about the vertical, then x/z move, then up): move the whole plan
        /// along so it stays on the building (PositionGuard). Not a hand adjustment: the calibration stays as it is.
        /// </summary>
        public void ShiftWorld(float yaw, Vector2 move, float up)
        {
            if (!m_Anchored) return;
            Vector2 Moved(Vector2 p) => PositionGuard.Shift.Turn(p, yaw) + move;
            if (LiveActive)
            {
                // world = L(plan): the same nudge, seen from the new coordinates
                var back = -PositionGuard.Shift.Turn(move, -yaw);
                m_LiveT = Moved(LiveApply(back));
            }
            var a = Moved(new Vector2(m_AnchorWorld.x, m_AnchorWorld.z));
            m_AnchorWorld = new Vector3(a.x, m_AnchorWorld.y + up, a.y);
            m_AnchorYaw += yaw;
            m_FloorY += up;
            for (int i = 0; i < m_WarpQ.Count; i++) m_WarpQ[i] = Moved(m_WarpQ[i]);
            m_Version++;
        }

        public void ScalePlan(float factor) { ResetLiveCorrection(); m_PixelsPerMeter *= factor; RecenterOnWearer(); ManualAdjust?.Invoke(); }

        /// <summary>Rotate / move / scale / re-anchor by hand (BuildingCalibration then stops overriding).</summary>
        public event System.Action ManualAdjust;

        public void SetFloorOffset(int floors) { m_FloorOffset = floors; m_Version++; }
        public int FloorOffset => m_FloorOffset;

        /// <summary>Storey height used to stack the floors (m).</summary>
        public float FloorSpacing => m_FloorSpacing;

        /// <summary>The wearer stands outside the building outline (by more than half a meter).</summary>
        public bool WearerOutside { get; private set; }

        /// <summary>Distance from the wearer to the building's outer wall (m), when outside.</summary>
        public float OutsideDistance { get; private set; }

        public string FloorName => m_FloorName;
        public string StartNote => FloorPlanData.Current.StartNote;

        // Use the floor's own scale and start spot.
        void ApplyFloorPlan(string floor)
        {
            var plan = FloorPlanData.Select(floor);
            if (plan.Name != m_FloorName) ResetLiveCorrection();
            m_FloorName = plan.Name;
            m_PixelsPerMeter = plan.PixelsPerMeter;
            m_StartMapPosition = plan.StartPosition;
            m_StartMapHeading = plan.StartHeading;
        }

        int m_PhysicalLevel;   // storey the wearer is on (set when anchoring)

        /// <summary>Storey the wearer stands on, and the one whose plan is shown.</summary>
        public int PhysicalLevel => m_PhysicalLevel;
        public int ViewedLevel => FloorPlanData.Current.Level;

        /// <summary>
        /// Show another floor's plan ("2F", "4F") without re-anchoring: the plans are lined up
        /// through each floor's Reference point, keeping any rotate/move/scale corrections, and the
        /// plan is drawn at that floor's height (above or below the wearer).
        /// </summary>
        public void SelectFloor(string floor)
        {
            var from = FloorPlanData.Current;
            var to = FloorPlanData.Find(floor);
            if (to == null || to == from) return;
            if (!m_Anchored) { ApplyFloorPlan(floor); m_Version++; FloorChanged?.Invoke(); return; }

            // Keep the building where it is (all floors share one map frame, see FloorPlanData.MapBetween).
            var a = FloorPlanData.MapBetween(from, to, from.MarkA);
            var b = FloorPlanData.MapBetween(from, to, from.MarkB);
            var w1 = MapToWorld(from.MarkA, 0f);
            var w2 = MapToWorld(from.MarkB, 0f);
            ApplyFloorPlan(floor);
            SetPair(w1, a, w2, b);
            m_FloorOffset = to.Level - m_PhysicalLevel;
            m_Version++;
            FloorChanged?.Invoke();
        }

        /// <summary>
        /// "I am standing on this floor": show its plan at the wearer's feet (lined up with the other
        /// floors through the stairs, like SelectFloor) and make it the floor the wearer is on.
        /// </summary>
        public void SetStandingFloor(string floor, float floorY = float.NaN)
        {
            var to = FloorPlanData.Find(floor);
            if (to == null) return;
            if (FloorPlanData.Current != to) SelectFloor(floor);
            m_PhysicalLevel = to.Level;
            m_FloorOffset = 0;
            if (m_Anchored) m_FloorY = float.IsNaN(floorY) ? DetectFloorY() : floorY;
            m_Version++;
        }

        /// <summary>The plan is locked where it was marked: no wall nudging (set by BuildingCalibration).</summary>
        public bool PoseLocked { get; set; }

        /// <summary>Show the plan of the floor above (+1) or below (-1), if there is one.</summary>
        public void ViewFloorStep(int delta)
        {
            var p = FloorPlanData.FindLevel(FloorPlanData.Current.Level + delta);
            if (p != null) SelectFloor(p.Name);
        }

        public event System.Action FloorChanged;

        // ---- two-point calibration ("mark one" / "mark two") ----------------------------------------

        bool m_HasMarkA;
        Vector3 m_MarkAWorld;

        /// <summary>Calibration progress / result, shown on the panel.</summary>
        public string CalibrationNote { get; private set; } = "";

        /// <summary>Put a line about the position on the panel until it is replaced ("" = remove it).</summary>
        public void ShowCalibrationNote(string text) { CalibrationNote = text; m_CalibNoteUntil = float.MaxValue; }

        /// <summary>Point one is marked, point two is still to come.</summary>
        public bool MarkPending => m_HasMarkA;

        /// <summary>Forget a pending point one (HoloLens' coordinates moved since). True if there was one.</summary>
        public bool DropPendingMark() { bool had = m_HasMarkA; m_HasMarkA = false; return had; }

        /// <summary>Fired when "mark one" (1) or "mark two" (2) records the wearer's spot (world, floor level).</summary>
        public event System.Action<int, Vector3> MarkRecorded;

        /// <summary>Floor height (world y) of the floor the wearer stands on.</summary>
        public float FloorY => m_Anchored ? m_FloorY : DetectFloorY();

        public Vector3 FloorUnderWearer()
        {
            var p = m_Camera.transform.position;
            return new Vector3(p.x, FloorY, p.z);
        }

        /// <summary>Wearer stands at the floor's first calibration spot. Returns the spoken reply (Korean, English).</summary>
        public (string ko, string en) MarkOne()
        {
            var plan = FloorPlanData.Current;
            m_MarkAWorld = m_Camera.transform.position;
            m_HasMarkA = true;
            m_CalibNoteUntil = float.MaxValue;
            CalibrationNote = string.Format("① {0} 기록됨 → 이제 {1}에서 \"mark two\"", plan.MarkANote, plan.MarkBNote);
            MarkRecorded?.Invoke(1, FloorUnderWearer());
            CalibrationLog("mark1", "");
            return (string.Format("첫 번째 지점을 찍었어요. 이제 {0}로 가서 기준점2를 말하거나 눌러 주세요.", plan.MarkBNote),
                    "Point one saved. Walk to the second spot.");
        }

        /// <summary>
        /// Wearer stands at the second spot: position, rotation and scale of the plan all follow from
        /// the two spots, so the start spot and facing no longer matter.
        /// </summary>
        public (string ko, string en) MarkTwo()
        {
            var plan = FloorPlanData.Current;
            if (!m_HasMarkA)
            {
                CalibrationNote = string.Format("먼저 {0}에서 \"mark one\"", plan.MarkANote);
                return (string.Format("먼저 {0}에서 첫 번째 지점을 찍어 주세요.", plan.MarkANote), "Please record point one first.");
            }
            var wB = m_Camera.transform.position;
            MarkRecorded?.Invoke(2, FloorUnderWearer());
            var dw = new Vector2(wB.x - m_MarkAWorld.x, wB.z - m_MarkAWorld.z);
            var dm = plan.MarkB - plan.MarkA;
            if (dw.magnitude < 2f)
            {
                CalibrationNote = "두 지점이 너무 가까워요 · 다시 \"mark one\"부터";
                m_HasMarkA = false;
                CalibrationLog("mark2-too-close", dw.magnitude.ToString("0.00"));
                return ("두 지점이 너무 가까워요. 첫 번째 지점부터 다시 해 주세요.", "The two points are too close. Start over from point one.");
            }

            m_FloorY = DetectFloorY();
            m_AnchorWorld = new Vector3(m_MarkAWorld.x, m_FloorY, m_MarkAWorld.z);
            m_AnchorYaw = 0f;
            m_MapOrigin = plan.MarkA;
            // MapToWorld turns a map direction by (-heading + anchorYaw); pick heading so that the
            // map vector A->B lands on the measured world vector A->B.
            m_MapHeading = Mathf.Atan2(dm.x, -dm.y) * Mathf.Rad2Deg - Mathf.Atan2(dw.x, dw.y) * Mathf.Rad2Deg;
            m_PixelsPerMeter = dm.magnitude / dw.magnitude;
            m_PhysicalLevel = plan.Level;
            m_FloorOffset = 0;
            m_Anchored = true;
            m_WallAlignPending = false;   // R / "align walls" still snaps on request
            m_HasMarkA = false;
            m_TwoPoint = true;
            m_Version++;
            Calibrated?.Invoke(plan, new Vector3(m_MarkAWorld.x, m_FloorY, m_MarkAWorld.z), new Vector3(wB.x, m_FloorY, wB.z),
                               m_PixelsPerMeter, m_MarkAWorld.y - m_FloorY);
            float planMeters = dm.magnitude / plan.PixelsPerMeter;
            CalibrationNote = string.Format("보정 완료 √ 두 지점 {0:0.0} m (도면 추정 {1:0.0} m) · 1 m = {2:0.0} px",
                dw.magnitude, planMeters, m_PixelsPerMeter);
            m_CalibNoteUntil = Time.time + 20f;
            CalibrationLog("mark2-done", string.Format("measured {0:0.00} m, plan {1:0.00} m, ppm {2:0.00}, heading {3:0.0}",
                dw.magnitude, planMeters, m_PixelsPerMeter, m_MapHeading));
            return (string.Format("위치 보정을 마쳤어요. 두 지점 사이는 {0:0.0} 미터예요.", dw.magnitude),
                    string.Format("Calibration complete. {0:0.0} meters between the points.", dw.magnitude));
        }

        bool m_TwoPoint;   // placed from two marked points (anchored), not from the start spot

        /// <summary>"mark two" finished: plan, floor point A, floor point B, pixels per meter, eye height.</summary>
        public event System.Action<FloorPlan, Vector3, Vector3, float, float> Calibrated;

        public bool TwoPointCalibrated => m_TwoPoint;

        /// <summary>
        /// Place the plan from two world points and the map points they correspond to (BuildingCalibration
        /// calls this every frame from the spatial anchors' current poses, so the plan follows HoloLens'
        /// tracking corrections). Rebuilds only when the result really moved (more than ~1 cm).
        /// </summary>
        public void ApplyPair(FloorPlan plan, Vector3 w1, Vector2 m1, Vector3 w2, Vector2 m2, float floorY)
        {
            var dw = new Vector2(w2.x - w1.x, w2.z - w1.z);
            var dm = m2 - m1;
            if (dw.sqrMagnitude < 0.01f || dm.sqrMagnitude < 1e-4f) return;
            bool floorChanged = plan.Name != m_FloorName;
            if (m_Anchored && m_TwoPoint && !floorChanged && m_FloorOffset == 0 && Mathf.Abs(floorY - m_FloorY) < 0.01f)
            {
                float tol = 0.012f * m_PixelsPerMeter;   // 1.2 cm
                if ((RigidWorldToMap(w1) - m1).sqrMagnitude < tol * tol && (RigidWorldToMap(w2) - m2).sqrMagnitude < tol * tol) return;
            }
            if (floorChanged) ApplyFloorPlan(plan.Name);
            m_FloorY = floorY;
            SetPair(w1, m1, w2, m2);
            m_PhysicalLevel = plan.Level;
            m_FloorOffset = 0;
            m_Anchored = true;
            m_TwoPoint = true;
            m_WallAlignPending = false;   // placed from anchors: only snap to walls when asked
            m_Version++;
            if (floorChanged) FloorChanged?.Invoke();
        }

        // Place the plan so map point m1 lies at world (x, z) of w1 and m2 at w2 (floor height unchanged).
        void SetPair(Vector3 w1, Vector2 m1, Vector3 w2, Vector2 m2)
        {
            var dw = new Vector2(w2.x - w1.x, w2.z - w1.z);
            var dm = m2 - m1;
            if (dw.sqrMagnitude < 1e-4f || dm.sqrMagnitude < 1e-4f) return;
            m_AnchorWorld = new Vector3(w1.x, m_FloorY, w1.z);
            m_AnchorYaw = 0f;
            m_MapOrigin = m1;
            m_MapHeading = Mathf.Atan2(dm.x, -dm.y) * Mathf.Rad2Deg - Mathf.Atan2(dw.x, dw.y) * Mathf.Rad2Deg;
            m_PixelsPerMeter = dm.magnitude / dw.magnitude;
        }

        /// <summary>Floor height under the wearer from the spatial mesh (only near the current floor).</summary>
        public event System.Action<float> FloorMeasured;

        /// <summary>Building-wide calibration status (which floors are marked), shown small on the panel.</summary>
        public string BuildingNote { get; set; } = "";

        /// <summary>Speech recognizer trouble (empty while it listens normally), shown on the panel.</summary>
        public string VoiceNote { get; set; } = "";
        /// <summary>Door sticker scan state (DoorTagScanner), one short line on the panel.</summary>
        public string ScanNote { get; set; } = "";

        /// <summary>Shown on the panel so the installed build can be told apart on the device.</summary>
        public const string BuildTag = "앱 1.0.55 · 도면 v3 (5개 층) · 상황 기록 → 개발 PC 서버";

        // Calibration events go to a file on the device, so a failed calibration can be looked at later.
        void CalibrationLog(string what, string detail)
        {
            try
            {
                var path = System.IO.Path.Combine(Application.persistentDataPath, "calibration_log.csv");
                var cam = m_Camera.transform.position;
                if (!System.IO.File.Exists(path))
                    System.IO.File.WriteAllText(path, "time,floor,event,head x,head y,head z,yaw,detail\n", System.Text.Encoding.UTF8);
                System.IO.File.AppendAllText(path, string.Format("{0:yyyy-MM-dd HH:mm:ss},{1},{2},{3:0.00},{4:0.00},{5:0.00},{6:0.0},\"{7}\"\n",
                    System.DateTime.Now, m_FloorName, what, cam.x, cam.y, cam.z, Yaw(m_Camera.transform), detail), System.Text.Encoding.UTF8);
            }
            catch (System.Exception e) { Debug.LogWarning("Calibration log: " + e.Message); }
        }

        // ---- voice feedback on the panel ------------------------------------------------------------

        string m_HeardNote = "";
        float m_HeardUntil;

        /// <summary>What was heard / done, while it is still showing (else empty).</summary>
        public string HeardText => Time.time < m_HeardUntil ? m_HeardNote : "";

        /// <summary>Hide the guide panel (e.g. while the 2D map is open in the same spot).</summary>
        public bool PanelHidden { get; set; }

        /// <summary>Show what was heard / done on the panel for a few seconds.</summary>
        public void ShowHeard(string text)
        {
            m_HeardNote = text;
            m_HeardUntil = Time.time + 4f;
        }

        string m_Notice = "";
        float m_NoticeUntil;

        /// <summary>A result sent from the PC (camera analysis): shown on the panel for a while.</summary>
        public void ShowNotice(string text, float seconds = 15f)
        {
            m_Notice = text;
            m_NoticeUntil = Time.time + seconds;
        }

        float m_CalibNoteUntil = float.MaxValue;

        /// <summary>Re-anchor at the configured start spot (key C / voice "reset").</summary>
        public void Reanchor() { SetMyPosition(m_StartMapPosition, m_StartMapHeading); ManualAdjust?.Invoke(); }

        /// <summary>Slide the plan along the wearer's gaze direction (meters; negative = back).</summary>
        public void MovePlanForward(float meters)
        {
            var fwd = Vector3.ProjectOnPlane(m_Camera.transform.forward, Vector3.up).normalized;
            MovePlan(fwd * meters);
        }

        public bool PlanVisible { get => m_Visible; set => m_Visible = value; }

        // Keep the wearer's map position fixed while rotating/scaling around them.
        void RecenterOnWearer()
        {
            var cam = m_Camera.transform.position;
            m_MapOrigin = m_Anchored ? RigidWorldToMap(cam) : m_StartMapPosition;
            m_AnchorWorld = new Vector3(cam.x, m_FloorY, cam.z);
            m_Version++;
        }

        // ---- one rotation / shift / scale for the whole plan ----------------------------------------

        Vector2 RigidWorldToMap(Vector3 p)
        {
            var d = new Vector2(p.x - m_AnchorWorld.x, p.z - m_AnchorWorld.z);
            float len = d.magnitude * m_PixelsPerMeter;
            float th = (Mathf.Atan2(d.x, d.y) * Mathf.Rad2Deg + m_MapHeading - m_AnchorYaw) * Mathf.Deg2Rad;
            return m_MapOrigin + len * new Vector2(Mathf.Sin(th), -Mathf.Cos(th));
        }

        Vector2 RigidMapToWorldXZ(Vector2 map)
        {
            var d = (map - m_MapOrigin) / m_PixelsPerMeter;
            float a = (Mathf.Atan2(d.x, -d.y) * Mathf.Rad2Deg - m_MapHeading + m_AnchorYaw) * Mathf.Deg2Rad;
            float len = d.magnitude;
            return new Vector2(m_AnchorWorld.x + len * Mathf.Sin(a), m_AnchorWorld.z + len * Mathf.Cos(a));
        }

        // ---- bent to the reference points ----------------------------------------------------------
        // The plans are traced sketches: one rotation / scale can't make every part of them right.
        // With 3+ reference points on the shown floor, every map point is placed by a similarity
        // fitted around it, weighted toward the nearest points (moving least squares). Each point
        // then sits exactly where it was marked, and the plan bends smoothly in between.

        int m_WarpLevel = int.MinValue;
        readonly List<Vector2> m_WarpP = new List<Vector2>();   // map (x, -y) px: same handedness as world x, z
        readonly List<Vector2> m_WarpQ = new List<Vector2>();   // world (x, z)
        const float k_WarpSoftMeters = 0.3f;                    // keeps weights finite right on a point

        bool WarpActive => m_Anchored && m_WarpP.Count >= 3 && m_WarpLevel == FloorPlanData.Current.Level;

        /// <summary>Reference points the plan is bent to right now (0 = one similarity for the whole plan).</summary>
        public int WarpPointCount => WarpActive ? m_WarpP.Count : 0;

        /// <summary>Bend the plan of this storey to these map points / world points (3 or more).</summary>
        public void SetWarp(int level, IList<Vector2> map, IList<Vector3> world)
        {
            bool changed = level != m_WarpLevel || map.Count != m_WarpP.Count;
            for (int i = 0; !changed && i < map.Count; i++)
                changed = (m_WarpP[i] - new Vector2(map[i].x, -map[i].y)).sqrMagnitude > 0.25f
                       || (m_WarpQ[i] - new Vector2(world[i].x, world[i].z)).sqrMagnitude > 16e-4f;   // 4 cm: smaller anchor wobble is ignored
            if (!changed) return;
            m_WarpLevel = level;
            m_WarpP.Clear(); m_WarpQ.Clear();
            for (int i = 0; i < map.Count; i++)
            {
                m_WarpP.Add(new Vector2(map[i].x, -map[i].y));
                m_WarpQ.Add(new Vector2(world[i].x, world[i].z));
            }
            m_Version++;
        }

        public void ClearWarp()
        {
            if (m_WarpLevel == int.MinValue && m_WarpP.Count == 0) return;
            m_WarpLevel = int.MinValue;
            m_WarpP.Clear(); m_WarpQ.Clear();
            m_Version++;
        }

        // Moving least squares similarity (complex numbers: a = Σw·conj(p̂)·q̂ / Σw·|p̂|²).
        Vector2 WarpMapToWorldXZ(Vector2 map)
        {
            var v = new Vector2(map.x, -map.y);
            float soft = k_WarpSoftMeters * m_PixelsPerMeter;
            float eps2 = soft * soft;
            float sw = 0f; Vector2 ps = Vector2.zero, qs = Vector2.zero;
            for (int i = 0; i < m_WarpP.Count; i++)
            {
                float w = 1f / ((m_WarpP[i] - v).sqrMagnitude + eps2);
                sw += w; ps += w * m_WarpP[i]; qs += w * m_WarpQ[i];
            }
            ps /= sw; qs /= sw;
            float ar = 0f, ai = 0f, mu = 0f;
            for (int i = 0; i < m_WarpP.Count; i++)
            {
                float w = 1f / ((m_WarpP[i] - v).sqrMagnitude + eps2);
                var p = m_WarpP[i] - ps; var q = m_WarpQ[i] - qs;
                ar += w * (p.x * q.x + p.y * q.y);
                ai += w * (p.x * q.y - p.y * q.x);
                mu += w * p.sqrMagnitude;
            }
            if (mu < 1e-9f) return RigidMapToWorldXZ(map);
            ar /= mu; ai /= mu;
            var d = v - ps;
            return qs + new Vector2(ar * d.x - ai * d.y, ar * d.y + ai * d.x);
        }

        public Vector2 WorldToMap(Vector3 p)
        {
            if (LiveActive) { var b = LiveInverse(new Vector2(p.x, p.z)); p = new Vector3(b.x, p.y, b.y); }
            var m = RigidWorldToMap(p);
            if (!WarpActive) return m;
            // Invert the bend: step with the whole-plan similarity until the bent point lands on p.
            var target = new Vector2(p.x, p.z);
            var origin = RigidWorldToMap(m_AnchorWorld);
            for (int k = 0; k < 8; k++)
            {
                var err = target - WarpMapToWorldXZ(m);
                if (err.sqrMagnitude < 1e-6f) break;
                m += RigidWorldToMap(m_AnchorWorld + new Vector3(err.x, 0f, err.y)) - origin;
            }
            return m;
        }

        public Vector3 MapToWorld(Vector2 map, float height)
        {
            var xz = WarpActive ? WarpMapToWorldXZ(map) : RigidMapToWorldXZ(map);
            if (LiveActive) xz = LiveApply(xz);
            return new Vector3(xz.x, m_FloorY + m_FloorOffset * m_FloorSpacing + height, xz.y);
        }

        // ---- live correction from the real walls -----------------------------------------------------
        // HoloLens tracking drifts a little while you walk, and the sketched plan is off by a few tens of
        // centimeters here and there. Every couple of seconds SpatialMeshView hands over the wall
        // surfaces it sees around the wearer; each is matched to the nearest parallel plan wall, and the
        // plan is nudged (shift + small turn around the wearer) so the plan walls sit on the real ones.
        // Only directions the walls pin down are corrected (in a corridor: sideways, not along it).
        // The correction sits on top of the calibration and starts over whenever the calibration
        // changes (origin, reference points, hand adjustments, another floor).

        const string k_AutoWallKey = "FloorGuide.AutoWall";
        const float k_MatchMeters = 0.5f;        // a real wall farther than this from a plan wall isn't matched
        const float k_MatchCos = 0.94f;          // ... or turned more than ~20 deg from it
        const float k_SearchMeters = 6f;         // plan walls considered around the wearer
        const float k_StepGain = 0.5f;           // half of the measured error per update: smooth, no overshoot
        const float k_MaxStepMeters = 0.15f, k_MaxStepDegrees = 1f;
        const float k_MaxTotalMeters = 1.5f, k_MaxTotalDegrees = 6f;

        float m_LiveAngle;           // world' = R(angle) * world + T   (x, z plane, radians)
        Vector2 m_LiveT;
        bool m_AutoWallLoaded, m_AutoWall = true;
        readonly List<Vector2> m_SegA = new List<Vector2>(), m_SegB = new List<Vector2>();

        bool LiveActive => m_LiveAngle != 0f || m_LiveT != Vector2.zero;

        /// <summary>Correct the plan from the walls while walking (on by default, remembered).</summary>
        public bool AutoWallCorrection
        {
            get { if (!m_AutoWallLoaded) { m_AutoWallLoaded = true; m_AutoWall = PlayerPrefs.GetInt(k_AutoWallKey, 1) == 1; } return m_AutoWall; }
            set { m_AutoWallLoaded = true; m_AutoWall = value; PlayerPrefs.SetInt(k_AutoWallKey, value ? 1 : 0); if (!value) ResetLiveCorrection(); }
        }

        /// <summary>How far the walls have moved the plan where the wearer stands (meters, degrees).</summary>
        public float LiveShiftMeters
        {
            get
            {
                if (!LiveActive || m_Camera == null) return 0f;
                var c = new Vector2(m_Camera.transform.position.x, m_Camera.transform.position.z);
                return (LiveApply(c) - c).magnitude;
            }
        }
        public float LiveTurnDegrees => m_LiveAngle * Mathf.Rad2Deg;

        /// <summary>Last wall-correction status (for the detailed panel).</summary>
        public string WallTrackNote { get; private set; } = "";

        public void ResetLiveCorrection()
        {
            if (!LiveActive) return;
            m_LiveAngle = 0f; m_LiveT = Vector2.zero;
            m_Version++;
        }

        Vector2 LiveApply(Vector2 w)
        {
            float c = Mathf.Cos(m_LiveAngle), s = Mathf.Sin(m_LiveAngle);
            return new Vector2(c * w.x - s * w.y, s * w.x + c * w.y) + m_LiveT;
        }

        Vector2 LiveInverse(Vector2 w)
        {
            var d = w - m_LiveT;
            float c = Mathf.Cos(m_LiveAngle), s = Mathf.Sin(m_LiveAngle);
            return new Vector2(c * d.x + s * d.y, -s * d.x + c * d.y);
        }

        /// <summary>
        /// Real wall pieces seen around the wearer: centers (world x, z), wall direction (radians, mod
        /// 180, of the surface normal) and area (m²). Nudges the plan toward them; returns true when it moved.
        /// </summary>
        public bool CorrectFromWalls(IList<Vector2> centers, IList<float> normalAngles, IList<float> areas)
        {
            if (!m_Anchored || !m_TwoPoint || m_FloorOffset != 0 || !AutoWallCorrection) { WallTrackNote = ""; return false; }
            if (PoseLocked) { WallTrackNote = "도면 고정 중 (벽 보정 멈춤)"; return false; }
            var cam = m_Camera.transform.position;
            var C = new Vector2(cam.x, cam.z);

            // Plan walls near the wearer, in world (x, z), as they are drawn now.
            m_SegA.Clear(); m_SegB.Clear();
            float search2 = (k_SearchMeters + 2f) * (k_SearchMeters + 2f);
            foreach (var corners in FloorPlanData.Walls)
            {
                var wall = Densify(corners);
                Vector2 prev = Vector2.zero;
                for (int i = 0; i < wall.Length; i++)
                {
                    var w3 = MapToWorld(wall[i], 0f);
                    var w = new Vector2(w3.x, w3.z);
                    if (i > 0 && ((prev - C).sqrMagnitude < search2 || (w - C).sqrMagnitude < search2))
                    { m_SegA.Add(prev); m_SegB.Add(w); }
                    prev = w;
                }
            }
            if (m_SegA.Count == 0) { WallTrackNote = "벽 보정: 근처 도면 벽 없음"; return false; }

            // Weighted least squares for (tx, tz, angle about the wearer), point-to-line.
            double a00 = 0, a01 = 0, a02 = 0, a11 = 0, a12 = 0, a22 = 0, b0 = 0, b1 = 0, b2 = 0, sw = 0;
            int used = 0; float seenArea = 0f, absSum = 0f;
            for (int k = 0; k < centers.Count; k++)
            {
                var p = centers[k];
                if ((p - C).sqrMagnitude > k_SearchMeters * k_SearchMeters) continue;
                seenArea += areas[k];
                var ns = new Vector2(Mathf.Cos(normalAngles[k]), Mathf.Sin(normalAngles[k]));
                float bestD = k_MatchMeters; int best = -1; Vector2 bestQ = Vector2.zero, bestN = Vector2.zero;
                for (int j = 0; j < m_SegA.Count; j++)
                {
                    var ab = m_SegB[j] - m_SegA[j];
                    float len = ab.magnitude;
                    if (len < 0.05f) continue;
                    var dir = ab / len;
                    var ng = new Vector2(-dir.y, dir.x);
                    if (Mathf.Abs(Vector2.Dot(ns, ng)) < k_MatchCos) continue;            // not parallel
                    float t = Vector2.Dot(p - m_SegA[j], dir);
                    if (t < -0.2f || t > len + 0.2f) continue;                            // beside the wall's end
                    var q = m_SegA[j] + dir * Mathf.Clamp(t, 0f, len);
                    float d = Mathf.Abs(Vector2.Dot(p - q, ng));
                    if (d < bestD) { bestD = d; best = j; bestQ = q; bestN = ng; }
                }
                if (best < 0) continue;
                float r = Vector2.Dot(p - bestQ, bestN);                                  // real wall is r meters off the plan wall
                float w = areas[k] * (Mathf.Abs(r) < 0.15f ? 1f : 0.15f / Mathf.Abs(r));  // Huber: far matches count less
                var arm = bestQ - C;
                float j2 = Vector2.Dot(bestN, new Vector2(-arm.y, arm.x));
                a00 += w * bestN.x * bestN.x; a01 += w * bestN.x * bestN.y; a02 += w * bestN.x * j2;
                a11 += w * bestN.y * bestN.y; a12 += w * bestN.y * j2; a22 += w * j2 * j2;
                b0 += w * bestN.x * r; b1 += w * bestN.y * r; b2 += w * j2 * r;
                sw += w; used++; absSum += Mathf.Abs(r) * areas[k];
            }
            if (used < 6 || sw < 0.8) { WallTrackNote = string.Format("벽 보정: 맞출 벽 부족 ({0}곳)", used); return false; }

            // A little damping keeps directions the walls don't pin down (along a corridor) at zero.
            double lam = 0.03 * sw;
            a00 += lam; a11 += lam; a22 += lam * 4.0;   // angle: as if the walls were 2 m away
            if (!Solve3(a00, a01, a02, a11, a12, a22, b0, b1, b2, out double tx, out double tz, out double th))
            { WallTrackNote = "벽 보정: 계산 실패"; return false; }

            var dt = new Vector2((float)tx, (float)tz) * k_StepGain;
            float dth = (float)th * k_StepGain;
            if (dt.magnitude > k_MaxStepMeters) dt = dt.normalized * k_MaxStepMeters;
            dth = Mathf.Clamp(dth, -k_MaxStepDegrees * Mathf.Deg2Rad, k_MaxStepDegrees * Mathf.Deg2Rad);
            float meanOff = absSum / Mathf.Max(seenArea, 1e-3f);
            if (dt.magnitude < 0.015f && Mathf.Abs(dth) < 0.15f * Mathf.Deg2Rad)
            {
                WallTrackNote = string.Format("벽 보정 √ 맞음 ({0}곳, 누적 {1:0.00} m)", used, LiveShiftMeters);
                return false;
            }

            // new = R(dth)(old - C) + C + dt
            float newAngle = m_LiveAngle + dth;
            float c = Mathf.Cos(dth), s = Mathf.Sin(dth);
            var d0 = m_LiveT - C;
            var newT = new Vector2(c * d0.x - s * d0.y, s * d0.x + c * d0.y) + C + dt;
            // Too far from the calibration: probably matched the wrong walls. Leave it.
            float cc = Mathf.Cos(newAngle), ss = Mathf.Sin(newAngle);
            var shiftHere = new Vector2(cc * C.x - ss * C.y, ss * C.x + cc * C.y) + newT - C;
            if (shiftHere.magnitude > k_MaxTotalMeters || Mathf.Abs(newAngle) > k_MaxTotalDegrees * Mathf.Deg2Rad)
            {
                WallTrackNote = "벽 보정 한도 초과 · 기준점을 다시 찍어 주세요";
                return false;
            }
            m_LiveAngle = newAngle; m_LiveT = newT;
            m_Version++;
            WallTrackNote = string.Format("벽 보정 √ {0}곳 · 이번 {1:0} cm {2:+0.0;-0.0}° · 누적 {3:0.00} m", used, dt.magnitude * 100f, dth * Mathf.Rad2Deg, shiftHere.magnitude);
            return true;
        }

        static bool Solve3(double a00, double a01, double a02, double a11, double a12, double a22,
                           double b0, double b1, double b2, out double x0, out double x1, out double x2)
        {
            // symmetric 3x3, Cramer's rule
            double det = a00 * (a11 * a22 - a12 * a12) - a01 * (a01 * a22 - a12 * a02) + a02 * (a01 * a12 - a11 * a02);
            x0 = x1 = x2 = 0;
            if (System.Math.Abs(det) < 1e-12) return false;
            x0 = (b0 * (a11 * a22 - a12 * a12) - a01 * (b1 * a22 - a12 * b2) + a02 * (b1 * a12 - a11 * b2)) / det;
            x1 = (a00 * (b1 * a22 - a12 * b2) - b0 * (a01 * a22 - a12 * a02) + a02 * (a01 * b2 - b1 * a02)) / det;
            x2 = (a00 * (a11 * b2 - b1 * a12) - a01 * (a01 * b2 - b1 * a02) + b0 * (a01 * a12 - a11 * a02)) / det;
            return true;
        }

        // Walls are straight on the map but may bend in the room: draw them in ~1 m pieces then.
        Vector2[] Densify(Vector2[] wall)
        {
            if (!WarpActive || wall.Length < 2) return wall;
            var pts = new List<Vector2> { wall[0] };
            for (int i = 1; i < wall.Length; i++)
            {
                int n = Mathf.Clamp(Mathf.CeilToInt((wall[i] - wall[i - 1]).magnitude / m_PixelsPerMeter), 1, 200);
                for (int k = 1; k <= n; k++) pts.Add(Vector2.Lerp(wall[i - 1], wall[i], k / (float)n));
            }
            return pts.ToArray();
        }

        // ---- update -------------------------------------------------------------------------------

        void Update()
        {
            HandleKeys();

            if (!m_Anchored)
            {
                // Give head tracking a moment to settle before anchoring.
                m_AnchorDelay -= Time.deltaTime;
                if (m_AnchorDelay <= 0f) SetMyPosition(m_StartMapPosition, m_StartMapHeading);
                return;
            }
            if (m_BuiltVersion != m_Version) Build();
            m_Root.gameObject.SetActive(m_Visible);

            if (Time.time >= m_NextRoute) { m_NextRoute = Time.time + 0.25f; UpdateRoute(); }
            if ((m_Visible && !TaskTarget.HasValue) || Guiding || m_ExitGuide) UpdateArrows();
            else foreach (var t in m_ArrowPool) t.gameObject.SetActive(false);
        }

        void HandleKeys()
        {
            var kb = Keyboard.current;
            if (kb == null) return;
            if (kb.cKey.wasPressedThisFrame) SetMyPosition(m_StartMapPosition, m_StartMapHeading);
            if (!m_Anchored) return;
            if (kb.leftArrowKey.wasPressedThisFrame) RotatePlan(-2f);
            if (kb.rightArrowKey.wasPressedThisFrame) RotatePlan(2f);
            var fwd = Vector3.ProjectOnPlane(m_Camera.transform.forward, Vector3.up).normalized;
            if (kb.upArrowKey.wasPressedThisFrame) MovePlan(fwd * 0.2f);
            if (kb.downArrowKey.wasPressedThisFrame) MovePlan(-fwd * 0.2f);
            if (kb.leftBracketKey.wasPressedThisFrame) ScalePlan(1f / 1.05f);
            if (kb.rightBracketKey.wasPressedThisFrame) ScalePlan(1.05f);
            if (kb.pageUpKey.wasPressedThisFrame) ViewFloorStep(1);
            if (kb.pageDownKey.wasPressedThisFrame) ViewFloorStep(-1);
            if (kb.pKey.wasPressedThisFrame) m_Visible = !m_Visible;
            if (kb.rKey.wasPressedThisFrame) RequestWallAlign();
        }

        void LateUpdate()
        {
            var cam = m_Camera.transform.position;
            if (m_Root != null && m_Root.gameObject.activeSelf)
            {
                foreach (var t in m_Billboards)
                {
                    var d = t.position - cam; d.y = 0f;
                    if (d.sqrMagnitude > 1e-4f) t.rotation = Quaternion.LookRotation(d, Vector3.up);
                }
                UpdateFading(cam);
            }
            UpdatePanel();
        }

        // ---- plan geometry -------------------------------------------------------------------------

        void Build()
        {
            m_BuiltVersion = m_Version;
            if (m_Root != null) Destroy(m_Root.gameObject);
            m_Billboards.Clear();
            m_ArrowPool.Clear();
            m_Fading.Clear();
            bool detail = DetailView;
            m_Root = new GameObject("FloorPlan " + m_FloorName).transform;
            m_Root.SetParent(transform, false);

            foreach (var corners in FloorPlanData.Walls)
            {
                if (detail)
                foreach (var c in corners)
                    Line("Post", new[] { MapToWorld(c, 0.01f), MapToWorld(c, m_WallHeight) }, m_DashMat, m_WallColor * new Color(1, 1, 1, 0.7f), m_LineWidth * 0.8f);
                var wall = Densify(corners);
                var floor = new Vector3[wall.Length];
                var top = new Vector3[wall.Length];
                for (int i = 0; i < wall.Length; i++)
                {
                    floor[i] = MapToWorld(wall[i], 0.01f);
                    top[i] = MapToWorld(wall[i], m_WallHeight);
                }
                Line("Wall floor", floor, m_DashMat, m_WallColor, m_LineWidth);
                if (detail) Line("Wall top", top, m_DashMat, m_WallColor, m_LineWidth);
            }

            foreach (var room in FloorPlanData.Rooms)
                if (room.Labeled)
                {
                    if (detail) Label(room.Name + "\n" + room.English, MapToWorld(room.Area.center, 1.7f), m_LabelColor, 0.22f);
                    else Fade(Label(room.Name, MapToWorld(room.Area.center, 2.3f), m_LabelColor, 0.15f), 2f, 12f);
                }

            foreach (int e in FloorPlanData.Exits)
            {
                var basePos = MapToWorld(FloorPlanData.Nodes[e], 0f);
                Line("Exit post", new[] { basePos, basePos + Vector3.up * 2.0f }, m_SolidMat, m_ExitColor, detail ? 0.035f : 0.025f);
                var exitLabel = Label("비상구 EXIT", basePos + Vector3.up * 2.25f, m_ExitColor, detail ? 0.28f : 0.2f);
                if (!detail) Fade(exitLabel, 1.5f, 30f);
            }

            // Where the plan expects the two calibration spots: orange rings on the floor.
            var plan = FloorPlanData.Current;
            if (plan.MarkANote != null)
            {
                Ring(MapToWorld(plan.MarkA, 0.02f), 0.35f, k_MarkTargetColor);
                var la = Label("★ 원점 · ① mark one\n" + plan.MarkANote, MapToWorld(plan.MarkA, 0.9f), k_MarkTargetColor, detail ? 0.14f : 0.1f);
                if (!detail) Fade(la, 0f, 5f);
                Ring(MapToWorld(plan.MarkB, 0.02f), 0.35f, k_MarkTargetColor);
                var lb = Label("② mark two\n" + plan.MarkBNote, MapToWorld(plan.MarkB, 0.9f), k_MarkTargetColor, detail ? 0.14f : 0.1f);
                if (!detail) Fade(lb, 0f, 5f);
            }
        }

        // Shown only between near and far meters (horizontal), fading over the last meter.
        void Fade(TextMesh t, float near, float far)
        {
            m_Fading.Add(new Fading { text = t, color = t.color, near = near, far = far });
        }

        void UpdateFading(Vector3 cam)
        {
            foreach (var f in m_Fading)
            {
                if (f.text == null) continue;
                var d = f.text.transform.position - cam; d.y = 0f;
                float m = d.magnitude;
                float a = Mathf.Clamp01(f.far - m) * Mathf.Clamp01(f.near > 0f ? m - f.near + 1f : 1f);
                var c = f.color; c.a *= a;
                f.text.color = c;
                var r = f.text.GetComponent<MeshRenderer>();
                if (r.enabled != a > 0.01f) r.enabled = a > 0.01f;
            }
        }

        static readonly Color k_MarkTargetColor = new Color(1f, 0.65f, 0.15f, 0.9f);

        void Ring(Vector3 center, float radius, Color color)
        {
            const int n = 32;
            var pts = new Vector3[n + 1];
            for (int i = 0; i <= n; i++)
            {
                float a = i * Mathf.PI * 2f / n;
                pts[i] = center + new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a)) * radius;
            }
            Line("Mark target", pts, m_SolidMat, color, 0.025f);
        }

        void Line(string name, Vector3[] pts, Material mat, Color color, float width)
        {
            var go = new GameObject(name);
            go.transform.SetParent(m_Root, false);
            var lr = go.AddComponent<LineRenderer>();
            lr.useWorldSpace = true;
            lr.positionCount = pts.Length;
            lr.SetPositions(pts);
            lr.sharedMaterial = mat;
            lr.startColor = lr.endColor = color;
            lr.widthMultiplier = width;
            lr.textureMode = LineTextureMode.Tile;
            lr.textureScale = new Vector2(m_DashesPerMeter, 1f);
            lr.numCornerVertices = 2;
            lr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            lr.receiveShadows = false;
        }

        TextMesh Label(string text, Vector3 pos, Color color, float height, bool billboard = true, Transform parent = null)
        {
            var go = new GameObject("Label");
            go.transform.SetParent(parent != null ? parent : m_Root, false);
            go.transform.position = pos;
            var tm = go.AddComponent<TextMesh>();
            tm.font = m_Font;
            tm.text = text;
            tm.fontSize = 64;
            tm.characterSize = height * 10f / 64f;
            tm.anchor = TextAnchor.MiddleCenter;
            tm.alignment = TextAlignment.Center;
            tm.color = color;
            go.GetComponent<MeshRenderer>().sharedMaterial = m_Font.material;
            if (billboard) m_Billboards.Add(go.transform);
            return tm;
        }

        // ---- route + arrows -----------------------------------------------------------------------

        void UpdateRoute()
        {
            var here = CurrentMapPosition;
            int room = FloorPlanData.RoomAt(here);
            string floorNote = m_FloorOffset == 0 ? "" : string.Format(" ({0}층 도면 보는 중 · 현재 {1}층)", ViewedLevel, m_PhysicalLevel);
            bool detail = DetailView;
            m_RoomLine = room >= 0
                ? (detail ? string.Format("{0} · {1}{2}\n{3}", m_FloorName, FloorPlanData.Rooms[room].Name, floorNote, FloorPlanData.Rooms[room].English)
                          : string.Format("{0} · {1}{2}", m_FloorName, FloorPlanData.Rooms[room].Name, floorNote))
                : (detail ? m_FloorName + " · 위치 확인 필요\nOutside the plan - say \"reset\" at the start spot"
                          : m_FloorName + " · 위치 확인 필요");

            var plan = FloorPlanData.Current;
            WearerOutside = m_Anchored && !plan.InsideOutline(here) && plan.OutlineDistance(here) > 0.5f * m_PixelsPerMeter;
            OutsideDistance = WearerOutside ? plan.OutlineDistance(here) / m_PixelsPerMeter : 0f;
            if (WearerOutside)
                m_RoomLine = string.Format("{0} · 건물 밖 · 외벽까지 {1:0} m", m_FloorName, OutsideDistance)
                             + (detail ? "\nOutside the building" : "");
            else if (room < 0 && !plan.HasRoutes)
                m_RoomLine = m_FloorName + " · 내부 도면 없음 (계단·화장실만 표시)";

            int exit = -1;
            bool guiding = Guiding && !WearerOutside;
            var goal = m_GuideMap;
            string stairName = null;
            int goalLevel = 0;
            bool otherFloor = guiding && GuideOtherFloor;
            if (guiding)
            {
                var gp = FloorPlanData.Find(m_GuideFloor);
                goalLevel = gp != null ? gp.Level : plan.Level;
                bool hereNow = !otherFloor;
                if (hereNow && !m_GuideWasHere)
                {
                    // Came up / down the stairs to the target's floor: carry on to the target.
                    ShowHeard(m_GuideFloor + " 도착 → " + GuideName);
                    if (VoiceFeedback.Instance != null) VoiceFeedback.Instance.Say(m_GuideFloor + "예요. 이제 " + GuideName + "까지 안내할게요.", "Now to the target on this floor.");
                    ContextRecorder.Log("guide_floor", "target", GuideName, "floor", m_GuideFloor);
                }
                m_GuideWasHere = hereNow;
                if (otherFloor && gp != null && plan.Exits != null)
                {
                    // The stairs that make the whole way shortest (they sit at the same spots on every floor).
                    float best = float.MaxValue; int bestNode = -1;
                    var door0 = RoomDoor(here);
                    for (int i = 0; i < plan.Exits.Length; i++)
                    {
                        if (!plan.ExitNames[i].Contains("계단")) continue;
                        var s = plan.Nodes[plan.Exits[i]];
                        float cost = Length(plan.RouteTo(here, s, door0)) + Length(gp.RouteTo(FloorPlanData.MapBetween(plan, gp, s), m_GuideMap));
                        if (cost < best) { best = cost; bestNode = i; }
                    }
                    if (bestNode >= 0)
                    {
                        goal = plan.Nodes[plan.Exits[bestNode]];
                        stairName = plan.ExitNames[bestNode];
                        float toStair = (goal - here).magnitude / m_PixelsPerMeter;
                        string key = plan.Name + "|" + stairName;
                        if (toStair < 2.5f && m_StairSaid != key)
                        {
                            m_StairSaid = key;
                            string way = goalLevel > plan.Level ? "올라가세요" : "내려가세요";
                            ShowHeard(stairName + " → " + m_GuideFloor + "로 " + way);
                            if (VoiceFeedback.Instance != null)
                                VoiceFeedback.Instance.Say(string.Format("{0}로 {1}까지 {2}.", stairName, m_GuideFloor, way),
                                    goalLevel > plan.Level ? "Take the stairs up to " + m_GuideFloor + "." : "Take the stairs down to " + m_GuideFloor + ".");
                            ContextRecorder.Log("guide_stairs", "target", GuideName, "floor", m_GuideFloor, "stairs", stairName);
                        }
                    }
                }
            }
            // Arrived only when the position is trusted, the door is in front, and it stays so for 1 s:
            // after a tracking loss the plan can sit metres off and "arrived" was said where no door was.
            bool near = guiding && !otherFloor && m_Anchored && (m_GuideMap - here).magnitude / m_PixelsPerMeter < k_GuideArrive
                        && PositionGuard.TrustNow && Facing(MapToWorld(m_GuideMap, 0f));
            if (!near) m_GuideNearSince = -1f;
            else if (m_GuideNearSince < 0f) m_GuideNearSince = Time.time;
            else if (Time.time - m_GuideNearSince >= 1f)
            {
                ShowHeard(GuideName + " 도착");
                if (VoiceFeedback.Instance != null) VoiceFeedback.Instance.Say(GuideName + "에 도착했어요.", "You have arrived.");
                StopGuide(true);
                guiding = false;
            }
            var myDoor = (guiding || m_ExitGuide) && !WearerOutside ? RoomDoor(here) : null;
            var route = WearerOutside ? new List<Vector2> { here }
                      : guiding ? FloorPlanData.Current.RouteTo(here, goal, myDoor)
                      : m_ExitGuide ? FloorPlanData.RouteToExit(here, out exit, myDoor)
                      : new List<Vector2> { here };
            RouteMap.Clear();
            if ((guiding || m_ExitGuide) && !WearerOutside && route.Count >= 2) RouteMap.AddRange(route);
            m_Path.Clear();
            m_PathCum.Clear();
            float px = 0f;
            for (int i = 0; i < route.Count; i++)
            {
                if (i > 0) px += (route[i] - route[i - 1]).magnitude;
                var w = MapToWorld(route[i], 0.02f);
                m_PathCum.Add(m_Path.Count == 0 ? 0f : m_PathCum[m_PathCum.Count - 1] + Vector3.Distance(w, m_Path[m_Path.Count - 1]));
                m_Path.Add(w);
            }
            float meters = px / m_PixelsPerMeter;
            m_ExitLine = guiding && otherFloor
                ? (stairName != null
                    ? string.Format("길 안내: {0} {1}\n{2}까지 {3:0} m → {0}로 {4}", m_GuideFloor, GuideName, stairName, meters, goalLevel > plan.Level ? "올라가기" : "내려가기")
                    : string.Format("길 안내: {0} {1} · 계단으로 {0}에 가기", m_GuideFloor, GuideName))
                : guiding ? string.Format("길 안내: {0}까지 {1:0} m", GuideName, meters)
                : WearerOutside
                ? (BuildingShell.Instance != null && BuildingShell.Instance.Showing ? "건물 투시 중 · 초록 기둥 = 계단" : "건물 밖")
                : m_ExitGuide && exit >= 0
                ? (detail ? string.Format("비상구({0})까지 {1:0} m  ·  Exit {1:0} m", FloorPlanData.ExitName(exit), meters)
                          : string.Format("비상구 {0:0} m", meters))
                : "";

            // Direction of the route ~2 m ahead, relative to where the wearer looks.
            m_TurnAngle = 0f;
            if (TaskTarget.HasValue && !guiding && !m_ExitGuide)
            {
                var to = TaskTarget.Value - m_Camera.transform.position; to.y = 0f;
                var fwd = m_Camera.transform.forward; fwd.y = 0f;
                if (to.sqrMagnitude > 0.01f && fwd.sqrMagnitude > 0.01f) m_TurnAngle = Vector3.SignedAngle(fwd, to, Vector3.up);
            }
            else if (RouteMap.Count >= 2)
            {
                // Room / exit guidance: from the wearer's spot and heading on the 2D plan to the route ~2 m ahead
                // on the plan (heading: clockwise from the plan's up, like the plan's "me" arrow).
                var ahead = MapPointAlong(RouteMap, 2f * m_PixelsPerMeter);
                var d = ahead - here;
                if (d.sqrMagnitude > 1e-4f)
                {
                    float bearing = Mathf.Atan2(d.x, -d.y) * Mathf.Rad2Deg;
                    m_TurnAngle = Mathf.DeltaAngle(CurrentMapHeading, bearing);
                }
            }
            else if (m_Path.Count >= 2)
            {
                var target = PointAt(Mathf.Min(2f, m_PathCum[m_PathCum.Count - 1]));
                var to = target - m_Camera.transform.position; to.y = 0f;
                var fwd = m_Camera.transform.forward; fwd.y = 0f;
                if (to.sqrMagnitude > 0.01f && fwd.sqrMagnitude > 0.01f) m_TurnAngle = Vector3.SignedAngle(fwd, to, Vector3.up);
            }
        }

        static float Length(List<Vector2> pts)
        {
            float s = 0f;
            for (int i = 1; i < pts.Count; i++) s += (pts[i] - pts[i - 1]).magnitude;
            return s;
        }

        static Vector2 MapPointAlong(List<Vector2> pts, float s)
        {
            for (int i = 1; i < pts.Count; i++)
            {
                float seg = (pts[i] - pts[i - 1]).magnitude;
                if (s <= seg) return Vector2.Lerp(pts[i - 1], pts[i], seg > 1e-4f ? s / seg : 0f);
                s -= seg;
            }
            return pts[pts.Count - 1];
        }

        Vector3 PointAt(float s)
        {
            for (int i = 1; i < m_Path.Count; i++)
            {
                if (s <= m_PathCum[i])
                {
                    float seg = m_PathCum[i] - m_PathCum[i - 1];
                    return Vector3.Lerp(m_Path[i - 1], m_Path[i], seg > 1e-4f ? (s - m_PathCum[i - 1]) / seg : 0f);
                }
            }
            return m_Path[m_Path.Count - 1];
        }

        Vector3 DirectionAt(float s)
        {
            for (int i = 1; i < m_Path.Count; i++)
                if (s <= m_PathCum[i]) return (m_Path[i] - m_Path[i - 1]).normalized;
            return m_Path.Count >= 2 ? (m_Path[m_Path.Count - 1] - m_Path[m_Path.Count - 2]).normalized : Vector3.forward;
        }

        void UpdateArrows()
        {
            int used = 0;
            if (m_Path.Count >= 2)
            {
                float total = Mathf.Min(m_PathCum[m_PathCum.Count - 1], DetailView ? m_ArrowRange : k_SimpleArrowRange);
                float phase = Mathf.Repeat(Time.time * m_ArrowSpeed, m_ArrowSpacing);
                for (float s = 0.6f + phase; s < total - 0.2f; s += m_ArrowSpacing)
                {
                    if (used >= m_ArrowPool.Count) m_ArrowPool.Add(MakeArrow());
                    var t = m_ArrowPool[used++];
                    t.gameObject.SetActive(true);
                    var dir = DirectionAt(s); dir.y = 0f;
                    if (dir.sqrMagnitude < 1e-6f) dir = Vector3.forward;
                    t.SetPositionAndRotation(PointAt(s), Quaternion.LookRotation(Vector3.down, dir.normalized));
                    float a = Mathf.Clamp01((s - 0.6f) / 0.8f) * Mathf.Clamp01((total - s) / 2f);
                    var c = m_ArrowColor; c.a *= Mathf.Lerp(0.25f, 1f, a);
                    t.GetComponent<MeshRenderer>().material.color = c;
                }
            }
            for (int i = used; i < m_ArrowPool.Count; i++) m_ArrowPool[i].gameObject.SetActive(false);
        }

        Transform MakeArrow()
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Quad);
            go.name = "RouteArrow";
            Destroy(go.GetComponent<Collider>());
            go.transform.SetParent(m_Root, false);
            go.transform.localScale = Vector3.one * m_ArrowSize;
            var mr = go.GetComponent<MeshRenderer>();
            mr.sharedMaterial = m_ArrowMat;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            return go.transform;
        }

        // ---- guide panel (replaces the phone's screen overlay: HoloLens has no screen) --------------

        void CreatePanel()
        {
            m_Panel = new GameObject("GuidePanel").transform;
            m_Panel.SetParent(transform, false);
            m_PanelText = Label("", Vector3.zero, Color.white, 0.03f, false, m_Panel);
            m_PanelText.transform.localPosition = new Vector3(0f, -0.03f, 0f);
            m_PanelText.richText = true;

            var arrow = GameObject.CreatePrimitive(PrimitiveType.Quad);
            arrow.name = "TurnArrow";
            Destroy(arrow.GetComponent<Collider>());
            arrow.transform.SetParent(m_Panel, false);
            arrow.transform.localPosition = new Vector3(0f, 0.09f, 0f);
            arrow.transform.localScale = Vector3.one * 0.09f;
            var mr = arrow.GetComponent<MeshRenderer>();
            mr.sharedMaterial = m_ArrowMat;
            mr.material.color = m_ArrowColor;
            m_PanelArrow = arrow.transform;
            if (m_Camera != null) m_Panel.position = m_Camera.transform.position + m_Camera.transform.forward * m_PanelDistance;
        }

        void UpdatePanel()
        {
            if (m_Panel == null || m_Camera == null) return;
            if (m_Panel.gameObject.activeSelf == PanelHidden) m_Panel.gameObject.SetActive(!PanelHidden);
            if (PanelHidden) return;
            var cam = m_Camera.transform;
            var fwd = Vector3.ProjectOnPlane(cam.forward, Vector3.up);
            if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.ProjectOnPlane(cam.up, Vector3.up);
            fwd.Normalize();
            // Lazy follow: stays low in the view and drifts after the head instead of being glued to it.
            var target = cam.position + fwd * m_PanelDistance + Vector3.down * (DetailView ? m_PanelDrop : k_SimplePanelDrop);
            m_Panel.position = Vector3.Lerp(m_Panel.position, target, 1f - Mathf.Exp(-m_PanelFollow * Time.deltaTime));
            m_Panel.rotation = Quaternion.LookRotation(m_Panel.position - cam.position, Vector3.up);

            if (!m_Anchored) { m_PanelText.text = "위치 맞추는 중...\nAnchoring...\n<size=40><color=#909090>" + BuildTag + "</color></size>"; m_PanelArrow.gameObject.SetActive(false); return; }
            bool task = !Guiding && !m_ExitGuide && (TaskTarget.HasValue || !string.IsNullOrEmpty(TaskNote));
            m_PanelText.text = m_RoomLine
                + (task ? "\n" + TaskNote : "\n<color=#40FF70>" + m_ExitLine + "</color>")
                + (string.IsNullOrEmpty(SensingNote) || !DetailView ? "" : "\n<size=40><color=#A0D8FF>" + SensingNote + "</color></size>");
            if (Time.time > m_CalibNoteUntil) { CalibrationNote = ""; m_CalibNoteUntil = float.MaxValue; }
            // The first-run hint ("mark one" at the start spot) is done once the plan is placed from two points.
            if (m_TwoPoint && CalibrationNote.StartsWith("위치 맞추기:")) CalibrationNote = "";
            if (!string.IsNullOrEmpty(CalibrationNote)) m_PanelText.text += "\n<color=#FFB040>" + CalibrationNote + "</color>";
            if (!string.IsNullOrEmpty(BuildingNote) && DetailView) m_PanelText.text += "\n<size=40><color=#FFD890>" + BuildingNote + "</color></size>";
            if (!string.IsNullOrEmpty(VoiceNote)) m_PanelText.text += "\n<size=40><color=#FF9090>음성: " + VoiceNote + "</color></size>";
            if (!string.IsNullOrEmpty(ScanNote)) m_PanelText.text += "\n<size=40><color=#90FFB0>문 찾기: " + ScanNote + "</color></size>";
            if (Time.time < m_NoticeUntil) m_PanelText.text += "\n<size=44><color=#B0FF70>" + m_Notice + "</color></size>";
            if (Time.time < m_HeardUntil) m_PanelText.text += "\n<size=40><color=#80E0FF>들음: " + m_HeardNote + "</color></size>";
            if (DetailView) m_PanelText.text += "\n<size=34><color=#909090>" + BuildTag + "</color></size>";

            bool show = ((Guiding || m_ExitGuide) && m_Path.Count >= 2) || (!Guiding && !m_ExitGuide && TaskTarget.HasValue) || (!task && m_Visible && m_Path.Count >= 2);
            m_PanelArrow.gameObject.SetActive(show);
            if (show)
            {
                // Chevron points up = straight ahead; tilt it toward the route, point down when it is behind.
                float a = Mathf.Abs(m_TurnAngle) > 140f ? 180f : Mathf.Clamp(m_TurnAngle, -120f, 120f);
                m_PanelArrow.localRotation = Quaternion.Euler(0f, 0f, -a);
            }
        }

        // ---- textures -----------------------------------------------------------------------------

        static Texture2D MakeDashTexture()
        {
            var tex = new Texture2D(32, 4, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Bilinear };
            for (int y = 0; y < 4; y++)
            for (int x = 0; x < 32; x++)
                tex.SetPixel(x, y, new Color(1f, 1f, 1f, x < 18 ? 1f : 0f));
            tex.Apply();
            return tex;
        }

        static Texture2D MakeChevronTexture(int size)
        {
            // "^" chevron pointing to the texture top.
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
            var apex = new Vector2(size * 0.5f, size * 0.85f);
            var left = new Vector2(size * 0.08f, size * 0.35f);
            var right = new Vector2(size * 0.92f, size * 0.35f);
            float half = size * 0.09f;
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                var p = new Vector2(x + 0.5f, y + 0.5f);
                float d = Mathf.Min(SegDist(p, left, apex), SegDist(p, right, apex));
                tex.SetPixel(x, y, new Color(1f, 1f, 1f, Mathf.Clamp01(half - d + 0.5f)));
            }
            tex.Apply();
            return tex;
        }

        static float SegDist(Vector2 p, Vector2 a, Vector2 b)
        {
            var ab = b - a;
            float t = Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude);
            return Vector2.Distance(p, a + t * ab);
        }

        void OnDestroy()
        {
            if (m_DashMat != null) Destroy(m_DashMat.mainTexture);
            if (m_ArrowMat != null) Destroy(m_ArrowMat.mainTexture);
            Destroy(m_DashMat); Destroy(m_SolidMat); Destroy(m_ArrowMat);
        }
    }
}
