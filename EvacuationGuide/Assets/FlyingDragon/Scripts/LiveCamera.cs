using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
#if ENABLE_WINMD_SUPPORT
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Storage.Streams;
#endif

namespace FlyingDragon
{
    /// <summary>
    /// Live check: sends the photo/video camera's pictures (~10 a second, 960x540 JPEG) to the PC's live.py and
    /// speaks what it answers, one sentence per event ("301호 문 손잡이 잡음", "301호 문 열림", ...).
    /// The PC's address is the host of the ws:// lines in StreamingAssets/context_server.txt, port 8766.
    /// The camera is opened shared (read-only) so that recording a video keeps working; the sticker scanner
    /// (DoorTagScanner, photo camera) is turned off while this is on.
    /// </summary>
    public class LiveCamera : MonoBehaviour
    {
        public static LiveCamera Instance { get; private set; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureInScene()
        {
            if (FindObjectOfType<LiveCamera>() != null) return;
            new GameObject("LiveCamera").AddComponent<LiveCamera>();
        }

        const string k_OnKey = "Live.On";
        const int k_Port = 8766;
        const float k_Interval = 0.1f;          // s between pictures sent
        const int k_W = 960, k_H = 540;

        public bool On
        {
            get => PlayerPrefs.GetInt(k_OnKey, 1) == 1;
            set
            {
                PlayerPrefs.SetInt(k_OnKey, value ? 1 : 0);
                PlayerPrefs.Save();
                Note = value ? "켜는 중" : "꺼짐";
            }
        }

        /// <summary>For the menu: state in a few words.</summary>
        public string Note { get; private set; } = "꺼짐";
        public int Sent { get; private set; }
        public string LastSaid { get; private set; } = "";

        string[] m_Urls = new string[0];
        int m_Url;
        readonly ConcurrentQueue<string> m_Say = new ConcurrentQueue<string>();
        float m_NextSay;
        volatile bool m_Busy;
        volatile int m_Fails;
        float m_LastSend;

        // Room plates read by the PC: its number and box (0-1) in the picture taken at that time.
        readonly ConcurrentQueue<(string number, Rect box, DateTime when)> m_Plates = new ConcurrentQueue<(string, Rect, DateTime)>();
        // Where the head was lately (the picture's moment is looked up here when its plate comes back).
        readonly List<(DateTime when, Vector3 pos, Quaternion rot)> m_Poses = new List<(DateTime, Vector3, Quaternion)>();
        // The photo/video camera: horizontal field of view at 16:9, and the plate's width (both rough: the spot is
        // only used to put the wearer near the right door, see PositionGuard.OnPlate).
        const float k_HFov = 64.7f, k_PlateWidthM = 0.25f;

        void Awake()
        {
            if (Instance != null && Instance != this) { Destroy(gameObject); return; }
            Instance = this;
            DontDestroyOnLoad(gameObject);
            ReadUrls();
        }

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
            StopCamera();
        }

        void ReadUrls()
        {
            try
            {
                var path = Path.Combine(Application.streamingAssetsPath, "context_server.txt");
                if (!File.Exists(path)) return;
                var urls = new List<string>();
                foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
                {
                    var line = raw.Trim();
                    if (line.StartsWith("#") || !(line.StartsWith("ws://") || line.StartsWith("wss://"))) continue;
                    var u = new Uri(line);
                    urls.Add("http://" + u.Host + ":" + k_Port + "/frame");
                }
                m_Urls = urls.ToArray();
            }
            catch (Exception e) { Debug.LogWarning("Live: address not read: " + e.Message); }
        }

        void Update()
        {
            // The PC's sentences, one after another (each waits for the previous one to be spoken).
            if (Time.unscaledTime >= m_NextSay && m_Say.TryDequeue(out var s))
            {
                LastSaid = s;
                if (VoiceFeedback.Instance != null) VoiceFeedback.Instance.Say(s, "Camera: " + s);
                ContextRecorder.Log("live_say", "text", s);
                m_NextSay = Time.unscaledTime + 0.6f + s.Length / 7f;
            }
            var cam = Camera.main;
            if (cam != null)
            {
                var now = DateTime.Now;
                m_Poses.Add((now, cam.transform.position, cam.transform.rotation));
                while (m_Poses.Count > 0 && (now - m_Poses[0].when).TotalSeconds > 3) m_Poses.RemoveAt(0);
            }
            while (m_Plates.TryDequeue(out var p)) OnPlate(p.number, p.box, p.when);
            if (m_Urls.Length == 0) { Note = "PC 주소 없음 (context_server.txt)"; return; }
            if (On)
            {
                if (DoorTagScanner.Instance != null && DoorTagScanner.Instance.Scanning) DoorTagScanner.Instance.Scanning = false;
                StartCamera();
            }
            else StopCamera();
        }

