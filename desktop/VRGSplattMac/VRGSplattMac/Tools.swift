// VRGSPLATT macOS: finding command-line tools and running them.
// GUI apps don't inherit the shell PATH, so tools are looked up in the usual Homebrew / SDK folders first,
// and child processes get those folders prepended to their PATH.
import Foundation

enum Tools {
    static let home = FileManager.default.homeDirectoryForCurrentUser.path

    /// Folders searched before PATH, in order.
    static var extraDirs: [String] {
        [
            "/opt/homebrew/bin", "/usr/local/bin",
            home + "/Library/Android/sdk/platform-tools",
            "/usr/local/share/dotnet", home + "/.dotnet",
            "/usr/local/microsoft/powershell/7",
        ]
    }

    static var pathDirs: [String] {
        let env = (ProcessInfo.processInfo.environment["PATH"] ?? "/usr/bin:/bin:/usr/sbin:/sbin")
            .split(separator: ":").map(String.init)
        var seen = Set<String>(), out: [String] = []
        for d in extraDirs + env where !d.isEmpty && seen.insert(d).inserted { out.append(d) }
        return out
    }

    static func isExecutable(_ p: String) -> Bool {
        var dir: ObjCBool = false
        return FileManager.default.fileExists(atPath: p, isDirectory: &dir) && !dir.boolValue
            && FileManager.default.isExecutableFile(atPath: p)
    }

    /// First executable named one of `names`: an env var override, then explicit paths, then the search dirs.
    static func find(_ names: [String], env: String? = nil, paths: [String] = []) -> String? {
        if let env, let v = ProcessInfo.processInfo.environment[env], isExecutable(v) { return v }
        for p in paths where isExecutable(p) { return p }
        for d in pathDirs { for n in names { let p = (d as NSString).appendingPathComponent(n); if isExecutable(p) { return p } } }
        return nil
    }

    static func adb() -> String? {
        find(["adb"], env: "ADB_PATH", paths: [home + "/Library/Android/sdk/platform-tools/adb", "/opt/homebrew/bin/adb"])
    }
    /// Programs bundled in the app (Contents/Helpers): the vrgsplatt tool (prepare, colmap, pull) and Brush.
    static var helpersDir: String { Bundle.main.bundleURL.appendingPathComponent("Contents/Helpers").path }
    static func vrgsplatt() -> String? {
        let p = (helpersDir as NSString).appendingPathComponent("vrgsplatt")
        return isExecutable(p) ? p : nil
    }
    static func dotnet() -> String? {
        find(["dotnet"], paths: ["/usr/local/share/dotnet/dotnet", "/opt/homebrew/bin/dotnet", home + "/.dotnet/dotnet"])
    }
    static func pwsh() -> String? { find(["pwsh"], paths: ["/opt/homebrew/bin/pwsh", "/usr/local/bin/pwsh"]) }
    static func colmap() -> String? { find(["colmap", "COLMAP"], env: "COLMAP_PATH") }
    static func brush() -> String? {
        let bundled = (helpersDir as NSString).appendingPathComponent("brush_app")
        if isExecutable(bundled) { return bundled }
        return find(["brush", "brush_app"], env: "BRUSH_PATH",
             paths: ["/Applications/Brush.app/Contents/MacOS/brush_app", home + "/Applications/Brush.app/Contents/MacOS/brush_app"])
    }

    /// Environment for child processes: PATH with the tool folders first, plus extra variables.
    static func childEnvironment(_ extra: [String: String] = [:]) -> [String: String] {
        var env = ProcessInfo.processInfo.environment
        env["PATH"] = pathDirs.joined(separator: ":")
        if env["TEMP"] == nil { env["TEMP"] = NSTemporaryDirectory() }   // the VRGSplatt scripts use $env:TEMP
        for (k, v) in extra { env[k] = v }
        return env
    }

    /// Runs a short command and returns its stdout, or nil on failure / timeout.
    static func capture(_ exe: String, _ args: [String], timeout: TimeInterval = 5) -> String? {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: exe)
        p.arguments = args
        p.environment = childEnvironment()
        let out = Pipe()
        p.standardOutput = out
        p.standardError = FileHandle.nullDevice
        p.standardInput = FileHandle.nullDevice
        do { try p.run() } catch { return nil }
        let done = DispatchSemaphore(value: 0)
        var data = Data()
        DispatchQueue.global().async { data = out.fileHandleForReading.readDataToEndOfFile(); done.signal() }
        if done.wait(timeout: .now() + timeout) == .timedOut { killTree(p.processIdentifier); return nil }
        p.waitUntilExit()
        return String(decoding: data, as: UTF8.self)
    }

    /// Kills a process and all its descendants (like Process.Kill(true) on Windows).
    static func killTree(_ pid: pid_t) {
        guard pid > 0 else { return }
        var all: [pid_t] = []
        func collect(_ p: pid_t) {
            all.append(p)
            guard let text = capturePlain("/usr/bin/pgrep", ["-P", String(p)]) else { return }
            for l in text.split(separator: "\n") { if let c = pid_t(l.trimmingCharacters(in: .whitespaces)) { collect(c) } }
        }
        collect(pid)
        for p in all.reversed() { kill(p, SIGTERM) }
        DispatchQueue.global().asyncAfter(deadline: .now() + 3) { for p in all { kill(p, SIGKILL) } }
    }

    private static func capturePlain(_ exe: String, _ args: [String]) -> String? {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: exe)
        p.arguments = args
        let out = Pipe()
        p.standardOutput = out
        p.standardError = FileHandle.nullDevice
        do { try p.run() } catch { return nil }
        let data = out.fileHandleForReading.readDataToEndOfFile()
        p.waitUntilExit()
        return String(decoding: data, as: UTF8.self)
    }
}

/// Splits a byte stream into lines on \n, \r or \r\n (like .NET's ReadLine), so progress bars drawn with
/// carriage returns still produce lines.
final class LineSplitter {
    private var buffer = Data()
    private let onLine: (String) -> Void
    init(_ onLine: @escaping (String) -> Void) { self.onLine = onLine }

    func feed(_ data: Data) {
        buffer.append(data)
        var start = buffer.startIndex
        var i = start
        while i < buffer.endIndex {
            let b = buffer[i]
            if b == 0x0A || b == 0x0D {
                onLine(String(decoding: buffer[start..<i], as: UTF8.self))
                if b == 0x0D, buffer.index(after: i) < buffer.endIndex, buffer[buffer.index(after: i)] == 0x0A { i = buffer.index(after: i) }
                start = buffer.index(after: i)
            }
            i = buffer.index(after: i)
        }
        buffer = Data(buffer[start...])
    }

    func finish() {
        if !buffer.isEmpty { onLine(String(decoding: buffer, as: UTF8.self)); buffer.removeAll() }
    }
}

/// Reads a pipe on a background thread and calls `line` for each line; `end` when it closes.
func readLines(_ pipe: Pipe, line: @escaping (String) -> Void, end: (() -> Void)? = nil) {
    let h = pipe.fileHandleForReading
    DispatchQueue.global(qos: .utility).async {
        let split = LineSplitter(line)
        while true {
            let d = h.availableData
            if d.isEmpty { break }
            split.feed(d)
        }
        split.finish()
        end?()
    }
}
