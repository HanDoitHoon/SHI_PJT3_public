// Live door check: the glasses' camera pictures (~10 a second, 960x540 JPEG) go to our server on a
// link of their own (<server>/live, so they never delay speech); the server passes them to jun's judge
// and records what it answers in our checklist (Server/server/jun_live.py). The result comes back on the
// normal link (HoloClient) as a sentence and the room's card.
//  - the camera is opened shared, only while that link is up, and let go for an asset-tag photo
//  - each message: 8 bytes of capture time (Unix ms, big-endian) + the JPEG
// Camera part after jun's LiveCamera.cs (EvacuationGuide). On the HoloLens only; the Editor has no camera.
using System;
using System.Collections;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
#if ENABLE_WINMD_SUPPORT
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Storage.Streams;
#endif

namespace HoloClassroom
{
    [RequireComponent(typeof(HoloClient))]
    public class LiveCamera : MonoBehaviour
    {
        const string OnKey = "live_check";
        const int IntervalMs = 100;               // between pictures
        const int PicW = 960, PicH = 540;

        /// Kept on the device; on unless switched off (콘솔 · 점검).
        public bool On
        {
            get => PlayerPrefs.GetInt(OnKey, 1) == 1;
            set { PlayerPrefs.SetInt(OnKey, value ? 1 : 0); PlayerPrefs.Save(); }
        }

        /// For the console: state in a few words.
        public string Note
        {
            get
            {
                if (!On) return "꺼짐";
                if (!linked) return "서버 연결 중";
                if (problem != null) return problem;
                if (!CameraOpen) return "카메라 켜는 중";
                return judge ? $"켜짐 · 사진 {sent}장" : "jun 서버 응답 없음";
            }
        }

        [Serializable] class Status { public bool jun; public int sent; }

        string url;
        CancellationTokenSource cts;
        volatile ClientWebSocket ws;
        volatile bool linked, judge, wanted;
        volatile string problem;
        volatile int sent;
        bool released;

        void OnEnable()
        {
            url = GetComponent<HoloClient>().ActiveUrl.TrimEnd('/') + "/live";
#if ENABLE_WINMD_SUPPORT
            wanted = On;
            cts = new CancellationTokenSource();
            var ct = cts.Token;
            _ = Task.Run(() => LinkLoop(ct));
            _ = CameraLoop(ct);
#else
            problem = "에디터: 카메라 없음";
#endif
        }

        void OnDisable()
        {
            cts?.Cancel();
            try { ws?.Abort(); } catch { }
            linked = false;
        }

        void Update() => wanted = On;

        /// Lets go of the camera for a photo (coroutine: done when it is free, 3 s at most); then Resume().
        public IEnumerator Release()
        {
            released = true;
            float until = Time.realtimeSinceStartup + 3f;
            while (CameraOpen && Time.realtimeSinceStartup < until) yield return null;
        }

        public void Resume() => released = false;

        // ------------------------------------------------------------ link (worker)
        async Task LinkLoop(CancellationToken ct)
        {
            var buffer = new byte[4096];
            while (!ct.IsCancellationRequested)
            {
                if (wanted)
                {
                    var socket = new ClientWebSocket();
                    try
                    {
                        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
                        {
                            limit.CancelAfter(TimeSpan.FromSeconds(5));
                            await socket.ConnectAsync(new Uri(url), limit.Token);
                        }
                        ws = socket;
                        while (wanted && socket.State == WebSocketState.Open)
                        {
                            // a status comes every second: none for 6 s = the link is dead
                            using (var silence = CancellationTokenSource.CreateLinkedTokenSource(ct))
                            {
                                silence.CancelAfter(TimeSpan.FromSeconds(6));
                                var r = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), silence.Token);
                                if (r.MessageType == WebSocketMessageType.Close) break;
                                var s = JsonUtility.FromJson<Status>(Encoding.UTF8.GetString(buffer, 0, r.Count));
                                judge = s.jun;
                                linked = true;                 // only now: a server without a judge closes at once
                            }
                        }
                    }
                    catch (Exception e)
                    {
                        if (!ct.IsCancellationRequested) Debug.Log($"[Live] {url}: {e.GetType().Name} {e.Message}");
                    }
                    finally
                    {
                        linked = judge = false;
                        ws = null;
                        try { socket.Abort(); } catch { }
                        socket.Dispose();
                    }
                }
                try { await Task.Delay(wanted ? 3000 : 300, ct); } catch { break; }
            }
        }

