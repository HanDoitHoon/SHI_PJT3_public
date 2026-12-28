using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEditor.XR.Management;
using UnityEditor.XR.Management.Metadata;
using UnityEditor.XR.OpenXR.Features;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.XR.Management;
using UnityEngine.XR.OpenXR;
using UnityEngine.XR.OpenXR.Features.Interactions;

/// <summary>
/// HoloLens 2 project setup (Unity 2022.3 + OpenXR + MRTK3). Scene: HoloClassroom/Build Glasses Scene.
///   Tools/HoloLens/1. Configure Project          (batch: HoloLensSetup.ConfigureBatch)
/// </summary>
public static class HoloLensSetup
{
    const string SettingsDir = "Assets/Settings";
    const string MrtkProfilePath = "Packages/org.mixedrealitytoolkit.core/Configuration/Default Profiles/MRTKProfile.asset";
    const string HoloLensFeatureSetId = "com.microsoft.openxr.featureset.hololens";
    static readonly string[] StandaloneRemotingFeatureIds =
    {
        "com.microsoft.openxr.feature.playmoderemoting",   // Holographic Remoting for Play Mode
        "com.microsoft.openxr.feature.hololens",           // Mixed Reality Features
        "com.microsoft.openxr.feature.handtracking",       // articulated hands
        "com.microsoft.openxr.feature.controller",         // motion controller models
    };

    // ------------------------------------------------------------------ project
    [MenuItem("Tools/HoloLens/1. Configure Project")]
    public static void Configure()
    {
        ConfigurePlayer();
        ConfigureUrp();
        ConfigureXR(BuildTargetGroup.WSA);
        ConfigureXR(BuildTargetGroup.Standalone);   // editor Play mode / simulation
        ConfigureMrtkProfile();
        AssetDatabase.SaveAssets();
        Debug.Log("[HoloLens] Project configured");
    }

    static void ConfigurePlayer()
    {
        PlayerSettings.companyName = "HoloClassroom";
        PlayerSettings.productName = "HoloClassroom";
        PlayerSettings.colorSpace = ColorSpace.Linear;

        EditorUserBuildSettings.wsaUWPBuildType = WSAUWPBuildType.D3D;
        EditorUserBuildSettings.wsaArchitecture = "ARM64";
        // empty = "Latest installed"; the build program parses this as a version number,
        // so a display name like "Visual Studio 2022" makes the UWP build fail
        EditorUserBuildSettings.wsaUWPVisualStudioVersion = "";
        EditorUserBuildSettings.wsaUWPSDK = "10.0.22621.0";
        EditorUserBuildSettings.wsaMinUWPSDK = "10.0.19041.0";

        foreach (var cap in new[]
                 {
                     PlayerSettings.WSACapability.InternetClient,
                     PlayerSettings.WSACapability.InternetClientServer,
                     PlayerSettings.WSACapability.PrivateNetworkClientServer,
                     PlayerSettings.WSACapability.WebCam,
                     PlayerSettings.WSACapability.Microphone,
                     PlayerSettings.WSACapability.SpatialPerception,
                     PlayerSettings.WSACapability.GazeInput,
                 })
            PlayerSettings.WSA.SetCapability(cap, true);
    }

    static void ConfigureUrp()
    {
        Directory.CreateDirectory(SettingsDir);
        string rendererPath = $"{SettingsDir}/HoloLens-Renderer.asset";
        string pipelinePath = $"{SettingsDir}/HoloLens-URP.asset";

        var renderer = AssetDatabase.LoadAssetAtPath<UniversalRendererData>(rendererPath);
        if (renderer == null)
        {
            renderer = ScriptableObject.CreateInstance<UniversalRendererData>();
            AssetDatabase.CreateAsset(renderer, rendererPath);
        }

        var urp = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(pipelinePath);
        if (urp == null)
        {
            urp = UniversalRenderPipelineAsset.Create(renderer);
            AssetDatabase.CreateAsset(urp, pipelinePath);
        }

        // HoloLens 2 is a mobile GPU rendering two eyes at 60 fps: keep the pipeline lean
        urp.supportsHDR = false;
        urp.msaaSampleCount = 1;
        urp.renderScale = 1f;
        urp.supportsCameraDepthTexture = false;
        urp.supportsCameraOpaqueTexture = false;
        urp.shadowDistance = 0f;
        EditorUtility.SetDirty(urp);

        GraphicsSettings.defaultRenderPipeline = urp;
        for (int i = 0; i < QualitySettings.names.Length; i++)
        {
            QualitySettings.SetQualityLevel(i, false);
            QualitySettings.renderPipeline = urp;
        }
    }

