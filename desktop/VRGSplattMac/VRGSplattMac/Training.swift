// VRGSPLATT macOS: TRAINING tab. Port of desktop/VRGSplattWindows/Training.cs.
// Lists captures, copies them from headsets (WI-FI, or PULL over USB with the bundled vrgsplatt) and trains SCANs
// (Scripts/scan-train.sh: prepare -> COLMAP -> Brush, the run-pipeline.ps1 -Train steps). 4D clips and two-headset rigs
// need 4DGaussians + CUDA, so they are trained on the Windows PC. One job at a time; each runs under Scripts/job-guard.sh
// so it stops if the app goes away, and the Mac is kept awake while it runs.
import AppKit

final class TrainingState {
    final class Stage {
        let key: String; let minutes: Double; var start: Date?; var end: Date?
        init(_ key: String, _ minutes: Double) { self.key = key; self.minutes = minutes }
    }
    var job: Process?
    var jobName: String?
    var jobDataset: String?
    var jobLog: String?
    var tail: [String] = []
    var timer: Timer?
    var wifi: WifiTransfer?                // a Wi-Fi copy in progress (TRAINING › WI-FI)
    var wifiTask: Task<Void, Never>?
    var activity: NSObjectProtocol?        // keeps the Mac from idle-sleeping while a job runs
    var trainDetail = ""                   // shown during a "train" stage that has no live count (Brush prints none)
    // COLMAP's own progress lines while the "build" stage runs: "Processed file [i/N]", "Processing block [i/n, j/n]"
    var sub = (label: "", done: 0, total: 0)
    var subFirst: (t: Date, done: Int)?
    var matchSeconds = 0.0, finishSeconds = 0.0   // the SCAN estimate's matching and triangulation/refinement parts
    // progress + time left for the whole job: a list of stages with rough durations (minutes). The script's
    // "==> ..." lines say which stage is running; training stages use the measured iteration rate from train.log.
    var plan: [Stage] = []
    var stageIx = -1
    var stageLabel = "STARTING"
    var jobStart = Date()
    var itDone = 0, itTotal = 0
    var itPsnr = ""
    var itRate = 0.0
    var itLast: (t: Date, done: Int)?
    static let coarse4D = 3000, fine4D = 14000

    static let stageKeys: [(key: String, pattern: String)] = [
        ("pull", "Pull"), ("prep", "Prepare dataset"), ("build", "Align|Build 4D|COLMAP"), ("depth", "[Dd]epth"),
        ("train", "Train"), ("render", "Render"),
    ]
    static func plan(_ s: (String, Double)...) -> [Stage] { s.map { Stage($0.0, $0.1) } }

    /// SCAN on a Mac, from measurements on Apple Silicon (COLMAP runs on the CPU): prepare a few seconds; COLMAP
    /// ~0.2 s per photo to find features, then ~40 s per 50×50 block of exhaustive matching (sequential matching
    /// above 400 photos), then ~3 min to triangulate and refine; Brush ~0.1 s per step. 25 % of frames are dropped as blurry.
    static func scanPlanMac(frames: Int, steps: Int = 50_000) -> (plan: [Stage], match: Double, finish: Double) {
        let n = max(1, Int(Double(frames) * 0.75))
        let blocks = (Double(n) / 50).rounded(.up)
        let match = n <= 400 ? blocks * blocks * 40 : Double(n) * 30 * 0.016
        let finish = 180.0
        let build = (Double(n) * 0.2 + match + finish) / 60
        return (plan(("prep", 0.5), ("build", build), ("train", Double(steps) * 0.1 / 60)), match, finish)
    }
}

private func matches(_ s: String, _ pattern: String) -> Bool { s.range(of: pattern, options: .regularExpression) != nil }
private func firstMatch(_ s: String, _ pattern: String) -> [String]? {
    guard let re = try? NSRegularExpression(pattern: pattern),
          let m = re.firstMatch(in: s, range: NSRange(s.startIndex..., in: s)) else { return nil }
    return (0..<m.numberOfRanges).map { m.range(at: $0).location == NSNotFound ? "" : (s as NSString).substring(with: m.range(at: $0)) }
}
extension String { var nonEmpty: String? { isEmpty ? nil : self } }

