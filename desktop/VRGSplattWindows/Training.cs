// VRGSPLATT: TRAINING tab. Pulls captures from the headsets (vrgsplatt pull) and runs the VRGSplatt
// scripts on them: run-4d.ps1 for 4D clips (one headset, or two as a rig, with -Depth), run-pipeline.ps1
// -Train for SCANs (Brush). One job at a time; output goes to the page, progress from the training log.
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace VRGSplattWindows;

sealed partial class MainForm
{
    Process? job;
    string? jobName, jobDataset, jobLog;
    readonly List<string> jobTail = new();
    System.Windows.Forms.Timer? jobTimer;

    // ---- progress + time left for the whole job -------------------------------------------------------------
    // A job is a list of stages with rough durations (minutes). The script's "==> ..." lines say which stage is
    // running. Training stages replace their guess with the measured iteration rate from train.log.
    sealed class Stage { public string Key = ""; public double Minutes; public DateTime? Start, End; }
    List<Stage> plan = new();
    int stageIx = -1;
    string stageLabel = "STARTING";
    DateTime jobStart;
    int itDone, itTotal;             // iterations over both 4DGaussians passes (coarse 3000 + fine 14000)
    string itPsnr = "";
    double itRate;                   // iterations / s, smoothed
    (DateTime t, int done)? itLast;
    const int Coarse4D = 3000, Fine4D = 14000;

    static readonly (string key, string pattern)[] StageKeys =
    {
        ("pull", @"Pull"), ("prep", @"Prepare dataset"), ("build", @"Align|Build 4D|COLMAP"), ("depth", @"[Dd]epth"),
        ("train", @"Train"), ("render", @"Render"),
    };

    /// run-4d.ps1 stages. Dataset build (COLMAP) is skipped when the dataset already exists. Guesses from the
    /// 2026-11-29 runs: one PICO clip ~10 min build / 15 depth / 32 train; the two-headset rig about double.
    static List<Stage> Job4DPlan(string dataset, bool depth, bool rig)
    {
        var s = new List<(string, double)>();
        if (!File.Exists(Path.Combine(dataset, "transforms_train.json"))) s.Add(("build", rig ? 120 : 10));   // the 2026-11-29 rig COLMAP took ~2 h
        if (depth) s.Add(("depth", rig ? 16 : 8));
        s.Add(("train", rig ? 50 : 32));
        s.Add(("render", rig ? 8 : 4));
        return Plan(s.ToArray());
    }

    static List<Stage> Plan(params (string key, double min)[] s) => s.Select(x => new Stage { Key = x.key, Minutes = x.min }).ToList();

    void OnStageLine(string line)
    {
        var mm = Regex.Match(line, @"^==>\s*(.+)$");
        if (!mm.Success) return;
        var text = mm.Groups[1].Value.Trim();
        var key = StageKeys.FirstOrDefault(k => Regex.IsMatch(text, k.pattern)).key;
        if (key == null) return;
        int ix = plan.FindIndex(Math.Max(stageIx, 0), s => s.Key == key);
        if (ix < 0) return;
        var now = DateTime.Now;
        for (int i = Math.Max(stageIx, 0); i < ix; i++) { plan[i].Start ??= now; plan[i].End ??= now; }  // skipped stages
        plan[ix].Start ??= now;
        stageIx = ix;
        stageLabel = Regex.Replace(text, @"\s*\(.*$", "").ToUpperInvariant();
    }

    object ProgressMessage()
    {
        var now = DateTime.Now;
        double elapsed = (now - jobStart).TotalSeconds, left = 0;
        string detail = "";
        for (int i = 0; i < plan.Count; i++)
        {
            var s = plan[i];
            double est = s.Minutes * 60;
            if (s.Key == "train" && itRate > 0) est = (Coarse4D + Fine4D) / itRate + 60;   // measured
            if (s.End != null) continue;
            if (i == stageIx && s.Start != null)
            {
                double inStage = (now - s.Start.Value).TotalSeconds;
                if (s.Key == "train" && itDone > 0 && itRate > 0) left += (itTotal - itDone) / itRate;
                else left += Math.Max(est - inStage, Math.Min(60, est * 0.1));   // overdue: "about a minute"
            }
            else if (i > stageIx) left += est;
        }
        if (itTotal > 0 && stageIx >= 0 && plan[stageIx].Key == "train")
            detail = $"ITERATION {itDone:N0} / {itTotal:N0}" + (itPsnr != "" ? $"  ·  PSNR {itPsnr}" : "");
        else if (stageIx >= 0 && plan[stageIx].Key == "train") detail = "LOADING IMAGES INTO MEMORY";
        double pct = elapsed + left > 0 ? elapsed / (elapsed + left) : 0;
        return new { type = "jobProgress", pct = Math.Clamp(pct, 0, 0.99), elapsed, left, stage = stageLabel, detail,
                     step = Math.Max(stageIx, 0) + 1, steps = plan.Count };
    }

