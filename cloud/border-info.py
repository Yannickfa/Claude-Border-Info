#!/usr/bin/env python3
"""Claude Border Info in der Cloud: meldet den Status einer Cloud-Sitzung an den PC.

  border-info.py install <datenbank> <kanal>   traegt die Status-Hooks in ~/.claude/settings.json ein.
                                               Jeder weitere Aufruf ergaenzt ein Ziel (Konto oder Geraet)
  border-info.py hook                          wird von Claude Code aufgerufen, liest ein Ereignis von stdin

Der Status liegt in der eigenen Firebase-Datenbank des Nutzers (Regeln: firebase-rules.json).
Gesendet werden nur der Status und eine gehashte Sitzungskennung, keine Chat-Inhalte.
"""
import fcntl
import hashlib
import json
import os
import re
import shutil
import sys
import threading
import time
import urllib.request

CLAUDE = os.path.join(os.path.expanduser("~"), ".claude")
HOME = os.path.join(CLAUDE, "border-info")
SCRIPT = os.path.join(HOME, "border-info.py")
CONFIG = os.path.join(HOME, "config.json")
HOST = r"[a-z0-9-]+\.(firebaseio\.com|[a-z0-9-]+\.firebasedatabase\.app)"
REPEAT = 600      # laufende Aufgabe hoechstens so oft erneut melden (Sekunden)
RETRY = 30        # nach einem Fehler nicht jeden Befehl aufhalten (Sekunden)
TIMEOUT = 3
# Dieselben Ereignisse wie Setup.Events in ClaudeRand.cs
EVENTS = [
    "UserPromptSubmit", "PreToolUse", "PermissionRequest", "PermissionDenied", "PostToolUse",
    "PostToolUseFailure", "PostToolBatch", "SubagentStop", "Elicitation", "ElicitationResult",
    "Stop", "StopFailure", "Interrupt", "SessionEnd",
]
QUESTIONS = ("AskUserQuestion", "ExitPlanMode")


def apply(state, e):
    """Wie Hook.Apply in ClaudeRand.cs. False, wenn das Ereignis nichts aendert."""
    pending = state["pending"]
    agent = str(e.get("agent_id") or "") + "|"
    tool = str(e.get("tool_name") or "")
    mcp = agent + "mcp:" + str(e.get("mcp_server_name") or "")
    # Bei Fragen aendert die Antwort die Eingabe, deshalb dort ohne Hash
    key = agent + tool
    if tool not in QUESTIONS:
        data = json.dumps(e.get("tool_input"), sort_keys=True)
        key += "|" + hashlib.sha256(data.encode()).hexdigest()[:16]

    def add(k):
        if k not in pending:
            pending.append(k)

    def remove(k):
        if k in pending:
            pending.remove(k)

    event = e.get("hook_event_name")
    if event == "UserPromptSubmit":
        state["status"] = "work"
        pending.clear()
    elif event == "PreToolUse":
        state["status"] = "work"
        if tool in QUESTIONS:
            add(key)
    elif event == "PermissionRequest":
        state["status"] = "work"
        add(key)
    elif event in ("PostToolUse", "PostToolUseFailure", "PermissionDenied"):
        state["status"] = "work"
        remove(key)
    elif event in ("PostToolBatch", "SubagentStop"):
        if event == "PostToolBatch":
            state["status"] = "work"
        pending[:] = [p for p in pending if not p.startswith(agent)]
    elif event == "Elicitation":
        state["status"] = "work"
        add(mcp)
    elif event == "ElicitationResult":
        state["status"] = "work"
        remove(mcp)
    elif event == "Stop":
        state["status"] = "done"
        pending.clear()
    elif event == "StopFailure":
        state["status"] = "error"
        pending.clear()
    elif event == "Interrupt":
        # Nur ein Abbruch, der nicht vom Nutzer kommt, ist ein Fehler
        state["status"] = "idle" if e.get("source") in (None, "", "user") else "error"
        pending.clear()
    elif event == "SessionEnd":
        # Gruen und Rot sollen das Ende einer ruhenden Sitzung ueberleben
        if state["status"] in ("done", "error") and not pending and e.get("reason") != "clear":
            return True  # unveraendert, aber eine verlorene Meldung wird nachgeholt
        state["status"] = "idle"
        pending.clear()
    else:
        return False
    return True


def targets():
    """Alle Ziele aus config.json. Bis 1.2.4 stand dort nur eines, ohne Liste."""
    try:
        with open(CONFIG) as f:
            config = json.load(f)
        found = config["targets"] if "targets" in config else [config]
        return [{"host": t["host"], "channel": t["channel"]} for t in found]
    except (OSError, ValueError, KeyError, TypeError):
        return []


def due(sent, status, now):
    """Nur Wechsel melden, damit Claude nicht bei jedem Befehl auf das Netz wartet."""
    if status == sent["status"]:
        return status == "work" and now - sent["sent_at"] >= REPEAT and now - sent["failed_at"] >= RETRY
    return status != "work" or now - sent["failed_at"] >= RETRY


