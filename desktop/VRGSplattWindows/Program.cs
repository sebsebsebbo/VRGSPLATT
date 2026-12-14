using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace VRGSplattWindows;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm(args.Length > 0 ? args[0] : null));
    }
}

/// <summary>
/// VRGSPLATT: a WebView2 window hosting the embedded WebGL 4D splat viewer (web/*).
/// The page is served from https://app.vrgsplatt/, and the open model's exported frames from /data/.
/// </summary>
sealed partial class MainForm : Form
{
    const string Origin = "https://app.vrgsplatt/";
    static readonly string AppData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VRGSplattWindows");
    static readonly string SettingsPath = Path.Combine(AppData, "settings.json");

    readonly WebView2 web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(7, 11, 30) };
    readonly string? startPath;
    string? dataDir;               // <dataset>\model\viewer of the open model
    Dictionary<string, byte[]>? memData;   // meta.json + f00000.bin of an opened static splat file
    string? openPath;              // dataset folder or splat file that is open
    Settings settings = new();
    Process? export;
    MfVideoWriter? video;          // Media Foundation encoding an MP4 from frames the page POSTs to /video/frame
    int loadToken;
    FormWindowState preFullState;
    bool fullscreen;

    /// "1.2.1": the csproj <Version>, shown in the title bar and in LICENSING & CREDITS.
    static readonly string AppVersion = Assembly.GetExecutingAssembly().GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "";
    /// When this exe was built (its file time survives copying and unzipping).
    static readonly string AppBuilt = BuildTime();
    static readonly string AppTitle = $"VRGSPLATT {AppVersion}";

    static string BuildTime()
    {
        try { return File.GetLastWriteTime(Environment.ProcessPath!).ToString("yyyy-MM-dd HH:mm"); } catch { return ""; }
    }

    public MainForm(string? startPath)
    {
        this.startPath = startPath;
        Text = AppTitle;
        BackColor = Color.FromArgb(7, 11, 30);
        ClientSize = new Size(1500, 900);
        MinimumSize = new Size(900, 560);
        StartPosition = FormStartPosition.CenterScreen;
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico"))
            if (s != null) Icon = new Icon(s);
        Controls.Add(web);
        Load += async (_, _) => await InitAsync();
        FormClosing += (_, _) =>
        {
            try { if (export is { HasExited: false }) export.Kill(true); } catch { }
            try { video?.Cancel(); video = null; } catch { }
            try { vrServer?.Close(); } catch { }
            try { if (job is { HasExited: false }) job.Kill(true); } catch { }
            try { wifiCts?.Cancel(); } catch { }
        };
    }

    async Task InitAsync()
    {
        Directory.CreateDirectory(AppData);
        settings = Settings.Load(SettingsPath);
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(AppData, "WebView2"));
            await web.EnsureCoreWebView2Async(env);
        }
        catch (Exception e)
        {
            MessageBox.Show("Could not start the WebView2 runtime.\n\n" + e.Message +
                "\n\nInstall it from https://developer.microsoft.com/microsoft-edge/webview2/", Text);
            Close();
            return;
        }
        var core = web.CoreWebView2;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;
        core.AddWebResourceRequestedFilter(Origin + "*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += OnResource;
        core.WebMessageReceived += OnMessage;
        // credits.js shows this under LICENSING & CREDITS
        await core.AddScriptToExecuteOnDocumentCreatedAsync(
            $"window.VRGSPLATT_VERSION = {JsonSerializer.Serialize(AppVersion)}; window.VRGSPLATT_BUILT = {JsonSerializer.Serialize(AppBuilt)};");
        core.Navigate(Origin + "index.html");
    }

    // ------------------------------------------------------------------ resources
    void OnResource(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var path = Uri.UnescapeDataString(new Uri(e.Request.Uri).AbsolutePath.TrimStart('/'));
        if (path == "video/frame") { OnVideoFrame(e); return; }
        var stream = OpenResource(path);
        var env = web.CoreWebView2.Environment;
        e.Response = stream == null
            ? env.CreateWebResourceResponse(null, 404, "Not Found", "")
            : env.CreateWebResourceResponse(stream, 200, "OK", $"Content-Type: {ContentType(path)}\nCache-Control: no-store");
    }

    /// The page's files (embedded web/) and the open model's frames (data/); shared by WebView2 and the VR server.
    Stream? OpenResource(string path)
    {
        Stream? stream = null;
        var mem = memData; var dir = dataDir;
        if (path.StartsWith("data/"))
        {
            var name = Path.GetFileName(path);
            if (mem != null) { if (mem.TryGetValue(name, out var bytes)) stream = new MemoryStream(bytes, false); }
            else if (dir != null && name.Length > 0)
            {
                var file = Path.Combine(dir, name);
                if (File.Exists(file)) stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
            }
        }
        else
        {
            if (Resources.Value.TryGetValue("web/" + (path.Length == 0 ? "index.html" : path), out var res))
                stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(res);
        }
        return stream;
    }

    // ------------------------------------------------------------------ VRGSPLATT SteamVR: WebXR page on localhost
    // WebXR needs a real browser (WebView2 has no immersive mode) and a secure context; http://localhost is one.
    // Edge/Chrome render through the active OpenXR runtime, so SteamVR must be set as the OpenXR runtime.
    HttpListener? vrServer;
    int vrPort;

    void OpenVR()
    {
        if (dataDir == null && memData == null) { Post(new { type = "error", message = "Open a model first, then press VR." }); return; }
        try { StartVrServer(); }
        catch (Exception ex) { Post(new { type = "error", message = "Could not start the VR page server: " + ex.Message }); return; }
        var url = $"http://localhost:{vrPort}/vr.html";
        bool ok = false;
        foreach (var exe in new[] { "msedge", "chrome" })
        {
            try { Process.Start(new ProcessStartInfo(exe, url) { UseShellExecute = true }); ok = true; break; } catch { }
        }
        if (!ok) try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); ok = true; } catch { }
        Post(new { type = "error", message = ok
            ? $"VR page opened: {url}\nStart SteamVR, then press ENTER VR there."
            : $"Open {url} in Edge or Chrome, start SteamVR, then press ENTER VR." });
    }

    void StartVrServer()
    {
        if (vrServer is { IsListening: true }) return;
        for (int port = 47815; port < 47835; port++)
        {
            var l = new HttpListener();
            l.Prefixes.Add($"http://localhost:{port}/");
            try { l.Start(); } catch (HttpListenerException) { l.Close(); continue; }
            vrServer = l; vrPort = port;
            new Thread(() => VrServe(l)) { IsBackground = true, Name = "VrServer" }.Start();
            return;
        }
        throw new Exception("no free port in 47815-47834");
    }

    void VrServe(HttpListener l)
    {
        while (l.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = l.GetContext(); } catch { return; }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var path = Uri.UnescapeDataString(ctx.Request.Url!.AbsolutePath.TrimStart('/'));
                    if (path.Length == 0) path = "vr.html";
                    using var s = OpenResource(path);
                    var res = ctx.Response;
                    res.AddHeader("Cache-Control", "no-store");
                    if (s == null) { res.StatusCode = 404; res.Close(); return; }
                    res.ContentType = ContentType(path);
                    if (s.CanSeek) res.ContentLength64 = s.Length;
                    s.CopyTo(res.OutputStream);
                    res.Close();
                }
                catch { try { ctx.Response.Abort(); } catch { } }
            });
        }
    }

    // manifest names keep the build's path separators ("web/fonts\x.ttf"), so index them by URL-style path
    static readonly Lazy<Dictionary<string, string>> Resources = new(() =>
        Assembly.GetExecutingAssembly().GetManifestResourceNames()
            .ToDictionary(n => n.Replace('\\', '/'), n => n, StringComparer.OrdinalIgnoreCase));

    static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".js" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".json" => "application/json",
        ".png" => "image/png",
        ".ttf" => "font/ttf",
        _ => "application/octet-stream",
    };

    // ------------------------------------------------------------------ page <-> host messages
    void Post(object msg) => web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(msg));

    void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        var m = JsonNode.Parse(e.WebMessageAsJson)!;
        var path = m["path"]?.GetValue<string>();
        if (m["type"]?.GetValue<string>() is "trainingScan" or "jobCancel" or "pull" or "train4d" or "trainRig" or "trainScan" or "revealCaptures" or "wifiFind" or "wifiPull" or "chooseCaptures")
        { OnTrainingMessage(m); return; }
        switch (m["type"]?.GetValue<string>())
        {
            case "ready":
                if (startPath != null && (IsSplatFile(startPath) ? OpenSplat(startPath) : Open(startPath))) break;
                SendLibrary();
                if (settings.LastOpened != null && Directory.Exists(settings.LastOpened)) Post(new { type = "lastOpened", path = settings.LastOpened });
                break;
            case "scan": SendLibrary(); break;
            case "addFolder": AddFolder(); break;
            case "removeFolder":
                settings.Roots.RemoveAll(r => string.Equals(r, path, StringComparison.OrdinalIgnoreCase));
                settings.Save(SettingsPath); SendLibrary(); break;
            case "open": if (path != null) { if (IsSplatFile(path)) OpenSplat(path); else Open(path); } break;
            case "openFile": OpenFileDialogAndLoad(); break;
            case "dropFiles":
                foreach (var f in e.AdditionalObjects?.OfType<CoreWebView2File>() ?? Enumerable.Empty<CoreWebView2File>())
                {
                    if (IsSplatFile(f.Path)) { OpenSplat(f.Path); break; }
                    if (Directory.Exists(f.Path)) { AddRoot(f.Path); break; }
                    Post(new { type = "error", message = $"{Path.GetFileName(f.Path)}: drop a .ply / .splat file or a dataset folder." });
                }
                break;
            case "forget":
                settings.Recent.RemoveAll(r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));
                settings.Save(SettingsPath); SendLibrary(); break;
            case "export": if (path != null) StartExport(path); break;
            case "cancelExport": try { export?.Kill(true); } catch { } break;
            case "reveal":
                if (path != null && File.Exists(path)) Process.Start("explorer.exe", $"/select,\"{path}\"");
                else if (path != null && Directory.Exists(path)) Process.Start("explorer.exe", $"\"{path}\"");
                break;
            case "videoStart": StartVideo(m["width"]!.GetValue<int>(), m["height"]!.GetValue<int>(), m["fps"]!.GetValue<int>()); break;
            case "videoEnd": EndVideo(false); break;
            case "videoCancel": EndVideo(true); break;
            case "fullscreen": SetFullscreen(!fullscreen); break;
            case "exitFullscreen": SetFullscreen(false); break;
            case "openVR": OpenVR(); break;
            case "copyText":
                try { Clipboard.SetText(m["text"]?.GetValue<string>() ?? ""); Post(new { type = "copied", ok = true }); }
                catch (Exception ex) { Post(new { type = "copied", ok = false, message = ex.Message }); }
                break;
        }
    }

    void SetFullscreen(bool on)
    {
        if (on == fullscreen) return;
        fullscreen = on;
        if (on)
        {
            preFullState = WindowState;
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Normal; // re-maximise so it covers the taskbar
            WindowState = FormWindowState.Maximized;
        }
        else
        {
            FormBorderStyle = FormBorderStyle.Sizable;
            WindowState = preFullState;
        }
        Post(new { type = "fullscreen", on });
    }

    void AddFolder()
    {
        using var dlg = new FolderBrowserDialog { Description = "Pick a dataset, or a folder of datasets (e.g. VRGSplatt\\datasets)", UseDescriptionForTitle = true };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        AddRoot(dlg.SelectedPath);
    }

    void AddRoot(string dir)
    {
        if (FindModel(dir) is { } ds && Scan(dir).Count == 1) { Open(ds); }
        else if (ScanSplat(dir) is { } ply) OpenSplat(ply);   // a SCAN dataset: open its newest splat
        if (!settings.Roots.Contains(dir, StringComparer.OrdinalIgnoreCase)) settings.Roots.Add(dir);
        settings.Save(SettingsPath);
        SendLibrary();
    }

    // ------------------------------------------------------------------ static splat files (.ply / .splat)
    static bool IsSplatFile(string p) => File.Exists(p) && Path.GetExtension(p).ToLowerInvariant() is ".ply" or ".splat";

    void OpenFileDialogAndLoad()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Open a Gaussian splat",
            Filter = "Gaussian splats (*.ply;*.splat)|*.ply;*.splat|All files (*.*)|*.*",
            InitialDirectory = settings.Recent.Count > 0 ? Path.GetDirectoryName(settings.Recent[0].Path) : null,
        };
        if (dlg.ShowDialog(this) == DialogResult.OK) OpenSplat(dlg.FileName);
    }

    bool OpenSplat(string file)
    {
        var token = ++loadToken;
        var name = Path.GetFileName(file);
        Post(new { type = "loadProgress", name, pct = 0.0 });
        var last = 0.0;
        Task.Run(() => SplatScene.Load(file, p =>
        {
            if (p - last < 0.02 && p < 1) return;
            last = p;
            BeginInvoke(() => { if (token == loadToken) Post(new { type = "loadProgress", name, pct = p }); });
        })).ContinueWith(t => BeginInvoke(() =>
        {
            if (token != loadToken) return;
            if (t.Exception != null)
            {
                var msg = t.Exception.InnerException?.Message ?? t.Exception.Message;
                Post(new { type = "loadFailed", message = $"Could not open {name}:\n{msg}" });
                return;
            }
            var s = t.Result;
            memData = new() { ["meta.json"] = JsonSerializer.SerializeToUtf8Bytes(StaticMeta(s, name)), ["f00000.bin"] = s.Texture };
            dataDir = null;
            openPath = file;
            settings.Recent.RemoveAll(r => string.Equals(r.Path, file, StringComparison.OrdinalIgnoreCase));
            settings.Recent.Insert(0, new RecentSplat { Path = file, Count = s.Count, Format = s.Format, Opened = DateTime.Now });
            if (settings.Recent.Count > 12) settings.Recent.RemoveRange(12, settings.Recent.Count - 12);
            settings.Save(SettingsPath);
            Text = $"{AppTitle}  —  {name}";
            Post(new { type = "opened", path = file, name, nonce = DateTime.Now.Ticks, headset = Headset(file) });
        }));
        return true;
    }

    /// <summary>meta.json for a static scene: one frame, a 10 s camera-path timeline, five orbit start views.</summary>
    static object StaticMeta(SplatScene s, string name)
    {
        // 3DGS / COLMAP scenes are y-down. Brush writes "Vertical axis: y" but keeps its COLMAP dataset's
        // y-down frame, so a SCAN splat opens upright with -Y up (it used to need U pressed five times)
        float[] up = s.UpHint == "z" ? new[] { 0f, 0f, 1f } : new[] { 0f, -1f, 0f };
        float[] f0 = Math.Abs(up[2]) > 0.5f ? new[] { 0f, 1f, 0f } : new[] { 0f, 0f, 1f };
        float[] r0 = { f0[1] * up[2] - f0[2] * up[1], f0[2] * up[0] - f0[0] * up[2], f0[0] * up[1] - f0[1] * up[0] };
        float dist = s.Radius * 1.7f;
        object View(string n, float[] h, double pitchDeg)
        {
            double p = pitchDeg * Math.PI / 180;
            var f = new float[3];
            for (int i = 0; i < 3; i++) f[i] = (float)(h[i] * Math.Cos(p) - up[i] * Math.Sin(p));
            var eye = new float[3];
            for (int i = 0; i < 3; i++) eye[i] = s.Center[i] - f[i] * dist;
            return new { name = n, eye, target = s.Center, up, fovY = 60.0 };
        }
        float[] Neg(float[] v) => new[] { -v[0], -v[1], -v[2] };
        var cameras = new[]
        {
            View("front", f0, 15), View("right", Neg(r0), 15), View("back", Neg(f0), 15), View("left", r0, 15), View("top", f0, 80),
        };
        return new
        {
            name, count = s.Count, texWidth = 2048, texHeight = s.TexHeight, frames = 1, fps = 30.0,
            @static = true, timeline = 300, format = s.Format, camera = cameras[0], cameras,
        };
    }

    // ------------------------------------------------------------------ MP4 export: page renders frames, Media Foundation encodes them
    void StartVideo(int width, int height, int fps)
    {
        if (video != null) { Post(new { type = "videoCancelled", message = "A video export is already running." }); return; }

        string dir, stem;
        if (openPath != null && File.Exists(openPath)) { dir = Path.GetDirectoryName(openPath)!; stem = Path.GetFileNameWithoutExtension(openPath); }
        else if (openPath != null) { dir = Path.Combine(openPath, "model", "videos"); stem = Path.GetFileName(openPath); }
        else { dir = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos); stem = "vrgsplatt"; }
        Directory.CreateDirectory(dir);
        using var dlg = new SaveFileDialog
        {
            Title = "Save camera-path video", Filter = "MP4 video (*.mp4)|*.mp4", InitialDirectory = dir,
            FileName = $"{stem}_path_{height}p_{DateTime.Now:yyyyMMdd_HHmmss}.mp4", OverwritePrompt = true,
        };
        // VRGSPLATT_VIDEO_OUT=<folder> skips the dialog (scripted tests)
        string path;
        var auto = Environment.GetEnvironmentVariable("VRGSPLATT_VIDEO_OUT");
        if (!string.IsNullOrEmpty(auto)) path = Path.Combine(auto, dlg.FileName);
        else if (dlg.ShowDialog(this) != DialogResult.OK) { Post(new { type = "videoCancelled" }); return; }
        else path = dlg.FileName;

        try { video = MfVideoWriter.Create(path, width, height, fps); }
        catch (Exception ex) { video = null; Post(new { type = "videoCancelled", message = "Could not start the video encoder: " + ex.Message }); return; }
        Post(new { type = "videoReady", path });
    }

    void OnVideoFrame(CoreWebView2WebResourceRequestedEventArgs e)
    {
        var env = web.CoreWebView2.Environment;
        var writer = video;
        if (writer == null || e.Request.Content == null)
        {
            e.Response = env.CreateWebResourceResponse(null, 409, "No video", "");
            return;
        }
        var body = new MemoryStream();
        e.Request.Content.CopyTo(body);
        var deferral = e.GetDeferral();
        writer.AppendAsync(body.GetBuffer(), (int)body.Length).ContinueWith(t => BeginInvoke(() =>
        {
            if (t.IsCompletedSuccessfully) e.Response = env.CreateWebResourceResponse(null, 200, "OK", "");
            else
            {
                // the page shows this text in its "Video export failed" message
                var why = "the video encoder stopped: " + (t.Exception?.InnerException?.Message ?? "unknown error");
                e.Response = env.CreateWebResourceResponse(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(why)), 500,
                                                           "Encoder stopped", "Content-Type: text/plain; charset=utf-8");
            }
            deferral.Complete();
        }));
    }

    void EndVideo(bool cancel)
    {
        var writer = video;
        if (writer == null) return;
        video = null;
        if (cancel) { writer.Cancel(); return; }
        var file = writer.Path;
        writer.FinishAsync().ContinueWith(t => BeginInvoke(() =>
        {
            var ok = t.IsCompletedSuccessfully && File.Exists(file);
            var msg = ok ? "" : (t.Exception?.InnerException?.Message ?? "The video was not written.");
            Post(new { type = "videoDone", ok, path = file, message = msg });
            if (ok) Process.Start("explorer.exe", $"/select,\"{file}\"");
        }));
    }

    // ------------------------------------------------------------------ library
    IEnumerable<string> Roots()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>(settings.Roots);
        // auto: a VRGSplatt\datasets folder near the exe or in the usual project location
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
            list.Add(Path.Combine(d.FullName, "VRGSplatt", "datasets"));
        list.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PROJECTS", "PICO GSPLAT", "desktop", "VRGSplatt", "datasets"));
        list.Add(DatasetsDir());   // where TRAINING puts SCANs (Documents\VRGSPLATT\datasets without the developer setup)
        foreach (var r in list)
            if (Directory.Exists(r) && seen.Add(Path.GetFullPath(r).TrimEnd('\\'))) yield return Path.GetFullPath(r).TrimEnd('\\');
    }

    /// <summary>A 4D dataset is a folder with model\cfg_args and a trained point_cloud.</summary>
    static string? FindModel(string dir)
    {
        foreach (var d in new[] { dir, Path.GetDirectoryName(dir), Path.GetDirectoryName(Path.GetDirectoryName(dir)) })
            if (d != null && File.Exists(Path.Combine(d, "model", "cfg_args")) && Directory.Exists(Path.Combine(d, "model", "point_cloud")))
                return d;
        return null;
    }

    static List<string> Scan(string root)
    {
        var found = new List<string>();
        if (FindModel(root) is { } self && self.Equals(root, StringComparison.OrdinalIgnoreCase)) { found.Add(root); return found; }
        try
        {
            foreach (var d in Directory.EnumerateDirectories(root))
                if (File.Exists(Path.Combine(d, "model", "cfg_args")) && Directory.Exists(Path.Combine(d, "model", "point_cloud")))
                    found.Add(d);
        }
        catch { }
        return found;
    }

    // ------------------------------------------------------------------ SCAN datasets (static splats from Brush)
    /// <summary>The newest splat of a SCAN dataset: export\*.ply, most training steps first (Brush writes
    /// export\splat_&lt;steps&gt;.ply), then the newest file.</summary>
    static string? ScanSplat(string ds)
    {
        var exp = Path.Combine(ds, "export");
        if (!Directory.Exists(exp)) return null;
        static int Steps(string p)
        {
            var m = System.Text.RegularExpressions.Regex.Match(Path.GetFileNameWithoutExtension(p), @"(\d+)$");
            return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : -1;
        }
        try
        {
            return Directory.EnumerateFiles(exp, "*.ply")
                .OrderByDescending(Steps).ThenByDescending(p => File.GetLastWriteTimeUtc(p)).FirstOrDefault();
        }
        catch { return null; }
    }

    /// <summary>SCAN datasets in a library root: the root itself, or its sub-folders, that have export\*.ply.</summary>
    static List<string> ScanDatasets(string root)
    {
        var found = new List<string>();
        if (ScanSplat(root) != null) { found.Add(root); return found; }
        if (FindModel(root) is { } self && self.Equals(root, StringComparison.OrdinalIgnoreCase)) return found;
        try { foreach (var d in Directory.EnumerateDirectories(root)) if (ScanSplat(d) != null) found.Add(d); }
        catch { }
        return found;
    }

    // ------------------------------------------------------------------ which headset captured a dataset
    /// <summary>"QUEST", "PICO", another maker's name, or "" (unknown) for a dataset folder, a model folder or a splat file inside
    /// &lt;dataset&gt;\export. Reads the dataset's transforms*.json ("source.pose_frame": Unity = Quest app,
    /// Pico = PICO app), else the capture's session.json ("device" / "pose_frame") in a captures folder near the datasets.</summary>
    static string Headset(string path)
    {
        try
        {
            var d = Directory.Exists(path) ? path : Path.GetDirectoryName(path) ?? path;
            if (Path.GetFileName(d) is "export" or "viewer") d = Path.GetDirectoryName(d) ?? d;
            if (Path.GetFileName(d).StartsWith("model", StringComparison.OrdinalIgnoreCase)) d = Path.GetDirectoryName(d) ?? d;   // <dataset>\model
            if (Path.GetFileName(d).StartsWith("rig_")) return "";   // two headsets: the RIG badge says so
            foreach (var t in new[] { "transforms.json", "transforms_train.json" })
                if (PoseFrameHeadset(HeadText(Path.Combine(d, t))) is { } h) return h;
            var session = Path.GetFileName(d);
            if (session.EndsWith("_4d")) session = session[..^3];
            var a = d;
            for (int i = 0; i < 4 && Path.GetDirectoryName(a) is { } up; i++)
            {
                a = up;
                var sj = Path.Combine(a, "captures", session, "session.json");
                if (File.Exists(sj)) return SessionHeadset(sj);
            }
            var own = Path.Combine(d, "session.json");
            return File.Exists(own) ? SessionHeadset(own) : "";
        }
        catch { return ""; }
    }

    static string SessionHeadset(string sessionJson)
    {
        var text = HeadText(sessionJson);
        var m = System.Text.RegularExpressions.Regex.Match(text, "\"device\"\\s*:\\s*\"([^\"]*)\"");
        if (m.Success && m.Groups[1].Value.Trim().Length > 0) return DeviceLabel(m.Groups[1].Value);
        return PoseFrameHeadset(text) ?? "";
    }

    /// <summary>Short headset label from a device / maker + model string: QUEST (Meta / Oculus), PICO, or the maker's
    /// own name for any other headset (Unity's deviceModel on Android is "&lt;manufacturer&gt; &lt;model&gt;").</summary>
    static string DeviceLabel(string device)
    {
        var d = device.Trim();
        if (d.Length == 0) return "";
        if (System.Text.RegularExpressions.Regex.IsMatch(d, "Quest|Oculus|Meta", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) return "QUEST";
        if (d.Contains("Pico", StringComparison.OrdinalIgnoreCase)) return "PICO";
        return d.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].ToUpperInvariant();
    }

    static string? PoseFrameHeadset(string text)
    {
        var m = System.Text.RegularExpressions.Regex.Match(text, "\"pose_frame\"\\s*:\\s*\"([^\"]*)\"");
        if (!m.Success) return null;
        return m.Groups[1].Value.ToLowerInvariant() switch { "unity" => "QUEST", "pico" => "PICO", _ => null };
    }

    /// <summary>The first 32 KB of a text file ("source" and "device" come before the long frame lists).</summary>
    static string HeadText(string path)
    {
        try
        {
            if (!File.Exists(path)) return "";
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buf = new byte[32 << 10];
            int n = fs.Read(buf, 0, buf.Length);
            return System.Text.Encoding.UTF8.GetString(buf, 0, n);
        }
        catch { return ""; }
    }

    /// <summary>Splat count and format from a .ply header (reads only the header).</summary>
    static (int count, string format) PlyInfo(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buf = new byte[16 << 10];
            int n = fs.Read(buf, 0, buf.Length);
            var head = System.Text.Encoding.ASCII.GetString(buf, 0, n);
            int end = head.IndexOf("end_header", StringComparison.Ordinal);
            if (end < 0) return (0, "PLY");
            int count = 0;
            var props = new HashSet<string>();
            foreach (var l in head[..end].Split('\n', '\r'))
            {
                var w = l.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (w.Length >= 3 && w[0] == "element" && w[1] == "vertex") int.TryParse(w[2], out count);
                if (w.Length >= 3 && w[0] == "property") props.Add(w[^1]);
            }
            return (count, props.Contains("packed_position") ? "COMPRESSED PLY" : props.Contains("scale_0") ? "3DGS PLY" : "POINT CLOUD");
        }
        catch { return (0, "PLY"); }
    }

    void SendLibrary()
    {
        var items = new List<LibItem>();
        var roots = Roots().ToList();
        foreach (var ds in roots.SelectMany(Scan).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var metaPath = Path.Combine(ds, "model", "viewer", "meta.json");
            JsonNode? meta = null;
            try { if (File.Exists(metaPath)) meta = JsonNode.Parse(File.ReadAllText(metaPath)); } catch { }
            var videos = Path.Combine(ds, "model", "videos");
            items.Add(new LibItem(
                path: ds,
                name: Path.GetFileName(ds),
                trained: File.GetLastWriteTime(Path.Combine(ds, "model", "cfg_args")).ToString("yyyy-MM-dd HH:mm"),
                exported: meta != null,
                frames: meta?["frames"]?.GetValue<int>() ?? 0,
                count: meta?["count"]?.GetValue<int>() ?? 0,
                fps: meta?["fps"]?.GetValue<double>() ?? 0,
                rig: Path.GetFileName(ds).StartsWith("rig_"),
                videos: Directory.Exists(videos) ? Directory.GetFiles(videos, "*.mp4").Length : 0,
                headset: Headset(ds)));
        }
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ds in roots.SelectMany(ScanDatasets).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (ScanSplat(ds) is not { } ply) continue;
            var (count, format) = PlyInfo(ply);
            listed.Add(ply);
            items.Add(new LibItem(ply, Path.GetFileName(ds), File.GetLastWriteTime(ply).ToString("yyyy-MM-dd HH:mm"), true, 1, count, 0, false, 0,
                kind: "scan", format: format, file: Path.GetFileName(ply), headset: Headset(ply)));
        }
        foreach (var r in settings.Recent.Where(r => !listed.Contains(r.Path)))
            items.Add(new LibItem(r.Path, Path.GetFileName(r.Path), r.Opened.ToString("yyyy-MM-dd HH:mm"), File.Exists(r.Path), 1, r.Count, 0, false, 0,
                kind: "splat", format: File.Exists(r.Path) ? r.Format : "FILE MISSING", headset: File.Exists(r.Path) ? Headset(r.Path) : ""));
        items.Sort((a, b) => string.Compare(b.trained, a.trained, StringComparison.Ordinal));
        Post(new { type = "library", items, roots, userRoots = settings.Roots, exporting = export is { HasExited: false } });
    }

    bool Open(string path)
    {
        var ds = FindModel(path) ?? path;
        var viewer = Path.Combine(ds, "model", "viewer");
        if (!File.Exists(Path.Combine(viewer, "meta.json")))
        {
            if (ScanSplat(path) is { } ply) return OpenSplat(ply);   // a SCAN dataset (TRAINING tab VIEW)
            Post(new { type = "error", message = $"{Path.GetFileName(ds)} has no exported frames yet. Use EXPORT in the library first." });
            return false;
        }
        loadToken++;
        dataDir = viewer;
        memData = null;
        openPath = ds;
        settings.LastOpened = ds;
        settings.Save(SettingsPath);
        Text = $"{AppTitle}  —  {Path.GetFileName(ds)}";
        Post(new { type = "opened", path = ds, name = Path.GetFileName(ds), nonce = DateTime.Now.Ticks, headset = Headset(ds) });
        return true;
    }

    // ------------------------------------------------------------------ export (runs the 4DGaussians venv)
    void StartExport(string ds)
    {
        if (export is { HasExited: false }) return;
        var python = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "tools", "4dgs", "venv", "Scripts", "python.exe");
        if (!File.Exists(python))
        {
            Post(new { type = "exportDone", path = ds, ok = false, message = $"4DGaussians Python not found at {python}" });
            return;
        }
        var script = Path.Combine(AppData, "export-4d-frames.py");
        using (var src = Assembly.GetExecutingAssembly().GetManifestResourceStream("export-4d-frames.py"))
        {
            if (src == null)
            {
                Post(new { type = "exportDone", path = ds, ok = false, message = "This build has no frame exporter: build the app with the VRGSPLATT pipeline tool (desktop\\VRGSplatt) next to it." });
                return;
            }
            using var dst = File.Create(script);
            src.CopyTo(dst);
        }

        var psi = new ProcessStartInfo(python)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-u");
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add(ds);
        psi.Environment["PYTHONUTF8"] = "1";
        var tail = new List<string>();
        export = new Process { StartInfo = psi, EnableRaisingEvents = true };
        void Line(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return;
            lock (tail) { tail.Add(s); if (tail.Count > 12) tail.RemoveAt(0); }
            var m = System.Text.RegularExpressions.Regex.Match(s, @"frame (\d+)/(\d+)");
            BeginInvoke(() => Post(m.Success
                ? new { type = "exportProgress", path = ds, done = int.Parse(m.Groups[1].Value), total = int.Parse(m.Groups[2].Value), line = s }
                : (object)new { type = "exportProgress", path = ds, done = -1, total = -1, line = s }));
        }
        export.OutputDataReceived += (_, a) => Line(a.Data);
        export.ErrorDataReceived += (_, a) => Line(a.Data);
        export.Exited += (_, _) =>
        {
            var ok = export.ExitCode == 0;
            string msg;
            lock (tail) msg = ok ? "Export finished" : string.Join("\n", tail.TakeLast(6));
            BeginInvoke(() => { Post(new { type = "exportDone", path = ds, ok, message = msg }); SendLibrary(); });
        };
        export.Start();
        export.BeginOutputReadLine();
        export.BeginErrorReadLine();
        Post(new { type = "exportProgress", path = ds, done = 0, total = 0, line = "Loading model…" });
    }
}

sealed record LibItem(string path, string name, string trained, bool exported, int frames, int count, double fps, bool rig, int videos,
    string kind = "4d", string format = "", string file = "", string headset = "");

sealed class RecentSplat
{
    public string Path { get; set; } = "";
    public int Count { get; set; }
    public string Format { get; set; } = "";
    public DateTime Opened { get; set; }
}

sealed class Settings
{
    public List<string> Roots { get; set; } = new();
    public string? LastOpened { get; set; }
    /// Where Wi-Fi / USB copies from the headset go (TRAINING › CAPTURES FOLDER); null = default.
    public string? CapturesFolder { get; set; }
    /// desktop\VRGSplatt (training scripts), located once when this exe is not inside the project.
    public string? ToolFolder { get; set; }
    /// COLMAP for SCAN training (colmap.exe), located once when it is not in a usual place.
    public string? ColmapPath { get; set; }
    public List<RecentSplat> Recent { get; set; } = new();

    public static Settings Load(string path)
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(path)) ?? new(); } catch { return new(); }
    }

    public void Save(string path)
    {
        try { File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true })); } catch { }
    }
}
