// Claude Border Info fuer macOS: farbiger Bildschirmrand als Claude-Status.
// Gegenstueck zu ClaudeRand.cs (Windows). Aenderungen am Verhalten gehoeren in beide Dateien.
//   Doppelklick                  fragt, ob installiert werden soll, bzw. zeigt den Rand (als installierte App)
//   ClaudeBorderInfo --install   installieren oder aktualisieren
//   ClaudeBorderInfo --uninstall entfernen
//   ClaudeBorderInfo --update    sofort nach einer neuen Version suchen
//   ClaudeBorderInfo hook        wird von Claude Code aufgerufen, liest ein Ereignis von stdin
//   --quiet                      ohne Fenster
//   --test <ordner>              alles in diesem Ordner statt im Benutzerordner, --server <url> dazu ein Testserver
import AppKit
import Carbon.HIToolbox
import CryptoKit
import ServiceManagement

struct Problem: LocalizedError {
    let text: String
    init(_ text: String) { self.text = text }
    var errorDescription: String? { text }
}

enum Program {
    static let name = "Claude Border Info", shortName = "Border Info"
    static let binary = "ClaudeBorderInfo"
    static let label = "io.github.yannickfa.claude-border-info" // auch die Bundle-ID in build.sh
    static let menuNotification = Notification.Name(label + ".menu")

    static var home = FileManager.default.homeDirectoryForCurrentUser.path
    static var test = false, quiet = false
    static var server: String? // nur zusammen mit --test
    static var notch = false // ebenso: Kamera-Aussparung vortaeuschen

    static var dir: String { home + "/.claude-rand" }
    /// Fuer Prozesse, die mit denselben Testangaben weiterlaufen sollen
    static var testArgs: [String] { test ? ["--test", home] + (server.map { ["--server", $0] } ?? []) + (notch ? ["--notch"] : []) : [] }
}

@main
enum Main {
    @MainActor static var watcher: Watcher?

    @MainActor static func main() {
        var args: [String] = []
        var rest = Array(CommandLine.arguments.dropFirst())
        while !rest.isEmpty {
            let a = rest.removeFirst()
            if a == "--quiet" { Program.quiet = true }
            else if a == "--test", !rest.isEmpty {
                Program.test = true
                Program.home = real(rest.removeFirst())
            }
            else if a == "--notch" { Program.notch = true }
            else if a == "--server", !rest.isEmpty { Program.server = rest.removeFirst() }
            else if !a.hasPrefix("-psn") { args.append(a) }
        }
        if !Program.test { Program.server = nil; Program.notch = false }

        if args.first == "hook" {
            // Ein Fehler hier darf Claude nie stoeren: immer 0, nie eine Ausgabe
            try? Hook.run()
            exit(0)
        }
        NSApplication.shared.setActivationPolicy(.accessory)
        do {
            switch args.first {
            case nil:
                if !Setup.runsInstalled { try Setup.ask(); exit(0) }
            case "--install": try Setup.install(); exit(0)
            case "--uninstall": try Setup.uninstall(); exit(0)
            case "--updated": try Setup.install(updatedBy: args.count > 1 ? Int32(args[1]) ?? 0 : 0); exit(0)
            case "--update": try checkNow(); exit(0)
            case "--screens" where Program.test && args.count == 4: // nur zum Pruefen der Auswahl
                print(Screens.toggle(args[1], args[2].components(separatedBy: ","), args[3]))
                exit(0)
            default: throw Problem(L.t("unknownOption", args[0]))
            }
        } catch {
            Setup.say(L.t("setupFailed") + "\n\n" + error.localizedDescription, bad: true)
            exit(1)
        }

        // Laeuft schon: dort das Menue oeffnen. So kommt man auch ohne Tastenkombination hin
        guard let lock = Lock(Program.dir + "/app.lock", wait: 0) else {
            DistributedNotificationCenter.default().postNotificationName(
                Program.menuNotification, object: nil, userInfo: nil, deliverImmediately: true)
            exit(0)
        }
        let w = Watcher(lock)
        watcher = w // NSApplication haelt seinen Delegate nicht fest
        NSApplication.shared.delegate = w
        NSApplication.shared.run()
    }

    /// Update-Suche von Hand, mit Rueckmeldung auch ohne neue Version
    @MainActor static func checkNow() throws {
        let found: Updater.Release?
        do { found = try Updater.find() } catch { throw Problem(L.t("checkFailed") + " " + error.localizedDescription) }
        guard let r = found else {
            Setup.say(L.t("upToDate") + "\n" + L.t("version", Updater.pretty(Updater.current)))
            return
        }
        if !Program.quiet {
            let a = NSAlert()
            a.messageText = L.t("updateTitle")
            a.informativeText = L.t("newVersion", Updater.pretty(r.version)) + "\n" + L.t("installed", Updater.pretty(Updater.current))
            a.addButton(withTitle: L.t("install"))
            a.addButton(withTitle: L.t("later"))
            NSApplication.shared.activate(ignoringOtherApps: true)
            if a.runModal() != .alertFirstButtonReturn { return }
        }
        try Updater.download(r)
        try Updater.finish()
        Setup.say(L.t("updated", Updater.pretty(r.version)))
    }
}

// ---- Dateien und Prozesse -----------------------------------------------------

/// Echter Pfad ohne Verknuepfungen, so wie ihn auch das System fuer Prozesse meldet
func real(_ path: String) -> String {
    guard let p = realpath(path, nil) else { return path }
    defer { free(p) }
    return String(cString: p)
}

/// Ersetzt die Datei in einem Schritt: Wer liest, sieht nie eine halbe
func writeFile(_ path: String, _ data: Data, mode: mode_t = 0o600) throws {
    let target = real(path) // eine Verknuepfung bleibt eine
    let temp = target + ".\(getpid()).tmp"
    do {
        try data.write(to: URL(fileURLWithPath: temp))
        chmod(temp, mode)
        if rename(temp, target) != 0 { throw Problem(target + ": " + String(cString: strerror(errno))) }
    } catch {
        unlink(temp)
        throw error
    }
}

/// Sperre zwischen Prozessen. Das System gibt sie frei, auch wenn das Programm abstuerzt
final class Lock {
    private var file: Int32

    init?(_ path: String, wait: Double) {
        mkdir(Program.dir, 0o700)
        file = open(path, O_CREAT | O_RDWR | O_CLOEXEC, 0o600)
        if file < 0 { return nil }
        let end = ProcessInfo.processInfo.systemUptime + wait
        while flock(file, LOCK_EX | LOCK_NB) != 0 {
            if ProcessInfo.processInfo.systemUptime >= end { close(file); file = -1; return nil }
            usleep(5000)
        }
    }

    func release() {
        if file >= 0 { close(file) }
        file = -1
    }

    deinit { release() }
}

enum Processes {
    static func path(_ pid: Int32) -> String {
        var b = [CChar](repeating: 0, count: 4096)
        return proc_pidpath(pid, &b, UInt32(b.count)) > 0 ? String(cString: b) : ""
    }

    static func parent(_ pid: Int32) -> Int32 {
        var info = kinfo_proc()
        var size = MemoryLayout<kinfo_proc>.stride
        var mib: [Int32] = [CTL_KERN, KERN_PROC, KERN_PROC_PID, pid]
        return sysctl(&mib, 4, &info, &size, nil, 0) == 0 && size > 0 ? info.kp_eproc.e_ppid : 0
    }

    /// Claude Code: aus der Desktop-App oder als eigenes Programm (dort heisst die Datei wie die Version)
    static func isClaude(_ pid: Int32) -> Bool {
        let p = path(pid)
        return p.hasSuffix("/claude") || p.contains("/claude/versions/")
    }

    /// Sucht den claude-Prozess, der diesen Hook gestartet hat (0 = unbekannt)
    static func findClaudeParent() -> Int32 {
        var pid = getpid()
        for _ in 0..<6 {
            pid = parent(pid)
            if pid <= 1 { return 0 }
            if isClaude(pid) { return pid }
        }
        return 0
    }

    /// Andere Prozesse mit genau dieser Datei, nicht fremde Kopien
    static func at(_ path: String) -> [Int32] {
        let exe = real(path), me = getpid()
        var pids = [Int32](repeating: 0, count: Int(proc_listallpids(nil, 0)) + 100)
        let n = Int(proc_listallpids(&pids, Int32(pids.count * MemoryLayout<Int32>.size)))
        return pids.prefix(max(0, n)).filter { $0 > 0 && $0 != me && self.path($0) == exe }
    }

    /// Beendet Border Info an diesem Platz, aber nie sich selbst und nicht den Prozess keep
    static func stop(_ path: String, keep: Int32 = 0) {
        for signal in [SIGTERM, SIGKILL] {
            for _ in 0..<30 {
                let found = at(path).filter { $0 != keep }
                if found.isEmpty { return }
                found.forEach { kill($0, signal) }
                usleep(100_000)
            }
        }
    }

    /// Startet ein Programm und wartet hoechstens so viele Sekunden. nil: noch nicht fertig
    @discardableResult
    static func run(_ exe: String, _ args: [String], wait: Double) throws -> Int32? {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: exe)
        p.arguments = args
        p.standardInput = FileHandle.nullDevice
        p.standardOutput = FileHandle.nullDevice
        p.standardError = FileHandle.nullDevice
        try p.run()
        let end = ProcessInfo.processInfo.systemUptime + wait
        while p.isRunning {
            if ProcessInfo.processInfo.systemUptime >= end { return nil }
            usleep(50_000)
        }
        return p.terminationStatus
    }
}

// ---- JSON ---------------------------------------------------------------------

/// Eigener Leser, weil JSONSerialization die Reihenfolge der Felder verliert.
/// In den Claude-Einstellungen soll sich aber nur aendern, was Border Info gehoert
enum JSON {
    case null, bool(Bool), number(String), string(String), array([JSON]), object([(String, JSON)])

    var string: String? { if case .string(let s) = self { return s } else { return nil } }
    var bool: Bool? { if case .bool(let b) = self { return b } else { return nil } }
    var number: Double? { if case .number(let n) = self { return Double(n) } else { return nil } }
    var array: [JSON]? { if case .array(let a) = self { return a } else { return nil } }
    var object: [(String, JSON)]? { if case .object(let o) = self { return o } else { return nil } }

    /// Lesen eines fehlenden Felds gibt nil, Schreiben von nil entfernt es
    subscript(key: String) -> JSON? {
        get { object?.last { $0.0 == key }?.1 }
        set {
            var o = object ?? []
            if let v = newValue {
                if let i = o.lastIndex(where: { $0.0 == key }) { o[i].1 = v } else { o.append((key, v)) }
            } else { o.removeAll { $0.0 == key } }
            self = .object(o)
        }
    }

    init(_ data: Data) throws {
        var p = Parser(data)
        self = try p.document()
    }

    func text(pretty: Bool = false) -> String {
        var s = ""
        write(&s, pretty ? "" : nil)
        return s
    }

    private func write(_ s: inout String, _ pad: String?) {
        let inner = pad.map { $0 + "  " }
        func list<T>(_ items: [T], _ open: String, _ close: String, _ each: (T) -> Void, _ add: (String) -> Void) {
            if items.isEmpty { add(open + close); return }
            for (i, x) in items.enumerated() {
                add((i == 0 ? open : ",") + (inner.map { "\n" + $0 } ?? ""))
                each(x)
            }
            add((pad.map { "\n" + $0 } ?? "") + close)
        }
        switch self {
        case .null: s += "null"
        case .bool(let b): s += b ? "true" : "false"
        case .number(let n): s += n
        case .string(let t): JSON.quote(t, &s)
        case .array(let a):
            var out = ""
            list(a, "[", "]", { $0.write(&out, inner) }, { out += $0 })
            s += out
        case .object(let o):
            var out = ""
            list(o, "{", "}", {
                JSON.quote($0.0, &out)
                out += pad == nil ? ":" : ": "
                $0.1.write(&out, inner)
            }, { out += $0 })
            s += out
        }
    }

    private static func quote(_ t: String, _ s: inout String) {
        s += "\""
        for c in t.unicodeScalars {
            switch c {
            case "\"": s += "\\\""
            case "\\": s += "\\\\"
            case "\n": s += "\\n"
            case "\r": s += "\\r"
            case "\t": s += "\\t"
            default:
                if c.value < 32 { s += String(format: "\\u%04x", c.value) } else { s.unicodeScalars.append(c) }
            }
        }
        s += "\""
    }

    private struct Parser {
        let b: [UInt8]
        var i = 0, depth = 0
        let bad = Problem("JSON")

        init(_ data: Data) {
            b = [UInt8](data)
            if b.starts(with: [0xEF, 0xBB, 0xBF]) { i = 3 }
        }

        mutating func document() throws -> JSON {
            let v = try value()
            space()
            if i != b.count { throw bad }
            return v
        }

        mutating func space() { while i < b.count, b[i] == 32 || (b[i] >= 9 && b[i] <= 13) { i += 1 } }

        mutating func take(_ c: UInt8) -> Bool {
            space()
            if i < b.count, b[i] == c { i += 1; return true }
            return false
        }

        mutating func word(_ w: String, _ v: JSON) throws -> JSON {
            let u = Array(w.utf8)
            if i + u.count > b.count || Array(b[i..<i + u.count]) != u { throw bad }
            i += u.count
            return v
        }

        mutating func value() throws -> JSON {
            space()
            guard i < b.count, depth < 500 else { throw bad }
            depth += 1
            defer { depth -= 1 }
            switch b[i] {
            case UInt8(ascii: "{"):
                i += 1
                var o: [(String, JSON)] = []
                if take(UInt8(ascii: "}")) { return .object(o) }
                repeat {
                    space()
                    let k = try text()
                    if !take(UInt8(ascii: ":")) { throw bad }
                    o.append((k, try value()))
                } while take(UInt8(ascii: ","))
                if !take(UInt8(ascii: "}")) { throw bad }
                return .object(o)
            case UInt8(ascii: "["):
                i += 1
                var a: [JSON] = []
                if take(UInt8(ascii: "]")) { return .array(a) }
                repeat { a.append(try value()) } while take(UInt8(ascii: ","))
                if !take(UInt8(ascii: "]")) { throw bad }
                return .array(a)
            case UInt8(ascii: "\""): return .string(try text())
            case UInt8(ascii: "t"): return try word("true", .bool(true))
            case UInt8(ascii: "f"): return try word("false", .bool(false))
            case UInt8(ascii: "n"): return try word("null", .null)
            default:
                let from = i
                while i < b.count, (b[i] >= 48 && b[i] <= 57) || [43, 45, 46, 69, 101].contains(b[i]) { i += 1 }
                let n = String(decoding: b[from..<i], as: UTF8.self)
                if n.isEmpty || Double(n) == nil { throw bad }
                return .number(n)
            }
        }

