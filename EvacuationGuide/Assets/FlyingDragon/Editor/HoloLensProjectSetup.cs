using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using MixedReality.Toolkit;
using MixedReality.Toolkit.Editor;
using UnityEditor;
using UnityEditor.XR.Management;
using UnityEditor.XR.Management.Metadata;
using UnityEditor.XR.OpenXR.Features;
using UnityEngine;
using UnityEngine.XR.Management;
using UnityEngine.XR.OpenXR;

namespace FlyingDragon.EditorTools
{
    /// <summary>
    /// One-click HoloLens 2 project configuration (OpenXR + MRTK3):
    /// - XR loader: OpenXR for UWP (device) and Standalone (Holographic Remoting from the editor)
    /// - OpenXR feature groups and the interaction profiles MRTK3 needs (hands, eye gaze)
    /// - UWP build settings (ARM64, D3D project) and app capabilities
    /// - Default MRTK3 profile
    /// Menu: FlyingDragon > Configure HoloLens 2
    /// </summary>
    public static class HoloLensProjectSetup
    {
        const string k_OpenXRLoader = "UnityEngine.XR.OpenXR.OpenXRLoader";
        const string k_MRTKProfilePath = "Packages/org.mixedrealitytoolkit.core/Configuration/Default Profiles/MRTKProfile.asset";

        static readonly string[] k_DeviceFeatures =
        {
            "MixedRealityFeaturePlugin",      // Microsoft Mixed Reality (HoloLens) runtime features
            "HandTrackingFeaturePlugin",      // Microsoft hand tracking
            "MotionControllerFeaturePlugin",  // controller models (harmless on HoloLens)
            "MicrosoftHandInteraction",       // HoloLens hand interaction profile (air tap, pinch)
            // EyeGazeInteraction is left off: requesting eye gaze makes HoloLens start its eye
            // calibration (follow-the-gems) for every new wearer, which this app doesn't need.
            "HandTracking",                  // Unity XR Hands (used by MRTK3)
        };

        [MenuItem("FlyingDragon/Configure HoloLens 2")]
        public static void ConfigureMenu() { Debug.Log(Configure()); }

        /// <summary>
        /// Play-mode Holographic Remoting on/off. While it is on, entering Play waits for the
        /// HoloLens (Holographic Remoting Player) at the given IP; with it off, Play uses MRTK's
        /// input simulator on the PC.
        /// </summary>
        public static string SetPlayModeRemoting(bool enabled, string hololensIp = null)
        {
            var settings = OpenXRSettings.GetSettingsForBuildTargetGroup(BuildTargetGroup.Standalone);
            var remoting = settings?.GetFeatures().FirstOrDefault(f => f.GetType().Name == "PlayModeRemotingPlugin");
            if (remoting == null) return "PlayModeRemotingPlugin not found";
            remoting.enabled = enabled;
            if (enabled && !string.IsNullOrEmpty(hololensIp))
            {
                // Mixed Reality OpenXR 1.11 keeps the host in a RemotingSettings object
                // (UserSettings/...json), loaded via the internal GetOrLoadRemotingSettings();
                // it is written back to disk when the plugin asset serializes.
                const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var rs = remoting.GetType().GetMethod("GetOrLoadRemotingSettings", any)?.Invoke(remoting, null);
                var host = rs?.GetType().GetProperty("RemoteHostName", any);
                if (host == null) return "RemotingSettings.RemoteHostName not found";
                host.SetValue(rs, hololensIp);
                remoting.GetType().GetMethod("SaveSettings", any)?.Invoke(remoting, null);
            }
            EditorUtility.SetDirty(remoting);

            // Editor Play uses the Standalone XR settings. Without a HoloLens, starting OpenXR there
            // brings up the remoting runtime with no device, and the editor crashes when Play stops
            // (Mixed Reality OpenXR scene-understanding thread). The simulator doesn't need XR.
            if (EditorBuildSettings.TryGetConfigObject(XRGeneralSettings.k_SettingsKey, out XRGeneralSettingsPerBuildTarget perTarget) && perTarget != null)
            {
                var standalone = perTarget.SettingsForBuildTarget(BuildTargetGroup.Standalone);
                if (standalone != null) standalone.InitManagerOnStart = enabled;
                EditorUtility.SetDirty(perTarget);
            }
            AssetDatabase.SaveAssets();
            return $"Play mode remoting {(enabled ? "ON" : "OFF")}{(enabled && hololensIp != null ? " -> " + hololensIp : "")}";
        }

        [MenuItem("FlyingDragon/Play Mode Remoting Off (simulator)")]
        static void RemotingOffMenu() { Debug.Log(SetPlayModeRemoting(false)); }

        public static string Configure()
        {
            var log = new StringBuilder();

            SetupLoader(BuildTargetGroup.WSA, log);
            SetupLoader(BuildTargetGroup.Standalone, log);

            SetupOpenXR(BuildTargetGroup.WSA, "com.microsoft.openxr.featureset.hololens", k_DeviceFeatures, log, "EyeGazeInteraction");
            // Standalone is only used for Holographic Remoting from the editor's Play mode
            // (PlayModeRemotingPlugin). AppRemotingPlugin is for a separate remote PC app and
            // conflicts with "Initialize XR on Startup", so keep it off.
            // Play-mode remoting stays off until a HoloLens IP is known (SetPlayModeRemoting):
            // while on with no device, entering Play stalls waiting for the connection.
            SetupOpenXR(BuildTargetGroup.Standalone, null, k_DeviceFeatures, log, "AppRemotingPlugin", "PlayModeRemotingPlugin", "EyeGazeInteraction");

            SetupPlayer(log);
            SetupMRTK(log);

            AssetDatabase.SaveAssets();
            return log.ToString();
        }

