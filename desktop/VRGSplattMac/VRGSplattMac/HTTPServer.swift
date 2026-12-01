// VRGSPLATT macOS: a tiny HTTP/1.1 server on 127.0.0.1 (Network.framework) that serves the page, the open
// model's frames and receives the MP4 export's frames (POST /video/frame). It replaces WebView2's
// WebResourceRequested hook in Program.cs; WKURLSchemeHandler would drop POST bodies.
// A fixed port (47815, then the next free one) keeps the page's localStorage origin stable between launches.
import Foundation
import Network

struct HTTPRequest {
    let method: String
    let path: String           // percent-decoded, without the leading "/" and without the query
    let headers: [String: String]   // lower-cased names
    let body: Data
}

enum HTTPBody {
    case none
    case data(Data, contentType: String)
    case file(String, contentType: String)
}

struct HTTPResponse {
    var status: Int
    var reason: String
    var body: HTTPBody = .none
    static func ok(_ body: HTTPBody = .none) -> HTTPResponse { HTTPResponse(status: 200, reason: "OK", body: body) }
    static let notFound = HTTPResponse(status: 404, reason: "Not Found")
}

final class HTTPServer {
    typealias Handler = (HTTPRequest) -> HTTPResponse

    private let queue = DispatchQueue(label: "vrgsplatt.http", attributes: .concurrent)
    private var listener: NWListener?
    private(set) var port: UInt16 = 0
    private let handler: Handler
    private static let maxBody = 256 << 20   // an 8K RGB frame is ~100 MB

    init(handler: @escaping Handler) { self.handler = handler }

    /// Starts on the first free port in `ports`; calls `ready` on the main queue with the port, or nil.
    func start(ports: ClosedRange<UInt16> = 47815...47834, ready: @escaping (UInt16?) -> Void) {
        tryPort(ports.lowerBound, last: ports.upperBound, ready: ready)
    }

    func stop() { listener?.cancel(); listener = nil }

    private func tryPort(_ p: UInt16, last: UInt16, ready: @escaping (UInt16?) -> Void) {
        guard p <= last, let nwPort = NWEndpoint.Port(rawValue: p) else { DispatchQueue.main.async { ready(nil) }; return }
        let params = NWParameters.tcp
        params.allowLocalEndpointReuse = true
        params.requiredLocalEndpoint = .hostPort(host: .ipv4(.loopback), port: nwPort)
        let l: NWListener
        do { l = try NWListener(using: params) } catch { tryPort(p + 1, last: last, ready: ready); return }
        var settled = false
        l.stateUpdateHandler = { [weak self] state in
            guard let self, !settled else { return }
            switch state {
            case .ready:
                settled = true
                self.listener = l; self.port = p
                DispatchQueue.main.async { ready(p) }
            case .failed, .cancelled:
                settled = true
                l.cancel()
                self.tryPort(p + 1, last: last, ready: ready)
            default: break
            }
        }
        l.newConnectionHandler = { [weak self] c in self?.accept(c) }
        l.start(queue: queue)
    }

    // ------------------------------------------------------------------ connections
    private func accept(_ c: NWConnection) {
        c.start(queue: queue)
        readRequest(c, buffer: Data())
    }

    private func readRequest(_ c: NWConnection, buffer: Data) {
        c.receive(minimumIncompleteLength: 1, maximumLength: 1 << 20) { [weak self] data, _, done, err in
            guard let self else { c.cancel(); return }
            var buf = buffer
            if let data { buf.append(data) }
            if err != nil { c.cancel(); return }
            if let end = buf.range(of: Data("\r\n\r\n".utf8)) {
                guard let head = self.parseHead(buf[..<end.lowerBound]) else { self.send(c, HTTPResponse(status: 400, reason: "Bad Request"), keepAlive: false); return }
                let len = Int(head.headers["content-length"] ?? "0") ?? 0
                if len < 0 || len > Self.maxBody { self.send(c, HTTPResponse(status: 413, reason: "Too Large"), keepAlive: false); return }
                let body = Data(buf[end.upperBound...])
                self.readBody(c, head: head, body: body, length: len)
            } else if done || buf.count > 64 << 10 {
                c.cancel()
            } else {
                self.readRequest(c, buffer: buf)
            }
        }
    }

    private struct Head { let method: String; let target: String; let headers: [String: String] }