        mutating func hex() throws -> UInt32 {
            guard i + 4 <= b.count, let v = UInt32(String(decoding: b[i..<i + 4], as: UTF8.self), radix: 16) else { throw bad }
            i += 4
            return v
        }

        mutating func text() throws -> String {
            guard i < b.count, b[i] == UInt8(ascii: "\"") else { throw bad }
            i += 1
            var out: [UInt8] = []
            while i < b.count {
                let c = b[i]
                i += 1
                if c == UInt8(ascii: "\"") {
                    return String(decoding: out, as: UTF8.self)
                }
                if c != UInt8(ascii: "\\") { out.append(c); continue }
                guard i < b.count else { throw bad }
                let e = b[i]
                i += 1
                switch e {
                case UInt8(ascii: "n"): out.append(10)
                case UInt8(ascii: "r"): out.append(13)
                case UInt8(ascii: "t"): out.append(9)
                case UInt8(ascii: "b"): out.append(8)
                case UInt8(ascii: "f"): out.append(12)
                case UInt8(ascii: "\""), UInt8(ascii: "\\"), UInt8(ascii: "/"): out.append(e)
                case UInt8(ascii: "u"):
                    var v = try hex()
                    if v >= 0xD800, v < 0xDC00, i + 1 < b.count, b[i] == UInt8(ascii: "\\"), b[i + 1] == UInt8(ascii: "u") {
                        let back = i
                        i += 2
                        let low = try hex()
                        if low >= 0xDC00, low < 0xE000 { v = 0x10000 + (v - 0xD800) << 10 + (low - 0xDC00) } else { i = back }
                    }
                    // Ein einzelnes halbes Zeichen kann Swift nicht darstellen
                    out.append(contentsOf: Array(String(Character(Unicode.Scalar(v) ?? "\u{FFFD}")).utf8))
                default: throw bad
                }
            }
            throw bad
        }
    }
}

// ---- Status der Sitzungen -----------------------------------------------------

/// Status einer Claude-Sitzung. Enthaelt bewusst keine Chat-Inhalte
struct SessionState {
    var status = "idle"          // work | done | error | idle
    var pending: [String] = []   // offene Bestaetigungen
    var pid: Int32 = 0           // zugehoeriger claude-Prozess

    var finished: Bool { pending.isEmpty && (status == "done" || status == "error") }

    /// Mitten in der Arbeit verschwunden, ohne sich abzumelden
    var crashed: Bool { (!pending.isEmpty || status == "work") && pid != 0 && !Processes.isClaude(pid) }
}

enum Store {
    static var dir: String { Program.dir + "/state" }

    static func files() -> [String] {
        ((try? FileManager.default.contentsOfDirectory(atPath: dir)) ?? [])
            .filter { $0.hasSuffix(".json") }.map { dir + "/" + $0 }
    }

    static func read(_ file: String) -> SessionState? {
        guard let d = FileManager.default.contents(atPath: file), let j = try? JSON(d), j.object != nil else { return nil }
        return SessionState(status: j["status"]?.string ?? "idle",
                            pending: (j["pending"]?.array ?? []).compactMap { $0.string },
                            pid: Int32(exactly: j["pid"]?.number ?? 0) ?? 0)
    }

    static func write(_ file: String, _ s: SessionState) throws {
        let j = JSON.object([("status", .string(s.status)), ("pending", .array(s.pending.map { .string($0) })),
                             ("pid", .number(String(s.pid))),
                             ("time", .string(ISO8601DateFormatter().string(from: Date())))])
        try writeFile(file, Data(j.text().utf8))
    }

    static func delete(_ file: String) { unlink(file) }

    /// Gruen und Rot gelten nur bis zur naechsten Aufgabe
    static func deleteFinished(except file: String = "") {
        for f in files() where f != file {
            if let o = read(f), o.finished || o.crashed { delete(f) }
        }
    }
}

enum Hook {
    static func run() throws {
        let e = try JSON(FileHandle.standardInput.readDataToEndOfFile())
        let id = str(e, "session_id").filter { $0.isASCII && ($0.isLetter || $0.isNumber || $0 == "-" || $0 == "_") }
        if id.isEmpty { return }
        // Parallele Hooks nacheinander abarbeiten
        guard let lock = Lock(Program.dir + "/state.lock", wait: 3) else { return }
        defer { lock.release() }
        mkdir(Store.dir, 0o700)
        try apply(e, Store.dir + "/" + id + ".json")
    }

    static func apply(_ e: JSON, _ file: String) throws {
        var s = Store.read(file) ?? SessionState()
        let agent = str(e, "agent_id") + "|", tool = str(e, "tool_name")
        let mcp = agent + "mcp:" + str(e, "mcp_server_name")

        func add(_ key: String) { if !s.pending.contains(key) { s.pending.append(key) } }
        func remove(_ key: String) { if let i = s.pending.firstIndex(of: key) { s.pending.remove(at: i) } }

        switch str(e, "hook_event_name") {
        case "UserPromptSubmit":
            s.status = "work"
            s.pending = []
            Store.deleteFinished(except: file) // auch aus anderen Sitzungen
        case "PreToolUse":
            s.status = "work"
            if isQuestion(tool) { add(key(agent, tool, e)) }
        case "PermissionRequest":
            s.status = "work"
            add(key(agent, tool, e))
        case "PostToolUse", "PostToolUseFailure", "PermissionDenied":
            s.status = "work"
            remove(key(agent, tool, e))
        case "PostToolBatch":
            // Alle Tools dieses Agenten sind durch, also auch abgelehnte
            s.status = "work"
            s.pending.removeAll { $0.hasPrefix(agent) }
        case "SubagentStop":
            s.pending.removeAll { $0.hasPrefix(agent) }
        case "Elicitation":
            s.status = "work"
            add(mcp)
        case "ElicitationResult":
            s.status = "work"
            remove(mcp)
        case "Stop":
            s.status = "done"
            s.pending = []
        case "StopFailure":
            s.status = "error"
            s.pending = []
        case "Interrupt":
            // Nur ein Abbruch, der nicht vom Nutzer kommt, ist ein Fehler
            let source = str(e, "source")
            s.status = source == "" || source == "user" ? "idle" : "error"
            s.pending = []
        case "SessionEnd":
            // Die App beendet ruhende Sitzungen von selbst: Gruen und Rot sollen das ueberleben
            if !s.finished || str(e, "reason") == "clear" { Store.delete(file) }
            return
        default:
            return
        }
        s.pid = Processes.findClaudeParent()
        try Store.write(file, s)
    }

    static func isQuestion(_ tool: String) -> Bool { tool == "AskUserQuestion" || tool == "ExitPlanMode" }

    static func key(_ agent: String, _ tool: String, _ e: JSON) -> String {
        // Bei Fragen aendert die Antwort die Eingabe, deshalb dort ohne Hash
        if isQuestion(tool) { return agent + tool }
        var sha = SHA256()
        canon(e["tool_input"] ?? .null, &sha)
        return agent + tool + "|" + sha.finalize().prefix(8).map { String(format: "%02X", $0) }.joined()
    }

    /// Eindeutige Form, unabhaengig von der Reihenfolge der Felder
    private static func canon(_ j: JSON, _ sha: inout SHA256) {
        func put(_ s: String) { sha.update(data: Data(s.utf8)) }
        switch j {
        case .object(let o):
            put("{")
            for (k, v) in o.sorted(by: { $0.0.utf8.lexicographicallyPrecedes($1.0.utf8) }) {
                put("\(k.utf8.count):\(k)=")
                canon(v, &sha)
            }
            put("}")
        case .array(let a):
            put("[")
            for x in a { canon(x, &sha); put(",") }
            put("]")
        case .string(let s): put("\(s.utf8.count):\(s)")
        default: put(j.text())
        }
    }

    static func str(_ e: JSON, _ key: String) -> String { e[key]?.string ?? "" }
}

// ---- Rand ---------------------------------------------------------------------

/// Zeitmesser wie Stopwatch: Sekunden seit dem letzten Start
struct Clock {
    private var from = ProcessInfo.processInfo.systemUptime
    var seconds: Double { ProcessInfo.processInfo.systemUptime - from }
    mutating func restart() { from = ProcessInfo.processInfo.systemUptime }
}

enum Border: Equatable {
    case orange, yellow, red, green

    var rgb: (Double, Double, Double) {
        switch self {
        case .orange: return (255, 106, 0)
        case .yellow: return (255, 230, 0)
        case .red: return (255, 0, 30)
        case .green: return (0, 200, 83)
        }
    }
}

@MainActor
final class Watcher: NSObject, NSApplicationDelegate {
    static let thickness = 2.0  // volle Farbe direkt am Rand (Punkte)
    static let fade = 13.0      // danach Verlauf bis ganz durchsichtig (Punkte)
    static let hideAfter = 45.0 // ohne laufende Aufgabe den Rand ausblenden (Sekunden)
    static let previewFor = 3.0 // Vorschau aus den Einstellungen (Sekunden)
    static let updateAfter = 60.0, updateEvery = 3600.0, updateRetry = 600.0 // Suche nach Updates (Sekunden)
    static let claudeApp = "com.anthropic.claudefordesktop"

    private let lock: Lock
    private let cloud = Cloud()
    private var hotkey: Hotkey!
    private var item: NSStatusItem!
    private var strips: [Strip] = []
    private var poll: Timer?, pulse: Timer?, update: Timer?
    private var known: [String: SessionState] = [:]
    private var idle = Clock()
    private var preview: Clock?
    private var menu: MenuPanel?
    private var popup: UpdatePopup?
    private var offered = "" // schon gezeigte Version: nach "Jetzt nicht" erst beim naechsten Start wieder fragen
    private var layout = ""
    private var ticks = 0
    private var appOpen = false
    private var shown: Border?
    private var activity: NSObjectProtocol?

    init(_ lock: Lock) { self.lock = lock }

    func applicationDidFinishLaunching(_ n: Notification) {
        // Ohne sichtbares Fenster wuerde macOS die Timer sonst stark verlangsamen (App Nap)
        activity = ProcessInfo.processInfo.beginActivity(
            options: .userInitiatedAllowingIdleSystemSleep, reason: "Status von Claude anzeigen")
        hotkey = Hotkey { [weak self] in self?.toggleMenu() }
        hotkey.set(Config.current.mods, Config.current.key)

        item = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        item.button?.image = Watcher.icon()
        item.button?.setAccessibilityLabel(Program.shortName)
        item.button?.target = self
        item.button?.action = #selector(toggleMenu)
        DistributedNotificationCenter.default().addObserver(
            self, selector: #selector(toggleMenu), name: Program.menuNotification, object: nil,
            suspensionBehavior: .deliverImmediately)

        poll = repeating(0.25, #selector(tick))
        searchLater(Watcher.updateAfter)
        cloud.start(Config.current)
    }

    /// Doppelklick auf die App, waehrend sie schon laeuft
    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows: Bool) -> Bool {
        toggleMenu()
        return false
    }

    private func repeating(_ seconds: Double, _ action: Selector) -> Timer {
        let t = Timer(timeInterval: seconds, target: self, selector: action, userInfo: nil, repeats: true)
        RunLoop.main.add(t, forMode: .common) // auch waehrend eine Auswahlliste offen ist
        return t
    }

    /// Der Rand als Zeichen in der Menueleiste, die Farbe waehlt macOS
    private static func icon() -> NSImage {
        let i = NSImage(size: NSSize(width: 18, height: 18), flipped: false) { _ in
            let p = NSBezierPath(roundedRect: NSRect(x: 2, y: 3.5, width: 14, height: 11), xRadius: 2.5, yRadius: 2.5)
            p.lineWidth = 2
            NSColor.black.setStroke()
            p.stroke()
            return true
        }
        i.isTemplate = true
        return i
    }

    @objc func toggleMenu() {
        if let m = menu { m.close(); return }
        let m = MenuPanel(hotkey, cloud)
        m.onFound = { [weak self] in self?.offer($0) }
        m.onPreview = { [weak self] in self?.showPreview() }
        m.onClosed = { [weak self] in self?.menu = nil }
        m.onQuit = { NSApplication.shared.terminate(nil) }
        m.onUninstall = { [weak self] in self?.uninstall() }
        menu = m
        m.place(below: popup)
        m.makeKeyAndOrderFront(nil)
    }

    /// Zeigt den Rand kurz auf den gewaehlten Bildschirmen, auch wenn Claude gerade nicht laeuft
    private func showPreview() {
        preview = Clock()
        show(.orange, raise: true)
    }

    private func offer(_ r: Updater.Release) {
        if let p = popup { p.orderFrontRegardless(); return } // laedt vielleicht gerade herunter
        offered = r.version
        let p = UpdatePopup(r)
        p.onClosed = { [weak self] in self?.popup = nil }
        p.onReady = { [weak self] in self?.install(r) }
        popup = p
        p.place(below: menu)
        p.orderFrontRegardless() // beim Tippen nicht den Fokus wegnehmen
    }

    /// Alles anhalten und den Platz fuer die neue Version freigeben
    private func shutdown() {
        menu?.close()
        popup?.close()
        [poll, pulse, update].forEach { $0?.invalidate() }
        strips.forEach { $0.orderOut(nil) }
        cloud.stop()
        hotkey.clear()
        NSStatusBar.system.removeStatusItem(item)
        lock.release()
    }

    private func install(_ r: Updater.Release) {
        shutdown()
        DispatchQueue.global().async {
            var failure: String?
            do { try Updater.finish() } catch { failure = error.localizedDescription }
            DispatchQueue.main.async {
                if let f = failure { Setup.say(L.t("updateFailed") + "\n\n" + f, bad: true) }
                else { Setup.say(L.t("updated", Updater.pretty(r.version))) }
                exit(failure == nil ? 0 : 1)
            }
        }
    }

    private func uninstall() {
        menu?.close()
        if !Setup.confirm(L.t("removeAsk"), L.t("remove")) { return }
        shutdown()
        do { try Setup.uninstall(confirmed: true) } catch {
            Setup.say(L.t("setupFailed") + "\n\n" + error.localizedDescription, bad: true)
        }
        exit(0)
    }

    // Updates im Hintergrund, damit der Rand nicht stockt

