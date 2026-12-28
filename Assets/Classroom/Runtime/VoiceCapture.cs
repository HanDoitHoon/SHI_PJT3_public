// Microphone -> voice activity detection -> PCM16 stream to the server.
//
// Hands-free (default): always listening; an energy VAD finds each utterance and only that
// utterance (plus a short pre-roll so the first syllable is not clipped) leaves the device.
// The server acts only on speech that starts with "홀로야", or that comes right after it acted
// or while a question is open. Loudness decides when an utterance opens; its end comes from whoever
// notices first: silence here, or the server hearing that nobody speaks any more (audio_stop),
// which also works when the room itself is loud. With hands-free off the mic listens only inside short "listen
// windows" the app opens (a confirm question, the dev console).
using System;
using System.Collections.Generic;
using UnityEngine;

namespace HoloClassroom
{
    public class VoiceCapture : MonoBehaviour
    {
        public HoloClient client;

        [Tooltip("Hands-free: always listening; the server acts only on speech that starts with "
                 + "\"홀로야\" (or right after it acted / a question). Off = only inside listen windows.")]
        public bool handsFree = true;

        [Header("Microphone")]
        public int sampleRate = 16000;
        [Tooltip("Empty = system default. In Remoting this is a microphone on the PC side.")]
        public string device = "";

        [Header("Voice activity detection")]
        public float frameMs = 20f;
        public float preRollMs = 300f;
        public float startMs = 80f;              // this much speech opens an utterance
        public float endSilenceMs = 700f;        // this much silence closes it
        public float minSpeechMs = 250f;         // shorter = cough/click -> cancelled
        [Tooltip("Safety net only: the server ends an utterance after 8 s of speech or 10 s without any.")]
        public float maxStreamSec = 20f;
        public float minLevel = 0.012f;          // absolute RMS floor
        public float noiseFactor = 3f;           // speech = RMS > noise floor * factor
        public float maxNoise = 0.015f;          // noise floor cap: speech louder than 0.045 RMS always opens
        [Tooltip("Zero-crossing rate (0..1) under which a loud frame counts as voice. Hiss/white noise sits near 0.5, vowels well under 0.2.")]
        public float maxVoiceZcr = 0.25f;

        public enum State { Off, Idle, Listening, Speaking }
        public State Current { get; private set; } = State.Off;
        public float Level { get; private set; }          // last frame RMS, for meters
        public float Zcr { get; private set; }            // last frame zero-crossing rate
        public float NoiseFloor => noise;
        public float ListenRemaining => Mathf.Max(0, listenUntil - Time.time);

        AudioClip clip;
        int readPos;
        float[] chunk = new float[0];
        readonly List<float> frame = new List<float>();
        readonly Queue<float[]> preRoll = new Queue<float[]>();
        readonly List<byte> sendBuffer = new List<byte>();
        float noise = 0.005f;
        float listenUntil;
        int speechFrames, silenceFrames, utteranceFrames, voicedFrames;
        string reqId;

        int FrameSamples => Mathf.RoundToInt(sampleRate * frameMs / 1000f);
        int Frames(float ms) => Mathf.CeilToInt(ms / frameMs);

        // the rate the mic really records at; samples are averaged down to sampleRate (the server's 16 kHz)
        int recordRate, decimate = 1, decimateN;
        float decimateSum;
        float nextMicTry;

        void Start()
        {
            if (client != null) client.AudioStopped += OnServerStop;
            TryStartMic();
        }

        void OnDestroy() { if (client != null) client.AudioStopped -= OnServerStop; }

        /// The server heard the sentence end: no audio_end, it is already working on it.
        void OnServerStop(string id)
        {
            if (Current != State.Speaking || id != reqId) return;    // ended here at the same moment
            sendBuffer.Clear();
            Close($"ended by the server: {utteranceFrames * frameMs / 1000f:0.0}s");
        }

        // On HoloLens the first run asks for the microphone while the app is already up: no device
        // until the user says yes, so keep trying instead of giving up at Start.
        void TryStartMic()
        {
            nextMicTry = Time.time + 2f;
#if ENABLE_WINMD_SUPPORT
            // on the headset: Windows' own audio capture (Unity's Microphone lists the HoloLens mic
            // but Start returns null there, seen on site with 48 kHz caps)
            if (!graphStarting && !graphOn) StartGraph();
            return;
#endif
            if (Microphone.devices.Length == 0) { MicInfo = "장치 없음 (권한?)"; Debug.LogWarning("[Voice] no microphone (yet)"); return; }
            StartMic(device);
        }

