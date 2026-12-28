using System.Linq;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace FlyingDragon
{
    /// <summary>
    /// The UWP Visual Studio solution for HoloLens 2 in Builds/UWP (then msbuild Release|Master ARM64 makes the
    /// package). From the menu, or without the editor open:
    ///   Unity.exe -batchmode -quit -projectPath EvacuationGuide -executeMethod FlyingDragon.EvacBuild.Build
    /// </summary>
    public static class EvacBuild
    {
        const string OutputDir = "Builds/UWP";

        [MenuItem("FlyingDragon/Build UWP Solution")]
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
            Debug.Log($"[EvacBuild] Result={s.result} Errors={s.totalErrors} Time={s.totalTime} -> {OutputDir}");
            if (Application.isBatchMode) EditorApplication.Exit(s.result == BuildResult.Succeeded ? 0 : 1);
        }
    }
}
