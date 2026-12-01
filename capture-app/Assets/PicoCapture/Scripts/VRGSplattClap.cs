// VRGSplatt clap start (shared, identical in capture-app = PICO and quest-app = Quest).
//
// 4D option "Start after a loud CLAP": the headset microphone listens, and a short loud peak well above the
// room's background level counts as the clap. Its time is estimated to the audio sample (how far the peak
// is behind the microphone's write position) and returned as Unix ns on this headset's clock, so several
// headsets that heard the same clap can be lined up on the desktop (session.json "sync.clap_unix_ns",
// used by picosplat prepare4d-rig).
using System;
using UnityEngine;
#if UNITY_ANDROID && !UNITY_EDITOR
using UnityEngine.Android;
#endif

public class VRGSplattClap : MonoBehaviour
{
    /// Peak (0..1 of full scale) a clap must reach...
    public float threshold = 0.225f; // 2026-11-29: was 0.3, too hard to trigger with one clap (-25%)
    /// ...and how many times louder than the background level it must be.
    public float overAmbient = 6f;
    /// Ignore the first moments after the mic opens (start-up pops).
    public float settleSeconds = 0.4f;

    public bool Listening { get; private set; }
    public bool Heard { get; private set; }
    public long ClapUnixNs { get; private set; }
    /// Recent peak level for the on-screen meter (0..1).
    public float Level { get; private set; }
    public string Status { get; private set; } = "";

    AudioClip clip;
    string device;
    int rate, lastPos;
    float ambient = 0.02f, startedAt;
    float[] buf = new float[4096];
    bool permissionAsked;

    public static VRGSplattClap Attach(GameObject host) =>
        host.TryGetComponent<VRGSplattClap>(out var c) ? c : host.AddComponent<VRGSplattClap>();

    public bool HasPermission()
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        return Permission.HasUserAuthorizedPermission(Permission.Microphone);
#else
        return true;
#endif
    }

    /// Asks for the microphone once (when the clap option is switched on).
    public void RequestPermission()
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        if (HasPermission() || permissionAsked) return;
        permissionAsked = true;
        var cb = new PermissionCallbacks();
        cb.PermissionDenied += _ => Status = "Microphone permission denied (Settings > Apps > VRGSplatt)";
        Permission.RequestUserPermission(Permission.Microphone, cb);
