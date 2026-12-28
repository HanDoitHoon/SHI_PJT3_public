// A hand-operated panel in the headset (HoloConsole): text, a two-column
// grid of buttons and a grab bar, and where it sits in the room.
//
//   - buttons right under the bar, text below them: the text changes length (RTT, prompts)
//     but never shifts a button you are reaching for
//   - it stays in the room like any object, fixed: looking away or walking around it does
//     not move or turn it. It is put in front of you once (when the head is first tracked);
//     [앞으로] or the wrist menu (PalmSummon) bring it back. Following can be turned on
//     ([따라옴 켜기]): then it comes back once you walked off (further than maxDistance).
//     HoloLens 2 sees about ±21° across and ±14° up/down, so it is kept small, within easy
//     reach (0.45 m) where its buttons can be poked without a straight arm.
//   - grab the bar (pinch from afar or grab up close) and put it anywhere: it stays there
//   - it holds still while a finger or hand ray is on it
using System.Collections.Generic;
using MixedReality.Toolkit;
using MixedReality.Toolkit.SpatialManipulation;
using TMPro;
using UnityEngine;

namespace HoloClassroom
{
    public static class UiColors
    {
        public static readonly Color Teal = new Color(0.17f, 0.83f, 0.77f), Blue = new Color(0.55f, 0.62f, 1f),
                                     Grey = new Color(0.6f, 0.6f, 0.6f), Amber = new Color(1f, 0.7f, 0.2f),
                                     Red = new Color(1f, 0.4f, 0.4f), Green = new Color(0.4f, 0.85f, 0.4f);
    }

    public class PanelMover : MonoBehaviour
    {
        // 0.45 m, not 0.6: at 0.6 the arm is fully out and still has to push the button in,
        // and the text is 33 % smaller in the eye (worse after Holographic Remoting's video
        // compression smears thin Hangul strokes)
        public float distance = 0.45f;
        [Tooltip("Where the panel's centre sits: right / up of where you look (m).")]
        public Vector2 offset;
        public float startScale = 0.7f;
        [Tooltip("Comes back once you walked off. Off: it stays where it was put (the default).")]
        public bool follow = false;
        [Tooltip("Walked off: further than this from the panel (m)...")]
        public float maxDistance = 2.5f;
        [Tooltip("...for this long (s).")]
        public float leaveDelay = 1.5f;

        public TextMeshPro Text { get; private set; }
        /// A finger or a hand ray is on one of its buttons or the bar (updated every frame).
        public bool InUse { get; private set; }

        const float BarHeight = 0.03f, BarGap = 0.003f;
        const float Col = 0.068f, Row = 0.056f;          // button grid (buttons are 0.13 x 0.05)
        const float Pad = 0.01f;

        Transform bg, bar, barFace;
        BoxCollider barBox;
        TextMeshPro barText;
        bool moving, placed, laidOut;
        float centerY;                                   // local y of the panel's middle
        float leftSince = -1f;

        /// A new panel under parent: background, text, grab bar.
        public static PanelMover Create(Transform parent, string name, ActionPresenter presenter,
                                        float textWidth, float textSize, Vector2 offset)
        {
            var panel = new GameObject(name).transform;
            // kept out of the room hierarchy: the alignment moves, turns and stretches the
            // room root, and a panel under it would be skewed with it
            panel.SetParent(parent, false);
            panel.SetParent(null, true);
            var m = panel.gameObject.AddComponent<PanelMover>();
            m.owner = parent;
            m.offset = offset;
            m.Text = presenter.MakeText(panel, "Text", textWidth, textSize, TextAlignmentOptions.TopLeft);
            m.bg = m.Quad(panel, "Background", presenter.PanelMaterial);
            m.bg.GetComponent<Renderer>().sortingOrder = ActionPresenter.BackingOrder;
            m.BuildBar(presenter);
            panel.localScale = Vector3.one * m.startScale;
            // hidden until asked for (palm up, see PalmSummon): the room comes first, not menus
            m.Hide();
            return m;
        }

        Transform Quad(Transform parent, string name, Material mat)
        {
            var quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
            quad.name = name;
            DestroyImmediate(quad.GetComponent<Collider>());
            quad.GetComponent<Renderer>().sharedMaterial = mat;
            quad.transform.SetParent(parent, false);
            return quad.transform;
        }

        void BuildBar(ActionPresenter presenter)
        {
            // face and label while active (TextMeshPro on an inactive object fails to load its
            // font), then off so collider and manipulator wake up together
            var go = new GameObject("Grab Bar");
            bar = go.transform;
            bar.SetParent(transform, false);
            barFace = Quad(bar, "Face", presenter.Tint(UiColors.Blue, 0.6f));
            barFace.localPosition = new Vector3(0f, 0f, 0.002f);
            barText = presenter.MakeText(bar, "Label", 0.2f, 0.011f, TextAlignmentOptions.Center);
            LangLabel.On(barText, "≡ 잡고 옮기기 ≡");
            go.SetActive(false);
            barBox = go.AddComponent<BoxCollider>();
            var manip = go.AddComponent<ObjectManipulator>();
            manip.HostTransform = transform;
            manip.AllowedManipulations = TransformFlags.Move;
            // runtime AddComponent leaves these unresolved
            manip.ManipulationLogicTypes = new ObjectManipulator.LogicType
            {
                moveLogicType = typeof(MoveLogic),
                rotateLogicType = typeof(RotateLogic),
                scaleLogicType = typeof(ScaleLogic),
            };
            manip.selectExited.AddListener(_ =>                     // put down by hand: it stays there,
            {                                                        // square to you
                follow = false;
                var cam = Camera.main;
                if (cam != null) FaceUser(cam);
            });
            go.SetActive(true);
        }

