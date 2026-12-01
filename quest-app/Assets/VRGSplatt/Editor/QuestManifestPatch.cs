using System.IO;
using System.Xml;
using UnityEditor.Android;

// Guarantees the two manifest entries the capture app depends on, whatever the Meta manifest tool emitted:
//   horizonos.permission.HEADSET_CAMERA          Passthrough Camera API
//   com.oculus.feature.BOUNDARYLESS_APP          walk a whole room without the play-area boundary
//   com.oculus.permission.USE_SCENE              Depth API (environment depth for VRGSplattDepth)
public class QuestManifestPatch : IPostGenerateGradleAndroidProject
{
    public int callbackOrder => 1000;
    const string AndroidNs = "http://schemas.android.com/apk/res/android";

    public void OnPostGenerateGradleAndroidProject(string path)
    {
        string manifest = Path.Combine(path, "src", "main", "AndroidManifest.xml");
        if (!File.Exists(manifest)) return;
        var doc = new XmlDocument();
        doc.Load(manifest);
        var root = doc.DocumentElement;
        Ensure(doc, root, "uses-permission", "horizonos.permission.HEADSET_CAMERA", null);
        Ensure(doc, root, "uses-permission", "com.oculus.permission.USE_SCENE", null); // Depth API (VRGSplattDepth)
        Ensure(doc, root, "uses-feature", "com.oculus.feature.BOUNDARYLESS_APP", "true");
        doc.Save(manifest);
    }

    static void Ensure(XmlDocument doc, XmlElement root, string tag, string name, string required)
    {
        foreach (XmlElement e in root.GetElementsByTagName(tag))
            if (e.GetAttribute("name", AndroidNs) == name) return;
        var el = doc.CreateElement(tag);
        el.SetAttribute("name", AndroidNs, name);
        if (required != null) el.SetAttribute("required", AndroidNs, required);
        root.AppendChild(el);
    }
}