    static void ConfigureXR(BuildTargetGroup group)
    {
        // XR Plug-in Management: OpenXR loader for this build target
        EditorBuildSettings.TryGetConfigObject(XRGeneralSettings.k_SettingsKey, out XRGeneralSettingsPerBuildTarget perTarget);
        string assetPath = $"{SettingsDir}/XRGeneralSettingsPerBuildTarget.asset";
        if (perTarget == null)
        {
            perTarget = ScriptableObject.CreateInstance<XRGeneralSettingsPerBuildTarget>();
            AssetDatabase.CreateAsset(perTarget, assetPath);
            EditorBuildSettings.AddConfigObject(XRGeneralSettings.k_SettingsKey, perTarget, true);
        }
        assetPath = AssetDatabase.GetAssetPath(perTarget);

        var general = perTarget.SettingsForBuildTarget(group);
        if (general == null)
        {
            general = ScriptableObject.CreateInstance<XRGeneralSettings>();
            general.name = $"{group} Settings";
            perTarget.SetSettingsForBuildTarget(group, general);
            AssetDatabase.AddObjectToAsset(general, assetPath);
        }
        if (general.Manager == null)
        {
            var manager = ScriptableObject.CreateInstance<XRManagerSettings>();
            manager.name = $"{group} Providers";
            general.Manager = manager;
            AssetDatabase.AddObjectToAsset(manager, assetPath);
        }
        general.InitManagerOnStart = true;
        XRPackageMetadataStore.AssignLoader(general.Manager, "UnityEngine.XR.OpenXR.OpenXRLoader", group);
        EditorUtility.SetDirty(perTarget);

        // OpenXR features
        FeatureHelpers.RefreshFeatures(group);
        if (group == BuildTargetGroup.WSA)
        {
            var set = OpenXRFeatureSetManager.GetFeatureSetWithId(group, HoloLensFeatureSetId);
            if (set != null)
            {
                set.isEnabled = true;
                OpenXRFeatureSetManager.SetFeaturesFromEnabledFeatureSets(group);
            }
            else Debug.LogError("[HoloLens] Microsoft HoloLens feature set not found");
        }
        else if (group == BuildTargetGroup.Standalone)
        {
            // editor Play mode streams to the device via Holographic Remoting:
            // the HoloLens-side features must also be on for Standalone
            foreach (var id in StandaloneRemotingFeatureIds)
            {
                var f = FeatureHelpers.GetFeatureWithIdForBuildTarget(group, id);
                if (f != null) { f.enabled = true; EditorUtility.SetDirty(f); }
                else Debug.LogError($"[HoloLens] OpenXR feature not found: {id}");
            }
        }

        var openxr = OpenXRSettings.GetSettingsForBuildTargetGroup(group);
        openxr.renderMode = OpenXRSettings.RenderMode.SinglePassInstanced;
        openxr.depthSubmissionMode = OpenXRSettings.DepthSubmissionMode.Depth16Bit;   // hologram stability
        // interaction profiles used by MRTK3 (hands + eye gaze)
        EnableFeature<EyeGazeInteraction>(openxr);
        EnableFeature<MicrosoftHandInteraction>(openxr);
        EnableFeature<HandInteractionProfile>(openxr);
        EditorUtility.SetDirty(openxr);
    }

    static void EnableFeature<T>(OpenXRSettings settings) where T : UnityEngine.XR.OpenXR.Features.OpenXRFeature
    {
        var f = settings.GetFeature<T>();
        if (f != null) { f.enabled = true; EditorUtility.SetDirty(f); }
    }

    static void ConfigureMrtkProfile()
    {
        // MRTKSettings.GetOrCreateSettings() is internal in MRTK 3.2; SetProfileForBuildTarget is public
        var settingsType = System.Type.GetType("MixedReality.Toolkit.Editor.MRTKSettings, MixedReality.Toolkit.Core.Editor");
        var getOrCreate = settingsType?.GetMethod("GetOrCreateSettings", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        var settings = getOrCreate?.Invoke(null, null);
        var profile = AssetDatabase.LoadAssetAtPath<ScriptableObject>(MrtkProfilePath);
        if (settings == null || profile == null)
        {
            Debug.LogError($"[HoloLens] MRTK settings/profile not found (type={settingsType}, profile={profile})");
            return;
        }
        var set = settingsType.GetMethod("SetProfileForBuildTarget");
        foreach (var g in new[] { BuildTargetGroup.WSA, BuildTargetGroup.Standalone })
            set.Invoke(settings, new object[] { g, profile });
        EditorUtility.SetDirty((Object)settings);
    }

    // ------------------------------------------------------------------ batch entry points
    public static void ConfigureBatch() { Configure(); EditorApplication.Exit(0); }
}
