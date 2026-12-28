#!/usr/bin/env python3
"""Nur fuer GitHub Actions: prueft die gebaute Mac-App auf dem Wegwerf-Rechner. Bilder landen in bilder-mac."""
import hashlib, http.server, json, os, plistlib, re, shutil, subprocess, sys, threading, time

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
TMP = os.path.realpath(os.environ.get("RUNNER_TEMP", "/tmp")) + "/border-test"
SHOTS = ROOT + "/bilder-mac"
APP = "Claude Border Info.app"
DIST = ROOT + "/dist/" + APP
EXE = "/Contents/MacOS/ClaudeBorderInfo"
EVENTS = 14
shutil.rmtree(TMP, ignore_errors=True)
os.makedirs(TMP)
os.makedirs(SHOTS, exist_ok=True)


failed = []


def check(ok, what):
    """Laeuft nach einem Fehler weiter, damit ein Durchgang alle Fehler zeigt"""
    if ok:
        print("OK ", what, flush=True)
    else:
        failed.append(what)
        print("Fehlgeschlagen:", what, flush=True)
        shot("fehler-%d" % len(failed))


def run(*args, stdin=None):
    try:
        r = subprocess.run(args, input=stdin, capture_output=True, text=True, timeout=120)
    except subprocess.TimeoutExpired:
        return -1, "", "Zeit abgelaufen: " + args[0]
    return r.returncode, r.stdout, r.stderr


def helper(*args):
    code, out, err = run(TMP + "/helper", *map(str, args))
    if code:
        sys.exit("helper %s: %s" % (args, err))
    return out.strip()


def shot(name):
    path = "%s/%s.png" % (SHOTS, name)
    print("INFO Bild", name, run("screencapture", "-x", path)[::2])
    return path


def wait(what, test, seconds=15):
    end = time.time() + seconds
    while time.time() < end:
        if test():
            return check(True, what)
        time.sleep(0.25)
    check(False, what)


def read(path):
    with open(path, encoding="utf-8") as f:
        return f.read()


def write(path, text):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8") as f:
        f.write(text)


def pids(exe):
    return run("pgrep", "-f", exe)[1].split()


def stop(exe):
    run("pkill", "-f", exe)
    wait("beendet", lambda: not pids(exe))


run("swiftc", "-swift-version", "5", HERE + "/mac-helper.swift", "-o", TMP + "/helper")
print("INFO Bildschirme:", helper("screens"))

# ---- Aufbau
archs = run("lipo", "-archs", DIST + EXE)[1].split()
check(sorted(archs) == ["arm64", "x86_64"], "beide Architekturen")
check(run("codesign", "--verify", "--deep", "--strict", DIST)[0] == 0, "Signatur")
version = re.search(r'InformationalVersion\("(.*?)"', read(ROOT + "/ClaudeRand.cs"))[1]
with open(DIST + "/Contents/Info.plist", "rb") as f:
    check(plistlib.load(f)["CFBundleShortVersionString"] == version, "Version " + version)

# ---- Installieren in einen Testordner, mit Leerzeichen und Anfuehrungszeichen im Pfad
home = TMP + "/Test 'Nutzer'"
settings, state = home + "/.claude/settings.json", home + "/.claude-rand/state"
installed = home + "/Applications/" + APP
T = ["--test", home, "--quiet"]
write(settings, '{ "zeta": 1.50, "hooks": {')
code, _, err = run(DIST + EXE, "--install", *T)
check(code == 1 and "JSON" in err or "json" in err, "kaputtes JSON: Abbruch mit Meldung")
check(read(settings) == '{ "zeta": 1.50, "hooks": {' and not os.path.exists(installed), "kaputtes JSON bleibt unberuehrt")

foreign = {"zeta": 1, "text": "Grüße 😀 \\ \" \n", "hooks": {"Stop": [{"matcher": "x", "hooks": [{"type": "command", "command": "echo fremd"}]}],
           "Eigenes": []}, "alpha": [], "leer": {}, "an": True, "nichts": None}