#endif
    }

    /// Opens the microphone and waits for a clap. False if the mic is not available (see Status).
    public bool Listen()
    {
        Heard = false; ClapUnixNs = 0; Level = 0;
        if (!HasPermission()) { RequestPermission(); Status = "Allow the microphone, then press the trigger again"; return false; }
        if (Microphone.devices.Length == 0) { Status = "No microphone found"; return false; }
        device = Microphone.devices[0];
        Microphone.GetDeviceCaps(device, out int minF, out int maxF);
        rate = maxF > 0 ? Mathf.Clamp(48000, Mathf.Max(minF, 8000), maxF) : 48000;
        clip = Microphone.Start(device, true, 2, rate);
        if (clip == null) { Status = "Could not open the microphone"; return false; }
        rate = clip.frequency;
        lastPos = 0;
        ambient = 0.02f;
        startedAt = Time.unscaledTime;
        Listening = true;
        Status = "Listening";
        return true;
    }

    public void Stop()
    {
        if (Listening) Microphone.End(device);
        Listening = false;
        clip = null;
    }

    void Update()
    {
        if (!Listening || clip == null) return;
        int pos = Microphone.GetPosition(device);
        long nowUnix = (DateTime.UtcNow - DateTime.UnixEpoch).Ticks * 100L;
        int n = pos - lastPos;
        if (n < 0) n += clip.samples;
        if (n <= 0) return;
        if (n > clip.samples / 2) { lastPos = pos; return; } // fell behind (hitch): skip rather than misdate
        if (buf.Length < n) buf = new float[n];
        // read [lastPos, pos) in up to two pieces (the clip loops)
        int first = Mathf.Min(n, clip.samples - lastPos);
        var tmp = new float[first];
        clip.GetData(tmp, lastPos);
        Array.Copy(tmp, 0, buf, 0, first);
        if (n > first)
        {
            var tmp2 = new float[n - first];
            clip.GetData(tmp2, 0);
            Array.Copy(tmp2, 0, buf, first, n - first);
        }
        lastPos = pos;

        float peak = 0f, sq = 0f;
        int peakAt = 0;
        for (int i = 0; i < n; i++)
        {
            float a = Mathf.Abs(buf[i]);
            sq += buf[i] * buf[i];
            if (a > peak) { peak = a; peakAt = i; }
        }
        float rms = Mathf.Sqrt(sq / n);
        Level = Mathf.Max(peak, Level * 0.85f);
        if (Time.unscaledTime - startedAt < settleSeconds) { ambient = Mathf.Lerp(ambient, rms, 0.5f); return; }

        if (peak >= threshold && peak >= overAmbient * Mathf.Max(ambient, 0.003f))
        {
            // the newest sample is "now"; the peak is (n - 1 - peakAt) samples older
            ClapUnixNs = nowUnix - (long)((n - 1 - peakAt) * 1e9 / rate);
            Heard = true;
            Status = $"CLAP heard (peak {peak:F2})";
            Debug.Log($"[VRGSplattClap] clap at {ClapUnixNs} peak {peak:F2} ambient {ambient:F3} rate {rate}");
            Stop();
            return;
        }
        ambient = Mathf.Lerp(ambient, rms, 0.05f);
    }

    void OnDisable() => Stop();
}

/// Short generated tones for the 4D start: clap heard (high double beep), countdown 3 / 2 / 1, recording started.
public static class VRGSplattBeep
{
    static AudioSource src;
    static readonly System.Collections.Generic.Dictionary<int, AudioClip> clips = new System.Collections.Generic.Dictionary<int, AudioClip>();

    public static void ClapHeard() { Play(1568f, 0.07f, 0.9f, 2); }    // G6, two pips
    public static void Count() { Play(880f, 0.16f, 0.8f, 1); }         // A5
    public static void Go() { Play(1320f, 0.45f, 0.9f, 1); }           // E6, long

    static void Play(float hz, float seconds, float volume, int pips)
    {
        if (src == null)
        {
            if (UnityEngine.Object.FindAnyObjectByType<AudioListener>() == null && Camera.main != null) Camera.main.gameObject.AddComponent<AudioListener>();
            var go = new GameObject("VRGSplattBeep");
            UnityEngine.Object.DontDestroyOnLoad(go);
            src = go.AddComponent<AudioSource>();
            src.spatialBlend = 0f;   // 2D: same loudness in both ears
            src.playOnAwake = false;
        }
        int key = Mathf.RoundToInt(hz) * 1000 + Mathf.RoundToInt(seconds * 100) * 10 + pips;
        if (!clips.TryGetValue(key, out var clip))
        {
            const int rate = 44100;
            int pip = Mathf.RoundToInt(seconds * rate), gap = Mathf.RoundToInt(0.06f * rate);
            int n = pips * pip + (pips - 1) * gap;
            var data = new float[n];
            for (int p = 0; p < pips; p++)
                for (int i = 0; i < pip; i++)
                {
                    float env = Mathf.Min(1f, i / (0.005f * rate)) * Mathf.Min(1f, (pip - i) / (0.02f * rate)); // no clicks
                    data[p * (pip + gap) + i] = Mathf.Sin(2f * Mathf.PI * hz * i / rate) * env;
                }
            clip = AudioClip.Create("beep" + key, n, 1, rate, false);
            clip.SetData(data, 0);
            clips[key] = clip;
        }
        src.PlayOneShot(clip, volume);
    }
}
