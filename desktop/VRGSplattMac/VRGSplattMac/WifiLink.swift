// VRGSPLATT macOS: TRAINING tab › WI-FI. Port of desktop/VRGSplattWindows/WifiLink.cs (Windows 1.1.0).
// Copies captures from a headset running VRGSPLATT's SEND TO COMPUTER screen over the local network: no developer
// mode, no USB, no adb. The headset is the server, so this app only makes outgoing connections.
//   find   UDP broadcast "VRGSPLATT?1" to port 47861 (or GET http://<address>/hello for an address typed in)
//   copy   GET /captures, then GET /tar/<session> for each capture not on this computer yet; needs X-VRG-Code
// macOS 15+ asks once for Local Network access (NSLocalNetworkUsageDescription in Info.plist).
import Foundation

enum WifiLink {
    static let httpPort = 47860, discoveryPort: UInt16 = 47861

    struct Headset { let name: String; let host: String; let port: Int
        var json: [String: Any] { ["name": name, "host": host, "port": port] }
    }

    struct WifiError: LocalizedError {
        let message: String
        init(_ m: String) { message = m }
        var errorDescription: String? { message }
    }

    // ------------------------------------------------------------------ find
    /// Broadcasts on every IPv4 network this computer is on and collects the answers for 1.5 s (blocking: call off main).
    static func discover() -> [Headset] {
        let fd = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP)
        guard fd >= 0 else { return [] }
        defer { close(fd) }
        var on: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_BROADCAST, &on, socklen_t(MemoryLayout<Int32>.size))
        var any = sockaddr_in(); any.sin_family = sa_family_t(AF_INET); any.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        _ = withUnsafePointer(to: &any) { $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) } }

        let ask = Array("VRGSPLATT?1".utf8)
        var found: [String: Headset] = [:]
        let start = Date()
        var round = 0
        var nextSend = start
        var buf = [UInt8](repeating: 0, count: 4096)
        while Date().timeIntervalSince(start) < 1.5 {
            if round < 3 && Date() >= nextSend {   // Wi-Fi drops the odd broadcast
                for t in broadcastTargets() {
                    var to = sockaddr_in()
                    to.sin_family = sa_family_t(AF_INET); to.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
                    to.sin_port = discoveryPort.bigEndian; to.sin_addr.s_addr = t
                    _ = withUnsafePointer(to: &to) { p in
                        p.withMemoryRebound(to: sockaddr.self, capacity: 1) { sendto(fd, ask, ask.count, 0, $0, socklen_t(MemoryLayout<sockaddr_in>.size)) }
                    }
                }
                round += 1
                nextSend = Date().addingTimeInterval(0.35)
            }
            var pfd = pollfd(fd: fd, events: Int16(POLLIN), revents: 0)
            guard poll(&pfd, 1, 100) > 0 else { continue }
            var from = sockaddr_in(); var len = socklen_t(MemoryLayout<sockaddr_in>.size)
            let n = withUnsafeMutablePointer(to: &from) { p in
                p.withMemoryRebound(to: sockaddr.self, capacity: 1) { recvfrom(fd, &buf, buf.count, 0, $0, &len) }
            }
            guard n > 0 else { continue }
            var addr = from.sin_addr
            var text = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
            inet_ntop(AF_INET, &addr, &text, socklen_t(INET_ADDRSTRLEN))
            let host = String(cString: text)
            if let h = parseHello(Data(buf[0..<n]), host: host) { found[h.host] = h }
        }
        return found.values.sorted { $0.name < $1.name }
    }

    /// 255.255.255.255 plus each up IPv4 interface's subnet broadcast address (network byte order).
    static func broadcastTargets() -> [in_addr_t] {
        var targets: [in_addr_t] = [INADDR_BROADCAST]
        var ifs: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&ifs) == 0, let first = ifs else { return targets }
        defer { freeifaddrs(ifs) }
        var p: UnsafeMutablePointer<ifaddrs>? = first
        while let i = p {
            defer { p = i.pointee.ifa_next }
            let flags = Int32(i.pointee.ifa_flags)
            guard flags & IFF_UP != 0, flags & IFF_LOOPBACK == 0, let a = i.pointee.ifa_addr, a.pointee.sa_family == sa_family_t(AF_INET),
                  let m = i.pointee.ifa_netmask else { continue }
            let ip = a.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee.sin_addr.s_addr }
            let mask = m.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee.sin_addr.s_addr }
            let b = ip | ~mask
            if !targets.contains(b) { targets.append(b) }
        }
        return targets
    }

    /// For an address typed in by hand ("192.168.1.23" or "192.168.1.23:47860").
    static func hello(_ address: String) async throws -> [Headset] {
        var host = address, port = httpPort
        if let c = address.lastIndex(of: ":"), c > address.startIndex, let p = Int(address[address.index(after: c)...]) {
            host = String(address[..<c]); port = p
        }
        var tmp = in_addr()
        guard inet_pton(AF_INET, host, &tmp) == 1 else { throw WifiError("\"\(address)\" is not an address like 192.168.1.23") }
        var req = URLRequest(url: URL(string: "http://\(host):\(port)/hello")!, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 4)
        req.httpMethod = "GET"
        let data: Data
        do { (data, _) = try await session.data(for: req) }
        catch { throw WifiError("No answer from \(address). Is SEND TO COMPUTER open in the headset, on the same Wi-Fi?") }
        guard let h = parseHello(data, host: host) else { throw WifiError("\(address) is not a VRGSPLATT headset.") }
        return [h]
    }

    static func parseHello(_ data: Data, host: String) -> Headset? {
        guard let n = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any], n["app"] as? String == "VRGSPLATT" else { return nil }
        let label = Library.deviceLabel(n["name"] as? String ?? "")
        return Headset(name: label.isEmpty ? "HEADSET" : label, host: host, port: (n["port"] as? NSNumber)?.intValue ?? httpPort)
    }

    static let session: URLSession = {
        let c = URLSessionConfiguration.ephemeral
        c.requestCachePolicy = .reloadIgnoringLocalCacheData
        c.urlCache = nil
        c.waitsForConnectivity = false
        return URLSession(configuration: c)
    }()

    static func safeSession(_ n: String) -> Bool {
        n.count > 0 && n.count <= 80 && n.unicodeScalars.allSatisfy { $0.isASCII && (CharacterSet.alphanumerics.contains($0) || $0 == "_" || $0 == "-") }
    }

    static func fmtSize(_ bytes: Int64) -> String {
        if bytes >= 1 << 30 { return String(format: "%.1f GB", Double(bytes) / Double(1 << 30)) }
        if bytes >= 1 << 20 { return String(format: "%.0f MB", Double(bytes) / Double(1 << 20)) }
        return String(format: "%.0f KB", Double(bytes) / 1024)
    }
}