original = json.dumps(foreign, ensure_ascii=False, indent=2) + "\n"
write(settings, original)
os.chmod(settings, 0o640)
code, out, err = run(DIST + EXE, "--install", *T)
print(out, err)
check(code == 0 and os.path.exists(installed + EXE), "Installation")
s = json.loads(read(settings))
check(list(s) == list(foreign) and s["text"] == foreign["text"], "Reihenfolge und Inhalte bleiben")
check(s["hooks"]["Stop"][0] == foreign["hooks"]["Stop"][0] and len(s["hooks"]) == EVENTS + 1, "fremder Hook bleibt, eigene dazu")
backups = [f for f in os.listdir(home + "/.claude") if f.endswith(".bak")]
check(len(backups) == 1 and read(home + "/.claude/" + backups[0]) == original, "Sicherungskopie")
check(os.stat(settings).st_mode & 0o777 == 0o640, "Dateirechte bleiben")
before = read(settings)
check(run(DIST + EXE, "--install", *T)[0] == 0 and read(settings) == before, "zweimal installieren aendert nichts")
check(run("plutil", "-lint", home + "/Library/LaunchAgents/io.github.yannickfa.claude-border-info.plist")[0] == 0, "Autostart-Datei")

# ---- Auswahl der Bildschirme, mit drei gedachten (dieselben Faelle wie in test-windows.ps1)
for stored, clicked, expected in [("", "D2", "D1,D3"), ("D1,D3", "D1", "D3"), ("D3", "D3", "D3"), ("D3", "D1", "D1,D3"), ("D1,D3", "D2", ""),
                                  ("D3", "", ""), ("D9", "D1", "D9,D2,D3"), ("D2,D9", "D1", "D9,D1,D2")]:
    r = run(DIST + EXE, "--screens", stored, "D1,D2,D3", clicked, *T)
    check(r[:2] == (0, expected + "\n"), "Auswahl '%s', Klick auf '%s': %r" % (stored, clicked, r))

# ---- Hooks, genau so aufgerufen wie von Claude Code
stop(installed + EXE)  # der laufende Rand wuerde ohne Claude den Status loeschen
command = s["hooks"]["Stop"][-1]["hooks"][0]["command"]


def hook(event, session="s1", **more):
    # Die Testangabe fehlt im eingetragenen Befehl
    r = run("/bin/sh", "-c", command + " --test \"$T\"", stdin=json.dumps(dict(more, session_id=session, hook_event_name=event)))
    if r != (0, "", ""):
        sys.exit("Hook nicht still: %r" % (r,))


def status(session="s1"):
    try:
        j = json.loads(read("%s/%s.json" % (state, session)))
    except FileNotFoundError:
        return None
    return "wait" if j["pending"] else j["status"]


os.environ["T"] = home
bash = dict(tool_name="Bash", tool_input={"command": "ls", "n": {"b": 1, "a": [1.5, None]}})
same = dict(tool_name="Bash", tool_input={"n": {"a": [1.5, None], "b": 1}, "command": "ls"})
ask = dict(tool_name="AskUserQuestion", tool_input={"q": "?"})
steps = [("UserPromptSubmit", {}, "work"), ("PreToolUse", bash, "work"), ("PermissionRequest", bash, "wait"),
         ("PostToolUse", same, "work"), ("PreToolUse", ask, "wait"),
         ("PostToolUse", dict(ask, tool_input={"q": "?", "a": "ja"}), "work"),
         ("PermissionRequest", bash, "wait"), ("PostToolBatch", {}, "work"),
         ("PermissionRequest", dict(bash, agent_id="a1"), "wait"), ("PostToolBatch", {}, "wait"),
         ("SubagentStop", {"agent_id": "a1"}, "work"),
         ("PermissionRequest", bash, "wait"), ("PermissionDenied", bash, "work"),
         ("Elicitation", {"mcp_server_name": "m"}, "wait"), ("ElicitationResult", {"mcp_server_name": "m"}, "work"),
         ("PostToolUseFailure", bash, "work"), ("Unbekannt", {}, "work"),
         ("Stop", {}, "done"), ("SessionEnd", {"reason": "other"}, "done"), ("StopFailure", {}, "error"),
         ("Interrupt", {"source": "user"}, "idle"), ("Interrupt", {"source": "system"}, "error"),
         ("SessionEnd", {"reason": "clear"}, None)]