        public void StartMic(string name)
        {
            if (clip != null) Microphone.End(string.IsNullOrEmpty(device) ? null : device);
            device = name ?? "";
            var dev = string.IsNullOrEmpty(device) ? null : device;
            // HoloLens 2's mic array records 48 kHz only; asking it for 16 kHz gives silence. Record at
            // a rate the device takes (a whole multiple of 16 kHz when it can) and average down.
            Microphone.GetDeviceCaps(dev, out int min, out int max);
            recordRate = sampleRate;
            if (max > 0 && (sampleRate < min || sampleRate > max))
                recordRate = max >= 48000 && min <= 48000 ? 48000 : max;
            // seen on site: the device is listed but Start returns null at the rate asked; try the
            // rates a HoloLens mic takes before giving up
            clip = null;
            foreach (int rate in new[] { recordRate, 48000, 44100, 32000, 16000 })
            {
                clip = Microphone.Start(dev, true, 4, rate);
                if (clip != null) { recordRate = rate; break; }
            }
            decimate = Mathf.Max(1, Mathf.RoundToInt(recordRate / (float)sampleRate));
            decimateN = 0; decimateSum = 0;
            readPos = 0;
            // keep an open listen window: a retry must not turn "듣는 중" off
            if (Current != State.Listening || clip == null) Current = MicOn ? State.Idle : State.Off;
            MicInfo = clip != null ? $"{recordRate / 1000}kHz" : $"시작 실패 (장치 {Microphone.devices.Length}개, {min}..{max}Hz)";
            Debug.Log($"[Voice] mic '{(device == "" ? "default" : device)}' caps {min}..{max} Hz, recording {recordRate} Hz -> {sampleRate} Hz (/{decimate}), clip {(clip != null ? "ok" : "FAILED")}");
        }

        /// for the console: rate in use, or why the mic is off
        public string MicInfo { get; private set; } = "장치 없음";

        /// samples at recordRate -> samples at sampleRate (box average over `decimate`)
        float[] Downsample(float[] src)
        {
            if (decimate <= 1) return src;
            var outp = new List<float>(src.Length / decimate + 1);
            foreach (var s in src)
            {
                decimateSum += s;
                if (++decimateN < decimate) continue;
                outp.Add(decimateSum / decimate);
                decimateSum = 0; decimateN = 0;
            }
            return outp.ToArray();
        }

        /// Open (or extend) a window in which an utterance is accepted.
        public void Listen(float seconds)
        {
            listenUntil = Mathf.Max(listenUntil, Time.time + seconds);
            if (Current == State.Idle) Current = State.Listening;
        }

        void Update()
        {
            if (clip != null)
            {
                int pos = Microphone.GetPosition(string.IsNullOrEmpty(device) ? null : device);
                int n = (pos - readPos + clip.samples) % clip.samples;
                if (n > 0)
                {
                    if (chunk.Length != n) chunk = new float[n];
                    clip.GetData(chunk, readPos);               // GetData wraps around the loop
                    readPos = pos;
                    Feed(Downsample(chunk));
                }
            }
            else if (graphOn) DrainGraph();
            else if (Time.time >= nextMicTry) TryStartMic();
            if (handsFree && MicOn && Current == State.Idle) Current = State.Listening;
            else if (!handsFree && Current == State.Listening && Time.time > listenUntil)
                Current = MicOn ? State.Idle : State.Off;
        }

        /// Push samples (mono, sampleRate) through the VAD. The mic path uses this,
        /// and tests use it to inject recorded speech.
        public void Feed(float[] samples)
        {
            int fs = FrameSamples;
            foreach (var s in samples)
            {
                frame.Add(s);
                if (frame.Count < fs) continue;
                ProcessFrame(frame.ToArray());
                frame.Clear();
            }
        }

