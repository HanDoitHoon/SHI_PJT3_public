// The MRTK XR Rig's camera has a TrackedPoseDriver with no binding for its tracking state.
// With ignoreTrackingState off, this Input System version then reads the state as None and
// the driver drops every head pose it gets: the camera stays at the rig origin, looking
// straight ahead, and every hologram (panels, the palm menu, the room) rides along with your
// head. Measured under Holographic Remoting: the HMD device had the head pose, the camera
// stayed at (0,0,0) until ignoreTrackingState was turned on.
//
// So for every TrackedPoseDriver whose tracking state is unbound, ignore it (the pose
// actions themselves still come from the headset). Runs on every scene load.
using UnityEngine;
using UnityEngine.InputSystem.XR;
using UnityEngine.SceneManagement;

namespace HoloClassroom
{
    public static class HeadTrackingFix
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Init()
        {
            Apply();
            SceneManager.sceneLoaded -= OnLoaded;
            SceneManager.sceneLoaded += OnLoaded;
        }

        static void OnLoaded(Scene scene, LoadSceneMode mode) => Apply();

        static void Apply()
        {
            foreach (var tpd in Object.FindObjectsOfType<TrackedPoseDriver>(true))
            {
                if (tpd.ignoreTrackingState) continue;
                var state = tpd.trackingStateInput.action;
                if (state != null && state.bindings.Count > 0) continue;
                tpd.ignoreTrackingState = true;
                Debug.Log($"[Head] {tpd.name}: tracking state unbound, ignoring it so the head pose is applied");
            }
        }
    }
}
