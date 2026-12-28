// Thin-client link to the classroom server.
//  - socket I/O runs on background tasks; received text goes into a
//    ConcurrentQueue and is parsed/dispatched on the main thread in Update()
//  - everything sent goes through ONE outbox drained by one sender task, so audio
//    chunks can never overtake their audio_start / audio_end control messages
//  - reconnects forever with backoff; a silent link (no pong) is torn down
//  - every request gets a reqId and a local timeout so the UI never waits forever
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace HoloClassroom
{
    public class HoloClient : MonoBehaviour
    {
        [Tooltip("Holographic Remoting / Editor: the server runs on this PC, so localhost works. " +
                 "Device build: the laptop's IP.")]
        public string serverUrl = "ws://127.0.0.1:8765";
        [Tooltip("Used instead of serverUrl when the app runs on the HoloLens itself (laptop Wi-Fi IP).")]
        public string deviceServerUrl = "ws://10.0.0.172:8765";
        string Url;   // picked on the main thread in OnEnable (the connect loop runs on a worker)
        public string room = "DEMO";
        public float requestTimeout = 30f;
        public float pingInterval = 3f;
        public float silenceTimeout = 10f;

        public event Action<ServerMessage> MessageReceived;   // actions / error (main thread)
        public event Action<bool> ConnectionChanged;          // main thread
        public event Action<string> AudioStopped;             // reqId of the utterance the server ended (main thread)

        public bool Connected { get; private set; }
        public string ActiveUrl => string.IsNullOrEmpty(Url) ? (Application.isEditor ? serverUrl : deviceServerUrl) : Url;
        public float RttMs { get; private set; } = -1f;
        public int PendingCount => pending.Count;

        readonly ConcurrentQueue<string> inbox = new ConcurrentQueue<string>();
        readonly ConcurrentQueue<bool> stateChanges = new ConcurrentQueue<bool>();
        readonly ConcurrentQueue<(byte[] data, WebSocketMessageType kind)> outbox =
            new ConcurrentQueue<(byte[], WebSocketMessageType)>();
        readonly SemaphoreSlim outboxSignal = new SemaphoreSlim(0);
        readonly Dictionary<string, float> pending = new Dictionary<string, float>();   // reqId -> sent time
        readonly List<string> expired = new List<string>();

        ClientWebSocket ws;
        CancellationTokenSource cts;
        int nextId;
        float lastHeard, lastPing;

        // ------------------------------------------------------------ public requests
        public string Touch(string objectId, Vector3 userPos) =>
            Send(new TouchReq { objectId = objectId, userPos = new Vec3(userPos) }, r => ((TouchReq)r).reqId = Id());

        /// mode: null = the asset tag; "look" = the screen at this seat, for the camera to judge
        public string Photo(string objectId, string decoded, string imageBase64 = null, string mode = null) =>
            Send(new PhotoReq { objectId = objectId, decoded = decoded, image = imageBase64, mode = mode }, r => ((PhotoReq)r).reqId = Id());

        public string Utterance(string text, string gazeId, Vector3 userPos) =>
            Send(new UtteranceReq { text = text, gazeId = gazeId, userPos = new Vec3(userPos) }, r => ((UtteranceReq)r).reqId = Id());

        internal string OfflineLog(OfflineLogReq run) => Send(run, r => ((OfflineLogReq)r).reqId = Id());

        public string Near(string spot, string room = "") =>
            Send(new NearReq { spot = spot ?? "", room = room ?? "" }, r => ((NearReq)r).reqId = Id());

        /// Where the glasses are on the plan; no reply (dropped while not connected).
        public void Pose(string floor, Vector2 map, float heading, string room)
        {
            if (Connected)
                EnqueueText(JsonUtility.ToJson(new PoseReq { floor = floor, x = map.x, y = map.y, heading = heading, room = room ?? "" }));
        }

        public string ConfirmReply(string confirmId, bool accept) =>
            Send(new ConfirmReplyReq { confirmId = confirmId, accept = accept }, r => ((ConfirmReplyReq)r).reqId = Id());

        /// Start streaming one utterance; follow with SendAudio chunks and AudioEnd.
        public string AudioStart(int sampleRate, string gazeId, Vector3 userPos) =>
            Send(new AudioStartReq { sampleRate = sampleRate, gazeId = gazeId, userPos = new Vec3(userPos) },
                 r => ((AudioStartReq)r).reqId = Id());

        /// Raw PCM16 little-endian mono, sent as a binary frame.
        public void SendAudio(byte[] pcm16)
        {
            if (Connected) Enqueue(pcm16, WebSocketMessageType.Binary);
        }

        public void AudioEnd(string reqId, bool cancel = false)
        {
            if (cancel) pending.Remove(reqId);            // server sends no reply for a cancelled stream
            if (Connected) EnqueueText(JsonUtility.ToJson(new AudioEndReq { reqId = reqId, cancel = cancel }));
        }

        string Id() => $"u{++nextId}";

        string Send(object req, Action<object> assignId)
        {
            assignId(req);
            var json = JsonUtility.ToJson(req);
            var reqId = (string)req.GetType().GetField("reqId").GetValue(req);
            if (!Connected)
            {
                Deliver(new ServerMessage { type = "error", reqId = reqId, code = "offline", message = "서버에 연결되지 않았어요" });
                return reqId;
            }
            pending[reqId] = Time.realtimeSinceStartup;
            EnqueueText(json);
            return reqId;
        }

        void EnqueueText(string json) => Enqueue(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text);

        void Enqueue(byte[] data, WebSocketMessageType kind)
        {
            outbox.Enqueue((data, kind));
            outboxSignal.Release();
        }

        async Task SendLoop(ClientWebSocket socket, CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
                {
                    await outboxSignal.WaitAsync(ct);
                    if (outbox.TryDequeue(out var m))
                        await socket.SendAsync(new ArraySegment<byte>(m.data), m.kind, true, ct);
                }
            }
            catch (Exception e) when (!(e is OperationCanceledException))
            {
                Debug.LogWarning($"[HoloClient] send failed: {e.Message}");
                try { socket.Abort(); } catch { }        // let the receive loop notice and reconnect
            }
            catch (OperationCanceledException) { }
        }

        // ------------------------------------------------------------ lifecycle
        void OnEnable()
        {
            Url = Application.isEditor ? serverUrl : deviceServerUrl;
            cts = new CancellationTokenSource();
            _ = Task.Run(() => ConnectLoop(cts.Token));
        }

        void OnDisable()
        {
            cts?.Cancel();
            try { ws?.Abort(); } catch { }
            Connected = false;
        }

        async Task ConnectLoop(CancellationToken ct)
        {
            float backoff = 1f;
            while (!ct.IsCancellationRequested)
            {
                var socket = new ClientWebSocket();
                socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(10);
                try
                {
                    using (var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        connectTimeout.CancelAfter(TimeSpan.FromSeconds(5));
                        await socket.ConnectAsync(new Uri(Url), connectTimeout.Token);
                    }
                    while (outbox.TryDequeue(out _)) { }   // nothing stale from a previous link
                    while (outboxSignal.Wait(0)) { }       // keep semaphore count aligned with empty outbox
                    ws = socket;
                    backoff = 1f;
                    stateChanges.Enqueue(true);
                    using (var link = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        var sender = SendLoop(socket, link.Token);
                        try { await ReceiveLoop(socket, ct); }
                        finally { link.Cancel(); try { await sender; } catch { } }
                    }
                }
                catch (Exception e) when (!ct.IsCancellationRequested)
                {
                    Debug.Log($"[HoloClient] {Url}: {e.GetType().Name} {e.Message}");
                }
                catch { }
                finally
                {
                    if (ws == socket) { ws = null; stateChanges.Enqueue(false); }
                    socket.Dispose();
                }
                if (ct.IsCancellationRequested) break;
                try { await Task.Delay(TimeSpan.FromSeconds(backoff), ct); } catch { break; }
                backoff = Mathf.Min(backoff * 2f, 10f);
            }
        }

        async Task ReceiveLoop(ClientWebSocket socket, CancellationToken ct)
        {
            var buffer = new byte[16 * 1024];
            using (var ms = new MemoryStream())
            {
                while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    var r = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    ms.Write(buffer, 0, r.Count);
                    if (!r.EndOfMessage) continue;
                    inbox.Enqueue(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length));
                    ms.SetLength(0);
                }
            }
        }

        // ------------------------------------------------------------ main thread
        void Update()
        {
            float now = Time.realtimeSinceStartup;

            while (stateChanges.TryDequeue(out var up))
            {
                Connected = up;
                lastHeard = now;
                if (up) EnqueueText(JsonUtility.ToJson(new HelloReq { reqId = Id(), room = room, lang = Lang.Code }));
                else
                {
                    foreach (var id in new List<string>(pending.Keys))
                        Deliver(new ServerMessage { type = "error", reqId = id, code = "offline", message = "연결이 끊겼어요" });
                }
                Debug.Log(up ? $"[HoloClient] connected {Url}" : "[HoloClient] disconnected");
                ConnectionChanged?.Invoke(up);
            }

            while (inbox.TryDequeue(out var raw))
            {
                lastHeard = now;
                ServerMessage m;
                try { m = JsonUtility.FromJson<ServerMessage>(raw); }
                catch (Exception e) { Debug.LogWarning($"[HoloClient] bad message: {e.Message}\n{raw}"); continue; }
                if (m.type == "pong") { RttMs = (now - m.t) * 1000f; continue; }
                if (m.type == "audio_stop")
                {
                    if (m.cancel) pending.Remove(m.reqId);
                    else if (pending.ContainsKey(m.reqId)) pending[m.reqId] = now;   // the wait for the answer starts here
                    AudioStopped?.Invoke(m.reqId);
                    continue;
                }
                Deliver(m);
            }

            // local request timeouts
            expired.Clear();
            foreach (var kv in pending)
                if (now - kv.Value > requestTimeout) expired.Add(kv.Key);
            foreach (var id in expired)
                Deliver(new ServerMessage { type = "error", reqId = id, code = "timeout", message = "응답이 너무 늦어요" });

            // app-level heartbeat: measure RTT, and drop a link that went silent
            if (Connected && now - lastPing > pingInterval)
            {
                lastPing = now;
                EnqueueText(JsonUtility.ToJson(new PingReq { t = now }));
            }
            if (Connected && now - lastHeard > silenceTimeout)
            {
                Debug.LogWarning("[HoloClient] server silent, reconnecting");
                lastHeard = now;
                try { ws?.Abort(); } catch { }
            }
        }

        void Deliver(ServerMessage m)
        {
            if (!string.IsNullOrEmpty(m.reqId) && !pending.Remove(m.reqId) && m.type == "error" && m.code == "timeout")
                return;                                          // late duplicate of a local timeout
            if (m.type == "error") Debug.LogWarning($"[HoloClient] {m.reqId} {m.code}: {m.message}");
            MessageReceived?.Invoke(m);
        }
    }
}
