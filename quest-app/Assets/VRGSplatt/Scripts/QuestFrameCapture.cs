// VRGSplatt for Meta Quest 3 / 3S: passthrough-camera frames + camera poses for Gaussian Splatting.
//
// Port of the PICO app (capture-app/Assets/PicoCapture/Scripts/PicoFrameCapture.cs). Same session
// layout, so the desktop pipeline (picosplat prepare / colmap / Brush) works unchanged:
//   session.json   per-camera intrinsics ("cameras") + settings, "pose_frame": "unity"
//   frames.jsonl   one line per saved image: file, cam, timestamp, CAMERA pose, status
//   images/        JPEGs named <yyyyMMdd_HHmmss_fff>_cam1.jpg / _cam2.jpg (a pair shares the time)
//   depth/         Depth API frames while capturing (VRGSplattDepth.cs: 4 Hz SCAN, 10 Hz 4D; Quest 3/3S)
//
// Camera access: Meta Passthrough Camera API through MRUK's PassthroughCameraAccess (Horizon OS v74+,
// permission horizonos.permission.HEADSET_CAMERA). Unlike the PICO app, poses written here are the
// pose of each camera itself (PassthroughCameraAccess.GetCameraPose(): head pose at the image
// timestamp + lens offset) in Unity's left-handed world frame, so cam_in_head is identity and the
// desktop side uses `prepare --source unity` (picked automatically from session.json).
//
// Two modes, picked by tilting a thumbstick left (SCAN) / right (4D) on the idle screen:
//   SCAN  (static scene) motion-gated, sharp, non-redundant frames for a 3D splat (as before)
//   4D    (moving scene) every stereo pair at a fixed rate (fourDFps) after a countdown, no motion
//         gate, one continuous clip (max fourDMaxSeconds). frames.jsonl gets a "frame" index and
//         session.json "mode": "4d" so the desktop side can build a time-stamped dataset.
//
// Controls (either controller):
//   Trigger  SCAN: start / pause auto-capture   4D: countdown + record / stop (ends the clip)
//   Stick    idle: tilt = pick SCAN / 4D, click = remove old captures (VRGSplattCaptures)
//   A / X    idle: privacy policy               SCAN session: capture one frame now
//   B / Y    tap: end session (or exit the app when no session is open); hold 1.5 s: save + exit

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using Meta.XR;
using UnityEngine;
using UnityEngine.Android;
using UnityEngine.Experimental.Rendering;

public class QuestFrameCapture : MonoBehaviour
{
    const string CameraPermission = "horizonos.permission.HEADSET_CAMERA";

    [Header("Camera stream")]
    [Tooltip("Capture both passthrough cameras (cam1 = left, cam2 = right). Off: left only.")]
    public bool stereo = true;
    [Tooltip("Requested per-camera resolution; 1280x1280 needs Horizon OS v83+, otherwise the API falls back.")]
    public Vector2Int resolution = new Vector2Int(1280, 1280);
    public int maxFramerate = 30;
    [Tooltip("Flip rows before JPEG encoding. Check the first capture: images must be upright.")]
    public bool flipVertical = false;
    [Range(50, 100)] public int jpegQuality = 95;
    [Tooltip("Left/right frames whose timestamps differ by more than this are not paired (ms).")]
    public float stereoMatchToleranceMs = 8f;

    [Header("Auto-capture gate (keeps the dataset sharp and non-redundant)")]
    public float minTranslation = 0.05f;
    public float minRotationDeg = 4f;
    public float maxSaveHz = 4f;
    public float maxAngularSpeedDegPerSec = 20f;
    public float maxLinearSpeed = 0.5f;

    [Header("Feedback")]
    public bool hapticWarning = true;

    public enum CaptureMode { Scan, FourD }
    [Header("4D mode (moving scene)")]
    public CaptureMode mode = CaptureMode.Scan;
    [Tooltip("Stereo pairs saved per second in 4D mode (camera runs at maxFramerate).")]
    public float fourDFps = 15f;
    public float fourDMaxSeconds = 60f;
    public float fourDCountdownSeconds = 3f;
    [Range(50, 100)] public int fourDJpegQuality = 90;

    bool session4D;              // mode of the open session (mode can't change mid-session)
    float countdownUntil = -1f;  // 4D: recording starts when this passes
    long lastSavedT;             // camera timestamp (ns) of the last saved pair
    int frameIndex;

    class Cam
    {
        public string id;
        public PassthroughCameraAccess.CameraPositionType position;
        public PassthroughCameraAccess pca;
        public DateTime lastUsed;
    }
    readonly List<Cam> cams = new List<Cam>();
    readonly List<Cam> sessionCams = new List<Cam>();
    bool permissionRequested, camerasCreated, loggedTiming;

    bool streaming, capturing, captureOneRequested, hasLastSaved;
    Vector3 lastSavedPos;
    Quaternion lastSavedRot;
    float lastSavedUnity;
    int droppedBusy, skippedMotion, skippedTracking, unpaired;