def send(target, session, status):
    # BORDER_INFO_SERVER: nur zum Testen gegen den Firebase-Emulator
    server = os.environ.get("BORDER_INFO_SERVER") or "https://" + target["host"]
    url = "%s/%s/%s.json?print=silent" % (server, target["channel"], session)
    body = None if status == "idle" else json.dumps({"s": status, "t": {".sv": "timestamp"}}).encode()
    request = urllib.request.Request(url, data=body, method="PUT" if body else "DELETE",
                                     headers={"User-Agent": "ClaudeRand"})
    with urllib.request.urlopen(request, timeout=TIMEOUT) as reply:
        reply.read()


def report(target, sent, session, status, now):
    for _ in range(2):
        try:
            send(target, session, status)
            sent.update(status=status, sent_at=now, failed_at=0)
            break
        except Exception:
            if time.time() - now > 1:
                break  # Claude nicht laenger aufhalten


def hook():
    e = json.load(sys.stdin)
    if not e.get("session_id"):
        return
    session = hashlib.sha256(str(e["session_id"]).encode()).hexdigest()[:16]
    # Parallele Hooks nacheinander abarbeiten
    with open(os.path.join(HOME, session + ".json"), "a+") as f:
        fcntl.flock(f, fcntl.LOCK_EX)
        f.seek(0)
        state = {"status": "idle", "pending": [], "sent": {}}
        try:
            state.update(json.loads(f.read()))
        except ValueError:
            pass  # neue Sitzung
        if not isinstance(state["sent"], dict):
            state["sent"] = {}  # Sitzung lief schon mit der Fassung bis 1.2.4
        if not apply(state, e):
            return

        def save():
            f.seek(0)
            f.truncate()
            f.write(json.dumps(state))
            f.flush()

        save()  # vor dem Senden: der Status stimmt auch, wenn Claude den Hook abbricht
        status = "wait" if state["pending"] else state["status"]
        now = time.time()
        # Je Ziel merken, was es zuletzt bekam: faellt eines aus, bekommen die anderen ihre Meldung trotzdem
        threads = []
        for target in targets():
            sent = state["sent"].setdefault(target["host"] + "/" + target["channel"],
                                            {"status": "idle", "sent_at": 0, "failed_at": 0})
            if due(sent, status, now):
                sent["failed_at"] = now
                threads.append(threading.Thread(target=report, args=(target, sent, session, status, now)))
        for t in threads:
            t.start()
        for t in threads:
            t.join()
        if threads:
            save()


def is_ours(h):
    return isinstance(h, dict) and SCRIPT in str(h.get("command", ""))


def install(host, channel):
    if not re.fullmatch(HOST, host):
        raise SystemExit("Claude Border Info: ungueltige Datenbank")
    if not re.fullmatch(r"border-info-[0-9a-f]{32}", channel):
        raise SystemExit("Claude Border Info: ungueltiger Kanal")
    settings = os.path.join(CLAUDE, "settings.json")
    data = {}
    if os.path.exists(settings):
        with open(settings, encoding="utf-8") as f:
            data = json.load(f)  # unlesbar: abbrechen, bevor etwas veraendert wird
    hooks = data.setdefault("hooks", {})
    for event in EVENTS:
        groups = []
        for group in hooks.get(event, []):
            rest = [h for h in group.get("hooks", []) if not is_ours(h)]
            if rest or not group.get("hooks"):
                groups.append(dict(group, hooks=rest))
        command = 'python3 "%s" hook' % SCRIPT
        groups.append({"hooks": [{"type": "command", "command": command, "timeout": 5}]})
        hooks[event] = groups

    os.makedirs(HOME, exist_ok=True)
    if os.path.realpath(__file__) != os.path.realpath(SCRIPT):
        shutil.copyfile(__file__, SCRIPT)
    # Ergaenzen statt ersetzen: jede Zeile im Setup-Skript ist ein eigenes Konto oder Geraet
    target = {"host": host, "channel": channel}
    found = [t for t in targets() if t != target] + [target]
    with open(CONFIG, "w") as f:
        json.dump({"targets": found}, f)
    os.chmod(CONFIG, 0o600)
    with open(settings + ".tmp", "w", encoding="utf-8") as f:
        json.dump(data, f, indent=2, ensure_ascii=False)
    os.replace(settings + ".tmp", settings)
    print("Claude Border Info: Hooks eingetragen, Ziele: %d" % len(found))


if __name__ == "__main__":
    if len(sys.argv) == 4 and sys.argv[1] == "install":
        install(sys.argv[2], sys.argv[3])
    elif sys.argv[1:] == ["hook"]:
        # Ein Fehler hier darf Claude nie stoeren: immer 0, nie eine Ausgabe
        try:
            hook()
        except Exception:
            pass
    else:
        raise SystemExit(__doc__)
