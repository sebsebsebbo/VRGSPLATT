using PicoSplat;

const string Usage = """
picosplat: PICO / Meta Quest headset capture -> Brush Gaussian splat

  picosplat deploy  <apk> [--package com.vrgsplatt.app]   install (camera permission granted) + launch
  picosplat logs    [--package ...]                           follow the capture app's [PicoCapture] log
  picosplat pull    [--package com.vrgsplatt.app] [--out captures] [--quest]
                    (--quest = Meta Quest app com.vrgsplatt.quest, pulled with adb)
  picosplat prepare <session-dir> [--out <dataset-dir>] [--drop-blurry 0.10] [--every 1]
                    [--flip] [--source pico|unity (default: session.json pose_frame)] [--axes auto|gl|cv] [--no-extrinsics]
                    [--seed-points 150000] [--seed-depth 6] [--world colmap|pico]
                    (--world colmap = Y-down, upright in Brush/SuperSplat; pico = headset Y-up)
  picosplat colmap  <dataset-dir> [--refine] [--colmap <path>]
  picosplat prepare4d <session-dir> [--out datasets/<session>_4d] [--test-every 25] [--skip-colmap] [--refine]
                    4D clip -> every frame + COLMAP-refined poses -> 4DGaussians (D-NeRF layout, time 0..1)
  picosplat prepare4d-rig <scanA> <clipA> <scanB> <clipB> [--out ...] [--offset-ms pico=40] [--max-scan 250]
                    two headsets: joint COLMAP of the scans aligns them, clips merged on one clock
  picosplat train   <dataset-dir> [--steps 30000] [--viewer] [--brush <path>]
  picosplat auto    [--package ...] [--refine] [--steps 30000]
                    pull -> newest session -> prepare -> colmap (if installed) -> train

Headset commands go through pico-cli (PICO_CLI_PATH) and fall back to adb (ADB_PATH).
Pass --device <id> to pick a headset (see `pico-cli device list`).
Other tools: --flag, then env vars COLMAP_PATH / BRUSH_PATH, then PATH.
""";

try
{
    if (args.Length == 0 || args[0] is "-h" or "--help" or "help") { Console.Write(Usage); return 0; }
    var a = new Args(args.Skip(1).ToArray());
    switch (args[0])
    {
        case "deploy": Deploy(a.Positional(0, "apk"), a); break;
        case "logs": Logs(a); break;
        case "pull": Pull(a); break;
        case "prepare": DoPrepare(a.Positional(0, "session-dir"), a); break;
        case "colmap": DoColmap(a.Positional(0, "dataset-dir"), a, required: true); break;
        case "prepare4d": DoPrepare4D(a.Positional(0, "session-dir"), a); break;
        case "prepare4d-rig": DoRig(a); break;
        case "selftest-sim3": SelfTestSim3(); break;
        case "train": Train(a.Positional(0, "dataset-dir"), a); break;
        case "auto": Auto(a); break;
        default: Console.Error.WriteLine($"unknown command '{args[0]}'\n"); Console.Write(Usage); return 2;
    }
    return 0;
}
catch (Exception e)
{
    Console.ForegroundColor = ConsoleColor.Red;
    Console.Error.WriteLine($"error: {e.Message}");
    Console.ResetColor();
    return 1;
}

static string Pkg(Args a) => a.Opt("package") ?? (a.Flag("quest") ? "com.vrgsplatt.quest" : "com.vrgsplatt.app");

// Android SDK adb first: a different adb version restarts the server and drops connected headsets.
static string? Adb(Args a) => Proc.Find(a.Opt("adb") ?? SdkAdb(), "ADB_PATH", "adb");
static string? SdkAdb()
{
    string p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Android", "Sdk", "platform-tools", OperatingSystem.IsWindows() ? "adb.exe" : "adb");
    return File.Exists(p) ? p : null;
}

/// adb serial of the connected Quest (or --device).
static string QuestSerial(Args a, string adb)
{
    if (a.Opt("device") is { } d) return d;
    var line = Proc.Capture(adb, "devices", "-l").Split('\n')
        .FirstOrDefault(l => l.Contains(" device ") && l.Contains("model:Quest", StringComparison.OrdinalIgnoreCase));
    return line?.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0]
        ?? throw new Exception("no Quest found in 'adb devices' (USB debugging on and allowed in the headset?)");
}

