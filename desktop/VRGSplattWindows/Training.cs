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

    /// VRGSplatt tool folder, desktop\VRGSplatt (run-4d.ps1): next to this app's project folder, found by walking up from the exe.
    static string? ToolDir()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            var p = Path.Combine(d.FullName, "VRGSplatt");
            if (File.Exists(Path.Combine(p, "run-4d.ps1"))) return p;
            if (File.Exists(Path.Combine(d.FullName, "run-4d.ps1"))) return d.FullName;
        }
        return null;
    }
    static string CapturesDir(string tools) => Path.GetFullPath(Path.Combine(tools, "..", "..", "captures"));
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
        if (tools == null) { Post(new { type = "training", error = "VRGSplatt tool folder (desktop\\VRGSplatt, with run-4d.ps1) not found next to this app.", sessions = Array.Empty<object>(), headsets = Array.Empty<object>() }); return; }
        var caps = CapturesDir(tools);
        var datasets = Path.Combine(tools, "datasets");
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
                bool trained = Directory.Exists(Path.Combine(ds4, "model", "point_cloud"));
                bool exported = File.Exists(Path.Combine(ds4, "model", "viewer", "meta.json"));
                bool scanTrained = mode != "4d" && Directory.Exists(Path.Combine(datasets, name)) &&
                                   Directory.EnumerateFiles(Path.Combine(datasets, name), "*.ply", SearchOption.AllDirectories).Any(f => f.Contains("brush", StringComparison.OrdinalIgnoreCase) || f.Contains("export", StringComparison.OrdinalIgnoreCase));
                sessions.Add(new
                {
                    name, path = d, device = dev, mode, images,
                    depth = File.Exists(Path.Combine(d, "depth", "depth.jsonl")),
                    clap = (s?["sync"]?["clap_unix_ns"]?.GetValue<long>() ?? 0) != 0,
                    trained = mode == "4d" ? trained : scanTrained,
                    // a trained SCAN is in the library too (its export\*.ply), so it gets VIEW like an exported 4D clip
                    exported = mode == "4d" ? exported : ScanSplat(Path.Combine(datasets, name)) != null,
                    dataset = mode == "4d" ? ds4 : Path.Combine(datasets, name),
                });
            }
        var hs = Headsets().Select(h => new { h.serial, h.model }).ToArray();
        Post(new { type = "training", sessions, headsets = hs, captures = caps, busy = Busy, jobName });
    }

    /// Runs one VRGSplatt job. args = PowerShell script + its arguments, or "dotnet" commands for pull.
    void StartJob(string name, string? dataset, string file, IEnumerable<string> args, bool exportAfter, List<Stage>? stages = null)
    {
        if (Busy) { Post(new { type = "error", message = "A job is already running." }); return; }
        var tools = ToolDir();
        if (tools == null) { Post(new { type = "error", message = "VRGSplatt tool folder (desktop\\VRGSplatt) not found." }); return; }
        var psi = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = tools };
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
        var tools = ToolDir();
        string Script(string s) => Path.Combine(tools!, s);
        switch (m["type"]!.GetValue<string>())
        {
            case "trainingScan": SendTraining(); break;
            case "jobCancel": try { job?.Kill(true); } catch { } try { wifiCts?.Cancel(); } catch { } break;
            case "wifiFind": WifiFind(m["address"]?.GetValue<string>()); break;
            case "wifiPull":
                WifiPull(m["host"]!.GetValue<string>(), m["port"]!.GetValue<int>(), m["code"]!.GetValue<string>(), m["name"]?.GetValue<string>() ?? "HEADSET");
                break;
            case "pull":
            {
                if (tools == null) break;
                var hs = Headsets();
                if (hs.Length == 0) { Post(new { type = "error", message = "No headset found. Plug it in, wake it and allow USB debugging." }); break; }
                // one shell line: pull from every connected headset (PICO needs --device when the Quest is also plugged in)
                var cmds = hs.Select(h => h.model == "QUEST"
                    ? $"dotnet run -c Release -- pull --out '{CapturesDir(tools)}' --quest --device {h.serial}"
                    : $"dotnet run -c Release -- pull --out '{CapturesDir(tools)}' --device {h.serial}");
                StartJob("Pull from " + string.Join(" + ", hs.Select(h => h.model)), null, Pwsh(),
                    new[] { "-NoProfile", "-Command", string.Join("; ", cmds) }, false, Plan(("pull", 3 * hs.Length)));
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
            case "trainScan":
            {
                if (tools == null) break;
                var s = m["session"]!.GetValue<string>();
                StartJob($"SCAN {s}", null, Pwsh(),
                    new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Script("run-pipeline.ps1"), s, "-SkipPull", "-Train" }, false,
                    Plan(("prep", 3), ("build", 8), ("train", 30)));
                break;
            }
            case "revealCaptures": if (tools != null) Process.Start("explorer.exe", $"\"{CapturesDir(tools)}\""); break;
        }
    }
}
