// VRGSplatt depth recorder (shared: capture-app = PICO, quest-app = Meta Quest; keep the copies identical).
//
// Saves the headset's environment depth (PICO: PXR_EnvironmentDepthManager, iToF depth sensor;
// Quest: Meta Depth API / EnvironmentDepthManager) next to the RGB frames of a capture session, so the
// desktop side can use it to seed and supervise Gaussian splats.
//
// Both SDKs publish the same shader globals every frame:
//   _EnvironmentDepthTexture               Texture2DArray, slice 0 = left, 1 = right (NDC depth 0..1)
//   _EnvironmentDepthReprojectionMatrices  per eye: depth projection * depth view (* world->tracking)
//   _EnvironmentDepthZBufferParams         NDC -> linear depth: z = x / (ndc + y)
// A compute shader turns the texture into linear depth (metres along the depth camera's view axis), it is
// read back asynchronously and written as half floats.
//
// Output (<session>/depth/):
//   depth_session.json  conventions (see Begin())
//   depth.jsonl         one line per depth frame: file, size, zparams, both reprojection matrices (row-major),
//                       Unity camera pose (world) + head pose in tracking space, wall clock (recv_unix_ns)
//   NNNNNN.bin          w*h*2 half floats: left eye rows then right eye rows, row r <-> ndc_y = 2(r+.5)/h-1,
//                       column c <-> ndc_x = 2(c+.5)/w-1; 0 = no depth
// A world point is inverse(reproj) * (ndc_x, ndc_y, ndc_z, 1) with ndc_z = zparams.x / depth - zparams.y.
using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.XR;
#if ENABLE_PICO_XR_SDK
using ByteDance.PICO.XR;
#else
using Meta.XR.EnvironmentDepth;
using UnityEngine.Android;
#endif

public class VRGSplattDepth : MonoBehaviour
{
    static readonly int DepthTexId = Shader.PropertyToID("_EnvironmentDepthTexture");
    static readonly int ReprojId = Shader.PropertyToID("_EnvironmentDepthReprojectionMatrices");
    static readonly int ZParamsId = Shader.PropertyToID("_EnvironmentDepthZBufferParams");
    const string ScenePermission = "com.oculus.permission.USE_SCENE";

    /// <summary>Depth frames per second while recording (the sensor itself runs at roughly 30-60 Hz).</summary>
    public float hz = 10f;
    /// <summary>True once the SDK has published a depth texture.</summary>
    public bool Available { get; private set; }
    public bool Recording { get; set; }
    public int Saved => saved;
    public int Dropped => dropped;
    public string Status { get; private set; } = "depth: starting";

    ComputeShader cs;
    ComputeBuffer buf;
    int bufW, bufH;
    float lastAt = -10f;
    Matrix4x4 lastReproj0;
    int inFlight, saved, dropped, index;
    string dir;
    StreamWriter log;
    readonly object logLock = new object();
    readonly ConcurrentQueue<(float[] data, string name, string line)> queue = new ConcurrentQueue<(float[], string, string)>();
    readonly SemaphoreSlim signal = new SemaphoreSlim(0);
    Thread writer;
    volatile bool run = true;
    bool providerAdded;
#if !ENABLE_PICO_XR_SDK
    bool permissionAsked;
#endif

    /// <summary>Adds the recorder (and the SDK's depth manager) to <paramref name="host"/>. Call after the
    /// camera permission has been granted, so the two permission prompts don't collide.</summary>
    public static VRGSplattDepth Attach(GameObject host)
    {
        var d = host.GetComponent<VRGSplattDepth>();
        return d != null ? d : host.AddComponent<VRGSplattDepth>();
    }

    void Awake()
    {
        cs = Resources.Load<ComputeShader>("VRGSplattDepthCopy");
        if (cs == null || !SystemInfo.supportsComputeShaders) { Status = "depth: no compute shader"; enabled = false; return; }
        writer = new Thread(WriterLoop) { IsBackground = true, Name = "VRGSplattDepthWriter" };
        writer.Start();
    }