    private func searchLater(_ seconds: Double) {
        let t = Timer(timeInterval: seconds, target: self, selector: #selector(search), userInfo: nil, repeats: false)
        RunLoop.main.add(t, forMode: .common)
        update = t
    }

    @objc private func search() {
        if popup != nil { searchLater(Watcher.updateEvery); return }
        DispatchQueue.global().async {
            Updater.clean()
            let result = Result { try Updater.find() }
            DispatchQueue.main.async { [weak self] in self?.searched(result) }
        }
    }

    private func searched(_ result: Result<Updater.Release?, Error>) {
        // Bei einem Fehler, z. B. ohne Internet, still und frueher nochmal versuchen
        guard case .success(let r) = result else { searchLater(Watcher.updateRetry); return }
        searchLater(Watcher.updateEvery)
        if let r = r, r.version != offered, popup == nil { offer(r) }
    }

    @objc private func tick() {
        let second = ticks % 4 == 0
        ticks += 1
        if second {
            // Anders als unter Windows zaehlt die laufende App, nicht ein offenes Fenster: Mac-Apps laufen
            // ohne Fenster weiter, und "minimiert" waere nur mit einer Sonderfreigabe zu erkennen
            appOpen = !NSRunningApplication.runningApplications(withBundleIdentifier: Watcher.claudeApp).isEmpty
            if !appOpen {
                Store.files().forEach(Store.delete)
                known = [:]
            }
        }
        var color = currentColor() // immer auswerten, damit die Wartezeit stimmt
        if let p = preview, p.seconds >= Watcher.previewFor { preview = nil }
        if preview != nil { color = .orange } else if !appOpen { color = nil }
        show(color, raise: second)
    }

    private func currentColor() -> Border? {
        var found = Set<String>()
        // Gruen und Rot gelten nur bis zur naechsten Aufgabe, auch wenn die in der Cloud beginnt
        if cloud.takeNewTask() { Store.deleteFinished() }
        let files = Store.files()
        known = known.filter { files.contains($0.key) }
        for f in files {
            guard let s = Store.read(f) ?? known[f] else { continue }
            if s.status == "work" && known[f]?.status != "work" { cloud.clearFinished() }
            known[f] = s
            found.insert(s.crashed ? "error" : s.pending.isEmpty ? s.status : "wait")
        }
        found.formUnion(cloud.current())
        if found.contains("wait") || found.contains("work") { idle.restart() }
        else if idle.seconds >= Watcher.hideAfter { return nil }
        if found.contains("wait") { return .yellow }
        if found.contains("error") { return .red }
        if found.contains("work") { return .orange }
        return found.contains("done") ? .green : nil
    }

    private func show(_ color: Border?, raise: Bool) {
        guard let c = color else {
            if shown != nil { strips.forEach { $0.orderOut(nil) } }
            pulse?.invalidate()
            pulse = nil
            shown = nil
            return
        }
        let rebuilt = rebuild()
        if rebuilt || shown != c {
            strips.forEach { $0.paint(c); $0.alphaValue = 1 }
            pulse?.invalidate()
            pulse = c == .orange ? repeating(0.08, #selector(beat)) : nil
            shown = c
        } else if !raise { return }
        strips.forEach { $0.orderFrontRegardless() }
    }

    /// Baut die Streifen neu, wenn sich die Bildschirme oder die Auswahl geaendert haben
    private func rebuild() -> Bool {
        let screens = Screens.active()
        let now = screens.map { "\($0.frame)\($0.backingScaleFactor)\(Notch($0)?.area ?? .zero)" }.joined(separator: ";")
        if now == layout { return false }
        layout = now
        strips.forEach { $0.close() }
        let t = Watcher.thickness + Watcher.fade
        strips = screens.flatMap { s -> [Strip] in
            let w = s.frame.width, h = s.frame.height // von oben links gezaehlt
            let top = (Notch(s)?.area.height ?? 0).rounded(.up) + t // reicht bis unter die Kamera
            return [NSRect(x: 0, y: 0, width: w, height: top), NSRect(x: 0, y: h - t, width: w, height: t),
                    NSRect(x: 0, y: top, width: t, height: h - top - t), NSRect(x: w - t, y: top, width: t, height: h - top - t)]
                .map { Strip(s, $0) }
        }
        return true
    }

    @objc private func beat() {
        let o = 0.8 + 0.2 * sin(ProcessInfo.processInfo.systemUptime * .pi) // 2 Sekunden pro Welle
        strips.forEach { $0.alphaValue = o }
    }
}

/// Welche Bildschirme den Rand zeigen
@MainActor
enum Screens {
    /// Bleibt gleich, auch nach einem Neustart oder an einem anderen Anschluss
    static func id(_ s: NSScreen) -> String {
        guard let n = s.deviceDescription[NSDeviceDescriptionKey("NSScreenNumber")] as? NSNumber,
              let u = CGDisplayCreateUUIDFromDisplayID(n.uint32Value)?.takeRetainedValue() else { return "" }
        return CFUUIDCreateString(nil, u) as String
    }

    private static func split(_ stored: String) -> [String] { stored.split(separator: ",").map(String.init) }
    private static var connected: [String] { NSScreen.screens.map(id) }

    /// Die gewaehlten unter den angeschlossenen Bildschirmen.
    /// Ist keiner davon da, dann alle, damit keine Rueckfrage von Claude untergeht
    private static func chosen(_ stored: String, _ connected: [String]) -> [String] {
        let names = split(stored), on = connected.filter(names.contains)
        return on.isEmpty ? connected : on
    }

    /// Setzt oder entfernt einen Haken und liefert die neue Auswahl fuer die Einstellungen.
    /// device leer: alle. Der letzte Haken bleibt, nicht angeschlossene Bildschirme bleiben gemerkt
    static func toggle(_ stored: String, _ connected: [String], _ device: String) -> String {
        if device == "" { return "" }
        var on = chosen(stored, connected)
        if !connected.contains(device) || on == [device] { return stored }
        if let i = on.firstIndex(of: device) { on.remove(at: i) } else { on.append(device) }
        if on.count == connected.count { return "" }
        return (split(stored).filter { !connected.contains($0) } + connected.filter(on.contains)).joined(separator: ",")
    }

    static func toggle(_ device: String) {
        Config.current.screen = toggle(Config.current.screen, connected, device)
    }

    /// Kennungen der Bildschirme mit Haken
    static func marked() -> [String] { chosen(Config.current.screen, connected) }

    /// Diese Bildschirme zeigen den Rand
    static func active() -> [NSScreen] {
        let on = marked()
        return NSScreen.screens.filter { on.contains(id($0)) }
    }

    /// Text auf dem Knopf: alle, "Bildschirm 2" oder "1, 3"
    static func text() -> String {
        let all = connected, on = marked()
        if on.count == all.count { return L.t("allScreens") }
        let numbers = all.indices.filter { on.contains(all[$0]) }.map { String($0 + 1) }
        return numbers.count == 1 ? L.t("screenNo", numbers[0]) : numbers.joined(separator: ", ")
    }
}

/// Kamera-Aussparung eines MacBooks. Diese Bildschirme haben oben auch runde Ecken
struct Notch {
    static let corner = 0.012 // Radius der oberen Ecken als Anteil der Breite: macOS nennt ihn nicht, am Geraet gemessen
    static let round = 8.0    // untere Ecken der Aussparung (Punkte)
    let area: NSRect          // von der linken oberen Ecke des Bildschirms gezaehlt
    private let width: Double

    /// nil bei Bildschirmen ohne Aussparung
    @MainActor init?(_ s: NSScreen) {
        width = s.frame.width
        if Program.notch {
            area = NSRect(x: width / 2 - 100, y: 0, width: 200, height: 32)
            return
        }
        guard s.safeAreaInsets.top > 0, let l = s.auxiliaryTopLeftArea, let r = s.auxiliaryTopRightArea,
              width > l.width + r.width else { return nil }
        area = NSRect(x: l.width, y: 0, width: width - l.width - r.width, height: s.safeAreaInsets.top)
    }

    /// Abstand zur Kamera oder zu einer runden oberen Ecke, je nachdem was naeher ist.
    /// Hinter der Kamera und ausserhalb der Rundung negativ
    func distance(_ x: Double, _ y: Double) -> Double {
        let r = Notch.round, qx = abs(x - area.midX) - area.width / 2 + r, qy = y - area.maxY + r
        let camera = min(max(qx, qy), 0) + hypot(max(qx, 0), max(qy, 0)) - r
        let c = width * Notch.corner, side = min(x, width - x)
        if side >= c || y >= c { return camera }
        return min(camera, c - hypot(c - side, c - y))
    }
}

/// Ein Randstreifen: immer oben, laesst Klicks durch, bekommt nie den Fokus
@MainActor
final class Strip: NSWindow {
    private let screenSize: NSSize, area: NSRect, scale: Double, notch: Notch?
    private let picture = CALayer()

    /// area zaehlt von der linken oberen Ecke des Bildschirms
    init(_ s: NSScreen, _ area: NSRect) {
        screenSize = s.frame.size
        self.area = area
        scale = s.backingScaleFactor
        notch = Notch(s)
        super.init(contentRect: NSRect(x: s.frame.minX + area.minX, y: s.frame.maxY - area.maxY,
                                       width: area.width, height: area.height),
                   styleMask: .borderless, backing: .buffered, defer: false)
        isReleasedWhenClosed = false
        isOpaque = false
        backgroundColor = .clear
        hasShadow = false
        ignoresMouseEvents = true
        animationBehavior = .none
        level = .screenSaver // ueber Menueleiste und Dock
        collectionBehavior = [.canJoinAllSpaces, .stationary, .fullScreenAuxiliary, .ignoresCycle]
        let v = NSView()
        v.layer = picture
        v.wantsLayer = true
        contentView = v
    }

    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }
    // macOS wuerde Fenster sonst unter die Menueleiste schieben
    override func constrainFrameRect(_ r: NSRect, to screen: NSScreen?) -> NSRect { r }

    /// Zeichnet den Verlauf: aussen volle Farbe, nach innen immer durchsichtiger
    func paint(_ c: Border) {
        let w = Int(area.width * scale), h = Int(area.height * scale)
        let sw = Int(screenSize.width * scale), sh = Int(screenSize.height * scale)
        let ox = Int(area.minX * scale), oy = Int(area.minY * scale)
        let (r, g, b) = c.rgb
        // Fuer jeden Abstand zum Rand die fertige, mit der Deckkraft vormultiplizierte Farbe
        let steps = Int((Watcher.thickness + Watcher.fade) * scale) + 1
        let colors = (0...steps).map { i -> [UInt8] in
            let d = Double(i) / scale
            var f = 1.0
            if d >= Watcher.thickness {
                f = max(0, 1 - (d - Watcher.thickness + 1) / (Watcher.fade + 1))
                f *= f // weich auslaufen
            }
            return [UInt8(r * f), UInt8(g * f), UInt8(b * f), UInt8(255 * f)]
        }
        var px = [UInt8](repeating: 0, count: w * h * 4)
        for y in 0..<h {
            let sy = oy + y, dy = min(sy, sh - 1 - sy)
            for x in 0..<w {
                let sx = ox + x
                // Abstand zur naechsten Bildschirmkante, so passen auch die Ecken
                var d = max(0, min(steps, min(dy, min(sx, sw - 1 - sx))))
                if let n = notch {
                    let near = n.distance((Double(sx) + 0.5) / scale, (Double(sy) + 0.5) / scale) * scale
                    d = max(0, min(d, Int(near)))
                }
                let at = (y * w + x) * 4
                for k in 0..<4 { px[at + k] = colors[d][k] }
            }
        }
        guard let data = CGDataProvider(data: Data(px) as CFData), let space = CGColorSpace(name: CGColorSpace.sRGB) else { return }
        CATransaction.begin()
        CATransaction.setDisableActions(true) // Farbe sofort wechseln
        picture.contentsScale = scale
        picture.contents = CGImage(width: w, height: h, bitsPerComponent: 8, bitsPerPixel: 32, bytesPerRow: w * 4,
                                   space: space, bitmapInfo: CGBitmapInfo(rawValue: CGImageAlphaInfo.premultipliedLast.rawValue),
                                   provider: data, decode: nil, shouldInterpolate: false, intent: .defaultIntent)
        CATransaction.commit()
    }
}

// ---- Cloud --------------------------------------------------------------------

/// Empfaengt den Status von Cloud-Sitzungen aus der eigenen Firebase-Datenbank des Nutzers
/// (siehe cloud/border-info.py). Den Zugriff schuetzt der geheime Kanalname
final class Cloud: NSObject, URLSessionDataDelegate {
    private struct Entry { let id, status: String; let time: Date }

    private static let workMinutes = 30.0 // laufende Aufgaben melden sich etwa alle 10 Minuten
    private static let waitHours = 12.0
    private static let oldFinished = 45.0 // aelteres Gruen und Rot beim Verbinden nicht mehr zeigen (Sekunden)
    private static let cleanHours = 24.0  // aeltere Eintraege aus der Datenbank loeschen
    private static let maxClean = 20, maxSessions = 200, maxLine = 1 << 20

    private let gate = NSRecursiveLock()
    private let queue: OperationQueue = {
        let q = OperationQueue()
        q.maxConcurrentOperationCount = 1
        return q
    }()
    private var sessions: [String: Entry] = [:]
    private var run = 0 // zaehlt hoch, damit eine alte Verbindung nichts mehr aendert
    private var url = ""
    private var link: URLSession?
    private var cleared = Date.distantPast // Gruen und Rot bis hierhin kommen nach einem Neuverbinden nicht wieder
    private var newTask = false, connected = false
    private var problem = "", pause = 5.0
    // Nur fuer die laufende Verbindung
    private var buffer = Data(), event = "", skew = 0.0

    static func matches(_ s: String, _ rule: String) -> Bool {
        guard let r = s.range(of: rule, options: .regularExpression) else { return false }
        return r == s.startIndex..<s.endIndex
    }
    static func valid(_ channel: String) -> Bool { matches(channel, "border-info-[0-9a-f]{32}") }
    static func validHost(_ host: String) -> Bool {
        matches(host, "[a-z0-9-]+\\.(firebaseio\\.com|[a-z0-9-]+\\.firebasedatabase\\.app)")
    }

    /// Link fuer weitere Computer: enthaelt auch den geheimen Kanal
    static func pcLink(_ host: String, _ channel: String) -> String { "https://" + host + "/" + channel }