/// One Wi-Fi copy: GET /captures, then each new capture's tar stream, extracted into <captures>/<name>.part and
/// renamed to <name> when complete. Runs on its own URLSession so it can be cancelled.
final class WifiTransfer: NSObject, URLSessionDataDelegate {
    let host: String, port: Int, code: String, name: String, captures: String
    // progress, written by the copy and read by the app's 0.5 s timer
    private let progLock = NSLock()
    private var done: Int64 = 0, total: Int64 = 0
    private var step = 0, steps = 1
    private var stage = "CONNECTING"
    func progress() -> (done: Int64, total: Int64, step: Int, steps: Int, stage: String) {
        progLock.lock(); defer { progLock.unlock() }
        return (done, total, step, steps, stage)
    }
    private func setProgress(_ f: (WifiTransfer) -> Void) { progLock.lock(); f(self); progLock.unlock() }
    private(set) var cancelled = false
    private var urlSession: URLSession!
    private var current: (extract: TarExtractor, done: CheckedContinuation<Void, Error>)?
    private var currentTask: URLSessionDataTask?
    private let lock = NSLock()

    init(host: String, port: Int, code: String, name: String, captures: String) {
        self.host = host; self.port = port; self.code = code; self.name = name; self.captures = captures
        super.init()
        let c = URLSessionConfiguration.ephemeral
        c.urlCache = nil
        c.timeoutIntervalForRequest = 120          // idle time between bytes, not the whole download
        c.timeoutIntervalForResource = 7 * 24 * 3600
        urlSession = URLSession(configuration: c, delegate: self, delegateQueue: nil)
    }

    func cancel() {
        lock.lock(); cancelled = true; let t = currentTask; lock.unlock()
        t?.cancel()
        urlSession.invalidateAndCancel()
    }

