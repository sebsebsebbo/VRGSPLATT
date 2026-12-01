// VRGSPLATT macOS: settings and the dataset library (Roots / Scan / FindModel / SendLibrary in Program.cs).
// Relaxed for the Mac: a model is any <dataset>/<model>/viewer/meta.json (copied datasets usually only have
// viewer/), or a trained <dataset>/<model> with cfg_args + point_cloud/. Model folders can be "model",
// "model_nodepth", "model_legacy", …: "model" is the default, the others are listed as extra library entries.
import Foundation

struct RecentSplat: Codable {
    var Path: String
    var Count: Int
    var Format: String
    var Opened: Date
}

struct Settings: Codable {
    var Roots: [String] = []
    var LastOpened: String?
    var Recent: [RecentSplat] = []

    static let dir = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
        .appendingPathComponent("VRGSPLATT", isDirectory: true)
    static let file = dir.appendingPathComponent("settings.json")

    static func load() -> Settings {
        let dec = JSONDecoder()
        dec.dateDecodingStrategy = .custom { d in
            let s = try d.singleValueContainer().decode(String.self)
            return parseDate(s) ?? Date()
        }
        guard let data = try? Data(contentsOf: file), let s = try? dec.decode(Settings.self, from: data) else { return Settings() }
        return s
    }

    func save() {
        try? FileManager.default.createDirectory(at: Self.dir, withIntermediateDirectories: true)
        let enc = JSONEncoder()
        enc.outputFormatting = [.prettyPrinted, .withoutEscapingSlashes]
        enc.dateEncodingStrategy = .custom { date, e in
            var c = e.singleValueContainer(); try c.encode(Settings.isoFormatter.string(from: date))
        }
        if let data = try? enc.encode(self) { try? data.write(to: Self.file, options: .atomic) }
    }

    private static let isoFormatter: ISO8601DateFormatter = {
        let f = ISO8601DateFormatter(); f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]; return f
    }()
    private static func parseDate(_ s: String) -> Date? {
        if let d = isoFormatter.date(from: s) { return d }
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime]
        if let d = f.date(from: s) { return d }
        // .NET writes local times without a zone ("2026-11-28T21:04:05.1234567")
        let df = DateFormatter(); df.locale = Locale(identifier: "en_US_POSIX")
        for fmt in ["yyyy-MM-dd'T'HH:mm:ss.SSSSSSS", "yyyy-MM-dd'T'HH:mm:ss.SSS", "yyyy-MM-dd'T'HH:mm:ss"] {
            df.dateFormat = fmt
            if let d = df.date(from: s) { return d }
        }
        return nil
    }
}

/// One trained / exported model folder of a dataset.
struct ModelRef {
    let dataset: String     // <dataset>
    let model: String       // <dataset>/<model>
    var modelName: String { (model as NSString).lastPathComponent }
    var viewer: String { (model as NSString).appendingPathComponent("viewer") }
    var metaPath: String { (viewer as NSString).appendingPathComponent("meta.json") }
    var isDefault: Bool { modelName == "model" }
    /// Library path: the dataset for the default model, the model folder for the others.
    var libraryPath: String { isDefault ? dataset : model }
    var displayName: String {
        let ds = (dataset as NSString).lastPathComponent
        return isDefault ? ds : "\(ds) · \(modelName)"
    }
}

enum Library {
    static let fm = FileManager.default

    static func exists(_ p: String) -> Bool { fm.fileExists(atPath: p) }
    static func isDir(_ p: String) -> Bool { var d: ObjCBool = false; return fm.fileExists(atPath: p, isDirectory: &d) && d.boolValue }
    static func join(_ a: String, _ parts: String...) -> String { parts.reduce(a) { ($0 as NSString).appendingPathComponent($1) } }
    static func parent(_ p: String) -> String { (p as NSString).deletingLastPathComponent }
    static func name(_ p: String) -> String { (p as NSString).lastPathComponent }
    static func mtime(_ p: String) -> Date? { (try? fm.attributesOfItem(atPath: p))?[.modificationDate] as? Date }

