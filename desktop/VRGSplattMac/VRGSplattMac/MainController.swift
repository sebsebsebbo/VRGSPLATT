// VRGSPLATT macOS: the window, the WKWebView hosting the unchanged web/ UI, and the host side of the page <-> host
// message protocol. Port of MainForm in desktop/VRGSplattWindows/Program.cs (Training.cs is in Training.swift).
import AppKit
import UniformTypeIdentifiers
import WebKit

/// Swallows the beep AppKit plays for keys the page handled but WKWebView passed up the responder chain.
final class MainWindow: NSWindow {
    override func noResponder(for eventSelector: Selector) {
        if eventSelector == #selector(NSResponder.keyDown(with:)) { return }
        super.noResponder(for: eventSelector)
    }
}

/// Native drag & drop: WebView2's postMessageWithAdditionalObjects (real file paths) has no WebKit equivalent.
final class DropWebView: WKWebView {
    var onDropFiles: (([String]) -> Void)?

    private func fileURLs(_ info: NSDraggingInfo) -> [URL] {
        info.draggingPasteboard.readObjects(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true]) as? [URL] ?? []
    }

    override func performDragOperation(_ sender: NSDraggingInfo) -> Bool {
        let urls = fileURLs(sender)
        guard !urls.isEmpty else { return super.performDragOperation(sender) }
        super.draggingExited(sender)
        // the page's own drop handler resets its drag overlay; there are no files in this synthetic event
        evaluateJavaScript("window.dispatchEvent(new Event('drop'))")
        onDropFiles?(urls.map(\.path))
        return true
    }
}

private final class WeakScriptHandler: NSObject, WKScriptMessageHandler {
    weak var target: WKScriptMessageHandler?
    init(_ t: WKScriptMessageHandler) { target = t }
    func userContentController(_ c: WKUserContentController, didReceive m: WKScriptMessage) { target?.userContentController(c, didReceive: m) }
}

final class MainController: NSObject, NSWindowDelegate, WKScriptMessageHandler, WKNavigationDelegate, WKUIDelegate {
    static let background = NSColor(srgbRed: 7 / 255, green: 11 / 255, blue: 30 / 255, alpha: 1)
    /// PC VR needs SteamVR / an OpenXR runtime, which macOS doesn't have. The code path stays for later.
    static let vrSupported = false

    let window: MainWindow
    let web: DropWebView
    private(set) var server: HTTPServer!
    private let webRoot: String
    var settings = Settings.load()
    var startPath: String?
    private var pageReady = false
    private var pendingOpen: [String] = []

    // open model, read by the HTTP server's threads
    private let dataLock = NSLock()
    private var dataDir: String?                 // <dataset>/<model>/viewer of the open model
    private var memData: [String: Data]?         // meta.json + f00000.bin of an opened static splat file
    private(set) var openModel: ModelRef?
    private(set) var openFile: String?
    private var loadToken = 0
    private var isFullscreen = false

    // MP4 export: ffmpeg encodes the frames the page POSTs to /video/frame
    private let videoLock = NSLock()
    private var video: Process?
    private var videoIn: FileHandle?
    private var videoPath: String?
    private var videoTail: [String] = []

    let training = TrainingState()