for event, more, expected in steps:
    hook(event, **more)
    if status() != expected:
        check(False, "%s: %s statt %s" % (event, status(), expected))
check(True, "alle Hook-Ereignisse")
hook("Stop", "alt")
hook("UserPromptSubmit", "neu")
check(status("alt") is None and status("neu") == "work", "neue Aufgabe loescht altes Gruen")
threads = [threading.Thread(target=hook, args=("PermissionRequest", "p"), kwargs=dict(tool_name="T%d" % i, tool_input={})) for i in range(12)]
[t.start() for t in threads]
[t.join() for t in threads]
check(len(json.loads(read(state + "/p.json"))["pending"]) == 12, "gleichzeitige Hooks verlieren nichts")
begin = time.time()
hook("PreToolUse", "p", tool_name="Write", tool_input={"content": "äß\n" * 700000})
print("INFO Hook mit 3 MB: %.2f s" % (time.time() - begin))
check(run("/bin/sh", "-c", command, stdin="kein json") == (0, "", ""), "kaputte Eingabe bleibt still")

# ---- Updates und Cloud gegen einen lokalen Server
releases, files, cloud, deleted = [], {}, {"events": [], "connects": 0}, []
CHANNEL = "border-info-" + "0123456789abcdef" * 2


class Server(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a):
        pass

    def do_DELETE(self):
        deleted.append(self.path)
        self.send_response(204)
        self.end_headers()

    def do_GET(self):
        if self.path == "/%s.json" % CHANNEL:
            cloud["connects"] += 1
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.end_headers()
            sent = 0
            try:
                while not cloud.get("drop"):
                    while sent < len(cloud["events"]):
                        self.wfile.write(("event: put\ndata: %s\n\n" % json.dumps(cloud["events"][sent])).encode())
                        self.wfile.flush()
                        sent += 1
                    time.sleep(0.1)
            except OSError:
                pass
            return
        body = json.dumps(releases).encode() if self.path.startswith("/repos/") else files.get(self.path)
        self.send_response(200 if body else 404)
        self.send_header("Content-Length", str(len(body or b"")))
        self.end_headers()
        self.wfile.write(body or b"")


server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Server)
server.daemon_threads = True
threading.Thread(target=server.serve_forever, daemon=True).start()
URL = "http://127.0.0.1:%d" % server.server_port
T += ["--server", URL]


def build(v, broken=False):
    """Version fuer den Test. Nur sie darf ohne https auf den lokalen Server"""
    out = TMP + "/v" + v
    app = out + "/" + APP
    shutil.copytree(DIST, app, symlinks=True)
    with open(app + "/Contents/Info.plist", "rb") as f:
        p = plistlib.load(f)
    p.update(CFBundleShortVersionString=v, NSAppTransportSecurity={"NSAllowsArbitraryLoads": True})
    with open(app + "/Contents/Info.plist", "wb") as f:
        plistlib.dump(p, f)
    if broken:
        shutil.copyfile("/usr/bin/false", app + EXE)
    subprocess.run(["codesign", "--force", "--sign", "-", app], check=True)
    subprocess.run(["ditto", "-c", "-k", "--keepParent", app, out + "/app.zip"], check=True)
    with open(out + "/app.zip", "rb") as f:
        return app, f.read()