        /// Lay out text and buttons (two columns; a single button is centred).
        public void Layout(string body, IReadOnlyList<Transform> buttons, float width)
        {
            body = Lang.T(body);
            Text.text = body;
            float tw = width - 2 * Pad;
            float h = string.IsNullOrEmpty(body) ? 0f : Text.GetPreferredValues(body, tw, 0f).y;
            Text.rectTransform.sizeDelta = new Vector2(tw, h);

            for (int i = 0; i < buttons.Count; i++)
            {
                float x = buttons.Count == 1 ? 0f : i % 2 == 0 ? -Col : Col;
                buttons[i].localPosition = new Vector3(x, -Pad - Row * 0.5f - (i / 2) * Row, 0f);
            }
            float textTop = -Pad - ((buttons.Count + 1) / 2) * Row;
            Text.transform.localPosition = new Vector3(0f, textTop - h * 0.5f, 0f);
            float bottom = textTop - h - (h > 0f ? Pad : 0f);
            bg.localScale = new Vector3(width, -bottom, 1f);
            bg.localPosition = new Vector3(0f, bottom * 0.5f, ActionPresenter.BackingDepth);

            bar.localPosition = new Vector3(0f, BarGap + BarHeight * 0.5f, 0f);
            barFace.localScale = new Vector3(width, BarHeight, 1f);
            barBox.size = new Vector3(width, BarHeight, 0.02f);
            barText.rectTransform.sizeDelta = new Vector2(width, BarHeight);
            centerY = (BarGap + BarHeight + bottom) * 0.5f;
            laidOut = true;
        }

        // Hidden = scaled to nothing, not deactivated: text and buttons are still being made
        // under a hidden panel, and TextMeshPro does not set up under an inactive object
        bool hidden;
        float shownScale = 1f;

        /// Out of sight until the next Summon (the panel's [접기]).
        public void Hide()
        {
            if (hidden) return;
            shownScale = transform.localScale.x;
            transform.localScale = Vector3.zero;
            hidden = true;
        }

        public void Summon()
        {
            var cam = Camera.main;
            if (cam == null) return;
            if (hidden) { transform.localScale = Vector3.one * shownScale; hidden = false; }
            placed = true;
            transform.position = Target(cam);
            FaceUser(cam);
            moving = false;
        }

        public void ScaleBy(float f) =>
            transform.localScale = Vector3.one * Mathf.Clamp(transform.localScale.x * f, 0.5f, 2f);

        Vector3 Target(Camera cam)
        {
            var fwd = Vector3.ProjectOnPlane(cam.transform.forward, Vector3.up);
            if (fwd.sqrMagnitude < 1e-4f) fwd = cam.transform.up;
            fwd.Normalize();
            var right = Vector3.Cross(Vector3.up, fwd);
            // the panel hangs from its pivot (top edge): put its middle where it should be
            return cam.transform.position + fwd * distance + right * offset.x
                   + Vector3.up * (offset.y - centerY * transform.localScale.y);
        }

        Transform owner;

        void LateUpdate()
        {
            if (owner == null) { Destroy(gameObject); return; }   // its console/checklist is gone
            var cam = Camera.main;
            if (cam == null || !laidOut) return;          // its size decides where it goes
            // Placed once, on the first frame the head is really tracked. Under Holographic
            // Remoting the camera sits at the rig's default pose until the headset streams one,
            // and drops back there whenever tracking is lost: re-placing on such jumps made the
            // panel keep coming after you. After this it never moves or turns by itself;
            // [앞으로] and the wrist menu (PalmSummon) bring it back.
            if (!placed)
            {
                if (!HeadTracked(cam)) return;
                placed = true;
                if (hidden) return;         // still put away: the palm brings it out (and places it then)
                Summon();
            }

            InUse = false;
            foreach (var i in GetComponentsInChildren<StatefulInteractable>())
                if (i.isHovered || i.isSelected) { InUse = true; break; }
            if (!InUse)                                       // fingers: ButtonFeel tracks them, not MRTK
                foreach (var f in GetComponentsInChildren<ButtonFeel>())
                    if (f.FingerNear) { InUse = true; break; }

            if (InUse) { leftSince = -1f; moving = false; return; }   // never under a finger
            if (follow) Follow(cam);                          // only if turned on ([따라옴 켜기])
        }

        // the rig's default pose, exactly: no headset pose has arrived (or tracking is lost)
        static bool HeadTracked(Camera cam) =>
            cam.transform.localPosition != Vector3.zero || cam.transform.localRotation != Quaternion.identity;

        Quaternion Facing(Camera cam)
        {
            var away = Vector3.ProjectOnPlane(transform.position - cam.transform.position, Vector3.up);
            return away.sqrMagnitude > 1e-4f ? Quaternion.LookRotation(away) : transform.rotation;
        }

        void FaceUser(Camera cam) => transform.rotation = Facing(cam);

        void Follow(Camera cam)
        {
            var flat = Vector3.ProjectOnPlane(transform.position - cam.transform.position, Vector3.up);
            bool gone = flat.magnitude > maxDistance;
            if (!gone) leftSince = -1f;
            else if (leftSince < 0f) leftSince = Time.unscaledTime;
            else if (Time.unscaledTime - leftSince >= leaveDelay) moving = true;
            if (!moving) return;
            var target = Target(cam);
            transform.position = Vector3.Lerp(transform.position, target, 1f - Mathf.Exp(-4f * Time.deltaTime));
            FaceUser(cam);
            if ((transform.position - target).sqrMagnitude < 0.02f * 0.02f) moving = false;
        }
    }
}
