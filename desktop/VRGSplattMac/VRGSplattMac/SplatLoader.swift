// VRGSPLATT macOS: port of desktop/VRGSplattWindows/SplatLoader.cs.
// Loads a static Gaussian splat file and packs it into the viewer's frame texture (8 uint32 per splat: xyz float32,
// pad, 3 x packHalf2x16 covariance*4, rgba8), i.e. the same layout export-4d-frames.py writes, so a static scene is
// played as a one-frame 4D model.
// Supported: 3DGS / Brush / Nerfstudio .ply (f_dc, opacity, scale, rot), SuperSplat compressed .ply,
// plain coloured point clouds (.ply with x y z [red green blue]) and antimatter15 .splat.
import Foundation

struct SplatError: LocalizedError {
    let message: String
    init(_ m: String) { message = m }
    var errorDescription: String? { message }
}

final class SplatScene {
    private(set) var count = 0
    private(set) var texHeight = 0
    /// The packed texture (texHeight * 1024 * 8 uint32), served as f00000.bin. Shares memory with the loader.
    private(set) var texture = Data()
    private(set) var format = ""
    private(set) var upHint: String?          // from a "Vertical axis" comment, if any
    private(set) var center: [Float] = [0, 0, 0]
    private(set) var radius: Float = 1

    private static let C0: Float = 0.28209479177387814
    private var tex: UnsafeMutablePointer<UInt32>?
    private var capacity = 0                   // in splats

    deinit { if let tex { tex.deallocate() } }

    static func load(_ path: String, progress: (Double) -> Void) throws -> SplatScene {
        let s = SplatScene()
        if (path as NSString).pathExtension.lowercased() == "splat" { try s.loadSplat(path, progress) }
        else { try s.loadPly(path, progress) }
        if s.count == 0 { throw SplatError("The file contains no visible splats.") }
        s.finish()
        return s
    }

    private func alloc(_ upperBound: Int) throws {
        if upperBound > 16_000_000 {
            throw SplatError("\(upperBound.formatted()) splats is more than the viewer's 16 million limit.")
        }
        capacity = max(1, (upperBound + 1023) / 1024) * 1024
        let n = capacity * 8
        tex = .allocate(capacity: n)
        tex!.initialize(repeating: 0, count: n)
    }

    /// scale is linear, q = (w, x, y, z) unnormalised, rgb/a in 0..1 (a = opacity after sigmoid).
    @inline(__always)
    private func add(_ x: Float, _ y: Float, _ z: Float, _ sx: Float, _ sy: Float, _ sz: Float,
                     _ qw0: Float, _ qx0: Float, _ qy0: Float, _ qz0: Float,
                     _ r: Float, _ g: Float, _ b: Float, _ a: Float) {
        if !(a >= 1 / 255) || !x.isFinite || !y.isFinite || !z.isFinite || count >= capacity { return }
        var qw = qw0, qx = qx0, qy = qy0, qz = qz0
        let qn = (qw * qw + qx * qx + qy * qy + qz * qz).squareRoot()
        if qn < 1e-12 { qw = 1; qx = 0; qy = 0; qz = 0 } else { qw /= qn; qx /= qn; qy /= qn; qz /= qn }
        // R from quaternion, M = R * diag(s), Sigma = M M^T
        let r00 = 1 - 2 * (qy * qy + qz * qz), r01 = 2 * (qx * qy - qw * qz), r02 = 2 * (qx * qz + qw * qy)
        let r10 = 2 * (qx * qy + qw * qz), r11 = 1 - 2 * (qx * qx + qz * qz), r12 = 2 * (qy * qz - qw * qx)
        let r20 = 2 * (qx * qz - qw * qy), r21 = 2 * (qy * qz + qw * qx), r22 = 1 - 2 * (qx * qx + qy * qy)
        let m00 = r00 * sx, m01 = r01 * sy, m02 = r02 * sz
        let m10 = r10 * sx, m11 = r11 * sy, m12 = r12 * sz
        let m20 = r20 * sx, m21 = r21 * sy, m22 = r22 * sz
        let c00 = m00 * m00 + m01 * m01 + m02 * m02, c01 = m00 * m10 + m01 * m11 + m02 * m12, c02 = m00 * m20 + m01 * m21 + m02 * m22
        let c11 = m10 * m10 + m11 * m11 + m12 * m12, c12 = m10 * m20 + m11 * m21 + m12 * m22, c22 = m20 * m20 + m21 * m21 + m22 * m22

        let t = tex! + count * 8
        t[0] = x.bitPattern
        t[1] = y.bitPattern
        t[2] = z.bitPattern
        t[4] = h(c00) | h(c01) << 16
        t[5] = h(c02) | h(c11) << 16
        t[6] = h(c12) | h(c22) << 16
        t[7] = u8(r) | u8(g) << 8 | u8(b) << 16 | u8(a) << 24
        count += 1
    }