def release(v, data, digest=None, pre=False, name="ClaudeBorderInfo-mac.zip"):
    path = "/Yannickfa/Claude-Border-Info/releases/download/v%s/%s" % (v, name)
    files[path] = data
    return {"tag_name": "v" + v, "draft": False, "prerelease": pre, "assets": [
        {"name": name, "browser_download_url": URL + path, "digest": "sha256:" + (digest or hashlib.sha256(data).hexdigest())}]}


def current():
    with open(installed + "/Contents/Info.plist", "rb") as f:
        return plistlib.load(f)["CFBundleShortVersionString"]


old, _ = build("1.3.9")
_, new = build("1.10.0")
_, bad = build("1.11.0", broken=True)
code, out, err = run(old + EXE, "--install", *T)
check(code == 0 and current() == "1.3.9", "aeltere Version installiert " + err)


def update():
    r = run(installed + EXE, "--update", *T)
    print("INFO Update:", r)
    return r


releases[:] = [release("1.3.8", new), release("2.0.0-beta.1", new, pre=True), release("1.12.0", b"x", name="BorderInfo.exe")]
code, out, _ = update()
check(code == 0 and current() == "1.3.9", "aeltere, Beta- und reine Windows-Versionen werden nicht angeboten")
releases[:] = [release("1.10.0", new, digest="0" * 64)]
check(update()[0] == 1 and current() == "1.3.9", "falsche Pruefsumme wird abgelehnt")
releases[:] = [release("1.11.0", bad)]
check(update()[0] == 1 and current() == "1.3.9" and pids(installed + EXE), "neue Version startet nicht: alte kommt zurueck und laeuft")
releases[:] = [release("1.3.9", new), release("1.10.0", new)]
check(update()[0] == 0 and current() == "1.10.0" and pids(installed + EXE), "Update auf 1.10.0, der Rand laeuft")
check(not os.path.exists(home + "/.claude-rand/update"), "Reste aufgeraeumt")
check(len(pids(installed + EXE)) == 1, "laeuft genau einmal")

# ---- Echte Claude-App: Kennung und Pfad pruefen statt annehmen
code, out, err = run("mdls", "-name", "kMDItemCFBundleIdentifier", "/Applications/Claude.app")
claude = os.path.exists("/Applications/Claude.app")
if claude:
    with open("/Applications/Claude.app/Contents/Info.plist", "rb") as f:
        p = plistlib.load(f)
    print("INFO Claude", p["CFBundleShortVersionString"])
    check(p["CFBundleIdentifier"] == "com.anthropic.claudefordesktop", "Kennung der Claude-App")
    # Sonst wartet macOS auf eine Bestaetigung, und Claude gilt schon als gestartet, ist aber nicht zu sehen
    run("xattr", "-dr", "com.apple.quarantine", "/Applications/Claude.app")
    run("open", "-a", "/Applications/Claude.app")
    wait("Claude zeigt ein Fenster", lambda: any(int(l.split()[4]) > 200 for l in helper("windows", "Claude").splitlines()), 60)
    time.sleep(3)
    claude = bool(run("pgrep", "-x", "Claude")[1])
print("INFO Claude laeuft:", claude)
shot("0-start")

COLORS = {"orange": (255, 106, 0), "yellow": (255, 230, 0), "green": (0, 200, 83), "red": (255, 0, 30)}


def border():
    """Farbe des Rands auf dem Bild, None ohne Fenster"""
    if not [w for w in windows() if w[0] >= 1000]:
        return None
    path = TMP + "/rand.png"
    run("screencapture", "-x", path)
    px = [int(v) for v in helper("pixel", path, 0, 0.5).split()]
    return min(COLORS, key=lambda c: sum((a - b) ** 2 for a, b in zip(px, COLORS[c])))


def windows():
    return [tuple(map(int, l.split())) for l in helper("windows", "Claude Border Info").splitlines()]