    // Speed from consecutive camera poses (Quest exposes no per-image velocity).
    bool hasPrevPose;
    Vector3 prevPos;
    Quaternion prevRot;
    long prevPoseT;
    float angSpeed, linSpeed;
    bool tooFast;
    float lastTooFastAt = -10f, lastBuzzAt = -10f, buzzUntil = -1f, sessionStartedAt, recordingSeconds;
    readonly Queue<float> keptTimes = new Queue<float>();

    // --- writer threads ---
    struct FrameMeta { public long t; public Vector3 pos; public Quaternion rot; public int status, frame; }
    class PendingFrame { public byte[] rgba; public int w, h, quality; public FrameMeta meta; public string name, cam, dir; }
    readonly ConcurrentQueue<PendingFrame> queue = new ConcurrentQueue<PendingFrame>();
    readonly ConcurrentBag<byte[]> pool = new ConcurrentBag<byte[]>();
    readonly SemaphoreSlim queueSignal = new SemaphoreSlim(0);
    readonly List<Thread> writers = new List<Thread>();
    volatile bool writerRun;
    const int WriterThreads = 3;
    // 4D writes ~30 images/s, so let more queue up before dropping (each buffer is ~6.5 MB at 1280²).
    int MaxQueued => session4D ? 24 : 8;
    int inFlight;

    // --- session ---
    string sessionDir;
    StreamWriter framesLog;
    readonly object logLock = new object();
    int pairCount;
    volatile int savedCount;

