// Position QR stickers: a printed code that says where it is, so seeing it puts 301호 (and so the
// building's plan, the arrows, the room you are in) right at once - no learning step, no buttons.
//   HCPOS|<frame>|<name>|<a>|<b>|<face>
//     frame "R301": 301호, a, b = room metres x, z (301.objects.json: x east, z north, front wall z = 0)
//     frame "3F"   : a, b = map px of that floor plan
//     face: the way the code looks out of its wall, degrees clockwise from north / map up
// (Server/tools/qr_sheet.py --pos prints them.) HoloLens 2 finds QR codes by itself and gives their
// pose (Mixed Reality OpenXR ARMarkerManager). Asset-tag QRs (a 재산번호) are read the same way, with
// no photo: held still in front of you, the PC nearest the code is the seat (TwinNav.NearestPc), and
// the number goes to the server as if a photo had been read (TagSeen -> HoloApp -> client.Photo).
// The QR tracker holds the photo camera: Release() before AppPhoto, Resume() after.
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.XR.ARSubsystems;
#if UNITY_WSA
using Microsoft.MixedReality.OpenXR;
#endif

namespace HoloClassroom
{
    public class QrAlign : MonoBehaviour
    {
        public const string Prefix = "HCPOS|";
        const float Settle = 1.0f;          // a code just found: its pose settles first (s)
        const float MaxDistance = 3.0f;     // farther, the pose of a small code is not good enough (m)
        const float Again = 3f;             // at most every 3 s while it stays in view
        const float MoveMin = 0.05f, TurnMin = 1.5f;   // and only when the room is this far off
        const float SayMove = 0.10f, SayTurn = 2f;     // a correction this big is said, smaller ones quietly
        const float Gone = 3f, Fresh = 1.5f;   // (the tracker updates a still code only now and then)           // out of view this long: settle again; seen within: in view
        const float TagSettle = 0.5f;       // an asset tag held still this long is read
        const float TagNear = 1.5f;         // and only this close (a tag across the room is not the one you check)
        const float TagSeat = 1.0f;         // the seat: the PC whose monitor is within this of the code (m)
        const float TagAgain = 15f;         // the same code again only after this (s)
        const float TagRetry = 2.5f;        // shorter retry when the room was not aligned / seat unknown yet
        // the 재산번호 forms server/tag.py TAG_RE knows: 301-PC-011, 24K-032, 2019-0123
        static readonly Regex TagRe = new Regex(
            @"(?<![0-9A-Z])(?:[0-9A-Z]{3,4}\s*[-–—]\s*[A-Z]{2,}\s*[-–—]\s*\d{2,3}|(?:\d{2}[A-Z]|\d{4})\s*[-–—]\s*\d{3,4})(?![0-9A-Z])");

        /// <summary>An asset tag QR was read: (seat id, what the code says).</summary>
        public static event System.Action<string, string> TagSeen;

        public static QrAlign Instance { get; private set; }
        public string Note { get; private set; } = "";

        class Mark
        {
            public string frame, name;
            public Vector2 at;
            public float face;
        }

        class Seen
        {
            public Transform t;
            public string text;
            public Mark mark;
            public bool isTag;                                // an asset number (TagRe), not a position QR
            public float first, last, applied = -100f, sentAt = -100f;
        }

        TwinNav nav;
        ActionPresenter presenter;
        readonly Dictionary<object, Seen> seen = new Dictionary<object, Seen>();
        float nextCheck;
#if UNITY_WSA
        ARMarkerManager markers;
#endif

        void Awake() => Instance = this;
        void OnDestroy() { if (Instance == this) Instance = null; }

        IEnumerator Start()
        {
            nav = GetComponent<TwinNav>();
            presenter = GetComponent<ActionPresenter>();
            // the rig comes up with the scene; give it a moment
            for (int i = 0; i < 50 && FindObjectOfType<XROrigin>() == null; i++) yield return new WaitForSeconds(0.2f);
#if UNITY_WSA
            try
            {
                var origin = FindObjectOfType<XROrigin>();
                if (origin == null) { Note = "QR: XR 리그 없음"; yield break; }
                markers = origin.GetComponent<ARMarkerManager>() ?? origin.gameObject.AddComponent<ARMarkerManager>();
                markers.defaultTransformMode = TransformMode.Center;
                markers.markersChanged += OnChanged;
                Note = "QR 위치 맞추기 켜짐";
            }
            catch (System.Exception e)
            {
                Debug.LogWarning("[QrAlign] QR tracking unavailable: " + e.Message);
                Note = "QR 추적 안 됨";
            }
#endif
        }

        // ------------------------------------------------------------ the photo camera
        /// <summary>Let go of the camera for a photo (AppPhoto); wait a moment for it to be free.</summary>
        public IEnumerator Release()
        {
            if (FlyingDragon.QrOrigin.Instance != null) FlyingDragon.QrOrigin.Instance.Paused = true;   // the same tracker
#if UNITY_WSA
            if (markers != null && markers.enabled)
            {
                markers.enabled = false;
                yield return new WaitForSeconds(0.4f);
            }
#endif
            yield break;
        }

        public void Resume()
        {
            if (FlyingDragon.QrOrigin.Instance != null) FlyingDragon.QrOrigin.Instance.Paused = false;
#if UNITY_WSA
            if (markers != null) markers.enabled = true;
#endif
        }

#if UNITY_WSA
        void OnChanged(ARMarkersChangedEventArgs args)
        {
            foreach (var m in args.added) See(m, m.transform, m.GetDecodedString());
            foreach (var m in args.updated)
                if (m.trackingState == TrackingState.Tracking)
                    See(m, m.transform, seen.TryGetValue(m, out var s) && !string.IsNullOrEmpty(s.text) ? s.text : m.GetDecodedString());
            foreach (var m in args.removed) seen.Remove(m);
        }
#endif

