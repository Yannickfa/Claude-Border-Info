# Claude Border Info

**[Website und Download](https://yannickfa.github.io/Claude-Border-Info/)**

Zeigt am Rand deiner Bildschirme, was Claude Code gerade macht. Direkt am Rand ist die Farbe kräftig, nach innen wird sie durchsichtig. Auf MacBooks mit Kamera-Aussparung läuft der Rand um die Kamera herum und folgt oben den runden Ecken.

Es gibt Border Info für **Windows** und ab Version 1.3.0 für den **Mac**. Im Menü heißt das Programm kurz „Border Info“. Die Windows-Datei heißt `BorderInfo.exe` (bis Version 1.2.2 `ClaudeRand.exe`), der Ordner für die Daten auf beiden Systemen `.claude-rand`.

| Farbe | Bedeutung |
|---|---|
| Orange, pulsierend | Claude arbeitet |
| Gelb | Claude braucht eine Bestätigung, Erlaubnis oder Antwort |
| Grün | Aufgabe abgeschlossen |
| Rot | Fehler (z. B. API-Fehler, Limit erreicht, Absturz) oder Abbruch, der nicht von dir kommt |
| kein Rand | seit 45 Sekunden keine Aufgabe, von dir abgebrochen oder Claude geschlossen (Windows: Fenster zu, Mac: App beendet) |

Bei mehreren Sitzungen gilt: Gelb vor Rot vor Orange vor Grün.

Grün und Rot verschwinden, sobald 45 Sekunden lang keine Aufgabe läuft. Gelb bleibt, bis du geantwortet hast.

Schlägt nur ein einzelner Befehl fehl und Claude arbeitet weiter, bleibt der Rand orange.

## Installieren

### Windows

Voraussetzung: Windows 10 oder 11 und die Claude-Desktop-App.

1. `BorderInfo.exe` auf der [Website](https://yannickfa.github.io/Claude-Border-Info/) oder unter **Releases** herunterladen.
2. Doppelklick. Das Programm fragt, ob es installiert werden soll, und wählt **OK**.

Es gibt nur diese eine Datei. Sie kopiert sich beim Installieren nach `%USERPROFILE%\.claude-rand`, trägt die Status-Hooks ein und startet künftig mit Windows (Eintrag im Task-Manager unter **Autostart**). Administratorrechte sind nicht nötig.

Ohne Fenster: `BorderInfo.exe /install` bzw. `BorderInfo.exe /uninstall`, jeweils mit `/quiet`.

### Mac

Voraussetzung: macOS 12 oder neuer (Apple Silicon oder Intel) und die Claude-Desktop-App.

1. `ClaudeBorderInfo-mac.zip` auf der [Website](https://yannickfa.github.io/Claude-Border-Info/) oder unter **Releases** herunterladen und mit einem Doppelklick entpacken.
2. **Claude Border Info** öffnen. macOS meldet, dass es die App nicht prüfen kann. Die Meldung mit **Fertig** schließen, nicht in den Papierkorb legen.
3. **Systemeinstellungen > Datenschutz & Sicherheit** öffnen, nach unten scrollen und bei Claude Border Info **Dennoch öffnen** wählen. Das ist nur beim ersten Mal nötig.
4. Die Frage nach der Installation bestätigen. Danach kannst du den Download löschen.

macOS blockiert die App zuerst, weil sie nicht bei Apple angemeldet ist (das kostet 99 $ im Jahr). Gib sie nur frei, wenn du ihr vertraust. Du kannst sie auch [selbst bauen](#selbst-bauen).

Das Setup legt die App in den Ordner `Programme` deines Benutzers und nimmt dieser Kopie die Download-Markierung, damit macOS nicht noch einmal fragt. Es trägt die Status-Hooks ein und startet die App künftig bei der Anmeldung (**Systemeinstellungen > Allgemein > Anmeldeobjekte**). Liegt die App schon in `/Applications`, bleibt sie dort. Ein Administrator-Passwort oder Freigaben wie Bildschirmaufnahme oder Bedienungshilfen braucht sie nicht.

Ohne Fenster: `"Claude Border Info.app/Contents/MacOS/ClaudeBorderInfo" --install --quiet` bzw. `--uninstall --quiet`.

### Menü

**Alt + C** (Mac: **⌃⌥C** oder das Symbol in der Menüleiste) öffnet unten rechts (Mac: oben rechts) das Menü, noch einmal dieselbe Kombination, **Esc** oder ein Klick daneben schließt es. Dort kannst du:

- nach Updates suchen
- über das GitHub-Logo dieses Repo öffnen
- in den **Einstellungen** die Sprache und die Tastenkombination ändern, den Bildschirm wählen, den Autostart ein- und ausschalten und [Cloud-Sitzungen](#cloud-sitzungen) einschalten
- auf dem Mac die App beenden und in den Einstellungen entfernen

Bei **Bildschirm** hakst du an, welche Bildschirme den Rand zeigen: alle, einen oder mehrere. Mindestens einer bleibt angehakt. **Vorschau** zeigt ihn dort 3 Sekunden lang, auch wenn Claude gerade nicht läuft. Die Nummern können von denen in den Einstellungen des Systems abweichen. Ist keiner der gewählten Bildschirme angeschlossen, erscheint der Rand auf allen.

**Autostart** legt fest, ob Border Info von selbst startet, sobald du dich anmeldest. Ein Klick schaltet um, und bei Updates bleibt es dabei. Ausgeschaltet startest du es unter Windows mit einem Doppelklick auf `%USERPROFILE%\.claude-rand\BorderInfo.exe`, auf dem Mac über die App im Ordner `Programme`. Der Knopf zeigt auch an, wenn du den Autostart im Task-Manager oder in den Systemeinstellungen ausgeschaltet hast. Auf dem Mac musst du ihn dann auch dort wieder einschalten.

Das Menü und das Update-Fenster gibt es auf Deutsch, Englisch, Französisch, Italienisch und Spanisch. Voreingestellt ist die Sprache des Systems, bei anderen Sprachen Englisch. Das Setup für Windows ist nur auf Deutsch.

Die Tastenkombination gilt im ganzen System, andere Programme bekommen sie dann nicht mehr. Ist sie schon belegt, öffnet unter Windows ein Doppelklick auf `%USERPROFILE%\.claude-rand\BorderInfo.exe` das Menü, auf dem Mac das Symbol in der Menüleiste.

### Cloud-Sitzungen

Ab Version 1.1.0 zeigt der Rand auf Wunsch auch Claude-Code-Sitzungen, die in der Cloud laufen. Voreingestellt ist das aus. Einmal einrichten:

**Datenbank anlegen** (kostenlos, einmalig)

1. Auf [console.firebase.google.com](https://console.firebase.google.com) ein Projekt anlegen. Google Analytics brauchst du nicht.
2. Im Projekt die **Realtime Database** öffnen (nicht Firestore), eine Datenbank erstellen und den gesperrten Modus wählen.
3. Im Reiter **Regeln** alles durch den folgenden Text ersetzen und veröffentlichen:

```json
{
  "rules": {
    "$channel": {
      ".read": "$channel.length === 44 && $channel.beginsWith('border-info-')",
      "$session": {
        ".write": "$channel.length === 44 && $channel.beginsWith('border-info-') && $session.length === 16",
        ".validate": "newData.hasChildren(['s', 't'])",
        "s": { ".validate": "newData.val() === 'work' || newData.val() === 'wait' || newData.val() === 'done' || newData.val() === 'error'" },
        "t": { ".validate": "newData.val() === now" },
        "$other": { ".validate": false }
      }
    }
  }
}
```

4. Im Reiter **Daten** die Adresse der Datenbank kopieren (`https://….firebasedatabase.app` oder `https://….firebaseio.com`).

**Einschalten**

1. Im Menü die **Einstellungen** öffnen, die Adresse bei **Link der Firebase-Datenbank** einfügen und auf **Speichern** klicken. Sie wird nur auf deinem Computer gespeichert.
2. **Cloud-Sitzungen > Einschalten** wählen. Danach liegt das Setup-Skript in der Zwischenablage und darunter steht die Adresse, die du gleich brauchst.
3. In der Claude-App die Einstellungen der Cloud-Umgebung öffnen und das Skript bei **Setup script** einfügen. Steht dort schon etwas, die Zeile ganz unten ergänzen.
4. Dort unter **Network access** bei **Allowed domains** die Adresse der Datenbank ohne `https://` ergänzen.
5. Eine **neue** Cloud-Sitzung starten. Schon laufende Sitzungen melden sich nicht.

Das gilt für alle Repos, die diese Cloud-Umgebung benutzen. Bei mehreren Umgebungen das Skript in jede einfügen. Ob dein Computer mit der Datenbank verbunden ist, steht unten in den Einstellungen.

Cloud-Sitzungen erreichen deinen Computer nicht direkt, deshalb läuft ihr Status über deine eigene Datenbank bei Google: nur „arbeitet“, „wartet“, „fertig“ oder „Fehler“, die Uhrzeit und eine gehashte Sitzungskennung, keine Chat-Inhalte. Der Kanalname im Setup-Skript ist geheim: Wer ihn und die Adresse kennt, kann den Status mitlesen oder fälschen. Veröffentliche ihn nicht.

**Mehrere Konten und Geräte:** Mehrere Benutzerkonten, PCs und Macs können dieselben Cloud-Sitzungen anzeigen. Border Info wird in jedem Benutzerkonto einzeln installiert. Danach gibt es zwei Wege:

- **Eine Zeile pro Konto oder Gerät** (ab 1.2.5): Überall wie oben einschalten und jedes kopierte Skript im selben **Setup script** unter die anderen einfügen. Die Datenbank darf dieselbe sein. Eine Zeile von Version 1.2.4 oder älter (steht als `v…` in der Adresse) überschreibt alle Zeilen über ihr. Höchstens eine solche Zeile behalten, und zwar ganz oben. Um ein Gerät zu entfernen, seine Zeile löschen.
- **Ein gemeinsamer Link:** Am ersten Gerät **Cloud-Sitzungen > Link für anderen PC** (Mac: **Link für anderen Computer**) wählen, am zweiten bei **Link der Firebase-Datenbank** einfügen und speichern. Die Cloud-Sitzungen schalten sich dabei selbst ein, und im Setup-Skript genügt eine Zeile. Der Link enthält den geheimen Kanalnamen, deshalb reicht der normale Link aus Firebase dafür nicht.

Benutzt du mehrere Claude-Konten, füge dieselben Zeilen in die Cloud-Umgebung jedes Claude-Kontos ein und erlaube dort die Adresse der Datenbank.

Neue Datenbank: den Link ersetzen und speichern, danach das Setup-Skript mit **Cloud-Sitzungen > Skript kopieren** neu holen, die alte Zeile damit ersetzen und die Schritte 3 bis 5 wiederholen. Ein leeres Feld entfernt den Link.

Ausschalten: im selben Menü auf **Ausschalten**. Damit auch die Cloud nichts mehr sendet, die Zeile aus dem Setup-Skript der Umgebung löschen.

### Updates

Etwa eine Minute nach dem Start und danach jede Stunde schaut Claude Border Info in den Releases dieses Repos nach einer neueren Version. Gibt es eine, erscheint unten rechts (Mac: oben rechts) ein Fenster mit der Versionsnummer, weiß oder schwarz passend zum hellen oder dunklen Modus des Systems:

- **Installieren** lädt die neue Version herunter, prüft ihre SHA-256-Prüfsumme und ersetzt damit direkt das installierte Programm. Klappt das nicht, bleibt die alte Version.
- **Jetzt nicht** schließt das Fenster. Nach dieser Version wird erst beim nächsten Start wieder gefragt.

Bei der Update-Suche werden keine Daten über dich gesendet, GitHub sieht nur wie bei jedem Aufruf deine IP-Adresse. Ohne Internet versucht es Claude Border Info alle 10 Minuten erneut. Sofort suchen: im Menü auf **Nach Updates suchen** oder `BorderInfo.exe /update` (Mac: `ClaudeBorderInfo --update`). Von Hand aktualisieren: die neue Version herunterladen und starten, auf dem Mac vorher im Menü auf **Beenden**.

Die Version 1.0.0 Beta 1 kann das noch nicht und muss einmal von Hand aktualisiert werden.

### Virenscanner

Nur Windows. Für den Mac siehe [Installieren](#mac).

Das Programm ist nicht signiert. Manche Virenscanner (z. B. Norton mit „IDP.Generic") halten eine unbekannte, unsignierte Datei allein wegen ihres Verhaltens an, auch wenn kein echter Schädling vorliegt. Wenn du Claude Border Info vertraust:

1. Stelle die Datei aus der Quarantäne wieder her und nimm den Ordner `%USERPROFILE%\.claude-rand` als Ausnahme auf (oder baue das Programm mit `build.ps1` selbst). Schalte den Virenscanner **nicht** ab.
2. Starte das Setup danach erneut.

Wenn der Rand zwar läuft, aber nicht automatisch mit Windows startet und **Autostart** in den Einstellungen auf „Aus“ steht, schalte ihn dort ein. Bleibt er aus, hat der Scanner nur den Autostart-Eintrag verhindert. Trage ihn dann mit diesem Befehl in PowerShell nach (das lässt der Scanner meist zu):

```powershell
Set-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name ClaudeRand -Value "`"$env:USERPROFILE\.claude-rand\BorderInfo.exe`""
```

## Entfernen

**Mac:** im Menü **Einstellungen > Entfernen**. Das löscht auch die Hooks, den Autostart und alle Einstellungen. Die App nur in den Papierkorb zu legen, lässt sie zurück.

**Windows:** in den Windows-Einstellungen unter **Apps > Installierte Apps > Claude Border Info**, oder `BorderInfo.exe` noch einmal starten und **Nein** wählen.

## Selbst bauen

**Windows:** Es wird nichts heruntergeladen, der nötige C#-Compiler ist in Windows enthalten.

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

**Mac:** Es genügen die kostenlosen Xcode-Befehlszeilenwerkzeuge (`xcode-select --install`).

```bash
./mac/build.sh
```

Das Ergebnis liegt im Ordner `dist`.

Windows (`ClaudeRand.cs`) und Mac (`mac/BorderInfo.swift`) sind zwei eigenständige Programme mit gleichem Verhalten. Änderungen daran gehören in beide Dateien.

Farben und Breite stehen in `ClaudeRand.cs` in der Klasse `Watcher`: `Orange`, `Yellow`, `Red`, `Green`, `Thickness` (volle Farbe) und `Fade` (Verlauf nach innen). `HideAfter` legt fest, nach wie vielen Sekunden ohne Aufgabe der Rand verschwindet.

### Neue Version veröffentlichen

1. In `ClaudeRand.cs` die Nummer bei `AssemblyInformationalVersion` erhöhen, z. B. `1.1.1`, und bauen. Sie gilt auch für den Mac.
2. Auf GitHub ein Release mit demselben Tag und einem `v` davor anlegen (`v1.1.1`) und `BorderInfo.exe` und `ClaudeBorderInfo-mac.zip` unter genau diesen Namen anhängen, dazu `BorderInfo.exe` noch einmal als `ClaudeRand.exe`: Versionen bis 1.2.2 finden Updates nur unter dem alten Namen. Das Setup-Skript für die Cloud lädt `cloud/border-info.py` von genau diesem Tag.

Oder auf GitHub unter **Actions > Build > Run workflow** den Text für das Release eingeben: Dann baut und prüft GitHub die Version aus `main` und legt das Release selbst an.

Erst das Release löst das Update-Fenster aus, ein Commit allein nicht. Betas werden nur angeboten, wenn man selbst eine Beta benutzt.

## Grenzen

- Nur Claude-Code-Sitzungen melden ihren Status, normale Chats nicht.
- Nach dem Klick auf „Erlauben" bleibt der Rand gelb, bis der erlaubte Befehl fertig ist.
- Cloud-Sitzungen: Meldet sich eine Sitzung 30 Minuten lang nicht, gilt sie nicht mehr als arbeitend.
- Spiele im exklusiven Vollbild können den Rand überdecken.

## Wo was liegt

- Programm und Statusdateien: `%USERPROFILE%\.claude-rand`, auf dem Mac `~/Applications/Claude Border Info.app` und `~/.claude-rand` (die Statusdateien enthalten keine Chat-Inhalte)
- Einstellungen: dort in `settings.json`
- Hooks: `%USERPROFILE%\.claude\settings.json`, auf dem Mac `~/.claude/settings.json` (vor jeder Änderung wird daneben eine `.bak`-Kopie angelegt)
- In der Cloud: `~/.claude/border-info` und Hooks in `~/.claude/settings.json` des Containers
- Autostart: Eintrag `ClaudeRand` in der Registry unter `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`; auf dem Mac `~/Library/LaunchAgents/io.github.yannickfa.claude-border-info.plist`
