// Turns server actions into what the glasses show. Glasses mode: nothing is laid over the
// room (no 3D model, boxes or floor lines), only a few lines of text in view.
//   say      -> subtitle under the middle of the view
//   card     -> text card at the side of the view (read-only, so it may ride on the HUD)
//   confirm  -> question in a world popup with two buttons (saying "네" works too)
//   move     -> closes the open question (the ledger now matches)
//   status / highlight / ghost / arrow / fit -> not drawn: they belong to the 3D twin, which
//               glasses mode does not have; the server's own "say" in the same reply tells the user
// Everything is built from code so the scene only needs this component.
using System;
using System.Collections.Generic;
using MixedReality.Toolkit;
using MixedReality.Toolkit.SpatialManipulation;
using MixedReality.Toolkit.UX;
using TMPro;
using UnityEngine;
using UnityEngine.XR;

namespace HoloClassroom
{
    public class ActionPresenter : MonoBehaviour
    {
        public HoloClient client;
        public VoiceCapture voice;            // optional: shows listening state
        public TMP_FontAsset font;
        [Tooltip("Transparent unlit material; tinted per use.")]
        public Material overlayMaterial;

        public float subtitleSeconds = 5f;
        public float cardSeconds = 15f;
        public float hudDistance = 1.1f;
        [Tooltip("HUD follows where you look up/down too, not just the horizon.")]
        public bool hudFollowsGaze = true;

        public string PendingConfirmId { get; private set; }

        static readonly Dictionary<string, Color> Palette = new Dictionary<string, Color>
        {
            { "teal", new Color(0.17f, 0.83f, 0.77f) },
            { "amber", new Color(1f, 0.69f, 0.13f) },
            { "red", new Color(1f, 0.30f, 0.30f) },
            { "green", new Color(0.24f, 0.86f, 0.52f) },
        };
        static readonly Color PanelColor = new Color(0.01f, 0.01f, 0.015f, 0.95f);   // near black: keeps text readable

        readonly Dictionary<Color, Material> materials = new Dictionary<Color, Material>();

        Camera cam;
        Transform hud;
        GameObject hudCard, ckCard, confirm;
        TextMeshPro subtitle, statusLine, heard;
        ObjectManipulator hudGrab;
        Vector3 hudOffset;              // where the user put the HUD, in the head frame (zero = straight ahead)
        bool wasHeld;
        float subtitleHideAt, hudCardHideAt, heardHideAt;
        // hands-free: the server takes speech without "홀로야" for a while after it acted on some
        float awakeUntil;
        public float awakeSeconds = 10f;      // server: app.AWAKE_S

        // ------------------------------------------------------------ setup
        void Start()
        {
            cam = Camera.main;
            hud = new GameObject("HUD").transform;
            hud.SetParent(null, false);
            subtitle = MakeText(hud, "Subtitle", 0.55f, 0.028f, TextAlignmentOptions.Center);
            subtitle.transform.localPosition = new Vector3(0, -0.26f, 0);
            statusLine = MakeText(hud, "Status", 0.6f, 0.016f, TextAlignmentOptions.Center);
            statusLine.transform.localPosition = new Vector3(0, 0.30f, 0);
            statusLine.color = new Color(1, 1, 1, 0.6f);
            heard = MakeText(hud, "Heard", 0.55f, 0.02f, TextAlignmentOptions.Center);
            heard.transform.localPosition = new Vector3(0, -0.215f, 0);
            heard.color = Palette["teal"];
            BuildHudGrab();
            if (client != null) client.MessageReceived += OnMessage;
        }

        void OnDestroy()
        {
            if (hud != null) Destroy(hud.gameObject);
            if (client != null) client.MessageReceived -= OnMessage;
        }