    init(startPath: String?) {
        self.startPath = startPath
        webRoot = ((Bundle.main.resourcePath ?? "") as NSString).appendingPathComponent("web")

        let screen = NSScreen.main?.visibleFrame ?? NSRect(x: 0, y: 0, width: 1500, height: 900)
        let size = NSSize(width: min(1500, screen.width - 40), height: min(900, screen.height - 40))
        window = MainWindow(contentRect: NSRect(origin: .zero, size: size),
                            styleMask: [.titled, .closable, .miniaturizable, .resizable], backing: .buffered, defer: false)

        let cfg = WKWebViewConfiguration()
        cfg.websiteDataStore = .default()      // persistent localStorage: keyframes, up-axis overrides
        let ucc = WKUserContentController()
        for (file, time) in [("bridge", WKUserScriptInjectionTime.atDocumentStart), ("macos", .atDocumentEnd)] {
            if let url = Bundle.main.url(forResource: file, withExtension: "js"), let src = try? String(contentsOf: url) {
                ucc.addUserScript(WKUserScript(source: src, injectionTime: time, forMainFrameOnly: true))
            }
        }
        cfg.userContentController = ucc
        web = DropWebView(frame: .zero, configuration: cfg)
        super.init()

        ucc.add(WeakScriptHandler(self), name: "host")
        web.navigationDelegate = self
        web.uiDelegate = self
        web.allowsBackForwardNavigationGestures = false
        web.allowsMagnification = false
        web.underPageBackgroundColor = Self.background
        #if DEBUG
        if #available(macOS 13.3, *) { web.isInspectable = true }
        #endif
        web.onDropFiles = { [weak self] paths in self?.dropFiles(paths) }

        window.title = "VRGSPLATT"
        window.appearance = NSAppearance(named: .darkAqua)
        window.backgroundColor = Self.background
        window.contentMinSize = NSSize(width: 1100, height: 700)
        window.collectionBehavior.insert(.fullScreenPrimary)
        window.tabbingMode = .disallowed
        window.isReleasedWhenClosed = false
        window.contentView = web
        window.delegate = self
        window.center()
        window.setFrameAutosaveName("VRGSPLATT.main")

        server = HTTPServer { [weak self] req in self?.serve(req) ?? .notFound }
    }

    func start() {
        window.makeKeyAndOrderFront(nil)
        server.start { [weak self] port in
            guard let self else { return }
            guard let port else {
                let a = NSAlert()
                a.messageText = "VRGSPLATT could not start"
                a.informativeText = "No free local port in 47815–47834 for the viewer page."
                a.runModal(); NSApp.terminate(nil); return
            }
            self.web.load(URLRequest(url: URL(string: "http://127.0.0.1:\(port)/index.html")!))
        }
    }

    func shutdown() {
        videoLock.lock(); let v = video; videoLock.unlock()
        if let v, v.isRunning { Tools.killTree(v.processIdentifier) }
        if let j = training.job, j.isRunning { Tools.killTree(j.processIdentifier) }
        training.wifi?.cancel(); training.wifiTask?.cancel()
        server.stop()
    }

    // ------------------------------------------------------------------ resources (OnResource / OpenResource)
    private func serve(_ r: HTTPRequest) -> HTTPResponse {
        if r.path == "video/frame" { return r.method == "POST" ? videoFrame(r.body) : .notFound }
        guard r.method == "GET" || r.method == "HEAD" else { return HTTPResponse(status: 405, reason: "Method Not Allowed") }
        if r.path.hasPrefix("data/") {
            let name = (r.path as NSString).lastPathComponent
            dataLock.lock(); let mem = memData, dir = dataDir; dataLock.unlock()
            if let mem {
                if let d = mem[name] { return .ok(.data(d, contentType: Self.contentType(name))) }
            } else if let dir, !name.isEmpty, name != ".." {
                let file = (dir as NSString).appendingPathComponent(name)
                if Library.exists(file) { return .ok(.file(file, contentType: Self.contentType(name))) }
            }
            return .notFound
        }
        let rel = r.path.isEmpty ? "index.html" : r.path
        let parts = rel.split(separator: "/", omittingEmptySubsequences: true)
        guard !parts.isEmpty, !parts.contains(where: { $0 == ".." || $0 == "." }) else { return .notFound }
        let full = (webRoot as NSString).appendingPathComponent(parts.joined(separator: "/"))
        guard Library.exists(full), !Library.isDir(full) else { return .notFound }
        return .ok(.file(full, contentType: Self.contentType(full)))
    }

    static func contentType(_ path: String) -> String {
        switch (path as NSString).pathExtension.lowercased() {
        case "html": return "text/html; charset=utf-8"
        case "js": return "text/javascript; charset=utf-8"
        case "css": return "text/css; charset=utf-8"
        case "json": return "application/json"
        case "png": return "image/png"
        case "ttf": return "font/ttf"
        default: return "application/octet-stream"
        }
    }