/// Shell-quotes a string for /bin/sh.
private func sq(_ s: String) -> String { "'" + s.replacingOccurrences(of: "'", with: "'\\''") + "'" }

extension MainController {
    // ------------------------------------------------------------------ locations
    /// The VRGSplatt tool folder, desktop/VRGSplatt (run-pipeline.ps1 / run-4d.ps1). Looked for above the app, next to the library roots
    /// (…/VRGSplatt/datasets), in the usual project locations, or set with VRGSPLATT_TOOL_DIR.
    func toolDir() -> String? {
        func isToolDir(_ d: String) -> Bool {
            Library.exists(Library.join(d, "run-pipeline.ps1")) || Library.exists(Library.join(d, "run-4d.ps1"))
        }
        var cands: [String] = []
        if let env = ProcessInfo.processInfo.environment["VRGSPLATT_TOOL_DIR"] { cands.append(env) }
        var d = Bundle.main.bundlePath
        while true {
            cands.append(Library.join(d, "VRGSplatt")); cands.append(d)
            let p = Library.parent(d); if p == d || p.isEmpty { break }; d = p
        }
        for r in Library.roots(settings) {
            cands.append(Library.parent(r)); cands.append(Library.parent(Library.parent(r)))
            cands.append(Library.join(r, "desktop", "VRGSplatt"))
        }
        let docs = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0].path
        cands.append(Library.join(docs, "PROJECTS", "PICO GSPLAT", "desktop", "VRGSplatt"))
        cands.append(Library.join(docs, "VRGSPLATT", "desktop", "VRGSplatt"))
        cands.append(Library.join(docs, "VRGSPLATT", "VRGSplatt"))
        return cands.map { ($0 as NSString).standardizingPath }.first(where: isToolDir)
    }

    func capturesDir(_ tools: String) -> String { (Library.join(tools, "..", "..", "captures") as NSString).standardizingPath }

    /// Where captures live. Only PULL and SCAN training need the tool folder, so listing captures and WI-FI work without
    /// it: <repo>/captures next to the tool folder when it is there, else in the repository the app sits in (found by
    /// walking up to a folder with desktop/VRGSplattMac or desktop/VRGSplattWindows), else ~/Documents/VRGSPLATT/captures.
    /// Where trained datasets go: <tool folder>/datasets, else desktop/VRGSplatt/datasets in the repository the captures
    /// are in, else ~/Documents/VRGSPLATT/datasets. Each is one of the library's automatic folders, so results appear there.
    func datasetsFolder(tools: String? = nil, captures: String? = nil) -> String {
        if let t = tools ?? toolDir() { return Library.join(t, "datasets") }
        let caps = captures ?? capturesFolder()
        let repo = Library.parent(caps)
        if Library.isDir(Library.join(repo, "desktop")) { return Library.join(repo, "desktop", "VRGSplatt", "datasets") }
        let docs = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0].path
        return Library.join(docs, "VRGSPLATT", "datasets")
    }

    func capturesFolder(tools: String? = nil) -> String {
        if let t = tools ?? toolDir() { return capturesDir(t) }
        var d = Bundle.main.bundlePath
        while true {
            let p = Library.parent(d); if p == d || p.isEmpty { break }; d = p
            if Library.isDir(Library.join(d, "desktop", "VRGSplattMac")) || Library.isDir(Library.join(d, "desktop", "VRGSplattWindows")) {
                return Library.join(d, "captures")
            }
        }
        let docs = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0].path
        return Library.join(docs, "VRGSPLATT", "captures")
    }

    static func headsets() -> [(serial: String, model: String)] {
        guard let adb = Tools.adb(), let text = Tools.capture(adb, ["devices", "-l"]) else { return [] }
        return text.split(separator: "\n").dropFirst().map { $0.trimmingCharacters(in: .whitespaces) }
            .filter { $0.contains(" device ") }
            .map { l in
                let serial = String(l.split(separator: " ", maxSplits: 1)[0])
                let model = firstMatch(l, "model:(\\S+)")?[1] ?? serial
                // the maker tells PICO / Quest / other headsets apart (model codes alone don't always)
                let maker = Tools.capture(adb, ["-s", serial, "shell", "getprop", "ro.product.manufacturer"], timeout: 3)?
                    .trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
                return (serial, Library.deviceLabel("\(maker) \(model)"))
            }
    }

    // ------------------------------------------------------------------ the session list
    func sendTraining() {
        let tools = toolDir()
        let caps = capturesFolder(tools: tools)
        let datasets = datasetsFolder(tools: tools, captures: caps)
        let busy = isBusy
        let jobName = training.jobName
        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            guard let self else { return }
            var sessions: [[String: Any]] = []
            let fm = FileManager.default
            let dirs = ((try? fm.contentsOfDirectory(atPath: caps)) ?? []).map { Library.join(caps, $0) }.sorted(by: >)
            for d in dirs {
                let sj = Library.join(d, "session.json")
                guard Library.exists(sj) else { continue }
                let s = (try? Data(contentsOf: URL(fileURLWithPath: sj))).flatMap { try? JSONSerialization.jsonObject(with: $0) as? [String: Any] }
                let name = Library.name(d)
                let dev = Library.deviceLabel(s?["device"] as? String ?? "").nonEmpty ?? "HEADSET"
                let mode = s?["mode"] as? String ?? "scan"
                var images = 0
                if let data = try? Data(contentsOf: URL(fileURLWithPath: Library.join(d, "frames.jsonl"))) {
                    images = data.split(separator: 0x0A).filter { $0.count > 2 }.count
                }
                let ds4 = Library.join(datasets, name + "_4d")
                let trained4 = Library.isDir(Library.join(ds4, "model", "point_cloud"))
                let exported = Library.exists(Library.join(ds4, "model", "viewer", "meta.json"))
                var scanTrained = false
                let dsScan = Library.join(datasets, name)
                if mode != "4d", Library.isDir(dsScan), let e = fm.enumerator(atPath: dsScan) {
                    while let f = e.nextObject() as? String {
                        let l = f.lowercased()
                        if l.hasSuffix(".ply") && (l.contains("brush") || l.contains("export")) { scanTrained = true; break }
                    }
                }
                let clap = ((s?["sync"] as? [String: Any])?["clap_unix_ns"] as? NSNumber)?.int64Value ?? 0
                sessions.append([
                    "name": name, "path": d, "device": dev, "mode": mode, "images": images,
                    "depth": Library.exists(Library.join(d, "depth", "depth.jsonl")),
                    "clap": clap != 0,
                    // a trained SCAN is in the library too (its export/*.ply), so it gets VIEW like an exported 4D clip
                    "trained": mode == "4d" ? trained4 : scanTrained,
                    "exported": mode == "4d" ? exported : Library.scanSplat(dsScan) != nil,
                    "dataset": mode == "4d" ? ds4 : dsScan,
                ])
            }
            let hs = Self.headsets().map { ["serial": $0.serial, "model": $0.model] }
            var msg: [String: Any] = ["type": "training", "sessions": sessions, "headsets": hs, "captures": caps, "busy": busy]
            if let jobName { msg["jobName"] = jobName }
            self.post(msg)
        }
    }

    // ------------------------------------------------------------------ page messages
    func onTrainingMessage(_ type: String, _ m: [String: Any]) {
        let tools = toolDir()
        switch type {
        case "trainingScan": sendTraining()
        case "jobCancel":
            if let j = training.job, j.isRunning { Tools.killTree(j.processIdentifier) }
            training.wifi?.cancel(); training.wifiTask?.cancel()
        case "wifiFind": wifiFind(m["address"] as? String)
        case "wifiPull":
            guard let host = m["host"] as? String, let code = m["code"] as? String else { break }
            wifiPull(host: host, port: (m["port"] as? NSNumber)?.intValue ?? WifiLink.httpPort, code: code, name: m["name"] as? String ?? "HEADSET")
        case "pull":
            if isBusy { error("A job is already running."); break }
            guard let vrg = Tools.vrgsplatt() else { error("PULL FROM HEADSETS: This copy of the app was built without the vrgsplatt tool (it needs desktop/VRGSplatt and the .NET SDK when the app is built). WI-FI works without it."); break }
            guard let adb = Tools.adb() else { error("PULL FROM HEADSETS over USB needs adb: brew install --cask android-platform-tools. WI-FI works without it."); break }
            let caps = capturesFolder(tools: tools)
            DispatchQueue.global(qos: .userInitiated).async { [weak self] in
                let hs = Self.headsets()
                DispatchQueue.main.async {
                    guard let self else { return }
                    if hs.isEmpty { self.error("No headset found. Plug it in, wake it and allow USB debugging."); return }
                    // one shell line: pull from every connected headset (--device picks each one)
                    try? FileManager.default.createDirectory(atPath: caps, withIntermediateDirectories: true)
                    let cmds = hs.map { h in
                        "\(sq(vrg)) pull --out \(sq(caps))\(h.model == "QUEST" ? " --quest" : "") --device \(sq(h.serial))"
                    }
                    self.startJob(name: "Pull from " + hs.map(\.model).joined(separator: " + "), dataset: nil,
                                  exe: "/bin/sh", args: ["-c", cmds.joined(separator: "; ")], env: ["ADB_PATH": adb],
                                  stages: TrainingState.plan(("pull", 3 * Double(hs.count))))
                }
            }
        case "train4d", "trainRig":
            error("Train 4D clips and rigs on the Windows PC (4DGaussians needs an NVIDIA GPU). Copy the dataset here afterwards to watch it.")
        case "trainScan":
            if isBusy { error("A job is already running."); break }
            guard let s = m["session"] as? String else { break }
            guard let vrg = Tools.vrgsplatt() else { error("SCAN training: This copy of the app was built without the vrgsplatt tool (it needs desktop/VRGSplatt and the .NET SDK when the app is built)."); break }
            guard let colmap = Tools.colmap() else { error("SCAN training needs COLMAP. Install it once with: brew install colmap"); break }
            guard let brush = Tools.brush() else { error("SCAN training needs Brush. Rebuild the app with desktop/VRGSplattMac/vendor/brush, or set BRUSH_PATH."); break }
            guard let script = Bundle.main.path(forResource: "scan-train", ofType: "sh") else { break }
            let session = Library.join(capturesFolder(tools: tools), s)
            let dataset = Library.join(datasetsFolder(tools: tools), s)
            let frames = (try? String(contentsOfFile: Library.join(session, "frames.jsonl"), encoding: .utf8))?
                .split(separator: "\n").filter { $0.count > 2 }.count ?? 300
            let est = TrainingState.scanPlanMac(frames: frames)
            startJob(name: "SCAN \(s)", dataset: nil, exe: "/bin/sh", args: [script, vrg, brush, session, dataset],
                     env: ["COLMAP_PATH": colmap, "BRUSH_PATH": brush], stages: est.plan,
                     trainDetail: "BRUSH, 50,000 STEPS (IT SHOWS NO STEP COUNT)")
            training.matchSeconds = est.match; training.finishSeconds = est.finish
        case "revealCaptures":
            let caps = capturesFolder(tools: tools)
            try? FileManager.default.createDirectory(atPath: caps, withIntermediateDirectories: true)
            NSWorkspace.shared.open(URL(fileURLWithPath: caps, isDirectory: true))
        default: break
        }
    }

    // ------------------------------------------------------------------ running a job
    func startJob(name: String, dataset: String?, exe: String, args: [String], env: [String: String], stages: [TrainingState.Stage],
                  trainDetail: String = "") {
        let t = training
        if isBusy { error("A job is already running."); return }
        let workDir = toolDir() ?? Library.parent(capturesFolder())
        let p = Process()
        // through the guard: the job stops if this app goes away for any reason (force quit, crash), not only on Quit
        if let g = Bundle.main.path(forResource: "job-guard", ofType: "sh") {
            p.executableURL = URL(fileURLWithPath: "/bin/sh")
            p.arguments = [g, String(getpid()), exe] + args
        } else {
            p.executableURL = URL(fileURLWithPath: exe)
            p.arguments = args
        }
        p.currentDirectoryURL = URL(fileURLWithPath: workDir, isDirectory: true)
        p.environment = Tools.childEnvironment(env.merging(["PYTHONUTF8": "1", "NO_COLOR": "1"]) { a, _ in a })
        p.standardInput = FileHandle.nullDevice
        let out = Pipe(), err = Pipe()
        p.standardOutput = out
        p.standardError = err

        t.jobName = name; t.jobDataset = dataset
        t.jobLog = dataset.map { Library.join($0, "train.log") }
        t.tail.removeAll()
        t.plan = stages.isEmpty ? TrainingState.plan(("run", 5)) : stages
        t.stageIx = 0; t.plan[0].start = Date(); t.stageLabel = "STARTING"
        t.jobStart = Date(); t.itDone = 0; t.itTotal = 0; t.itPsnr = ""; t.itRate = 0; t.itLast = nil
        t.trainDetail = trainDetail; t.sub = ("", 0, 0); t.subFirst = nil; t.matchSeconds = 0; t.finishSeconds = 0

        let group = DispatchGroup()
        let onLine: (String) -> Void = { [weak self] raw in
            let s = raw.replacingOccurrences(of: "\u{1b}\\[[0-9;]*m", with: "", options: .regularExpression)
                .replacingOccurrences(of: "\\s+$", with: "", options: .regularExpression)
            if s.trimmingCharacters(in: .whitespaces).isEmpty { return }
            DispatchQueue.main.async {
                guard let self else { return }
                self.training.tail.append(s); if self.training.tail.count > 200 { self.training.tail.removeFirst() }
                self.onStageLine(s.trimmingCharacters(in: .whitespaces))
                self.onColmapLine(s)
                self.post(["type": "jobLine", "line": s])
            }
        }
        group.enter(); readLines(out, line: onLine, end: { group.leave() })
        group.enter(); readLines(err, line: onLine, end: { group.leave() })
        group.enter()
        p.terminationHandler = { _ in group.leave() }
        let started = Date()
        do { try p.run() } catch {
            self.error("Could not start \(Library.name(exe)): \(error.localizedDescription)")
            t.jobName = nil
            return
        }
        t.job = p
        keepAwake(true, "VRGSPLATT: \(name)")
        group.notify(queue: .main) { [weak self] in
            guard let self else { return }
            self.keepAwake(false)
            self.training.timer?.invalidate(); self.training.timer = nil
            let code = p.terminationStatus
            let ok = code == 0 && p.terminationReason == .exit
            let mins = Int((Date().timeIntervalSince(started) / 60).rounded())
            self.post(["type": "jobDone", "name": name, "ok": ok,
                       "message": ok ? "\(name) finished in \(mins) min" : "\(name) failed (exit \(code)) - see the log"])
            self.training.job = nil
            self.sendTraining(); self.sendLibrary()
        }
        // training progress comes from train.log (the scripts draw it with carriage returns)
        t.timer?.invalidate()
        t.timer = Timer.scheduledTimer(withTimeInterval: 2, repeats: true) { [weak self] _ in self?.pollJobProgress() }
        post(["type": "jobStarted", "name": name])
    }

    private func onStageLine(_ line: String) {
        let t = training
        guard let mm = firstMatch(line, "^==>\\s*(.+)$") else { return }
        let text = mm[1].trimmingCharacters(in: .whitespaces)
        guard let key = TrainingState.stageKeys.first(where: { matches(text, $0.pattern) })?.key else { return }
        let from = max(t.stageIx, 0)
        guard from < t.plan.count, let ix = t.plan[from...].firstIndex(where: { $0.key == key }) else { return }
        let now = Date()
        for i in from..<ix { if t.plan[i].start == nil { t.plan[i].start = now }; if t.plan[i].end == nil { t.plan[i].end = now } }   // skipped stages
        if t.plan[ix].start == nil { t.plan[ix].start = now }
        // name a stage by the line that started it; later "==> " lines from the same stage's tools don't rename it
        if ix != t.stageIx || t.stageLabel == "STARTING" {
            t.stageLabel = text.replacingOccurrences(of: "\\s*\\(.*$", with: "", options: .regularExpression).uppercased()
        }
        t.stageIx = ix
    }

    /// COLMAP's progress while the "build" stage runs (its log lines reach the job output untouched).
    private func onColmapLine(_ line: String) {
        let t = training
        var next: (label: String, done: Int, total: Int)?
        if let m = firstMatch(line, "Processed file \\[(\\d+)/(\\d+)\\]"), let i = Int(m[1]), let n = Int(m[2]) {
            next = ("FINDING FEATURES", i, n)
        } else if let m = firstMatch(line, "Processing block \\[(\\d+)/(\\d+), (\\d+)/(\\d+)\\]"),
                  let i = Int(m[1]), let n1 = Int(m[2]), let j = Int(m[3]), let n2 = Int(m[4]) {
            next = ("MATCHING PHOTOS", (i - 1) * n2 + (j - 1), n1 * n2)   // blocks finished before this one
        }
        guard let next else { return }
        if next.label != t.sub.label { t.subFirst = (Date(), next.done) }
        t.sub = next
    }

    /// Keeps the Mac from idle-sleeping (and the display from mattering) while a job runs. A closed lid still sleeps.
    func keepAwake(_ on: Bool, _ reason: String = "") {
        if let a = training.activity { ProcessInfo.processInfo.endActivity(a); training.activity = nil }
        if on { training.activity = ProcessInfo.processInfo.beginActivity(options: [.userInitiated, .idleSystemSleepDisabled], reason: reason) }
    }

    private func pollJobProgress() {
        readIterations()
        post(progressMessage())
    }

    private func progressMessage() -> [String: Any] {
        let t = training
        let now = Date()
        let elapsed = now.timeIntervalSince(t.jobStart)
        var left = 0.0
        var detail = ""
        for (i, s) in t.plan.enumerated() {
            var est = s.minutes * 60
            if s.key == "train" && t.itRate > 0 { est = Double(TrainingState.coarse4D + TrainingState.fine4D) / t.itRate + 60 }   // measured
            if s.end != nil { continue }
            if i == t.stageIx, let st = s.start {
                let inStage = now.timeIntervalSince(st)
                if s.key == "train" && t.itDone > 0 && t.itRate > 0 { left += Double(t.itTotal - t.itDone) / t.itRate }
                else if s.key == "build", t.sub.total > 0, let first = t.subFirst, t.sub.done > first.done {
                    // measured: COLMAP's own counter, at the rate seen so far in this step
                    let rate = Double(t.sub.done - first.done) / max(now.timeIntervalSince(first.t), 1)
                    let rest = Double(t.sub.total - t.sub.done) / rate
                    left += rest + (t.sub.label == "FINDING FEATURES" ? t.matchSeconds : 0) + t.finishSeconds
                }
                else { left += max(est - inStage, min(60, est * 0.1)) }   // overdue: "about a minute"
            } else if i > t.stageIx { left += est }
        }
        let inTrain = t.stageIx >= 0 && t.stageIx < t.plan.count && t.plan[t.stageIx].key == "train"
        if t.itTotal > 0 && inTrain {
            let nf = NumberFormatter(); nf.numberStyle = .decimal; nf.locale = Locale(identifier: "en_US")
            detail = "ITERATION \(nf.string(from: t.itDone as NSNumber)!) / \(nf.string(from: t.itTotal as NSNumber)!)"
                + (t.itPsnr.isEmpty ? "" : "  ·  PSNR \(t.itPsnr)")
        } else if inTrain { detail = t.trainDetail.isEmpty ? "LOADING IMAGES INTO MEMORY" : t.trainDetail }
        else if t.stageIx >= 0, t.stageIx < t.plan.count, t.plan[t.stageIx].key == "build", t.sub.total > 0 {
            detail = "COLMAP: \(t.sub.label) \(t.sub.done) / \(t.sub.total)" + (t.sub.label == "MATCHING PHOTOS" ? " BLOCKS" : "")
        }
        let pct = elapsed + left > 0 ? elapsed / (elapsed + left) : 0
        return ["type": "jobProgress", "pct": min(max(pct, 0), 0.99), "elapsed": elapsed, "left": left, "stage": t.stageLabel,
                "detail": detail, "step": max(t.stageIx, 0) + 1, "steps": t.plan.count]
    }

    private func readIterations() {
        let t = training
        guard let log = t.jobLog, let mt = Library.mtime(log), mt >= t.jobStart else { return }   // old log from a previous run
        guard t.stageIx >= 0, t.stageIx < t.plan.count, t.plan[t.stageIx].key == "train" else { return }
        guard let fh = FileHandle(forReadingAtPath: log) else { return }
        defer { try? fh.close() }
        let size = (try? fh.seekToEnd()) ?? 0
        try? fh.seek(toOffset: size > 4000 ? size - 4000 : 0)
        let tail = String(decoding: (try? fh.readToEnd()) ?? Data(), as: UTF8.self)
        guard let re = try? NSRegularExpression(pattern: "(\\d+)/(\\d+) \\[[^\\]]*\\](?:[^\\r\\n]*psnr=([\\d.]+))?"),
              let m = re.matches(in: tail, range: NSRange(tail.startIndex..., in: tail)).last else { return }
        let ns = tail as NSString
        guard var d = Int(ns.substring(with: m.range(at: 1))), var total = Int(ns.substring(with: m.range(at: 2))) else { return }
        // 4DGaussians: a coarse pass (3000) then the fine pass (14000) -> one count over both
        if total == TrainingState.fine4D { d += TrainingState.coarse4D; total = TrainingState.coarse4D + TrainingState.fine4D }
        else if total == TrainingState.coarse4D { total = TrainingState.coarse4D + TrainingState.fine4D }
        if m.range(at: 3).location != NSNotFound { t.itPsnr = ns.substring(with: m.range(at: 3)) }
        let now = Date()
        if let last = t.itLast, d > last.done {
            let r = Double(d - last.done) / max(now.timeIntervalSince(last.t), 0.5)
            t.itRate = t.itRate == 0 ? r : t.itRate * 0.85 + r * 0.15
        }
        if t.itLast == nil || d != t.itLast!.done { t.itLast = (now, d) }
        t.itDone = d; t.itTotal = total
    }
}