        // ------------------------------------------------------------ dispatch
        void OnMessage(ServerMessage m)
        {
            if (m.type == "error")
            {
                Subtitle($"[{m.code}] {m.message}", Palette["red"]);
                return;
            }
            if (m.type != "actions" || m.actions == null) return;
            // heard but not meant for the glasses (no "홀로야"): show it dimmed, so a misheard
            // wake word is visible, but nothing happened
            bool ignored = !string.IsNullOrEmpty(m.transcript) && m.actions.Length == 0;
            if (!string.IsNullOrEmpty(m.transcript))
            {
                heard.text = ignored ? $"<size=80%>“{m.transcript}”{Lang.T(" · \"홀로야\"로 시작하면 들어요")}</size>"
                                     : $"“{m.transcript}”";
                heardHideAt = Time.time + (ignored ? subtitleSeconds * 0.6f : subtitleSeconds);
                if (!ignored) awakeUntil = Time.time + awakeSeconds;
                Debug.Log($"[Heard] {m.transcript} (stt {m.sttMs:0} ms){(ignored ? " ignored" : "")}");
            }
            if (!string.IsNullOrEmpty(m.seen))
            {
                // what the vision step read off the asset tag, so you can see the AI's input, not just its verdict
                heard.text = m.seen;
                heard.color = m.seen.Contains("실패") || m.seen.Contains("failed") ? Palette["amber"] : Palette["teal"];
                heardHideAt = Time.time + subtitleSeconds * 1.5f;
                Debug.Log($"[Seen] {m.seen}");
            }
            else if (ignored) heard.color = new Color(0.6f, 0.6f, 0.65f);
            else if (!string.IsNullOrEmpty(m.transcript)) heard.color = Palette["teal"];
            foreach (var a in m.actions)
            {
                try { Apply(a); }
                catch (Exception e) { Debug.LogException(e); }
            }
        }

        void Apply(ActionDto a)
        {
            switch (a.kind)
            {
                case "card": Card(a.title, a.lines); break;
                case "confirm": Confirm(a.confirmId, a.question); break;
                case "move": CloseConfirm(); break;
                case "say": Subtitle(a.text, Color.white); break;
                case "command": break;                   // HoloApp runs it
                case "status": case "highlight": case "ghost": case "arrow": case "fit":
                    break;                               // 3D twin actions: nothing to draw them on
                default: Debug.LogWarning($"[Presenter] unknown action '{a.kind}'"); break;
            }
        }

        // ------------------------------------------------------------ card
        void Card(string title, string[] lines)
        {
            string body = $"<b>{title}</b>";
            if (lines != null && lines.Length > 0) body += "\n<size=80%>" + string.Join("\n", lines) + "</size>";
            if (IsChecklistCard(title))
            {
                // the 점검표 stays up (left of view) until "점검표 꺼" / "그만": other cards do not replace it
                if (ckCard != null) Destroy(ckCard);
                ckCard = Panel(hud, "HUD Checklist", body, 0.42f);
                ckCard.transform.localPosition = new Vector3(-0.28f, 0.02f, 0);
                return;
            }
            if (hudCard != null) Destroy(hudCard);
            hudCard = Panel(hud, "HUD Card", body, 0.42f);      // read-only: may ride on the HUD
            hudCard.transform.localPosition = new Vector3(0.28f, 0.02f, 0);
            hudCardHideAt = float.PositiveInfinity;          // stays until the next card or "그만" / "카드 꺼"
        }

        // the server's checklist card: "301호 … 마감 점검 1/4" or "… 결과"
        static bool IsChecklistCard(string title) =>
            !string.IsNullOrEmpty(title) && System.Text.RegularExpressions.Regex.IsMatch(title, @"(\d+\s*/\s*\d+|결과|results?)\s*$",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        /// <summary>A card made on the glasses (e.g. "내 위치"): the same HUD card the server's cards use.</summary>
        public void ShowCard(string title, params string[] lines) => Card(title, lines);

        /// <summary>"점검표 꺼": the pinned checklist card and any other card go away.</summary>
        public void HideCards()
        {
            if (ckCard != null) Destroy(ckCard);
            if (hudCard != null) Destroy(hudCard);
        }

        // ------------------------------------------------------------ confirm
        void Confirm(string confirmId, string question)
        {
            if (confirm != null) Destroy(confirm);
            PendingConfirmId = confirmId;
            // a world popup, not on the HUD: a panel that follows your head runs away from the
            // finger reaching for its buttons
            confirm = Panel(null, "Confirm", $"<b>{question}</b>\n<size=75%>\"네\" 또는 \"바꿔줘\"라고 말해도 돼요</size>", 0.42f);
            float h = PanelHeight(confirm);
            PlaceInFront(confirm, 0.5f, -0.08f);
            Button(confirm.transform, "바꾸기", Palette["green"], new Vector3(-0.08f, -h * 0.5f - 0.035f, 0), () => Reply(true));
            Button(confirm.transform, "취소", Palette["red"], new Vector3(0.08f, -h * 0.5f - 0.035f, 0), () => Reply(false));
            GrabBar(confirm, h);
        }

        // a bar over the popup's top edge: pinch or grab it to pull the popup where you want.
        // Only the bar grabs, so pressing the buttons under it never drags it; on release the
        // popup turns to face you once and then holds still again.
        void GrabBar(GameObject panel, float height)
        {
            var go = new GameObject("Grab Bar");
            go.SetActive(false);
            go.transform.SetParent(panel.transform, false);
            go.transform.localPosition = new Vector3(0, height * 0.5f + 0.025f, 0);
            var bar = Primitive(PrimitiveType.Quad, "Handle");
            bar.transform.SetParent(go.transform, false);
            bar.transform.localScale = new Vector3(0.14f, 0.016f, 1f);
            bar.GetComponent<Renderer>().sharedMaterial = Tint(Color.white, 0.6f);
            var col = go.AddComponent<BoxCollider>();
            col.size = new Vector3(0.22f, 0.05f, 0.03f);              // a bit bigger than it looks
            var manip = go.AddComponent<ObjectManipulator>();
            manip.HostTransform = panel.transform;
            manip.AllowedManipulations = TransformFlags.Move;
            manip.ManipulationLogicTypes = new ObjectManipulator.LogicType
            {
                moveLogicType = typeof(MoveLogic),
                rotateLogicType = typeof(RotateLogic),
                scaleLogicType = typeof(ScaleLogic),
            };
            manip.selectExited.AddListener(_ =>
            {
                if (panel == null || cam == null) return;
                var d = Vector3.ProjectOnPlane(panel.transform.position - cam.transform.position, Vector3.up);
                if (d.sqrMagnitude > 1e-4f) panel.transform.rotation = Quaternion.LookRotation(d);
            });
            GrabOutline.On(go, this);
            go.SetActive(true);
        }

        /// A world-locked question with buttons in a 2-column grid under it (offline checklist).
        public GameObject Popup(string name, string richText, float width, (string label, Color color, Action click)[] buttons)
        {
            var p = Panel(null, name, richText, width);
            float h = PanelHeight(p);
            PlaceInFront(p, 0.5f, -0.08f);
            for (int i = 0; i < buttons.Length; i++)
            {
                var b = buttons[i];
                Button(p.transform, b.label, b.color,
                       new Vector3(i % 2 == 0 ? -0.07f : 0.07f, -h * 0.5f - 0.035f - (i / 2) * 0.06f, 0), b.click);
            }
            GrabBar(p, h);
            return p;
        }

        // stands `dist` m in front of you (`drop` m below eye level), turned to you once,
        // then held still in the room
        void PlaceInFront(GameObject panel, float dist, float drop)
        {
            if (cam == null) cam = Camera.main;
            if (cam == null) return;
            var eye = cam.transform;
            var fwd = Vector3.ProjectOnPlane(eye.forward, Vector3.up);
            if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.ProjectOnPlane(eye.up, Vector3.up);
            fwd.Normalize();
            panel.transform.position = eye.position + fwd * dist + Vector3.up * drop;
            panel.transform.rotation = Quaternion.LookRotation(fwd);
        }

        public void Reply(bool accept)
        {
            if (PendingConfirmId == null) return;
            client.ConfirmReply(PendingConfirmId, accept);
            CloseConfirm();
        }

        /// Close the question without answering: the server already dropped it ("취소", "그만").
        public void CloseConfirm()
        {
            if (confirm != null) Destroy(confirm);
            PendingConfirmId = null;
        }

        // ------------------------------------------------------------ HUD
        // a small handle under the subtitles, always there: pinch or grab it to put the HUD
        // somewhere else in view. Small on purpose: it must not catch touches meant for what
        // is behind it.
        void BuildHudGrab()
        {
            var go = new GameObject("HUD Grab");
            go.SetActive(false);
            go.transform.SetParent(hud, false);
            go.transform.localPosition = new Vector3(0, -0.31f, 0);
            var knob = Primitive(PrimitiveType.Quad, "Handle");
            knob.transform.SetParent(go.transform, false);
            knob.transform.localScale = new Vector3(0.08f, 0.012f, 1f);
            knob.GetComponent<Renderer>().sharedMaterial = Tint(Color.white, 0.45f);
            var col = go.AddComponent<BoxCollider>();
            col.size = new Vector3(0.12f, 0.04f, 0.02f);              // a bit bigger than it looks
            hudGrab = go.AddComponent<ObjectManipulator>();
            hudGrab.HostTransform = hud;
            hudGrab.AllowedManipulations = TransformFlags.Move;
            hudGrab.ManipulationLogicTypes = new ObjectManipulator.LogicType
            {
                moveLogicType = typeof(MoveLogic),
                rotateLogicType = typeof(RotateLogic),
                scaleLogicType = typeof(ScaleLogic),
            };
            GrabOutline.On(go, this);
            go.SetActive(true);
        }

        static float PanelHeight(GameObject panel)
        {
            var bg = panel.transform.Find("Background");
            return bg != null ? bg.localScale.y : 0.1f;
        }

        // ------------------------------------------------------------ subtitle / per-frame
        public void Subtitle(string text, Color color)
        {
            text = Lang.T(text);
            subtitle.text = text;
            subtitle.color = color;
            subtitleHideAt = Time.time + subtitleSeconds;
            Debug.Log($"[Say] {text}");
        }

        void LateUpdate()
        {
            if (cam == null) { cam = Camera.main; if (cam == null) return; }

            // HUD lazily follows the head at the offset the hand last left it (level with the
            // horizon unless hudFollowsGaze); it is laid out for 1.1 m, so scale it
            // to keep the same apparent size at other distances
            var fwd = hudFollowsGaze ? cam.transform.forward : Vector3.ProjectOnPlane(cam.transform.forward, Vector3.up);
            hud.localScale = Vector3.one * (hudDistance / 1.1f);
            if (fwd.sqrMagnitude < 1e-4f) fwd = cam.transform.up;
            fwd.Normalize();
            var view = Quaternion.LookRotation(fwd, Vector3.up);     // head frame without roll
            // grabbed: the hand moves it; let go: it keeps that spot in view from then on
            bool held = hudGrab != null && hudGrab.isSelected;
            if (held) wasHeld = true;
            else if (wasHeld)
            {
                wasHeld = false;
                var off = Quaternion.Inverse(view) * (hud.position - cam.transform.position);
                // stay in front of the eyes, at a readable distance
                if (off.z < 0.4f) off.z = 0.4f;
                hudOffset = off.normalized * Mathf.Clamp(off.magnitude, 0.5f, 2f);
            }
            if (!held)
            {
                var target = cam.transform.position + view * (hudOffset == Vector3.zero ? Vector3.forward * hudDistance : hudOffset);
                // stays in front while walking: eases over small moves (no jitter from head bob),
                // jumps when far off (first frame, turning around, tracking regained)
                float k = Vector3.Distance(hud.position, target) > 0.8f ? 1f : 1f - Mathf.Exp(-12f * Time.deltaTime);
                hud.position = Vector3.Lerp(hud.position, target, k);
            }
            hud.rotation = Quaternion.LookRotation(hud.position - cam.transform.position);

            if (subtitle.text.Length > 0 && Time.time > subtitleHideAt) subtitle.text = "";
            if (heard.text.Length > 0 && Time.time > heardHideAt) heard.text = "";
            if (hudCard != null && Time.time > hudCardHideAt) Destroy(hudCard);

            if (client != null)
            {
                // only when something is going on: a steady "connected" line floating in view is
                // one more thing in front of what you are looking at
                string link = client.Connected ? "" : $"서버 연결 중… ({client.ActiveUrl})";
                // hands-free listens all the time: "듣는 중" would never go away, so say only
                // when what you say now counts without "홀로야"
                bool always = voice != null && voice.handsFree;
                string doing = voice != null && voice.Current == VoiceCapture.State.Speaking ? "말하는 중"
                             : client.PendingCount > 0 ? "알아듣는 중…"
                             : always && Time.time < awakeUntil ? $"<color=#5d5>듣고 있어요</color> {awakeUntil - Time.time:0}"
                             : !always && voice != null && voice.Current == VoiceCapture.State.Listening ? "듣는 중" : "";
                statusLine.text = Lang.T(link.Length > 0 && doing.Length > 0 ? link + " · " + doing : link + doing);
            }
        }

        // ------------------------------------------------------------ builders
        Material panelMaterial;

        /// How far behind its text a panel's backing sits (local +z). Behind the deepest a
        /// pressed button face sinks (0.001 + ButtonFeel.Sink): the backing writes depth and
        /// would hide a pressed face in front of it otherwise.
        public const float BackingDepth = 0.008f;

        /// Draw order on a panel: backing (-1), then button faces (0), then text (1). Order in
        /// layer is sorted before distance; left to distance, the near-black backing was drawn
        /// over some button faces and turned them black, which is invisible on HoloLens.
        public const int BackingOrder = -1;

        /// Button face opacity. Over the near-black backing a face shows alpha x its colour,
        /// and on HoloLens dark = see-through: 0.6 left the teal and blue faces too faint.
        const float FaceAlpha = 0.85f;

        /// Panel backing: the overlay tint, but it writes depth. Drawn before all text (text has
        /// a higher order in layer), it lets its own text through (3 mm in front) and hides text
        /// that is behind the panel (HUD lines, other cards) instead of it showing through.
        public Material PanelMaterial
        {
            get
            {
                if (panelMaterial == null)
                {
                    panelMaterial = new Material(Tint(PanelColor, PanelColor.a)) { name = "Panel" };
                    panelMaterial.SetFloat("_ZWrite", 1f);
                }
                return panelMaterial;
            }
        }

        public Material Tint(Color c, float alpha)
        {
            c.a = alpha;
            if (materials.TryGetValue(c, out var m)) return m;
            m = new Material(overlayMaterial);
            m.SetColor("_BaseColor", c);
            materials[c] = m;
            return m;
        }

        GameObject Primitive(PrimitiveType type, string name)
        {
            var go = GameObject.CreatePrimitive(type);
            go.name = name;
            DestroyImmediate(go.GetComponent<Collider>());   // overlays must never block touches (immediate: interactables scan colliders in Awake)
            go.transform.SetParent(transform, true);
            return go;
        }

        public TextMeshPro MakeText(Transform parent, string name, float width, float size, TextAlignmentOptions align)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            var t = go.AddComponent<TextMeshPro>();
            if (font != null) t.font = font;
            t.fontSize = size * 10f;                          // TextMeshPro: fontSize 1 ≈ 0.1 m line
            t.alignment = align;
            t.enableWordWrapping = true;
            t.rectTransform.sizeDelta = new Vector2(width, 0.1f);
            t.text = "";
            // Text and its backing quad are both in the transparent queue, which Unity sorts by
            // distance to each renderer's centre. A panel's text sits off the quad's centre, so
            // from many angles the near-black quad was drawn over it and dimmed it to black,
            // and black is see-through on HoloLens: the text vanished. Order in layer is sorted
            // before distance, so text always comes after every quad; panel backings write
            // depth (PanelMaterial) so text behind a panel stays hidden.
            t.sortingOrder = 1;
            return t;
        }

        /// Text with a dark backing quad sized to the text (dark = see-through on HoloLens,
        /// but it keeps text readable in the editor and in MRC captures).
        GameObject Panel(Transform parent, string name, string richText, float width)
        {
            richText = Lang.T(richText);
            var root = new GameObject(name);
            root.transform.SetParent(parent, false);
            var text = MakeText(root.transform, "Text", width - 0.03f, 0.022f, TextAlignmentOptions.TopLeft);
            text.text = richText;
            var h = text.GetPreferredValues(richText, width - 0.03f, 0f).y + 0.03f;
            text.rectTransform.sizeDelta = new Vector2(width - 0.03f, h - 0.03f);

            var bg = Primitive(PrimitiveType.Quad, "Background");
            bg.transform.SetParent(root.transform, false);
            bg.transform.localPosition = new Vector3(0, 0, BackingDepth);
            bg.transform.localRotation = Quaternion.identity;
            bg.transform.localScale = new Vector3(width, h, 1);
            bg.GetComponent<Renderer>().sharedMaterial = PanelMaterial;
            bg.GetComponent<Renderer>().sortingOrder = BackingOrder;
            return root;
        }

        public GameObject Button(Transform parent, string label, Color color, Vector3 localPos, Action onClick)
        {
            var go = new GameObject($"Button {label}");
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;
            var face = Primitive(PrimitiveType.Quad, "Face");
            face.transform.SetParent(go.transform, false);
            face.transform.localScale = new Vector3(0.13f, 0.05f, 1);
            face.transform.localPosition = new Vector3(0, 0, 0.001f);
            face.GetComponent<Renderer>().sharedMaterial = Tint(color, FaceAlpha);
            var t = MakeText(go.transform, "Label", 0.13f, 0.022f, TextAlignmentOptions.Center);
            t.rectTransform.sizeDelta = new Vector2(0.13f, 0.05f);
            LangLabel.On(t, label);
            var box = go.AddComponent<BoxCollider>();         // collider before the interactable
            box.size = new Vector3(0.135f, 0.055f, 0.03f);     // fills the gaps of a 2-column grid: no dead spots
            box.center = new Vector3(0f, 0f, -0.005f);         // mostly in front of the face, where the finger comes from
            // Two ways in, one click:
            //   finger  -> ButtonFeel reads the index fingertip joints itself (touch = click).
            //              MRTK's poke is switched off here: under Holographic Remoting its
            //              PokeInteractor flickered on and off every 0.1-0.5 s and lost the
            //              button within 1-3 frames, so the press progress never left 0.
            //   hand ray / gaze + pinch -> PressableButton, as before (click on release).
            var button = go.AddComponent<PressableButton>();
            button.DisableInteractorType(new SystemInterfaceType(typeof(IPokeInteractor)));
            var feel = go.AddComponent<ButtonFeel>();
            void Fire(string how)
            {
                if (!ButtonFeel.Accept()) return;               // a second press right after: the finger bounced
                feel.Clicked();
                Debug.Log($"[Button] {label} ({how})");
                onClick();
            }
            feel.Init(button, face.transform, box, Tint(color, FaceAlpha), Tint(Color.Lerp(color, Color.white, 0.35f), 1f),
                      Tint(Color.white, 1f), () => Fire("finger"));
            feel.BuildOutline(Tint(Color.white, 1f), new Vector2(0.13f, 0.05f));
            button.OnClicked.AddListener(() => Fire("ray"));
            return go;
        }
    }

    /// A button's finger touch and what a press feels like.
    ///
    /// Touch: every frame both index fingertips (hand joints, not MRTK's poke interactor) are
    /// put into the button's local space. A fingertip that has been in front of the face
    /// (armed) and then reaches it fires once; it fires again only after coming back out in
    /// front. Coming in from the side or from behind, or a button appearing under a finger,
    /// does not fire. Local units: +z away from you, face at 0.001.
    ///
    /// Feel: the face lights up while a finger or ray is on it, sinks as the finger pushes,
    /// flashes white with a click sound when it fires. Presses within 0.35 s of the last one
    /// are dropped (any button), so a bounce or a button swapped in under the finger does not fire.
    public class ButtonFeel : MonoBehaviour
    {
        const float Sink = 0.004f, Cooldown = 0.35f, FlashSec = 0.15f;
        const float TouchZ = -0.003f;                 // fires once the tip is this close to the face
        const float ArmZ = -0.008f, ReachZ = -0.07f;  // in front of the face between these: armed
        const float BackZ = 0.03f;                    // a tip further behind than this is not touching
        const float Margin = 1.25f;                   // arming/near zone is this much wider than the face
        [Tooltip("Touch area as a multiple of the face (a small button on a moving palm needs more).")]
        public float grow = 1f;
        /// This hand's fingertip never presses (the hand the button sits on).
        public XRNode? ignoreHand;
        static float lastClick = -10f;
        static AudioClip clickClip;
        static readonly XRNode[] Hands = { XRNode.LeftHand, XRNode.RightHand };

        PressableButton button;
        Transform face;
        Renderer faceRenderer;
        Material normal, hover, flash;
        AudioSource audioSource;
        Action onTouch;
        Vector2 half, centre;
        readonly bool[] armed = new bool[2];
        float flashUntil, push;

        /// A fingertip is on or just in front of this button (a panel holds still meanwhile).
        public bool FingerNear { get; private set; }

        public static bool Accept()
        {
            if (Time.unscaledTime - lastClick < Cooldown) return false;
            lastClick = Time.unscaledTime;
            return true;
        }

        public void Init(PressableButton b, Transform f, BoxCollider box, Material normalMat, Material hoverMat,
                         Material flashMat, Action touched)
        {
            button = b; face = f; normal = normalMat; hover = hoverMat; flash = flashMat; onTouch = touched;
            half = new Vector2(box.size.x, box.size.y) * 0.5f;
            centre = new Vector2(box.center.x, box.center.y);
            faceRenderer = f.GetComponent<Renderer>();
            audioSource = gameObject.AddComponent<AudioSource>();
            audioSource.playOnAwake = false;
            audioSource.spatialBlend = 1f;
            audioSource.minDistance = 0.3f;
            audioSource.volume = 0.7f;
        }

        // ---- white frame that runs round the button while it is targeted (ray, gaze or finger),
        // like the HoloLens shell: two strokes start at the top middle and run down both sides
        // to meet at the bottom middle.
        const float LinePad = 0.003f, LineWidth = 0.002f, LineZ = 0.0003f;   // in front of the face
        const float DrawSec = 0.18f, UndrawSec = 0.1f;
        readonly Transform[] strokes = new Transform[6];
        Vector2 frameHalf;
        float drawn;

        public void BuildOutline(Material mat, Vector2 faceSize)
        {
            frameHalf = faceSize * 0.5f + Vector2.one * LinePad;
            for (int i = 0; i < strokes.Length; i++)
            {
                var q = GameObject.CreatePrimitive(PrimitiveType.Quad);
                q.name = "Outline";
                DestroyImmediate(q.GetComponent<Collider>());      // never block a touch
                var r = q.GetComponent<Renderer>();
                r.sharedMaterial = mat;
                r.sortingOrder = 2;                                 // over face and label
                q.transform.SetParent(transform, false);
                q.SetActive(false);
                strokes[i] = q.transform;
            }
        }

        void UpdateOutline(bool on)
        {
            if (strokes[0] == null) return;
            float before = drawn;
            drawn = Mathf.MoveTowards(drawn, on ? 1f : 0f, Time.unscaledDeltaTime / (on ? DrawSec : UndrawSec));
            if (drawn == before && (drawn == 0f || drawn == 1f) && strokes[0].gameObject.activeSelf == (drawn > 0f)) return;

            // one half: top middle -> top right corner -> bottom right corner -> bottom middle
            float w = frameHalf.x, h = frameHalf.y;
            float len = w + 2f * h + w, left = Mathf.SmoothStep(0f, 1f, drawn) * len;
            var a = new[] { new Vector2(0f, h), new Vector2(w, h), new Vector2(w, -h), new Vector2(0f, -h) };
            for (int s = 0; s < 3; s++)
            {
                var from = a[s]; var to = a[s + 1];
                float segLen = Vector2.Distance(from, to);
                float d = Mathf.Clamp(left, 0f, segLen);
                left -= segLen;
                for (int side = 0; side < 2; side++)
                {
                    var t = strokes[s * 2 + side];
                    bool show = d > 1e-5f;
                    if (t.gameObject.activeSelf != show) t.gameObject.SetActive(show);
                    if (!show) continue;
                    var f = from; var e = from + (to - from).normalized * d;
                    if (side == 1) { f.x = -f.x; e.x = -e.x; }
                    var mid = (f + e) * 0.5f;
                    bool horizontal = Mathf.Abs(e.x - f.x) > Mathf.Abs(e.y - f.y);
                    t.localPosition = new Vector3(mid.x, mid.y, LineZ);
                    t.localScale = horizontal ? new Vector3(d + LineWidth, LineWidth, 1f)
                                              : new Vector3(LineWidth, d + LineWidth, 1f);
                }
            }
        }

        public void Clicked()
        {
            flashUntil = Time.unscaledTime + FlashSec;
            if (clickClip == null) clickClip = MakeClick();
            audioSource.PlayOneShot(clickClip);
        }

        void Update()
        {
            if (button == null) return;
            Touch();
            float p = Mathf.Max(button.GetSelectionProgress(), push);
            face.localPosition = new Vector3(0f, 0f, 0.001f + Sink * p);
            var m = Time.unscaledTime < flashUntil ? flash : button.isHovered || FingerNear || p > 0f ? hover : normal;
            if (faceRenderer.sharedMaterial != m) faceRenderer.sharedMaterial = m;
            UpdateOutline(button.isHovered || button.isSelected || FingerNear);
        }

        void OnDisable()                                   // shown again: draw it in afresh
        {
            drawn = 0f;
            foreach (var t in strokes) if (t != null) t.gameObject.SetActive(false);
        }

        void Touch()
        {
            FingerNear = false;
            push = 0f;
            var hands = XRSubsystemHelpers.HandsAggregator;
            for (int i = 0; i < Hands.Length; i++)
            {
                if (hands == null || Hands[i] == ignoreHand ||
                    !hands.TryGetJoint(TrackedHandJoint.IndexTip, Hands[i], out var tip))
                {
                    armed[i] = false;                                   // lost the hand: start over
                    continue;
                }
                var p = transform.InverseTransformPoint(tip.Position);
                float dx = Mathf.Abs(p.x - centre.x), dy = Mathf.Abs(p.y - centre.y);
                bool onFace = dx <= half.x * grow && dy <= half.y * grow;
                bool nearFace = dx <= half.x * grow * Margin && dy <= half.y * grow * Margin;
                if (!nearFace || p.z < ReachZ || p.z > BackZ) { armed[i] = false; continue; }

                FingerNear = true;
                push = Mathf.Max(push, Mathf.Clamp01((p.z - ArmZ) / (TouchZ - ArmZ)));
                if (p.z < ArmZ) armed[i] = true;                        // in front: ready
                else if (p.z >= TouchZ && onFace && armed[i])
                {
                    armed[i] = false;                                   // once per push
                    onTouch?.Invoke();
                }
            }
        }

        // a short tick: 1.6 kHz with a fast decay, made here so there is no audio asset
        static AudioClip MakeClick()
        {
            const int rate = 44100;
            int n = rate * 40 / 1000;
            var data = new float[n];
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)rate;
                data[i] = Mathf.Sin(2f * Mathf.PI * 1600f * t) * Mathf.Exp(-t * 120f) * 0.8f;
            }
            var clip = AudioClip.Create("Click", n, 1, rate, false);
            clip.SetData(data, 0);
            return clip;
        }
    }
}