    @inline(__always) private func h(_ c: Float) -> UInt32 { halfBits(Swift.max(-65000, Swift.min(65000, c * 4))) }
    @inline(__always) private func u8(_ v: Float) -> UInt32 {
        let x = v * 255 + 0.5
        if !(x > 0) { return 0 }
        if x >= 255 { return 255 }
        return UInt32(x)
    }
    @inline(__always) private static func sigmoid(_ v: Float) -> Float { 1 / (1 + expf(-v)) }

    private func finish() {
        texHeight = (count + 1023) / 1024
        let bytes = texHeight * 1024 * 8 * 4
        let p = tex!
        tex = nil   // ownership moves to the Data
        texture = Data(bytesNoCopy: UnsafeMutableRawPointer(p), count: bytes, deallocator: .custom { ptr, _ in
            ptr.assumingMemoryBound(to: UInt32.self).deallocate()
        })

        // robust centre / size from a sample: per-axis median, 70th percentile distance
        let step = max(1, count / 200_000)
        var xs: [Float] = [], ys: [Float] = [], zs: [Float] = []
        var i = 0
        while i < count {
            xs.append(Float(bitPattern: p[i * 8])); ys.append(Float(bitPattern: p[i * 8 + 1])); zs.append(Float(bitPattern: p[i * 8 + 2]))
            i += step
        }
        func median(_ l: [Float]) -> Float { let a = l.sorted(); return a[a.count / 2] }
        center = [median(xs), median(ys), median(zs)]
        var d = [Float](repeating: 0, count: xs.count)
        for j in 0..<d.count {
            let dx = xs[j] - center[0], dy = ys[j] - center[1], dz = zs[j] - center[2]
            d[j] = (dx * dx + dy * dy + dz * dz).squareRoot()
        }
        d.sort()
        radius = Swift.max(1e-3, d[Int(Double(d.count) * 0.7)])
    }

    // ------------------------------------------------------------------ .splat (antimatter15): 32 bytes per splat
    private func loadSplat(_ path: String, _ progress: (Double) -> Void) throws {
        format = "SPLAT"
        let fh = try openFile(path)
        defer { try? fh.close() }
        let size = try fh.seekToEnd()
        try fh.seek(toOffset: 0)
        let n = Int(size / 32)
        try alloc(n)
        var done = 0
        while done < n {
            let k = min(65536, n - done)
            let buf = try readExactly(fh, k * 32)
            buf.withUnsafeBytes { (raw: UnsafeRawBufferPointer) in
                let b = raw.baseAddress!
                for i in 0..<k {
                    let o = i * 32
                    func f(_ off: Int) -> Float { b.loadUnaligned(fromByteOffset: o + off, as: Float.self) }
                    func q(_ off: Int) -> Float { (Float(raw[o + off]) - 128) / 128 }
                    add(f(0), f(4), f(8), f(12), f(16), f(20), q(28), q(29), q(30), q(31),
                        Float(raw[o + 24]) / 255, Float(raw[o + 25]) / 255, Float(raw[o + 26]) / 255, Float(raw[o + 27]) / 255)
                }
            }
            done += k
            progress(Double(done) / Double(n))
        }
    }

    // ------------------------------------------------------------------ .ply
    private enum PType {
        case i8, u8, i16, u16, i32, u32, f32, f64
        init(_ t: String) throws {
            switch t {
            case "char", "int8": self = .i8
            case "uchar", "uint8": self = .u8
            case "short", "int16": self = .i16
            case "ushort", "uint16": self = .u16
            case "int", "int32": self = .i32
            case "uint", "uint32": self = .u32
            case "float", "float32": self = .f32
            case "double", "float64": self = .f64
            default: throw SplatError("Unknown PLY property type '\(t)'")
            }
        }
        var size: Int {
            switch self { case .i8, .u8: 1; case .i16, .u16: 2; case .i32, .u32, .f32: 4; case .f64: 8 }
        }
        var isFloat: Bool { self == .f32 || self == .f64 }
    }