    void EnsureProvider()
    {
        if (providerAdded) return;
#if ENABLE_PICO_XR_SDK
        // Starts the EnvironmentDepth sense provider; it asks for the MR permission itself.
        gameObject.AddComponent<PXR_EnvironmentDepthManager>();
        providerAdded = true;
        Status = "depth: waiting for sensor";
#else
        if (!EnvironmentDepthManager.IsSupported) { Status = "depth: not supported on this headset"; providerAdded = true; return; }
        if (!Permission.HasUserAuthorizedPermission(ScenePermission))
        {
            if (!permissionAsked)
            {
                permissionAsked = true;
                var cb = new PermissionCallbacks();
                cb.PermissionDenied += _ => Status = "depth: spatial data permission denied";
                Permission.RequestUserPermission(ScenePermission, cb);
            }
            Status = "depth: waiting for permission";
            return;
        }
        var edm = gameObject.AddComponent<EnvironmentDepthManager>();
        edm.OcclusionShadersMode = OcclusionShadersMode.None; // we only read depth, no occlusion rendering
        providerAdded = true;
        Status = "depth: waiting for sensor";
#endif
    }

    void Update()
    {
        EnsureProvider();
        var tex = Shader.GetGlobalTexture(DepthTexId) as RenderTexture;
        bool avail = tex != null && tex.IsCreated();
        if (avail && !Available) { Debug.Log($"[VRGSplattDepth] depth texture {tex.width}x{tex.height} {tex.graphicsFormat} {tex.dimension}"); Status = $"depth: {tex.width}x{tex.height}"; }
        Available = avail;
        if (!Recording || !avail || dir == null) return;
        if (Time.unscaledTime - lastAt < 1f / Mathf.Max(0.5f, hz)) return;

        var m = Shader.GetGlobalMatrixArray(ReprojId);
        if (m == null || m.Length < 2) return;
        if (m[0] == lastReproj0) return; // same depth frame as last time
        if (inFlight >= 3) { dropped++; return; }
        var zp = Shader.GetGlobalVector(ZParamsId);
        if (!(float.IsFinite(zp.x) && float.IsFinite(zp.y))) return;

        int w = tex.width, h = tex.height;
        if (buf == null || bufW != w || bufH != h)
        {
            buf?.Release();
            buf = new ComputeBuffer(w * h * 2, sizeof(float));
            bufW = w; bufH = h;
        }
        cs.SetTexture(0, "_Src", tex);
        cs.SetInts("_Size", w, h);
        cs.SetVector("_ZParams", zp);
        cs.SetBuffer(0, "_Dst", buf);
        cs.Dispatch(0, (w + 7) / 8, (h + 7) / 8, 1);

        lastAt = Time.unscaledTime;
        lastReproj0 = m[0];
        string name = $"{index++:D6}.bin";
        string line = MetaLine(name, w, h, zp, m[0], m[1]);
        inFlight++;
        AsyncGPUReadback.Request(buf, req =>
        {
            inFlight--;
            if (req.hasError || dir == null) { dropped++; return; }
            var data = req.GetData<float>().ToArray();
            queue.Enqueue((data, name, line));
            signal.Release();
        });
    }