    /// Aus dem Link der Datenbank den Servernamen holen, auch ohne https://, sonst nil.
    /// channel ist nur bei einem Link fuer weitere Computer gesetzt, sonst leer
    static func hostOf(_ text: String) -> (host: String, channel: String)? {
        var t = text.trimmingCharacters(in: .whitespacesAndNewlines)
        if !t.contains("://") { t = "https://" + t }
        guard let u = URLComponents(string: t), u.scheme?.lowercased() == "https",
              let host = u.host?.lowercased(), validHost(host) else { return nil }
        let path = u.path.trimmingCharacters(in: CharacterSet(charactersIn: "/"))
        if valid(path) { return (host, path) }
        if path.hasPrefix("border-info") { return nil } // unvollstaendig kopiert
        return (host, "")
    }

    static func newChannel() -> String {
        var g = SystemRandomNumberGenerator() // kryptografisch sicher
        return "border-info-" + (0..<16).map { _ in String(format: "%02x", UInt8.random(in: 0...255, using: &g)) }.joined()
    }

    /// Setup-Skript fuer die Cloud-Umgebung. Ein Fehler darf dort den Start der Sitzung nicht verhindern
    static func setupScript(_ host: String, _ channel: String) -> String {
        "curl -fsSL https://raw.githubusercontent.com/" + Updater.repo + "/v" + Updater.current
            + "/cloud/border-info.py -o /tmp/border-info.py && python3 /tmp/border-info.py install "
            + host + " " + channel + " || true\n"
    }

    private func locked<T>(_ body: () -> T) -> T {
        gate.lock()
        defer { gate.unlock() }
        return body()
    }

    func start(_ c: Config) {
        stop()
        guard c.cloudOn, Cloud.validHost(c.cloudHost), Cloud.valid(c.cloud) else { return }
        locked {
            url = (Program.server ?? "https://" + c.cloudHost) + "/" + c.cloud
            pause = 5
            connect(run)
        }
    }

    func stop() {
        locked {
            run += 1
            link?.invalidateAndCancel()
            link = nil
            sessions = [:]
            newTask = false
            connected = false
            problem = ""
        }
    }

    /// Zustand der Verbindung fuer die Einstellungen
    var info: String {
        locked { connected ? L.t("cloudOk") : problem == "" ? L.t("cloudWait") : L.t("cloudBad") + " " + problem }
    }

    func current() -> [String] {
        locked {
            sessions = sessions.filter { !Cloud.expired($0.value) }
            return sessions.values.map { $0.status }
        }
    }

    /// Hat seit dem letzten Aufruf eine Aufgabe in der Cloud begonnen?
    func takeNewTask() -> Bool {
        locked { defer { newTask = false }; return newTask }
    }

    func clearFinished(until: Date = Date()) {
        locked {
            cleared = max(cleared, until)
            sessions = sessions.filter { !Cloud.finished($0.value.status) }
        }
    }

    private static func finished(_ status: String) -> Bool { status == "done" || status == "error" }

    private static func expired(_ e: Entry) -> Bool {
        let age = Date().timeIntervalSince(e.time)
        return e.status == "work" ? age > workMinutes * 60 : e.status == "wait" && age > waitHours * 3600
    }

    /// Nur innerhalb von locked aufrufen
    private func connect(_ mine: Int) {
        guard run == mine, let u = URL(string: url + ".json") else { return }
        link?.invalidateAndCancel()
        buffer = Data()
        event = ""
        let c = URLSessionConfiguration.ephemeral
        c.timeoutIntervalForRequest = 120 // Firebase meldet sich auch ohne Neues etwa alle 30 Sekunden
        var q = URLRequest(url: u)
        q.setValue("text/event-stream", forHTTPHeaderField: "Accept")
        q.setValue("ClaudeRand", forHTTPHeaderField: "User-Agent")
        let s = URLSession(configuration: c, delegate: self, delegateQueue: queue)
        link = s
        s.dataTask(with: q).resume()
    }

    func urlSession(_ s: URLSession, dataTask: URLSessionDataTask, didReceive response: URLResponse,
                    completionHandler: @escaping (URLSession.ResponseDisposition) -> Void) {
        let ok: Bool = locked {
            guard s === link, let h = response as? HTTPURLResponse else { return false }
            if h.statusCode != 200 { problem = "HTTP \(h.statusCode)"; return false }
            // Eine falsch gehende Uhr darf den Status nicht veralten lassen
            let f = DateFormatter()
            f.locale = Locale(identifier: "en_US_POSIX")
            f.dateFormat = "EEE, dd MMM yyyy HH:mm:ss zzz"
            skew = h.value(forHTTPHeaderField: "Date").flatMap { f.date(from: $0) }.map { Date().timeIntervalSince($0) } ?? 0
            return true
        }
        completionHandler(ok ? .allow : .cancel)
    }

    func urlSession(_ s: URLSession, dataTask: URLSessionDataTask, didReceive data: Data) {
        let good: Bool = locked {
            guard s === link else { return false }
            buffer.append(data)
            while let end = buffer.firstIndex(of: 10) {
                let line = String(decoding: buffer[buffer.startIndex..<end], as: UTF8.self).trimmingCharacters(in: .newlines)
                buffer = Data(buffer[buffer.index(after: end)...])
                if line.hasPrefix("event: ") { event = String(line.dropFirst(7)) }
                if !line.hasPrefix("data: ") || event == "keep-alive" { continue }
                // Alles andere, z. B. entzogener Zugriff: neu verbinden und den ganzen Stand holen
                guard event == "put", let old = receive(String(line.dropFirst(6))) else { return false }
                pause = 5
                connected = true
                problem = ""
                if !old.isEmpty { clean(old) }
            }
            return buffer.count <= Cloud.maxLine
        }
        if !good { dataTask.cancel() }
    }

    func urlSession(_ s: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        s.finishTasksAndInvalidate() // sonst bleibt die Verbindung samt Delegate im Speicher
        locked {
            guard s === link else { return }
            link = nil
            connected = false
            if let e = error as? URLError, e.code != .cancelled { problem = e.localizedDescription }
            let mine = run, wait = pause
            pause = min(pause * 2, 300)
            DispatchQueue.global().asyncAfter(deadline: .now() + wait) { [weak self] in
                self?.locked { self?.connect(mine) }
            }
        }
    }

    /// Uebernimmt eine Aenderung und gibt laengst veraltete Eintraege zurueck. nil: nicht verstanden.
    /// Es zaehlt nur, was genau passt
    private func receive(_ text: String) -> [Entry]? {
        guard let m = try? JSON(Data(text.utf8)), let path = m["path"]?.string, let data = m["data"] else { return nil }
        if path != "/" {
            let id = String(path.dropFirst())
            if !Cloud.matches(id, "[0-9a-f]{16}") { return nil }
            if let e = parse(id, data) { apply(e) } else { sessions[id] = nil }
            return []
        }
        // Ganzer Stand, kommt bei jedem Verbinden
        let all = (data.object ?? []).compactMap { Cloud.matches($0.0, "[0-9a-f]{16}") ? parse($0.0, $0.1) : nil }
            .sorted { $0.time < $1.time }
        let ids = Set(all.map { $0.id })
        sessions = sessions.filter { ids.contains($0.key) }
        all.forEach(apply)
        return Array(all.filter { Date().timeIntervalSince($0.time) > Cloud.cleanHours * 3600 }.prefix(Cloud.maxClean))
    }

    private func parse(_ id: String, _ d: JSON) -> Entry? {
        guard let s = d["s"]?.string, let t = d["t"]?.number, s == "work" || s == "wait" || Cloud.finished(s) else { return nil }
        return Entry(id: id, status: s, time: Date(timeIntervalSince1970: t / 1000 + skew))
    }

    private func apply(_ e: Entry) {
        let old = sessions[e.id]
        if Cloud.expired(e) || (Cloud.finished(e.status)
            && (e.time <= cleared || Date().timeIntervalSince(e.time) > Cloud.oldFinished)) {
            sessions[e.id] = nil
            return
        }
        if old == nil && sessions.count >= Cloud.maxSessions { return }
        if e.status == "work" && (old == nil || Cloud.finished(old!.status)) {
            clearFinished(until: e.time)
            newTask = true
        }
        sessions[e.id] = e
    }

    /// Damit die Datenbank nicht mit alten Sitzungen volllaeuft. Klappt es nicht, dann beim naechsten Verbinden
    private func clean(_ old: [Entry]) {
        for e in old {
            guard let u = URL(string: url + "/" + e.id + ".json?print=silent") else { continue }
            var q = URLRequest(url: u)
            q.httpMethod = "DELETE"
            q.setValue("ClaudeRand", forHTTPHeaderField: "User-Agent")
            URLSession.shared.dataTask(with: q).resume()
        }
    }
}

// ---- Updates ------------------------------------------------------------------

/// Sucht im GitHub-Repo nach einer neueren Version und laedt sie auf Wunsch herunter.
/// Es werden keine Daten ueber den Nutzer gesendet
enum Updater {
    static let repo = "Yannickfa/Claude-Border-Info"
    private static let asset = "ClaudeBorderInfo-mac.zip"
    private static let maxBytes = 50 * 1024 * 1024

    struct Release { let version, url, sha256: String }

    static var current: String { Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "0.0.0" }

    /// "1.0.0-beta.2" lesbar machen
    static func pretty(_ v: String) -> String { v.replacingOccurrences(of: "-beta.", with: " Beta ") }

    /// Die neueste passende Version, oder nil, wenn schon alles aktuell ist
    static func find() throws -> Release? {
        let data = try fetch((Program.server ?? "https://api.github.com") + "/repos/" + repo + "/releases?per_page=30")
        guard let list = (try? JSON(data))?.array else { throw Problem(L.t("badReply")) }
        let from = (Program.server ?? "https://github.com") + "/" + repo + "/releases/download/"
        var best: Release?
        for r in list where r["draft"]?.bool != true {
            var v = r["tag_name"]?.string ?? ""
            if v.hasPrefix("v") { v.removeFirst() }
            if !Cloud.matches(v, "[0-9]{1,6}\\.[0-9]{1,6}\\.[0-9]{1,6}(-[0-9A-Za-z]+(\\.[0-9A-Za-z]+)*)?") { continue }
            // Vorabversionen nur anbieten, wenn man selbst eine benutzt
            if (v.contains("-") || r["prerelease"]?.bool == true) && !current.contains("-") { continue }
            if compare(v, best?.version ?? current) <= 0 { continue }
            for a in r["assets"]?.array ?? [] where a["name"]?.string == asset {
                let url = a["browser_download_url"]?.string ?? "", digest = a["digest"]?.string ?? ""
                // Ohne Pruefsumme oder von anderswo wird nichts angeboten
                if url.hasPrefix(from) && digest.hasPrefix("sha256:") {
                    best = Release(version: v, url: url, sha256: String(digest.dropFirst(7)))
                }
            }
        }
        return best
    }

    private static var dir: String { Program.dir + "/update" }
    private static var ready: String? // fertig heruntergeladen und geprueft

    /// Laedt die neue Version, prueft und entpackt sie. Eingesetzt wird sie erst in finish
    static func download(_ r: Release) throws {
        let data = try fetch(r.url)
        let hash = SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined()
        if hash != r.sha256.lowercased() { throw Problem(L.t("badHash")) }
        clean()
        try FileManager.default.createDirectory(atPath: dir + "/new", withIntermediateDirectories: true)
        let zip = dir + "/" + asset
        try data.write(to: URL(fileURLWithPath: zip))
        let app = dir + "/new/" + Program.name + ".app"
        guard try Processes.run("/usr/bin/ditto", ["-x", "-k", zip, dir + "/new"], wait: 60) == 0,
              let info = NSDictionary(contentsOfFile: app + "/Contents/Info.plist"),
              info["CFBundleShortVersionString"] as? String == r.version,
              info["CFBundleIdentifier"] as? String == Program.label,
              try Processes.run("/usr/bin/codesign", ["--verify", "--deep", "--strict", app], wait: 60) == 0
        else { throw Problem(L.t("blocked")) }
        ready = app
    }

    /// Ersetzt die installierte App. Startet die neue Version nicht, kommt die alte zurueck
    static func finish() throws {
        guard let new = ready else { return }
        ready = nil
        let fm = FileManager.default, app = Setup.installedApp ?? Bundle.main.bundlePath
        let exe = Setup.exe(app), old = dir + "/old.app"
        var moved = false
        // Bei --update laeuft der Rand noch als eigener Prozess. Nach dem Verschieben waere er hier nicht mehr zu finden
        Processes.stop(exe)
        do {
            try fm.moveItem(atPath: app, toPath: old)
            moved = true
            try fm.moveItem(atPath: new, toPath: app)
            // Die neue Version richtet sich selbst ein und startet den Rand
            guard try Processes.run(exe, ["--updated", String(getpid()), "--quiet"] + Program.testArgs, wait: 30) == 0
            else { throw Problem(L.t("blocked")) }
            for _ in 0..<10 { usleep(300_000) }
            if Processes.at(exe).isEmpty { throw Problem(L.t("blocked")) }
        } catch {
            if moved {
                Processes.stop(exe)
                try? fm.removeItem(atPath: app)
                try fm.moveItem(atPath: old, toPath: app)
            }
            try? Setup.launch(app)
            throw error
        }
        clean()
    }

    /// Raeumt Reste des letzten Updates weg
    static func clean() { try? FileManager.default.removeItem(atPath: dir) }

    /// Nie im Hauptthread des laufenden Rands aufrufen, er wuerde stocken
    private static func fetch(_ url: String) throws -> Data {
        guard let u = URL(string: url) else { throw Problem(L.t("badReply")) }
        var q = URLRequest(url: u, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 20)
        q.setValue("ClaudeRand", forHTTPHeaderField: "User-Agent") // GitHub verlangt einen Namen
        let done = DispatchSemaphore(value: 0)
        var result: Result<Data, Error> = .failure(Problem(L.t("badReply")))
        URLSession.shared.dataTask(with: q) { data, answer, error in
            if let e = error { result = .failure(e) }
            else if let d = data, (answer as? HTTPURLResponse)?.statusCode == 200, d.count <= maxBytes { result = .success(d) }
            done.signal()
        }.resume()
        done.wait()
        return try result.get()
    }

    /// Groesser 0, wenn a neuer ist. Eine Beta ist aelter als die fertige Version
    static func compare(_ a: String, _ b: String) -> Int {
        let x = a.split(separator: "-", maxSplits: 1).map(String.init), y = b.split(separator: "-", maxSplits: 1).map(String.init)
        let c = compareParts(x[0], y[0])
        if c != 0 { return c }
        if x.count != y.count { return y.count - x.count }
        return x.count == 1 ? 0 : compareParts(x[1], y[1])
    }