    private struct Prop { let name: String; let type: PType; let offset: Int; let isList: Bool }
    private final class Element { var name = ""; var count = 0; var props: [Prop] = []; var stride = 0; var hasList = false }

    @inline(__always)
    private static func read(_ b: UnsafeRawPointer, _ p: Prop) -> Double {
        switch p.type {
        case .f32: return Double(b.loadUnaligned(fromByteOffset: p.offset, as: Float.self))
        case .f64: return b.loadUnaligned(fromByteOffset: p.offset, as: Double.self)
        case .u8: return Double(b.load(fromByteOffset: p.offset, as: UInt8.self))
        case .i8: return Double(b.load(fromByteOffset: p.offset, as: Int8.self))
        case .i16: return Double(b.loadUnaligned(fromByteOffset: p.offset, as: Int16.self))
        case .u16: return Double(b.loadUnaligned(fromByteOffset: p.offset, as: UInt16.self))
        case .i32: return Double(b.loadUnaligned(fromByteOffset: p.offset, as: Int32.self))
        case .u32: return Double(b.loadUnaligned(fromByteOffset: p.offset, as: UInt32.self))
        }
    }
    @inline(__always) private static func readF(_ b: UnsafeRawPointer, _ p: Prop) -> Float { Float(read(b, p)) }
    @inline(__always) private static func readU32(_ b: UnsafeRawPointer, _ p: Prop) -> UInt32 {
        if p.type == .u32 || p.type == .i32 { return b.loadUnaligned(fromByteOffset: p.offset, as: UInt32.self) }
        let d = read(b, p)
        return d.isFinite && d >= 0 && d < 4_294_967_296 ? UInt32(d) : 0
    }

    private func loadPly(_ path: String, _ progress: (Double) -> Void) throws {
        let fh = try openFile(path)
        defer { try? fh.close() }
        // ---- header (read in blocks; data starts right after "end_header\n")
        var elements: [Element] = []
        var fmt = ""
        var headerBytes = Data()
        var dataStart: UInt64 = 0
        var first = true
        var lineStart = 0
        scan: while true {
            guard let chunk = try fh.read(upToCount: 4096), !chunk.isEmpty else { throw SplatError("Not a PLY file (no end_header).") }
            headerBytes.append(chunk)
            if headerBytes.count > 1 << 20 { throw SplatError("Not a PLY file.") }
            while let nl = headerBytes[lineStart...].firstIndex(of: 0x0A) {
                let l = String(decoding: headerBytes[lineStart..<nl], as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines)
                lineStart = nl + 1
                if first { if l != "ply" { throw SplatError("Not a PLY file.") }; first = false; continue }
                let w = l.split(separator: " ", omittingEmptySubsequences: true).map(String.init)
                if w.isEmpty { continue }
                if w[0] == "end_header" { dataStart = UInt64(lineStart); break scan }
                if w[0] == "format" { fmt = w.count > 1 ? w[1] : "" }
                else if w[0] == "comment", l.range(of: "Vertical axis:", options: .caseInsensitive) != nil, let c = l.firstIndex(of: ":") {
                    upHint = l[l.index(after: c)...].trimmingCharacters(in: .whitespaces).lowercased()
                }
                else if w[0] == "element", w.count >= 3 {
                    let e = Element(); e.name = w[1]
                    guard let n = Int(w[2]) else { throw SplatError("Bad PLY element count '\(w[2])'.") }
                    e.count = n; elements.append(e)
                }
                else if w[0] == "property", let e = elements.last {
                    if w.count >= 2 && w[1] == "list" { e.hasList = true; e.props.append(Prop(name: w.last!, type: .u8, offset: -1, isList: true)) }
                    else if w.count >= 3 {
                        let t = try PType(w[1])
                        e.props.append(Prop(name: w[2], type: t, offset: e.stride, isList: false)); e.stride += t.size
                    }
                }
            }
        }
        if fmt != "binary_little_endian" {
            throw SplatError("PLY format '\(fmt)' is not supported (only binary_little_endian).")
        }
        try fh.seek(toOffset: dataStart)

        guard let vertex = elements.first(where: { $0.name == "vertex" }) else { throw SplatError("PLY has no vertex element.") }
        let chunk = elements.first(where: { $0.name == "chunk" })
        let compressed = chunk != nil && vertex.props.contains { $0.name == "packed_position" }
        var chunks: [Float]?
        var ci: [String: Int]?
        try alloc(vertex.count)

        for e in elements {
            if e === vertex || (compressed && e === chunk) {
                if e.hasList { throw SplatError("PLY element '\(e.name)' has list properties.") }
                if e === chunk {
                    var map: [String: Int] = [:]
                    for (i, p) in e.props.enumerated() { map[p.name] = i }
                    ci = map
                    let np = e.props.count
                    var c = [Float](repeating: 0, count: e.count * np)
                    let data = try readExactly(fh, e.count * e.stride)
                    data.withUnsafeBytes { raw in
                        let b = raw.baseAddress!
                        for i in 0..<e.count { for j in 0..<np { c[i * np + j] = Self.readF(b + i * e.stride, e.props[j]) } }
                    }
                    chunks = c
                } else if compressed {
                    guard let chunks, let ci, let chunk else { throw SplatError("Compressed PLY: chunk element must come before the vertices.") }
                    try readCompressed(fh, e, chunks, ci, chunk.props.count, progress)
                    format = "COMPRESSED PLY"
                } else {
                    try readStandard(fh, e, progress)
                }
                if e === vertex && (!compressed || chunks != nil) { return }
            } else {
                if e.hasList { throw SplatError("PLY element '\(e.name)' (with list properties) comes before the vertices.") }
                try fh.seek(toOffset: try fh.offset() + UInt64(e.count * e.stride))
            }
        }
    }

