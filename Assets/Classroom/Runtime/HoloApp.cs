// The glasses app: ties the microphone, the server link and what is shown (subtitles, a text
// card, a confirm popup) together, and runs the commands the server sends to the glasses
// (재산표 읽기, 취소, 듣기 끄기). Glasses mode: no 3D model of the room, no room
// alignment; you use it by voice ("홀로야, ...").
// Until the final build the headset also has the hand menu: HoloConsole (hand buttons) and the
// palm [메뉴] button (PalmSummon), added in Awake. The OnGUI console below shows in the Editor Game view only.
using UnityEngine;

namespace HoloClassroom
{
    [RequireComponent(typeof(HoloClient), typeof(ActionPresenter))]
    public class HoloApp : MonoBehaviour
    {
        public bool showDevConsole = true;
        public float listenOnConfirmSec = 10f;

        HoloClient client;
        ActionPresenter presenter;
        VoiceCapture voice;                 // optional
        HoloConsole console;                // hand menu (removed in the final build)
        TwinNav nav;                        // 길 안내: jun's route search on the digital twin's map

        string slotNumber = "6";
        string tagNumber = "2023-0002";
        string speech = "마감 점검 시작";
        Vector2 scroll;

        void Awake()
        {
            client = GetComponent<HoloClient>();
            presenter = GetComponent<ActionPresenter>();
            voice = GetComponent<VoiceCapture>();
            nav = GetComponent<TwinNav>();
            if (nav == null) nav = gameObject.AddComponent<TwinNav>();
            console = GetComponent<HoloConsole>();
            if (console == null) console = gameObject.AddComponent<HoloConsole>();
            if (GetComponent<PalmSummon>() == null) gameObject.AddComponent<PalmSummon>();
            if (GetComponent<LiveCamera>() == null) gameObject.AddComponent<LiveCamera>();   // pictures to jun's judge
            if (GetComponent<OfflineChecklist>() == null) gameObject.AddComponent<OfflineChecklist>();   // 끊김 점검
            if (!Application.isEditor) showDevConsole = false;
            KeepXrInputWhenUnfocused();
        }

        // Holographic Remoting runs inside the Editor, and while you wear the headset the
        // Editor window is usually NOT focused. With default Input System settings that
        // disables the XR devices, so the head pose freezes and every hologram rides
        // along with your head. Keep input (and the app) running regardless of focus.
        static void KeepXrInputWhenUnfocused()
        {
            Application.runInBackground = true;
#if UNITY_EDITOR
            var s = UnityEngine.InputSystem.InputSystem.settings;
            s.backgroundBehavior = UnityEngine.InputSystem.InputSettings.BackgroundBehavior.IgnoreFocus;
            s.editorInputBehaviorInPlayMode = UnityEngine.InputSystem.InputSettings.EditorInputBehaviorInPlayMode.AllDeviceInputAlwaysGoesToGameView;
#endif
        }

        void OnEnable()
        {
            client.MessageReceived += OnServerMessage;
            QrAlign.TagSeen += OnTagSeen;
        }

        void OnDisable()
        {
            client.MessageReceived -= OnServerMessage;
            QrAlign.TagSeen -= OnTagSeen;
        }

        // an asset-tag QR read on the glasses (no photo): the server checks it like a photo it read
        void OnTagSeen(string seat, string text) => client.Photo(seat, text);

        void OnServerMessage(ServerMessage m)
        {
            if (m.actions == null) return;
            foreach (var a in m.actions)
            {
                // a question is open: the answer is expected by voice
                if (a.kind == "confirm" && voice != null) voice.Listen(listenOnConfirmSec);
                if (a.kind == "command") Command(a.cmd, a.arg);
                if (a.kind == "arrow") nav.Go(a.to);    // the server names the place; the way is found here
            }
        }

        // what you say that only the glasses can do
        void Command(string cmd, string arg)
        {
            switch (cmd)
            {
                case "read_tag": ReadTag(arg); break;
                case "look": Look(); break;                      // "이거 확인해줘"
                case "cancel": presenter.CloseConfirm(); break;   // "취소" / "그만"
                case "lang": Lang.Set(arg); break;               // "영어로 바꿔" / "Korean, please"
                case "listen_off": if (voice != null) voice.handsFree = false; break;
                case "card_off": presenter.HideCards(); break;    // "점검표 꺼" / "그만"
                case "where": ShowWhere(); break;
                case "here_is": nav.HereIs(arg); break;
                case "qr_align":                                   // "위치 맞춰줘": the position QR in view, now
                    if (QrAlign.Instance == null || !QrAlign.Instance.AlignNow())
                        presenter.Subtitle("위치 QR이 안 보여요 · 3 m 안에서 QR을 바라봐 주세요", UiColors.Amber);
                    break;             // "여기 복도야": where you are, said                 // "내 위치 어디야"
                default: if (console != null && console.Run(cmd, arg)) break;
                    Debug.Log($"[HoloApp] command '{cmd}' is not part of glasses mode"); break;
            }
        }

        /// "내 위치 어디야": where the glasses put you now (the place, the nearest thing you would know).
        void ShowWhere()
        {
            if (nav == null || !nav.Where(out string place, out string[] lines))
            {
                presenter.Subtitle("아직 위치를 못 맞췄어요 · 위치 QR을 보거나 [원점에서 맞추기]를 해 주세요", UiColors.Amber);
                return;
            }
            presenter.ShowCard("내 위치", lines);
            presenter.Subtitle($"지금 {place}에 있어요", Color.white);
        }