        void ProcessFrame(float[] f)
        {
            double sum = 0, mean = 0;
            foreach (var s in f) { sum += s * s; mean += s; }
            float rms = (float)Math.Sqrt(sum / f.Length);
            Level = rms;
            bool loud = rms > Mathf.Max(minLevel, noise * noiseFactor);
            // loud alone lets hiss/rustle open an utterance; voice also has a low
            // zero-crossing rate (vowels are periodic, noise flips sign every other sample)
            mean /= f.Length;
            int crossings = 0;
            for (int i = 1; i < f.Length; i++)
                if ((f[i - 1] - mean >= 0) != (f[i] - mean >= 0)) crossings++;
            Zcr = (float)crossings / (f.Length - 1);
            bool voiced = loud && Zcr < maxVoiceZcr;
            // noise floor follows the quiet parts quickly and the loud parts very slowly, capped:
            // talk that never opened an utterance (or a noisy room) used to ratchet it up until no
            // speech was loud enough, and the glasses stopped sending anything at all
            if (Current != State.Speaking) noise = Mathf.Min(maxNoise, Mathf.Lerp(noise, rms, rms < noise ? 0.2f : 0.01f));

            switch (Current)
            {
                case State.Listening:
                    preRoll.Enqueue(f);
                    while (preRoll.Count > Frames(preRollMs)) preRoll.Dequeue();
                    speechFrames = voiced ? speechFrames + 1 : 0;
                    if (speechFrames >= Frames(startMs)) BeginUtterance();
                    break;

                case State.Speaking:
                    Stream(f);
                    utteranceFrames++;
                    // consonants are hissy: keep the utterance open on loudness alone,
                    // but only voice-like frames count toward minSpeechMs
                    if (voiced) voicedFrames++;
                    if (loud) silenceFrames = 0; else silenceFrames++;
                    if (silenceFrames >= Frames(endSilenceMs) || utteranceFrames * frameMs >= maxStreamSec * 1000f)
                        EndUtterance(cancel: voicedFrames * frameMs < minSpeechMs);
                    break;

                default:
                    preRoll.Clear();
                    speechFrames = 0;
                    break;
            }
        }

        TwinNav nav;

        void BeginUtterance()
        {
            if (client == null || !client.Connected)
            {
                speechFrames = 0;
                preRoll.Clear();
                return;
            }
            // the monitor you look at (its code in 301호's model, TwinNav) goes along as the focus,
            // so "재산표 읽어줘" reads that PC; a seat said by number ("4번 자리") still wins on the server
            if (nav == null) nav = FindObjectOfType<TwinNav>();
            reqId = client.AudioStart(sampleRate, nav != null ? nav.LookedPc : null, Vector3.zero);
            Current = State.Speaking;
            utteranceFrames = voicedFrames = silenceFrames = 0;
            foreach (var f in preRoll) Stream(f);
            preRoll.Clear();
            // only the frames that opened it were voice; the rest of the pre-roll is
            // whatever came before (counting it all made minSpeechMs never trigger)
            voicedFrames = speechFrames;
        }

        void Stream(float[] f)
        {
            foreach (var s in f)
            {
                short v = (short)Mathf.Clamp(Mathf.RoundToInt(s * 32767f), short.MinValue, short.MaxValue);
                sendBuffer.Add((byte)(v & 0xff));
                sendBuffer.Add((byte)((v >> 8) & 0xff));
            }
            if (sendBuffer.Count >= sampleRate / 5) Flush();       // ~100 ms per WebSocket frame
        }

        void Flush()
        {
            if (sendBuffer.Count == 0) return;
            client.SendAudio(sendBuffer.ToArray());
            sendBuffer.Clear();
        }

        void EndUtterance(bool cancel)
        {
            Flush();
            client.AudioEnd(reqId, cancel);
            Close($"{(cancel ? "cancelled (too short)" : "sent")}: {utteranceFrames * frameMs / 1000f:0.0}s");
        }

        void Close(string how)
        {
            Debug.Log("[Voice] utterance " + how);
            reqId = null;
            speechFrames = 0;
            // one utterance per window; the app reopens a window when it expects more
            listenUntil = 0;
            Current = MicOn ? State.Idle : State.Off;
        }

        void OnDisable()
        {
            if (clip != null) Microphone.End(string.IsNullOrEmpty(device) ? null : device);
            clip = null;
#if ENABLE_WINMD_SUPPORT
            try { graph?.Stop(); graph?.Dispose(); } catch (Exception) { }
            graph = null; graphOn = false; graphStarting = false;
#endif
            Current = State.Off;
        }