    private func parseHead(_ d: Data) -> Head? {
        let text = String(decoding: d, as: UTF8.self)
        var lines = text.components(separatedBy: "\r\n")
        guard !lines.isEmpty else { return nil }
        let first = lines.removeFirst().split(separator: " ")
        guard first.count >= 2 else { return nil }
        var headers: [String: String] = [:]
        for l in lines {
            guard let i = l.firstIndex(of: ":") else { continue }
            headers[l[..<i].trimmingCharacters(in: .whitespaces).lowercased()] = l[l.index(after: i)...].trimmingCharacters(in: .whitespaces)
        }
        return Head(method: String(first[0]), target: String(first[1]), headers: headers)
    }

    private func readBody(_ c: NWConnection, head: Head, body: Data, length: Int) {
        if body.count >= length {
            handle(c, head: head, body: body.prefix(length))
            return
        }
        c.receive(minimumIncompleteLength: 1, maximumLength: max(1, min(8 << 20, length - body.count))) { [weak self] data, _, done, err in
            guard let self, err == nil else { c.cancel(); return }
            var b = body
            if let data { b.append(data) }
            if done && b.count < length { c.cancel(); return }
            self.readBody(c, head: head, body: b, length: length)
        }
    }

    private func handle(_ c: NWConnection, head: Head, body: Data) {
        // only answer requests addressed to us by IP (blocks DNS-rebinding pages in a browser)
        let host = head.headers["host"] ?? ""
        guard host == "127.0.0.1:\(port)" || host == "localhost:\(port)" else {
            send(c, HTTPResponse(status: 403, reason: "Forbidden"), keepAlive: false); return
        }
        if head.method == "POST", let origin = head.headers["origin"], origin != "http://127.0.0.1:\(port)" {
            send(c, HTTPResponse(status: 403, reason: "Forbidden"), keepAlive: false); return
        }
        var target = head.target
        if let q = target.firstIndex(where: { $0 == "?" || $0 == "#" }) { target = String(target[..<q]) }
        let path = String((target.removingPercentEncoding ?? target).drop(while: { $0 == "/" }))
        let req = HTTPRequest(method: head.method, path: path, headers: head.headers, body: body)
        let res = handler(req)
        let keepAlive = (head.headers["connection"] ?? "").lowercased() != "close"
        send(c, res, keepAlive: keepAlive)
    }

    // ------------------------------------------------------------------ responses
    private func send(_ c: NWConnection, _ res: HTTPResponse, keepAlive: Bool) {
        var length = 0
        var type: String?
        var file: FileHandle?
        switch res.body {
        case .none: break
        case let .data(d, ct): length = d.count; type = ct
        case let .file(path, ct):
            if let fh = FileHandle(forReadingAtPath: path), let size = try? fh.seekToEnd() {
                try? fh.seek(toOffset: 0)
                file = fh; length = Int(size); type = ct
            } else {
                send(c, .notFound, keepAlive: keepAlive); return
            }
        }
        var head = "HTTP/1.1 \(res.status) \(res.reason)\r\nContent-Length: \(length)\r\nCache-Control: no-store\r\n"
        if let type { head += "Content-Type: \(type)\r\n" }
        head += keepAlive ? "Connection: keep-alive\r\n\r\n" : "Connection: close\r\n\r\n"
        let after: () -> Void = { [weak self] in
            if keepAlive { self?.readRequest(c, buffer: Data()) } else { c.cancel() }
        }
        switch res.body {
        case let .data(d, _):
            c.send(content: Data(head.utf8) + d, completion: .contentProcessed { err in if err != nil { c.cancel() } else { after() } })
        case .file:
            c.send(content: Data(head.utf8), completion: .contentProcessed { [weak self] err in
                if err != nil { try? file?.close(); c.cancel(); return }
                self?.stream(c, file!, after: after)
            })
        case .none:
            c.send(content: Data(head.utf8), completion: .contentProcessed { err in if err != nil { c.cancel() } else { after() } })
        }
    }

    /// Streams a file in 1 MB pieces so multi-GB models never sit in memory.
    private func stream(_ c: NWConnection, _ fh: FileHandle, after: @escaping () -> Void) {
        let chunk = (try? fh.read(upToCount: 1 << 20)) ?? nil
        guard let chunk, !chunk.isEmpty else { try? fh.close(); after(); return }
        c.send(content: chunk, completion: .contentProcessed { [weak self] err in
            if err != nil { try? fh.close(); c.cancel(); return }
            self?.stream(c, fh, after: after)
        })
    }
}