    private static func compareParts(_ a: String, _ b: String) -> Int {
        let x = a.split(separator: "."), y = b.split(separator: ".")
        for (p, q) in zip(x, y) where p != q {
            switch (Int(p), Int(q)) {
            case let (m?, n?): if m != n { return m < n ? -1 : 1 }
            case (_?, nil): return -1
            case (nil, _?): return 1
            default: return p < q ? -1 : 1
            }
        }
        return x.count - y.count
    }
}

// ---- Einstellungen und Texte --------------------------------------------------

/// Einstellungen des Nutzers in ~/.claude-rand/settings.json
struct Config {
    var language = "auto" // auto oder ein Kuerzel aus L.codes
    var mods = Hotkey.ctrl | Hotkey.option
    var key = "C"
    var screen = ""       // Kennungen der Bildschirme mit dem Rand, mit Komma getrennt, leer: alle
    var cloud = ""        // geheimer Kanal, bleibt beim Ausschalten erhalten
    var cloudHost = ""    // Firebase-Datenbank des Nutzers
    var cloudOn = false

    static var current = load()
    private static var file: String { Program.dir + "/settings.json" }

    private static func load() -> Config {
        var c = Config()
        guard let d = FileManager.default.contents(atPath: file), let j = try? JSON(d) else { return c }
        if let l = j["language"]?.string, L.codes.contains(l) { c.language = l }
        if let m = j["mods"]?.number, let k = j["key"]?.string, Hotkey.valid(Int(exactly: m) ?? 0, k) { c.mods = Int(m); c.key = k }
        c.screen = j["screen"]?.string ?? ""
        if let v = j["cloud"]?.string, Cloud.valid(v) { c.cloud = v }
        if let v = j["cloudHost"]?.string, Cloud.validHost(v) { c.cloudHost = v }
        c.cloudOn = j["cloudOn"]?.bool == true && c.cloud != "" && c.cloudHost != ""
        return c
    }

    func save() throws {
        let j = JSON.object([("language", .string(language)), ("mods", .number(String(mods))), ("key", .string(key)),
                             ("screen", .string(screen)), ("cloud", .string(cloud)), ("cloudHost", .string(cloudHost)),
                             ("cloudOn", .bool(cloudOn))])
        try writeFile(Config.file, Data(j.text().utf8))
    }
}

enum L {
    static let codes = ["de", "en", "fr", "it", "es"]
    static let names = ["Deutsch", "English", "Français", "Italiano", "Español"]

    private static let texts: [String: [String]] = [
        "updateTitle": ["Neues Update verfügbar", "New update available", "Nouvelle mise à jour disponible", "Nuovo aggiornamento disponibile", "Nueva actualización disponible"],
        "newVersion": ["Neue Version: {0}", "New version: {0}", "Nouvelle version : {0}", "Nuova versione: {0}", "Nueva versión: {0}"],
        "installed": ["Installiert: {0}", "Installed: {0}", "Installée : {0}", "Installata: {0}", "Instalada: {0}"],
        "install": ["Installieren", "Install", "Installer", "Installa", "Instalar"],
        "later": ["Jetzt nicht", "Not now", "Pas maintenant", "Non ora", "Ahora no"],
        "loading": ["Version {0} wird heruntergeladen …", "Downloading version {0} …", "Téléchargement de la version {0} …", "Download della versione {0} …", "Descargando la versión {0} …"],
        "updateFailed": ["Das Update hat nicht geklappt:", "The update failed:", "La mise à jour a échoué :", "Aggiornamento non riuscito:", "La actualización ha fallado:"],
        "retry": ["Nochmal", "Try again", "Réessayer", "Riprova", "Reintentar"],
        "blocked": ["macOS hat die neue Version nicht gestartet. Die alte bleibt.", "macOS did not start the new version. The old one stays.", "macOS n'a pas lancé la nouvelle version. L'ancienne reste.", "macOS non ha avviato la nuova versione. Resta la vecchia.", "macOS no inició la versión nueva. Se mantiene la anterior."],
        "updated": ["Claude Border Info ist jetzt auf Version {0}.", "Claude Border Info is now on version {0}.", "Claude Border Info est maintenant en version {0}.", "Claude Border Info è ora alla versione {0}.", "Claude Border Info está ahora en la versión {0}."],
        "badHash": ["Die Prüfsumme stimmt nicht.", "The checksum does not match.", "La somme de contrôle ne correspond pas.", "Il checksum non corrisponde.", "La suma de comprobación no coincide."],
        "badReply": ["Unerwartete Antwort von GitHub.", "Unexpected reply from GitHub.", "Réponse inattendue de GitHub.", "Risposta inattesa da GitHub.", "Respuesta inesperada de GitHub."],
        "menu": ["Menü", "Menu", "Menu", "Menu", "Menú"],
        "version": ["Version {0}", "Version {0}", "Version {0}", "Versione {0}", "Versión {0}"],
        "check": ["Nach Updates suchen", "Check for updates", "Rechercher des mises à jour", "Cerca aggiornamenti", "Buscar actualizaciones"],
        "checking": ["Suche nach Updates …", "Checking for updates …", "Recherche de mises à jour …", "Ricerca di aggiornamenti …", "Buscando actualizaciones …"],
        "upToDate": ["Border Info ist aktuell.", "Border Info is up to date.", "Border Info est à jour.", "Border Info è aggiornato.", "Border Info está actualizado."],
        "checkFailed": ["Die Suche hat nicht geklappt:", "The check failed:", "La recherche a échoué :", "Ricerca non riuscita:", "La búsqueda ha fallado:"],
        "settings": ["Einstellungen", "Settings", "Paramètres", "Impostazioni", "Ajustes"],
        "back": ["Zurück", "Back", "Retour", "Indietro", "Atrás"],
        "language": ["Sprache", "Language", "Langue", "Lingua", "Idioma"],
        "auto": ["Wie macOS", "Same as macOS", "Comme macOS", "Come macOS", "Como macOS"],
        "hotkey": ["Tastenkombination", "Keyboard shortcut", "Raccourci clavier", "Scorciatoia", "Atajo de teclado"],
        "press": ["Tasten drücken …", "Press keys …", "Appuyez …", "Premi i tasti …", "Pulsa las teclas …"],
        "keyRule": ["⌃⌥ oder ⌃⇧ mit Buchstabe, Zahl oder F-Taste. Esc bricht ab.\nKeine Reaktion? Dann ist sie schon belegt.", "⌃⌥ or ⌃⇧ with a letter, number or F key. Esc cancels.\nNo reaction? Then it is already in use.", "⌃⌥ ou ⌃⇧ avec une lettre, un chiffre ou une touche F. Échap annule.\nAucune réaction ? Il est déjà utilisé.", "⌃⌥ o ⌃⇧ con una lettera, un numero o un tasto F. Esc annulla.\nNessuna reazione? È già in uso.", "⌃⌥ o ⌃⇧ con una letra, un número o una tecla F. Esc cancela.\n¿No reacciona? Ya está en uso."],
        "keyTaken": ["{0} benutzt schon ein anderes Programm.", "{0} is already used by another program.", "{0} est déjà utilisé par un autre programme.", "{0} è già usata da un altro programma.", "{0} ya lo usa otro programa."],
        "saveFailed": ["Speichern hat nicht geklappt:", "Saving failed:", "L'enregistrement a échoué :", "Salvataggio non riuscito:", "No se pudo guardar:"],
        "screen": ["Bildschirm", "Screen", "Écran", "Schermo", "Pantalla"],
        "allScreens": ["Alle Bildschirme", "All screens", "Tous les écrans", "Tutti gli schermi", "Todas las pantallas"],
        "screenNo": ["Bildschirm {0}", "Screen {0}", "Écran {0}", "Schermo {0}", "Pantalla {0}"],
        "preview": ["Vorschau", "Preview", "Aperçu", "Anteprima", "Vista previa"],
        "autostart": ["Autostart", "Open at login", "Ouvrir au démarrage", "Apri al login", "Abrir al iniciar"],
        "autostartBlocked": ["In den Systemeinstellungen ausgeschaltet. Schalte dort unter Anmeldeobjekte Claude Border Info ein.", "Turned off in System Settings. Turn on Claude Border Info there under Login Items.", "Désactivé dans les Réglages Système. Activez-y Claude Border Info sous Ouverture.", "Disattivato in Impostazioni di Sistema. Attiva lì Claude Border Info in Elementi login.", "Desactivado en Ajustes del Sistema. Activa allí Claude Border Info en Ítems de inicio."],
        "cloud": ["Cloud-Sitzungen", "Cloud sessions", "Sessions cloud", "Sessioni cloud", "Sesiones en la nube"],
        "on": ["An", "On", "Activé", "Attivo", "Activado"],
        "off": ["Aus", "Off", "Désactivé", "Disattivo", "Desactivado"],
        "turnOn": ["Einschalten", "Turn on", "Activer", "Attiva", "Activar"],
        "turnOff": ["Ausschalten", "Turn off", "Désactiver", "Disattiva", "Desactivar"],
        "copySetup": ["Skript kopieren", "Copy script", "Copier le script", "Copia script", "Copiar script"],
        "setupCopied": ["Skript kopiert. In der Cloud-Umgebung ganz unten einfügen und diese Adresse erlauben:\n{0}", "Script copied. Paste it at the very end in the cloud environment and allow this address:\n{0}", "Script copié. Collez-le tout en bas dans l'environnement cloud et autorisez cette adresse :\n{0}", "Script copiato. Incollalo in fondo nell'ambiente cloud e consenti questo indirizzo:\n{0}", "Script copiado. Pégalo al final en el entorno en la nube y permite esta dirección:\n{0}"],
        "needDatabase": ["Füge zuerst unten den Link deiner Firebase-Datenbank ein. Anleitung: GitHub-Logo.", "First paste the link of your Firebase database below. Guide: GitHub logo.", "Collez d'abord ci-dessous le lien de votre base Firebase. Guide : logo GitHub.", "Incolla prima qui sotto il link del tuo database Firebase. Guida: logo GitHub.", "Pega primero abajo el enlace de tu base de datos Firebase. Guía: logo de GitHub."],
        "link": ["Link der Firebase-Datenbank", "Firebase database link", "Lien de la base Firebase", "Link del database Firebase", "Enlace de la base de datos Firebase"],
        "save": ["Speichern", "Save", "Enregistrer", "Salva", "Guardar"],
        "saved": ["Gespeichert.", "Saved.", "Enregistré.", "Salvato.", "Guardado."],
        "linkChanged": ["Gespeichert. Kopiere jetzt das Setup-Skript neu und erlaube die neue Adresse in der Cloud-Umgebung.", "Saved. Now copy the setup script again and allow the new address in the cloud environment.", "Enregistré. Recopiez le script et autorisez la nouvelle adresse dans l'environnement cloud.", "Salvato. Copia di nuovo lo script e consenti il nuovo indirizzo nell'ambiente cloud.", "Guardado. Copia de nuevo el script y permite la nueva dirección en el entorno en la nube."],
        "copyLink": ["Link für anderen Computer", "Link for another computer", "Lien pour un autre ordinateur", "Link per un altro computer", "Enlace para otro ordenador"],
        "linkCopied": ["Link kopiert. Am anderen Computer hier einfügen und speichern. Er ist geheim, also nicht veröffentlichen.", "Link copied. Paste and save it here on the other computer. It is secret, so do not publish it.", "Lien copié. Collez-le ici sur l'autre ordinateur et enregistrez. Il est secret, ne le publiez pas.", "Link copiato. Incollalo qui sull'altro computer e salva. È segreto, non pubblicarlo.", "Enlace copiado. Pégalo aquí en el otro ordenador y guarda. Es secreto, no lo publiques."],
        "pcLinked": ["Gespeichert und eingeschaltet. Dieser Mac zeigt jetzt dieselben Cloud-Sitzungen.", "Saved and turned on. This Mac now shows the same cloud sessions.", "Enregistré et activé. Ce Mac affiche maintenant les mêmes sessions cloud.", "Salvato e attivato. Questo Mac mostra ora le stesse sessioni cloud.", "Guardado y activado. Este Mac muestra ahora las mismas sesiones en la nube."],
        "linkBad": ["Das ist kein Link einer Realtime Database. Er endet auf .firebasedatabase.app oder .firebaseio.com.", "This is not a Realtime Database link. It ends in .firebasedatabase.app or .firebaseio.com.", "Ce n'est pas un lien Realtime Database. Il finit par .firebasedatabase.app ou .firebaseio.com.", "Non è un link di Realtime Database. Finisce con .firebasedatabase.app o .firebaseio.com.", "No es un enlace de Realtime Database. Termina en .firebasedatabase.app o .firebaseio.com."],
        "cloudOk": ["Cloud: verbunden", "Cloud: connected", "Cloud : connecté", "Cloud: connesso", "Nube: conectado"],
        "cloudWait": ["Cloud: verbindet …", "Cloud: connecting …", "Cloud : connexion …", "Cloud: connessione …", "Nube: conectando …"],
        "cloudBad": ["Cloud: keine Verbindung.", "Cloud: no connection.", "Cloud : pas de connexion.", "Cloud: nessuna connessione.", "Nube: sin conexión."],
        "copyFailed": ["Kopieren hat nicht geklappt:", "Copying failed:", "La copie a échoué :", "Copia non riuscita:", "No se pudo copiar:"],
        "quit": ["Beenden", "Quit", "Quitter", "Esci", "Salir"],
        "remove": ["Entfernen", "Uninstall", "Désinstaller", "Disinstalla", "Desinstalar"],
        "cancel": ["Abbrechen", "Cancel", "Annuler", "Annulla", "Cancelar"],
        "refresh": ["Aktualisieren", "Update", "Mettre à jour", "Aggiorna", "Actualizar"],
        "unknownOption": ["Unbekannte Option: {0}", "Unknown option: {0}", "Option inconnue : {0}", "Opzione sconosciuta: {0}", "Opción desconocida: {0}"],
        "setupFailed": ["Das hat nicht geklappt:", "That did not work:", "Cela n'a pas fonctionné :", "Non ha funzionato:", "No ha funcionado:"],
        "setupAgain": ["Claude Border Info ist schon installiert.", "Claude Border Info is already installed.", "Claude Border Info est déjà installé.", "Claude Border Info è già installato.", "Claude Border Info ya está instalado."],
        "setupAsk": ["Zeigt am Bildschirmrand, was Claude Code gerade macht.\n\nDas Setup\n– installiert die App: {0}\n– startet sie künftig bei der Anmeldung\n– trägt Status-Hooks in die Claude-Einstellungen ein\n\nJetzt installieren?", "Shows at the edge of the screen what Claude Code is doing.\n\nThe setup\n– installs the app: {0}\n– starts it at login from now on\n– adds status hooks to the Claude settings\n\nInstall now?", "Montre au bord de l'écran ce que fait Claude Code.\n\nL'installation\n– installe l'app : {0}\n– la lance désormais à l'ouverture de session\n– ajoute des hooks d'état aux réglages de Claude\n\nInstaller maintenant ?", "Mostra sul bordo dello schermo cosa sta facendo Claude Code.\n\nIl setup\n– installa l'app: {0}\n– la avvia d'ora in poi al login\n– aggiunge hook di stato alle impostazioni di Claude\n\nInstallare ora?", "Muestra en el borde de la pantalla lo que hace Claude Code.\n\nLa instalación\n– instala la app: {0}\n– la inicia a partir de ahora al iniciar sesión\n– añade hooks de estado a los ajustes de Claude\n\n¿Instalar ahora?"],
        "setupDone": ["Claude Border Info ist installiert und läuft.\n\nDas Menü öffnest du mit {0} oder über das Symbol in der Menüleiste. Dort kannst du es auch wieder entfernen.", "Claude Border Info is installed and running.\n\nOpen the menu with {0} or the icon in the menu bar. You can also uninstall it there.", "Claude Border Info est installé et lancé.\n\nOuvrez le menu avec {0} ou l'icône de la barre des menus. Vous pouvez aussi le désinstaller là.", "Claude Border Info è installato e attivo.\n\nApri il menu con {0} o con l'icona nella barra dei menu. Lì puoi anche disinstallarlo.", "Claude Border Info está instalado y en marcha.\n\nAbre el menú con {0} o con el icono de la barra de menús. Allí también puedes desinstalarlo."],
        "removeAsk": ["Claude Border Info mit allen Einstellungen entfernen?", "Uninstall Claude Border Info and all its settings?", "Désinstaller Claude Border Info et tous ses réglages ?", "Disinstallare Claude Border Info e tutte le sue impostazioni?", "¿Desinstalar Claude Border Info y todos sus ajustes?"],
        "removed": ["Claude Border Info ist entfernt.", "Claude Border Info has been uninstalled.", "Claude Border Info est désinstallé.", "Claude Border Info è stato disinstallato.", "Claude Border Info se ha desinstalado."],
        "badSettings": ["Die Claude-Einstellungen sind kein gültiges JSON, es wurde nichts verändert:", "The Claude settings are not valid JSON, nothing was changed:", "Les réglages de Claude ne sont pas un JSON valide, rien n'a été modifié :", "Le impostazioni di Claude non sono un JSON valido, non è stato modificato nulla:", "Los ajustes de Claude no son un JSON válido, no se ha cambiado nada:"],
    ]