        // ------------------------------------------------------------ headset capture (AudioGraph)
        bool graphOn, graphStarting;
        bool MicOn => clip != null || graphOn;
        readonly Queue<float[]> captured = new Queue<float[]>();

        void DrainGraph()
        {
            while (true)
            {
                float[] block;
                lock (captured) { if (captured.Count == 0) break; block = captured.Dequeue(); }
                Feed(Downsample(block));
            }
        }

#if ENABLE_WINMD_SUPPORT
        [System.Runtime.InteropServices.ComImport]
        [System.Runtime.InteropServices.Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D")]
        [System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
        interface IMemoryBufferByteAccess { void GetBuffer(out IntPtr buffer, out uint capacity); }

        Windows.Media.Audio.AudioGraph graph;
        Windows.Media.Audio.AudioFrameOutputNode graphOut;
        int graphChannels = 1;

        async void StartGraph()
        {
            graphStarting = true;
            try
            {
                // asks for the microphone if the app does not have it yet (the Windows prompt)
                var access = new Windows.Media.Capture.MediaCapture();
                await access.InitializeAsync(new Windows.Media.Capture.MediaCaptureInitializationSettings
                { StreamingCaptureMode = Windows.Media.Capture.StreamingCaptureMode.Audio });
                access.Dispose();

                var settings = new Windows.Media.Audio.AudioGraphSettings(Windows.Media.Render.AudioRenderCategory.Speech);
                var made = await Windows.Media.Audio.AudioGraph.CreateAsync(settings);
                if (made.Status != Windows.Media.Audio.AudioGraphCreationStatus.Success)
                { MicInfo = $"오디오 그래프 실패: {made.Status}"; return; }
                graph = made.Graph;
                var input = await graph.CreateDeviceInputNodeAsync(Windows.Media.Capture.MediaCategory.Speech);
                if (input.Status != Windows.Media.Audio.AudioDeviceNodeCreationStatus.Success)
                { MicInfo = $"마이크 입력 실패: {input.Status}"; graph.Dispose(); graph = null; return; }
                graphOut = graph.CreateFrameOutputNode();
                input.DeviceInputNode.AddOutgoingConnection(graphOut);
                var fmt = graph.EncodingProperties;
                graphChannels = (int)Math.Max(1, fmt.ChannelCount);
                recordRate = (int)fmt.SampleRate;
                decimate = Mathf.Max(1, Mathf.RoundToInt(recordRate / (float)sampleRate));
                decimateN = 0; decimateSum = 0;
                graph.QuantumStarted += OnQuantum;
                graph.Start();
                graphOn = true;
                MicInfo = $"윈도우 {recordRate / 1000}kHz";
                Debug.Log($"[Voice] AudioGraph {fmt.SampleRate} Hz x{fmt.ChannelCount} {fmt.Subtype} -> {sampleRate} Hz (/{decimate})");
            }
            catch (UnauthorizedAccessException) { MicInfo = "마이크 권한 거부 (설정 > 개인 정보 > 마이크)"; }
            catch (Exception e) { MicInfo = $"마이크 오류: {e.GetType().Name} {e.Message}"; Debug.LogException(e); }
            finally
            {
                graphStarting = false;
                if (Current != State.Listening || !graphOn) Current = MicOn ? State.Idle : State.Off;
            }
        }

        // audio thread: copy the quantum out (first channel, 32-bit float) for Update to feed
        void OnQuantum(Windows.Media.Audio.AudioGraph g, object _)
        {
            using (var frame = graphOut.GetFrame())
            using (var buf = frame.LockBuffer(Windows.Media.AudioBufferAccessMode.Read))
            using (var reference = buf.CreateReference())
            {
                ((IMemoryBufferByteAccess)reference).GetBuffer(out IntPtr p, out uint cap);
                int all = (int)buf.Length / 4;
                if (all <= 0) return;
                var raw = new float[all];
                System.Runtime.InteropServices.Marshal.Copy(p, raw, 0, all);
                float[] mono = raw;
                if (graphChannels > 1)
                {
                    mono = new float[all / graphChannels];
                    for (int i = 0; i < mono.Length; i++) mono[i] = raw[i * graphChannels];
                }
                lock (captured) { captured.Enqueue(mono); if (captured.Count > 200) captured.Dequeue(); }
            }
        }
#else
        void StartGraph() { }
#endif
    }
}