        void See(object key, Transform t, string text)
        {
            if (!seen.TryGetValue(key, out var s)) seen[key] = s = new Seen { t = t, first = Time.time };
            if (Time.time - s.last > Gone) s.first = Time.time;   // back in view: settle again
            s.last = Time.time;
            if (!string.IsNullOrEmpty(text) && text != s.text) { s.text = text; s.mark = Parse(text); s.isTag = s.mark == null && TagRe.IsMatch(text.ToUpperInvariant()); }
        }

        /// <summary>Editor test: a code with this text at this transform is in view.</summary>
        public void Simulate(string text, Transform t) => See(t, t, text);

        // asset tags in view: the one held still and close is read, at the seat nearest it
        void CheckTags(Camera cam)
        {
            foreach (var s in seen.Values)
            {
                if (!s.isTag || s.t == null) continue;
                if (Time.time - s.last > Fresh || Time.time - s.first < TagSettle || Time.time - s.sentAt < TagAgain) continue;
                if ((cam.transform.position - s.t.position).magnitude > TagNear) continue;
                s.sentAt = Time.time;
                // no seat (a QR on a tablet, or not lined up yet): sent all the same, the server finds
                // the PC by the number on the tag and shows its info card ("이 PC 정보" the same way)
                string seat = nav.NearestPc(s.t.position, TagSeat) ?? nav.LookedPc ?? "";
                Note = $"재산표 QR: {(seat == "" ? "자리 모름" : seat)}";
                Debug.Log($"[QrAlign] asset tag {s.text} at {seat}");
                TagSeen?.Invoke(seat, s.text.Trim());
                break;                                        // one tag per check
            }
        }

        static Mark Parse(string text)
        {
            if (text == null || !text.StartsWith(Prefix)) return null;
            var p = text.Split('|');
            if (p.Length < 6) return null;
            var ci = CultureInfo.InvariantCulture;
            if (!float.TryParse(p[3], NumberStyles.Float, ci, out var a) || !float.TryParse(p[4], NumberStyles.Float, ci, out var b) ||
                !float.TryParse(p[5], NumberStyles.Float, ci, out var f)) return null;
            // ASCII only on the code (a reader may take its bytes as Latin-1): the words are here
            string name = p[2].Trim();
            name = name == "front" ? "앞문 옆" : name == "back" ? "뒷문 옆" : name;
            return new Mark { frame = p[1].Trim(), name = name, at = new Vector2(a, b), face = f };
        }

        /// <summary>"위치 맞춰줘" / "QR 읽어줘" with a position QR in view (seen in the last 3 s): line up to it
        /// now, without waiting for it to settle. False when none is in view (then the caller goes on).</summary>
        public bool AlignNow()
        {
            var cam = Camera.main;
            if (nav == null || cam == null) return false;
            Seen best = null;
            foreach (var s in seen.Values)
                if (s.mark != null && s.t != null && Time.time - s.last < 3f && (best == null || s.last > best.last)) best = s;
            if (best == null) return false;
            if (!Apply(best, cam, true, out string why))
                presenter?.Subtitle($"위치 QR({best.mark.name})은 보이는데 못 맞췄어요 · {why}", UiColors.Amber);
            return true;
        }

        bool Apply(Seen s, Camera cam, bool force, out string why)
        {
            why = "";
            var toCam = cam.transform.position - s.t.position;
            if (toCam.magnitude > MaxDistance) { why = $"{toCam.magnitude:0.0} m: 3 m 안으로 와 주세요"; return false; }
            // a wall code: its normal is the horizontal one of its axes, turned toward you
            var n = Vector3.ProjectOnPlane(s.t.forward, Vector3.up);
            if (n.sqrMagnitude < 0.25f) { why = "QR이 기울어 있어요 · 세워서 보여 주세요"; return false; }
            n.Normalize();
            if (Vector3.Dot(n, toCam) < 0f) n = -n;
            if (!nav.MarkToRoom(s.mark.frame, s.mark.at, out var local)) { why = "다른 층 QR이에요"; return false; }
            bool first = !nav.Aligned;
            s.applied = Time.time;
            if (!nav.PlaceFromMark(s.t.position, n, local, s.mark.face, out var moved, out var turned,
                                   force ? 0f : MoveMin, force ? 0f : TurnMin))
            {
                Note = $"QR {s.mark.name}: 위치 맞음";
                if (force) presenter?.Subtitle($"QR({s.mark.name}) 위치 그대로 맞아요", Color.white);
                return true;
            }
            Note = $"QR {s.mark.name}: " + (first ? "맞춤" : $"{moved * 100f:0}cm · {turned:0.0}° 보정");
            Debug.Log("[QrAlign] " + Note);
            if (force || first || moved >= SayMove || turned >= SayTurn)
                presenter?.Subtitle(first ? $"QR({s.mark.name})로 위치를 맞췄어요" : $"QR({s.mark.name})로 위치 보정: {moved * 100f:0}cm · {turned:0}°", Color.white);
            return true;
        }

        void Update()
        {
            if (nav == null || Time.time < nextCheck) return;
            nextCheck = Time.time + 0.2f;
            var cam = Camera.main;
            if (cam == null) return;
            CheckTags(cam);
            foreach (var s in seen.Values)
            {
                if (s.mark == null || s.t == null) continue;
                if (Time.time - s.last > Fresh || Time.time - s.first < Settle || Time.time - s.applied < Again) continue;
                if (!Apply(s, cam, false, out _)) continue;
                if (Note.EndsWith("위치 맞음")) continue;
                break;                                            // one code per check
            }
        }
    }
}
