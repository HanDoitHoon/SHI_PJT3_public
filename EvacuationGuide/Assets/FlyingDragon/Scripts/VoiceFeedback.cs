using System;
using UnityEngine;

namespace FlyingDragon
{
    /// <summary>
    /// Spoken replies (Windows text-to-speech on HoloLens). Speaks Korean when the device has a
    /// Korean voice, otherwise the English line. In the editor it only logs.
    /// While it is talking, VoiceCommands ignores what it hears, so a reply can't trigger a command.
    /// </summary>
    public class VoiceFeedback : MonoBehaviour
    {
        public static VoiceFeedback Instance { get; private set; }

        [SerializeField] bool m_VoiceOn = true;

        volatile bool m_Speaking;
        float m_SpeakingUntil;

        /// <summary>
        /// True while an English reply is being spoken (Korean replies can't sound like an English
        /// command). Always ends at the length-based deadline, even if the player never reports the end:
        /// a missed MediaEnded used to leave this stuck and every command was ignored from then on.
        /// </summary>
        public bool IsSpeaking => m_Speaking && !SpeaksKorean && Time.realtimeSinceStartup < m_SpeakingUntil;

        public bool SpeaksKorean
        {
            get
            {
#if ENABLE_WINMD_SUPPORT
                return m_Korean;
#else
                return false;
#endif
            }
        }
        public bool Enabled { get => m_VoiceOn; set => m_VoiceOn = value; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureInScene()
        {
            if (FindObjectOfType<VoiceFeedback>() == null) new GameObject("VoiceFeedback").AddComponent<VoiceFeedback>();
        }

#if ENABLE_WINMD_SUPPORT
        Windows.Media.SpeechSynthesis.SpeechSynthesizer m_Synth;
        Windows.Media.Playback.MediaPlayer m_Player;
        bool m_Korean;
#endif

        void Awake()
        {
            Instance = this;
#if ENABLE_WINMD_SUPPORT
            try
            {
                m_Synth = new Windows.Media.SpeechSynthesis.SpeechSynthesizer();
                foreach (var v in Windows.Media.SpeechSynthesis.SpeechSynthesizer.AllVoices)
                    if (v.Language.StartsWith("ko", StringComparison.OrdinalIgnoreCase)) { m_Synth.Voice = v; m_Korean = true; break; }
                if (!m_Korean)
                    foreach (var v in Windows.Media.SpeechSynthesis.SpeechSynthesizer.AllVoices)
                        if (v.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase)) { m_Synth.Voice = v; break; }
                m_Player = new Windows.Media.Playback.MediaPlayer();
                m_Player.MediaEnded += (s, e) => m_Speaking = false;
                m_Player.MediaFailed += (s, e) => m_Speaking = false;
                Debug.Log("VoiceFeedback: voice " + m_Synth.Voice.DisplayName + (m_Korean ? " (Korean)" : ""));
            }
            catch (Exception e) { Debug.LogWarning("VoiceFeedback unavailable: " + e.Message); m_Synth = null; }
#endif
        }

        /// <summary>Speak a reply: Korean if a Korean voice exists, else English.</summary>
        public void Say(string ko, string en)
        {
            if (!m_VoiceOn) return;
            Debug.Log("[say] " + ko + " | " + en);
#if ENABLE_WINMD_SUPPORT
            if (m_Synth == null) return;
            var text = m_Korean ? ko : en;
            if (string.IsNullOrEmpty(text)) return;
            m_Speaking = true;
            // Fallback in case MediaEnded never comes: ~12 characters per second plus a margin.
            m_SpeakingUntil = Time.realtimeSinceStartup + 1f + text.Length / 12f;
            Speak(text);
#endif
        }

#if ENABLE_WINMD_SUPPORT
        async void Speak(string text)
        {
            try
            {
                var stream = await m_Synth.SynthesizeTextToStreamAsync(text);
                m_Player.Source = Windows.Media.Core.MediaSource.CreateFromStream(stream, stream.ContentType);
                m_Player.Play();
            }
            catch (Exception e) { m_Speaking = false; Debug.LogWarning("VoiceFeedback: " + e.Message); }
        }
#endif

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
#if ENABLE_WINMD_SUPPORT
            m_Player?.Dispose();
            m_Synth?.Dispose();
#endif
        }
    }
}