    static func hasViewer(_ model: String) -> Bool { exists(join(model, "viewer", "meta.json")) }
    static func isTrained(_ model: String) -> Bool { exists(join(model, "cfg_args")) && isDir(join(model, "point_cloud")) }

    /// Model folders of a dataset, "model" first.
    static func models(of ds: String) -> [ModelRef] {
        guard let kids = try? fm.contentsOfDirectory(atPath: ds) else { return [] }
        return kids.filter { !$0.hasPrefix(".") }
            .map { join(ds, $0) }
            .filter { isDir($0) && (hasViewer($0) || isTrained($0)) }
            .sorted { a, b in
                let na = name(a), nb = name(b)
                if (na == "model") != (nb == "model") { return na == "model" }
                return na.localizedStandardCompare(nb) == .orderedAscending
            }
            .map { ModelRef(dataset: ds, model: $0) }
    }

    static func isDataset(_ dir: String) -> Bool { !models(of: dir).isEmpty }

    /// The dataset `dir` is in or is (checks dir, its parent and grandparent).
    static func findDataset(_ dir: String) -> String? {
        var d = dir
        for _ in 0..<3 {
            if isDataset(d) { return d }
            let p = parent(d); if p == d { break }; d = p
        }
        return nil
    }

    /// What `path` opens: a model folder (<ds>/<model>), its viewer folder, or a dataset (its default model).
    static func resolve(_ path: String) -> ModelRef? {
        if name(path) == "viewer", exists(join(path, "meta.json")) { let m = parent(path); return ModelRef(dataset: parent(m), model: m) }
        if hasViewer(path) || isTrained(path), !isDataset(path) { return ModelRef(dataset: parent(path), model: path) }
        guard let ds = findDataset(path) else { return nil }
        let ms = models(of: ds)
        return ms.first(where: { hasViewer($0.model) && $0.isDefault }) ?? ms.first(where: { hasViewer($0.model) }) ?? ms.first
    }

    static func scan(_ root: String) -> [String] {
        if isDataset(root) { return [root] }
        guard let kids = try? fm.contentsOfDirectory(atPath: root) else { return [] }
        return kids.filter { !$0.hasPrefix(".") }.map { join(root, $0) }.filter { isDir($0) && isDataset($0) }
    }

    // ------------------------------------------------------------------ SCAN datasets (static splats from Brush)
    /// The newest splat of a SCAN dataset: export/*.ply, most training steps first (Brush writes
    /// export/splat_<steps>.ply), then the newest file.
    static func scanSplat(_ ds: String) -> String? {
        let exp = join(ds, "export")
        guard let files = try? fm.contentsOfDirectory(atPath: exp) else { return nil }
        let plys = files.filter { !$0.hasPrefix(".") && $0.lowercased().hasSuffix(".ply") }.map { join(exp, $0) }.filter { !isDir($0) }
        func steps(_ p: String) -> Int {
            let stem = ((p as NSString).lastPathComponent as NSString).deletingPathExtension
            return stem.range(of: "\\d+$", options: .regularExpression).flatMap { Int(stem[$0]) } ?? -1
        }
        return plys.max { a, b in
            let sa = steps(a), sb = steps(b)
            if sa != sb { return sa < sb }
            return (mtime(a) ?? .distantPast) < (mtime(b) ?? .distantPast)
        }
    }

    /// SCAN datasets in a library root: the root itself, or its sub-folders, that have export/*.ply.
    static func scanDatasets(_ root: String) -> [String] {
        if scanSplat(root) != nil { return [root] }
        if isDataset(root) { return [] }
        guard let kids = try? fm.contentsOfDirectory(atPath: root) else { return [] }
        return kids.filter { !$0.hasPrefix(".") }.map { join(root, $0) }.filter { isDir($0) && scanSplat($0) != nil }
    }

