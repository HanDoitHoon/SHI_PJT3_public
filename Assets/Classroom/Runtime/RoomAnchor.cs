// Remembers where the room was aligned, so it is done once and not on every Play.
// After an alignment a spatial anchor is dropped at the room root and persisted in the
// headset's anchor store (works over Holographic Remoting); the floor-plan stretch goes to
// PlayerPrefs. Next time the anchor is loaded and the room is put back on it, and it keeps
// following the anchor as the headset refines its map.
using System.Collections;
using System.Linq;
using Microsoft.MixedReality.OpenXR;
using Unity.Collections;
using UnityEngine;
using UnityEngine.XR.ARSubsystems;
using UnityEngine.XR.Management;

namespace HoloClassroom
{
    public class RoomAnchor : MonoBehaviour
    {
        public Transform root;

        XRAnchorSubsystem anchors;
        XRAnchorStore store;
        TrackableId current = TrackableId.invalidId;
        Vector3 stretch = Vector3.one;

        string Key => "room-" + (root != null ? root.name : "room");
        static Transform Space => Camera.main != null && Camera.main.transform.parent != null ? Camera.main.transform.parent : null;

        IEnumerator Ready()
        {
            if (store != null) yield break;
            float until = Time.unscaledTime + 5f;
            while (anchors == null && Time.unscaledTime < until)
            {
                anchors = XRGeneralSettings.Instance?.Manager?.activeLoader?.GetLoadedSubsystem<XRAnchorSubsystem>();
                if (anchors == null) yield return null;
            }
            if (anchors == null) { Debug.Log("[RoomAnchor] no anchor subsystem"); yield break; }
            // nothing else starts it (no ARAnchorManager in the rig): not running = no change
            // lists, so a loaded anchor was never seen ("saved anchor not found here" on site)
            if (!anchors.running) anchors.Start();
            var task = XRAnchorStore.LoadAnchorStoreAsync(anchors);
            float giveUp = Time.unscaledTime + 5f;          // it can hang when the session is still settling
            while (!task.IsCompleted && Time.unscaledTime < giveUp) yield return null;
            store = task.IsCompleted && !task.IsFaulted ? task.Result : null;
            if (store == null) Debug.Log("[RoomAnchor] anchor store not available");
        }

        /// Put the room back where it was last aligned. done(true) when it is.
        public IEnumerator Restore(System.Action<bool> done)
        {
            yield return Ready();
            if (store == null) { done(false); yield break; }
            if (!store.PersistedAnchorNames.Contains(Key))
            {
                Debug.Log($"[RoomAnchor] no saved '{Key}' (saved: {string.Join(", ", store.PersistedAnchorNames)})");
                done(false); yield break;
            }
            var id = store.LoadAnchor(Key);
            if (id == TrackableId.invalidId) { Debug.Log($"[RoomAnchor] '{Key}' would not load"); done(false); yield break; }
            // the anchor shows up in the subsystem once the headset has found it in its map
            float until = Time.unscaledTime + 8f;
            while (Time.unscaledTime < until)
            {
                if (TryPose(id, out _)) break;
                yield return null;
            }
            if (!TryPose(id, out var pose)) { Debug.Log("[RoomAnchor] saved anchor not found here"); done(false); yield break; }
            current = id;
            var s = PlayerPrefs.GetString(Key + ".stretch", "");
            var parts = s.Split(',');
            stretch = parts.Length == 2 && float.TryParse(parts[0], out var sx) && float.TryParse(parts[1], out var sz)
                ? new Vector3(sx, 1f, sz) : Vector3.one;
            Place(pose);
            Debug.Log($"[RoomAnchor] room restored from anchor '{Key}', stretch {stretch.x:0.000}/{stretch.z:0.000}");
            done(true);
        }

        /// Remember the room where it is now (after an alignment).
        public IEnumerator Save()
        {
            yield return Ready();
            if (store == null || anchors == null || Space == null) yield break;
            if (current != TrackableId.invalidId) anchors.TryRemoveAnchor(current);
            current = TrackableId.invalidId;
            stretch = root.localScale;
            PlayerPrefs.SetString(Key + ".stretch", $"{stretch.x:0.0000},{stretch.z:0.0000}");
            PlayerPrefs.Save();
            var sp = Space;
            var local = new Pose(sp.InverseTransformPoint(root.position), Quaternion.Inverse(sp.rotation) * root.rotation);
            if (!anchors.TryAddAnchor(local, out var a)) { Debug.Log("[RoomAnchor] could not add anchor"); yield break; }
            current = a.trackableId;
            // an anchor persists once it is tracked: try for a few seconds
            if (store.PersistedAnchorNames.Contains(Key)) store.UnpersistAnchor(Key);
            float until = Time.unscaledTime + 5f;
            bool ok = false;
            while (!ok && Time.unscaledTime < until)
            {
                ok = store.TryPersistAnchor(current, Key);
                if (!ok) yield return null;
            }
            Debug.Log(ok ? $"[RoomAnchor] room saved as '{Key}'" : "[RoomAnchor] could not save the anchor");
        }

        /// Stop holding the room on the saved anchor (a new alignment is about to move it).
        public void Forget()
        {
            if (current != TrackableId.invalidId && anchors != null) anchors.TryRemoveAnchor(current);
            current = TrackableId.invalidId;
        }

        void LateUpdate()
        {
            // follow the anchor: the headset nudges it as its map improves
            if (current != TrackableId.invalidId && TryPose(current, out var pose)) Place(pose);
        }

        void Place(Pose sessionPose)
        {
            var sp = Space;
            if (sp == null || root == null) return;
            root.localScale = stretch;
            root.SetPositionAndRotation(sp.TransformPoint(sessionPose.position), sp.rotation * sessionPose.rotation);
        }

        // anchor poses, kept up to date from the subsystem's change lists (drained once a frame)
        readonly System.Collections.Generic.Dictionary<TrackableId, XRAnchor> seen =
            new System.Collections.Generic.Dictionary<TrackableId, XRAnchor>();

        void Update()
        {
            if (anchors == null || !anchors.running) return;
            var changes = anchors.GetChanges(Allocator.Temp);
            try
            {
                foreach (var a in changes.added) seen[a.trackableId] = a;
                foreach (var a in changes.updated) seen[a.trackableId] = a;
                foreach (var id in changes.removed) seen.Remove(id);
            }
            finally { changes.Dispose(); }
        }

        bool TryPose(TrackableId id, out Pose pose)
        {
            pose = default;
            if (!seen.TryGetValue(id, out var a) || a.trackingState == TrackingState.None) return false;
            pose = a.pose;
            return true;
        }
    }
}
