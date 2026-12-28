using System.Linq;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

/// Generates the UWP Visual Studio solution for HoloLens 2 (open it in VS 2022, Release/ARM64, deploy).
public static class HoloLensBuild
{
    const string OutputDir = "Builds/UWP";

    [MenuItem("Tools/HoloLens/3. Build UWP Solution")]
    public static void Build()
    {
        var scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();
        var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
        {
            scenes = scenes,
            locationPathName = OutputDir,
            target = BuildTarget.WSAPlayer,
            targetGroup = BuildTargetGroup.WSA,
            options = BuildOptions.None,
        });
        var s = report.summary;
        Debug.Log($"[HoloLensBuild] Result={s.result} Errors={s.totalErrors} Time={s.totalTime} -> {OutputDir}");
        if (Application.isBatchMode) EditorApplication.Exit(s.result == BuildResult.Succeeded ? 0 : 1);
    }
}
