using System.Linq;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

// Command-line build: Unity -batchmode -quit -projectPath capture-app -executeMethod BuildApk.Build
public static class BuildApk
{
    [MenuItem("PicoCapture/Build APK")]
    public static void Build()
    {
        var scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();
        var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
        {
            scenes = scenes,
            locationPathName = "Builds/VRGSplatt-PICO.apk",
            target = BuildTarget.Android,
            options = BuildOptions.None,
        });
        Debug.Log($"[BuildApk] {report.summary.result}, {report.summary.totalSize} bytes, {report.summary.totalErrors} errors");
        if (Application.isBatchMode)
            EditorApplication.Exit(report.summary.result == BuildResult.Succeeded ? 0 : 1);
    }
}
