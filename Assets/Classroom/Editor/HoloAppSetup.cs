// Builds the glasses scene: the MRTK rig and one app object (HoloClient + ActionPresenter +
// VoiceCapture + HoloApp; HoloApp adds the 피난 안내 mode), plus the assets they need: a
// dynamic Korean TMP font and a transparent overlay material. Glasses mode has no room model:
// nothing in the scene stands for the room.
//   menu:  HoloClassroom/Build Glasses Scene
//   batch: Unity -batchmode -quit -projectPath . -executeMethod HoloAppSetup.BuildGlassesSceneBatch
using System.IO;
using HoloClassroom;
using TMPro;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.TextCore.LowLevel;

public static class HoloAppSetup
{
    public const string ScenePath = "Assets/Scenes/Glasses.unity";
    const string Room = "301";                 // the server's default room (Rooms/301.objects.json)
    const string FontDir = "Assets/Classroom/Fonts";
    const string FontTtfPath = FontDir + "/MalgunGothic.ttf";
    const string FontAssetPath = FontDir + "/MalgunGothic SDF.asset";
    const string OverlayPath = "Assets/Classroom/Materials/HoloOverlay.mat";
    const string RigPrefabPath = "Packages/org.mixedrealitytoolkit.input/Assets/Prefabs/MRTK XR Rig.prefab";
    const string SimulatorPrefabPath = "Packages/org.mixedrealitytoolkit.input/Simulation/Prefabs/MRTKInputSimulator.prefab";
    const string TmpEssentials = "Packages/com.unity.textmeshpro/Package Resources/TMP Essential Resources.unitypackage";

    [MenuItem("HoloClassroom/Import TMP Essentials")]
    public static void ImportTmpEssentials()
    {
        if (AssetDatabase.IsValidFolder("Assets/TextMesh Pro")) { Debug.Log("[HoloApp] TMP essentials already present"); return; }
        AssetDatabase.ImportPackage(TmpEssentials, false);
        Debug.Log("[HoloApp] TMP essentials imported");
    }

    [MenuItem("HoloClassroom/Build Glasses Scene")]
    public static void BuildGlassesScene()
    {
        var font = CreateKoreanFont();
        var overlay = CreateOverlayMaterial();
        Directory.CreateDirectory(Path.GetDirectoryName(ScenePath));

        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        AddRig();

        var app = new GameObject("HoloApp");
        var client = app.AddComponent<HoloClient>();
        client.room = Room;
        var presenter = app.AddComponent<ActionPresenter>();
        presenter.client = client;
        presenter.font = font;
        presenter.overlayMaterial = overlay;
        presenter.hudFollowsGaze = true;
        presenter.hudDistance = 0.8f;
        var voice = app.AddComponent<VoiceCapture>();
        voice.client = client;
        presenter.voice = voice;
        app.AddComponent<HoloApp>();

        EditorSceneManager.SaveScene(scene, ScenePath);
        // the only scene of the app (the old floor / zone / desk scenes are gone)
        EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };
        AssetDatabase.SaveAssets();
        Debug.Log("[HoloApp] glasses scene saved: " + ScenePath);
    }

    public static void BuildGlassesSceneBatch()
    {
        BuildGlassesScene();
        EditorApplication.Exit(File.Exists(ScenePath) ? 0 : 1);
    }

    static void AddRig()
    {
        var rig = (GameObject)PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(RigPrefabPath));
        PrefabUtility.InstantiatePrefab(AssetDatabase.LoadAssetAtPath<GameObject>(SimulatorPrefabPath));
        var cam = rig.GetComponentInChildren<Camera>();
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = Color.clear;
        cam.nearClipPlane = 0.1f;
    }

    static TMP_FontAsset CreateKoreanFont()
    {
        var existing = AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(FontAssetPath);
        if (existing != null) return existing;

        // Malgun Gothic ships with Windows; swap for Noto Sans KR (OFL) before distributing the app
        Directory.CreateDirectory(FontDir);
        var src = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.Fonts), "malgun.ttf");
        File.Copy(src, FontTtfPath, true);
        AssetDatabase.ImportAsset(FontTtfPath);
        var ttf = AssetDatabase.LoadAssetAtPath<Font>(FontTtfPath);

        // dynamic atlas: Hangul glyphs are added on first use instead of baking ~11k syllables
        var fa = TMP_FontAsset.CreateFontAsset(ttf, 64, 6, GlyphRenderMode.SDFAA, 2048, 2048,
                                               AtlasPopulationMode.Dynamic, true);
        fa.name = "MalgunGothic SDF";
        AssetDatabase.CreateAsset(fa, FontAssetPath);
        fa.atlasTextures[0].name = "MalgunGothic SDF Atlas";
        AssetDatabase.AddObjectToAsset(fa.atlasTextures[0], fa);
        // Graphics Tools TMP shader renders in both eyes with single-pass instanced stereo
        var stereo = Shader.Find("Graphics Tools/Text Mesh Pro");
        if (stereo != null) fa.material.shader = stereo;
        fa.material.name = "MalgunGothic SDF Material";
        AssetDatabase.AddObjectToAsset(fa.material, fa);
        EditorUtility.SetDirty(fa);
        AssetDatabase.SaveAssets();
        return fa;
    }

    static Material CreateOverlayMaterial()
    {
        var m = AssetDatabase.LoadAssetAtPath<Material>(OverlayPath);
        if (m != null) return m;
        m = new Material(Shader.Find("Universal Render Pipeline/Unlit")) { name = "HoloOverlay" };
        m.SetFloat("_Surface", 1);                    // transparent
        m.SetFloat("_Blend", 0);                      // alpha
        m.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
        m.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
        m.SetFloat("_ZWrite", 0);
        m.SetFloat("_Cull", (float)CullMode.Off);     // quads and lines visible from both sides
        m.SetOverrideTag("RenderType", "Transparent");
        m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        m.renderQueue = (int)RenderQueue.Transparent;
        m.SetColor("_BaseColor", new Color(0.17f, 0.83f, 0.77f, 0.35f));
        AssetDatabase.CreateAsset(m, OverlayPath);
        return m;
    }

    // TMP essentials in batch mode: ImportPackage is async, so use the CLI flag instead:
    //   Unity -batchmode -quit -importPackage "<project>/Library/PackageCache/com.unity.textmeshpro@3.0.7/Package Resources/TMP Essential Resources.unitypackage"
}