    // ------------------------------------------------------------------ page <-> host messages
    func post(_ msg: [String: Any]) {
        guard Thread.isMainThread else { DispatchQueue.main.async { self.post(msg) }; return }
        guard let data = try? JSONSerialization.data(withJSONObject: msg, options: [.withoutEscapingSlashes]),
              let json = String(data: data, encoding: .utf8) else { return }
        web.evaluateJavaScript("window.__fromHost && window.__fromHost(\(json))")
    }

    func error(_ message: String) { post(["type": "error", "message": message]) }

    func userContentController(_ c: WKUserContentController, didReceive message: WKScriptMessage) {
        guard let s = message.body as? String, let d = s.data(using: .utf8),
              let m = (try? JSONSerialization.jsonObject(with: d)) as? [String: Any], let type = m["type"] as? String else { return }
        onMessage(type, m)
    }

    private func onMessage(_ type: String, _ m: [String: Any]) {
        let path = m["path"] as? String
        if ["trainingScan", "jobCancel", "pull", "train4d", "trainRig", "trainScan", "revealCaptures", "wifiFind", "wifiPull"].contains(type) {
            onTrainingMessage(type, m); return
        }
        switch type {
        case "ready":
            pageReady = true
            if let p = startPath, Library.exists(p) {
                startPath = nil
                if isSplatFile(p) ? openSplat(p) : open(p) { flushPendingOpen(); break }
            }
            sendLibrary()
            if let last = settings.LastOpened, Library.exists(last) { post(["type": "lastOpened", "path": last]) }
            flushPendingOpen()
        case "scan": sendLibrary()
        case "addFolder": addFolderDialog()
        case "removeFolder":
            settings.Roots.removeAll { $0.caseInsensitiveCompare(path ?? "") == .orderedSame }
            settings.save(); sendLibrary()
        case "open": if let path { if isSplatFile(path) { _ = openSplat(path) } else { _ = open(path) } }
        case "openFile": openFileDialog()
        case "dropFiles": break   // handled natively (DropWebView); the page has no file paths in WebKit
        case "forget":
            settings.Recent.removeAll { $0.Path.caseInsensitiveCompare(path ?? "") == .orderedSame }
            settings.save(); sendLibrary()
        case "export":
            post(["type": "exportDone", "path": path ?? "", "ok": false,
                  "message": "Export frames on the Windows PC (4DGaussians needs an NVIDIA GPU), then copy the viewer folder here."])
            sendLibrary()
        case "cancelExport": break
        case "reveal": if let path { reveal(path) }
        case "videoStart":
            startVideo(width: (m["width"] as? NSNumber)?.intValue ?? 0, height: (m["height"] as? NSNumber)?.intValue ?? 0,
                       fps: (m["fps"] as? NSNumber)?.intValue ?? 30)
        case "videoEnd": endVideo(cancel: false)
        case "videoCancel": endVideo(cancel: true)
        case "fullscreen": window.toggleFullScreen(nil)
        case "exitFullscreen": if isFullscreen { window.toggleFullScreen(nil) }
        case "openVR": openVR()
        case "copyText":
            let pb = NSPasteboard.general
            pb.clearContents()
            let ok = pb.setString(m["text"] as? String ?? "", forType: .string)
            post(ok ? ["type": "copied", "ok": true] : ["type": "copied", "ok": false, "message": "the clipboard refused the text"])
        default: break
        }
    }

    // ------------------------------------------------------------------ fullscreen: native, reported both ways
    func windowDidEnterFullScreen(_ notification: Notification) { isFullscreen = true; post(["type": "fullscreen", "on": true]) }
    func windowDidExitFullScreen(_ notification: Notification) { isFullscreen = false; post(["type": "fullscreen", "on": false]) }

    // ------------------------------------------------------------------ files, folders, drops
    func isSplatFile(_ p: String) -> Bool {
        Library.exists(p) && !Library.isDir(p) && ["ply", "splat"].contains((p as NSString).pathExtension.lowercased())
    }