    // ------------------------------------------------------------------ which headset captured a dataset
    /// "QUEST", "PICO", another maker's name, or "" (unknown) for a dataset folder, a model folder or a splat file inside <dataset>/export.
    /// Reads the dataset's transforms*.json ("source.pose_frame": Unity = Quest app, Pico = PICO app), else the
    /// capture's session.json ("device" / "pose_frame") in a captures folder next to the datasets.
    static func headset(_ path: String) -> String {
        var d = isDir(path) ? path : parent(path)
        if name(d) == "export" || name(d) == "viewer" { d = parent(d) }
        if hasViewer(d) || isTrained(d), !isDataset(d) { d = parent(d) }   // <dataset>/<model>
        if name(d).hasPrefix("rig_") { return "" }                          // two headsets: the RIG badge says so
        for t in ["transforms.json", "transforms_train.json"] {
            if let h = poseFrameHeadset(headText(join(d, t))) { return h }
        }
        var session = name(d)
        if session.hasSuffix("_4d") { session.removeLast(3) }
        var a = d
        for _ in 0..<4 {
            a = parent(a)
            let sj = join(a, "captures", session, "session.json")
            if exists(sj) { return sessionHeadset(sj) }
        }
        let own = join(d, "session.json")
        return exists(own) ? sessionHeadset(own) : ""
    }

    static func sessionHeadset(_ sessionJson: String) -> String {
        let text = headText(sessionJson)
        if let dev = firstGroup(text, "\"device\"\\s*:\\s*\"([^\"]*)\""), !dev.isEmpty { return deviceLabel(dev) }
        return poseFrameHeadset(text) ?? ""
    }

    /// Short headset label from a device / maker + model string: QUEST (Meta / Oculus), PICO, or the maker's own
    /// name for any other headset (Unity's deviceModel on Android is "<manufacturer> <model>").
    static func deviceLabel(_ device: String) -> String {
        let d = device.trimmingCharacters(in: .whitespaces)
        if d.isEmpty { return "" }
        if d.range(of: "Quest|Oculus|Meta", options: [.regularExpression, .caseInsensitive]) != nil { return "QUEST" }
        if d.range(of: "Pico", options: .caseInsensitive) != nil { return "PICO" }
        return String(d.split(separator: " ").first ?? Substring(d)).uppercased()
    }

    private static func poseFrameHeadset(_ text: String) -> String? {
        guard let f = firstGroup(text, "\"pose_frame\"\\s*:\\s*\"([^\"]*)\"") else { return nil }
        return f.lowercased() == "unity" ? "QUEST" : f.lowercased() == "pico" ? "PICO" : nil
    }

    /// The first 32 KB of a text file ("source" and "device" come before the long frame lists).
    private static func headText(_ path: String) -> String {
        guard let fh = FileHandle(forReadingAtPath: path) else { return "" }
        defer { try? fh.close() }
        return String(decoding: (try? fh.read(upToCount: 32 << 10)) ?? Data(), as: UTF8.self)
    }

    private static func firstGroup(_ s: String, _ pattern: String) -> String? {
        guard let re = try? NSRegularExpression(pattern: pattern),
              let m = re.firstMatch(in: s, range: NSRange(s.startIndex..., in: s)), let r = Range(m.range(at: 1), in: s) else { return nil }
        return String(s[r])
    }

    /// Splat count and format from a .ply header (reads only the header).
    static func plyInfo(_ path: String) -> (count: Int, format: String) {
        guard let fh = FileHandle(forReadingAtPath: path) else { return (0, "PLY") }
        defer { try? fh.close() }
        let head = String(decoding: (try? fh.read(upToCount: 16 << 10)) ?? Data(), as: UTF8.self)
        guard let end = head.range(of: "end_header") else { return (0, "PLY") }
        var count = 0
        var props = Set<String>()
        for l in head[..<end.lowerBound].split(whereSeparator: { $0 == "\n" || $0 == "\r" }) {
            let w = l.split(separator: " ")
            if w.count >= 3, w[0] == "element", w[1] == "vertex" { count = Int(w[2]) ?? 0 }
            if w.count >= 3, w[0] == "property" { props.insert(String(w.last!)) }
        }
        let format = props.contains("packed_position") ? "COMPRESSED PLY" : props.contains("scale_0") ? "3DGS PLY" : "POINT CLOUD"
        return (count, format)
    }