    private func request(_ path: String, timeout: TimeInterval) -> URLRequest {
        var r = URLRequest(url: URL(string: "http://\(host):\(port)/\(path)")!, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: timeout)
        r.setValue(code.trimmingCharacters(in: .whitespaces), forHTTPHeaderField: "X-VRG-Code")
        return r
    }

    /// Runs the copy; `log` gets job lines. Returns the jobDone (ok, message).
    func run(log: @escaping (String) -> Void) async -> (ok: Bool, message: String) {
        let started = Date()
        var partial: String?
        defer { if let p = partial { try? FileManager.default.removeItem(atPath: p) } }
        do {
            log("Connecting to \(name) at \(host):\(port)")
            let (data, res) = try await WifiLink.session.data(for: request("captures", timeout: 30))   // cancelled with its Task
            try checkCancel()
            let status = (res as? HTTPURLResponse)?.statusCode ?? 0
            if status == 403 { throw WifiLink.WifiError("Wrong code. Type the 4 digits shown in the headset (5 wrong tries make a new code).") }
            guard (200..<300).contains(status) else { throw WifiLink.WifiError("The headset answered \(status) for the capture list.") }
            guard let list = (try? JSONSerialization.jsonObject(with: data)) as? [[String: Any]] else {
                throw WifiLink.WifiError("The headset sent a capture list this app can't read.")
            }
            let todo = list.compactMap { x -> (name: String, bytes: Int64, mode: String)? in
                guard let n = x["name"] as? String else { return nil }
                return (n, (x["bytes"] as? NSNumber)?.int64Value ?? 0, x["mode"] as? String ?? "scan")
            }.filter { WifiLink.safeSession($0.name) && !FileManager.default.fileExists(atPath: Library.join(captures, $0.name, "session.json")) }
            log("\(list.count) capture\(list.count == 1 ? "" : "s") on the headset, \(todo.count) new")
            setProgress { $0.total = todo.reduce(0) { $0 + $1.bytes }; $0.steps = max(todo.count, 1) }
            var copied = 0
            for t in todo {
                try checkCancel()
                setProgress { $0.step += 1; $0.stage = "COPYING \(t.name)" }
                log("==> \(t.name)  (\(t.mode == "4d" ? "4D" : "SCAN"), \(WifiLink.fmtSize(t.bytes)))")
                let t0 = Date()
                let part = Library.join(captures, t.name + ".part")
                partial = part
                try? FileManager.default.removeItem(atPath: part)
                try FileManager.default.createDirectory(atPath: part, withIntermediateDirectories: true)
                let esc = t.name.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed.subtracting(CharacterSet(charactersIn: "/"))) ?? t.name
                try await download(request("tar/" + esc, timeout: 120), into: part)
                let final = Library.join(captures, t.name)
                if FileManager.default.fileExists(atPath: final) { try FileManager.default.removeItem(atPath: final) }   // an earlier copy without session.json
                try FileManager.default.moveItem(atPath: part, toPath: final)
                partial = nil
                copied += 1
                let secs = max(Date().timeIntervalSince(t0), 0.1)
                log(String(format: "    done in %.0f s (%@/s)", secs, WifiLink.fmtSize(Int64(Double(t.bytes) / secs))))
            }
            let mins = Int((Date().timeIntervalSince(started) / 60).rounded())
            return (true, todo.isEmpty ? "Nothing new on \(name): every capture is already on this computer."
                                       : "Copied \(copied) capture\(copied == 1 ? "" : "s") from \(name) over Wi-Fi in \(mins) min")
        } catch {
            if cancelled || error is CancellationError || (error as? URLError)?.code == .cancelled { return (false, "Wi-Fi copy cancelled") }
            if let e = error as? WifiLink.WifiError { return (false, e.message) }
            if let e = error as? TarExtractor.TarError { return (false, "Lost the connection to \(name): \(e.message). Keep SEND TO COMPUTER open and the headset on, then press WI-FI again (finished captures are kept).") }
            let ns = error as NSError
            if ns.domain == NSURLErrorDomain || ns.domain == NSPOSIXErrorDomain {
                return (false, "Lost the connection to \(name): \(ns.localizedDescription) Keep SEND TO COMPUTER open and the headset on, then press WI-FI again (finished captures are kept).")
            }
            return (false, error.localizedDescription)
        }
    }

    private func checkCancel() throws { if cancelled { throw CancellationError() } }

    /// Streams one tar response straight into the extractor: never holds a whole capture in memory.
    private func download(_ req: URLRequest, into dir: String) async throws {
        let extractor = try TarExtractor(root: dir)
        try await withCheckedThrowingContinuation { (cont: CheckedContinuation<Void, Error>) in
            lock.lock()
            if cancelled { lock.unlock(); cont.resume(throwing: CancellationError()); return }
            current = (extractor, cont)
            let task = urlSession.dataTask(with: req)
            currentTask = task
            lock.unlock()
            task.resume()
        }
    }

    // URLSessionDataDelegate (its own serial queue)
    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive response: URLResponse,
                    completionHandler: @escaping (URLSession.ResponseDisposition) -> Void) {
        let status = (response as? HTTPURLResponse)?.statusCode ?? 0
        if status == 403 { finish(WifiLink.WifiError("Wrong code. Type the 4 digits shown in the headset (5 wrong tries make a new code).")); completionHandler(.cancel); return }
        if !(200..<300).contains(status) { finish(WifiLink.WifiError("The headset answered \(status) for a capture.")); completionHandler(.cancel); return }
        completionHandler(.allow)
    }

    func urlSession(_ session: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
        lock.lock(); let ex = current?.extract; lock.unlock()
        guard let ex else { return }
        do {
            try ex.feed(data)
            setProgress { $0.done += Int64(data.count) }
        } catch {
            finish(error); dataTask.cancel()
        }
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        if let error { finish(error); return }
        lock.lock(); let ex = current?.extract; lock.unlock()
        do { try ex?.finish(); finish(nil) } catch { finish(error) }
    }

    private func finish(_ error: Error?) {
        lock.lock()
        let c = current; current = nil; currentTask = nil
        lock.unlock()
        c?.extract.close()
        if let error { c?.done.resume(throwing: error) } else { c?.done.resume() }
    }
}