    /// Files from a drop, Finder "Open With", the Dock icon or the command line (the dropFiles code path).
    func dropFiles(_ paths: [String]) {
        guard pageReady else { pendingOpen.append(contentsOf: paths); return }
        for p in paths {
            if isSplatFile(p) { _ = openSplat(p); break }
            if Library.isDir(p) { addRoot(p); break }
            error("\(Library.name(p)): drop a .ply / .splat file or a dataset folder.")
        }
    }

    private func flushPendingOpen() {
        let p = pendingOpen; pendingOpen = []
        if !p.isEmpty { dropFiles(p) }
    }

    @objc func openFileDialog() {
        let panel = NSOpenPanel()
        panel.title = "Open a Gaussian splat"
        panel.message = "Open a Gaussian splat (.ply or .splat)"
        panel.allowedContentTypes = ["ply", "splat"].compactMap { UTType(filenameExtension: $0) }
        panel.allowsOtherFileTypes = true
        panel.canChooseDirectories = false
        if let r = settings.Recent.first { panel.directoryURL = URL(fileURLWithPath: Library.parent(r.Path)) }
        panel.beginSheetModal(for: window) { [weak self] res in
            if res == .OK, let url = panel.url { _ = self?.openSplat(url.path) }
        }
    }

    @objc func addFolderDialog() {
        let panel = NSOpenPanel()
        panel.message = "Pick a dataset, or a folder of datasets (e.g. VRGSplatt/datasets)"
        panel.prompt = "Add Folder"
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.beginSheetModal(for: window) { [weak self] res in
            if res == .OK, let url = panel.url { self?.addRoot(url.path) }
        }
    }

    func addRoot(_ dir: String) {
        if Library.findDataset(dir) != nil, Library.scan(dir).count == 1 { _ = open(dir) }
        else if let ply = Library.scanSplat(dir) { _ = openSplat(ply) }   // a SCAN dataset: open its newest splat
        if !settings.Roots.contains(where: { $0.caseInsensitiveCompare(dir) == .orderedSame }) { settings.Roots.append(dir) }
        settings.save()
        sendLibrary()
    }

    func reveal(_ path: String) {
        let url = URL(fileURLWithPath: path)
        if Library.isDir(path) { NSWorkspace.shared.open(url) }
        else if Library.exists(path) { NSWorkspace.shared.activateFileViewerSelecting([url]) }
    }

    private func setTitle(_ name: String?) { window.title = name.map { "VRGSPLATT  —  \($0)" } ?? "VRGSPLATT" }

    // ------------------------------------------------------------------ library
    func sendLibrary() {
        let lib = Library.items(settings)
        post(["type": "library", "items": lib.items, "roots": lib.roots, "userRoots": settings.Roots, "exporting": false])
    }

    @discardableResult
    func open(_ path: String) -> Bool {
        guard let ref = Library.resolve(path), Library.exists(ref.metaPath) else {
            if let ply = Library.scanSplat(path) { return openSplat(ply) }   // a SCAN dataset (TRAINING tab VIEW)
            let n = Library.name(Library.findDataset(path) ?? path)
            error("\(n) has no exported frames yet. Export frames on the Windows PC, then copy its viewer folder here.")
            return false
        }
        loadToken += 1
        dataLock.lock(); dataDir = ref.viewer; memData = nil; dataLock.unlock()
        openModel = ref; openFile = nil
        settings.LastOpened = ref.libraryPath
        settings.save()
        setTitle(ref.displayName)
        post(["type": "opened", "path": ref.libraryPath, "name": ref.displayName, "nonce": Self.nonce(),
              "headset": Library.headset(ref.model)])
        return true
    }

    static func nonce() -> Int64 { Int64(Date().timeIntervalSince1970 * 10_000_000) }