    private static var index: Int {
        var c = Config.current.language
        if c == "auto" { c = String((Locale.preferredLanguages.first ?? "en").prefix(2)) }
        return codes.firstIndex(of: c) ?? 1 // unbekannte Sprache: Englisch
    }

    static func t(_ key: String) -> String { texts[key]![index] }
    static func t(_ key: String, _ value: String) -> String { t(key).replacingOccurrences(of: "{0}", with: value) }
}

/// Tastenkombination, die in ganz macOS gilt. Braucht keine Freigabe in den Systemeinstellungen
@MainActor
final class Hotkey {
    nonisolated static let option = 1, ctrl = 2, shift = 4
    private static let digits = [18: "1", 19: "2", 20: "3", 21: "4", 23: "5", 22: "6", 26: "7", 28: "8", 25: "9", 29: "0"]
    private static let fkeys = [122: "F1", 120: "F2", 99: "F3", 118: "F4", 96: "F5", 97: "F6", 98: "F7", 100: "F8",
                                101: "F9", 109: "F10", 103: "F11", 111: "F12"]
    private static var pressed: (() -> Void)?
    private var ref: EventHotKeyRef?

    init(_ action: @escaping () -> Void) {
        Hotkey.pressed = action
        var type = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
        InstallEventHandler(GetApplicationEventTarget(), { _, _, _ in
            DispatchQueue.main.async { Hotkey.pressed?() }
            return noErr
        }, 1, &type, nil, nil)
    }

    /// false, wenn ein anderes Programm die Kombination schon hat
    @discardableResult
    func set(_ mods: Int, _ key: String) -> Bool {
        clear()
        guard let code = Hotkey.code(key) else { return false }
        let m = (mods & Hotkey.option != 0 ? optionKey : 0) | (mods & Hotkey.ctrl != 0 ? controlKey : 0)
            | (mods & Hotkey.shift != 0 ? shiftKey : 0)
        let id = EventHotKeyID(signature: 0x42494E46, id: 1) // "BINF"
        return RegisterEventHotKey(UInt32(code), UInt32(m), id, GetApplicationEventTarget(), 0, &ref) == noErr
    }

    func clear() {
        if let r = ref { UnregisterEventHotKey(r) }
        ref = nil
    }

    /// Nur Kombinationen, die nichts Wichtiges wegnehmen (Befehlstaste, Sonderzeichen mit Option)
    nonisolated static func valid(_ mods: Int, _ key: String) -> Bool {
        mods & ctrl != 0 && mods & (option | shift) != 0 && mods < 8 && Cloud.matches(key, "[A-Z0-9]|F[1-9]|F1[0-2]")
    }

    nonisolated static func name(_ mods: Int, _ key: String) -> String {
        (mods & ctrl != 0 ? "⌃ " : "") + (mods & option != 0 ? "⌥ " : "") + (mods & shift != 0 ? "⇧ " : "") + key
    }

    /// Name der gedrueckten Taste, unabhaengig von Sondertasten
    static func key(_ e: NSEvent) -> String {
        let c = Int(e.keyCode)
        return digits[c] ?? fkeys[c] ?? (e.characters(byApplyingModifiers: []) ?? "").uppercased()
    }

    /// Tastencode zu einem Namen, passend zur Tastaturbelegung (Y und Z liegen z. B. verschieden)
    private static func code(_ key: String) -> Int? {
        if let d = digits.first(where: { $0.value == key }) ?? fkeys.first(where: { $0.value == key }) { return d.key }
        guard let source = TISCopyCurrentASCIICapableKeyboardLayoutInputSource()?.takeRetainedValue(),
              let p = TISGetInputSourceProperty(source, kTISPropertyUnicodeKeyLayoutData) else { return nil }
        let data = Unmanaged<CFData>.fromOpaque(p).takeUnretainedValue() as Data
        return data.withUnsafeBytes { raw -> Int? in
            guard let layout = raw.bindMemory(to: UCKeyboardLayout.self).baseAddress else { return nil }
            for c in 0..<50 {
                var dead: UInt32 = 0, n = 0
                var out = [UniChar](repeating: 0, count: 4)
                UCKeyTranslate(layout, UInt16(c), UInt16(kUCKeyActionDown), 0, UInt32(LMGetKbdType()),
                               OptionBits(kUCKeyTranslateNoDeadKeysMask), &dead, 4, &n, &out)
                if String(decoding: out.prefix(n), as: UTF16.self).uppercased() == key { return c }
            }
            return nil
        }
    }
}

// ---- Fenster ------------------------------------------------------------------

/// Claude-Farben, weiss oder schwarz passend zum Modus von macOS
enum Theme {
    static let clay = rgb(198, 97, 63), clayDark = rgb(173, 80, 49)
    static let back = pair(rgb(255, 255, 255), rgb(20, 20, 19))
    static let soft = pair(rgb(240, 238, 230), rgb(48, 48, 46))
    static let line = pair(rgb(209, 207, 197), rgb(94, 93, 89))
    static let ink = pair(rgb(20, 20, 19), rgb(250, 249, 245))
    static let gray = pair(rgb(94, 93, 89), rgb(176, 174, 165))

    private static func rgb(_ r: Double, _ g: Double, _ b: Double) -> NSColor {
        NSColor(srgbRed: r / 255, green: g / 255, blue: b / 255, alpha: 1)
    }
    private static func pair(_ light: NSColor, _ dark: NSColor) -> NSColor {
        NSColor(name: nil) { $0.bestMatch(from: [.aqua, .darkAqua]) == .darkAqua ? dark : light }
    }
}

/// Flacher, runder Knopf in den Claude-Farben
@MainActor
class ClaudeButton: NSButton {
    private let main: Bool
    var onClick: (() -> Void)?
    fileprivate var hover = false

    init(main: Bool = false) {
        self.main = main
        super.init(frame: .zero)
        isBordered = false
        title = ""
        font = .systemFont(ofSize: 13)
        focusRingType = .none
        target = self
        action = #selector(fire)
    }
    required init?(coder: NSCoder) { fatalError() }

    @objc private func fire() { onClick?() }

    override func updateTrackingAreas() {
        trackingAreas.forEach(removeTrackingArea)
        addTrackingArea(NSTrackingArea(rect: bounds, options: [.mouseEnteredAndExited, .activeAlways], owner: self))
        super.updateTrackingAreas()
    }
    override func mouseEntered(with e: NSEvent) { hover = true; needsDisplay = true }
    override func mouseExited(with e: NSEvent) { hover = false; needsDisplay = true }
    override func resetCursorRects() { addCursorRect(bounds, cursor: .pointingHand) }

    fileprivate var focused: Bool { window?.firstResponder === self && NSApplication.shared.isFullKeyboardAccessEnabled }

    override func draw(_ dirty: NSRect) {
        let lit = isEnabled && (hover || isHighlighted)
        var fill = lit || main ? (isHighlighted || (main && lit) ? Theme.clayDark : Theme.clay) : Theme.back
        var text = lit || main ? NSColor.white : Theme.ink
        if !isEnabled { fill = Theme.soft; text = Theme.gray }
        let b = bounds.insetBy(dx: 1, dy: 1)
        let path = NSBezierPath(roundedRect: b, xRadius: b.height / 4, yRadius: b.height / 4)
        fill.setFill()
        path.fill()
        // Dunkler Rand zeigt bei Tastaturbedienung den gewaehlten Knopf
        if focused || !(main || lit) {
            (focused ? Theme.ink : Theme.line).setStroke()
            path.lineWidth = focused ? 2 : 1
            path.stroke()
        }
        let p = NSMutableParagraphStyle()
        p.alignment = .center
        p.lineBreakMode = .byTruncatingTail
        let s = NSAttributedString(string: title, attributes: [.font: font!, .foregroundColor: text, .paragraphStyle: p])
        let h = s.size().height
        s.draw(in: NSRect(x: 4, y: (bounds.height - h) / 2, width: bounds.width - 8, height: h))
    }
}

/// Das GitHub-Logo als Knopf
@MainActor
final class LogoButton: ClaudeButton {
    // Offizielles Logo (Octicons, 16 x 16), nur M, C, c und z
    private static let mark = "M8 0C3.58 0 0 3.58 0 8c0 3.54 2.29 6.53 5.47 7.59.4.07.55-.17.55-.38 0-.19-.01-.82-.01-1.49"
        + "-2.01.37-2.53-.49-2.69-.94-.09-.23-.48-.94-.82-1.13-.28-.15-.68-.52-.01-.53.63-.01 1.08.58 1.23.82"
        + ".72 1.21 1.87.87 2.33.66.07-.52.28-.87.51-1.07-1.78-.2-3.64-.89-3.64-3.95 0-.87.31-1.59.82-2.15"
        + "-.08-.2-.36-1.02.08-2.12 0 0 .67-.21 2.2.82.64-.18 1.32-.27 2-.27.68 0 1.36.09 2 .27"
        + " 1.53-1.04 2.2-.82 2.2-.82.44 1.1.16 1.92.08 2.12.51.56.82 1.27.82 2.15 0 3.07-1.87 3.75-3.65 3.95"
        + ".29.25.54.73.54 1.48 0 1.07-.01 1.93-.01 2.2 0 .21.15.46.55.38C13.71 14.53 16 11.54 16 8c0-4.42-3.58-8-8-8z"

    override func draw(_ dirty: NSRect) {
        let size = min(bounds.width, bounds.height) * 0.8
        let path = LogoButton.shape()
        let t = NSAffineTransform()
        t.translateX(by: (bounds.width - size) / 2, yBy: (bounds.height - size) / 2)
        t.scale(by: size / 16)
        path.transform(using: t as AffineTransform)
        (hover ? Theme.clay : Theme.ink).setFill()
        path.fill()
        if focused {
            Theme.ink.setStroke()
            let r = NSBezierPath(rect: bounds.insetBy(dx: 1, dy: 1))
            r.lineWidth = 2
            r.stroke()
        }
    }

    private static func all(_ rule: String, _ text: String) -> [String] {
        let r = try! NSRegularExpression(pattern: rule)
        return r.matches(in: text, range: NSRange(text.startIndex..., in: text)).map { String(text[Range($0.range, in: text)!]) }
    }

    private static func shape() -> NSBezierPath {
        let path = NSBezierPath()
        var at = NSPoint.zero
        for part in all("[MCc][^MCcz]*", mark) {
            let n = all("-?([0-9]+\\.?[0-9]*|\\.[0-9]+)", part).map { Double($0)! }
            if part.hasPrefix("M") { at = NSPoint(x: n[0], y: n[1]); path.move(to: at); continue }
            for i in stride(from: 0, to: n.count - 5, by: 6) {
                let o = part.hasPrefix("c") ? at : .zero
                func p(_ k: Int) -> NSPoint { NSPoint(x: o.x + n[i + k], y: o.y + n[i + k + 1]) }
                at = p(4)
                path.curve(to: at, controlPoint1: p(0), controlPoint2: p(2))
            }
        }
        path.close()
        return path
    }
}

/// Zaehlt von oben links, wie die Fenster unter Windows
final class FlippedView: NSView {
    override var isFlipped: Bool { true }
}

/// Gemeinsames Aussehen von Menue und Update-Fenster: oben rechts, Claude-Farben, hell oder dunkel.
/// Bekommt die Tastatur, ohne das gerade benutzte Programm in den Hintergrund zu schicken
@MainActor
class ClaudePanel: NSPanel, NSWindowDelegate {
    let heading = ClaudePanel.label(NSFont(name: "Georgia", size: 19) ?? .systemFont(ofSize: 19), Theme.ink)
    let info = ClaudePanel.label(.systemFont(ofSize: 13), Theme.gray)
    var onClosed: (() -> Void)?

