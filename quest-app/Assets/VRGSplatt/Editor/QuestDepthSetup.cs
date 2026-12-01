// Enables what the Meta Depth API needs under OpenXR (2026-11-29, for VRGSplattDepth.cs):
//   package com.unity.xr.meta-openxr (Packages/manifest.json) + OpenXR features "Meta Quest: Session" and
//   "Meta Quest: Occlusion" for Android, + USE_SCENE permission (QuestManifestPatch).
// Batchmode: Unity -batchmode -quit -projectPath quest-app -executeMethod QuestDepthSetup.Run
// Features are matched by type name so this file compiles even if the package is missing.
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.XR.OpenXR;

public static class QuestDepthSetup
{
    static readonly string[] Wanted = { "ARSessionFeature", "AROcclusionFeature" };

    [MenuItem("VRGSplatt/Enable Depth API (OpenXR)")]
    public static void Run()
    {
        // A freshly imported package's features only appear in the settings asset after a refresh.
        UnityEditor.XR.OpenXR.Features.FeatureHelpers.RefreshFeatures(BuildTargetGroup.Android);
        var settings = OpenXRSettings.GetSettingsForBuildTargetGroup(BuildTargetGroup.Android);
        int found = 0;
        foreach (var f in settings.GetFeatures())
        {
            if (!Wanted.Contains(f.GetType().Name)) continue;
            found++;
            if (!f.enabled) { f.enabled = true; EditorUtility.SetDirty(f); }
            Debug.Log($"[QuestDepthSetup] {f.GetType().FullName} ({f.name}) enabled={f.enabled}");
        }
        EditorUtility.SetDirty(settings);
        AssetDatabase.SaveAssets();
        Debug.Log(found == Wanted.Length
            ? "[QuestDepthSetup] done"
            : $"[QuestDepthSetup] ERROR: found {found}/{Wanted.Length} features - is com.unity.xr.meta-openxr installed?");
        if (Application.isBatchMode) EditorApplication.Exit(found == Wanted.Length ? 0 : 1);
    }
}