static string? PicoCli(Args a) => Proc.Find(a.Opt("pico-cli"), "PICO_CLI_PATH", "pico-cli");

static string[] WithDevice(Args a, params string[] args) =>
    a.Opt("device") is { } d ? args.Concat(new[] { "--device", d }).ToArray() : args;

static void Deploy(string apk, Args a)
{
    Log.Step("Installing capture app on headset");
    string cli = PicoCli(a) ?? throw new Exception("pico-cli not found (npm install -g @picoxr/pico-cli, or pass --pico-cli)");
    Proc.Run(cli, WithDevice(a, "app", "install", apk, "--replace", "--grant-permissions"));
    Proc.Run(cli, WithDevice(a, "app", "launch", Pkg(a)));
}

static void Logs(Args a)
{
    string cli = PicoCli(a) ?? throw new Exception("pico-cli not found (pass --pico-cli)");
    Proc.Run(cli, WithDevice(a, "app", "logcat", "--package", Pkg(a), "--regex", "PicoCapture", "--follow"));
}

static string Pull(Args a)
{
    Log.Step("Pulling captures from headset");
    string outDir = a.Opt("out") ?? "captures";
    Directory.CreateDirectory(outDir);
    string remote = $"/sdcard/Android/data/{Pkg(a)}/files/captures";

    bool quest = a.Flag("quest");
    string? cli = quest ? null : PicoCli(a);
    string? adb = cli == null ? Adb(a) : null;
    if (cli == null && adb == null) throw new Exception("neither pico-cli nor adb found");
    string[] adbDev = adb != null && (quest || a.Opt("device") != null) ? new[] { "-s", QuestSerial(a, adb) } : Array.Empty<string>();

    string listing = cli != null
        ? Proc.Capture(cli, WithDevice(a, "files", "ls", remote))
        : Proc.Capture(adb!, adbDev.Concat(new[] { "shell", "ls", remote }).ToArray());
    // Session folders are named yyyyMMdd_HHmmss; ignore anything else in the listing.
    var sessions = System.Text.RegularExpressions.Regex.Matches(listing, @"\b\d{8}_\d{6}\b")
        .Select(m => m.Value).Distinct().OrderBy(x => x).ToList();
    if (sessions.Count == 0) throw new Exception($"no sessions in {remote}");

    foreach (var s in sessions)
    {
        string local = Path.Combine(outDir, s);
        if (File.Exists(Path.Combine(local, "frames.jsonl"))) { Log.Info($"{s}: already pulled"); continue; }
        if (cli != null)
        {
            Proc.Run(cli, WithDevice(a, "files", "pull", $"{remote}/{s}", local, "--replace"));
            // Tolerate either "pull into" or "pull as" semantics.
            string nested = Path.Combine(local, s);
            if (Directory.Exists(nested) && !File.Exists(Path.Combine(local, "frames.jsonl")))
            {
                foreach (var e in Directory.EnumerateFileSystemEntries(nested))
                    Directory.Move(e, Path.Combine(local, Path.GetFileName(e)));
                Directory.Delete(nested);
            }
        }
        else Proc.Run(adb!, adbDev.Concat(new[] { "pull", $"{remote}/{s}", outDir }).ToArray());
    }
    return Path.Combine(outDir, sessions[^1]);
}

/// "unity" for Quest sessions (session.json "pose_frame"), "pico" for PICO ones.
static string SessionPoseFrame(string session)
{
    try
    {
        var j = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(session, "session.json")));
        if (j?["pose_frame"]?.GetValue<string>() is { } f) { Log.Info($"pose frame from session.json: {f}"); return f; }
    }
    catch { }
    return "pico";
}