    /// User roots plus any VRGSplatt/datasets above the app bundle and in the usual project locations.
    static func roots(_ settings: Settings) -> [String] {
        var list = settings.Roots
        var d = Bundle.main.bundlePath
        while true {
            list.append(join(d, "VRGSplatt", "datasets"))
            let p = parent(d); if p == d || p.isEmpty { break }; d = p
        }
        let docs = fm.urls(for: .documentDirectory, in: .userDomainMask)[0].path
        list.append(join(docs, "PROJECTS", "PICO GSPLAT", "desktop", "VRGSplatt", "datasets"))
        list.append(join(docs, "VRGSPLATT", "datasets"))
        var seen = Set<String>(), out: [String] = []
        for r in list {
            let full = (r as NSString).standardizingPath
            if isDir(full), seen.insert(full.lowercased()).inserted { out.append(full) }
        }
        return out
    }

    static let stamp: DateFormatter = {
        let f = DateFormatter(); f.locale = Locale(identifier: "en_US_POSIX"); f.dateFormat = "yyyy-MM-dd HH:mm"; return f
    }()

    /// The `library` message items (field names as in Program.cs's LibItem record).
    static func items(_ settings: Settings) -> (items: [[String: Any]], roots: [String]) {
        let roots = roots(settings)
        var seen = Set<String>()
        var items: [[String: Any]] = []
        for ds in roots.flatMap(scan) where seen.insert(ds.lowercased()).inserted {
            for m in models(of: ds) {
                var meta: [String: Any]?
                if let d = try? Data(contentsOf: URL(fileURLWithPath: m.metaPath)) {
                    meta = try? JSONSerialization.jsonObject(with: d) as? [String: Any]
                }
                let trained = mtime(join(m.model, "cfg_args")) ?? mtime(m.metaPath) ?? Date.distantPast
                let videos = (try? fm.contentsOfDirectory(atPath: join(m.model, "videos")))?.filter { $0.lowercased().hasSuffix(".mp4") }.count ?? 0
                items.append([
                    "path": m.libraryPath, "name": m.displayName, "trained": stamp.string(from: trained),
                    "exported": meta != nil,
                    "frames": (meta?["frames"] as? NSNumber)?.intValue ?? 0,
                    "count": (meta?["count"] as? NSNumber)?.intValue ?? 0,
                    "fps": (meta?["fps"] as? NSNumber)?.doubleValue ?? 0,
                    "rig": name(ds).hasPrefix("rig_"), "videos": videos, "kind": "4d", "format": "", "headset": headset(m.model),
                ])
            }
        }
        var listed = Set<String>()
        for ds in roots.flatMap(scanDatasets) where seen.insert(ds.lowercased()).inserted {
            guard let ply = scanSplat(ds) else { continue }
            let info = plyInfo(ply)
            listed.insert(ply.lowercased())
            items.append([
                "path": ply, "name": name(ds), "file": name(ply), "trained": stamp.string(from: mtime(ply) ?? Date.distantPast),
                "exported": true, "frames": 1, "count": info.count, "fps": 0, "rig": false, "videos": 0,
                "kind": "scan", "format": info.format, "headset": headset(ply),
            ])
        }
        for r in settings.Recent where !listed.contains(r.Path.lowercased()) {
            let ok = exists(r.Path)
            items.append([
                "path": r.Path, "name": name(r.Path), "trained": stamp.string(from: r.Opened), "exported": ok,
                "frames": 1, "count": r.Count, "fps": 0, "rig": false, "videos": 0,
                "kind": "splat", "format": ok ? r.Format : "FILE MISSING", "headset": ok ? headset(r.Path) : "",
            ])
        }
        items.sort { ($0["trained"] as! String) > ($1["trained"] as! String) }
        return (items, roots)
    }
}
