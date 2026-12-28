using System;
using UnityEngine;

namespace FlyingDragon
{
    /// <summary>
    /// Korean sentences, heard by the server's speech recognition (Whisper on the PC), because the glasses'
    /// own recognizer only knows English keywords.
    ///   "지금부터 문잠금 점검 시작할거야" (any sentence with 점검 + 시작) = start the door-lock round
    ///   "점검 끝" (점검 + 끝/종료/마쳤…) = end it
    ///   while the round is on: "잠겼어" = pass, "열려 있어" / "안 잠겼어" = fail, "건너뛰어" = skip, "되돌려" = undo
    /// The microphone is listened to all the time; when someone speaks (louder than the room for a moment),
    /// that stretch is sent through the ContextRecorder link to the server, which answers with the text it
    /// heard and, for the two sentences above, a door_round command. Everything heard is logged as
    /// "speech_ko" so the LLM can read it later. Needs StreamingAssets/context_server.txt and the server
    /// running with speech recognition on (--stt small).
    /// After "홀로야" the server's agent answers too (HoloClassroom Server, it reads what ContextRecorder sent):
    ///   say = shown on the panel and spoken
    ///   command where / checklist / card_off = this app's "where am I" / "show checklist" / "hide checklist"
    /// </summary>
    public class KoreanVoice : MonoBehaviour
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureInScene()
        {
            if (FindObjectOfType<KoreanVoice>() != null) return;
            if (FindObjectOfType<FloorGuide>() == null) return;
            new GameObject("KoreanVoice").AddComponent<KoreanVoice>();
        }

        const int k_Rate = 16000;
        const int k_Frame = k_Rate / 20;                 // 50 ms
        [SerializeField] float m_MinLevel = 0.012f;      // RMS below this is never speech
        [SerializeField] float m_OverNoise = 3f;         // speech = this many times the room's noise
        [SerializeField] float m_StartSeconds = 0.15f;   // loud this long = someone started talking
        [SerializeField] float m_EndSilence = 0.8f;      // quiet this long = they stopped
        [SerializeField] float m_MaxSeconds = 8f;
        [SerializeField] float m_MinSeconds = 0.5f;
        [SerializeField] float m_PreRoll = 0.3f;         // keep a little from before the start

        public static KoreanVoice Instance { get; private set; }
        /// <summary>Last sentence the server heard, for the panel.</summary>
        public string LastHeard { get; private set; } = "";
        public string Status { get; private set; } = "";

        AudioClip m_Clip;
        string m_Device;
        int m_ReadPos;
        float[] m_Frame = new float[k_Frame];
        float m_Noise = 0.01f;
        // the utterance being collected (16 kHz floats, pre-roll included)
        float[] m_Buf;
        int m_BufLen;
        bool m_InSpeech;
        int m_LoudFrames, m_QuietFrames;
        // pre-roll ring
        float[] m_Pre;
        int m_PreLen;

        FloorGuide m_Guide;
        VoiceCommands m_Commands;

        void Awake()
        {
            Instance = this;
            m_Buf = new float[(int)(k_Rate * (m_MaxSeconds + m_PreRoll + 1f))];
            m_Pre = new float[(int)(k_Rate * m_PreRoll)];
        }

