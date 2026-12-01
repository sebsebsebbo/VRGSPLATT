// One-shot project configuration for VRGSplatt on Meta Quest (safe to re-run).
// Batchmode: Unity -batchmode -quit -projectPath quest-app -executeMethod QuestSetup.Run
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.SceneManagement;
using UnityEditor.XR.Management;
using UnityEditor.XR.Management.Metadata;
using UnityEditor.XR.OpenXR.Features;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.XR.Management;

public static class QuestSetup
{
    const string ScenePath = "Assets/Scenes/Main.unity";
    const string IconPath = "Assets/VRGSplatt/Icon/app_icon.png";

    [MenuItem("VRGSplatt/Run Quest Setup")]
    public static void Run()
    {
        ConfigurePlayer();
        ConfigureXR();
        ConfigureMetaProject();
        BuildScene();
        OVRManifestPreprocessor.GenerateOrUpdateAndroidManifest(true);
        AssetDatabase.SaveAssets();
        Debug.Log("[QuestSetup] done");
    }

    static void ConfigurePlayer()
    {
        var android = NamedBuildTarget.Android;
        PlayerSettings.companyName = "Sebastian Gonzalez Agero";
        PlayerSettings.productName = "VRGSplatt";
        PlayerSettings.bundleVersion = "0.1.0";
        PlayerSettings.SetApplicationIdentifier(android, "com.vrgsplatt.quest");
        PlayerSettings.Android.minSdkVersion = AndroidSdkVersions.AndroidApiLevel32;
        PlayerSettings.SetScriptingBackend(android, ScriptingImplementation.IL2CPP);
        PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
        PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.Android, false);
        PlayerSettings.SetGraphicsAPIs(BuildTarget.Android, new[] { GraphicsDeviceType.Vulkan });
        PlayerSettings.colorSpace = ColorSpace.Linear;
        PlayerSettings.defaultInterfaceOrientation = UIOrientation.LandscapeLeft;

        AssetDatabase.ImportAsset(IconPath);
        var icon = AssetDatabase.LoadAssetAtPath<Texture2D>(IconPath);
        if (icon != null) PlayerSettings.SetIcons(NamedBuildTarget.Unknown, new[] { icon }, IconKind.Application);

        // Splash logo stays crisp: no compression on the runtime texture.
        var splash = AssetImporter.GetAtPath("Assets/VRGSplatt/Resources/vrgsplatt_splash.png") as TextureImporter;
        if (splash != null && splash.textureCompression != TextureImporterCompression.Uncompressed)
        {
            splash.textureCompression = TextureImporterCompression.Uncompressed;
            splash.SaveAndReimport();
        }
        EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.Android, BuildTarget.Android);
    }

    static void ConfigureXR()
    {
        EditorBuildSettings.TryGetConfigObject(XRGeneralSettings.k_SettingsKey, out XRGeneralSettingsPerBuildTarget perTarget);
        if (perTarget == null)
        {
            Directory.CreateDirectory("Assets/XR");
            perTarget = ScriptableObject.CreateInstance<XRGeneralSettingsPerBuildTarget>();
            AssetDatabase.CreateAsset(perTarget, "Assets/XR/XRGeneralSettingsPerBuildTarget.asset");
            EditorBuildSettings.AddConfigObject(XRGeneralSettings.k_SettingsKey, perTarget, true);
        }
        if (!perTarget.HasSettingsForBuildTarget(BuildTargetGroup.Android))
            perTarget.CreateDefaultSettingsForBuildTarget(BuildTargetGroup.Android);
        if (!perTarget.HasManagerSettingsForBuildTarget(BuildTargetGroup.Android))
            perTarget.CreateDefaultManagerSettingsForBuildTarget(BuildTargetGroup.Android);
        var settings = perTarget.SettingsForBuildTarget(BuildTargetGroup.Android);
        settings.InitManagerOnStart = true;
        bool ok = XRPackageMetadataStore.AssignLoader(settings.Manager, "UnityEngine.XR.OpenXR.OpenXRLoader", BuildTargetGroup.Android);
        Debug.Log($"[QuestSetup] OpenXR loader assigned: {ok}");

        var set = OpenXRFeatureSetManager.GetFeatureSetWithId(BuildTargetGroup.Android, "com.meta.openxr.featureset.metaxr");
        if (set != null)
        {
            set.isEnabled = true;
            OpenXRFeatureSetManager.SetFeaturesFromEnabledFeatureSets(BuildTargetGroup.Android);
        }
        else Debug.LogError("[QuestSetup] Meta XR feature set not found");

        // Controllers: make sure a Touch interaction profile is on.
        var oxr = UnityEditor.XR.OpenXR.Features.FeatureHelpers.GetFeaturesWithIdsForBuildTarget(BuildTargetGroup.Android,
            new[] { "com.unity.openxr.feature.input.oculustouch" });
        foreach (var f in oxr) f.enabled = true;
        EditorUtility.SetDirty(settings);
        EditorUtility.SetDirty(perTarget);
    }

    static void ConfigureMetaProject()
    {
        var cfg = OVRProjectConfig.CachedProjectConfig;
        cfg.insightPassthroughSupport = OVRProjectConfig.FeatureSupport.Required;
        cfg.isPassthroughCameraAccessEnabled = true;
        cfg.boundaryVisibilitySupport = OVRProjectConfig.FeatureSupport.Required;
        cfg.metaXrFeaturePromptDeclined = false;
        OVRProjectConfig.CommitProjectConfig(cfg);
    }

    static void BuildScene()
    {
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        var rigPrefab = AssetDatabase.LoadAssetAtPath<GameObject>("Packages/com.meta.xr.sdk.core/Prefabs/OVRCameraRig.prefab");
        var rig = (GameObject)PrefabUtility.InstantiatePrefab(rigPrefab, scene);

        var mgr = rig.GetComponent<OVRManager>() ?? rig.AddComponent<OVRManager>();
        mgr.isInsightPassthroughEnabled = true;
        mgr.shouldBoundaryVisibilityBeSuppressed = true; // free roam: passthrough shows the room
        mgr.trackingOriginType = OVRManager.TrackingOrigin.FloorLevel;

        rig.AddComponent<OVRPassthroughLayer>(); // always composited as the background underlay

        foreach (var cam in rig.GetComponentsInChildren<Camera>(true))
        {
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0, 0, 0, 0);
        }

        new GameObject("QuestFrameCapture").AddComponent<QuestFrameCapture>();

        Directory.CreateDirectory("Assets/Scenes");
        EditorSceneManager.SaveScene(scene, ScenePath);
        EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };
    }
}