if claude:
    wait("kein Rand ohne Aufgabe", lambda: border() is None)
    for event, more, color in [("UserPromptSubmit", {}, "orange"), ("PermissionRequest", bash, "yellow"),
                               ("Stop", {}, "green"), ("StopFailure", {}, "red")]:
        hook(event, "rand", **more)
        wait("Rand " + color, lambda: border() == color)
        shot("1-" + color)
    hook("SessionEnd", "rand", reason="clear")
    wait("Rand verschwindet", lambda: border() is None)

    # Kamera-Aussparung: vorgetaeuscht (200 x 32 Punkte in der Mitte), diese Rechner haben keine
    stop(installed + EXE)
    subprocess.Popen([installed + EXE] + T + ["--notch"])
    hook("Stop", "rand")
    wait("Rand mit Kamera", lambda: border() == "green")
    path = shot("1-kamera")
    width, height = [float(v) for v in re.findall(r"[\d.]+", helper("screens"))[3:5]]
    mid, r = width / 2, width * 0.012

    def full(x, y):
        """Volle Farbe an diesem Punkt? Gezaehlt von links oben"""
        px = [int(v) for v in helper("pixel", path, x / width, y / height).split()]
        print("INFO Punkt", x, y, px)
        return sum((a - b) ** 2 for a, b in zip(px, COLORS["green"])) < 60 ** 2

    edge = r * (1 - 0.5 ** 0.5)  # hier schneidet die Diagonale die Rundung
    for what, x, y in [("links der Kamera", mid - 100.5, 16.5), ("rechts der Kamera", mid + 100.5, 16.5), ("unter der Kamera", mid, 32.5),
                       ("Ecke links", edge + 0.5, edge + 0.5), ("Ecke rechts", width - edge - 0.5, edge + 0.5)]:
        check(full(x, y), "Rand " + what)
    for what, x, y in [("neben der Kamera", mid - 120, 20), ("unter der Kamera", mid, 52), ("in der Ecke", edge + 15, edge + 15)]:
        check(not full(x, y), "frei weiter innen " + what)
    hook("SessionEnd", "rand", reason="clear")
    wait("Rand mit Kamera verschwindet", lambda: border() is None)

    # Cloud
    stop(installed + EXE)
    now = int(time.time() * 1000)
    a, b, c = "a" * 16, "b" * 16, "c" * 16
    cloud["events"] = [{"path": "/", "data": {a: {"s": "work", "t": now}, b: {"s": "done", "t": now - 90 * 3600000},
                                             c: {"s": "wait", "t": now - 13 * 3600000}, "kaputt": {"s": "wait", "t": now}}}]
    write(home + "/.claude-rand/settings.json", json.dumps({"cloudOn": True, "cloud": CHANNEL, "cloudHost": "test.firebaseio.com"}))
    subprocess.Popen([installed + EXE] + T)
    wait("Cloud: arbeitet", lambda: border() == "orange")
    wait("Cloud: alter Eintrag geloescht", lambda: any(b in d for d in deleted))
    check(not any(c in d or a in d for d in deleted), "Cloud: andere Eintraege bleiben")
    cloud["events"].append({"path": "/" + a, "data": {"s": "wait", "t": int(time.time() * 1000)}})
    wait("Cloud: wartet", lambda: border() == "yellow")
    cloud["events"].append({"path": "/" + a, "data": {"s": "done", "t": int(time.time() * 1000)}})
    wait("Cloud: fertig", lambda: border() == "green")
    cloud["events"].append({"path": "/" + a, "data": None})
    wait("Cloud: Sitzung weg", lambda: border() is None)
    n = cloud["connects"]
    cloud["events"] = [{"path": "/", "data": {a: {"s": "work", "t": int(time.time() * 1000)}}}]
    cloud["drop"] = True
    time.sleep(1)
    cloud["drop"] = False
    wait("Cloud: verbindet sich neu", lambda: cloud["connects"] > n and border() == "orange", 30)