static string DoPrepare(string session, Args a)
{
    Log.Step($"Preparing dataset from {session}");
    string output = a.Opt("out") ?? Path.Combine("datasets", Path.GetFileName(Path.TrimEndingDirectorySeparator(session)));
    Prepare.Run(new PrepareOptions(
        Session: session,
        Output: output,
        DropBlurry: a.Double("drop-blurry", 0.10),
        Every: (int)a.Double("every", 1),
        Flip: a.Flag("flip"),
        Source: Enum.Parse<SourceFrame>(a.Opt("source") ?? SessionPoseFrame(session), true),
        Axes: Enum.Parse<CamAxes>(a.Opt("axes") ?? "auto", true),
        UseExtrinsics: !a.Flag("no-extrinsics"),
        SeedPoints: (int)a.Double("seed-points", 150_000),
        SeedMaxDepth: a.Double("seed-depth", 6.0),
        World: Enum.Parse<WorldUp>(a.Opt("world") ?? "colmap", true)));
    return output;
}

static void DoColmap(string dataset, Args a, bool required)
{
    string? colmap = Proc.Find(a.Opt("colmap"), "COLMAP_PATH", "colmap", "COLMAP");
    if (colmap == null)
    {
        if (required) throw new Exception("COLMAP not found (pass --colmap or set COLMAP_PATH)");
        Log.Warn("COLMAP not found: training from the ray-sampled seed points (install COLMAP for sharper results)");
        return;
    }
    Log.Step("Triangulating seed points with COLMAP");
    Colmap.Run(dataset, colmap, a.Flag("refine"));
}

/// 4D clip -> datasets/<session> (every frame, COLMAP-refined poses) -> datasets/<session>_4d (4DGaussians layout).
static void DoPrepare4D(string session, Args a)
{
    string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(session));
    string baseDir = a.Opt("base") ?? Path.Combine("datasets", name);
    string output = a.Opt("out") ?? Path.Combine("datasets", name + "_4d");
    if (!a.Flag("skip-colmap"))
    {
        Log.Step($"Preparing every frame of {session} (no blur filter: a 4D clip needs every time step)");
        Prepare.Run(new PrepareOptions(
            Session: session, Output: baseDir, DropBlurry: 0, Every: 1, Flip: a.Flag("flip"),
            Source: Enum.Parse<SourceFrame>(a.Opt("source") ?? SessionPoseFrame(session), true),
            SeedPoints: 150_000, World: WorldUp.Colmap));
        string colmap = Proc.Find(a.Opt("colmap"), "COLMAP_PATH", "colmap", "COLMAP")
            ?? throw new Exception("COLMAP not found (pass --colmap or set COLMAP_PATH)");
        // No bundle adjustment by default: a 4D clip has little camera motion and a moving subject,
        // so BA is ill-conditioned (it diverged on the first clip). Headset poses + triangulation only.
        bool refine = a.Flag("refine");
        Log.Step($"Triangulating points with COLMAP{(refine ? " + refining poses" : " (headset poses kept)")}");
        Colmap.Run(baseDir, colmap, refine);
    }
    Log.Step("Writing 4DGaussians dataset");
    Prepare4D.Run(baseDir, output, testEvery: (int)a.Double("test-every", 25), pointPercentile: a.Double("point-percentile", 98));
}