    private func readStandard(_ fh: FileHandle, _ e: Element, _ progress: (Double) -> Void) throws {
        func P(_ n: String) -> Prop? { e.props.first { $0.name == n } }
        guard let px = P("x"), let py = P("y"), let pz = P("z") else { throw SplatError("PLY vertices have no x/y/z.") }
        let dc0 = P("f_dc_0"), dc1 = P("f_dc_1"), dc2 = P("f_dc_2")
        let red = P("red") ?? P("r"), green = P("green") ?? P("g"), blue = P("blue") ?? P("b")
        let op = P("opacity"), alpha = P("alpha")
        let s0 = P("scale_0"), s1 = P("scale_1"), s2 = P("scale_2")
        let q0 = P("rot_0"), q1 = P("rot_1"), q2 = P("rot_2"), q3 = P("rot_3")
        let gaussian = s0 != nil && s1 != nil && s2 != nil
        format = gaussian ? "3DGS PLY" : "POINT CLOUD"
        let colorScale: Float = (red?.type.isFloat ?? false) ? 1 : 1 / 255
        let hasDC = dc0 != nil && dc1 != nil && dc2 != nil
        let hasRGB = red != nil && green != nil && blue != nil
        let hasRot = q0 != nil && q1 != nil && q2 != nil && q3 != nil

        // plain point clouds: isotropic splats sized from the bounding box and point count
        var pointSize: Float = 0
        let n = e.count
        let start = try fh.offset()
        if !gaussian {
            var lo: [Float] = [.greatestFiniteMagnitude, .greatestFiniteMagnitude, .greatestFiniteMagnitude]
            var hi: [Float] = [-.greatestFiniteMagnitude, -.greatestFiniteMagnitude, -.greatestFiniteMagnitude]
            var done = 0
            while done < n {
                let k = min(65536, n - done)
                let buf = try readExactly(fh, k * e.stride)
                buf.withUnsafeBytes { raw in
                    let base = raw.baseAddress!
                    for i in 0..<k {
                        let r = base + i * e.stride
                        let x = Self.readF(r, px), y = Self.readF(r, py), z = Self.readF(r, pz)
                        lo[0] = min(lo[0], x); lo[1] = min(lo[1], y); lo[2] = min(lo[2], z)
                        hi[0] = max(hi[0], x); hi[1] = max(hi[1], y); hi[2] = max(hi[2], z)
                    }
                }
                done += k
            }
            let d0 = hi[0] - lo[0], d1 = hi[1] - lo[1], d2 = hi[2] - lo[2]
            let diag = (d0 * d0 + d1 * d1 + d2 * d2).squareRoot()
            pointSize = max(1e-5, diag / Float(max(1, n)).squareRoot() * 0.35)
            try fh.seek(toOffset: start)
        }

        var done = 0
        while done < n {
            let k = min(65536, n - done)
            let buf = try readExactly(fh, k * e.stride)
            buf.withUnsafeBytes { raw in
                let base = raw.baseAddress!
                for i in 0..<k {
                    let r = base + i * e.stride
                    let x = Self.readF(r, px), y = Self.readF(r, py), z = Self.readF(r, pz)
                    var cr: Float = 1, cg: Float = 1, cb: Float = 1
                    if hasDC {
                        cr = 0.5 + Self.C0 * Self.readF(r, dc0!); cg = 0.5 + Self.C0 * Self.readF(r, dc1!); cb = 0.5 + Self.C0 * Self.readF(r, dc2!)
                    } else if hasRGB {
                        cr = Self.readF(r, red!) * colorScale; cg = Self.readF(r, green!) * colorScale; cb = Self.readF(r, blue!) * colorScale
                    }
                    let a: Float = op != nil ? Self.sigmoid(Self.readF(r, op!)) : alpha != nil ? Self.readF(r, alpha!) * colorScale : 1
                    var sx = pointSize, sy = pointSize, sz = pointSize
                    if gaussian { sx = expf(Self.readF(r, s0!)); sy = expf(Self.readF(r, s1!)); sz = expf(Self.readF(r, s2!)) }
                    var qw: Float = 1, qx: Float = 0, qy: Float = 0, qz: Float = 0
                    if hasRot { qw = Self.readF(r, q0!); qx = Self.readF(r, q1!); qy = Self.readF(r, q2!); qz = Self.readF(r, q3!) }
                    add(x, y, z, sx, sy, sz, qw, qx, qy, qz, clamp01(cr), clamp01(cg), clamp01(cb), a)
                }
            }
            done += k
            progress(Double(done) / Double(n))
        }
    }