/// Push-style tar reader: 512-byte headers (ustar prefix + name, octal or base-256 size), data padded to 512, GNU 'L'
/// long names and pax 'x' path records. Writes regular files only, and rejects any path that would land outside root.
final class TarExtractor {
    struct TarError: LocalizedError {
        let message: String
        init(_ m: String) { message = m }
        var errorDescription: String? { message }
    }

    private let root: String
    private var buf = Data()
    private enum State { case header, data(remaining: Int64, pad: Int, kind: Kind), end }
    private enum Kind { case file(FileHandle), longName, pax, skip }
    private var state: State = .header
    private var meta = Data()                  // collected 'L' / 'x' payload
    private var nextName: String?              // from a GNU long name or a pax path record
    private var zeroBlocks = 0

    init(root: String) throws {
        self.root = (URL(fileURLWithPath: root).standardizedFileURL.path as NSString).standardizingPath
    }

    func feed(_ data: Data) throws {
        buf.append(data)
        var pos = buf.startIndex
        defer { buf.removeSubrange(buf.startIndex..<pos) }
        while true {
            switch state {
            case .end:
                pos = buf.endIndex; return
            case .header:
                guard buf.endIndex - pos >= 512 else { return }
                let h = buf[pos..<pos + 512]
                pos += 512
                try header(Data(h))
            case let .data(remaining, pad, kind):
                if remaining > 0 {
                    let avail = buf.endIndex - pos
                    if avail == 0 { return }
                    let n = Int(min(Int64(avail), remaining))
                    let chunk = buf[pos..<pos + n]
                    pos += n
                    switch kind {
                    case let .file(fh): try fh.write(contentsOf: chunk)
                    case .longName, .pax: meta.append(chunk)
                    case .skip: break
                    }
                    state = .data(remaining: remaining - Int64(n), pad: pad, kind: kind)
                } else {
                    guard buf.endIndex - pos >= pad else { return }
                    pos += pad
                    endEntry(kind)
                    state = .header
                }
            }
        }
    }

    func finish() throws {
        if case .data(let remaining, _, _) = state, remaining > 0 { throw TarError("the transfer ended in the middle of a file") }
        close()
    }

