using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;

// Writes the build date and time to Resources/vrgsplatt_build.txt before every build; the privacy screen shows it.
public class BuildStamp : IPreprocessBuildWithReport
{
    public int callbackOrder => 0;
    public void OnPreprocessBuild(BuildReport report)
    {
        const string path = "Assets/PicoCapture/Resources/vrgsplatt_build.txt";
        File.WriteAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
        AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
    }
}
