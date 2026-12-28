// Play Mode Remoting reads its target (HoloLens IP) from
//   UserSettings/MixedRealityOpenXRRemotingSettings.asset   (per machine, gitignored)
// but caches it the first time Play is pressed, so editing that file later had no
// effect until Unity restarted. This drops the cache right before entering Play mode,
// so the file (or the Mixed Reality > Remoting window) is always re-read.
// The plugin class is internal, so it is found by type name via reflection.
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.XR.OpenXR;

namespace HoloClassroom.EditorTools
{
    [InitializeOnLoad]
    static class RemotingHost
    {
        const string SettingsFile = "UserSettings/MixedRealityOpenXRRemotingSettings.asset";

        static RemotingHost()
        {
            EditorApplication.playModeStateChanged += s =>
            {
                if (s == PlayModeStateChange.ExitingEditMode) Reload();
                // A domain reload in the middle of a remoting session leaves OpenXR half
                // torn down and the editor crashes on the next stop. Unity's default
                // "Recompile And Continue Playing" does exactly that when a script is
                // saved during Play, so hold reloads until Play ends (this project only).
                if (s == PlayModeStateChange.EnteredPlayMode) EditorApplication.LockReloadAssemblies();
                if (s == PlayModeStateChange.ExitingPlayMode) StopHandTracking();
                if (s == PlayModeStateChange.EnteredEditMode) EditorApplication.UnlockReloadAssemblies();
            };
        }

        // Stopping Play tears the remoting session down while MRTK's hand subsystem is
        // still calling xrLocateHandJointsEXT on the dead hand tracker (the log fills
        // with XR_ERROR_HANDLE_INVALID) and the editor then aborts with a C++ runtime
        // error. Stop the hand subsystems first, before the session goes away.
        static void StopHandTracking()
        {
            var hands = new System.Collections.Generic.List<MixedReality.Toolkit.Subsystems.HandsSubsystem>();
            SubsystemManager.GetSubsystems(hands);
            foreach (var h in hands)
            {
                try { if (h.running) h.Stop(); }
                catch (System.Exception e) { Debug.LogWarning($"[RemotingHost] stop hands: {e.Message}"); }
            }
            if (hands.Count > 0) Debug.Log($"[RemotingHost] stopped {hands.Count} hand subsystem(s) before leaving Play");
        }

        static void Reload()
        {
            var settings = OpenXRSettings.GetSettingsForBuildTargetGroup(BuildTargetGroup.Standalone);
            if (settings == null) return;
            foreach (var f in settings.GetFeatures())
            {
                if (f == null || f.GetType().Name != "PlayModeRemotingPlugin" || !f.enabled) continue;
                var cache = f.GetType().GetField("m_remotingSettings", BindingFlags.Instance | BindingFlags.NonPublic);
                cache?.SetValue(f, null);
                Debug.Log($"[RemotingHost] Play Mode Remoting target: {ReadHost() ?? "(not set)"}");
                return;
            }
        }

        static string ReadHost()
        {
            if (!File.Exists(SettingsFile)) return null;
            var m = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(SettingsFile),
                "\"<RemoteHostName>k__BackingField\"\\s*:\\s*\"([^\"]*)\"");
            return m.Success && m.Groups[1].Value.Length > 0 ? m.Groups[1].Value : null;
        }
    }
}