        /// "이거 확인해줘": the seat is the monitor you look at (the twin, TwinNav.LookedPc); its photo
        /// goes to the server, whose camera model says what is on it (the tag, if read, says which PC).
        public void Look()
        {
            string seat = nav != null ? nav.LookedPc : null;
            if (string.IsNullOrEmpty(seat))
            {
                presenter.Subtitle(nav != null && nav.Aligned ? "모니터를 바라보고 다시 말해 주세요"
                                                              : "위치 QR로 먼저 방 위치를 맞춰 주세요", Color.white);
                return;
            }
            StartCoroutine(TakePhoto(seat, "look"));
        }

        /// The asset tag at this seat: the app takes the photo itself (AppPhoto, holograms off) and
        /// sends it; the server reads it like any photo. No camera here (Editor, busy): the server's
        /// own camera (the view cast to the laptop) is asked instead, as before.
        public void ReadTag(string slotId)
        {
            // "QR 읽어줘" at a position QR: line up to it (a photo would only pause the QR tracker)
            if (QrAlign.Instance != null && QrAlign.Instance.AlignNow()) return;
            if (string.IsNullOrEmpty(slotId))
            {
                presenter.Subtitle("몇 번 자리인지 먼저 말해 주세요", Color.white);
                return;
            }
            StartCoroutine(TakePhoto(slotId));
        }

        // the position-QR tracker holds the photo camera: let go of it for the photo, then take it back.
        // mode null: read the asset tag on it; "look": what the camera model sees (Look)
        System.Collections.IEnumerator TakePhoto(string slotId, string mode = null)
        {
            var qr = QrAlign.Instance;
            var live = GetComponent<LiveCamera>();
            if (live != null) yield return live.Release();
            if (qr != null) yield return qr.Release();
            AppPhoto.Take(jpg =>
            {
                qr?.Resume();
                if (live != null) live.Resume();
                if (jpg != null) Debug.Log($"[Photo] {jpg.Length / 1024} KB for {slotId} ({mode ?? "tag"})");
                client.Photo(slotId, null, jpg != null ? System.Convert.ToBase64String(jpg) : null, mode);
            });
        }

        // the server does not need where you stand: the way is found on the glasses (TwinNav)
        public static Vector3 UserPos() => Vector3.zero;

        string Slot(string number) => int.TryParse(number, out var n) ? $"{client.room}-PC-{n:000}" : null;

        // ------------------------------------------------------------ dev console (Editor only)
        void OnGUI()
        {
            if (!showDevConsole) return;
            GUI.matrix = Matrix4x4.Scale(Vector3.one * Mathf.Max(1f, Screen.height / 900f));
            GUILayout.BeginArea(new Rect(10, 10, 360, 520), GUI.skin.box);
            scroll = GUILayout.BeginScrollView(scroll);

            GUILayout.Label(client.Connected
                ? $"서버 연결됨  RTT {client.RttMs:0} ms  대기 {client.PendingCount}"
                : $"서버 연결 중… {client.serverUrl}");

            GUILayout.Space(6);
            GUILayout.Label("재산표 (자리 번호 + 읽힌 번호, 또는 서버 카메라)");
            GUILayout.BeginHorizontal();
            GUILayout.Label($"{client.room} PC 번호", GUILayout.Width(110));
            slotNumber = GUILayout.TextField(slotNumber, GUILayout.Width(60));
            GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal();
            tagNumber = GUILayout.TextField(tagNumber, GUILayout.Width(170));
            if (GUILayout.Button("번호로 확인") && Slot(slotNumber) != null)
                client.Photo(Slot(slotNumber), $"재산번호 {tagNumber}");
            GUILayout.EndHorizontal();
            if (GUILayout.Button("서버 카메라로 재산표 읽기")) ReadTag(Slot(slotNumber));

            GUILayout.Space(6);
            if (voice != null)
            {
                GUILayout.Label($"마이크: {voice.Current}  레벨 {voice.Level:0.000} / 잡음 {voice.NoiseFloor:0.000}" +
                                (voice.ListenRemaining > 0 ? $"  ({voice.ListenRemaining:0}s)" : ""));
                GUILayout.BeginHorizontal();
                if (GUILayout.Button(voice.handsFree ? "항상 듣기 끄기" : "항상 듣기 켜기")) voice.handsFree = !voice.handsFree;
                if (!voice.handsFree && GUILayout.Button("듣기 8초")) voice.Listen(8f);
                var devs = Microphone.devices;
                if (devs.Length > 1 && GUILayout.Button("마이크 바꾸기"))
                {
                    int i = System.Array.IndexOf(devs, voice.device);
                    voice.StartMic(devs[(i + 1) % devs.Length]);
                }
                GUILayout.EndHorizontal();
                GUILayout.Label(string.IsNullOrEmpty(voice.device) ? "(기본 마이크)" : voice.device);
            }
            GUILayout.Label("글자로 말하기 (STT 건너뛰기)");
            speech = GUILayout.TextField(speech);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("보내기")) client.Utterance(speech, null, UserPos());
            if (GUILayout.Button("오늘 바뀐 거?")) client.Utterance("오늘 바뀐 거 정리해줘", null, UserPos());
            GUILayout.EndHorizontal();

            if (presenter.PendingConfirmId != null)
            {
                GUILayout.Space(6);
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("확인: 바꾸기")) presenter.Reply(true);
                if (GUILayout.Button("취소")) presenter.Reply(false);
                GUILayout.EndHorizontal();
            }

            GUILayout.EndScrollView();
            GUILayout.EndArea();
        }
    }
}
