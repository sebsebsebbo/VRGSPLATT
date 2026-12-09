// VRGSPLATT macOS: DEBUG-only test hooks for scripted checks without screen-recording rights.
// With VRGSPLATT_DEBUG_DIR=<folder> set:
//   kill -USR1 <pid>  -> snapshot of the web view to <folder>/snap.png
//   kill -USR2 <pid>  -> runs <folder>/run.js in the page and writes the result to <folder>/result.txt
#if DEBUG
import AppKit
import WebKit

enum DebugHooks {
    private static var sources: [DispatchSourceSignal] = []

    static func install(_ c: MainController) {
        guard let dir = ProcessInfo.processInfo.environment["VRGSPLATT_DEBUG_DIR"] else { return }
        func on(_ sig: Int32, _ f: @escaping () -> Void) {
            signal(sig, SIG_IGN)
            let s = DispatchSource.makeSignalSource(signal: sig, queue: .main)
            s.setEventHandler(handler: f)
            s.resume()
            sources.append(s)
        }
        on(SIGUSR1) {
            c.web.takeSnapshot(with: nil) { img, err in
                guard let img, let tiff = img.tiffRepresentation, let rep = NSBitmapImageRep(data: tiff),
                      let png = rep.representation(using: .png, properties: [:]) else {
                    try? "snapshot failed: \(String(describing: err))".write(toFile: dir + "/result.txt", atomically: true, encoding: .utf8); return
                }
                try? png.write(to: URL(fileURLWithPath: dir + "/snap.png"))
            }
        }
        on(SIGUSR2) {
            guard let js = try? String(contentsOfFile: dir + "/run.js") else { return }
            c.web.callAsyncJavaScript(js, arguments: [:], in: nil, in: .page) { r in
                let text: String
                switch r {
                case let .success(v): text = "\(v)"
                case let .failure(e): text = "error: \(e)"
                }
                try? text.write(toFile: dir + "/result.txt", atomically: true, encoding: .utf8)
            }
        }
    }
}
#endif