    static bool IsToolDir(string? p) => !string.IsNullOrWhiteSpace(p) && File.Exists(Path.Combine(p, "run-4d.ps1"));

    /// VRGSplatt tool folder, desktop\VRGSplatt (run-4d.ps1): the one located with the folder picker, else found
    /// by walking up from the exe (an exe built inside the project).
    string? ToolDir()
    {
        if (IsToolDir(settings.ToolFolder)) return settings.ToolFolder;
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var p = Path.Combine(d.FullName, "VRGSplatt");
            if (File.Exists(Path.Combine(p, "run-4d.ps1"))) return p;
            if (File.Exists(Path.Combine(d.FullName, "run-4d.ps1"))) return d.FullName;
        }
        // the usual project locations (as the Mac app looks), so a copy of the app elsewhere still finds it
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        foreach (var p in new[] { Path.Combine(docs, "PROJECTS", "PICO GSPLAT", "desktop", "VRGSplatt"), Path.Combine(docs, "VRGSPLATT", "desktop", "VRGSplatt") })
            if (IsToolDir(p)) return p;
        return null;
    }
    /// Where captures are kept: the folder picked with CAPTURES FOLDER, else <repo>\captures next to the tool
    /// folder (developer setup), else Documents\VRGSPLATT\captures. Wi-Fi and the capture list need only this.
    string CapturesDir()
    {
        if (!string.IsNullOrWhiteSpace(settings.CapturesFolder)) return settings.CapturesFolder!;
        if (ToolDir() is { } tools) return Path.GetFullPath(Path.Combine(tools, "..", "..", "captures"));
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "VRGSPLATT", "captures");
    }

    /// Where trained datasets go: <tool folder>\datasets (developer setup), else Documents\VRGSPLATT\datasets.
    /// It is one of the library's automatic folders (Roots), so trained splats show up there.
    string DatasetsDir() => ToolDir() is { } t ? Path.Combine(t, "datasets")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "VRGSPLATT", "datasets");

    // ---- tools bundled in the release zip (tools\ next to the exe), as the Mac app has them in Contents/Helpers:
    //      vrgsplatt.exe (pipeline tool) and brush_app.exe (Brush). COLMAP is installed once by the user.
    static string? Bundled(string exe) => File.Exists(Path.Combine(AppContext.BaseDirectory, "tools", exe)) ? Path.Combine(AppContext.BaseDirectory, "tools", exe) : null;
    static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static string? FirstFile(params string?[] paths) => paths.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p));
    static string? OnPath(params string[] names) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Where(d => d.Length > 0)
            .SelectMany(d => names.Select(n => Path.Combine(d, n))).FirstOrDefault(File.Exists);

    static string? BrushExe() => Bundled("brush_app.exe")
        ?? FirstFile(Environment.GetEnvironmentVariable("BRUSH_PATH"), Path.Combine(Home, "tools", "brush", "brush_app.exe"));

    string? ColmapExe()
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return FirstFile(settings.ColmapPath, Environment.GetEnvironmentVariable("COLMAP_PATH"),
                   Path.Combine(Home, "tools", "colmap", "bin", "colmap.exe"),
                   Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "COLMAP", "bin", "colmap.exe"),
                   Path.Combine(pf, "COLMAP", "bin", "colmap.exe"))
            ?? OnPath("colmap.exe", "COLMAP.bat");
    }

    /// COLMAP, asking for it once when it is not installed in a usual place (the Windows counterpart of the Mac's
    /// "brew install colmap"): it is ~0.8 GB with its own licences, so it is not bundled.
    string? ColmapOrAsk()
    {
        if (ColmapExe() is { } c) return c;
        var r = MessageBox.Show(this,
            "SCAN training needs COLMAP, a free program (BSD licence) that you install once.\n\n" +
            "1.  Download the Windows zip from  github.com/colmap/colmap/releases\n" +
            "     (the CUDA one for an NVIDIA graphics card, otherwise the no-CUDA one).\n" +
            "2.  Unzip it, for example to Documents\\COLMAP.\n" +
            "3.  Click OK and pick COLMAP.bat (or bin\\colmap.exe) in that folder.\n\n" +
            "VRGSPLATT remembers where it is.", "VRGSPLATT: COLMAP needed", MessageBoxButtons.OKCancel, MessageBoxIcon.Information);
        if (r != DialogResult.OK) return null;
        using var dlg = new OpenFileDialog { Title = "Pick COLMAP.bat or colmap.exe", Filter = "COLMAP|COLMAP.bat;colmap.exe|All programs|*.exe;*.bat" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return null;
        var pick = dlg.FileName;
        // COLMAP.bat only sets up paths and starts bin\colmap.exe; the exe runs the same and takes arguments reliably
        if (Path.GetFileName(pick).Equals("COLMAP.bat", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(Path.Combine(Path.GetDirectoryName(pick)!, "bin", "colmap.exe")))
            pick = Path.Combine(Path.GetDirectoryName(pick)!, "bin", "colmap.exe");
        settings.ColmapPath = pick;
        settings.Save(SettingsPath);
        return pick;
    }

    const string NoTools = "needs the VRGSplatt tool folder (desktop\\VRGSplatt, with run-4d.ps1). Wi-Fi copying works without it.";

    /// The tool folder, asking for it once (folder picker) when this exe is not inside the project, e.g. a copy on the Desktop.
    string? ToolDirOrAsk(string what)
    {
        if (ToolDir() is { } t) return t;
        if (MessageBox.Show(this,
                $"{what} runs on the VRGSPLATT developer setup: the project's desktop\\VRGSplatt folder (with run-4d.ps1), " +
                "4DGaussians and an NVIDIA graphics card.\n\n" +
                "This is not the tools folder next to the app (that one only has what SCAN training needs).\n\n" +
                "Click OK to pick the desktop\\VRGSplatt folder.",
                "VRGSPLATT: developer folder needed", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return null;
        using var dlg = new FolderBrowserDialog
        {
            Description = "Pick the project's desktop\\VRGSplatt folder (the one with run-4d.ps1)",
            UseDescriptionForTitle = true, ShowNewFolderButton = false,
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return null;
        var dir = dlg.SelectedPath;
        foreach (var c in new[] { Path.Combine(dir, "VRGSplatt"), Path.Combine(dir, "desktop", "VRGSplatt") })   // picked desktop\ or the project
            if (!IsToolDir(dir) && IsToolDir(c)) dir = c;
        if (!IsToolDir(dir))
        {
            MessageBox.Show(this, $"There is no run-4d.ps1 in\n{dir}\n\nPick the project's desktop\\VRGSplatt folder.", "VRGSPLATT", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return null;
        }
        // keep captures where they are: the default would otherwise move to the project's captures folder
        settings.CapturesFolder ??= CapturesDir();
        settings.ToolFolder = dir;
        settings.Save(SettingsPath);
        SendTraining();
        return dir;
    }

    void ChooseCapturesFolder()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "Choose where VRGSPLATT keeps captures copied from the headset",
            UseDescriptionForTitle = true, ShowNewFolderButton = true, InitialDirectory = CapturesDir(),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        settings.CapturesFolder = dlg.SelectedPath;
        settings.Save(SettingsPath);
        Post(new { type = "error", message = "Captures will be saved to " + dlg.SelectedPath });
        SendTraining();
    }
    static string AdbPath()
    {
        var sdk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk", "platform-tools", "adb.exe");
        return File.Exists(sdk) ? sdk : "adb";
    }

    static (string serial, string model)[] Headsets()
    {
        try
        {
            var psi = new ProcessStartInfo(AdbPath(), "devices -l") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using var p = Process.Start(psi)!;
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            return text.Split('\n').Skip(1).Select(l => l.Trim()).Where(l => l.Contains(" device "))
                .Select(l =>
                {
                    var serial = l.Split(' ', 2)[0];
                    var m = Regex.Match(l, @"model:(\S+)");
                    var model = m.Success ? m.Groups[1].Value : serial;
                    // the maker tells PICO / Quest / other headsets apart (model codes alone don't always)
                    return (serial, DeviceLabel(AdbProp(serial, "ro.product.manufacturer") + " " + model));
                }).ToArray();
        }
        catch { return Array.Empty<(string, string)>(); }
    }

    static string AdbProp(string serial, string prop)
    {
        try
        {
            var psi = new ProcessStartInfo(AdbPath()) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            foreach (var a in new[] { "-s", serial, "shell", "getprop", prop }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);
            return text.Trim();
        }
        catch { return ""; }
    }

    void SendTraining()
    {
        var tools = ToolDir();
        var caps = CapturesDir();
        var datasets = DatasetsDir();
        var sessions = new List<object>();
        if (Directory.Exists(caps))
            foreach (var d in Directory.EnumerateDirectories(caps).OrderByDescending(x => x))
            {
                var sj = Path.Combine(d, "session.json");
                if (!File.Exists(sj)) continue;
                JsonNode? s = null;
                try { s = JsonNode.Parse(File.ReadAllText(sj)); } catch { }
                var name = Path.GetFileName(d);
                string dev = DeviceLabel(s?["device"]?.GetValue<string>() ?? "") is { Length: > 0 } dl ? dl : "HEADSET";
                string mode = s?["mode"]?.GetValue<string>() ?? "scan";
                int images = 0;
                try { images = File.ReadLines(Path.Combine(d, "frames.jsonl")).Count(l => l.Length > 2); } catch { }
                var ds4 = Path.Combine(datasets, name + "_4d");
                var dsScan = Path.Combine(datasets, name);
                bool trained = Directory.Exists(Path.Combine(ds4, "model", "point_cloud"));
                bool exported = File.Exists(Path.Combine(ds4, "model", "viewer", "meta.json"));
                bool scanTrained = mode != "4d" && Directory.Exists(dsScan) &&
                                   Directory.EnumerateFiles(dsScan, "*.ply", SearchOption.AllDirectories).Any(f => f.Contains("brush", StringComparison.OrdinalIgnoreCase) || f.Contains("export", StringComparison.OrdinalIgnoreCase));
                sessions.Add(new
                {
                    name, path = d, device = dev, mode, images,
                    depth = File.Exists(Path.Combine(d, "depth", "depth.jsonl")),
                    clap = (s?["sync"]?["clap_unix_ns"]?.GetValue<long>() ?? 0) != 0,
                    trained = mode == "4d" ? trained : scanTrained,
                    // a trained SCAN is in the library too (its export\*.ply), so it gets VIEW like an exported 4D clip
                    exported = mode == "4d" ? exported : ScanSplat(dsScan) != null,
                    dataset = mode == "4d" ? ds4 : dsScan,
                });
            }
        var hs = Headsets().Select(h => new { h.serial, h.model }).ToArray();
        Post(new { type = "training", sessions, headsets = hs, captures = caps, tools = tools != null, busy = Busy, jobName });
    }

    /// Runs one job: the bundled vrgsplatt.exe, or (developer setup) a PowerShell script + its arguments.
    void StartJob(string name, string? dataset, string file, IEnumerable<string> args, bool exportAfter, List<Stage>? stages = null,
                  IDictionary<string, string>? env = null)
    {
        if (Busy) { Post(new { type = "error", message = "A job is already running." }); return; }
        var psi = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                                               WorkingDirectory = ToolDir() ?? AppContext.BaseDirectory };
        psi.Environment["VRGSPLATT_CAPTURES"] = CapturesDir();   // run-4d.ps1 / run-pipeline.ps1 read captures from here
        if (env != null) foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["PYTHONUTF8"] = "1";
        psi.Environment["NO_COLOR"] = "1";
        jobName = name; jobDataset = dataset;
        jobLog = dataset != null ? Path.Combine(dataset, "train.log") : null;
        lock (jobTail) jobTail.Clear();
        plan = stages ?? Plan(("run", 5)); stageIx = 0; plan[0].Start = DateTime.Now; stageLabel = "STARTING";
        jobStart = DateTime.Now; itDone = itTotal = 0; itPsnr = ""; itRate = 0; itLast = null;
        job = new Process { StartInfo = psi, EnableRaisingEvents = true };
        void Line(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return;
            s = Regex.Replace(s, @"\x1b\[[0-9;]*m", "").TrimEnd();
            lock (jobTail) { jobTail.Add(s); if (jobTail.Count > 200) jobTail.RemoveAt(0); }
            BeginInvoke(() => { OnStageLine(s.Trim()); Post(new { type = "jobLine", line = s }); });
        }
        job.OutputDataReceived += (_, a) => Line(a.Data);
        job.ErrorDataReceived += (_, a) => Line(a.Data);
        var started = DateTime.Now;
        job.Exited += (_, _) =>
        {
            int code = job.ExitCode;
            BeginInvoke(() =>
            {
                jobTimer?.Stop();
                bool ok = code == 0;
                var mins = (DateTime.Now - started).TotalMinutes;
                Post(new { type = "jobDone", name, ok, message = ok ? $"{name} finished in {mins:F0} min" : $"{name} failed (exit {code}) - see the log" });
                if (ok && exportAfter && dataset != null && Directory.Exists(Path.Combine(dataset, "model", "point_cloud"))) StartExport(dataset);
                SendTraining(); SendLibrary();
            });
        };
        job.Start();
        job.BeginOutputReadLine();
        job.BeginErrorReadLine();
        // training progress comes from train.log (the scripts draw it with carriage returns)
        jobTimer?.Stop();
        jobTimer = new System.Windows.Forms.Timer { Interval = 2000 };
        jobTimer.Tick += (_, _) => PollJobProgress();
        jobTimer.Start();
        Post(new { type = "jobStarted", name });
    }

    void PollJobProgress()
    {
        try { ReadIterations(); } catch { }
        Post(ProgressMessage());
    }

    void ReadIterations()
    {
        if (jobLog == null || !File.Exists(jobLog) || File.GetLastWriteTime(jobLog) < jobStart) return;   // old log from a previous run
        if (stageIx < 0 || plan[stageIx].Key != "train") return;
        using var fs = new FileStream(jobLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length > 4000) fs.Seek(-4000, SeekOrigin.End);
        var tail = new StreamReader(fs).ReadToEnd();
        var ms = Regex.Matches(tail, @"(\d+)/(\d+) \[[^\]]*\](?:[^\r\n]*psnr=([\d.]+))?");
        if (ms.Count == 0) return;
        var m = ms[^1];
        int d = int.Parse(m.Groups[1].Value), t = int.Parse(m.Groups[2].Value);
        // 4DGaussians: a coarse pass (3000) then the fine pass (14000) -> one count over both
        if (t == Fine4D) { d += Coarse4D; t = Coarse4D + Fine4D; }
        else if (t == Coarse4D) t = Coarse4D + Fine4D;
        if (m.Groups[3].Success) itPsnr = m.Groups[3].Value;
        var now = DateTime.Now;
        if (itLast is { } last && d > last.done)
        {
            double r = (d - last.done) / Math.Max((now - last.t).TotalSeconds, 0.5);
            itRate = itRate == 0 ? r : itRate * 0.85 + r * 0.15;
        }
        if (itLast == null || d != itLast.Value.done) itLast = (now, d);
        itDone = d; itTotal = t;
    }

    static string Pwsh()
    {
        foreach (var p in new[] { @"C:\Program Files\PowerShell\7\pwsh.exe" }) if (File.Exists(p)) return p;
        return "powershell.exe";
    }

    void OnTrainingMessage(JsonNode m)
    {
        var type = m["type"]!.GetValue<string>();
        // jobs that run the VRGSplatt scripts: find the tool folder, or ask for it once
        var vrg = Bundled("vrgsplatt.exe");
        var tools = type switch
        {
            // PULL and SCAN run the bundled vrgsplatt.exe when the app has it; 4D / RIG always need the developer setup
            "pull" or "trainScan" when vrg == null => ToolDirOrAsk(type == "pull" ? "PULL FROM HEADSETS" : "SCAN training"),
            "train4d" or "trainRig" => ToolDirOrAsk("4D / RIG training (NVIDIA GPU + 4DGaussians)"),
            _ => ToolDir(),
        };
        string Script(string s) => Path.Combine(tools!, s);
        switch (type)
        {
            case "trainingScan": SendTraining(); break;
            case "chooseCaptures": ChooseCapturesFolder(); break;
            case "jobCancel": try { job?.Kill(true); } catch { } try { wifiCts?.Cancel(); } catch { } break;
            case "wifiFind": WifiFind(m["address"]?.GetValue<string>()); break;
            case "wifiPull":
                WifiPull(m["host"]!.GetValue<string>(), m["port"]!.GetValue<int>(), m["code"]!.GetValue<string>(), m["name"]?.GetValue<string>() ?? "HEADSET");
                break;
            case "pull":
            {
                if (vrg == null && tools == null) break;
                var hs = Headsets();
                if (hs.Length == 0) { Post(new { type = "error", message = "No headset found. Plug it in, wake it and allow USB debugging." }); break; }
                static string Q(string s) => "'" + s.Replace("'", "''") + "'";   // PowerShell single-quoted string
                // one shell line: pull from every connected headset (PICO needs --device when the Quest is also plugged in)
                var tool = vrg != null ? $"& {Q(vrg)}" : "dotnet run -c Release --";
                var cmds = hs.Select(h => $"{tool} pull --out {Q(CapturesDir())}{(h.model == "QUEST" ? " --quest" : "")} --device {h.serial}");
                var adb = AdbPath();
                StartJob("Pull from " + string.Join(" + ", hs.Select(h => h.model)), null, Pwsh(),
                    new[] { "-NoProfile", "-Command", string.Join("; ", cmds) }, false, Plan(("pull", 3 * hs.Length)),
                    File.Exists(adb) ? new Dictionary<string, string> { ["ADB_PATH"] = adb } : null);
                break;
            }
            case "train4d":
            {
                if (tools == null) break;
                var s = m["session"]!.GetValue<string>();
                bool depth = m["depth"]?.GetValue<bool>() ?? true;
                var args = new List<string> { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Script("run-4d.ps1"), s };
                if (depth) args.Add("-Depth");
                var ds = Path.Combine(tools, "datasets", s + "_4d");
                StartJob($"4D {s}", ds, Pwsh(), args, true, Job4DPlan(ds, depth, rig: false));
                break;
            }
            case "trainRig":
            {
                if (tools == null) break;
                // sessions: [scanA, clipA, scanB, clipB] (first = reference)
                var ss = m["sessions"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray();
                bool depth = m["depth"]?.GetValue<bool>() ?? true;
                var args = new List<string> { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Script("run-4d.ps1"), "-Rig", "-Sessions", string.Join(",", ss) };
                if (depth) args.Add("-Depth");
                var ds = Path.Combine(tools, "datasets", $"rig_{ss[1]}_4d");
                StartJob($"RIG {ss[1]} + {ss[3]}", ds, Pwsh(), args, true, Job4DPlan(ds, depth, rig: true));
                break;
            }
            case "trainScan" when vrg != null:
            {
                // release app: prepare -> COLMAP -> Brush with the bundled tools (vrgsplatt scan-train)
                if (Busy) { Post(new { type = "error", message = "A job is already running." }); break; }
                var s = m["session"]!.GetValue<string>();
                var brush = BrushExe();
                if (brush == null) { Post(new { type = "error", message = "SCAN training: Brush (tools\\brush_app.exe) is missing from this copy of VRGSPLATT. Unzip the whole download again." }); break; }
                if (ColmapOrAsk() is not { } colmap) { Post(new { type = "error", message = "SCAN training needs COLMAP: see github.com/colmap/colmap/releases" }); break; }
                var ds = Path.Combine(DatasetsDir(), s);
                StartJob($"SCAN {s}", null, vrg, new[] { "scan-train", Path.Combine(CapturesDir(), s), "--out", ds, "--colmap", colmap, "--brush", brush }, false,
                    Plan(("prep", 3), ("build", 8), ("train", 30)));
                break;
            }
            case "trainScan":
            {
                if (tools == null) break;
                var s = m["session"]!.GetValue<string>();
                StartJob($"SCAN {s}", null, Pwsh(),
                    new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Script("run-pipeline.ps1"), s, "-SkipPull", "-Train" }, false,
                    Plan(("prep", 3), ("build", 8), ("train", 30)));
                break;
            }
            case "revealCaptures": Directory.CreateDirectory(CapturesDir()); Process.Start("explorer.exe", $"\"{CapturesDir()}\""); break;
        }
    }
}