    string MetaLine(string name, int w, int h, Vector4 zp, Matrix4x4 l, Matrix4x4 r)
    {
        var c = CultureInfo.InvariantCulture;
        string M(Matrix4x4 x)
        {
            var sb = new StringBuilder("[");
            for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) sb.Append(x[i, j].ToString("R", c)).Append(i == 3 && j == 3 ? "]" : ",");
            return sb.ToString();
        }
        string V(Vector3 v) => string.Format(c, "[{0:R},{1:R},{2:R}]", v.x, v.y, v.z);
        string Q(Quaternion q) => string.Format(c, "[{0:R},{1:R},{2:R},{3:R}]", q.x, q.y, q.z, q.w);
        var cam = Camera.main;
        string camWorld = cam != null ? $"{{\"pos\":{V(cam.transform.position)},\"rot_xyzw\":{Q(cam.transform.rotation)}}}" : "null";
        string tracking = "null";
        var head = InputDevices.GetDeviceAtXRNode(XRNode.CenterEye);
        if (head.isValid && head.TryGetFeatureValue(CommonUsages.centerEyePosition, out var hp) && head.TryGetFeatureValue(CommonUsages.centerEyeRotation, out var hr))
            tracking = $"{{\"pos\":{V(hp)},\"rot_xyzw\":{Q(hr)}}}";
        long unix = (DateTime.UtcNow - DateTime.UnixEpoch).Ticks * 100L;
        return string.Format(c, "{{\"file\":\"depth/{0}\",\"w\":{1},\"h\":{2},\"zparams\":[{3:R},{4:R},{5:R},{6:R}],\"reproj_l\":{7},\"reproj_r\":{8},\"cam_world\":{9},\"head_tracking\":{10},\"recv_unix_ns\":{11},\"unity_t\":{12:R}",
            name, w, h, zp.x, zp.y, zp.z, zp.w, M(l), M(r), camWorld, tracking, unix, Time.unscaledTimeAsDouble) + "}";
    }

    /// <summary>Start writing depth for a session; <paramref name="sessionDir"/> is the capture folder.</summary>
    public void Begin(string sessionDir, float rateHz)
    {
        hz = rateHz;
        index = saved = dropped = 0;
        lastReproj0 = default;
        string d = Path.Combine(sessionDir, "depth");
        Directory.CreateDirectory(d);
#if ENABLE_PICO_XR_SDK
        const string api = "PICO PXR_EnvironmentDepthManager (EnvironmentDepth sense provider)";
        const string space = "tracking space (PXR_EnvironmentDepthManager without xrOrigin); compare head_tracking";
#else
        const string api = "Meta Depth API (Meta.XR.EnvironmentDepth.EnvironmentDepthManager, OpenXR)";
        const string space = "Unity world (same frame as the Quest app's frames.jsonl camera poses)";
#endif
        File.WriteAllText(Path.Combine(d, "depth_session.json"),
            "{\n" +
            $"  \"api\": \"{api}\",\n" +
            $"  \"device\": \"{SystemInfo.deviceModel}\",\n" +
            "  \"format\": \"float16 little-endian, w*h per eye, left eye then right eye\",\n" +
            "  \"value\": \"linear depth in metres along the depth camera view axis (view-space -z); 0 or inf = none\",\n" +
            "  \"rows\": \"row r <-> ndc_y = 2*(r+0.5)/h - 1, column c <-> ndc_x = 2*(c+0.5)/w - 1\",\n" +
            "  \"unproject\": \"world = inverse(reproj) * (ndc_x, ndc_y, zparams.x / depth - zparams.y, 1), then divide by w\",\n" +
            $"  \"reproj_space\": \"{space}\",\n" +
            "  \"matrices\": \"row-major 4x4, Unity conventions (left-handed world, OpenGL-style clip)\",\n" +
            string.Format(CultureInfo.InvariantCulture, "  \"rate_hz\": {0:R}\n", rateHz) +
            "}\n");
        lock (logLock) log = new StreamWriter(Path.Combine(d, "depth.jsonl"), false, new UTF8Encoding(false));
        dir = d;
    }

    public void End()
    {
        Recording = false;
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while ((inFlight > 0 || !queue.IsEmpty) && DateTime.UtcNow < deadline) Thread.Sleep(10);
        dir = null;
        lock (logLock) { log?.Dispose(); log = null; }
        Debug.Log($"[VRGSplattDepth] session: {saved} depth frames, {dropped} dropped");
    }

    void WriterLoop()
    {
        byte[] bytes = Array.Empty<byte>();
        while (run)
        {
            if (!queue.TryDequeue(out var item)) { signal.Wait(200); continue; }
            try
            {
                var f = item.data;
                if (bytes.Length != f.Length * 2) bytes = new byte[f.Length * 2];
                for (int i = 0; i < f.Length; i++)
                {
                    float v = f[i];
                    ushort hv = float.IsFinite(v) && v > 0f && v < 60000f ? Mathf.FloatToHalf(v) : (ushort)0;
                    bytes[2 * i] = (byte)hv;
                    bytes[2 * i + 1] = (byte)(hv >> 8);
                }
                string d;
                lock (logLock)
                {
                    if (log == null) continue;
                    d = Path.GetDirectoryName(((FileStream)log.BaseStream).Name);
                }
                File.WriteAllBytes(Path.Combine(d, item.name), bytes);
                lock (logLock) { log?.WriteLine(item.line); log?.Flush(); }
                Interlocked.Increment(ref saved);
            }
            catch (Exception e) { Debug.LogError($"[VRGSplattDepth] write failed: {e}"); }
        }
    }

    void OnDestroy()
    {
        run = false;
        signal.Release();
        buf?.Release();
        lock (logLock) { log?.Dispose(); log = null; }
    }
}