/// prepare4d-rig <scanA> <clipA> <scanB> <clipB> ...  (first headset = reference frame)
static void DoRig(Args a)
{
    var rigs = new List<Rig4D.Rig>();
    for (int i = 0; ; i += 2)
    {
        string? scan = a.TryPositional(i), clip = a.TryPositional(i + 1);
        if (scan == null) break;
        if (clip == null) throw new Exception("give sessions in pairs: <scan> <4d clip> per headset");
        rigs.Add(new Rig4D.Rig(scan, clip));
    }
    if (rigs.Count < 2) throw new Exception("need at least two headsets: prepare4d-rig <scanA> <clipA> <scanB> <clipB>");
    string colmap = Proc.Find(a.Opt("colmap"), "COLMAP_PATH", "colmap", "COLMAP") ?? throw new Exception("COLMAP not found");
    var offsets = new Dictionary<string, double>();
    foreach (var kv in (a.Opt("offset-ms") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
    {
        var p = kv.Split('=');
        offsets[p[0]] = double.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture);
    }
    string output = a.Opt("out") ?? Path.Combine("datasets", "rig_" + Path.GetFileName(Path.TrimEndingDirectorySeparator(rigs[0].Clip)) + "_4d");
    Rig4D.Run(rigs, output, colmap, (int)a.Double("max-scan", 250), offsets,
        testEvery: (int)a.Double("test-every", 25), pointPercentile: a.Double("point-percentile", 98));
}

static void SelfTestSim3()
{
    var rnd = new Random(1);
    double ang = 0.7; var ax = new[] { 0.3, 0.8, -0.5 }; double n = Math.Sqrt(ax.Sum(v => v * v)); ax = ax.Select(v => v / n).ToArray();
    double s = Math.Sin(ang / 2);
    var truth = Mat4.FromPose(new[] { 1.5, -2.0, 0.7 }, new[] { ax[0] * s, ax[1] * s, ax[2] * s, Math.Cos(ang / 2) });
    var A = Enumerable.Range(0, 50).Select(_ => new[] { rnd.NextDouble() * 4, rnd.NextDouble() * 2, rnd.NextDouble() * 4 }).ToList();
    var B = A.Select(p => { var x = new double[3]; for (int i = 0; i < 3; i++) x[i] = 2.5 * (truth[i, 0] * p[0] + truth[i, 1] * p[1] + truth[i, 2] * p[2]) + truth[i, 3]; return x; }).ToList();
    var fit = Sim3.Fit(A, B);
    double err = A.Zip(B, (p, q) => Math.Sqrt(fit.Apply(p).Zip(q, (u, v) => (u - v) * (u - v)).Sum())).Max();
    var round = fit.Inverse().Then(fit);
    double idErr = A.Max(p => Math.Sqrt(round.Apply(p).Zip(p, (u, v) => (u - v) * (u - v)).Sum()));
    Console.WriteLine($"sim3 fit: scale {fit.Scale:F6} (expect 2.5), max error {err:E2}, inverse round-trip {idErr:E2}");
    if (err > 1e-6 || Math.Abs(fit.Scale - 2.5) > 1e-6 || idErr > 1e-9) throw new Exception("sim3 self-test FAILED");
}

static void Train(string dataset, Args a)
{
    Log.Step("Training with Brush");
    string brush = Proc.Find(a.Opt("brush"), "BRUSH_PATH", "brush_app", "brush-app", "brush")
        ?? throw new Exception("Brush not found: download it from https://github.com/ArthurBrussee/brush/releases and pass --brush or set BRUSH_PATH");
    string steps = a.Opt("steps") ?? "30000";
    var args = new List<string>
    {
        Path.GetFullPath(dataset),
        "--total-steps", steps, // Brush v0.3.0 name (main branch renamed it --total-train-iters)
        "--export-every", steps,
        "--export-path", Path.GetFullPath(Path.Combine(dataset, "export")),
        "--export-name", "splat_{iter}.ply",
        "--max-resolution", a.Opt("max-resolution") ?? "2048",
    };
    if (a.Flag("viewer")) args.Add("--with-viewer");
    Proc.Run(brush, args.ToArray());
    Log.Info($"splat written to {Path.Combine(dataset, "export")}");
}

static void Auto(Args a)
{
    string session = Pull(a);
    string dataset = DoPrepare(session, a);
    DoColmap(dataset, a, required: false);
    Train(dataset, a);
}

sealed class Args
{
    readonly List<string> pos = new();
    readonly Dictionary<string, string?> opts = new();

    public Args(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--")) { pos.Add(args[i]); continue; }
            string k = args[i][2..];
            bool hasValue = i + 1 < args.Length && !args[i + 1].StartsWith("--");
            opts[k] = hasValue ? args[++i] : null;
        }
    }

    public string Positional(int i, string name) =>
        i < pos.Count ? pos[i] : throw new Exception($"missing <{name}>");
    public string? TryPositional(int i) => i < pos.Count ? pos[i] : null;
    public string? Opt(string k) => opts.TryGetValue(k, out var v) ? v : null;
    public bool Flag(string k) => opts.ContainsKey(k);
    public double Double(string k, double def) =>
        Opt(k) is { } v ? double.Parse(v, System.Globalization.CultureInfo.InvariantCulture) : def;
}
