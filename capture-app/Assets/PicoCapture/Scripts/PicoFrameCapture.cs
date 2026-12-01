// PICO passthrough-camera frame + head pose capture for Gaussian Splatting.
//
// Uses PICO Camera Pack (PXR_CamTextureManager), which works on consumer PICO OS 6 headsets
// with only the normal CAMERA permission.
//
// Requires: the PICO XR Unity project from `pico-cli project create --sdk-type unity --mode picoxr`
// (Unity 6000.3, PICO Unity SDK com.bytedance.pico.xr, ENABLE_PICO_XR_SDK).
//
// Stereo: both passthrough lenses stream at once (left = cam1, right = cam2). Frames are saved
// as timestamp-matched pairs; if the right lens cannot be opened, capture continues with cam1.
//
// Output per session (under Application.persistentDataPath/captures/<session>/):
//   session.json   per-camera intrinsics/extrinsics ("cameras") + settings
//   frames.jsonl   one line per saved image: file, cam, timestamp, head pose, tracking status
//   images/        JPEGs named <yyyyMMdd_HHmmss_fff>_cam1.jpg / _cam2.jpg (a pair shares the time)
//   depth/         depth-sensor frames while capturing (VRGSplattDepth.cs: 4 Hz SCAN, 10 Hz 4D)
//
// Poses are written in PICO's native right-handed frame (X right, Y up, Z back), matching
// `picosplat prepare --source pico`.
//
// Two modes, picked by tilting a thumbstick left (SCAN) / right (4D) on the idle screen (same as the Quest app):
//   SCAN  (static scene) motion-gated, sharp, non-redundant frames for a 3D splat
//   4D    (moving scene) every stereo pair at a fixed rate (fourDFps) after a countdown, one
//         continuous clip (max fourDMaxSeconds); session.json "mode": "4d", frames get "frame".
// Every frame also records recv_unix_ns (wall clock when the app received it): t_ns is the
// device's boot-time clock, and the desktop maps it to Unix time with min(recv_unix_ns - t_ns)
// so PICO and Quest clips can share one timeline.
//
// Controls (either controller):
//   Trigger  SCAN: start / pause auto-capture   4D: countdown + record / stop (ends the clip)
//   Stick    idle: tilt = pick SCAN / 4D, click = remove old captures (VRGSplattCaptures)
//   A / X    idle: privacy policy               SCAN session: capture one frame now
//   B / Y    tap: end session (or exit the app when no session is open); hold 1.5 s: save + exit

#if ENABLE_PICO_XR_SDK
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using ByteDance.PICO.CameraPack;
using ByteDance.PICO.XR;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.XR;

public class PicoFrameCapture : MonoBehaviour
{
    [Header("Camera stream")]
    [Tooltip("Capture both passthrough lenses (cam1 = left, cam2 = right). Off: only `eye`.")]
    public bool stereo = true;
    public PXRCameraEye eye = PXRCameraEye.Left;
    public PXRCameraFPS fps = PXRCameraFPS.FPS30;
    [Tooltip("Upper bound; the largest supported resolution not above this is used.")]
    public Vector2Int maxResolution = new Vector2Int(4096, 4096);
    [Tooltip("Verified 2026-11-23 on PICO: Camera Pack readback is already bottom-up, so flipping produced upside-down JPGs. Leave off.")]
    public bool flipVertical = false;
    [Range(50, 100)] public int jpegQuality = 95;
    [Tooltip("Left/right frames whose timestamps differ by more than this are not paired (ms).")]
    public float stereoMatchToleranceMs = 8f;
    [Tooltip("Turn off the play-area boundary while the app runs (passthrough shows the room).")]
    public bool disableBoundary = true;

    [Header("Auto-capture gate (keeps the dataset sharp and non-redundant)")]
    [Tooltip("Save a frame once the head has moved at least this far (metres)...")]
    public float minTranslation = 0.05f;
    [Tooltip("...or turned at least this much (degrees).")]
    public float minRotationDeg = 4f;
    [Tooltip("Never save faster than this.")]
    public float maxSaveHz = 4f;
    [Tooltip("Skip frames while the head turns faster than this (motion blur).")]
    public float maxAngularSpeedDegPerSec = 20f;
    [Tooltip("Skip frames while the head moves faster than this (motion blur).")]
    public float maxLinearSpeed = 0.5f;