        void OnPlate(string number, Rect box, DateTime when)
        {
            if (m_Poses.Count == 0) return;
            var pose = m_Poses[0];
            foreach (var p in m_Poses) if (Math.Abs((p.when - when).TotalSeconds) < Math.Abs((pose.when - when).TotalSeconds)) pose = p;
            if (Math.Abs((pose.when - when).TotalSeconds) > 0.5) return;   // too old to know where the head was
            float tanH = Mathf.Tan(k_HFov * 0.5f * Mathf.Deg2Rad), tanV = tanH * k_H / k_W;
            var dir = (pose.rot * new Vector3((box.center.x - 0.5f) * 2f * tanH, -(box.center.y - 0.5f) * 2f * tanV, 1f)).normalized;
            float dist = Mathf.Clamp(k_PlateWidthM / Mathf.Max(0.01f, box.width * 2f * tanH), 0.7f, 5f);
            var spot = pose.pos + dir * dist;
            bool moved = PositionGuard.Instance != null && PositionGuard.Instance.OnPlate(number, spot);
            ContextRecorder.Log("live_plate", "number", number, "distM", dist, "moved", moved);
        }

#if ENABLE_WINMD_SUPPORT
        MediaCapture m_Capture;
        MediaFrameReader m_Reader;
        bool m_Starting;
        float m_RetryAt;
        readonly HttpClient m_Http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };

        async void StartCamera()
        {
            if (m_Capture != null || m_Starting || Time.unscaledTime < m_RetryAt) return;
            m_Starting = true;
            Note = "카메라 켜는 중";
            try
            {
                var groups = await MediaFrameSourceGroup.FindAllAsync();
                MediaFrameSourceGroup group = null; MediaFrameSourceInfo info = null;
                foreach (var g in groups)
                    foreach (var i in g.SourceInfos)
                        if (i.SourceKind == MediaFrameSourceKind.Color && i.MediaStreamType == Windows.Media.Capture.MediaStreamType.VideoRecord)
                        { group = g; info = i; break; }
                if (group == null)
                    foreach (var g in groups)
                        foreach (var i in g.SourceInfos)
                            if (i.SourceKind == MediaFrameSourceKind.Color) { group = g; info = i; break; }
                if (group == null) throw new Exception("컬러 카메라 없음");

                var cap = new MediaCapture();
                try
                {
                    // Shared: video recording (and QR codes) keep working; the picture size is whatever runs.
                    await cap.InitializeAsync(new MediaCaptureInitializationSettings
                    {
                        SourceGroup = group, SharingMode = MediaCaptureSharingMode.SharedReadOnly,
                        MemoryPreference = MediaCaptureMemoryPreference.Cpu, StreamingCaptureMode = StreamingCaptureMode.Video,
                    });
                }
                catch (Exception)
                {
                    cap.Dispose();
                    cap = new MediaCapture();
                    await cap.InitializeAsync(new MediaCaptureInitializationSettings
                    {
                        SourceGroup = group, SharingMode = MediaCaptureSharingMode.ExclusiveControl,
                        MemoryPreference = MediaCaptureMemoryPreference.Cpu, StreamingCaptureMode = StreamingCaptureMode.Video,
                    });
                    var src = cap.FrameSources[info.Id];
                    var fmt = src.SupportedFormats.Where(f => f.VideoFormat.Width <= 1280 && f.FrameRate.Denominator > 0)
                        .OrderByDescending(f => f.VideoFormat.Width).ThenByDescending(f => (double)f.FrameRate.Numerator / f.FrameRate.Denominator).FirstOrDefault();
                    if (fmt != null) await src.SetFormatAsync(fmt);
                }
                var reader = await cap.CreateFrameReaderAsync(cap.FrameSources[info.Id], Windows.Media.MediaProperties.MediaEncodingSubtypes.Bgra8);
                reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
                reader.FrameArrived += OnFrame;
                var status = await reader.StartAsync();
                if (status != MediaFrameReaderStartStatus.Success) { reader.Dispose(); cap.Dispose(); throw new Exception("시작 실패 " + status); }
                m_Capture = cap; m_Reader = reader;
                Note = "켜짐 · PC로 보내는 중";
                Debug.Log("Live: camera on, sending to " + string.Join(" | ", m_Urls));
            }
            catch (Exception e)
            {
                Note = "카메라를 열 수 없어요: " + e.Message + " · 8초 뒤 다시";
                Debug.LogWarning("Live: " + e);
                m_RetryAt = Time.unscaledTime + 8f;
            }
            finally { m_Starting = false; }
        }