    // --- UI / input ---
    TextMesh hud; // opening credits only; everything else is the neon menu
    VRGSplattMenu menu;
    GameObject splash;
    UnityEngine.UI.RawImage splashImage;
    float splashStartedAt = -1f;
    const float SplashSeconds = 3f, SplashFadeSeconds = 0.6f;
    bool prevTrigger, prevPrimary, prevSecondary, prevStick;
    bool privacyOpen; // privacy policy panel (A on the home screen)
    // 4D start screen: trigger = countdown, or wait for a loud clap first (syncs several headsets)
    VRGSplattClap clap;
    bool ready4D;
    bool clapStart;       // "Start after a loud CLAP" tick box, remembered between runs
    long clapUnixNs;      // clap that started the open 4D session (0 = started with the trigger)
    int lastCountBeep;    // countdown second that last beeped
    VRGSplattCaptures captures; // "remove old captures" browser (thumbstick click on the home screen)
    VRGSplattDepth depth;       // Depth API recorder, attached once the camera streams (camera permission done)
    float secondaryDownAt;
    bool quitting;
    const float QuitHoldSeconds = 1.5f;
    string status = "Waiting for camera permission...";
    string lastResult;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        if (FindAnyObjectByType<QuestFrameCapture>() == null)
            new GameObject("QuestFrameCapture").AddComponent<QuestFrameCapture>();
    }

    void Awake()
    {
        writerRun = true;
        for (int i = 0; i < WriterThreads; i++)
        {
            var t = new Thread(WriterLoop) { IsBackground = true, Name = $"VRGSplattWriter{i}" };
            t.Start();
            writers.Add(t);
        }
    }

    void Start()
    {
        var c = Camera.main;
        if (c != null)
        {
            // Transparent clear so passthrough (OVRPassthroughLayer underlay) shows behind the HUD.
            c.clearFlags = CameraClearFlags.SolidColor;
            c.backgroundColor = new Color(0, 0, 0, 0);
        }
        CreateHud(c);
        menu = VRGSplattMenu.Create(c);
        clap = VRGSplattClap.Attach(gameObject);
        clapStart = PlayerPrefs.GetInt("vrg.clapStart", 0) == 1;
        menu.SetAbout(AboutText());
        captures = new VRGSplattCaptures(Path.Combine(Application.persistentDataPath, "captures"), menu, a => Buzz(0.04f, a));
        menu.Hide(); // shown once the opening splash ends
        CreateSplash(c);
    }

    // ---------------------------------------------------------------- cameras

    void EnsureCameras()
    {
        if (camerasCreated) return;
#if UNITY_ANDROID && !UNITY_EDITOR
        if (!Permission.HasUserAuthorizedPermission(CameraPermission))
        {
            if (!permissionRequested)
            {
                permissionRequested = true;
                var cb = new PermissionCallbacks();
                cb.PermissionDenied += _ => status = "Camera permission denied. Allow it in Settings > Apps > VRGSplatt.";
                Permission.RequestUserPermission(CameraPermission, cb);
            }
            return;
        }
#endif
        if (!PassthroughCameraAccess.IsSupported)
        {
            status = "Passthrough Camera API not supported (needs Quest 3/3S, Horizon OS v74+).";
            camerasCreated = true;
            return;
        }
        AddCam("cam1", PassthroughCameraAccess.CameraPositionType.Left);
        if (stereo) AddCam("cam2", PassthroughCameraAccess.CameraPositionType.Right);
        camerasCreated = true;
        status = "Opening camera...";
        Debug.Log("[VRGSplatt] supported resolutions (left): " +
                  string.Join(", ", PassthroughCameraAccess.GetSupportedResolutions(PassthroughCameraAccess.CameraPositionType.Left)));
    }

    void AddCam(string id, PassthroughCameraAccess.CameraPositionType pos)
    {
        // Configure while inactive: MaxFramerate can only change while the component is disabled.
        var go = new GameObject($"Camera {id} ({pos})");
        go.SetActive(false);
        go.transform.SetParent(transform, false);
        var pca = go.AddComponent<PassthroughCameraAccess>();
        pca.enabled = false; // MaxFramerate checks the component's enabled flag, not the GameObject
        pca.CameraPosition = pos;
        pca.RequestedResolution = resolution;
        pca.MaxFramerate = maxFramerate;
        go.SetActive(true);
        pca.enabled = true;
        cams.Add(new Cam { id = id, position = pos, pca = pca });
    }

    void Update()
    {
        EnsureCameras();
        bool primaryPlaying = cams.Count > 0 && cams[0].pca.IsPlaying;
        if (!streaming && primaryPlaying)
        {
            streaming = true;
            Debug.Log($"[VRGSplatt] camera streaming: {CamSummary()}");
            if (depth == null) depth = VRGSplattDepth.Attach(gameObject);
        }
        else if (streaming && !primaryPlaying)
        {
            streaming = false;
            capturing = false;
            status = "Camera stopped";
        }
        // 4D start screen: a heard clap opens the session and starts the countdown.
        if (ready4D && clap != null && clap.Heard && sessionDir == null)
        {
            ready4D = false;
            clapUnixNs = clap.ClapUnixNs;
            VRGSplattBeep.ClapHeard();
            BeginSession();
            countdownUntil = Time.unscaledTime + fourDCountdownSeconds;
            lastCountBeep = 0;
            Buzz(0.15f, 0.8f);
        }
        // 4D: countdown finished -> start the clip; clip too long -> end it.
        if (sessionDir != null && session4D)
        {
            if (countdownUntil > 0f && Time.unscaledTime >= countdownUntil)
            {
                countdownUntil = -1f;
                capturing = true;
                VRGSplattBeep.Go();
                Buzz(0.15f, 0.8f);
                Debug.Log("[VRGSplatt] 4D recording started");
            }
            if (capturing && recordingSeconds >= fourDMaxSeconds) EndSession();
        }

        if (depth != null) depth.Recording = capturing && sessionDir != null;
        UpdateHaptics();
        if (UpdateSplash()) return;
        HandleInput();
        UpdateHud();
    }

    // Frames are read in LateUpdate, after PassthroughCameraAccess.Update has taken this frame's image.
    void LateUpdate()
    {
        if (streaming) PollFrames();
    }

    string CamSummary()
    {
        var parts = new List<string>();
        foreach (var c in cams)
        {
            var r = c.pca.CurrentResolution;
            parts.Add(c.pca.IsPlaying ? $"{c.id} {r.x}x{r.y}" : $"{c.id} off");
        }
        return string.Join(", ", parts);
    }

    static long ToNs(DateTime t) => (t - DateTime.UnixEpoch).Ticks * 100L;

    // ---------------------------------------------------------------- frames

    void PollFrames()
    {
        var c0 = cams[0];
        DateTime t0 = c0.pca.Timestamp;

        // Live speed for the HUD meter and the too-fast warning, from the left camera's pose track.
        long tn = ToNs(t0);
        if (!hasPrevPose || tn > prevPoseT)
        {
            var p = c0.pca.GetCameraPose();
            if (hasPrevPose)
            {
                float dt = (tn - prevPoseT) * 1e-9f;
                float lin = Vector3.Distance(prevPos, p.position) / dt;
                float ang = Quaternion.Angle(prevRot, p.rotation) / dt;
                // Light smoothing: one noisy pose pair shouldn't flash SLOW DOWN.
                linSpeed = Mathf.Lerp(linSpeed, lin, 0.5f);
                angSpeed = Mathf.Lerp(angSpeed, ang, 0.5f);
            }
            prevPos = p.position; prevRot = p.rotation; prevPoseT = tn; hasPrevPose = true;
            tooFast = angSpeed > maxAngularSpeedDegPerSec || linSpeed > maxLinearSpeed;
            if (tooFast && capturing) lastTooFastAt = Time.unscaledTime;
        }

        if (sessionDir == null) return;

        // Latest image of every session camera; all must be new and taken at (nearly) the same time.
        int n = sessionCams.Count;
        var ts = new DateTime[n];
        for (int i = 0; i < n; i++)
        {
            ts[i] = sessionCams[i].pca.Timestamp;
            if (ts[i] == sessionCams[i].lastUsed) return;
        }
        if (n > 1)
        {
            long tol = (long)(stereoMatchToleranceMs * 1e6);
            long a = ToNs(ts[0]), b = ToNs(ts[1]);
            if (Math.Abs(a - b) > tol)
            {
                unpaired++;
                if (a < b) sessionCams[0].lastUsed = ts[0]; else sessionCams[1].lastUsed = ts[1];
                return;
            }
        }
        for (int i = 0; i < n; i++) sessionCams[i].lastUsed = ts[i];

        if (!loggedTiming)
        {
            loggedTiming = true;
            Debug.Log($"[VRGSplatt] timing: t0={ToNs(ts[0])}" + (n > 1 ? $" stereoDelta={ToNs(ts[1]) - ToNs(ts[0])} ns" : ""));
        }

        if (!capturing && !captureOneRequested) return;

        var poses = new Pose[n];
        for (int i = 0; i < n; i++)
        {
            poses[i] = sessionCams[i].pca.GetCameraPose();
            // default(Pose) has a zero quaternion: no tracking for this image.
            if (poses[i].rotation == default) { skippedTracking++; return; }
        }

        var pos0 = poses[0].position;
        var rot0 = poses[0].rotation;
        bool forced = captureOneRequested;
        if (session4D)
        {
            // Fixed rate from camera timestamps; 0.9 so a 30 fps stream reliably yields every 2nd frame at 15.
            long interval = (long)(1e9 / Mathf.Max(1f, fourDFps));
            if (hasLastSaved && ToNs(ts[0]) - lastSavedT < interval * 9 / 10) return;
        }
        else if (!forced)
        {
            if (tooFast) { skippedMotion++; return; }
            if (hasLastSaved)
            {
                if (Time.unscaledTime - lastSavedUnity < 1.0f / Mathf.Max(0.1f, maxSaveHz)) return;
                bool moved = Vector3.Distance(lastSavedPos, pos0) >= minTranslation
                             || Quaternion.Angle(lastSavedRot, rot0) >= minRotationDeg;
                if (!moved) return;
            }
        }

        string dir = sessionDir;
        if (Volatile.Read(ref inFlight) + n > MaxQueued) { droppedBusy++; return; }

        // Copy every image first so a pair is saved whole or not at all.
        var copies = new byte[n][];
        var sizes = new Vector2Int[n];
        for (int i = 0; i < n; i++)
        {
            var colors = sessionCams[i].pca.GetColors(); // blocking GPU readback (~2 per saved pair)
            sizes[i] = sessionCams[i].pca.CurrentResolution;
            int size = sizes[i].x * sizes[i].y * 4;
            if (!colors.IsCreated || colors.Length * 4 < size) return;
            if (!pool.TryTake(out copies[i]) || copies[i].Length != size) copies[i] = new byte[size];
            colors.Reinterpret<byte>(4).GetSubArray(0, size).CopyTo(copies[i]);
        }

        captureOneRequested = false;
        hasLastSaved = true;
        lastSavedPos = pos0;
        lastSavedRot = rot0;
        lastSavedUnity = Time.unscaledTime;
        lastSavedT = ToNs(ts[0]);
        int frame = frameIndex++;
        pairCount++;
        keptTimes.Enqueue(Time.unscaledTime);

        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
        int quality = session4D ? fourDJpegQuality : jpegQuality;
        for (int i = 0; i < n; i++)
        {
            Interlocked.Increment(ref inFlight);
            queue.Enqueue(new PendingFrame
            {
                rgba = copies[i], w = sizes[i].x, h = sizes[i].y, quality = quality,
                meta = new FrameMeta { t = ToNs(ts[i]), pos = poses[i].position, rot = poses[i].rotation, status = 1, frame = frame },
                name = $"{stamp}_{sessionCams[i].id}.jpg", cam = sessionCams[i].id, dir = dir,
            });
            queueSignal.Release();
        }
    }

    // ---------------------------------------------------------------- writer threads

    void WriterLoop()
    {
        byte[] row = Array.Empty<byte>();
        while (writerRun || !queue.IsEmpty)
        {
            if (!queue.TryDequeue(out var p)) { queueSignal.Wait(200); continue; }
            try
            {
                int rowBytes = p.w * 4;
                if (flipVertical)
                {
                    if (row.Length != rowBytes) row = new byte[rowBytes];
                    for (int top = 0, bot = p.h - 1; top < bot; top++, bot--)
                    {
                        Buffer.BlockCopy(p.rgba, top * rowBytes, row, 0, rowBytes);
                        Buffer.BlockCopy(p.rgba, bot * rowBytes, p.rgba, top * rowBytes, rowBytes);
                        Buffer.BlockCopy(row, 0, p.rgba, bot * rowBytes, rowBytes);
                    }
                }
                byte[] jpg = ImageConversion.EncodeArrayToJPG(p.rgba, GraphicsFormat.R8G8B8A8_UNorm,
                    (uint)p.w, (uint)p.h, (uint)rowBytes, p.quality);
                File.WriteAllBytes(Path.Combine(p.dir, "images", p.name), jpg);
                AppendFrameLog(p);
                Interlocked.Increment(ref savedCount);
            }
            catch (Exception e)
            {
                Debug.LogError($"[VRGSplatt] write failed: {e}");
            }
            finally
            {
                pool.Add(p.rgba);
                Interlocked.Decrement(ref inFlight);
            }
        }
    }

    void AppendFrameLog(PendingFrame p)
    {
        var c = CultureInfo.InvariantCulture;
        var f = p.meta;
        string line = string.Format(c,
            "{{\"file\":\"images/{0}\",\"cam\":\"{1}\",\"t_ns\":{2},\"pos\":[{3:R},{4:R},{5:R}],\"rot_xyzw\":[{6:R},{7:R},{8:R},{9:R}],\"status\":{10},\"frame\":{11}}}",
            p.name, p.cam, f.t, f.pos.x, f.pos.y, f.pos.z, f.rot.x, f.rot.y, f.rot.z, f.rot.w, f.status, f.frame);
        lock (logLock)
        {
            framesLog?.WriteLine(line);
            framesLog?.Flush();
        }
    }

    // ---------------------------------------------------------------- session

    void BeginSession()
    {
        string id = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        sessionDir = Path.Combine(Application.persistentDataPath, "captures", id);
        Directory.CreateDirectory(Path.Combine(sessionDir, "images"));
        lock (logLock) framesLog = new StreamWriter(Path.Combine(sessionDir, "frames.jsonl"), false, new UTF8Encoding(false));

        sessionCams.Clear();
        foreach (var c in cams) if (c.pca.IsPlaying) sessionCams.Add(c);

        session4D = mode == CaptureMode.FourD;
        countdownUntil = -1f;
        frameIndex = 0;
        pairCount = 0;
        savedCount = 0;
        hasLastSaved = false;
        droppedBusy = skippedMotion = skippedTracking = unpaired = 0;
        recordingSeconds = 0;
        sessionStartedAt = Time.unscaledTime;
        keptTimes.Clear();
        WriteSessionJson(id);
        depth?.Begin(sessionDir, session4D ? 10f : 4f);
        Debug.Log($"[VRGSplatt] session started: {sessionDir} ({CamSummary()})");
    }

    void EndSession()
    {
        capturing = false;
        countdownUntil = -1f;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref inFlight) > 0 && DateTime.UtcNow < deadline) Thread.Sleep(20);
        lock (logLock)
        {
            framesLog?.Dispose();
            framesLog = null;
        }
        depth?.End();
        string what = session4D
            ? $"4D clip: {pairCount} frames, {recordingSeconds:F1} s ({(recordingSeconds > 0 ? pairCount / recordingSeconds : 0):F1} fps), {droppedBusy} dropped"
            : $"{savedCount} images";
        if (depth != null && depth.Saved > 0) what += $", {depth.Saved} depth";
        Debug.Log($"[VRGSplatt] session ended: {sessionDir} ({what}, {savedCount} images)");
        lastResult = $"Saved {what} to {Path.GetFileName(sessionDir)}";
        sessionDir = null;
    }

    void WriteSessionJson(string id)
    {
        var c = CultureInfo.InvariantCulture;
        var camJson = new List<string>();
        foreach (var cam in sessionCams)
        {
            var k = cam.pca.Intrinsics;
            var res = cam.pca.CurrentResolution;
            // Intrinsics are for the full sensor; the stream is a centred crop scaled to `res`
            // (same maths as PassthroughCameraAccess.CalcSensorCropRegion). Principal point is top-left origin.
            Vector2 sensor = k.SensorResolution;
            Vector2 scale = (Vector2)res / sensor;
            scale /= Mathf.Max(scale.x, scale.y);
            float cropX = sensor.x * (1f - scale.x) * 0.5f, cropY = sensor.y * (1f - scale.y) * 0.5f;
            float cropW = sensor.x * scale.x, cropH = sensor.y * scale.y;
            float sx = res.x / cropW, sy = res.y / cropH;
            double fx = k.FocalLength.x * sx, fy = k.FocalLength.y * sy;
            double cx = (k.PrincipalPoint.x - cropX) * sx, cy = (k.PrincipalPoint.y - cropY) * sy;
            var lp = k.LensOffset.position;
            var lr = k.LensOffset.rotation;
            camJson.Add("    {" +
                $"\"id\": \"{cam.id}\", \"eye\": \"{(cam.position == PassthroughCameraAccess.CameraPositionType.Right ? "RIGHT" : "LEFT")}\", " +
                $"\"width\": {res.x}, \"height\": {res.y}, " +
                string.Format(c, "\"fx\": {0:R}, \"fy\": {1:R}, \"cx\": {2:R}, \"cy\": {3:R}, ", fx, fy, cx, cy) +
                string.Format(c, "\"sensor_resolution\": [{0},{1}], \"sensor_fx_fy_cx_cy\": [{2:R},{3:R},{4:R},{5:R}], ",
                    k.SensorResolution.x, k.SensorResolution.y, k.FocalLength.x, k.FocalLength.y, k.PrincipalPoint.x, k.PrincipalPoint.y) +
                string.Format(c, "\"lens_offset\": {{\"pos\": [{0:R},{1:R},{2:R}], \"rot_xyzw\": [{3:R},{4:R},{5:R},{6:R}]}}, ",
                    lp.x, lp.y, lp.z, lr.x, lr.y, lr.z, lr.w) +
                "\"cam_in_head\": {\"pos\": [0,0,0], \"rot_xyzw\": [0,0,0,1]}" +
                "}");
        }

        string json = "{\n" +
            $"  \"session\": \"{id}\",\n" +
            $"  \"device\": \"{SystemInfo.deviceModel}\",\n" +
            $"  \"app_version\": \"{Application.version}\",\n" +
            "  \"camera_api\": \"Meta Passthrough Camera API (MRUK PassthroughCameraAccess)\",\n" +
            $"  \"flip_vertical_applied\": {(flipVertical ? "true" : "false")},\n" +
            "  \"pose_source\": \"PassthroughCameraAccess.GetCameraPose() (camera pose at image timestamp)\",\n" +
            "  \"pose_frame\": \"unity\",\n" +
            "  \"pose_frame_doc\": \"Unity left-handed world: X right, Y up, Z forward; pose is the camera itself (looks +Z)\",\n" +
            $"  \"mode\": \"{(session4D ? "4d" : "scan")}\",\n" +
            $"  \"depth\": {(depth != null && depth.Available ? "\"depth/depth.jsonl\"" : "null")},\n" +
            (session4D ? $"  \"sync\": {{\"start\": \"{(clapUnixNs != 0 ? "clap" : "trigger")}\", \"clap_unix_ns\": {clapUnixNs}}},\n" : "") +
            (session4D ? string.Format(c, "  \"fps_target\": {0:R},\n  \"max_seconds\": {1:R},\n", fourDFps, fourDMaxSeconds) : "") +
            $"  \"start_unix_ns\": {ToNs(DateTime.UtcNow)},\n" +
            "  \"clock_doc\": \"t_ns = camera timestamp as Unix-epoch ns (device clock, not synced between headsets)\",\n" +
            "  \"cameras\": [\n" + string.Join(",\n", camJson) + "\n  ]\n" +
            "}\n";
        File.WriteAllText(Path.Combine(sessionDir, "session.json"), json);
    }

    // ---------------------------------------------------------------- input / HUD

    const OVRInput.RawButton TriggerMask = OVRInput.RawButton.LIndexTrigger | OVRInput.RawButton.RIndexTrigger;
    const OVRInput.RawButton PrimaryMask = OVRInput.RawButton.A | OVRInput.RawButton.X;
    const OVRInput.RawButton SecondaryMask = OVRInput.RawButton.B | OVRInput.RawButton.Y;
    const OVRInput.RawButton StickMask = OVRInput.RawButton.LThumbstick | OVRInput.RawButton.RThumbstick;
    int prevStickDir;

    /// -1 / +1 while either thumbstick is pushed left / right past 0.6, 0 once back inside 0.3
    /// (hysteresis, so one push = one step); holds the last value in between.
    int StickDirection()
    {
        Vector2 l = OVRInput.Get(OVRInput.RawAxis2D.LThumbstick), r = OVRInput.Get(OVRInput.RawAxis2D.RThumbstick);
        float x = Mathf.Abs(l.x) > Mathf.Abs(r.x) ? l.x : r.x;
        if (x <= -0.6f) return -1;
        if (x >= 0.6f) return 1;
        return Mathf.Abs(x) < 0.3f ? 0 : prevStickDir;
    }

    void HandleInput()
    {
        bool trigger = OVRInput.Get(TriggerMask);
        bool primary = OVRInput.Get(PrimaryMask);
        bool secondary = OVRInput.Get(SecondaryMask);
        bool stick = OVRInput.Get(StickMask);

        // Privacy panel: A on the home screen opens it; A or B closes it.
        if (privacyOpen)
        {
            if ((primary && !prevPrimary) || (!secondary && prevSecondary) || sessionDir != null) privacyOpen = false;
            prevTrigger = trigger; prevPrimary = primary; prevSecondary = secondary; prevStick = stick;
            return;
        }
        // Captures browser: stick click on the home screen opens it; B closes it (see VRGSplattCaptures).
        if (captures != null && captures.IsOpen)
        {
            Vector2 l = OVRInput.Get(OVRInput.RawAxis2D.LThumbstick), r = OVRInput.Get(OVRInput.RawAxis2D.RThumbstick);
            Vector2 v = l.sqrMagnitude > r.sqrMagnitude ? l : r;
            if (!captures.HandleInput(v, primary && !prevPrimary, trigger && !prevTrigger, !secondary && prevSecondary) || sessionDir != null || quitting)
                captures.Close();
            prevTrigger = trigger; prevPrimary = primary; prevSecondary = secondary; prevStick = stick;
            return;
        }
        if (captures != null && stick && !prevStick && streaming && sessionDir == null && !quitting)
        {
            captures.Open();
            prevTrigger = trigger; prevPrimary = primary; prevSecondary = secondary; prevStick = stick;
            return;
        }
        // 4D start screen: A/X ticks "start after a loud CLAP", trigger starts (or listens), B goes back.
        if (ready4D)
        {
            if (primary && !prevPrimary)
            {
                clapStart = !clapStart;
                PlayerPrefs.SetInt("vrg.clapStart", clapStart ? 1 : 0);
                if (clapStart) clap.RequestPermission(); else clap.Stop();
                Buzz(0.05f, 0.3f);
            }
            if (trigger && !prevTrigger && streaming)
            {
                if (!clapStart)
                {
                    ready4D = false;
                    clapUnixNs = 0;
                    BeginSession();
                    countdownUntil = Time.unscaledTime + fourDCountdownSeconds;
                    lastCountBeep = 0;
                }
                else if (clap.Listening) clap.Stop();   // trigger again = stop listening
                else clap.Listen();
            }
            if (!secondary && prevSecondary) { ready4D = false; clap.Stop(); }
            prevTrigger = trigger; prevPrimary = primary; prevSecondary = secondary; prevStick = stick;
            return;
        }
        if (primary && !prevPrimary && streaming && sessionDir == null && !quitting)
        {
            privacyOpen = true;
            prevTrigger = trigger; prevPrimary = primary; prevSecondary = secondary; prevStick = stick;
            return;
        }
        prevStick = stick;

        if (streaming && !quitting)
        {
            if (trigger && !prevTrigger)
            {
                if (mode == CaptureMode.FourD && sessionDir == null)
                {
                    ready4D = true; // 4D start screen: trigger countdown or clap start
                }
                else if (sessionDir != null && session4D)
                {
                    EndSession(); // 4D is one continuous clip: trigger stops it (or cancels the countdown)
                }
                else
                {
                    if (sessionDir == null) BeginSession();
                    capturing = !capturing;
                }
            }
            // Home screen: push either thumbstick left = SCAN card, right = 4D card (A no longer switches).
            int dir = StickDirection();
            if (dir != 0 && dir != prevStickDir && sessionDir == null)
            {
                var pick = dir < 0 ? CaptureMode.Scan : CaptureMode.FourD;
                if (pick != mode) { mode = pick; lastResult = null; Buzz(0.05f, 0.3f); }
            }
            prevStickDir = dir;
            if (primary && !prevPrimary && sessionDir != null && !session4D) captureOneRequested = true; // A = snap while scanning
        }

        if (secondary && !prevSecondary) secondaryDownAt = Time.unscaledTime;
        if (secondary && prevSecondary && !quitting && Time.unscaledTime - secondaryDownAt >= QuitHoldSeconds) Quit();
        if (!secondary && prevSecondary && !quitting)
        {
            if (sessionDir != null) EndSession();
            else Quit();
        }

        prevTrigger = trigger;
        prevPrimary = primary;
        prevSecondary = secondary;
    }

    void Quit()
    {
        quitting = true;
        if (sessionDir != null) EndSession();
        status = "Exiting...";
        Debug.Log("[VRGSplatt] quit requested");
        Application.Quit();
    }

    void CreateHud(Camera c)
    {
        var go = new GameObject("CaptureHUD");
        if (c != null) go.transform.SetParent(c.transform, false);
        go.transform.localPosition = new Vector3(0f, -0.25f, 1.2f);
        hud = go.AddComponent<TextMesh>();
        var font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        hud.font = font;
        go.GetComponent<MeshRenderer>().material = font.material;
        hud.fontSize = 48;
        hud.characterSize = 0.006f;
        hud.anchor = TextAnchor.MiddleCenter;
        hud.alignment = TextAlignment.Center;
        hud.color = Color.white;
    }

    string IdleInfo() => mode == CaptureMode.Scan
        ? $"Walk slowly around the room  ·  {CamSummary()}{DepthInfo()}"
        : string.Format(CultureInfo.InvariantCulture, "{0:0} fps for up to {1:0} s  ·  stand still or sway slowly  ·  {2}{3}", fourDFps, fourDMaxSeconds, CamSummary(), DepthInfo());

    string DepthInfo() => depth == null ? "" : "  ·  " + depth.Status;

    void Buzz(float seconds, float amplitude)
    {
        buzzUntil = Time.unscaledTime + seconds;
        OVRInput.SetControllerVibration(0.5f, amplitude, OVRInput.Controller.LTouch);
        OVRInput.SetControllerVibration(0.5f, amplitude, OVRInput.Controller.RTouch);
    }

    /// Drives the neon menu (VRGSplattMenu) from the capture state.
    void UpdateHud()
    {
        if (menu == null) return;
        float now = Time.unscaledTime;
        if (quitting) { menu.ShowMessage("Exiting", ""); return; }

        if (sessionDir != null && session4D)
        {
            if (capturing) recordingSeconds += Time.unscaledDeltaTime;
            if (countdownUntil > 0f)
            {
                int sec = Mathf.CeilToInt(countdownUntil - now);
                if (sec != lastCountBeep && sec >= 1 && sec <= 3) VRGSplattBeep.Count(); // beep on 3, 2, 1
                lastCountBeep = sec;
                menu.ShowCountdown(sec);
                return;
            }
            lastCountBeep = 0;
            float fps = recordingSeconds > 0.5f ? pairCount / recordingSeconds : 0f;
            string warn = droppedBusy + skippedTracking > 0 ? $"dropped {droppedBusy + skippedTracking}"
                        : tooFast ? "hold steadier" : "";
            menu.Show4D(recordingSeconds, fourDMaxSeconds, pairCount, fps, fourDFps, warn);
            return;
        }

        if (sessionDir != null)
        {
            if (capturing) recordingSeconds += Time.unscaledDeltaTime;
            while (keptTimes.Count > 0 && now - keptTimes.Peek() > 5f) keptTimes.Dequeue();
            float keptPerSec = keptTimes.Count / Mathf.Min(5f, Mathf.Max(1f, now - sessionStartedAt));
            var pace = !capturing ? VRGSplattMenu.Pace.None
                     : now - lastTooFastAt < 0.6f ? VRGSplattMenu.Pace.SlowDown
                     : keptPerSec >= 1.5f ? VRGSplattMenu.Pace.Good : VRGSplattMenu.Pace.KeepMoving;
            menu.ShowScan(capturing, recordingSeconds, pairCount, savedCount, angSpeed, maxAngularSpeedDegPerSec,
                linSpeed, maxLinearSpeed, pace, $"{keptPerSec:F1} kept/s   skipped: fast {skippedMotion} · tracking {skippedTracking} · busy {droppedBusy}");

            if (hapticWarning && capturing && now - lastTooFastAt < 0.1f && now - lastBuzzAt > 0.5f)
            {
                lastBuzzAt = now;
                Buzz(0.08f, 0.4f);
            }
            return;
        }

        if (ready4D)
        {
            string note = clap.Status == "Listening" ? "Clap once, loudly, near the headsets. Trigger stops listening." : clap.Status;
            if (clapStart && !clap.Listening && !clap.HasPermission()) note = "This needs the microphone: allow it when asked";
            menu.ShowReady4D(clapStart, clap.Listening, clap.Level, clap.threshold, note);
            return;
        }
        if (privacyOpen) { menu.ShowPrivacy(); return; }
        if (captures != null && captures.IsOpen) { captures.Tick(); return; }
        if (streaming) menu.ShowHome(mode == CaptureMode.FourD, IdleInfo(), lastResult);
        else menu.ShowMessage(status.Contains("denied") || status.Contains("not supported") ? "Camera unavailable" : "Starting camera", status);
    }

    void UpdateHaptics()
    {
        if (buzzUntil > 0f && Time.unscaledTime >= buzzUntil)
        {
            buzzUntil = -1f;
            OVRInput.SetControllerVibration(0f, 0f, OVRInput.Controller.LTouch);
            OVRInput.SetControllerVibration(0f, 0f, OVRInput.Controller.RTouch);
        }
    }

    // ---------------------------------------------------------------- opening splash

    // About block on the privacy screen; the build time comes from Resources/vrgsplatt_build.txt (BuildStamp.cs).
    static string AboutText()
    {
        var stamp = Resources.Load<TextAsset>("vrgsplatt_build");
        string built = stamp != null ? stamp.text.Trim() : "unknown";
        return "<b><color=#ff3cdc>VRGSplatt by Sebastian Gonzalez Agero</color></b>\n" +
               "Made with Unity 6 and the Meta XR SDK (Passthrough Camera API + Depth API); splats trained on the PC with COLMAP, " +
               "4D Gaussian Splatting and Brush; developed with Claude Code (Anthropic).\n" +
               $"Version {Application.version}  ·  built {built}  ·  © 2026 Sebastian Gonzalez Agero. All rights reserved.";
    }

    void CreateSplash(Camera c)
    {
        var tex = Resources.Load<Texture2D>("vrgsplatt_splash");
        if (tex == null) { Debug.LogWarning("[VRGSplatt] splash texture missing"); return; }

        splash = new GameObject("Splash");
        if (c != null) splash.transform.SetParent(c.transform, false);
        splash.transform.localPosition = new Vector3(0f, 0.08f, 1.2f);
        splash.transform.localScale = Vector3.one * 0.001f;
        var canvas = splash.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.WorldSpace;
        canvas.worldCamera = c;
        ((RectTransform)splash.transform).sizeDelta = new Vector2(450, 450);

        var img = new GameObject("Logo", typeof(RectTransform));
        img.transform.SetParent(splash.transform, false);
        var rt = (RectTransform)img.transform;
        rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one;
        rt.offsetMin = rt.offsetMax = Vector2.zero;
        splashImage = img.AddComponent<UnityEngine.UI.RawImage>();
        splashImage.texture = tex;

        splashStartedAt = Time.unscaledTime;
    }

    bool UpdateSplash()
    {
        if (splashStartedAt < 0f) return false;
        float t = Time.unscaledTime - splashStartedAt;
        if (t >= SplashSeconds)
        {
            Destroy(splash);
            splash = null;
            splashStartedAt = -1f;
            if (hud != null) hud.gameObject.SetActive(false); // credits done; the neon menu takes over
            return false;
        }
        float alpha = Mathf.Clamp01((SplashSeconds - t) / SplashFadeSeconds);
        splashImage.color = new Color(1f, 1f, 1f, alpha);
        if (hud != null)
        {
            hud.text = ""; // logo only: no credits after the Unity screen (they are on the privacy screen)
            hud.color = new Color(1f, 1f, 1f, alpha);
        }
        return true;
    }

    // ---------------------------------------------------------------- lifecycle

    void OnApplicationPause(bool paused)
    {
        if (paused) { ready4D = false; clap?.Stop(); }
        if (!paused) return;
        if (sessionDir != null && session4D) EndSession(); // a 4D clip can't resume with a gap
        capturing = false;
    }

    void OnDestroy()
    {
        if (sessionDir != null) EndSession();
        writerRun = false;
        queueSignal.Release(WriterThreads);
        foreach (var t in writers) t.Join(2000);
    }
}