    public enum CaptureMode { Scan, FourD }
    [Header("4D mode (moving scene)")]
    public CaptureMode mode = CaptureMode.Scan;
    [Tooltip("Stereo pairs saved per second in 4D mode (camera runs at `fps`).")]
    public float fourDFps = 15f;
    public float fourDMaxSeconds = 60f;
    public float fourDCountdownSeconds = 3f;
    [Range(50, 100)] public int fourDJpegQuality = 90;

    bool session4D;              // mode of the open session (mode can't change mid-session)
    float countdownUntil = -1f;  // 4D: recording starts when this passes
    long lastSavedT;             // camera timestamp (ns) of the last saved pair
    int frameIndex;
    string lastResult;

    class Cam
    {
        public string id;
        public PXRCameraEye eye;
        public PXR_CamTextureManager mgr;
        public long lastUsed;
    }
    readonly List<Cam> cams = new List<Cam>();
    readonly List<Cam> sessionCams = new List<Cam>();
    bool loggedTiming;

    bool streaming;
    bool capturing;
    bool captureOneRequested;
    bool hasLastSaved;
    Vector3 lastSavedPos;
    Quaternion lastSavedRot;
    float lastSavedUnity;
    int droppedBusy, skippedMotion, skippedTracking, unpaired;

    // --- live movement feedback ---
    [Header("Feedback")]
    [Tooltip("Buzz the controllers while moving too fast to capture.")]
    public bool hapticWarning = true;
    float angSpeed, linSpeed;
    bool tooFast;
    float lastTooFastAt = -10f, lastBuzzAt = -10f, sessionStartedAt;
    float recordingSeconds;
    readonly Queue<float> keptTimes = new Queue<float>();

    // --- writer threads ---
    struct FrameMeta { public long t, recvUnix; public ulong poseNs; public Vector3 pos; public Quaternion rot; public int status, rawStatus, frame; }
    class PendingFrame { public byte[] rgba; public int w, h, quality; public FrameMeta meta; public string name, cam, dir; }
    readonly ConcurrentQueue<PendingFrame> queue = new ConcurrentQueue<PendingFrame>();
    readonly ConcurrentBag<byte[]> pool = new ConcurrentBag<byte[]>();
    readonly SemaphoreSlim queueSignal = new SemaphoreSlim(0);
    readonly List<Thread> writers = new List<Thread>();
    volatile bool writerRun;
    const int WriterThreads = 3;
    // 4D writes ~30 images/s, so let more queue up before dropping (each 1920² buffer is ~14.7 MB).
    int MaxQueued => session4D ? 16 : 8;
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
    // Opening splash: app logo + credits, shown once at launch, then the normal HUD.
    GameObject splash;
    UnityEngine.UI.RawImage splashImage;
    float splashStartedAt = -1f;
    const float SplashSeconds = 3f, SplashFadeSeconds = 0.6f;
    bool prevTrigger, prevPrimary, prevSecondary, prevStick;
    int prevStickDir;
    bool privacyOpen; // privacy policy panel (A on the home screen)
    // 4D start screen: trigger = countdown, or wait for a loud clap first (syncs several headsets)
    VRGSplattClap clap;
    bool ready4D;
    bool clapStart;       // "Start after a loud CLAP" tick box, remembered between runs
    long clapUnixNs;      // clap that started the open 4D session (0 = started with the trigger)
    int lastCountBeep;    // countdown second that last beeped
    VRGSplattCaptures captures; // "remove old captures" browser (thumbstick click on the home screen)
    VRGSplattDepth depth;       // depth sensor recorder, attached once the camera streams (permission granted)
    float secondaryDownAt;
    bool quitting;
    const float QuitHoldSeconds = 1.5f;
    string status = "Opening camera...";