        static void SetupLoader(BuildTargetGroup group, StringBuilder log)
        {
            if (!EditorBuildSettings.TryGetConfigObject(XRGeneralSettings.k_SettingsKey, out XRGeneralSettingsPerBuildTarget perTarget) || perTarget == null)
            {
                perTarget = ScriptableObject.CreateInstance<XRGeneralSettingsPerBuildTarget>();
                if (!AssetDatabase.IsValidFolder("Assets/XR")) AssetDatabase.CreateFolder("Assets", "XR");
                AssetDatabase.CreateAsset(perTarget, "Assets/XR/XRGeneralSettingsPerBuildTarget.asset");
                EditorBuildSettings.AddConfigObject(XRGeneralSettings.k_SettingsKey, perTarget, true);
            }
            if (!perTarget.HasSettingsForBuildTarget(group)) perTarget.CreateDefaultSettingsForBuildTarget(group);
            if (!perTarget.HasManagerSettingsForBuildTarget(group)) perTarget.CreateDefaultManagerSettingsForBuildTarget(group);

            var settings = perTarget.SettingsForBuildTarget(group);
            settings.InitManagerOnStart = true;
            bool ok = XRPackageMetadataStore.AssignLoader(settings.AssignedSettings, k_OpenXRLoader, group);
            EditorUtility.SetDirty(perTarget);
            log.AppendLine($"[{group}] OpenXR loader: {(ok ? "assigned" : "already assigned / failed")}");
        }

        static void SetupOpenXR(BuildTargetGroup group, string featureSetId, string[] featureTypes, StringBuilder log, params string[] disableTypes)
        {
            var sets = OpenXRFeatureSetManager.FeatureSetsForBuildTarget(group);
            if (sets != null)
                foreach (var s in sets) s.isEnabled = s.featureSetId == featureSetId;
            OpenXRFeatureSetManager.SetFeaturesFromEnabledFeatureSets(group);
            if (featureSetId != null) log.AppendLine($"[{group}] feature group {featureSetId} enabled");

            var settings = OpenXRSettings.GetSettingsForBuildTargetGroup(group);
            if (settings == null) { log.AppendLine($"[{group}] no OpenXR settings"); return; }
            var wanted = new HashSet<string>(featureTypes);
            var unwanted = new HashSet<string>(disableTypes);
            foreach (var f in settings.GetFeatures())
            {
                var name = f.GetType().Name;
                if (wanted.Contains(name)) f.enabled = true;
                else if (unwanted.Contains(name)) f.enabled = false;
                else continue;
                EditorUtility.SetDirty(f);
            }
            var on = new List<string>();
            foreach (var f in settings.GetFeatures()) if (f.enabled) on.Add(f.GetType().Name);
            settings.renderMode = OpenXRSettings.RenderMode.SinglePassInstanced;
            settings.depthSubmissionMode = OpenXRSettings.DepthSubmissionMode.Depth16Bit;
            EditorUtility.SetDirty(settings);
            log.AppendLine($"[{group}] enabled features: {string.Join(", ", on)}");
        }

        static void SetupPlayer(StringBuilder log)
        {
            PlayerSettings.companyName = "FlyingDragon";
            PlayerSettings.productName = "flyingdragonV2";
            PlayerSettings.WSA.packageName = "FlyingDragonV2";
            PlayerSettings.WSA.applicationDescription = "4F evacuation floor plan AR guide (HoloLens 2)";

            var caps = new[]
            {
                PlayerSettings.WSACapability.SpatialPerception,       // spatial mapping / anchors
                PlayerSettings.WSACapability.GazeInput,               // eye tracking
                PlayerSettings.WSACapability.WebCam,                  // QR code tracking
                PlayerSettings.WSACapability.Microphone,              // voice commands
                PlayerSettings.WSACapability.InternetClient,
                PlayerSettings.WSACapability.InternetClientServer,
                PlayerSettings.WSACapability.PrivateNetworkClientServer, // Holographic Remoting / local servers
            };
            foreach (var c in caps) PlayerSettings.WSA.SetCapability(c, true);

            EditorUserBuildSettings.wsaUWPBuildType = WSAUWPBuildType.D3D;
            EditorUserBuildSettings.wsaArchitecture = "ARM64";
            EditorUserBuildSettings.wsaSubtarget = WSASubtarget.HoloLens;
            PlayerSettings.SetScriptingBackend(BuildTargetGroup.WSA, ScriptingImplementation.IL2CPP);
            QualitySettings.SetQualityLevel(0, true);   // lowest quality preset: HoloLens 2 is a mobile GPU
            log.AppendLine("[Player] UWP ARM64 / D3D / HoloLens, capabilities set, package FlyingDragonV2");
        }

        static void SetupMRTK(StringBuilder log)
        {
            var profile = AssetDatabase.LoadAssetAtPath<MRTKProfile>(k_MRTKProfilePath);
            if (profile == null) { log.AppendLine("[MRTK] default profile not found"); return; }
            // MRTKSettings' accessors aren't public in MRTK3 3.2, so go through reflection.
            const BindingFlags any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
            var type = typeof(MRTKSettings);
            var settings = type.GetMethod("GetOrCreateSettings", any)?.Invoke(null, null) as Object;
            var set = type.GetMethod("SetProfileForBuildTarget", any);
            if (settings == null || set == null) { log.AppendLine("[MRTK] settings API not found - assign the profile in Project Settings > MRTK3"); return; }
            set.Invoke(settings, new object[] { BuildTargetGroup.WSA, profile });
            set.Invoke(settings, new object[] { BuildTargetGroup.Standalone, profile });
            EditorUtility.SetDirty(settings);
            log.AppendLine("[MRTK] default MRTKProfile assigned (UWP, Standalone)");
        }
    }
}
