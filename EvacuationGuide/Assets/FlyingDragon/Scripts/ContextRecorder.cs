using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace FlyingDragon
{
    /// <summary>
    /// The glasses' memory: everything the wearer does and sees is written down as one event per line,
    /// so an LLM on the server can later judge what to tell them.
    ///
    /// - Every event: {"seq","t","session","type", where (floor, room, map x/y, heading), ...fields}.
    /// - Always saved on the device: Application.persistentDataPath/Context/&lt;session&gt;.jsonl.
    /// - When StreamingAssets/context_server.txt holds a ws:// address, events also go to the server in
    ///   batches: {"type":"context","reqId","session","snapshot":{current state},"events":[...]}.
    ///   Without a connection they wait in memory and go when the link comes back.
    ///
    /// Recorded here: session start, alignment gained/lost, floor change, position (when moved or turned,
    /// plus a heartbeat), standing near a found door (and how long), looking at a door.
    /// Other scripts add their own events with ContextRecorder.Log: door stickers read (DoorTagScanner),
    /// checklist results (InspectionChecklist), voice commands heard (VoiceCommands).
    /// </summary>
    public class ContextRecorder : MonoBehaviour
    {
        public static ContextRecorder Instance { get; private set; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureInScene()
        {
            if (FindObjectOfType<ContextRecorder>() != null) return;
            if (FindObjectOfType<FloorGuide>() == null) return;
            new GameObject("ContextRecorder").AddComponent<ContextRecorder>();
        }

        [Header("Position")]
        [SerializeField] float m_PoseMoveMeters = 0.7f;
        [SerializeField] float m_PoseTurnDegrees = 30f;
        [SerializeField] float m_PoseHeartbeat = 15f;

        [Header("Doors")]
        [Tooltip("Standing within this distance (m) of a found door counts as being at it.")]
        [SerializeField] float m_NearDoorMeters = 1.5f;
        [Tooltip("Looking within this angle of a door, closer than LookRange, for LookSeconds = looking at it.")]
        [SerializeField] float m_LookAngle = 12f;
        [SerializeField] float m_LookRange = 5f;
        [SerializeField] float m_LookSeconds = 1.2f;

        [Header("Server")]
        [SerializeField] float m_SendInterval = 2f;
        [SerializeField] float m_SnapshotHeartbeat = 10f;
        [SerializeField] int m_MaxWaiting = 5000;

        public string Session { get; private set; }
        public string FilePath { get; private set; }
        public int Count { get; private set; }
        public int Sent { get; private set; }
        public string ServerUrl { get; private set; } = "";
        /// <summary>Link state for the wearer: off / connecting / connected / error.</summary>
        public string Link { get; private set; } = "서버 없음 (기기에만 저장)";
        public string LastEvent { get; private set; } = "";
        public int Waiting { get { lock (m_Lock) return m_Outbox.Count; } }

        FloorGuide m_Guide;
        int m_Seq;
        readonly StringBuilder m_FileBuffer = new StringBuilder();
        float m_NextFlush;

        // where the wearer is (refreshed every frame, attached to every event)
        bool m_Anchored;
        bool m_Placed;                   // the plan has a real pose (marked / QR / restored), not the start guess
        string m_Floor = "", m_Room = "";
        Vector2 m_Map;
        float m_Heading;

        // position sampling
        bool m_HavePose;
        Vector2 m_PoseMap;
        float m_PoseHeading, m_PoseAt;

        // doors
        DoorTagScanner.Door m_NearDoor;
        float m_NearSince;
        DoorTagScanner.Door m_LookDoor, m_LookedDoor;
        float m_LookSince, m_LookLostAt;

        // server
        readonly object m_Lock = new object();
        readonly List<string> m_Outbox = new List<string>();
        readonly ConcurrentQueue<object> m_Wire = new ConcurrentQueue<object>();   // string = text frame, byte[] = binary
        readonly ConcurrentQueue<string> m_SpeechAnswers = new ConcurrentQueue<string>();
        readonly ConcurrentQueue<string> m_Notices = new ConcurrentQueue<string>();   // PC results pushed by the server
        int m_SpeechReq;
        volatile bool m_Connected;
        bool m_ShownConnected;
        volatile string m_LinkNote = "";
        CancellationTokenSource m_Cancel;
        string[] m_Urls;
        /// <summary>The address the link is up on (one of the file's lines).</summary>
        public string ConnectedUrl { get; private set; } = "";
        float m_NextSend, m_LastSnapshotAt;
        int m_Req;
        // One batch is on its way at a time. Its events stay at the head of m_Outbox until the server answers
        // with the same reqId; if the link drops first they are sent again (the server skips doubles by seq).
        string m_FlightId;               // reqId waiting for an answer, null = none (under m_Lock)
        int m_FlightCount;               // how many events at the head of m_Outbox belong to it
        int m_FlightErrors;              // times in a row the server refused the batch at the head
        readonly System.Diagnostics.Stopwatch m_FlightClock = new System.Diagnostics.Stopwatch();
        volatile bool m_DropLink;        // no answer in time: the link is dead, connect again
        const float k_AckTimeout = 10f;
        const int k_MaxRefusals = 5;

        void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(this); return; }
            Instance = this;
            Session = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            try
            {
                var dir = Path.Combine(Application.persistentDataPath, "Context");
                Directory.CreateDirectory(dir);
                FilePath = Path.Combine(dir, Session + ".jsonl");
            }
            catch (Exception e) { Debug.LogWarning("Context: no folder: " + e.Message); }
            ReadServerUrl();
        }

        void Start()
        {
            m_Guide = FindObjectOfType<FloorGuide>();
            RefreshWhere();
            Log("session_start", "device", SystemInfo.deviceModel, "app", Application.version, "server", ServerUrl);
            if (!string.IsNullOrEmpty(ServerUrl))
            {
                m_Cancel = new CancellationTokenSource();
                var urls = m_Urls ?? new[] { ServerUrl };
                var token = m_Cancel.Token;
                Task.Run(() => SocketLoop(urls, token));
            }
        }

        void OnDestroy()
        {
            if (Instance == this)
            {
                Log("session_end", "events", Count);
                Flush();
                Instance = null;
            }
            m_Cancel?.Cancel();
        }

        void OnApplicationPause(bool paused) { if (paused) Flush(); }
        void OnApplicationQuit() { Flush(); }

        // ---- logging --------------------------------------------------------------------------------

        /// <summary>
        /// Record one event. Fields come in name/value pairs: Log("check_result", "item", id, "result", "잠김").
        /// Values: string, bool, int, float, Vector2 (written as [x,y]) or null.
        /// </summary>
        public static void Log(string type, params object[] fields)
        {
            var me = Instance;
            if (me == null) return;
            me.Write(type, fields);
        }

        void Write(string type, object[] fields)
        {
            var sb = new StringBuilder(256);
            sb.Append("{\"seq\":").Append(++m_Seq);
            sb.Append(",\"t\":"); Str(sb, DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture));
            sb.Append(",\"session\":"); Str(sb, Session);
            sb.Append(",\"type\":"); Str(sb, type);
            sb.Append(",\"aligned\":").Append(m_Anchored ? "true" : "false");
            sb.Append(",\"placed\":").Append(m_Placed ? "true" : "false");
            if (PositionGuard.Instance != null && PositionGuard.Instance.Slipped) sb.Append(",\"slipM\":").Append(PositionGuard.Instance.SlipMeters.ToString("0.0", CultureInfo.InvariantCulture));
            if (PositionGuard.Instance != null && PositionGuard.Instance.Auto) sb.Append(",\"autoFixed\":true");
            if (m_Anchored)
            {
                sb.Append(",\"floor\":"); Str(sb, m_Floor);
                sb.Append(",\"room\":"); Str(sb, m_Room);
                sb.Append(",\"map\":"); Value(sb, m_Map);
                sb.Append(",\"heading\":").Append(Mathf.Repeat(m_Heading, 360f).ToString("0", CultureInfo.InvariantCulture));
            }
            if (fields != null)
                for (int i = 0; i + 1 < fields.Length; i += 2)
                {
                    sb.Append(','); Str(sb, Convert.ToString(fields[i], CultureInfo.InvariantCulture)); sb.Append(':');
                    Value(sb, fields[i + 1]);
                }
            sb.Append('}');
            var line = sb.ToString();

            Count++;
            LastEvent = type;
            m_FileBuffer.Append(line).Append('\n');
            if (!string.IsNullOrEmpty(ServerUrl))
                lock (m_Lock)
                {
                    m_Outbox.Add(line);
                    int over = m_Outbox.Count - m_MaxWaiting;
                    if (over > 0)
                    {
                        m_Outbox.RemoveRange(0, over);
                        m_FlightCount = Mathf.Max(0, m_FlightCount - over);
                    }
                }
        }

        void Flush()
        {
            if (m_FileBuffer.Length == 0 || FilePath == null) return;
            try { File.AppendAllText(FilePath, m_FileBuffer.ToString(), new UTF8Encoding(false)); }
            catch (Exception e) { Debug.LogWarning("Context: not saved: " + e.Message); }
            m_FileBuffer.Length = 0;
        }

        // ---- watching the wearer -------------------------------------------------------------------

        void Update()
        {
            if (m_Guide == null) m_Guide = FindObjectOfType<FloorGuide>();
            if (m_Guide == null) return;

            bool wasAnchored = m_Anchored, wasPlaced = m_Placed;
            string wasFloor = m_Floor;
            RefreshWhere();
            if (m_Anchored != wasAnchored) Log(m_Anchored ? "aligned" : "align_lost");
            if (m_Placed != wasPlaced) Log(m_Placed ? "placed" : "place_lost");
            if (m_Anchored && wasAnchored && m_Floor != wasFloor) Log("floor_changed", "from", wasFloor, "to", m_Floor);

            if (m_Anchored)
            {
                SamplePose();
                WatchDoors();
            }

            if (Time.unscaledTime >= m_NextFlush) { m_NextFlush = Time.unscaledTime + 1f; Flush(); }
            if (!string.IsNullOrEmpty(ServerUrl) && Time.unscaledTime >= m_NextSend)
            {
                m_NextSend = Time.unscaledTime + m_SendInterval;
                SendBatch();
            }
            if (!string.IsNullOrEmpty(ServerUrl) && m_Connected != m_ShownConnected)
            {
                // tell the wearer once when the link comes up or drops
                m_ShownConnected = m_Connected;
                m_Guide.ShowHeard(m_Connected ? "상황 기록: 서버에 연결됐어요 (" + ConnectedUrl + ")" : "상황 기록: 서버 연결이 끊겼어요 · 기기에 계속 저장해요");
                Log(m_Connected ? "server_connected" : "server_lost", "url", ConnectedUrl);
            }
            while (m_Notices.TryDequeue(out var notice))
            {
                // a door the PC saw in the video: "@door|<floor>|<x>|<y>|<dx>|<dy>" (plan px, direction on the plan)
                if (notice.StartsWith("@door|", StringComparison.Ordinal))
                {
                    var f = notice.Split('|');
                    var inv = CultureInfo.InvariantCulture;
                    if (f.Length >= 6 && DoorTagScanner.Instance != null
                        && float.TryParse(f[2], NumberStyles.Float, inv, out float x) && float.TryParse(f[3], NumberStyles.Float, inv, out float y)
                        && float.TryParse(f[4], NumberStyles.Float, inv, out float dx) && float.TryParse(f[5], NumberStyles.Float, inv, out float dy))
                    {
                        Vector2? hit = null;
                        if (f.Length >= 8 && float.TryParse(f[6], NumberStyles.Float, inv, out float hx) && float.TryParse(f[7], NumberStyles.Float, inv, out float hy))
                            hit = new Vector2(hx, hy);
                        DoorTagScanner.Instance.FromVideo(f[1], new Vector2(x, y), new Vector2(dx, dy), hit);
                        Log("pc_door", "floor", f[1], "from", new Vector2(x, y), "dir", new Vector2(dx, dy), "hit", hit.HasValue ? (object)hit.Value : null);
                    }
                    continue;
                }
                // a result the PC worked out (e.g. the camera's lock check): show it, say it, keep it in the record
                m_Guide.ShowNotice(notice);
                if (VoiceFeedback.Instance != null)
                    VoiceFeedback.Instance.Say(notice, "Camera check result is ready. Please look at the panel.");
                Log("pc_notice", "text", notice);
            }
            if (!string.IsNullOrEmpty(ServerUrl))
                Link = m_Connected ? "서버 연결됨 (" + ConnectedUrl + ")" :(string.IsNullOrEmpty(m_LinkNote) ? "서버 연결 중" : m_LinkNote);
        }

        void RefreshWhere()
        {
            if (m_Guide == null) { m_Anchored = m_Placed = false; return; }
            m_Anchored = m_Guide.Anchored;
            var calibration = BuildingCalibration.Instance;
            m_Placed = calibration != null ? calibration.Placed : m_Guide.TwoPointCalibrated;
            m_Floor = m_Guide.FloorName ?? "";
            if (!m_Anchored) return;
            m_Map = m_Guide.CurrentMapPosition;
            m_Heading = m_Guide.CurrentMapHeading;
            m_Room = "";
            try
            {
                int r = FloorPlanData.RoomAt(m_Map);
                if (r >= 0) m_Room = FloorPlanData.Rooms[r].Name;
            }
            catch (Exception) { }
        }

        void SamplePose()
        {
            float ppm = Mathf.Max(1f, FloorPlanData.MapPixelsPerMeter);
            bool due = !m_HavePose
                || Vector2.Distance(m_Map, m_PoseMap) / ppm >= m_PoseMoveMeters
                || Mathf.Abs(Mathf.DeltaAngle(m_Heading, m_PoseHeading)) >= m_PoseTurnDegrees
                || Time.unscaledTime - m_PoseAt >= m_PoseHeartbeat;
            if (!due) return;
            float moved = m_HavePose ? Vector2.Distance(m_Map, m_PoseMap) / ppm : 0f;
            m_HavePose = true; m_PoseMap = m_Map; m_PoseHeading = m_Heading; m_PoseAt = Time.unscaledTime;
            Log("pose", "movedM", moved);
        }

        void WatchDoors()
        {
            var scanner = DoorTagScanner.Instance;
            var cam = m_Guide.ViewCamera;
            if (scanner == null) return;
            float ppm = Mathf.Max(1f, FloorPlanData.MapPixelsPerMeter);

            // nearest found door on this floor
            DoorTagScanner.Door nearest = null; float nearestM = float.MaxValue;
            // door straight ahead
            DoorTagScanner.Door ahead = null; float aheadAngle = m_LookAngle;
            Vector3 eye = cam != null ? cam.transform.position : Vector3.zero;
            Vector3 fwd = cam != null ? Vector3.ProjectOnPlane(cam.transform.forward, Vector3.up) : Vector3.forward;

            foreach (var d in scanner.DoorsOn(m_Floor))
            {
                var dm = new Vector2(d.x, d.y);
                float m = Vector2.Distance(m_Map, dm) / ppm;
                if (m < nearestM) { nearestM = m; nearest = d; }
                if (cam != null && m <= m_LookRange && fwd.sqrMagnitude > 1e-4f)
                {
                    var to = Vector3.ProjectOnPlane(m_Guide.MapToWorld(dm, 0f) - eye, Vector3.up);
                    if (to.sqrMagnitude < 1e-4f) continue;
                    float a = Vector3.Angle(fwd, to);
                    if (a < aheadAngle) { aheadAngle = a; ahead = d; }
                }
            }

            // standing at a door (hysteresis: leave at 1.4x the radius)
            if (m_NearDoor != null && (nearest != m_NearDoor || nearestM > m_NearDoorMeters * 1.4f))
            {
                Log("door_left", "door", m_NearDoor.name, "doorId", m_NearDoor.uid,
                    "seconds", Time.unscaledTime - m_NearSince, "result", ResultOf(m_NearDoor));
                m_NearDoor = null;
            }
            if (m_NearDoor == null && nearest != null && nearestM <= m_NearDoorMeters && PositionGuard.TrustNow)
            {
                m_NearDoor = nearest; m_NearSince = Time.unscaledTime;
                Log("door_near", "door", nearest.name, "doorId", nearest.uid, "distM", nearestM,
                    "tagged", nearest.tagged, "result", ResultOf(nearest));
            }

            // looking at a door for a moment (once per look; looking away for 1 s ends it)
            if (ahead != m_LookDoor)
            {
                if (ahead == null && m_LookDoor != null && Time.unscaledTime - m_LookLostAt < 1f) return;
                m_LookDoor = ahead; m_LookSince = Time.unscaledTime;
                if (ahead == null) m_LookedDoor = null;
            }
            if (ahead != null) m_LookLostAt = Time.unscaledTime;
            if (m_LookDoor != null && m_LookDoor != m_LookedDoor && Time.unscaledTime - m_LookSince >= m_LookSeconds && PositionGuard.TrustNow)
            {
                m_LookedDoor = m_LookDoor;
                float m = Vector2.Distance(m_Map, new Vector2(m_LookDoor.x, m_LookDoor.y)) / ppm;
                Log("door_look", "door", m_LookDoor.name, "doorId", m_LookDoor.uid, "distM", m,
                    "result", ResultOf(m_LookDoor));
            }
        }

        /// <summary>The checklist result for a found door: 잠김 / 열림 / 건너뜀 / 미확인, or "" when not on the list.</summary>
        static string ResultOf(DoorTagScanner.Door d)
        {
            var c = FindChecklist();
            if (c == null || d == null) return "";
            int i = c.IndexOfDoor(d);
            if (i < 0) return "";
            switch (c.ItemStatus(i))
            {
                case InspectionChecklist.Status.Pass: return c.PassLabel;
                case InspectionChecklist.Status.Fail: return c.FailLabel;
                case InspectionChecklist.Status.Skipped: return "건너뜀";
                default: return "미확인";
            }
        }

        static InspectionChecklist s_Checklist;
        static InspectionChecklist FindChecklist()
        {
            if (s_Checklist == null) s_Checklist = FindObjectOfType<InspectionChecklist>();
            return s_Checklist;
        }

        // ---- server ---------------------------------------------------------------------------------

        void ReadServerUrl()
        {
            try
            {
                var path = Path.Combine(Application.streamingAssetsPath, "context_server.txt");
                if (!File.Exists(path)) return;
                // Several lines = several ways to reach the same server (USB cable, Wi-Fi): tried in turn.
                var urls = new List<string>();
                foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    if (line.StartsWith("ws://") || line.StartsWith("wss://")) urls.Add(line);
                }
                if (urls.Count > 0) { m_Urls = urls.ToArray(); ServerUrl = string.Join(" | ", m_Urls); Link = "서버 연결 중"; }
            }
            catch (Exception e) { Debug.LogWarning("Context: server address not read: " + e.Message); }
        }

        void SendBatch()
        {
            if (!m_Connected) return;
            List<string> events;
            string id;
            lock (m_Lock)
            {
                if (m_FlightId != null)
                {
                    if (m_FlightClock.Elapsed.TotalSeconds > k_AckTimeout) m_DropLink = true;
                    return;
                }
                if (m_Outbox.Count == 0 && Time.unscaledTime - m_LastSnapshotAt < m_SnapshotHeartbeat) return;
                int n = Mathf.Min(m_Outbox.Count, 200);
                events = m_Outbox.GetRange(0, n);
                id = m_FlightId = "ctx-" + (++m_Req);
                m_FlightCount = n;
                m_FlightClock.Restart();
            }
            m_LastSnapshotAt = Time.unscaledTime;
            var sb = new StringBuilder(1024);
            sb.Append("{\"type\":\"context\",\"reqId\":"); Str(sb, id);
            sb.Append(",\"session\":"); Str(sb, Session);
            sb.Append(",\"snapshot\":").Append(Snapshot());
            sb.Append(",\"events\":[").Append(string.Join(",", events)).Append("]}");
            m_Wire.Enqueue(sb.ToString());
        }

        /// <summary>The server answered a batch: stored → forget its events; refused → keep them and try again.</summary>
        void OnAnswer(string json)
        {
            Answer a;
            try { a = JsonUtility.FromJson<Answer>(json); } catch (Exception) { return; }
            if (a == null || string.IsNullOrEmpty(a.reqId)) return;
            if (a.reqId.StartsWith("voice-", StringComparison.Ordinal)) { m_SpeechAnswers.Enqueue(json); return; }
            if (a.reqId.StartsWith("notice-", StringComparison.Ordinal))
            {
                try
                {
                    var n = JsonUtility.FromJson<NoticeMsg>(json);
                    if (n?.actions != null)
                        foreach (var act in n.actions)
                            if (act != null && act.kind == "say" && !string.IsNullOrEmpty(act.text)) m_Notices.Enqueue(act.text);
                }
                catch (Exception) { }
                return;
            }
            lock (m_Lock)
            {
                if (a.reqId != m_FlightId) return;
                m_FlightId = null;
                if (a.type == "error" && ++m_FlightErrors < k_MaxRefusals) return;
                // refused again and again: let it go so the rest gets through (the device file still has it)
                if (a.type == "error") Debug.LogWarning("Context: server refused " + m_FlightCount + " event(s): " + a.code);
                else Sent += m_FlightCount;
                m_FlightErrors = 0;
                m_Outbox.RemoveRange(0, Mathf.Min(m_FlightCount, m_Outbox.Count));
                m_FlightCount = 0;
            }
        }

        /// <summary>True while the link to the server is up.</summary>
        public bool Connected => m_Connected;

        /// <summary>
        /// Send one spoken utterance (PCM16 little-endian mono) for the server's speech recognition.
        /// The answer comes back through TryTakeSpeechAnswer. False when there is no link.
        /// </summary>
        public bool SendSpeech(byte[] pcm16, int sampleRate)
        {
            if (!m_Connected || pcm16 == null || pcm16.Length == 0) return false;
            var id = "voice-" + (++m_SpeechReq);
            m_Wire.Enqueue("{\"type\":\"audio_start\",\"reqId\":\"" + id + "\",\"sampleRate\":" + sampleRate + "}");
            const int chunk = 32000;                       // 1 s at 16 kHz
            for (int i = 0; i < pcm16.Length; i += chunk)
            {
                var part = new byte[Mathf.Min(chunk, pcm16.Length - i)];
                Buffer.BlockCopy(pcm16, i, part, 0, part.Length);
                m_Wire.Enqueue(part);
            }
            m_Wire.Enqueue("{\"type\":\"audio_end\",\"reqId\":\"" + id + "\"}");
            return true;
        }

        /// <summary>The server's answer (JSON) to an utterance sent with SendSpeech, if one has come.</summary>
        public bool TryTakeSpeechAnswer(out string json) => m_SpeechAnswers.TryDequeue(out json);

        // The link dropped: whatever was on its way counts as not sent.
        void ForgetFlight()
        {
            lock (m_Lock)
            {
                m_FlightId = null; m_FlightCount = 0;
                while (m_Wire.TryDequeue(out _)) { }
            }
        }

        [Serializable] class Answer { public string type; public string reqId; public string code; }
        [Serializable] class NoticeAction { public string kind; public string text; }
        [Serializable] class NoticeMsg { public string reqId; public NoticeAction[] actions; }

        /// <summary>The current state in one JSON object: where the wearer is and how the checklist stands.</summary>
        public string Snapshot()
        {
            var sb = new StringBuilder(512);
            sb.Append("{\"t\":"); Str(sb, DateTime.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture));
            sb.Append(",\"aligned\":").Append(m_Anchored ? "true" : "false");
            sb.Append(",\"placed\":").Append(m_Placed ? "true" : "false");
            if (PositionGuard.Instance != null && PositionGuard.Instance.Slipped) sb.Append(",\"slipM\":").Append(PositionGuard.Instance.SlipMeters.ToString("0.0", CultureInfo.InvariantCulture));
            if (PositionGuard.Instance != null && PositionGuard.Instance.Auto) sb.Append(",\"autoFixed\":true");
            sb.Append(",\"floor\":"); Str(sb, m_Floor);
            sb.Append(",\"room\":"); Str(sb, m_Room);
            sb.Append(",\"map\":"); Value(sb, m_Map);
            sb.Append(",\"heading\":").Append(Mathf.Repeat(m_Heading, 360f).ToString("0", CultureInfo.InvariantCulture));
            sb.Append(",\"nearDoor\":"); Str(sb, m_NearDoor != null ? m_NearDoor.name : null);
            var c = FindChecklist();
            if (c != null)
            {
                sb.Append(",\"checklist\":{\"title\":"); Str(sb, c.ChecklistTitle);
                sb.Append(",\"active\":").Append(c.Active ? "true" : "false");
                sb.Append(",\"total\":").Append(c.ItemCount);
                sb.Append(",\"pass\":").Append(c.PassCount);
                sb.Append(",\"fail\":").Append(c.FailCount);
                sb.Append(",\"skipped\":").Append(c.SkipCount);
                sb.Append(",\"pending\":").Append(c.PendingCount);
                sb.Append(",\"next\":"); Str(sb, c.CurrentItemTitle);
                sb.Append(",\"passLabel\":"); Str(sb, c.PassLabel);
                sb.Append(",\"failLabel\":"); Str(sb, c.FailLabel);
                sb.Append(",\"items\":[");
                for (int i = 0; i < c.ItemCount; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"id\":"); Str(sb, c.ItemId(i));
                    sb.Append(",\"title\":"); Str(sb, c.ItemTitle(i));
                    sb.Append(",\"status\":"); Str(sb, c.ItemStatus(i).ToString().ToLowerInvariant());
                    float m = c.DistanceTo(i);
                    if (m >= 0f) sb.Append(",\"distM\":").Append(m.ToString("0.0", CultureInfo.InvariantCulture));
                    sb.Append('}');
                }
                sb.Append("]}");
            }
            sb.Append('}');
            return sb.ToString();
        }

        async Task SocketLoop(string[] urls, CancellationToken ct)
        {
            int next = 0;
            while (!ct.IsCancellationRequested)
            {
                var url = urls[next % urls.Length];
                next++;
                using (var ws = new ClientWebSocket())
                {
                    try
                    {
                        m_LinkNote = "서버 연결 중: " + url;
                        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                        {
                            timeout.CancelAfter(5000);
                            await ws.ConnectAsync(new Uri(url), timeout.Token);
                        }
                        await SendText(ws, "{\"type\":\"hello\",\"reqId\":\"ctx-hello\",\"device\":\"hololens2\",\"room\":\"EVAC\"}", ct);
                        ForgetFlight();
                        m_DropLink = false;
                        m_Connected = true;
                        m_LinkNote = "";
                        ConnectedUrl = url;
                        next--;                              // if the link drops, try this address first again
                        var receive = ReceiveLoop(ws, ct);
                        while (!ct.IsCancellationRequested && !m_DropLink && !receive.IsCompleted && ws.State == WebSocketState.Open)
                        {
                            if (m_Wire.TryDequeue(out var msg))
                            {
                                if (msg is byte[] bin) await ws.SendAsync(new ArraySegment<byte>(bin), WebSocketMessageType.Binary, true, ct);
                                else await SendText(ws, (string)msg, ct);
                            }
                            else await Task.Delay(100, ct);
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                    catch (Exception e) { m_LinkNote = "서버 연결 안 됨 (" + url + "): " + e.GetType().Name; }
                    finally { m_Connected = false; ForgetFlight(); }
                }
                try { await Task.Delay(3000, ct); } catch (OperationCanceledException) { }
            }
        }

        static Task SendText(ClientWebSocket ws, string text, CancellationToken ct)
            => ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(text)), WebSocketMessageType.Text, true, ct);

        // Reads the server's answers: they confirm which events arrived. Its "say"/"card" actions are the next step.
        async Task ReceiveLoop(ClientWebSocket ws, CancellationToken ct)
        {
            var buf = new byte[8192];
            var msg = new MemoryStream();
            try
            {
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    var r = await ws.ReceiveAsync(new ArraySegment<byte>(buf), ct);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    msg.Write(buf, 0, r.Count);
                    if (!r.EndOfMessage) continue;
                    if (r.MessageType == WebSocketMessageType.Text) OnAnswer(Encoding.UTF8.GetString(msg.ToArray()));
                    msg.SetLength(0);
                }
            }
            catch (Exception) { }
        }

        // ---- JSON ---------------------------------------------------------------------------------

        static void Value(StringBuilder sb, object v)
        {
            switch (v)
            {
                case null: sb.Append("null"); break;
                case string s: Str(sb, s); break;
                case bool b: sb.Append(b ? "true" : "false"); break;
                case int i: sb.Append(i.ToString(CultureInfo.InvariantCulture)); break;
                case long l: sb.Append(l.ToString(CultureInfo.InvariantCulture)); break;
                case float f: sb.Append(float.IsNaN(f) || float.IsInfinity(f) ? "null" : f.ToString("0.##", CultureInfo.InvariantCulture)); break;
                case double d: sb.Append(double.IsNaN(d) || double.IsInfinity(d) ? "null" : d.ToString("0.##", CultureInfo.InvariantCulture)); break;
                case Vector2 p: sb.Append('[').Append(p.x.ToString("0", CultureInfo.InvariantCulture)).Append(',').Append(p.y.ToString("0", CultureInfo.InvariantCulture)).Append(']'); break;
                default: Str(sb, Convert.ToString(v, CultureInfo.InvariantCulture)); break;
            }
        }

        static void Str(StringBuilder sb, string s)
        {
            if (s == null) { sb.Append("null"); return; }
            sb.Append('"');
            foreach (char ch in s)
            {
                switch (ch)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (ch < 0x20) sb.Append("\\u").Append(((int)ch).ToString("x4"));
                        else sb.Append(ch);
                        break;
                }
            }
            sb.Append('"');
        }
    }
}