    func close() {
        if case let .data(_, _, .file(fh)) = state { try? fh.close() }
        state = .end
    }

    private func header(_ h: Data) throws {
        if h.allSatisfy({ $0 == 0 }) { zeroBlocks += 1; if zeroBlocks >= 2 { state = .end }; return }
        zeroBlocks = 0
        // checksum: sum of the header with the checksum field read as spaces
        var sum = 0
        for (i, b) in h.enumerated() { sum += (148..<156).contains(i) ? 32 : Int(b) }
        guard let stored = octal(h, 148, 8), stored == sum else { throw TarError("the transfer is not a valid tar stream") }

        let type = h[h.startIndex + 156]
        guard let size = number(h, 124, 12), size >= 0 else { throw TarError("bad size in the transfer") }
        let pad = Int((512 - size % 512) % 512)
        var name = str(h, 0, 100)
        if str(h, 257, 5) == "ustar" { let prefix = str(h, 345, 155); if !prefix.isEmpty { name = prefix + "/" + name } }
        if let n = nextName { name = n; nextName = nil }

        switch type {
        case UInt8(ascii: "L"):
            meta = Data(); state = .data(remaining: size, pad: pad, kind: .longName)
        case UInt8(ascii: "x"):
            meta = Data(); state = .data(remaining: size, pad: pad, kind: .pax)
        case UInt8(ascii: "0"), 0:
            let dest = try safePath(name)
            try FileManager.default.createDirectory(atPath: (dest as NSString).deletingLastPathComponent, withIntermediateDirectories: true)
            guard FileManager.default.createFile(atPath: dest, contents: nil), let fh = FileHandle(forWritingAtPath: dest) else {
                throw TarError("could not write \(name)")
            }
            state = .data(remaining: size, pad: pad, kind: .file(fh))
            if size == 0 { try? fh.close(); state = .header }
        default:   // directories, links, global pax headers, …: regular files only
            state = size > 0 ? .data(remaining: size, pad: pad, kind: .skip) : .header
        }
    }

    private func endEntry(_ kind: Kind) {
        switch kind {
        case let .file(fh): try? fh.close()
        case .longName:
            nextName = String(decoding: meta.prefix { $0 != 0 }, as: UTF8.self)
        case .pax:
            // records "<len> key=value\n"
            let text = String(decoding: meta, as: UTF8.self)
            for line in text.split(separator: "\n") {
                guard let sp = line.firstIndex(of: " ") else { continue }
                let kv = line[line.index(after: sp)...]
                if kv.hasPrefix("path=") { nextName = String(kv.dropFirst(5)) }
            }
        case .skip: break
        }
        meta = Data()
    }

    /// root + name, refusing absolute names, "..", and anything that resolves outside root.
    private func safePath(_ name: String) throws -> String {
        let parts = name.split(separator: "/", omittingEmptySubsequences: true).filter { $0 != "." }
        guard !name.hasPrefix("/"), !parts.isEmpty, !parts.contains(".."), !name.contains("\0") else {
            throw TarError("unsafe path in transfer: \(name)")
        }
        let dest = ((root as NSString).appendingPathComponent(parts.joined(separator: "/")) as NSString).standardizingPath
        guard dest.hasPrefix(root + "/") else { throw TarError("unsafe path in transfer: \(name)") }
        return dest
    }

    private func str(_ h: Data, _ off: Int, _ len: Int) -> String {
        let s = h[h.startIndex + off..<h.startIndex + off + len]
        return String(decoding: s.prefix { $0 != 0 }, as: UTF8.self)
    }

    private func octal(_ h: Data, _ off: Int, _ len: Int) -> Int? {
        let s = str(h, off, len).trimmingCharacters(in: CharacterSet(charactersIn: " \0"))
        return s.isEmpty ? 0 : Int(s, radix: 8)
    }

    /// Octal, or GNU base-256 when the top bit of the first byte is set (files over 8 GB).
    private func number(_ h: Data, _ off: Int, _ len: Int) -> Int64? {
        let first = h[h.startIndex + off]
        if first & 0x80 != 0 {
            var v: Int64 = Int64(first & 0x7F)
            for i in 1..<len { v = (v << 8) | Int64(h[h.startIndex + off + i]) }
            return v
        }
        return octal(h, off, len).map(Int64.init)
    }
}