stop(installed + EXE)
check(run(DIST + EXE, "--uninstall", *T)[0] == 0, "Entfernen")
check(read(settings) == original, "Claude-Einstellungen wieder wie vorher")
check(not any(os.path.exists(home + p) for p in ["/Applications/" + APP, "/.claude-rand"]) and not os.listdir(home + "/Library/LaunchAgents"),
      "nichts bleibt zurueck")
check(run("/bin/sh", "-c", command, stdin="{}") == (0, "", ""), "Hook ohne App bleibt still")

# ---- Echte Installation: entpackte Datei mit Quarantaene-Markierung, Menue wie ein Nutzer bedienen
subprocess.run(["ditto", "-x", "-k", ROOT + "/dist/ClaudeBorderInfo-mac.zip", TMP + "/geladen"], check=True)
loaded = TMP + "/geladen/" + APP
run("xattr", "-w", "com.apple.quarantine", "0083;00000000;Safari;", loaded)
real = os.path.expanduser("~")
installed, config = real + "/Applications/" + APP, real + "/.claude-rand/settings.json"
code, out, err = run(loaded + EXE, "--install", "--quiet")
check(code == 0, "echte Installation " + out + err)
wait("laeuft", lambda: len(pids(installed + EXE)) == 1)
check("quarantine" not in run("xattr", "-r", installed)[1], "installierte Kopie ohne Quarantaene-Markierung")
stop(installed + EXE)
write(config, '{"language":"de"}')
run("open", installed)
wait("startet mit Doppelklick", lambda: len(pids(installed + EXE)) == 1)
time.sleep(2)


def menu():
    return next((w for w in windows() if w[3] == 370), None)


def click(x, y):
    m = menu()
    if not m:
        return check(False, "Menue ist fuer den Klick offen")
    helper("click", m[1] + x, m[2] + y)
    time.sleep(0.7)


def conf():
    return json.loads(read(config))


run(installed + EXE)
wait("zweiter Start oeffnet das Menue", menu)
time.sleep(0.5)
shot("2-menue")
helper("key", 8, "ctrl", "alt")
wait("Tastenkombination schliesst das Menue", lambda: not menu())
helper("key", 8, "ctrl", "alt")
wait("Tastenkombination oeffnet das Menue", menu)
click(284, 218)
shot("3-einstellungen")
check(menu() and menu()[4] == 456, "Einstellungen offen")


def autostart():
    with open(real + "/Library/LaunchAgents/io.github.yannickfa.claude-border-info.plist", "rb") as f:
        return plistlib.load(f)["RunAtLoad"]


check(autostart() is True, "Autostart ist nach der Installation an")
click(262, 208)
shot("3b-autostart-aus")
check(autostart() is False, "Autostart ausgeschaltet")
check(run(loaded + EXE, "--install", "--quiet")[0] == 0 and autostart() is False, "Autostart bleibt beim Aktualisieren aus")
wait("laeuft nach dem Aktualisieren", lambda: len(pids(installed + EXE)) == 1)
time.sleep(2)
run(installed + EXE)
wait("Menue wieder offen", menu)
time.sleep(0.5)
click(284, 218)
shot("3c-autostart-aus")
click(262, 208)
shot("3d-autostart-an")
check(autostart() is True, "Autostart wieder eingeschaltet")
click(300, 168)
wait("Vorschau zeigt den Rand", lambda: border() == "orange", 3)
shot("4-vorschau")
check(menu(), "Menue bleibt dabei offen")
wait("Vorschau verschwindet", lambda: border() is None, 6)