        void StopCamera()
        {
            var r = m_Reader; var c = m_Capture;
            m_Reader = null; m_Capture = null;
            if (r != null) { r.FrameArrived -= OnFrame; _ = r.StopAsync(); r.Dispose(); }
            c?.Dispose();
            if (!On) Note = "꺼짐";
        }

        DateTime m_LastFrame;

        void OnFrame(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
        {
            var now = DateTime.Now;
            if (m_Busy || (now - m_LastFrame).TotalSeconds < k_Interval) return;
            using (var frame = sender.TryAcquireLatestFrame())
            {
                var bmp = frame?.VideoMediaFrame?.SoftwareBitmap;
                if (bmp == null) return;
                m_Busy = true; m_LastFrame = now;
                var copy = SoftwareBitmap.Copy(bmp);
                _ = Send(copy, now);
            }
        }

        async Task Send(SoftwareBitmap bmp, DateTime when)
        {
            try
            {
                byte[] jpeg;
                using (bmp)
                using (var ms = new InMemoryRandomAccessStream())
                {
                    if (bmp.BitmapPixelFormat != BitmapPixelFormat.Bgra8 || bmp.BitmapAlphaMode != BitmapAlphaMode.Premultiplied)
                    {
                        var c = SoftwareBitmap.Convert(bmp, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                        bmp.Dispose(); bmp = c;
                    }
                    var props = new BitmapPropertySet { { "ImageQuality", new BitmapTypedValue(0.7f, Windows.Foundation.PropertyType.Single) } };
                    var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, ms, props);
                    enc.SetSoftwareBitmap(bmp);
                    enc.BitmapTransform.ScaledWidth = k_W; enc.BitmapTransform.ScaledHeight = k_H;
                    enc.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Linear;
                    await enc.FlushAsync();
                    jpeg = new byte[ms.Size];
                    ms.Seek(0);
                    await ms.ReadAsync(jpeg.AsBuffer(), (uint)ms.Size, InputStreamOptions.None);
                }
                var req = new HttpRequestMessage(HttpMethod.Post, m_Urls[m_Url % m_Urls.Length]) { Content = new ByteArrayContent(jpeg) };
                req.Headers.TryAddWithoutValidation("X-Time", when.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", System.Globalization.CultureInfo.InvariantCulture));
                using (var res = await m_Http.SendAsync(req))
                {
                    var body = await res.Content.ReadAsStringAsync();
                    m_Fails = 0; Sent++;
                    Note = "켜짐 · 보낸 사진 " + Sent + "장";
                    var reply = JsonUtility.FromJson<Reply>(body);
                    if (reply?.say != null) foreach (var s in reply.say) if (!string.IsNullOrEmpty(s)) m_Say.Enqueue(s);
                    var pl = reply?.plate;
                    if (pl != null && !string.IsNullOrEmpty(pl.number))
                        m_Plates.Enqueue((pl.number, Rect.MinMaxRect(pl.x1, pl.y1, pl.x2, pl.y2), when));
                }
            }
            catch (Exception e)
            {
                // PC not answering: try the next address (USB cable / Wi-Fi), and wait a little.
                if (++m_Fails % 5 == 0) m_Url++;
                Note = "PC 응답 없음 (" + m_Urls[m_Url % m_Urls.Length] + "): " + e.Message;
                await Task.Delay(500);
            }
            finally { m_Busy = false; }
        }
#else
        void StartCamera() { Note = "에디터: 카메라 없음"; }
        void StopCamera() { if (!On) Note = "꺼짐"; }
#endif

        [Serializable] class Reply { public string[] say; public Plate plate; }
        [Serializable] class Plate { public string number; public float x1, y1, x2, y2; }
    }
}