// ------------------------------------------------------------------ TRAINING › WI-FI (Windows 1.1.0, WifiLink.cs)
extension MainController {
    /// A training job or a Wi-Fi copy is running.
    var isBusy: Bool { training.job?.isRunning == true || training.wifi != nil }

    func wifiFind(_ address: String?) {
        let typed = address?.trimmingCharacters(in: .whitespaces) ?? ""
        Task { [weak self] in   // on the main actor; the blocking broadcast runs detached
            var msg: [String: Any] = ["type": "wifiFound", "typed": !typed.isEmpty]
            do {
                let found = typed.isEmpty ? await Task.detached(priority: .userInitiated) { WifiLink.discover() }.value
                                          : try await WifiLink.hello(typed)
                msg["headsets"] = found.map(\.json)
                if found.isEmpty && typed.isEmpty {
                    msg["error"] = "No headset answered on this network. If macOS asked whether VRGSPLATT may find devices on your local network, " +
                        "allow it (System Settings › Privacy & Security › Local Network)."
                }
            } catch {
                msg["headsets"] = [Any]()
                msg["error"] = error.localizedDescription
            }
            self?.post(msg)
        }
    }

    func wifiPull(host: String, port: Int, code: String, name: String) {
        if isBusy { error("A job is already running."); return }
        let caps = capturesFolder()   // WI-FI only copies files: no tool folder needed
        try? FileManager.default.createDirectory(atPath: caps, withIntermediateDirectories: true)
        let transfer = WifiTransfer(host: host, port: port, code: code, name: name, captures: caps)
        let title = "Wi-Fi from \(name)"
        let started = Date()
        training.wifi = transfer
        training.jobName = title
        keepAwake(true, "VRGSPLATT: \(title)")
        post(["type": "jobStarted", "name": title])

        training.timer?.invalidate()
        training.timer = Timer.scheduledTimer(withTimeInterval: 0.5, repeats: true) { [weak self] _ in
            let p = transfer.progress()
            let el = Date().timeIntervalSince(started), d = Double(p.done)
            let rate = el > 1 ? d / el : 0, left = rate > 0 ? (Double(p.total) - d) / rate : 0
            self?.post(["type": "jobProgress", "pct": p.total > 0 ? min(max(d / Double(p.total), 0), 0.99) : 0, "elapsed": el, "left": max(left, 0),
                        "stage": p.stage,
                        "detail": p.total > 0 ? "\(WifiLink.fmtSize(p.done)) OF \(WifiLink.fmtSize(p.total))  ·  \(WifiLink.fmtSize(Int64(rate)))/S" : "",
                        "step": max(p.step, 1), "steps": p.steps])
        }
        training.wifiTask = Task { [weak self] in
            let r = await transfer.run { line in self?.post(["type": "jobLine", "line": line]) }
            await MainActor.run {
                guard let self else { return }
                self.training.timer?.invalidate(); self.training.timer = nil
                self.keepAwake(false)
                self.training.wifi = nil; self.training.wifiTask = nil; self.training.jobName = nil
                self.post(["type": "jobDone", "name": title, "ok": r.ok, "message": r.message])
                self.sendTraining()
            }
        }
    }
}

