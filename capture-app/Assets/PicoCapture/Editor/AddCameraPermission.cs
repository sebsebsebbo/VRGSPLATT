// Camera Pack requests CAMERA at runtime, but Android auto-denies permissions
// the manifest doesn't declare. Unity only adds it when WebCamTexture is used,
// so inject it into the generated unityLibrary manifest.
using System.IO;
using UnityEditor.Android;

class AddCameraPermission : IPostGenerateGradleAndroidProject
{
    public int callbackOrder => 999;

    public void OnPostGenerateGradleAndroidProject(string unityLibraryPath)
    {
        string path = Path.Combine(unityLibraryPath, "src", "main", "AndroidManifest.xml");
        string xml = File.ReadAllText(path);
        if (xml.Contains("android.permission.CAMERA")) return;

        const string perm =
            "  <uses-permission android:name=\"android.permission.CAMERA\" />\n" +
            "  <uses-feature android:name=\"android.hardware.camera\" android:required=\"false\" />\n";
        int i = xml.IndexOf("<application");
        xml = xml.Insert(i, perm);
        File.WriteAllText(path, xml);
        UnityEngine.Debug.Log("[PicoCapture] added CAMERA permission to manifest");
    }
}