#if ENABLE_WINMD_SUPPORT
        // ------------------------------------------------------------ camera (opened / closed on the main thread)
        MediaCapture capture;
        MediaFrameReader reader;
        bool starting;
        int busy;
        long lastFrame;

        bool CameraOpen => capture != null || starting;

        async Task CameraLoop(CancellationToken ct)
        {
            float retryAt = 0f;
            while (!ct.IsCancellationRequested)
            {
                bool want = wanted && linked && !released;
                if (want && capture == null && Time.realtimeSinceStartup >= retryAt)
                {
                    starting = true;
                    try { await Open(); problem = null; }
                    catch (Exception e)
                    {
                        problem = "카메라를 못 열었어요 · 다시 시도해요";
                        Debug.LogWarning($"[Live] camera: {e.GetType().Name} {e.Message}");
                        retryAt = Time.realtimeSinceStartup + 8f;
                    }
                    starting = false;
                }
                else if (!want && capture != null) await Close();
                await Task.Delay(50);
            }
            await Close();
        }

        async Task Open()
        {
            MediaFrameSourceGroup group = null;
            MediaFrameSourceInfo info = null;
            foreach (var g in await MediaFrameSourceGroup.FindAllAsync())
            {
                foreach (var i in g.SourceInfos)
                {
                    if (i.SourceKind != MediaFrameSourceKind.Color) continue;
                    bool video = i.MediaStreamType == MediaStreamType.VideoRecord;
                    if (info != null && !video) continue;
                    group = g; info = i;
                    if (video) break;
                }
                if (info != null && info.MediaStreamType == MediaStreamType.VideoRecord) break;
            }
            if (info == null) throw new Exception("no colour camera");

            var cap = new MediaCapture();
            MediaFrameReader rd = null;
            try
            {
                try { await cap.InitializeAsync(Settings(group, MediaCaptureSharingMode.SharedReadOnly)); }
                catch (Exception)
                {
                    cap.Dispose();
                    cap = new MediaCapture();
                    await cap.InitializeAsync(Settings(group, MediaCaptureSharingMode.ExclusiveControl));
                    // ours alone: a small format, about what is sent
                    MediaFrameFormat best = null;
                    foreach (var f in cap.FrameSources[info.Id].SupportedFormats)
                        if (f.VideoFormat.Width <= 1280 && (best == null || f.VideoFormat.Width > best.VideoFormat.Width)) best = f;
                    if (best != null) await cap.FrameSources[info.Id].SetFormatAsync(best);
                }
                rd = await cap.CreateFrameReaderAsync(cap.FrameSources[info.Id],
                                                      Windows.Media.MediaProperties.MediaEncodingSubtypes.Bgra8);
                rd.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
                rd.FrameArrived += OnFrame;
                var status = await rd.StartAsync();
                if (status != MediaFrameReaderStartStatus.Success) throw new Exception("start: " + status);
            }
            catch
            {
                if (rd != null) { rd.FrameArrived -= OnFrame; rd.Dispose(); }
                cap.Dispose();
                throw;
            }
            capture = cap;
            reader = rd;
            Debug.Log($"[Live] camera on -> {url}");
        }

        static MediaCaptureInitializationSettings Settings(MediaFrameSourceGroup group, MediaCaptureSharingMode mode) =>
            new MediaCaptureInitializationSettings
            {
                SourceGroup = group,
                SharingMode = mode,
                MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                StreamingCaptureMode = StreamingCaptureMode.Video,
            };

        async Task Close()
        {
            var r = reader;
            var c = capture;
            reader = null;
            if (r != null)
            {
                r.FrameArrived -= OnFrame;
                try { await r.StopAsync(); } catch { }
                r.Dispose();
            }
            c?.Dispose();
            capture = null;                       // last: Release() waits for this
        }

        // ------------------------------------------------------------ one picture (worker)
        void OnFrame(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // 10 ms of slack: the camera's 33 ms steps would otherwise make it every 133 ms
            if (!linked || now - Interlocked.Read(ref lastFrame) < IntervalMs - 10) return;
            if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) return;      // the last one is still going out
            SoftwareBitmap copy = null;
            try
            {
                using (var frame = sender.TryAcquireLatestFrame())
                {
                    var bmp = frame?.VideoMediaFrame?.SoftwareBitmap;
                    if (bmp != null) copy = SoftwareBitmap.Convert(bmp, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
                }
            }
            catch (Exception e) { Debug.LogWarning($"[Live] frame: {e.Message}"); }
            if (copy == null) { Interlocked.Exchange(ref busy, 0); return; }
            Interlocked.Exchange(ref lastFrame, now);
            _ = Send(copy, now);
        }

        async Task Send(SoftwareBitmap bmp, long when)
        {
            try
            {
                byte[] msg;
                using (bmp)
                using (var ms = new InMemoryRandomAccessStream())
                {
                    var props = new BitmapPropertySet { { "ImageQuality", new BitmapTypedValue(0.7f, Windows.Foundation.PropertyType.Single) } };
                    var enc = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, ms, props);
                    enc.SetSoftwareBitmap(bmp);
                    enc.BitmapTransform.ScaledWidth = PicW;
                    enc.BitmapTransform.ScaledHeight = PicH;
                    enc.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Linear;
                    await enc.FlushAsync();
                    int size = (int)ms.Size;
                    msg = new byte[8 + size];
                    ms.Seek(0);
                    await ms.ReadAsync(msg.AsBuffer(8, size), (uint)size, InputStreamOptions.None);
                }
                for (int i = 0; i < 8; i++) msg[i] = (byte)(when >> (56 - 8 * i));
                var socket = ws;
                if (socket == null || !linked) return;
                await socket.SendAsync(new ArraySegment<byte>(msg), WebSocketMessageType.Binary, true, CancellationToken.None);
                sent++;
            }
            catch (Exception e) { Debug.Log($"[Live] send: {e.GetType().Name} {e.Message}"); }
            finally { Interlocked.Exchange(ref busy, 0); }
        }
#else
        bool CameraOpen => false;
#endif
    }
}