    /// SuperSplat / PlayCanvas compressed PLY: 256 splats per chunk, positions and scales quantised in the chunk's box.
    private func readCompressed(_ fh: FileHandle, _ e: Element, _ chunks: [Float], _ ci: [String: Int], _ nc: Int,
                                _ progress: (Double) -> Void) throws {
        func P(_ n: String) throws -> Prop {
            guard let p = e.props.first(where: { $0.name == n }) else { throw SplatError("Compressed PLY is missing \(n).") }
            return p
        }
        let pp = try P("packed_position"), pr = try P("packed_rotation"), ps = try P("packed_scale"), pc = try P("packed_color")
        func Ci(_ n: String) throws -> Int {
            guard let i = ci[n] else { throw SplatError("Compressed PLY chunk is missing \(n).") }
            return i
        }
        let mnx = try Ci("min_x"), mny = try Ci("min_y"), mnz = try Ci("min_z"), mxx = try Ci("max_x"), mxy = try Ci("max_y"), mxz = try Ci("max_z")
        let msx = try Ci("min_scale_x"), msy = try Ci("min_scale_y"), msz = try Ci("min_scale_z")
        let xsx = try Ci("max_scale_x"), xsy = try Ci("max_scale_y"), xsz = try Ci("max_scale_z")
        let chunkColor = ci["min_r"] != nil
        let mnr = ci["min_r"] ?? 0, mng = ci["min_g"] ?? 0, mnb = ci["min_b"] ?? 0
        let mxr = ci["max_r"] ?? 0, mxg = ci["max_g"] ?? 0, mxb = ci["max_b"] ?? 0

        @inline(__always) func un(_ v: UInt32, _ bits: UInt32) -> Float { Float(v & ((1 << bits) - 1)) / Float((1 << bits) - 1) }
        @inline(__always) func lerp(_ a: Float, _ b: Float, _ t: Float) -> Float { a + (b - a) * t }
        let sqrt2: Float = 1.41421356

        let n = e.count
        var done = 0
        try chunks.withUnsafeBufferPointer { ch in
            while done < n {
                let k = min(65536, n - done)
                let buf = try readExactly(fh, k * e.stride)
                buf.withUnsafeBytes { raw in
                    let base = raw.baseAddress!
                    for i in 0..<k {
                        let r = base + i * e.stride
                        let c = ((done + i) / 256) * nc
                        if c + nc > ch.count { continue }
                        let vp = Self.readU32(r, pp), vr = Self.readU32(r, pr), vs = Self.readU32(r, ps), vc = Self.readU32(r, pc)
                        let x = lerp(ch[c + mnx], ch[c + mxx], un(vp >> 21, 11))
                        let y = lerp(ch[c + mny], ch[c + mxy], un(vp >> 11, 10))
                        let z = lerp(ch[c + mnz], ch[c + mxz], un(vp, 11))
                        let sx = expf(lerp(ch[c + msx], ch[c + xsx], un(vs >> 21, 11)))
                        let sy = expf(lerp(ch[c + msy], ch[c + xsy], un(vs >> 11, 10)))
                        let sz = expf(lerp(ch[c + msz], ch[c + xsz], un(vs, 11)))
                        // rotation: 2-bit index of the largest component of (x, y, z, w), then the other three at 10 bits
                        let a0 = (un(vr >> 20, 10) - 0.5) * sqrt2, a1 = (un(vr >> 10, 10) - 0.5) * sqrt2, a2 = (un(vr, 10) - 0.5) * sqrt2
                        let m = max(0, 1 - (a0 * a0 + a1 * a1 + a2 * a2)).squareRoot()
                        // q = (x, y, z, w) with the largest one rebuilt from the other three
                        let q: (Float, Float, Float, Float)
                        switch vr >> 30 {
                        case 0: q = (m, a0, a1, a2)
                        case 1: q = (a0, m, a1, a2)
                        case 2: q = (a0, a1, m, a2)
                        default: q = (a0, a1, a2, m)
                        }
                        var cr = un(vc >> 24, 8), cg = un(vc >> 16, 8), cb = un(vc >> 8, 8)
                        let ca = un(vc, 8)
                        if chunkColor { cr = lerp(ch[c + mnr], ch[c + mxr], cr); cg = lerp(ch[c + mng], ch[c + mxg], cg); cb = lerp(ch[c + mnb], ch[c + mxb], cb) }
                        add(x, y, z, sx, sy, sz, q.3, q.0, q.1, q.2, clamp01(cr), clamp01(cg), clamp01(cb), ca)
                    }
                }
                done += k
                progress(Double(done) / Double(n))
            }
        }
    }