    // Adds the capture component to whatever scene loads, so no scene edits are needed.
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        if (FindAnyObjectByType<PicoFrameCapture>() == null)
            new GameObject("PicoFrameCapture").AddComponent<PicoFrameCapture>();
    }

    void Awake()
    {
        PXR_Manager.EnableVideoSeeThrough = true;

        // Free roam: the user sees the room through passthrough, so the play-area boundary
        // ("return to the play centre") only gets in the way of walking a whole room.
        if (disableBoundary)
        {
            int r = PXR_Plugin.Boundary.UPxr_SetGuardianSystemDisable(true);
            Debug.Log($"[PicoCapture] guardian disable -> {r}, boundary enabled now: {PXR_Plugin.Boundary.UPxr_GetBoundaryEnabled()}");
        }

        if (stereo)
        {
            AddCam("cam1", PXRCameraEye.Left);
            AddCam("cam2", PXRCameraEye.Right);
        }
        else AddCam("cam1", eye);

        writerRun = true;
        for (int i = 0; i < WriterThreads; i++)
        {
            var t = new Thread(WriterLoop) { IsBackground = true, Name = $"PicoCaptureWriter{i}" };
            t.Start();
            writers.Add(t);
        }
    }

    void AddCam(string id, PXRCameraEye e)
    {
        // Configure before the manager's Start(), which requests permission and opens the camera.
        var go = new GameObject($"Camera {id} ({e})");
        go.transform.SetParent(transform, false);
        var m = go.AddComponent<PXR_CamTextureManager>();
        m.Eye = e;
        m.FPS = fps;
        m.Resolution = maxResolution;
        m.AutoOpen = true;
        cams.Add(new Cam { id = id, eye = e, mgr = m });
    }

    void Start()
    {
        var c = Camera.main;
        if (c != null)
        {
            // Transparent clear so passthrough is visible behind the HUD.
            c.clearFlags = CameraClearFlags.SolidColor;
            c.backgroundColor = new Color(0, 0, 0, 0);
        }
        CreateHud(c);
        menu = VRGSplattMenu.Create(c);
        clap = VRGSplattClap.Attach(gameObject);
        clapStart = PlayerPrefs.GetInt("vrg.clapStart", 0) == 1;
        menu.SetAbout(AboutText());
        captures = new VRGSplattCaptures(Path.Combine(Application.persistentDataPath, "captures"), menu, a => BuzzBoth(a, 0.04f));
        menu.Hide(); // shown once the opening splash ends
        CreateSplash(c);
    }

    void Update()
    {
        bool primaryPlaying = cams[0].mgr.IsPlaying;
        if (!streaming && primaryPlaying)
        {
            streaming = true;
            Debug.Log($"[PicoCapture] camera streaming: {CamSummary()}");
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
            BuzzBoth(0.8f, 0.15f);
        }
        // 4D: countdown finished -> start the clip; clip too long -> end it.
        if (sessionDir != null && session4D)
        {
            if (countdownUntil > 0f && Time.unscaledTime >= countdownUntil)
            {
                countdownUntil = -1f;
                capturing = true;
                VRGSplattBeep.Go();
                BuzzBoth(0.8f, 0.15f);
                Debug.Log("[PicoCapture] 4D recording started");
            }
            if (capturing && recordingSeconds >= fourDMaxSeconds) EndSession();
        }

        if (streaming && sessionDir != null) PollFrames();
        if (depth != null) depth.Recording = capturing && sessionDir != null;
        if (UpdateSplash()) return; // no input or status HUD while the splash is up
        HandleInput();
        UpdateHud();
    }

    string CamSummary()
    {
        var parts = new List<string>();
        foreach (var c in cams)
        {
            var r = c.mgr.CurrentResolution;
            parts.Add(c.mgr.IsPlaying ? $"{c.id} {r.x}x{r.y}" : $"{c.id} off");
        }
        return string.Join(", ", parts);
    }

    // ---------------------------------------------------------------- frames

    void PollFrames()
    {
        // Latest frame of every session camera; all must be new and taken at (nearly) the same time.
        int n = sessionCams.Count;
        var snaps = new PXRCameraFrameSnapshot[n];
        for (int i = 0; i < n; i++)
        {
            if (!sessionCams[i].mgr.TryGetLatestFrameSnapshot(out snaps[i])) return;
            if (snaps[i].Timestamp == sessionCams[i].lastUsed) return;
        }
        if (n > 1)
        {
            long tol = (long)(stereoMatchToleranceMs * 1e6);
            long t0 = snaps[0].Timestamp, t1 = snaps[1].Timestamp;
            if (Math.Abs(t0 - t1) > tol)
            {
                // Drop the older one and wait for its partner.
                unpaired++;
                if (t0 < t1) sessionCams[0].lastUsed = t0; else sessionCams[1].lastUsed = t1;
                return;
            }
        }
        for (int i = 0; i < n; i++) sessionCams[i].lastUsed = snaps[i].Timestamp;
        // Wall clock right when this new pair is first seen (pairs the boot clock with Unix time).
        long recvUnix = (DateTime.UtcNow - DateTime.UnixEpoch).Ticks * 100L;

        var states = new PxrSensorState2[n];
        for (int i = 0; i < n; i++) states[i] = SensorAt(snaps[i].Timestamp);

        // Live speed for the HUD meter and the too-fast warning.
        var sv = states[0];
        angSpeed = new Vector3(sv.angularVelocity.x, sv.angularVelocity.y, sv.angularVelocity.z).magnitude * Mathf.Rad2Deg;
        linSpeed = new Vector3(sv.linearVelocity.x, sv.linearVelocity.y, sv.linearVelocity.z).magnitude;
        tooFast = angSpeed > maxAngularSpeedDegPerSec || linSpeed > maxLinearSpeed;
        if (tooFast && capturing) lastTooFastAt = Time.unscaledTime;

        if (!loggedTiming)
        {
            loggedTiming = true;
            Debug.Log($"[PicoCapture] timing: captureTime={snaps[0].Timestamp} poseTimeStampNs={states[0].poseTimeStampNs} " +
                      $"displayTime={PXR_Plugin.System.UPxr_GetPredictedDisplayTime()} status={states[0].status}" +
                      (n > 1 ? $" stereoDelta={snaps[1].Timestamp - snaps[0].Timestamp}" : ""));
        }

        if (!capturing && !captureOneRequested) return;
        for (int i = 0; i < n; i++)
            if ((states[i].status & 3) != 3) { skippedTracking++; return; } // bit 0 orientation, bit 1 position

        var s = states[0];
        var pos0 = ToV(s.pose.position);
        var rot0 = ToQ(s.pose.orientation);
        bool forced = captureOneRequested;
        if (session4D)
        {
            // Fixed rate from camera timestamps; 0.9 so a 30 fps stream reliably yields every 2nd frame at 15.
            long interval = (long)(1e9 / Mathf.Max(1f, fourDFps));
            if (hasLastSaved && snaps[0].Timestamp - lastSavedT < interval * 9 / 10) return;
        }
        else if (!forced)
        {
            // Motion-blur guard from the tracker's own velocities.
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
        if (dir == null) return;
        if (Volatile.Read(ref inFlight) + n > MaxQueued) { droppedBusy++; return; }

        // Copy every image first so a pair is saved whole or not at all.
        var copies = new byte[n][];
        for (int i = 0; i < n; i++)
        {
            var tex = snaps[i].Texture as Texture2D;
            int w = snaps[i].Resolution.x, h = snaps[i].Resolution.y, size = w * h * 4;
            if (tex == null) return;
            var raw = tex.GetRawTextureData<byte>();
            if (raw.Length < size) return;
            if (!pool.TryTake(out copies[i]) || copies[i].Length != size) copies[i] = new byte[size];
            raw.GetSubArray(0, size).CopyTo(copies[i]);
        }

        captureOneRequested = false;
        hasLastSaved = true;
        lastSavedPos = pos0;
        lastSavedRot = rot0;
        lastSavedUnity = Time.unscaledTime;
        lastSavedT = snaps[0].Timestamp;
        int frame = frameIndex++;
        pairCount++;
        keptTimes.Enqueue(Time.unscaledTime);

        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
        int quality = session4D ? fourDJpegQuality : jpegQuality;
        for (int i = 0; i < n; i++)
        {
            var st = states[i];
            var meta = new FrameMeta
            {
                t = snaps[i].Timestamp,
                recvUnix = recvUnix,
                frame = frame,
                poseNs = st.poseTimeStampNs,
                pos = ToV(st.pose.position),
                rot = ToQ(st.pose.orientation),
                rawStatus = st.status,
                status = 1,
            };
            Interlocked.Increment(ref inFlight);
            queue.Enqueue(new PendingFrame
            {
                rgba = copies[i], w = snaps[i].Resolution.x, h = snaps[i].Resolution.y, meta = meta, quality = quality,
                name = $"{stamp}_{sessionCams[i].id}.jpg", cam = sessionCams[i].id, dir = dir,
            });
            queueSignal.Release();
        }
    }

    static Vector3 ToV(PxrVector3f v) => new Vector3(v.x, v.y, v.z);
    static Quaternion ToQ(PxrVector4f q) => new Quaternion(q.x, q.y, q.z, q.w);

    static PxrSensorState2 SensorAt(long time)
    {
        var state = new PxrSensorState2();
        int frameIndex = 0;
        PXR_Plugin.Pxr_GetPredictedMainSensorState2(time, ref state, ref frameIndex);
        return state;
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
                Debug.LogError($"[PicoCapture] write failed: {e}");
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
            "{{\"file\":\"images/{0}\",\"cam\":\"{1}\",\"t_ns\":{2},\"pose_t_ns\":{3},\"pos\":[{4:R},{5:R},{6:R}],\"rot_xyzw\":[{7:R},{8:R},{9:R},{10:R}],\"status\":{11},\"raw_status\":{12},\"frame\":{13},\"recv_unix_ns\":{14}}}",
            p.name, p.cam, f.t, f.poseNs, f.pos.x, f.pos.y, f.pos.z, f.rot.x, f.rot.y, f.rot.z, f.rot.w, f.status, f.rawStatus, f.frame, f.recvUnix);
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

        // Only cameras that are actually streaming take part (stereo falls back to cam1 alone).
        sessionCams.Clear();
        foreach (var c in cams) if (c.mgr.IsPlaying) sessionCams.Add(c);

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
        Debug.Log($"[PicoCapture] session started: {sessionDir} ({CamSummary()})");
    }

    void EndSession()
    {
        capturing = false;
        countdownUntil = -1f;
        // Let the writers drain before closing the log.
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
        Debug.Log($"[PicoCapture] session ended: {sessionDir} ({what}, {savedCount} images)");
        lastResult = $"Saved {what} to {Path.GetFileName(sessionDir)}";
        status = lastResult;
        sessionDir = null;
    }

    void WriteSessionJson(string id)
    {
        var c = CultureInfo.InvariantCulture;
        string V3(Vector3 v) => string.Format(c, "[{0:R},{1:R},{2:R}]", v.x, v.y, v.z);
        string Q(Quaternion q) => string.Format(c, "[{0:R},{1:R},{2:R},{3:R}]", q.x, q.y, q.z, q.w);

        var camJson = new List<string>();
        foreach (var cam in sessionCams)
        {
            var k = cam.mgr.GetCameraIntrinsics();
            var ext = cam.mgr.GetCameraExtrinsics();
            var res = cam.mgr.CurrentResolution;
            // Camera Pack flips Z into Unity's left-handed frame; undo it to stay in PICO's native frame.
            var extPos = new Vector3(ext.CameraPos.x, ext.CameraPos.y, -ext.CameraPos.z);
            var extRot = new Quaternion(ext.CameraRot.x, ext.CameraRot.y, -ext.CameraRot.z, -ext.CameraRot.w);
            camJson.Add("    {" +
                $"\"id\": \"{cam.id}\", \"eye\": \"{(cam.eye == PXRCameraEye.Right ? "RIGHT" : "LEFT")}\", " +
                $"\"width\": {res.x}, \"height\": {res.y}, " +
                string.Format(c, "\"fx\": {0:R}, \"fy\": {1:R}, \"cx\": {2:R}, \"cy\": {3:R}, ",
                    k.FocalLength.x, k.FocalLength.y, k.CornerPoint.x, k.CornerPoint.y) +
                string.Format(c, "\"intrinsics_resolution\": [{0:R},{1:R}], \"fov_deg\": [{2:R},{3:R}], ",
                    k.Resolution.x, k.Resolution.y, k.Fov.x, k.Fov.y) +
                $"\"cam_in_head\": {{\"pos\": {V3(extPos)}, \"rot_xyzw\": {Q(extRot)}}}" +
                "}");
        }

        string json = "{\n" +
            $"  \"session\": \"{id}\",\n" +
            $"  \"device\": \"{SystemInfo.deviceModel}\",\n" +
            $"  \"app_version\": \"{Application.version}\",\n" +
            "  \"camera_api\": \"PICO Camera Pack (PXR_CamTextureManager)\",\n" +
            $"  \"flip_vertical_applied\": {(flipVertical ? "true" : "false")},\n" +
            "  \"pose_source\": \"Pxr_GetPredictedMainSensorState2(captureTime).pose\",\n" +
            "  \"pose_frame_doc\": \"PICO native right-handed: X right, Y up, Z back\",\n" +
            $"  \"mode\": \"{(session4D ? "4d" : "scan")}\",\n" +
            $"  \"depth\": {(depth != null && depth.Available ? "\"depth/depth.jsonl\"" : "null")},\n" +
            (session4D ? $"  \"sync\": {{\"start\": \"{(clapUnixNs != 0 ? "clap" : "trigger")}\", \"clap_unix_ns\": {clapUnixNs}}},\n" : "") +
            (session4D ? string.Format(c, "  \"fps_target\": {0:R},\n  \"max_seconds\": {1:R},\n", fourDFps, fourDMaxSeconds) : "") +
            $"  \"start_unix_ns\": {(DateTime.UtcNow - DateTime.UnixEpoch).Ticks * 100L},\n" +
            "  \"clock_doc\": \"t_ns = device boot-time clock; recv_unix_ns = wall clock when the app received the frame\",\n" +
            "  \"cameras\": [\n" + string.Join(",\n", camJson) + "\n  ]\n" +
            "}\n";
        File.WriteAllText(Path.Combine(sessionDir, "session.json"), json);
    }

    // ---------------------------------------------------------------- input / HUD

    void HandleInput()
    {
        bool trigger = AnyButton(CommonUsages.triggerButton);
        bool primary = AnyButton(CommonUsages.primaryButton);
        bool secondary = AnyButton(CommonUsages.secondaryButton);
        bool stick = AnyButton(CommonUsages.primary2DAxisClick);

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
            Vector2 v = Vector2.zero;
            foreach (var node in new[] { XRNode.LeftHand, XRNode.RightHand })
                if (InputDevices.GetDeviceAtXRNode(node).TryGetFeatureValue(CommonUsages.primary2DAxis, out var s2) && s2.sqrMagnitude > v.sqrMagnitude) v = s2;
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
                BuzzBoth(0.3f, 0.05f);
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
                if (pick != mode) { mode = pick; lastResult = null; BuzzBoth(0.3f, 0.05f); }
            }
            prevStickDir = dir;
            if (primary && !prevPrimary && sessionDir != null && !session4D) captureOneRequested = true; // A = snap while scanning
        }

        // B: tap = finish session (or quit when idle); hold = save and quit.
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
        Debug.Log("[PicoCapture] quit requested");
        Application.Quit();
    }

    /// -1 / +1 while either thumbstick is pushed left / right past 0.6, 0 once back inside 0.3
    /// (hysteresis, so one push = one step); holds the last value in between.
    int StickDirection()
    {
        float x = 0f;
        foreach (var node in new[] { XRNode.LeftHand, XRNode.RightHand })
            if (InputDevices.GetDeviceAtXRNode(node).TryGetFeatureValue(CommonUsages.primary2DAxis, out var v) && Mathf.Abs(v.x) > Mathf.Abs(x))
                x = v.x;
        if (x <= -0.6f) return -1;
        if (x >= 0.6f) return 1;
        return Mathf.Abs(x) < 0.3f ? 0 : prevStickDir;
    }

    static bool AnyButton(InputFeatureUsage<bool> usage)
    {
        bool l = InputDevices.GetDeviceAtXRNode(XRNode.LeftHand).TryGetFeatureValue(usage, out var a) && a;
        bool r = InputDevices.GetDeviceAtXRNode(XRNode.RightHand).TryGetFeatureValue(usage, out var b) && b;
        return l || r;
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

    static void BuzzBoth(float amplitude, float seconds)
    {
        foreach (var node in new[] { XRNode.LeftHand, XRNode.RightHand })
        {
            var d = InputDevices.GetDeviceAtXRNode(node);
            if (d.isValid && d.TryGetHapticCapabilities(out var caps) && caps.supportsImpulse)
                d.SendHapticImpulse(0, amplitude, seconds);
        }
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
            float fpsNow = recordingSeconds > 0.5f ? pairCount / recordingSeconds : 0f;
            string warn = droppedBusy + skippedTracking > 0 ? $"dropped {droppedBusy + skippedTracking}"
                        : tooFast ? "hold steadier" : "";
            menu.Show4D(recordingSeconds, fourDMaxSeconds, pairCount, fpsNow, fourDFps, warn);
            return;
        }

        if (sessionDir != null)
        {
            if (capturing) recordingSeconds += Time.unscaledDeltaTime;
            while (keptTimes.Count > 0 && now - keptTimes.Peek() > 5f) keptTimes.Dequeue();
            float keptPerSec = keptTimes.Count / Mathf.Min(5f, Mathf.Max(1f, now - sessionStartedAt));
            // Warning stays up briefly so a quick glance catches it.
            var pace = !capturing ? VRGSplattMenu.Pace.None
                     : now - lastTooFastAt < 0.6f ? VRGSplattMenu.Pace.SlowDown
                     : keptPerSec >= 1.5f ? VRGSplattMenu.Pace.Good : VRGSplattMenu.Pace.KeepMoving;
            menu.ShowScan(capturing, recordingSeconds, pairCount, savedCount, angSpeed, maxAngularSpeedDegPerSec,
                linSpeed, maxLinearSpeed, pace, $"{keptPerSec:F1} kept/s   skipped: fast {skippedMotion} · tracking {skippedTracking} · busy {droppedBusy}");

            if (hapticWarning && capturing && now - lastTooFastAt < 0.1f && now - lastBuzzAt > 0.5f)
            {
                lastBuzzAt = now;
                BuzzBoth(0.4f, 0.08f);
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
        else menu.ShowMessage("Starting camera", status);
    }

    // About block on the privacy screen; the build time comes from Resources/vrgsplatt_build.txt (BuildStamp.cs).
    static string AboutText()
    {
        var stamp = Resources.Load<TextAsset>("vrgsplatt_build");
        string built = stamp != null ? stamp.text.Trim() : "unknown";
        return "<b><color=#ff3cdc>VRGSPLATT by Sebastian Gonzalez Agero</color></b>\n" +
               "Made with Unity 6 and the PICO XR SDK (Camera Pack passthrough cameras + environment depth); splats trained on the PC with COLMAP, " +
               "4D Gaussian Splatting and Brush; developed with Claude Code (Anthropic).\n" +
               $"Version {Application.version}  ·  built {built}  ·  © 2026 Sebastian Gonzalez Agero. All rights reserved.";
    }

    void CreateSplash(Camera c)
    {
        var tex = Resources.Load<Texture2D>("vrgsplatt_splash");
        if (tex == null) { Debug.LogWarning("[PicoCapture] splash texture missing"); return; }

        // World-space uGUI canvas: its default UI material is always in the build, unlike URP shaders
        // that would be stripped when nothing references them.
        splash = new GameObject("Splash");
        if (c != null) splash.transform.SetParent(c.transform, false);
        splash.transform.localPosition = new Vector3(0f, 0.08f, 1.2f);
        splash.transform.localScale = Vector3.one * 0.001f; // 1 canvas unit = 1 mm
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

    /// Runs the opening splash; true while it is still showing.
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
        if (paused)
        {
            if (sessionDir != null && session4D) EndSession(); // a 4D clip can't resume with a gap
            capturing = false;
        }
        else foreach (var c in cams) if (!c.mgr.IsPlaying) c.mgr.Play();
    }

    void OnDestroy()
    {
        if (sessionDir != null) EndSession();
        if (disableBoundary) PXR_Plugin.Boundary.UPxr_SetGuardianSystemDisable(false);
        writerRun = false;
        queueSignal.Release(WriterThreads);
        foreach (var t in writers) t.Join(2000);
    }
}
#endif
