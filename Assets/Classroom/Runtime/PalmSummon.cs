// Palm menu, like HoloLens' own start button: open a hand with the palm towards your face
// and a small [메뉴] button sits in the middle of that palm. Tap it with the other hand's
// index finger (or pinch it with the ray) and the console comes to where
// you look and stays there, fixed in the room. Lower the hand and the button goes away.
//
// The button rides on the palm joint itself, 1 cm off the skin, no easing: it is where the
// palm is, so the finger finds it. Once a finger is near, it holds still and stays up even if
// the palm test flickers; its touch area is larger than its face; after a summon it stays
// hidden until the hand is lowered, so one tap is one summon. Pressing it goes through ButtonFeel's own fingertip touch (MRTK's poke
// flickers under Remoting).
//
// Palm test as MRTK's HandConstraintPalmUp: the palm joint's up axis against the gaze,
// plus the hand must be in view and flat (a relaxed hand at your side, or one holding
// something, does not count). Either hand.
using MixedReality.Toolkit;
using MixedReality.Toolkit.Subsystems;
using UnityEngine;
using UnityEngine.XR;

namespace HoloClassroom
{
    public class PalmSummon : MonoBehaviour
    {
        [Tooltip("Palm-to-face angle (deg) that still counts as facing you.")]
        public float facingAngle = 45f;
        [Tooltip("The hand must be within this angle of where you look (deg).")]
        public float inViewAngle = 35f;
        [Tooltip("The button floats this far off the palm, towards you (m).")]
        public float lift = 0.01f;
        [Tooltip("Keep the button this long after the palm turns away (s), so tapping it does not hide it.")]
        public float graceSec = 0.6f;

        [Tooltip("After summoning, the palm must be down this long (s) before the button comes back.")]
        public float rearmSec = 0.4f;

        ActionPresenter presenter;
        Transform button;
        ButtonFeel feel;
        float lastUp = -10f;
        bool waitDown;                       // just summoned: hidden until the hand is lowered
        XRNode holding = XRNode.LeftHand;   // never the enum default (LeftEye): the joint lookup throws on it

        void Start()
        {
            presenter = GetComponent<ActionPresenter>();
            button = presenter.Button(transform, "메뉴", UiColors.Teal, Vector3.zero, Summon).transform;
            button.name = "Palm Menu Button";
            button.localScale = Vector3.one * 0.5f;      // 6.5 x 2.5 cm: fits inside a palm
            feel = button.GetComponent<ButtonFeel>();
            feel.grow = 1.6f;                            // ~10 x 4 cm to touch: the palm and the finger both wobble
            button.gameObject.SetActive(false);
        }

        void Summon()
        {
            GetComponent<HoloConsole>()?.Summon();
            foreach (var panel in GetComponentsInChildren<PanelMover>())
                panel.follow = false;                    // summoned: fixed where it came
            button.gameObject.SetActive(false);
            lastUp = -10f;
            waitDown = true;
            Debug.Log("[Palm] panels summoned and fixed");
        }

        void Update()
        {
            var cam = Camera.main;
            var hands = XRSubsystemHelpers.HandsAggregator;
            if (cam == null || hands == null || button == null) return;

            // A finger is reaching for it: hold the button exactly where it is and keep it up,
            // even if the palm test flickers (the other hand next to the palm confuses tracking).
            if (button.gameObject.activeSelf && feel.FingerNear)
            {
                lastUp = Time.unscaledTime;
                return;
            }

            // stay on the palm it is on while that one is up; otherwise take either
            bool up = PalmUp(hands, holding, cam, out var spot);
            if (!up)
            {
                var other = holding == XRNode.LeftHand ? XRNode.RightHand : XRNode.LeftHand;
                if (PalmUp(hands, other, cam, out spot)) { up = true; holding = other; }
            }

            if (waitDown)                                // just summoned: lower the hand first
            {
                if (up) lastUp = Time.unscaledTime;
                else if (Time.unscaledTime - lastUp > rearmSec) { waitDown = false; lastUp = -10f; }
                if (button.gameObject.activeSelf) button.gameObject.SetActive(false);
                return;
            }

            if (up)
            {
                if (Time.unscaledTime - lastUp > graceSec) Debug.Log($"[Palm] menu button on the {(holding == XRNode.LeftHand ? "left" : "right")} palm");
                lastUp = Time.unscaledTime;
                feel.ignoreHand = holding;               // its own fingers never press it
                button.position = spot;
                var away = button.position - cam.transform.position;   // face you square on
                if (away.sqrMagnitude > 1e-4f) button.rotation = Quaternion.LookRotation(away, Vector3.up);
            }
            bool show = Time.unscaledTime - lastUp <= graceSec;
            if (button.gameObject.activeSelf != show) button.gameObject.SetActive(show);
        }

        /// Palm towards you, hand flat and in view; spot is the middle of the palm, just off
        /// the skin towards your eyes.
        bool PalmUp(IHandsAggregatorSubsystem hands, XRNode hand, Camera cam, out Vector3 spot)
        {
            spot = Vector3.zero;
            if (!hands.TryGetJoint(TrackedHandJoint.Palm, hand, out var palm)) return false;
            var head = cam.transform;
            if (Vector3.Angle(head.forward, palm.Position - head.position) > inViewAngle) return false;
            float dot = Vector3.Dot(palm.Up, head.forward);
            if (dot < 0f || Mathf.Acos(Mathf.Clamp01(dot)) * Mathf.Rad2Deg > facingAngle) return false;
            // flat: the plane through palm, index tip and ring tip lies along the palm
            if (!hands.TryGetJoint(TrackedHandJoint.IndexTip, hand, out var index) ||
                !hands.TryGetJoint(TrackedHandJoint.RingTip, hand, out var ring)) return false;
            var n = Vector3.Cross(index.Position - palm.Position, ring.Position - index.Position);
            if (n.sqrMagnitude < 1e-8f) return false;
            float a = Vector3.Angle(n, palm.Up);
            if (a > 45f && a < 135f) return false;
            spot = palm.Position + (head.position - palm.Position).normalized * lift;
            return true;
        }
    }
}