    init(_ width: Double, _ height: Double) {
        super.init(contentRect: NSRect(x: 0, y: 0, width: width, height: height),
                   styleMask: [.titled, .closable, .fullSizeContentView, .nonactivatingPanel], backing: .buffered, defer: false)
        title = Program.shortName
        titleVisibility = .hidden
        titlebarAppearsTransparent = true
        standardWindowButton(.miniaturizeButton)?.isHidden = true
        standardWindowButton(.zoomButton)?.isHidden = true
        isReleasedWhenClosed = false
        hidesOnDeactivate = false
        isFloatingPanel = true
        level = .statusBar
        collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        backgroundColor = Theme.back
        contentView = FlippedView(frame: NSRect(x: 0, y: 0, width: width, height: height))
        delegate = self
        put(heading, 16, 34, width - 32, 28)
        put(info, 16, 66, width - 32, 58)
    }

    override var canBecomeKey: Bool { true }

    static func label(_ font: NSFont, _ color: NSColor) -> NSTextField {
        let l = NSTextField(wrappingLabelWithString: "")
        l.font = font
        l.textColor = color
        l.isSelectable = false
        return l
    }

    func put(_ v: NSView, _ x: Double, _ y: Double, _ w: Double, _ h: Double) {
        v.frame = NSRect(x: x, y: y, width: w, height: h)
        if v.superview == nil { contentView?.addSubview(v) }
    }

    /// Oben rechts, oder unter einem Fenster, das dort schon offen ist
    func place(below other: NSWindow?) {
        guard let area = NSScreen.screens.first?.visibleFrame else { return }
        let top = other.map { $0.frame.minY - 12 } ?? area.maxY - 12
        setFrameTopLeftPoint(NSPoint(x: area.maxX - frame.width - 12, y: top))
    }

    /// Hoehe aendern, die obere Kante bleibt stehen
    func setHeight(_ h: Double) {
        let top = frame.maxY
        setFrame(NSRect(x: frame.minX, y: top - h, width: frame.width, height: h), display: true)
    }

    func windowWillClose(_ n: Notification) { onClosed?() }

    /// Ohne Menueleiste gibt es Kopieren und Einfuegen nicht von selbst
    override func performKeyEquivalent(with e: NSEvent) -> Bool {
        if e.modifierFlags.intersection([.command, .control, .option, .shift]) == .command {
            let actions = ["x": #selector(NSText.cut(_:)), "c": #selector(NSText.copy(_:)),
                           "v": #selector(NSText.paste(_:)), "a": #selector(NSText.selectAll(_:))]
            let key = e.charactersIgnoringModifiers ?? ""
            if key == "w" { close(); return true }
            if let a = actions[key], firstResponder?.tryToPerform(a, with: self) == true { return true }
        }
        return super.performKeyEquivalent(with: e)
    }
}

/// Eintrag einer Auswahlliste
@MainActor
final class ActionItem: NSMenuItem {
    private let run: () -> Void
    init(_ title: String, chosen: Bool = false, _ run: @escaping () -> Void) {
        self.run = run
        super.init(title: title, action: #selector(fire), keyEquivalent: "")
        target = self
        state = chosen ? .on : .off
    }
    required init(coder: NSCoder) { fatalError() }
    @objc private func fire() { run() }
}

/// Das Menue: Updates suchen, GitHub, Einstellungen
@MainActor
final class MenuPanel: ClaudePanel {
    var onFound: ((Updater.Release) -> Void)?
    var onPreview: (() -> Void)?
    var onQuit: (() -> Void)?
    var onUninstall: (() -> Void)?

    private let hotkey: Hotkey, cloud: Cloud
    private let check = ClaudeButton(main: true), settings = ClaudeButton(), quit = ClaudeButton()
    private let language = ClaudeButton(), keys = ClaudeButton(), screenButton = ClaudeButton(), preview = ClaudeButton(),
                autostartButton = ClaudeButton(), cloudButton = ClaudeButton(), saveButton = ClaudeButton(), back = ClaudeButton(), removeButton = ClaudeButton()
    private let logo = LogoButton()
    private let labels = (0..<6).map { _ in ClaudePanel.label(.systemFont(ofSize: 13), Theme.ink) }
    private let hint = ClaudePanel.label(.systemFont(ofSize: 12), Theme.gray)
    private let link = NSTextField()
    private var status = "", problem = "" // problem: Meldung in den Einstellungen
    private var autostart = Setup.Autostart.on // nur beim Oeffnen gelesen, nicht jede Sekunde
    private var refresh: Timer?
    private var inSettings = false, checking = false, recording = false, closed = false

    init(_ hotkey: Hotkey, _ cloud: Cloud) {
        self.hotkey = hotkey
        self.cloud = cloud
        super.init(370, 250)
        put(check, 16, 134, 338, 36)
        for (i, l) in labels.enumerated() { put(l, 16, [80, 120, 160, 200, 240, 278][i], i == 2 ? 88 : i == 5 ? 338 : 150, 18) }
        put(language, 170, 72, 184, 32)
        put(keys, 170, 112, 184, 32)
        put(screenButton, 106, 152, 138, 32)
        put(preview, 250, 152, 104, 32)
        put(autostartButton, 170, 192, 184, 32)
        put(cloudButton, 170, 232, 184, 32)
        put(link, 16, 302, 226, 24)
        put(saveButton, 250, 298, 104, 32)
        put(hint, 16, 338, 338, 64)
        link.font = .systemFont(ofSize: 12)
        link.usesSingleLineMode = true
        link.cell?.isScrollable = true
        link.cell?.sendsActionOnEndEditing = false
        link.target = self
        link.action = #selector(enterLink)

        check.onClick = { [weak self] in self?.search() }
        logo.onClick = { [weak self] in
            NSWorkspace.shared.open(URL(string: "https://github.com/" + Updater.repo)!)
            self?.close()
        }
        settings.onClick = { [weak self] in self?.show(true) }
        back.onClick = { [weak self] in self?.show(false) }
        quit.onClick = { [weak self] in self?.onQuit?() }
        removeButton.onClick = { [weak self] in self?.onUninstall?() }
        language.onClick = { [weak self] in self?.chooseLanguage() }
        keys.onClick = { [weak self] in
            guard let me = self else { return }
            if me.recording { me.stopRecording() } else { me.record() }
        }
        screenButton.onClick = { [weak self] in self?.chooseScreen() }
        preview.onClick = { [weak self] in self?.stopRecording(); self?.onPreview?() }
        autostartButton.onClick = { [weak self] in self?.toggleAutostart() }
        cloudButton.onClick = { [weak self] in self?.chooseCloud() }
        saveButton.onClick = { [weak self] in _ = self?.saveLink() }

        let t = Timer(timeInterval: 1, target: self, selector: #selector(tick), userInfo: nil, repeats: true)
        RunLoop.main.add(t, forMode: .common)
        refresh = t
        show(false)
    }

    @objc private func tick() { if inSettings { fill() } } // Verbindung zur Cloud
    @objc private func enterLink() { _ = saveLink() }

    private func show(_ toSettings: Bool) {
        stopRecording()
        inSettings = toSettings
        problem = ""
        if inSettings { autostart = Setup.autostart }
        // Nur hier fuellen, damit Getipptes nicht verloren geht
        link.stringValue = Config.current.cloudHost == "" ? "" : "https://" + Config.current.cloudHost
        let height = inSettings ? 456.0 : 250.0, bottom = height - 48
        setHeight(height)
        put(logo, 16, bottom, 32, 32)
        for b in [quit, removeButton] { put(b, 58, bottom, 146, 32) }
        for b in [settings, back] { put(b, 214, bottom, 140, 32) }
        for v in [info, check, settings, quit] as [NSView] { v.isHidden = inSettings }
        for v in labels + [language, keys, screenButton, preview, autostartButton, cloudButton, link, saveButton, hint, back, removeButton] as [NSView] {
            v.isHidden = !inSettings
        }
        makeFirstResponder(inSettings ? back : check)
        fill()
    }

    /// Alle Texte setzen, auch nach einem Sprachwechsel
    private func fill() {
        let c = Config.current
        heading.stringValue = L.t(inSettings ? "settings" : "menu")
        info.stringValue = L.t("version", Updater.pretty(Updater.current)) + "\n" + status
        check.title = L.t(checking ? "checking" : "check")
        check.isEnabled = !checking
        settings.title = L.t("settings")
        quit.title = L.t("quit")
        back.title = L.t("back")
        removeButton.title = L.t("remove") + " …"
        for (l, k) in zip(labels, ["language", "hotkey", "screen", "autostart", "cloud", "link"]) { l.stringValue = L.t(k) }
        language.title = L.codes.firstIndex(of: c.language).map { L.names[$0] } ?? L.t("auto")
        keys.title = recording ? L.t("press") : Hotkey.name(c.mods, c.key)
        screenButton.title = Screens.text()
        preview.title = L.t("preview")
        autostartButton.title = L.t(autostart == .on ? "on" : "off")
        autostartButton.setAccessibilityLabel(L.t("autostart") + ": " + autostartButton.title) // "An" steht hier zweimal
        cloudButton.title = L.t(c.cloudOn ? "on" : "off")
        saveButton.title = L.t("save")
        logo.setAccessibilityLabel("GitHub")
        hint.stringValue = problem != "" ? problem : recording ? L.t("keyRule") : c.cloudOn ? cloud.info : ""
    }

    private func search() {
        checking = true
        status = ""
        fill()
        DispatchQueue.global().async {
            let result = Result { try Updater.find() }
            DispatchQueue.main.async { [weak self] in self?.searched(result) }
        }
    }

    private func searched(_ result: Result<Updater.Release?, Error>) {
        checking = false
        switch result {
        case .success(let r?):
            let found = onFound
            if !closed { close() }
            found?(r)
            return
        case .success: status = L.t("upToDate")
        case .failure(let e): status = L.t("checkFailed") + " " + e.localizedDescription
        }
        fill()
    }

    private func popUp(_ items: [ActionItem], _ below: NSView) {
        stopRecording()
        let m = NSMenu()
        m.items = items
        m.minimumWidth = below.frame.width
        m.popUp(positioning: nil, at: NSPoint(x: 0, y: below.bounds.height + 2), in: below)
    }

    private func chooseLanguage() {
        let all = [("auto", L.t("auto"))] + Array(zip(L.codes, L.names))
        popUp(all.map { code, name in
            ActionItem(name, chosen: code == Config.current.language) { [weak self] in
                Config.current.language = code
                self?.status = ""
                self?.save()
            }
        }, language)
    }

    /// Liste mit Haken. Nach jedem Klick geht sie wieder auf, damit man mehrere waehlen kann
    private func chooseScreen() {
        var clicked: Bool
        repeat {
            clicked = false
            func item(_ id: String, _ name: String, _ on: Bool) -> ActionItem {
                ActionItem(name, chosen: on) { [weak self] in
                    clicked = true
                    Screens.toggle(id)
                    self?.save()
                }
            }
            let all = NSScreen.screens, on = Screens.marked()
            popUp([item("", L.t("allScreens"), on.count == all.count)] + all.enumerated().map { i, s in
                item(Screens.id(s), L.t("screenNo", String(i + 1)) + " (" + s.localizedName + ")", on.contains(Screens.id(s)))
            }, screenButton)
        } while clicked && !closed
    }

    private func toggleAutostart() {
        stopRecording()
        problem = ""
        do {
            try Setup.setAutostart(autostart != .on)
            autostart = Setup.autostart
            // Was in den Systemeinstellungen aus ist, kann nur der Nutzer dort wieder einschalten
            if autostart == .blocked { problem = L.t("autostartBlocked") }
        } catch { problem = L.t("saveFailed") + " " + error.localizedDescription }
        fill()
    }

    private func chooseCloud() {
        popUp(Config.current.cloudOn ? [
            ActionItem(L.t("copySetup")) { [weak self] in self?.copySetup() },
            ActionItem(L.t("copyLink")) { [weak self] in
                self?.copy(Cloud.pcLink(Config.current.cloudHost, Config.current.cloud), L.t("linkCopied"))
            },
            ActionItem(L.t("turnOff")) { [weak self] in self?.setCloud(false) },
        ] : [
            ActionItem(L.t("turnOn")) { [weak self] in
                guard let me = self else { return }
                me.setCloud(true)
                if me.problem == "" { me.copySetup() }
            },
        ], cloudButton)
    }

    private func setCloud(_ on: Bool) {
        if on {
            if !saveLink() { return } // vielleicht eingetippt, aber noch nicht gespeichert
            if Config.current.cloudHost == "" { problem = L.t("needDatabase"); fill(); return }
            if Config.current.cloud == "" { Config.current.cloud = Cloud.newChannel() }
        }
        Config.current.cloudOn = on
        save()
        cloud.start(Config.current)
    }

    /// Speichert den Link lokal. Ein leeres Feld entfernt ihn und schaltet die Cloud aus
    private func saveLink() -> Bool {
        stopRecording()
        let empty = link.stringValue.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty
        guard let found = empty ? (host: "", channel: "") : Cloud.hostOf(link.stringValue) else {
            problem = L.t("linkBad")
            fill()
            return false
        }
        let old = Config.current, host = found.host, channel = found.channel
        let fromPc = channel != "" // Link von einem anderen Computer: Kanal uebernehmen und gleich einschalten
        let changed = host != old.cloudHost || (fromPc && (channel != old.cloud || !old.cloudOn))
        Config.current.cloudHost = host
        if fromPc {
            Config.current.cloud = channel
            Config.current.cloudOn = true
        }
        if host == "" { Config.current.cloudOn = false } else { link.stringValue = "https://" + host }
        save()
        if changed { cloud.start(Config.current) }
        if problem != "" { return false }
        problem = L.t(fromPc ? "pcLinked" : changed && Config.current.cloudOn ? "linkChanged" : "saved")
        fill()
        return true
    }

    private func copySetup() {
        copy(Cloud.setupScript(Config.current.cloudHost, Config.current.cloud), L.t("setupCopied", Config.current.cloudHost))
    }

    private func copy(_ text: String, _ message: String) {
        NSPasteboard.general.clearContents()
        problem = NSPasteboard.general.setString(text, forType: .string) ? message : L.t("copyFailed")
        fill()
    }

    private func save() {
        problem = ""
        do { try Config.current.save() } catch { problem = L.t("saveFailed") + " " + error.localizedDescription }
        fill()
    }

    private func record() {
        makeFirstResponder(keys)
        hotkey.clear() // damit auch die jetzige Kombination hier ankommt
        recording = true
        problem = ""
        fill()
    }

    private func stopRecording() {
        if !recording { return }
        recording = false
        hotkey.set(Config.current.mods, Config.current.key)
        fill()
    }

    override func sendEvent(_ e: NSEvent) {
        if e.type == .keyDown && recording { recorded(e); return }
        super.sendEvent(e)
    }

    private func recorded(_ e: NSEvent) {
        if e.keyCode == 53 { problem = ""; stopRecording(); return } // Esc
        let f = e.modifierFlags, key = Hotkey.key(e)
        let mods = (f.contains(.option) ? Hotkey.option : 0) | (f.contains(.control) ? Hotkey.ctrl : 0)
            | (f.contains(.shift) ? Hotkey.shift : 0)
        if f.contains(.command) || !Hotkey.valid(mods, key) { return } // die Regel steht schon da
        if !hotkey.set(mods, key) {
            problem = L.t("keyTaken", Hotkey.name(mods, key))
            stopRecording()
            return
        }
        recording = false
        Config.current.mods = mods
        Config.current.key = key
        save()
    }

    /// Esc
    override func cancelOperation(_ sender: Any?) { if inSettings { show(false) } else { close() } }

    // Wie jedes Menue: Klick daneben schliesst
    @objc func windowDidResignKey(_ n: Notification) { if !closed { close() } }

    override func close() {
        if closed { return }
        closed = true
        refresh?.invalidate() // haelt sonst das Fenster fest
        stopRecording()
        super.close()
    }
}

/// Kleines Fenster oben rechts: neue Version installieren oder jetzt nicht
@MainActor
final class UpdatePopup: ClaudePanel {
    var onReady: (() -> Void)?
    private let release: Updater.Release
    private let install = ClaudeButton(main: true), later = ClaudeButton()