before = len(windows())  # auch das Symbol in der Menueleiste kann ein Fenster sein
click(175, 168)  # Liste der Bildschirme: Der Rechner hat nur einen, sein Haken bleibt
shot("4b-bildschirme")
helper("key", 125)
helper("key", 125)
helper("key", 36)
time.sleep(0.7)
shot("4c-letzter-haken")
check(conf().get("screen") == "", "der letzte Haken bleibt")
print("INFO Fenster:", before, windows())
check(len(windows()) > before, "die Liste geht nach dem Klick wieder auf")
helper("key", 53)
time.sleep(0.7)
print("INFO Fenster:", windows())
check(menu() and menu()[4] == 456 and len(windows()) == before, "Esc schliesst nur die Liste")

click(262, 128)  # neue Tastenkombination aufnehmen
shot("5-tasten")
helper("key", 1, "alt")       # nur Option: abgelehnt
helper("key", 1, "ctrl", "shift")
wait("neue Tastenkombination gespeichert", lambda: conf().get("mods") == 6 and conf()["key"] == "S", 5)

link = "beispiel-default-rtdb.europe-west1.firebasedatabase.app"


def paste(text):
    subprocess.run(["pbcopy"], input=text, text=True, check=True)
    click(100, 314)
    helper("key", 0, "cmd")
    helper("key", 9, "cmd")
    time.sleep(0.4)
    click(302, 314)


paste("https://example.com")
shot("6-falscher-link")
check("example" not in read(config), "falscher Link wird nicht gespeichert")
paste("https://%s/%s" % (link, CHANNEL[:-3]))
check(not conf().get("cloudHost"), "unvollstaendiger Link wird abgelehnt")
paste("https://%s/" % link)
wait("Link gespeichert, Einfuegen mit Befehl+V geht", lambda: conf().get("cloudHost") == link, 3)
click(262, 248)
shot("7-auswahl")
helper("key", 125)
helper("key", 36)
wait("Cloud eingeschaltet", lambda: conf().get("cloudOn"), 5)
shot("8-cloud-an")
script = run("pbpaste")[1]
check(re.match(r"curl .*/v%s/cloud/border-info\.py .* install %s border-info-[0-9a-f]{32} \|\| true" % (re.escape(version), re.escape(link)), script),
      "Setup-Skript kopiert")
paste("https://neu.firebaseio.com/" + CHANNEL)
wait("Link eines anderen Computers uebernommen", lambda: conf()["cloud"] == CHANNEL and conf()["cloudHost"] == "neu.firebaseio.com", 3)
shot("9-anderer-computer")
paste("")
helper("key", 53)
wait("Esc fuehrt zurueck", lambda: menu() and menu()[4] == 250, 3)
run("osascript", "-e", 'tell application "System Events" to tell appearance preferences to set dark mode to true')
time.sleep(2)
if not menu():
    run(installed + EXE)
    wait("Menue offen", menu)
shot("10-dunkel")
click(284, 218)
shot("11-dunkel-einstellungen")
helper("click", 300, 500)
wait("Klick daneben schliesst", lambda: not menu())
for lang in ["en", "fr", "it", "es"]:
    stop(installed + EXE)
    write(config, json.dumps({"language": lang}))
    run("open", installed)
    time.sleep(2)
    run(installed + EXE)
    wait("Menue " + lang, menu)
    shot("12-menue-" + lang)
    click(284, 218)
    shot("13-einstellungen-" + lang)
check(run(loaded + EXE, "--uninstall", "--quiet")[0] == 0 and not os.path.exists(installed), "echtes Entfernen")

# Fragen des Setups: nur ansehen
for lang in ["de", "fr"]:
    write(config, json.dumps({"language": lang}))
    p = subprocess.Popen([loaded + EXE])
    time.sleep(3)
    shot("14-setup-" + lang)
    p.kill()
shutil.rmtree(real + "/.claude-rand", ignore_errors=True)
check(claude, "mit der echten Claude-App geprueft")
sys.exit("Fehlgeschlagen insgesamt: " + ", ".join(failed) if failed else print("Alles bestanden"))
