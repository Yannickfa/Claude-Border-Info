# ClaudeRand

Zeigt am Rand aller Bildschirme, was Claude Code gerade macht. Direkt am Rand ist die Farbe kräftig, nach innen wird sie durchsichtig.

| Farbe | Bedeutung |
|---|---|
| Orange, pulsierend | Claude arbeitet |
| Gelb | Claude braucht eine Bestätigung, Erlaubnis oder Antwort |
| Grün | Aufgabe abgeschlossen, bleibt bis zur nächsten Aufgabe |
| Rot | Fehler (z. B. API-Fehler, Limit erreicht, Absturz) oder Abbruch, der nicht von dir kommt; bleibt bis zur nächsten Aufgabe |
| kein Rand | nichts aktiv, von dir abgebrochen oder Claude-Fenster geschlossen |

Bei mehreren Sitzungen gilt: Gelb vor Rot vor Orange vor Grün.

Schlägt nur ein einzelner Befehl fehl und Claude arbeitet weiter, bleibt der Rand orange.

## Installieren

Voraussetzung: Windows 10 oder 11 und die Claude-Desktop-App.

1. `ClaudeRand-Setup.exe` unter **Releases** herunterladen und starten.
2. Der Installer ist nicht signiert. Falls Windows warnt: **Weitere Informationen**, dann **Trotzdem ausführen**.

3. Manche Virenscanner (z. B. Norton 360) halten unbekannte, unsignierte Programme an, die einen Autostart einrichten. Gib die Datei nur frei, wenn du ihr vertraust, oder baue sie selbst (siehe unten).

Administratorrechte sind nicht nötig. Zum Aktualisieren einfach das neue Setup starten.

Das Setup lässt sich auch ohne Fenster ausführen: `ClaudeRand-Setup.exe /quiet`

## Entfernen

In den Windows-Einstellungen unter **Apps > Installierte Apps > ClaudeRand**, oder das Setup noch einmal starten und **Nein** wählen.

## Selbst bauen

Es wird nichts heruntergeladen, der nötige C#-Compiler ist in Windows enthalten.

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

Das Ergebnis liegt im Ordner `dist`.

Farben und Breite stehen in `ClaudeRand.cs` in der Klasse `Watcher`: `Orange`, `Yellow`, `Red`, `Green`, `Thickness` (volle Farbe) und `Fade` (Verlauf).

## Grenzen

- Nur Claude-Code-Sitzungen melden ihren Status, normale Chats nicht.
- Nach dem Klick auf „Erlauben“ bleibt der Rand gelb, bis der erlaubte Befehl fertig ist.
- Spiele im exklusiven Vollbild können den Rand überdecken.

## Wo was liegt

- Programm und Statusdateien: `%USERPROFILE%\.claude-rand` (die Statusdateien enthalten keine Chat-Inhalte)
- Hooks: `%USERPROFILE%\.claude\settings.json` (vor jeder Änderung wird daneben eine `.bak`-Kopie angelegt)
- Autostart: Verknüpfung `ClaudeRand` im Windows-Autostart-Ordner