    init(_ r: Updater.Release) {
        release = r
        super.init(370, 178)
        heading.stringValue = L.t("updateTitle")
        info.stringValue = L.t("newVersion", Updater.pretty(r.version)) + "\n" + L.t("installed", Updater.pretty(Updater.current))
        install.title = L.t("install")
        later.title = L.t("later")
        put(install, 100, 132, 120, 32)
        put(later, 228, 132, 126, 32)
        install.onClick = { [weak self] in self?.start() }
        later.onClick = { [weak self] in self?.close() }
    }

    private func start() {
        install.isEnabled = false
        later.isEnabled = false
        info.stringValue = L.t("loading", Updater.pretty(release.version))
        let r = release
        DispatchQueue.global().async {
            let result = Result { try Updater.download(r) }
            DispatchQueue.main.async { [weak self] in
                guard let me = self, me.isVisible else { return } // Fenster inzwischen geschlossen
                switch result {
                case .success: me.onReady?()
                case .failure(let e):
                    me.info.stringValue = L.t("updateFailed") + "\n" + e.localizedDescription
                    me.install.title = L.t("retry")
                    me.install.isEnabled = true
                    me.later.isEnabled = true
                }
            }
        }
    }

    override func cancelOperation(_ sender: Any?) { close() }
}

// ---- Setup --------------------------------------------------------------------

/// Installiert, aktualisiert und entfernt Border Info fuer den angemeldeten Nutzer
enum Setup {
    private static let events = [
        "UserPromptSubmit", "PreToolUse", "PermissionRequest", "PermissionDenied", "PostToolUse",
        "PostToolUseFailure", "PostToolBatch", "SubagentStop", "Elicitation", "ElicitationResult",
        "Stop", "StopFailure", "Interrupt", "SessionEnd",
    ]
    private static var settings: String { Program.home + "/.claude/settings.json" }
    private static var agent: String { Program.home + "/Library/LaunchAgents/" + Program.label + ".plist" }
    private static var userApps: String { Program.home + "/Applications" }

    static func exe(_ app: String) -> String { app + "/Contents/MacOS/" + Program.binary }

    /// Die installierte App laut Autostart-Eintrag, falls es sie noch gibt
    static var installedApp: String? {
        guard let p = NSDictionary(contentsOfFile: agent), let e = (p["ProgramArguments"] as? [String])?.first,
              e.hasSuffix("/Contents/MacOS/" + Program.binary), FileManager.default.fileExists(atPath: e) else { return nil }
        return String(e.dropLast(exe("").count))
    }

    /// Laeuft diese App schon von ihrem Platz? Dann ist sie der Waechter
    static var runsInstalled: Bool { installedApp.map { real($0) == real(Bundle.main.bundlePath) } ?? false }

    @MainActor static func ask() throws {
        if Program.quiet { return try install() }
        let a = NSAlert()
        a.messageText = Program.name
        if installedApp != nil {
            a.informativeText = L.t("setupAgain")
            a.addButton(withTitle: L.t("refresh"))
            a.addButton(withTitle: L.t("cancel"))
            a.addButton(withTitle: L.t("remove"))
        } else {
            a.informativeText = L.t("setupAsk", target(update: false))
            a.addButton(withTitle: L.t("install"))
            a.addButton(withTitle: L.t("cancel"))
        }
        NSApplication.shared.activate(ignoringOtherApps: true)
        switch a.runModal() {
        case .alertFirstButtonReturn: try install()
        case .alertThirdButtonReturn: try uninstall()
        default: break
        }
    }

    /// Wer die App selbst in einen Programme-Ordner gezogen hat, behaelt sie dort
    private static func target(update: Bool) -> String {
        let me = real(Bundle.main.bundlePath), parent = (me as NSString).deletingLastPathComponent
        return update || parent == "/Applications" || parent == real(userApps) ? me : userApps + "/" + Program.name + ".app"
    }

    @MainActor static func install(updatedBy keep: Int32? = nil) throws {
        // Zuerst pruefen: ist settings.json unlesbar, wird gar nichts veraendert
        var json = try readSettings()
        let fm = FileManager.default
        let me = real(Bundle.main.bundlePath), app = target(update: keep != nil), before = installedApp

        if let b = before { Processes.stop(exe(b), keep: keep ?? 0) }
        Processes.stop(exe(app), keep: keep ?? 0)
        mkdir(Program.dir, 0o700)
        if me != real(app) {
            // Erst fertig kopieren, dann tauschen
            try fm.createDirectory(atPath: userApps, withIntermediateDirectories: true)
            let temp = userApps + "/." + Program.binary + "-\(getpid()).app"
            do {
                try fm.copyItem(atPath: me, toPath: temp)
                if fm.fileExists(atPath: app) { try fm.removeItem(atPath: app) }
                try fm.moveItem(atPath: temp, toPath: app)
            } catch {
                try? fm.removeItem(atPath: temp)
                throw error
            }
        }
        // Bis hierhin kommt nur, wer die geladene App in macOS schon freigegeben hat.
        // Ohne die Markierung fragt macOS bei der installierten Kopie nicht noch einmal
        unquarantine(app)

        removeHooks(&json, keepEmpty: true)
        addHooks(&json, exe(app))
        try writeSettings(json)
        try writeAgent(exe(app))
        // Von uns angelegte Kopie, wenn die App jetzt woanders liegt
        if let b = before, real(b) != real(app), real((b as NSString).deletingLastPathComponent) == real(userApps) {
            try? fm.removeItem(atPath: b)
        }
        try launch(app)
        if keep == nil { say(L.t("setupDone", Hotkey.name(Config.current.mods, Config.current.key))) }
    }

    private static func unquarantine(_ app: String) {
        let all = [""] + ((FileManager.default.enumerator(atPath: app)?.allObjects as? [String]) ?? []).map { "/" + $0 }
        for f in all { removexattr(app + f, "com.apple.quarantine", XATTR_NOFOLLOW) }
    }

    /// Startet den Rand unabhaengig von diesem Prozess
    static func launch(_ app: String) throws {
        if Program.test { // "open" wuerde die Testangaben nicht zuverlaessig weitergeben
            try Processes.run(exe(app), Program.testArgs, wait: 0)
        } else if try Processes.run("/usr/bin/open", ["-n", app], wait: 20) != 0 {
            throw Problem(L.t("blocked"))
        }
    }

    @MainActor static func uninstall(confirmed: Bool = false) throws {
        if !confirmed && !Program.quiet && !confirm(L.t("removeAsk"), L.t("remove")) { return }
        let fm = FileManager.default
        // Hooks zuerst, damit Claude keine geloeschte Datei mehr aufruft
        var json = try readSettings()
        if removeHooks(&json, keepEmpty: false) { try writeSettings(json) }
        let app = installedApp ?? userApps + "/" + Program.name + ".app"
        Processes.stop(exe(app))
        for path in [app, agent, Program.dir] where fm.fileExists(atPath: path) { try fm.removeItem(atPath: path) }
        say(L.t("removed"))
    }

    // Claude-Einstellungen

    private static func readSettings() throws -> JSON {
        guard FileManager.default.fileExists(atPath: settings) else { return .object([]) }
        let data = try Data(contentsOf: URL(fileURLWithPath: settings))
        if String(decoding: data, as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines).isEmpty { return .object([]) }
        guard let j = try? JSON(data), j.object != nil, j["hooks"] == nil || j["hooks"]?.object != nil else {
            throw Problem(L.t("badSettings") + "\n" + settings)
        }
        return j
    }

    private static func writeSettings(_ json: JSON) throws {
        let data = Data((json.text(pretty: true) + "\n").utf8), fm = FileManager.default
        var mode: mode_t = 0o600
        if let old = fm.contents(atPath: settings) {
            if old == data { return }
            var s = stat()
            if stat(settings, &s) == 0 { mode = s.st_mode & 0o777 }
            let f = DateFormatter()
            f.locale = Locale(identifier: "en_US_POSIX")
            f.dateFormat = "yyyyMMdd-HHmmss"
            try writeFile(settings + ".claude-rand-" + f.string(from: Date()) + ".bak", old, mode: mode)
        } else {
            try fm.createDirectory(atPath: (settings as NSString).deletingLastPathComponent, withIntermediateDirectories: true)
        }
        try writeFile(settings, data, mode: mode)
    }

    private static func addHooks(_ json: inout JSON, _ exe: String) {
        let path = "'" + exe.replacingOccurrences(of: "'", with: "'\\''") + "'"
        // Landet die App im Papierkorb, statt ueber das Menue entfernt zu werden, soll Claude keine Fehler melden
        let command = "test ! -x " + path + " || " + path + " hook"
        let entry = JSON.object([("hooks", .array([.object([
            ("type", .string("command")), ("command", .string(command)), ("timeout", .number("5"))])]))])
        var hooks = json["hooks"] ?? .object([])
        for e in events { hooks[e] = .array((hooks[e]?.array ?? []) + [entry]) }
        json["hooks"] = hooks
    }

    /// Entfernt nur Hooks, die Border Info aufrufen.
    /// keepEmpty erhaelt die Reihenfolge, wenn sie gleich wieder eingetragen werden
    @discardableResult
    private static func removeHooks(_ json: inout JSON, keepEmpty: Bool) -> Bool {
        guard var hooks = json["hooks"] else { return false }
        var changed = false
        for (event, value) in hooks.object ?? [] {
            guard let groups = value.array else { continue }
            var keep: [JSON] = [], hit = false
            for var g in groups {
                guard let inner = g["hooks"]?.array else { keep.append(g); continue }
                let rest = inner.filter { !isOurs($0) }
                if rest.count == inner.count { keep.append(g); continue }
                hit = true
                if rest.isEmpty { continue }
                g["hooks"] = .array(rest)
                keep.append(g)
            }
            if !hit { continue }
            changed = true
            hooks[event] = keep.isEmpty && !keepEmpty ? nil : .array(keep)
        }
        if changed { json["hooks"] = hooks.object!.isEmpty ? nil : hooks }
        return changed
    }

    private static func isOurs(_ hook: JSON) -> Bool {
        hook["command"]?.string?.hasSuffix("/Contents/MacOS/" + Program.binary + "' hook") == true
    }

    /// Autostart, sichtbar in den Systemeinstellungen unter Allgemein > Anmeldeobjekte
    /// Ob er an ist, bleibt bei einem Update erhalten
    private static func writeAgent(_ exe: String, on: Bool? = nil) throws {
        let p: [String: Any] = ["Label": Program.label, "ProgramArguments": [exe], "RunAtLoad": on ?? runAtLoad ?? true,
                                "ProcessType": "Interactive", "LimitLoadToSessionType": "Aqua",
                                "AssociatedBundleIdentifiers": Program.label]
        try FileManager.default.createDirectory(atPath: (agent as NSString).deletingLastPathComponent, withIntermediateDirectories: true)
        try writeFile(agent, PropertyListSerialization.data(fromPropertyList: p, format: .xml, options: 0), mode: 0o644)
    }

    /// blocked: vom Nutzer in den Systemeinstellungen ausgeschaltet
    enum Autostart { case on, off, blocked }

    /// nil: keine Autostart-Datei
    private static var runAtLoad: Bool? { NSDictionary(contentsOfFile: agent)?["RunAtLoad"] as? Bool }

    static var autostart: Autostart {
        guard runAtLoad == true else { return .off }
        if #available(macOS 13, *), !Program.test,
           SMAppService.statusForLegacyPlist(at: URL(fileURLWithPath: agent)) == .requiresApproval { return .blocked }
        return .on
    }

    /// Die Datei bleibt auch ausgeschaltet liegen: An ihr erkennt das Setup die installierte App
    static func setAutostart(_ on: Bool) throws {
        try writeAgent(exe(installedApp ?? real(Bundle.main.bundlePath)), on: on)
    }

    @MainActor static func confirm(_ text: String, _ yes: String) -> Bool {
        let a = NSAlert()
        a.messageText = Program.name
        a.informativeText = text
        a.addButton(withTitle: yes)
        a.addButton(withTitle: L.t("cancel"))
        NSApplication.shared.activate(ignoringOtherApps: true)
        return a.runModal() == .alertFirstButtonReturn
    }

    @MainActor static func say(_ text: String, bad: Bool = false) {
        if Program.quiet {
            (bad ? FileHandle.standardError : FileHandle.standardOutput).write(Data((text + "\n").utf8))
            return
        }
        let a = NSAlert()
        a.alertStyle = bad ? .warning : .informational
        a.messageText = Program.name
        a.informativeText = text
        NSApplication.shared.activate(ignoringOtherApps: true)
        a.runModal()
    }
}
