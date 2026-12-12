// VRGSPLATT macOS: app entry, menus, files opened from Finder / the Dock / the command line.
import AppKit

final class AppDelegate: NSObject, NSApplicationDelegate {
    private var controller: MainController?
    private var launchFiles: [String] = []
    private var signalSources: [DispatchSourceSignal] = []

    func applicationWillFinishLaunching(_ notification: Notification) {
        signal(SIGPIPE, SIG_IGN)   // writing to a pipe a child process closed must fail with an error, not kill the app
        // a polite kill (pkill, logout, shutdown) quits normally, so running jobs are stopped first;
        // a force quit or crash is covered by Scripts/job-guard.sh, which stops a job once the app is gone
        for sig in [SIGTERM, SIGINT, SIGHUP] {
            signal(sig, SIG_IGN)
            let src = DispatchSource.makeSignalSource(signal: sig, queue: .main)
            src.setEventHandler { NSApp.terminate(nil) }
            src.resume()
            signalSources.append(src)
        }
        NSApp.appearance = NSAppearance(named: .darkAqua)
        NSApp.mainMenu = buildMenu()
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        // first command-line argument that is an existing path (Xcode adds "-Flag value" pairs)
        var args = Array(CommandLine.arguments.dropFirst())
        var cli: String?
        while let a = args.first {
            args.removeFirst()
            if a.hasPrefix("-") { if let v = args.first, !v.hasPrefix("-") { args.removeFirst() }; continue }
            if FileManager.default.fileExists(atPath: a) { cli = (a as NSString).standardizingPath; break }
        }
        let c = MainController(startPath: cli ?? launchFiles.first)
        if launchFiles.count > 1 { c.dropFiles(Array(launchFiles.dropFirst())) }
        launchFiles = []
        controller = c
        #if DEBUG
        DebugHooks.install(c)
        #endif
        c.start()
        NSApp.activate(ignoringOtherApps: true)
    }

    func application(_ application: NSApplication, open urls: [URL]) {
        let paths = urls.filter(\.isFileURL).map(\.path)
        if let c = controller { c.dropFiles(paths) } else { launchFiles.append(contentsOf: paths) }
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { true }
    func applicationWillTerminate(_ notification: Notification) { controller?.shutdown() }

    @objc private func openFile(_ sender: Any?) { controller?.openFileDialog() }
    @objc private func addFolder(_ sender: Any?) { controller?.addFolderDialog() }

    private func buildMenu() -> NSMenu {
        let main = NSMenu()
        func sub(_ title: String, _ items: [NSMenuItem]) -> NSMenu {
            let item = NSMenuItem(title: title, action: nil, keyEquivalent: "")
            let m = NSMenu(title: title)
            items.forEach(m.addItem)
            item.submenu = m
            main.addItem(item)
            return m
        }
        func item(_ title: String, _ action: Selector?, _ key: String = "", _ mods: NSEvent.ModifierFlags = .command, target: AnyObject? = nil) -> NSMenuItem {
            let i = NSMenuItem(title: title, action: action, keyEquivalent: key)
            i.keyEquivalentModifierMask = mods
            i.target = target
            return i
        }
        _ = sub("VRGSPLATT", [
            item("About VRGSPLATT", #selector(NSApplication.orderFrontStandardAboutPanel(_:))),
            .separator(),
            item("Hide VRGSPLATT", #selector(NSApplication.hide(_:)), "h"),
            item("Hide Others", #selector(NSApplication.hideOtherApplications(_:)), "h", [.command, .option]),
            item("Show All", #selector(NSApplication.unhideAllApplications(_:))),
            .separator(),
            item("Quit VRGSPLATT", #selector(NSApplication.terminate(_:)), "q"),
        ])
        _ = sub("File", [
            item("Open Splat…", #selector(openFile(_:)), "o", target: self),
            item("Add Dataset Folder…", #selector(addFolder(_:)), "o", [.command, .shift], target: self),
            .separator(),
            item("Close Window", #selector(NSWindow.performClose(_:)), "w"),
        ])
        _ = sub("Edit", [
            item("Undo", Selector(("undo:")), "z"),
            item("Redo", Selector(("redo:")), "z", [.command, .shift]),
            .separator(),
            item("Cut", #selector(NSText.cut(_:)), "x"),
            item("Copy", #selector(NSText.copy(_:)), "c"),
            item("Paste", #selector(NSText.paste(_:)), "v"),
            item("Select All", #selector(NSText.selectAll(_:)), "a"),
        ])
        _ = sub("View", [
            item("Toggle Full Screen", #selector(NSWindow.toggleFullScreen(_:)), "f", [.command, .control]),
        ])
        let window = sub("Window", [
            item("Minimize", #selector(NSWindow.performMiniaturize(_:)), "m"),
            item("Zoom", #selector(NSWindow.performZoom(_:))),
        ])
        NSApp.windowsMenu = window
        return main
    }
}