        void Start()
        {
            m_Guide = FindObjectOfType<FloorGuide>();
            m_Commands = FindObjectOfType<VoiceCommands>();
            if (Microphone.devices.Length == 0) { Status = "마이크 없음"; return; }
            m_Device = Microphone.devices[0];
            Microphone.GetDeviceCaps(m_Device, out int min, out int max);
            if (min != 0 && (k_Rate < min || k_Rate > max))
            {
                Status = "마이크가 16 kHz를 지원하지 않음 (" + min + "-" + max + ")";
                Debug.LogWarning("KoreanVoice: " + Status);
                return;
            }
            m_Clip = Microphone.Start(m_Device, true, 10, k_Rate);
            m_ReadPos = 0;
            Status = "듣는 중";
            Debug.Log("KoreanVoice: listening on '" + m_Device + "'");
        }

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
            if (m_Clip != null) Microphone.End(m_Device);
        }

        void Update()
        {
            TakeAnswers();
            if (m_Clip == null) return;
            int pos = Microphone.GetPosition(m_Device);
            int samples = m_Clip.samples;
            int avail = (pos - m_ReadPos + samples) % samples;
            while (avail >= k_Frame)
            {
                ReadFrame(m_ReadPos, samples);
                m_ReadPos = (m_ReadPos + k_Frame) % samples;
                avail -= k_Frame;
                OnFrame();
            }
        }

        void ReadFrame(int at, int samples)
        {
            if (at + k_Frame <= samples) { m_Clip.GetData(m_Frame, at); return; }
            int first = samples - at;
            var a = new float[first];
            var b = new float[k_Frame - first];
            m_Clip.GetData(a, at);
            m_Clip.GetData(b, 0);
            Array.Copy(a, 0, m_Frame, 0, first);
            Array.Copy(b, 0, m_Frame, first, b.Length);
        }

        void OnFrame()
        {
            double sum = 0;
            for (int i = 0; i < k_Frame; i++) sum += m_Frame[i] * m_Frame[i];
            float rms = (float)Math.Sqrt(sum / k_Frame);
            // our own spoken reply is not the wearer talking
            bool speaking = VoiceFeedback.Instance != null && VoiceFeedback.Instance.IsSpeaking;
            float threshold = Mathf.Max(m_MinLevel, m_Noise * m_OverNoise);
            bool loud = !speaking && rms > threshold;

            if (!m_InSpeech)
            {
                // the room's noise follows slowly while nobody talks
                if (!loud) m_Noise = Mathf.Lerp(m_Noise, rms, 0.02f);
                PushPre();
                m_LoudFrames = loud ? m_LoudFrames + 1 : 0;
                if (m_LoudFrames * 0.05f >= m_StartSeconds)
                {
                    m_InSpeech = true;
                    m_QuietFrames = 0;
                    Array.Copy(m_Pre, 0, m_Buf, 0, m_PreLen);   // pre-roll already holds the loud frames
                    m_BufLen = m_PreLen;
                }
                return;
            }

            Append();
            m_QuietFrames = loud ? 0 : m_QuietFrames + 1;
            float length = m_BufLen / (float)k_Rate;
            if (m_QuietFrames * 0.05f >= m_EndSilence || length >= m_MaxSeconds || speaking)
            {
                m_InSpeech = false;
                m_LoudFrames = 0;
                m_PreLen = 0;
                if (!speaking && length >= m_MinSeconds) Send();
            }
        }

        void PushPre()
        {
            if (m_PreLen + k_Frame > m_Pre.Length)
            {
                int drop = m_PreLen + k_Frame - m_Pre.Length;
                Array.Copy(m_Pre, drop, m_Pre, 0, m_PreLen - drop);
                m_PreLen -= drop;
            }
            Array.Copy(m_Frame, 0, m_Pre, m_PreLen, k_Frame);
            m_PreLen += k_Frame;
        }

        void Append()
        {
            int n = Mathf.Min(k_Frame, m_Buf.Length - m_BufLen);
            Array.Copy(m_Frame, 0, m_Buf, m_BufLen, n);
            m_BufLen += n;
        }

        void Send()
        {
            var rec = ContextRecorder.Instance;
            if (rec == null || !rec.Connected) { Status = "서버 연결 안 됨 · 한국어 명령을 못 보내요"; return; }
            var pcm = new byte[m_BufLen * 2];
            for (int i = 0; i < m_BufLen; i++)
            {
                short v = (short)Mathf.Clamp(m_Buf[i] * 32767f, -32768f, 32767f);
                pcm[2 * i] = (byte)(v & 0xff);
                pcm[2 * i + 1] = (byte)((v >> 8) & 0xff);
            }
            if (rec.SendSpeech(pcm, k_Rate)) Status = "보냄 " + (m_BufLen / (float)k_Rate).ToString("0.0") + "초";
        }

        [Serializable] class Act { public string kind; public string cmd; public string arg; public string text; }
        [Serializable] class Answer { public string type; public string reqId; public string transcript; public float sttMs; public Act[] actions; public string code; }

        void TakeAnswers()
        {
            var rec = ContextRecorder.Instance;
            if (rec == null) return;
            while (rec.TryTakeSpeechAnswer(out var json))
            {
                Answer a;
                try { a = JsonUtility.FromJson<Answer>(json); } catch (Exception) { continue; }
                if (a == null) continue;
                if (a.type == "error") { Status = "서버 음성 인식 오류: " + a.code; continue; }
                if (string.IsNullOrEmpty(a.transcript)) { Status = "듣는 중"; continue; }
                LastHeard = a.transcript;
                Status = "들음 (" + (a.sttMs / 1000f).ToString("0.0") + "초)";
                string round = null, phrase = null, say = null;
                if (a.actions != null)
                    foreach (var act in a.actions)
                    {
                        if (act == null) continue;
                        if (act.kind == "say" && !string.IsNullOrEmpty(act.text)) say = say == null ? act.text : say + " " + act.text;
                        if (act.kind != "command") continue;
                        if (act.cmd == "door_round") round = act.arg;
                        else if (act.cmd == "door_answer") phrase = DoorPhrase(act.arg) ?? phrase;
                        else phrase = AppPhrase(act.cmd) ?? phrase;
                    }
                ContextRecorder.Log("speech_ko", "text", a.transcript, "command", round, "answer", say);
                if (round == "start") Run("start inspection");
                else if (round == "stop") Run("stop inspection");
                else if (phrase != null) Run(phrase);
                else if (say != null) SayAnswer(say);
                else if (m_Guide != null) m_Guide.ShowHeard("들은 말: \"" + a.transcript + "\"");
            }
        }

        // The server's commands this app has an answer of its own for (the rest are the classroom app's).
        static string AppPhrase(string cmd)
        {
            switch (cmd)
            {
                case "where": return "where am I";
                case "checklist": return "show checklist";
                case "card_off": return "hide checklist";
                default: return null;
            }
        }

        // "잠겼어" / "열려 있어" / "건너뛰어" / "되돌려" during the round: this app's own English answers.
        static string DoorPhrase(string arg)
        {
            switch (arg)
            {
                case "pass": return "pass";
                case "fail": return "fail";
                case "skip": return "skip";
                case "undo": return "undo";
                default: return null;
            }
        }

        // The agent's answer: on the panel for a while, and spoken.
        void SayAnswer(string text)
        {
            if (m_Guide != null) { m_Guide.ShowHeard("\"" + LastHeard + "\""); m_Guide.ShowNotice(text, 10f); }
            if (VoiceFeedback.Instance != null) VoiceFeedback.Instance.Say(text, text);
        }

        void Run(string phrase)
        {
            if (m_Commands == null) m_Commands = FindObjectOfType<VoiceCommands>();
            if (m_Guide != null) m_Guide.ShowHeard("\"" + LastHeard + "\"");
            if (m_Commands != null) m_Commands.Simulate(phrase);
        }
    }
}