    // ------------------------------------------------------------------ helpers
    private func openFile(_ path: String) throws -> FileHandle {
        guard let fh = FileHandle(forReadingAtPath: path) else { throw SplatError("Could not open the file.") }
        return fh
    }

    private func readExactly(_ fh: FileHandle, _ n: Int) throws -> Data {
        var out = Data()
        out.reserveCapacity(n)
        while out.count < n {
            guard let d = try fh.read(upToCount: n - out.count), !d.isEmpty else { throw SplatError("The file ends early (truncated?).") }
            out.append(d)
        }
        return out
    }
}

@inline(__always) private func clamp01(_ v: Float) -> Float { v < 0 ? 0 : v > 1 ? 1 : v.isNaN ? 0 : v }

/// IEEE 754 float -> half bits, round to nearest even (same result as C#'s (Half)value). Works on Intel too.
@inline(__always) func halfBits(_ f: Float) -> UInt32 {
    let x = f.bitPattern
    let sign = (x >> 16) & 0x8000
    let e8 = Int((x >> 23) & 0xFF)
    var mant = x & 0x7F_FFFF
    if e8 == 0xFF { return sign | (mant != 0 ? 0x7E00 : 0x7C00) }
    let exp = e8 - 127 + 15
    if exp >= 31 { return sign | 0x7C00 }
    if exp <= 0 {
        if exp < -10 { return sign }
        mant |= 0x80_0000
        let shift = UInt32(14 - exp)
        var h = mant >> shift
        let rem = mant & ((1 << shift) - 1)
        let half = UInt32(1) << (shift - 1)
        if rem > half || (rem == half && (h & 1) != 0) { h += 1 }
        return sign | h
    }
    var h = UInt32(exp << 10) | (mant >> 13)
    let rem = mant & 0x1FFF
    if rem > 0x1000 || (rem == 0x1000 && (h & 1) != 0) { h += 1 }
    return sign | h
}
