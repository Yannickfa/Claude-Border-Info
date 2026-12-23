#!/usr/bin/env python3
"""Prueft border-info.py mit einem eigenen Server und einem eigenen Benutzerordner, ohne Netz."""
import http.server
import json
import os
import subprocess
import sys
import tempfile
import threading

SCRIPT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "border-info.py")
HOST = "test-default-rtdb.europe-west1.firebasedatabase.app"
A, B = "border-info-" + "a" * 32, "border-info-" + "b" * 32
log, broken, lock = [], set(), threading.Lock()


class Server(http.server.BaseHTTPRequestHandler):
    def do_PUT(self):
        body = self.rfile.read(int(self.headers.get("Content-Length") or 0))
        channel = self.path.split("/")[1]
        with lock:
            bad = channel in broken
            if not bad:
                log.append((channel, json.loads(body)["s"] if body else "weg"))
        self.send_response(500 if bad else 204)
        self.end_headers()

    do_DELETE = do_PUT

    def log_message(self, *args):
        pass


def check(ok, name):
    print("OK " if ok else "FEHLER", name)
    if not ok:
        print("   ", log)
        sys.exit(1)


server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Server)
threading.Thread(target=server.serve_forever, daemon=True).start()


class Home:
    """Ein frischer Container"""
    def __init__(self):
        self.dir = tempfile.mkdtemp()
        self.env = dict(os.environ, HOME=self.dir, BORDER_INFO_SERVER="http://127.0.0.1:%d" % server.server_port,
                        no_proxy="127.0.0.1")
        self.data = os.path.join(self.dir, ".claude", "border-info")

    def install(self, channel, script=SCRIPT):
        subprocess.run([sys.executable, script, "install", HOST, channel], env=self.env, check=True, stdout=subprocess.DEVNULL)

    def channels(self):
        with open(os.path.join(self.data, "config.json")) as f:
            return [t["channel"] for t in json.load(f)["targets"]]

    def event(self, name, **more):
        """Liefert, was dabei beim Server ankam"""
        log.clear()
        e = dict(more, session_id="s1", hook_event_name=name)
        subprocess.run([sys.executable, os.path.join(self.data, "border-info.py"), "hook"],
                       env=self.env, input=json.dumps(e).encode(), check=True)
        return sorted(log)


h = Home()
h.install(A)
check(h.event("UserPromptSubmit") == [(A, "work")], "Eine Zeile: ein Ziel")

h = Home()
h.install(A)
h.install(B)
h.install(A)
check(sorted(h.channels()) == [A, B], "Zwei Zeilen, eine davon doppelt: zwei Ziele")
with open(os.path.join(h.dir, ".claude", "settings.json")) as f:
    check(all(len(g) == 1 for g in json.load(f)["hooks"].values()), "Hooks nur einmal eingetragen")
check(h.event("UserPromptSubmit") == [(A, "work"), (B, "work")], "Beide sehen: arbeitet")
check(h.event("PreToolUse", tool_name="Bash", tool_input={}) == [], "Unveraendert wird nichts gesendet")
check(h.event("PermissionRequest", tool_name="Bash", tool_input={}) == [(A, "wait"), (B, "wait")], "Beide sehen: wartet")
broken.add(A)
check(h.event("PostToolUse", tool_name="Bash", tool_input={}) == [(B, "work")], "A gestoert: B bekommt seine Meldung")
broken.clear()
check(h.event("Stop") == [(A, "done"), (B, "done")], "Beide sehen: fertig")
broken.add(A)
h.event("UserPromptSubmit")
check(h.event("Stop") == [(B, "done")], "A gestoert, zuletzt fertig")
h.event("StopFailure")
broken.clear()
check(h.event("StopFailure") == [(A, "error")], "Nur A wird nachgeholt")
check(h.event("SessionEnd", reason="clear") == [(A, "weg"), (B, "weg")], "Beide: Sitzung geloescht")

# So sieht der Container nach einer Zeile mit Version 1.2.4 oder aelter aus
h = Home()
os.makedirs(h.data)
with open(os.path.join(h.data, "config.json"), "w") as f:
    json.dump({"host": HOST, "channel": A}, f)
h.install(B)
check(h.channels() == [A, B], "Alte Zeile zuerst: beide Ziele")
check(h.event("UserPromptSubmit") == [(A, "work"), (B, "work")], "Alte Zeile zuerst: beide sehen die Sitzung")