    // ------------------------------------------------------------------ static splat files (.ply / .splat)
    @discardableResult
    func openSplat(_ file: String) -> Bool {
        loadToken += 1
        let token = loadToken
        let name = Library.name(file)
        post(["type": "loadProgress", "name": name, "pct": 0.0])
        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            var last = 0.0
            let result = Result { try SplatScene.load(file) { p in
                if p - last < 0.02 && p < 1 { return }
                last = p
                DispatchQueue.main.async { if let self, token == self.loadToken { self.post(["type": "loadProgress", "name": name, "pct": p]) } }
            } }
            DispatchQueue.main.async {
                guard let self, token == self.loadToken else { return }
                switch result {
                case let .failure(e):
                    self.post(["type": "loadFailed", "message": "Could not open \(name):\n\(e.localizedDescription)"])
                case let .success(s):
                    let meta = (try? JSONSerialization.data(withJSONObject: Self.staticMeta(s, name: name))) ?? Data()
                    self.dataLock.lock(); self.memData = ["meta.json": meta, "f00000.bin": s.texture]; self.dataDir = nil; self.dataLock.unlock()
                    self.openFile = file; self.openModel = nil
                    self.settings.Recent.removeAll { $0.Path.caseInsensitiveCompare(file) == .orderedSame }
                    self.settings.Recent.insert(RecentSplat(Path: file, Count: s.count, Format: s.format, Opened: Date()), at: 0)
                    if self.settings.Recent.count > 12 { self.settings.Recent.removeLast(self.settings.Recent.count - 12) }
                    self.settings.save()
                    self.setTitle(name)
                    self.post(["type": "opened", "path": file, "name": name, "nonce": Self.nonce(), "headset": Library.headset(file)])
                }
            }
        }
        return true
    }

    /// meta.json for a static scene: one frame, a 10 s camera-path timeline, five orbit start views.
    static func staticMeta(_ s: SplatScene, name: String) -> [String: Any] {
        // 3DGS / COLMAP scenes are y-down; Brush writes "Vertical axis: y" for its y-up exports
        let up: [Float] = s.upHint == "y" ? [0, 1, 0] : s.upHint == "z" ? [0, 0, 1] : [0, -1, 0]
        let f0: [Float] = abs(up[2]) > 0.5 ? [0, 1, 0] : [0, 0, 1]
        let r0: [Float] = [f0[1] * up[2] - f0[2] * up[1], f0[2] * up[0] - f0[0] * up[2], f0[0] * up[1] - f0[1] * up[0]]
        let dist = s.radius * 1.7
        func view(_ n: String, _ h: [Float], _ pitchDeg: Double) -> [String: Any] {
            let p = pitchDeg * .pi / 180
            let f = (0..<3).map { Float(Double(h[$0]) * cos(p) - Double(up[$0]) * sin(p)) }
            let eye = (0..<3).map { s.center[$0] - f[$0] * dist }
            return ["name": n, "eye": eye, "target": s.center, "up": up, "fovY": 60.0]
        }
        func neg(_ v: [Float]) -> [Float] { v.map { -$0 } }
        let cameras = [view("front", f0, 15), view("right", neg(r0), 15), view("back", neg(f0), 15), view("left", r0, 15), view("top", f0, 80)]
        return [
            "name": name, "count": s.count, "texWidth": 2048, "texHeight": s.texHeight, "frames": 1, "fps": 30.0,
            "static": true, "timeline": 300, "format": s.format, "camera": cameras[0], "cameras": cameras,
        ]
    }

    // ------------------------------------------------------------------ VR (kept for when macOS gets a PC-VR runtime)
    private func openVR() {
        guard Self.vrSupported else {
            error("PC VR isn't available on macOS (no SteamVR / OpenXR runtime). Use the Windows PC for VR.")
            return
        }
        dataLock.lock(); let open = dataDir != nil || memData != nil; dataLock.unlock()
        if !open { error("Open a model first, then press VR."); return }
        let url = URL(string: "http://localhost:\(server.port)/vr.html")!
        NSWorkspace.shared.open(url)
        error("VR page opened: \(url.absoluteString)\nStart your VR runtime, then press ENTER VR there.")
    }

    // ------------------------------------------------------------------ MP4 export: page renders frames, ffmpeg encodes them
    private func startVideo(width: Int, height: Int, fps: Int) {
        videoLock.lock(); let busy = video?.isRunning == true; videoLock.unlock()
        if busy { post(["type": "videoCancelled", "message": "A video export is already running."]); return }
        guard width > 0, height > 0, let ffmpeg = Tools.ffmpeg() else {
            post(["type": "videoCancelled", "message": "ffmpeg was not found (/opt/homebrew/bin, /usr/local/bin or PATH). Install it with: brew install ffmpeg"])
            return
        }
        let movies = FileManager.default.urls(for: .moviesDirectory, in: .userDomainMask)[0].path
        var dir: String, stem: String
        if let f = openFile { dir = Library.parent(f); stem = ((f as NSString).lastPathComponent as NSString).deletingPathExtension }
        else if let m = openModel { dir = Library.join(m.model, "videos"); stem = Library.name(m.dataset) }
        else { dir = movies; stem = "vrgsplatt" }
        if (try? FileManager.default.createDirectory(atPath: dir, withIntermediateDirectories: true)) == nil
            || !FileManager.default.isWritableFile(atPath: dir) { dir = movies }
        let df = DateFormatter(); df.locale = Locale(identifier: "en_US_POSIX"); df.dateFormat = "yyyyMMdd_HHmmss"
        let fileName = "\(stem)_path_\(height)p_\(df.string(from: Date())).mp4"

        let go: (String) -> Void = { [weak self] out in self?.launchFfmpeg(ffmpeg, out: out, width: width, height: height, fps: fps) }
        // VRGSPLATT_VIDEO_OUT=<folder> skips the dialog (scripted tests)
        if let auto = ProcessInfo.processInfo.environment["VRGSPLATT_VIDEO_OUT"], !auto.isEmpty {
            go(Library.join(auto, fileName)); return
        }
        let panel = NSSavePanel()
        panel.title = "Save camera-path video"
        panel.allowedContentTypes = [.mpeg4Movie]
        panel.directoryURL = URL(fileURLWithPath: dir, isDirectory: true)
        panel.nameFieldStringValue = fileName
        panel.canCreateDirectories = true
        panel.beginSheetModal(for: window) { [weak self] res in
            if res == .OK, let url = panel.url { go(url.path) } else { self?.post(["type": "videoCancelled"]) }
        }
    }

    private func launchFfmpeg(_ ffmpeg: String, out: String, width: Int, height: Int, fps: Int) {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: ffmpeg)
        p.arguments = ["-hide_banner", "-loglevel", "error", "-y", "-f", "rawvideo", "-pix_fmt", "rgb24", "-s", "\(width)x\(height)",
                       "-r", String(fps), "-i", "-", "-c:v", "libx264", "-preset", "medium", "-crf", "17", "-pix_fmt", "yuv420p",
                       "-movflags", "+faststart", out]
        p.environment = Tools.childEnvironment()
        let stdin = Pipe(), stderr = Pipe()
        p.standardInput = stdin
        p.standardError = stderr
        p.standardOutput = FileHandle.nullDevice
        videoLock.lock(); videoTail.removeAll(); videoLock.unlock()
        readLines(stderr, line: { [weak self] l in
            guard let self, !l.trimmingCharacters(in: .whitespaces).isEmpty else { return }
            self.videoLock.lock(); self.videoTail.append(l); if self.videoTail.count > 8 { self.videoTail.removeFirst() }; self.videoLock.unlock()
        })
        do { try p.run() } catch {
            post(["type": "videoCancelled", "message": "Could not start ffmpeg: \(error.localizedDescription)"]); return
        }
        videoLock.lock(); video = p; videoIn = stdin.fileHandleForWriting; videoPath = out; videoLock.unlock()
        post(["type": "videoReady", "path": out])
    }

    /// POST /video/frame (HTTP server thread): raw RGB24 frame -> ffmpeg's stdin.
    private func videoFrame(_ body: Data) -> HTTPResponse {
        videoLock.lock(); let p = video, h = videoIn; videoLock.unlock()
        guard let p, let h, p.isRunning, !body.isEmpty else { return HTTPResponse(status: 409, reason: "No video") }
        do { try h.write(contentsOf: body); return .ok() } catch { return HTTPResponse(status: 500, reason: "ffmpeg stopped") }
    }

    private func endVideo(cancel: Bool) {
        videoLock.lock()
        let p = video, h = videoIn, file = videoPath
        video = nil; videoIn = nil
        videoLock.unlock()
        guard let p else { return }
        if cancel {
            DispatchQueue.global().async {
                try? h?.close()
                Tools.killTree(p.processIdentifier)
                p.waitUntilExit()
                if let file { try? FileManager.default.removeItem(atPath: file) }
            }
            return
        }
        DispatchQueue.global().async { [weak self] in
            try? h?.close()
            p.waitUntilExit()
            let code = p.terminationStatus
            DispatchQueue.main.async {
                guard let self else { return }
                let ok = code == 0 && file != nil && Library.exists(file!)
                self.videoLock.lock(); let msg = self.videoTail.joined(separator: "\n"); self.videoLock.unlock()
                self.post(["type": "videoDone", "ok": ok, "path": file ?? "", "message": ok ? "" : msg])
                if ok, let file { NSWorkspace.shared.activateFileViewerSelecting([URL(fileURLWithPath: file)]) }
            }
        }
    }

    // ------------------------------------------------------------------ web view housekeeping
    func webView(_ webView: WKWebView, decidePolicyFor action: WKNavigationAction, decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
        guard let url = action.request.url else { decisionHandler(.cancel); return }
        if url.host == "127.0.0.1" && url.port.map(UInt16.init) == server.port { decisionHandler(.allow); return }
        if url.scheme == "about" { decisionHandler(.allow); return }
        if ["http", "https"].contains(url.scheme ?? "") { NSWorkspace.shared.open(url) }
        decisionHandler(.cancel)
    }

    func webViewWebContentProcessDidTerminate(_ webView: WKWebView) {
        pageReady = false
        webView.reload()
    }

    func webView(_ webView: WKWebView, runJavaScriptAlertPanelWithMessage message: String, initiatedByFrame frame: WKFrameInfo,
                 completionHandler: @escaping () -> Void) {
        let a = NSAlert(); a.messageText = "VRGSPLATT"; a.informativeText = message
        a.beginSheetModal(for: window) { _ in completionHandler() }
    }

    /// The page's prompt(): TRAINING › WI-FI asks for the headset address, which headset and the 4-digit code with it.
    /// WKWebView returns null for prompt() unless the app shows the dialog itself.
    func webView(_ webView: WKWebView, runJavaScriptTextInputPanelWithPrompt prompt: String, defaultText: String?,
                 initiatedByFrame frame: WKFrameInfo, completionHandler: @escaping (String?) -> Void) {
        let a = NSAlert()
        a.messageText = "VRGSPLATT"
        a.informativeText = prompt
        a.addButton(withTitle: "OK"); a.addButton(withTitle: "Cancel")
        let field = NSTextField(string: defaultText ?? "")
        field.frame = NSRect(x: 0, y: 0, width: 280, height: 24)
        a.accessoryView = field
        a.window.initialFirstResponder = field
        a.beginSheetModal(for: window) { completionHandler($0 == .alertFirstButtonReturn ? field.stringValue : nil) }
    }

    /// Links that open a new window (target=_blank, window.open) go to the default browser.
    func webView(_ webView: WKWebView, createWebViewWith configuration: WKWebViewConfiguration, for action: WKNavigationAction,
                 windowFeatures: WKWindowFeatures) -> WKWebView? {
        if let url = action.request.url, ["http", "https", "mailto"].contains(url.scheme ?? "") { NSWorkspace.shared.open(url) }
        return nil
    }

    func webView(_ webView: WKWebView, runJavaScriptConfirmPanelWithMessage message: String, initiatedByFrame frame: WKFrameInfo,
                 completionHandler: @escaping (Bool) -> Void) {
        let a = NSAlert(); a.messageText = "VRGSPLATT"; a.informativeText = message
        a.addButton(withTitle: "OK"); a.addButton(withTitle: "Cancel")
        a.beginSheetModal(for: window) { completionHandler($0 == .alertFirstButtonReturn) }
    }
}
