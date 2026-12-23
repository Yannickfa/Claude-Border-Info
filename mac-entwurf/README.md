# Entwurf: Claude Border Info für den Mac

Zurückgestellt und **nicht veröffentlicht**. Dieser Ordner gehört nicht zum Windows-Programm: Weder dessen Build noch die Website oder die Releases benutzen ihn.

## Inhalt

- `BorderInfo.swift`: die ganze App (Swift, AppKit)
- `build.sh`: baut `dist/ClaudeBorderInfo-mac.zip`, nur auf einem Mac mit den Xcode-Befehlszeilenwerkzeugen
- `icon.png`: App-Symbol
- `test-mac.py`, `mac-helper.swift`: automatische Prüfung. **Nur auf einem Wegwerf-Rechner starten**: Sie installiert die App, ändert `~/.claude/settings.json`, löscht `~/.claude-rand`, bedient Maus und Tastatur und stellt den dunklen Modus ein
- `website-readme-build.patch`: Mac-Teile für Website, README und GitHub Actions, passend zum Stand von Version 1.2.0. Die Pfade darin (`mac/`, `.github/test-mac.py`) beim Übernehmen anpassen

## Stand (23.12.2026)

Auf GitHub-Macs mit Apple Silicon und Intel bestanden:

- Übersetzen, Signatur (ad hoc, ohne Apple-Konto)
- Installieren in einen Testordner, Hooks, Sicherungskopie
- Update: falsche Prüfsumme abgelehnt, Rückkehr zur alten Version

Noch offen:

- Normales Update: Der Test schlug fehl. Die Ursache ist wahrscheinlich behoben (`Updater.finish` beendet zuerst den laufenden Rand), aber nicht neu geprüft
- Nie geprüft: Rand mit der echten Claude-App, Cloud, Menü, Einstellungen, Entfernen, Autostart, erster Start mit Freigabe in macOS
- Seit der Ablage in diesem Ordner sind die Pfade in `build.sh` und `test-mac.py` angepasst und nicht neu ausgeführt

Die Macs von GitHub (`macos-latest`, `macos-15-intel`) waren oft belegt. Nach etwa 15 Minuten ohne freien Rechner bricht GitHub einen Lauf ab.
